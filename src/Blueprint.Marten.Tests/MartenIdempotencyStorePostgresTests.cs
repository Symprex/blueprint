using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.Idempotency;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Persistence;
using Marten;
using Marten.Exceptions;
using Marten.Services;
using Npgsql;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #203, against a real PostgreSQL: <see cref="MartenIdempotencyStore"/> holds to the store's contract as the
/// in-memory store does. A record is inserted into the operation's session and committed by its save, with the change, or
/// not at all; one another request committed first makes that save throw <see cref="ConcurrencyConflictException"/>; an
/// expired one is replaced, without losing that clash when two requests replace it at once; and each tenant's records are
/// its own (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <see cref="PostgresFactAttribute"/>s, run against the container the test process starts or the database
/// <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// </remarks>
public class MartenIdempotencyStorePostgresTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task A_committed_record_is_found_as_it_was_added()
    {
        await using var database = await CreateAsync();

        await SaveAsync(database, Record("key-1", content: """{"Id":"widget-1"}""", headers: new() { ["X-Widget-Version"] = ["3"], ["Set-Cookie"] = ["theme=dark", "region=eu"] }));

        await using var session = database.Store.IdentitySession();
        var found = await Store(session).FindAsync("CreateWidget", "user-1", "key-1");

        found.Should().NotBeNull();
        found!.Id.Should().Be("CreateWidget/user-1/key-1");
        found.RequestHash.Should().Be("hash-1");
        found.StatusCode.Should().Be(201);
        found.Content.Should().Be("""{"Id":"widget-1"}""");
        found.Headers.Should().BeEquivalentTo(
            new Dictionary<string, string[]> { ["X-Widget-Version"] = ["3"], ["Set-Cookie"] = ["theme=dark", "region=eu"] },
            static options => options.WithStrictOrdering());
        found.CreatedAt.Should().Be(_now);
        found.ExpiresAt.Should().Be(_now.AddHours(24));
    }

    [PostgresFact]
    public async Task A_record_is_committed_by_the_save_of_the_session_it_was_added_to_with_the_change()
    {
        await using var database = await CreateAsync();

        await using (var session = database.Store.IdentitySession())
        {
            Store(session).Add(Record("key-1"));
            session.Insert(new IdempotentChange { Id = "change-1" });

            await using (var other = database.Store.IdentitySession())
            {
                (await Store(other).FindAsync("CreateWidget", "user-1", "key-1")).Should().BeNull("an uncommitted record is not seen");
            }

            await new MartenUnitOfWork(session).SaveChangesAsync();
        }

        (await FindAsync(database, "key-1"))!.RequestHash.Should().Be("hash-1");
        (await LoadChangeAsync(database, "change-1")).Should().NotBeNull();
    }

    [PostgresFact]
    public async Task Adding_a_record_another_request_committed_makes_the_save_throw_a_concurrency_conflict_and_write_nothing()
    {
        await using var database = await CreateAsync();
        await SaveAsync(database, Record("key-1"));

        await using var session = database.Store.IdentitySession();
        Store(session).Add(Record("key-1", hash: "hash-2"));
        session.Insert(new IdempotentChange { Id = "change-2" });

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        (await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>())
            .Which.InnerException.Should().BeOfType<DocumentAlreadyExistsException>();
        (await LoadChangeAsync(database, "change-2")).Should().BeNull("the change is not saved without its record");
        (await FindAsync(database, "key-1"))!.RequestHash.Should().Be("hash-1", "the committed record is left as it was");
    }

    [PostgresFact]
    public async Task A_record_whose_committed_one_has_expired_replaces_it_in_the_session_that_found_it()
    {
        // As the pipeline does: the request finds the expired record, runs, and adds its own in the same session, with its
        // change, a document of another type, which makes Marten order the session's operations by type.
        await using var database = await CreateAsync();
        await SaveAsync(database, Record("key-1", expiresAt: _now));

        await using (var session = database.Store.IdentitySession())
        {
            var store = Store(session);
            (await store.FindAsync("CreateWidget", "user-1", "key-1"))!.RequestHash.Should().Be("hash-1");

            session.Insert(new IdempotentChange { Id = "change-2" });
            store.Add(Record("key-1", hash: "hash-2"));

            await new MartenUnitOfWork(session).SaveChangesAsync();
        }

        var replaced = await FindAsync(database, "key-1");
        replaced!.RequestHash.Should().Be("hash-2");
        replaced.ExpiresAt.Should().Be(_now.AddHours(24));
        (await LoadChangeAsync(database, "change-2")).Should().NotBeNull();
    }

    [PostgresFact]
    public async Task A_record_whose_committed_one_has_a_moment_left_still_clashes()
    {
        // A millisecond, not a tick: PostgreSQL keeps a timestamp to the microsecond.
        await using var database = await CreateAsync();
        await SaveAsync(database, Record("key-1", expiresAt: _now.AddMilliseconds(1)));

        var save = () => SaveAsync(database, Record("key-1", hash: "hash-2"));

        await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>();
        (await FindAsync(database, "key-1"))!.RequestHash.Should().Be("hash-1");
    }

    [PostgresFact]
    public async Task Two_requests_replacing_one_expired_record_at_once_commit_one_record_and_the_other_save_is_a_concurrency_conflict()
    {
        await using var database = await CreateAsync();
        await SaveAsync(database, Record("key-1", expiresAt: _now));

        // The first request's replacement is made and held uncommitted in a transaction of the test's own, so the second
        // request's save meets it in flight.
        await using var connection = new NpgsqlConnection(await PostgresFactAttribute.GetConnectionStringAsync());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var first = database.Store.IdentitySession(SessionOptions.ForTransaction(transaction, shouldAutoCommit: false));
        Store(first).Add(Record("key-1", hash: "hash-first"));
        await new MartenUnitOfWork(first).SaveChangesAsync();

        await using var second = database.Store.IdentitySession();
        Store(second).Add(Record("key-1", hash: "hash-second"));
        var secondSave = Task.Run(() => new MartenUnitOfWork(second).SaveChangesAsync());

        await WaitUntilWaitingOnALockAsync(database);
        secondSave.IsCompleted.Should().BeFalse("the second save waits for the first request's transaction");

        await transaction.CommitAsync();

        await FluentActions.Awaiting(() => secondSave).Should().ThrowExactlyAsync<ConcurrencyConflictException>();
        (await FindAsync(database, "key-1"))!.RequestHash.Should().Be("hash-first");
    }

    [PostgresFact]
    public async Task Each_tenant_has_records_of_its_own()
    {
        await using var database = await CreateAsync();

        await SaveAsync(database, Record("key-1"), tenant: "tenant-a");

        (await FindAsync(database, "key-1", tenant: "tenant-b")).Should().BeNull("another tenant's record is never found");

        await SaveAsync(database, Record("key-1", hash: "hash-2"), tenant: "tenant-b");

        (await FindAsync(database, "key-1", tenant: "tenant-a"))!.RequestHash.Should().Be("hash-1");
        (await FindAsync(database, "key-1", tenant: "tenant-b"))!.RequestHash.Should().Be("hash-2");
        (await FindAsync(database, "key-1")).Should().BeNull("a session with no tenant has records of its own too");
    }

    private static Task<PostgresTestStore> CreateAsync()
    {
        return PostgresTestStore.CreateAsync(static options =>
        {
            options.AddBlueprintIdempotencyRecords();
            options.Schema.For<IdempotentChange>();
        });
    }

    private static MartenIdempotencyStore Store(IDocumentSession session)
    {
        return new MartenIdempotencyStore(session, new FixedTimeProvider(_now));
    }

    private static IdempotencyRecord Record(
        string key,
        string hash = "hash-1",
        DateTimeOffset? expiresAt = null,
        string? content = null,
        Dictionary<string, string[]>? headers = null)
    {
        return new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", key),
            RequestHash = hash,
            StatusCode = 201,
            Content = content,
            Headers = headers ?? [],
            CreatedAt = _now,
            ExpiresAt = expiresAt ?? _now.AddHours(24),
        };
    }

    private static async Task SaveAsync(PostgresTestStore database, IdempotencyRecord record, string? tenant = null)
    {
        await using var session = tenant is null ? database.Store.IdentitySession() : database.Store.IdentitySession(tenant);

        Store(session).Add(record);
        await new MartenUnitOfWork(session).SaveChangesAsync();
    }

    /// <summary>Finds the record of <paramref name="key"/> in a session of its own, so only what was committed.</summary>
    private static async Task<IdempotencyRecord?> FindAsync(PostgresTestStore database, string key, string? tenant = null)
    {
        await using var session = tenant is null ? database.Store.IdentitySession() : database.Store.IdentitySession(tenant);

        return await Store(session).FindAsync("CreateWidget", "user-1", key);
    }

    private static async Task<IdempotentChange?> LoadChangeAsync(PostgresTestStore database, string id)
    {
        await using var session = database.Store.QuerySession();

        return await session.LoadAsync<IdempotentChange>(id);
    }

    /// <summary>Waits until a statement on this test's schema is waiting for a lock another transaction holds.</summary>
    private static async Task WaitUntilWaitingOnALockAsync(PostgresTestStore database)
    {
        await using var connection = new NpgsqlConnection(await PostgresFactAttribute.GetConnectionStringAsync());
        await connection.OpenAsync();

        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (DateTime.UtcNow < deadline)
        {
            await using var command = new NpgsqlCommand(
                "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and query like @schema",
                connection);
            command.Parameters.AddWithValue("schema", "%" + database.Schema + "%");

            if ((long)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("The second save never waited for the first request's transaction.");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}

/// <summary>A change an operation saves with its idempotency record.</summary>
public sealed class IdempotentChange
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;
}
