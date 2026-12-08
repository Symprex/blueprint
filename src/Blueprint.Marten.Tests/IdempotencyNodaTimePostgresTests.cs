using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.Idempotency;
using Blueprint.Marten.Tests.Postgres;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Signature365 #8054, against a real PostgreSQL: the idempotency store and its clean-up work when the app's Npgsql
/// connections map dates with the NodaTime plugin, as Signature365's do. The record's <see cref="DateTimeOffset"/>
/// <c>expires_at</c> column is written, a committed record is found, an expired one is replaced (Marten's
/// <c>expires_at &lt;= now</c> delete), and the clean-up's delete runs.
/// </summary>
/// <remarks>
/// <para>
/// Signature365 turns the plugin on globally (<c>NpgsqlConnection.GlobalTypeMapper.UseNodaTime()</c>). These tests give the
/// store connections from a data source with the plugin instead, which maps types the same way without changing every
/// other test in the process.
/// </para>
/// <para>
/// <see cref="PostgresFactAttribute"/>s, run against the container the test process starts or the database
/// <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// </para>
/// </remarks>
public sealed class IdempotencyNodaTimePostgresTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task The_store_connections_map_dates_with_NodaTime()
    {
        // The premise of the tests below: Marten's own connections read a timestamptz as a NodaTime Instant.
        await using var dataSource = await NodaTimeDataSourceAsync();
        await using var database = await CreateAsync(dataSource);

        await using var connection = database.Store.Storage.Database.CreateConnection();
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("select now()", connection);

        (await command.ExecuteScalarAsync()).Should().BeOfType<NodaTime.Instant>();
    }

    [PostgresFact]
    public async Task A_record_is_written_and_found_on_NodaTime_connections()
    {
        await using var dataSource = await NodaTimeDataSourceAsync();
        await using var database = await CreateAsync(dataSource);

        await SaveAsync(database, Record("key-1"));

        var found = await FindAsync(database, "key-1");
        found.Should().NotBeNull();
        found!.ExpiresAt.Should().Be(_now.AddHours(24));
        found.CreatedAt.Should().Be(_now);
    }

    [PostgresFact]
    public async Task An_expired_record_is_replaced_on_NodaTime_connections()
    {
        await using var dataSource = await NodaTimeDataSourceAsync();
        await using var database = await CreateAsync(dataSource);
        await SaveAsync(database, Record("key-1", expiresAt: _now));

        await using (var session = database.Store.IdentitySession())
        {
            var store = Store(session);
            (await store.FindAsync("CreateWidget", "user-1", "key-1")).Should().NotBeNull();

            store.Add(Record("key-1", hash: "hash-2"));
            await new MartenUnitOfWork(session).SaveChangesAsync();
        }

        (await FindAsync(database, "key-1"))!.RequestHash.Should().Be("hash-2");
    }

    [PostgresFact]
    public async Task The_cleanup_deletes_expired_records_on_NodaTime_connections()
    {
        await using var dataSource = await NodaTimeDataSourceAsync();
        await using var database = await CreateAsync(dataSource);
        await SaveAsync(database, Record("expired", expiresAt: _now.AddHours(-1)), "tenant-a");
        await SaveAsync(database, Record("live", expiresAt: _now.AddHours(1)), "tenant-a");

        var cleanup = new ExpiredIdempotencyRecordCleanupService(
            new ServiceCollection().AddSingleton<IDocumentStore>(database.Store).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ExpiredIdempotencyRecordCleanupOptions()),
            NullLogger<ExpiredIdempotencyRecordCleanupService>.Instance,
            new FixedTimeProvider(_now));

        var deleted = await cleanup.CleanUpAsync();

        deleted.Should().Be(1);
        (await FindAsync(database, "live", "tenant-a")).Should().NotBeNull();
        (await FindAsync(database, "expired", "tenant-a")).Should().BeNull();
    }

    private static async Task<NpgsqlDataSource> NodaTimeDataSourceAsync()
    {
        var builder = new NpgsqlDataSourceBuilder(await PostgresFactAttribute.GetConnectionStringAsync());
        builder.UseNodaTime();

        return builder.Build();
    }

    private static Task<PostgresTestStore> CreateAsync(NpgsqlDataSource dataSource)
    {
        return PostgresTestStore.CreateAsync(options =>
        {
            options.Connection(dataSource.CreateConnection);
            options.AddBlueprintIdempotencyRecords();
        });
    }

    private static MartenIdempotencyStore Store(IDocumentSession session)
    {
        return new MartenIdempotencyStore(session, new FixedTimeProvider(_now));
    }

    private static IdempotencyRecord Record(string key, string hash = "hash-1", DateTimeOffset? expiresAt = null)
    {
        return new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", key),
            RequestHash = hash,
            StatusCode = 200,
            Headers = [],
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

    private static async Task<IdempotencyRecord?> FindAsync(PostgresTestStore database, string key, string? tenant = null)
    {
        await using var session = tenant is null ? database.Store.IdentitySession() : database.Store.IdentitySession(tenant);

        return await Store(session).FindAsync("CreateWidget", "user-1", key);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}
