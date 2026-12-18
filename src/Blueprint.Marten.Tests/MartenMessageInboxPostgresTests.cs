using AwesomeAssertions;
using Blueprint.Marten.MessageInbox;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Messaging;
using Blueprint.Persistence;
using Marten;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #206, against a real PostgreSQL: <see cref="MartenMessageInbox"/> writes an entry with the save of the handler's
/// session, or not at all; an entry another delivery committed makes that save a <see cref="ConcurrencyConflictException"/>;
/// an expired one no longer counts and is replaced; each tenant's entries are its own; and the clean-up deletes the expired
/// ones (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// <see cref="PostgresFactAttribute"/>s, run against the container the test process starts or the database
/// <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// </remarks>
public class MartenMessageInboxPostgresTests
{
    private const string Queue = "orders";

    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task An_entry_is_committed_by_the_save_of_the_session_it_was_marked_in_with_the_change()
    {
        await using var database = await CreateAsync();

        await using (var session = database.Store.IdentitySession())
        {
            Inbox(session).MarkHandled(Entry("message-1"));
            session.Insert(new IdempotentChange { Id = "change-1" });

            (await HasHandledAsync(database, "message-1")).Should().BeFalse("an uncommitted entry is not seen");

            await new MartenUnitOfWork(session).SaveChangesAsync();
        }

        (await HasHandledAsync(database, "message-1")).Should().BeTrue();
        (await HasHandledAsync(database, "message-2")).Should().BeFalse();
        (await LoadChangeAsync(database, "change-1")).Should().NotBeNull();
    }

    [PostgresFact]
    public async Task Marking_a_message_another_delivery_committed_makes_the_save_a_concurrency_conflict_that_writes_nothing()
    {
        await using var database = await CreateAsync();
        await SaveAsync(database, Entry("message-1"));

        await using var session = database.Store.IdentitySession();
        Inbox(session).MarkHandled(Entry("message-1"));
        session.Insert(new IdempotentChange { Id = "change-2" });

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        (await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>())
            .Which.InnerException.Should().BeOfType<DocumentAlreadyExistsException>();
        (await LoadChangeAsync(database, "change-2")).Should().BeNull("the change is not saved without its entry");
    }

    [PostgresFact]
    public async Task An_expired_entry_does_not_count_and_is_replaced_in_the_session_that_looked_it_up()
    {
        await using var database = await CreateAsync();
        await SaveAsync(database, Entry("message-1", expiresAt: _now));

        await using (var session = database.Store.IdentitySession())
        {
            var inbox = Inbox(session);
            (await inbox.HasHandledAsync(Queue, "message-1")).Should().BeFalse("an entry that has expired no longer drops a delivery");

            session.Insert(new IdempotentChange { Id = "change-2" });
            inbox.MarkHandled(Entry("message-1"));

            await new MartenUnitOfWork(session).SaveChangesAsync();
        }

        (await HasHandledAsync(database, "message-1")).Should().BeTrue();
        (await EntriesAsync(database)).Should().ContainSingle().Which.ExpiresAt.Should().Be(_now.AddDays(7));
    }

    [PostgresFact]
    public async Task An_entry_with_a_moment_left_still_counts_and_clashes()
    {
        // A millisecond, not a tick: PostgreSQL keeps a timestamp to the microsecond.
        await using var database = await CreateAsync();
        await SaveAsync(database, Entry("message-1", expiresAt: _now.AddMilliseconds(1)));

        (await HasHandledAsync(database, "message-1")).Should().BeTrue();

        var save = () => SaveAsync(database, Entry("message-1"));

        await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>();
    }

    [PostgresFact]
    public async Task Each_tenant_has_entries_of_its_own()
    {
        await using var database = await CreateAsync();

        await SaveAsync(database, Entry("message-1"), tenant: "tenant-a");

        (await HasHandledAsync(database, "message-1", tenant: "tenant-b")).Should().BeFalse();
        (await HasHandledAsync(database, "message-1")).Should().BeFalse("a session with no tenant has entries of its own too");

        await SaveAsync(database, Entry("message-1"), tenant: "tenant-b");

        (await HasHandledAsync(database, "message-1", tenant: "tenant-a")).Should().BeTrue();
        (await HasHandledAsync(database, "message-1", tenant: "tenant-b")).Should().BeTrue();
    }

    [PostgresFact]
    public async Task One_clean_up_pass_deletes_the_expired_entries_in_every_tenant_and_keeps_the_live_ones()
    {
        await using var database = await CreateAsync();
        await SaveAsync(database, Entry("expired-a", expiresAt: _now.AddHours(-1)), tenant: "tenant-a");
        await SaveAsync(database, Entry("expired-default", expiresAt: _now));
        await SaveAsync(database, Entry("live-a", expiresAt: _now.AddHours(1)), tenant: "tenant-a");

        var service = new ExpiredMessageInboxEntryCleanupService(
            new ServiceCollection().AddSingleton<IDocumentStore>(database.Store).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ExpiredMessageInboxEntryCleanupOptions { BatchSize = 1 }),
            NullLogger<ExpiredMessageInboxEntryCleanupService>.Instance,
            new FixedTimeProvider(_now));

        var deleted = await service.CleanUpAsync();

        deleted.Should().Be(2);
        (await HasHandledAsync(database, "live-a", tenant: "tenant-a")).Should().BeTrue();

        await using var query = database.Store.QuerySession("tenant-a");
        (await query.Query<MessageInboxEntry>().ToListAsync()).Should().ContainSingle()
            .Which.Id.Should().Be(MessageInboxEntry.CreateId(Queue, "live-a"));
    }

    private static Task<PostgresTestStore> CreateAsync()
    {
        return PostgresTestStore.CreateAsync(static options =>
        {
            options.AddBlueprintMessageInboxEntries();
            options.Schema.For<IdempotentChange>();
        });
    }

    private static MartenMessageInbox Inbox(IDocumentSession session)
    {
        return new MartenMessageInbox(session, new FixedTimeProvider(_now));
    }

    private static MessageInboxEntry Entry(string messageKey, DateTimeOffset? expiresAt = null)
    {
        return new MessageInboxEntry
        {
            Id = MessageInboxEntry.CreateId(Queue, messageKey),
            HandledAt = _now,
            ExpiresAt = expiresAt ?? _now.AddDays(7),
        };
    }

    private static async Task SaveAsync(PostgresTestStore database, MessageInboxEntry entry, string? tenant = null)
    {
        await using var session = tenant is null ? database.Store.IdentitySession() : database.Store.IdentitySession(tenant);

        Inbox(session).MarkHandled(entry);
        await new MartenUnitOfWork(session).SaveChangesAsync();
    }

    /// <summary>Looks <paramref name="messageKey"/> up in a session of its own, so only what was committed counts.</summary>
    private static async Task<bool> HasHandledAsync(PostgresTestStore database, string messageKey, string? tenant = null)
    {
        await using var session = tenant is null ? database.Store.IdentitySession() : database.Store.IdentitySession(tenant);

        return await Inbox(session).HasHandledAsync(Queue, messageKey);
    }

    private static async Task<IReadOnlyList<MessageInboxEntry>> EntriesAsync(PostgresTestStore database)
    {
        await using var session = database.Store.QuerySession();

        return await session.Query<MessageInboxEntry>().ToListAsync();
    }

    private static async Task<IdempotentChange?> LoadChangeAsync(PostgresTestStore database, string id)
    {
        await using var session = database.Store.QuerySession();

        return await session.LoadAsync<IdempotentChange>(id);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}
