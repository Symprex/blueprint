using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.Idempotency;
using Blueprint.Marten.Tests.Postgres;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #203, against a real PostgreSQL: one pass of <see cref="ExpiredIdempotencyRecordCleanupService"/> deletes the
/// records that have expired by the app's clock, in every tenant, and keeps the rest (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, D8).
/// </summary>
/// <remarks>
/// <see cref="PostgresFactAttribute"/>s, run against the container the test process starts or the database
/// <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// </remarks>
public class IdempotencyCleanupPostgresTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task One_pass_deletes_an_expired_record_in_each_tenant_and_keeps_a_live_one()
    {
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());

        await SeedAsync(database, "tenant-a", "expired-a", _now.AddHours(-1));
        await SeedAsync(database, "tenant-b", "expired-b", _now);
        await SeedAsync(database, "tenant-a", "live-a", _now.AddHours(1));
        await SeedAsync(database, null, "expired-default", _now.AddDays(-2));
        await SeedAsync(database, null, "live-default", _now.AddMinutes(1));

        var deleted = await Service(database).CleanUpAsync();

        deleted.Should().Be(3);
        (await RemainingAsync(database)).Should().BeEquivalentTo("*DEFAULT*/live-default", "tenant-a/live-a");
    }

    [PostgresFact]
    public async Task A_pass_with_nothing_expired_deletes_nothing()
    {
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());
        await SeedAsync(database, "tenant-a", "live-a", _now.AddHours(1));

        var deleted = await Service(database).CleanUpAsync();

        deleted.Should().Be(0);
        (await RemainingAsync(database)).Should().Equal("tenant-a/live-a");
    }

    [PostgresFact]
    public async Task A_pass_judges_expiry_by_the_clock_it_was_given()
    {
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());
        await SeedAsync(database, "tenant-a", "live-a", _now.AddHours(1));

        var deleted = await Service(database, _now.AddHours(2)).CleanUpAsync();

        deleted.Should().Be(1);
        (await RemainingAsync(database)).Should().BeEmpty();
    }

    [PostgresFact]
    public async Task A_pass_on_a_schema_with_no_table_yet_deletes_nothing_and_fails_nothing()
    {
        // Nothing has been saved, so Marten has not created the table: the delete used to fail on it.
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());

        var deleted = await Service(database).CleanUpAsync();

        deleted.Should().Be(0);
    }

    [PostgresFact]
    public async Task A_pass_deletes_a_backlog_larger_than_one_batch()
    {
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());

        for (var i = 0; i < 5; i++)
        {
            await SeedAsync(database, i % 2 == 0 ? "tenant-a" : "tenant-b", $"expired-{i}", _now.AddHours(-1));
        }

        await SeedAsync(database, "tenant-a", "live-a", _now.AddHours(1));

        var deleted = await Service(database, batchSize: 2).CleanUpAsync();

        deleted.Should().Be(5);
        (await RemainingAsync(database)).Should().Equal("tenant-a/live-a");
    }

    [PostgresFact]
    public async Task A_host_whose_document_store_is_scoped_cleans_up_in_every_tenant()
    {
        // Issue #219: as a consuming app registers it, a scoped decorator over the one real store.
        await using var database = await PostgresTestStore.CreateAsync(static options => options.AddBlueprintIdempotencyRecords());
        await SeedAsync(database, "tenant-a", "expired-a", _now.AddHours(-1));
        await SeedAsync(database, "tenant-b", "expired-b", _now.AddHours(-1));
        await SeedAsync(database, "tenant-a", "live-a", _now.AddHours(1));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(_now));
        services.AddScoped(_ =>
        {
            var view = Substitute.For<IDocumentStore>();
            view.Options.Returns(database.Store.Options);
            view.Storage.Returns(database.Store.Storage);

            return view;
        });
        services.AddMartenIdempotencyStore();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var service = provider.GetServices<IHostedService>().OfType<ExpiredIdempotencyRecordCleanupService>().Single();

        var deleted = await service.CleanUpAsync();

        deleted.Should().Be(2);
        (await RemainingAsync(database)).Should().Equal("tenant-a/live-a");
    }

    private static ExpiredIdempotencyRecordCleanupService Service(PostgresTestStore database, DateTimeOffset? now = null, int batchSize = 10_000)
    {
        return new ExpiredIdempotencyRecordCleanupService(
            new ServiceCollection().AddSingleton<IDocumentStore>(database.Store).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ExpiredIdempotencyRecordCleanupOptions { BatchSize = batchSize }),
            NullLogger<ExpiredIdempotencyRecordCleanupService>.Instance,
            new FixedTimeProvider(now ?? _now));
    }

    private static async Task SeedAsync(PostgresTestStore database, string? tenant, string key, DateTimeOffset expiresAt)
    {
        await using var session = tenant is null ? database.Store.LightweightSession() : database.Store.LightweightSession(tenant);

        session.Insert(new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", key),
            RequestHash = "hash-1",
            StatusCode = 200,
            Headers = [],
            CreatedAt = _now.AddDays(-1),
            ExpiresAt = expiresAt,
        });

        await session.SaveChangesAsync();
    }

    /// <summary>The tenant and key of every record left, read with SQL so it spans all tenants.</summary>
    private static async Task<IReadOnlyList<string>> RemainingAsync(PostgresTestStore database)
    {
        await using var connection = new NpgsqlConnection(await PostgresFactAttribute.GetConnectionStringAsync());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"select tenant_id, id from {database.Schema}.mt_doc_idempotencyrecord order by tenant_id, id", connection);
        await using var reader = await command.ExecuteReaderAsync();

        var remaining = new List<string>();

        while (await reader.ReadAsync())
        {
            remaining.Add($"{reader.GetString(0)}/{reader.GetString(1).Split('/')[^1]}");
        }

        return remaining;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}
