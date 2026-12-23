using AwesomeAssertions;
using Blueprint.Marten.Idempotency;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #203, with no database: <see cref="ExpiredIdempotencyRecordCleanupService"/> is registered by
/// <c>AddMartenIdempotencyStore()</c>, runs on its interval, survives a failed pass, can be turned off, and refuses to
/// start on a store whose records are not kept apart by tenant (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, D8). The pass that deletes is proved against
/// PostgreSQL by <see cref="IdempotencyCleanupPostgresTests"/>.
/// </summary>
public class IdempotencyCleanupTests
{
    [Fact]
    public void AddMartenIdempotencyStore_registers_the_cleanup_service_hourly_and_on_by_default()
    {
        var services = new ServiceCollection();
        services.AddMartenIdempotencyStore();

        services.Should().Contain(static descriptor => descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(ExpiredIdempotencyRecordCleanupService));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ExpiredIdempotencyRecordCleanupOptions>>().Value;

        options.Interval.Should().Be(TimeSpan.FromHours(1));
        options.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_host_whose_document_store_is_scoped_builds_with_scope_validation_and_starts_the_cleanup()
    {
        // Issue #219: a consuming app registers IDocumentStore as a scoped decorator. The cleanup service used to take the store in
        // its constructor, so a singleton consumed a scoped service and the host refused to build.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(static _ => StoreWithConjoinedRecords());
        services.AddMartenIdempotencyStore();
        services.Configure<ExpiredIdempotencyRecordCleanupOptions>(static options => options.Enabled = false);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var service = provider.GetServices<IHostedService>().OfType<ExpiredIdempotencyRecordCleanupService>().Single();

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_host_whose_document_store_is_scoped_still_refuses_to_start_on_records_that_are_not_conjoined()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(static _ =>
        {
            var store = Substitute.For<IDocumentStore>();
            store.Options.Returns(new StoreOptions());

            return store;
        });
        services.AddMartenIdempotencyStore();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var service = provider.GetServices<IHostedService>().OfType<ExpiredIdempotencyRecordCleanupService>().Single();

        var start = () => service.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not conjoined");
    }

    [Fact]
    public void Calling_AddMartenIdempotencyStore_twice_registers_the_cleanup_service_once()
    {
        var services = new ServiceCollection();
        services.AddMartenIdempotencyStore();
        services.AddMartenIdempotencyStore();

        services.Count(static descriptor => descriptor.ImplementationType == typeof(ExpiredIdempotencyRecordCleanupService)).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_pass_is_logged_and_the_service_keeps_running_and_tries_again()
    {
        // A database nothing listens to: every pass fails to connect.
        using var store = StoreWithUnreachableDatabase();
        var logger = new RecordingLogger();
        using var service = Service(store, logger, new ExpiredIdempotencyRecordCleanupOptions { Interval = TimeSpan.FromMilliseconds(20) });

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => logger.Errors.Count >= 2);

        service.ExecuteTask!.IsCompleted.Should().BeFalse("a failed pass does not stop the host");

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_service_that_is_turned_off_never_cleans_up()
    {
        // Were it on, each pass against this database would fail and be logged.
        using var store = StoreWithUnreachableDatabase();
        var logger = new RecordingLogger();
        using var service = Service(store, logger, new ExpiredIdempotencyRecordCleanupOptions { Enabled = false, Interval = TimeSpan.FromMilliseconds(10) });

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        await service.StopAsync(CancellationToken.None);

        logger.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Starting_with_an_interval_that_is_not_positive_fails_naming_the_option(int minutes)
    {
        using var service = Service(StoreWithConjoinedRecords(), new RecordingLogger(), new ExpiredIdempotencyRecordCleanupOptions { Interval = TimeSpan.FromMinutes(minutes) });

        var start = () => service.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Interval");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Starting_with_a_batch_size_that_is_not_positive_fails_naming_the_option(int batchSize)
    {
        using var service = Service(StoreWithConjoinedRecords(), new RecordingLogger(), new ExpiredIdempotencyRecordCleanupOptions { BatchSize = batchSize });

        var start = () => service.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("BatchSize");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_pass_called_directly_with_a_batch_size_that_is_not_positive_fails_naming_the_option_before_touching_the_database(int batchSize)
    {
        // A direct call skips StartAsync's check. With a batch of 0 every delete removed none, and the loop asked again forever.
        using var service = Service(StoreWithUnreachableDatabase(), new RecordingLogger(), new ExpiredIdempotencyRecordCleanupOptions { BatchSize = batchSize });

        var pass = () => service.CleanUpAsync();

        (await pass.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("BatchSize");
    }

    [Fact]
    public void The_batch_size_is_ten_thousand_by_default()
    {
        new ExpiredIdempotencyRecordCleanupOptions().BatchSize.Should().Be(10_000);
    }

    [Fact]
    public async Task Starting_on_a_store_made_conjoined_by_a_policy_without_the_expires_at_column_fails_naming_the_fix()
    {
        var options = new StoreOptions();
        options.Policies.AllDocumentsAreMultiTenanted();

        var store = Substitute.For<IDocumentStore>();
        store.Options.Returns(options);
        using var service = Service(store, new RecordingLogger(), new ExpiredIdempotencyRecordCleanupOptions());

        var start = () => service.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("expires_at").And.Contain("AddBlueprintIdempotencyRecords()");
    }

    [Fact]
    public async Task Starting_on_a_store_whose_records_are_not_conjoined_fails_naming_the_fix()
    {
        var store = Substitute.For<IDocumentStore>();
        store.Options.Returns(new StoreOptions());
        using var service = Service(store, new RecordingLogger(), new ExpiredIdempotencyRecordCleanupOptions());

        var start = () => service.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not conjoined").And.Contain("AddBlueprintIdempotencyRecords");
    }

    private static DocumentStore StoreWithUnreachableDatabase()
    {
        var options = new StoreOptions();
        options.Connection("Host=127.0.0.1;Port=1;Database=blueprint_unused;Timeout=1;Pooling=false");
        options.AddBlueprintIdempotencyRecords();

        return new DocumentStore(options);
    }

    private static IDocumentStore StoreWithConjoinedRecords()
    {
        var options = new StoreOptions();
        options.AddBlueprintIdempotencyRecords();

        var store = Substitute.For<IDocumentStore>();
        store.Options.Returns(options);

        return store;
    }

    private static ExpiredIdempotencyRecordCleanupService Service(IDocumentStore store, ILogger<ExpiredIdempotencyRecordCleanupService> logger, ExpiredIdempotencyRecordCleanupOptions options)
    {
        var scopeFactory = new ServiceCollection().AddSingleton(store).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new ExpiredIdempotencyRecordCleanupService(scopeFactory, Options.Create(options), logger);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was never met.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class RecordingLogger : ILogger<ExpiredIdempotencyRecordCleanupService>
    {
        private readonly List<(LogLevel Level, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, Exception? Exception)> Errors
        {
            get
            {
                lock (this._entries)
                {
                    return this._entries.Where(static entry => entry.Level == LogLevel.Error).ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (this._entries)
            {
                this._entries.Add((logLevel, exception));
            }
        }
    }
}
