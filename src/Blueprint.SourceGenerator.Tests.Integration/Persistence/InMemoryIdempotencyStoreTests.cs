using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Tenancy;
using Blueprint.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Persistence;

/// <summary>
/// Issue #203: the in-memory idempotency store holds to the store's contract as the Marten store does. A record is written by
/// its unit of work's save, with the change, or not at all; one another request committed first makes that save throw
/// <see cref="ConcurrencyConflictException"/>, which <c>[RetryOn("db-concurrency-conflict")]</c> reruns; an expired one is replaced;
/// and each tenant's records are its own (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
public class InMemoryIdempotencyStoreTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_record_is_found_only_once_the_unit_of_work_that_added_it_has_saved()
    {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();

        // Added before the scope has resolved its unit of work, as a caller other than the pipeline may.
        store.Add(Record("key-1"));

        (await store.FindAsync("CreateWidget", "user-1", "key-1")).Should().BeNull("an uncommitted record is not seen");

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        (await store.FindAsync("CreateWidget", "user-1", "key-1"))!.RequestHash.Should().Be("hash-1");
        provider.GetRequiredService<SaveLog>().Entries.Should().Equal("save");
    }

    [Fact]
    public async Task Adding_a_record_another_request_committed_makes_the_save_throw_a_concurrency_conflict_and_write_nothing()
    {
        await using var provider = Build();
        await SaveAsync(provider, Record("key-1"));

        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1", hash: "hash-2"));

        var save = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        (await save.Should().ThrowAsync<ConcurrencyConflictException>()).Which.InnerException.Should().NotBeNull();
        provider.GetRequiredService<SaveLog>().Entries.Count(static e => e == "save").Should().Be(1, "the change is not saved without its record");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.RequestHash.Should().Be("hash-1");
    }

    [Fact]
    public async Task Two_records_with_one_id_in_one_unit_of_work_clash_as_two_inserts_would()
    {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        store.Add(Record("key-1"));
        store.Add(Record("key-1", hash: "hash-2"));

        var save = () => unitOfWork.SaveChangesAsync();

        await save.Should().ThrowAsync<ConcurrencyConflictException>();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_fails_commits_none_of_its_records()
    {
        await using var provider = Build(log => log.Failure = new InvalidOperationException("The database is down."));
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1"));

        var save = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("The database is down.");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_record_whose_committed_one_has_expired_replaces_it()
    {
        // A record stops counting at its ExpiresAt: from then a repeat of its key is run again, and its record replaces it.
        await using var provider = Build();
        await SaveAsync(provider, Record("key-1", expiresAt: _now));

        await SaveAsync(provider, Record("key-1", hash: "hash-2", expiresAt: _now.AddHours(24)));

        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.RequestHash.Should().Be("hash-2");
    }

    [Fact]
    public async Task A_record_whose_committed_one_has_a_moment_left_still_clashes()
    {
        await using var provider = Build();
        await SaveAsync(provider, Record("key-1", expiresAt: _now.AddTicks(1)));

        var save = () => SaveAsync(provider, Record("key-1", hash: "hash-2"));

        await save.Should().ThrowAsync<ConcurrencyConflictException>();
    }

    [Fact]
    public async Task Each_tenant_has_records_of_its_own()
    {
        await using var provider = Build();
        var tenants = provider.GetRequiredService<ITenantAccessor>();

        tenants.Current = "tenant-a";
        await SaveAsync(provider, Record("key-1"));

        tenants.Current = "tenant-b";
        await using (var scope = provider.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().FindAsync("CreateWidget", "user-1", "key-1")).Should().BeNull();
        }

        await SaveAsync(provider, Record("key-1", hash: "hash-2"));

        var records = provider.GetRequiredService<InMemoryIdempotencyRecords>();
        records.Find("tenant-a", "CreateWidget/user-1/key-1")!.RequestHash.Should().Be("hash-1");
        records.Find("tenant-b", "CreateWidget/user-1/key-1")!.RequestHash.Should().Be("hash-2");
    }

    [Fact]
    public async Task The_apps_unit_of_work_is_still_begun_and_disposed_with_its_scope()
    {
        await using var provider = Build();

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(new object(), new ApiOperationDescriptor(typeof(object), "Anything", "test"));
        }

        provider.GetRequiredService<SaveLog>().Entries.Should().Equal("begin", "dispose");
    }

    [Fact]
    public async Task With_no_unit_of_work_registered_the_one_registered_in_its_place_commits_the_records()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(_now));
        services.AddInMemoryIdempotencyStore();
        await using var provider = services.BuildServiceProvider();

        await SaveAsync(provider, Record("key-1"));

        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task Registering_the_store_twice_wraps_the_unit_of_work_once()
    {
        // Wrapped twice, the outer save would wait for the commit the inner one holds.
        await using var provider = Build(configure: static services => services.AddInMemoryIdempotencyStore());

        await SaveAsync(provider, Record("key-1")).WaitAsync(TimeSpan.FromSeconds(10));

        provider.GetRequiredService<SaveLog>().Entries.Count(static e => e == "save").Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_unit_of_work_registered_after_the_store_makes_adding_a_record_throw_rather_than_lose_it()
    {
        await using var provider = Build(configure: static services => services.AddScoped<IUnitOfWork, LoggingUnitOfWork>());
        await using var scope = provider.CreateAsyncScope();

        var add = () => scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1"));

        add.Should().Throw<InvalidOperationException>().WithMessage("*AddInMemoryIdempotencyStore*");
    }

    private static IdempotencyRecord Record(string key, string hash = "hash-1", DateTimeOffset? expiresAt = null)
    {
        return new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", key),
            RequestHash = hash,
            StatusCode = 200,
            CreatedAt = _now,
            ExpiresAt = expiresAt ?? _now.AddHours(24),
        };
    }

    private static async Task SaveAsync(ServiceProvider provider, IdempotencyRecord record)
    {
        await using var scope = provider.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(record);
        await unitOfWork.SaveChangesAsync();
    }

    private static ServiceProvider Build(Action<SaveLog>? log = null, Action<IServiceCollection>? configure = null)
    {
        var saveLog = new SaveLog();
        log?.Invoke(saveLog);

        var services = new ServiceCollection();
        services.AddSingleton(saveLog);
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(_now));
        services.AddSingleton<ITenantAccessor, AsyncLocalTenantAccessor>();
        services.AddScoped<IUnitOfWork, LoggingUnitOfWork>();
        services.AddInMemoryIdempotencyStore();
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    /// <summary>What the app's unit of work was asked to do.</summary>
    private sealed class SaveLog
    {
        public List<string> Entries { get; } = [];

        public Exception? Failure { get; set; }
    }

    private sealed class LoggingUnitOfWork(SaveLog log) : IUnitOfWork, IDisposable
    {
        public ValueTask BeginAsync(object operation, ApiOperationDescriptor descriptor, CancellationToken cancellationToken = default)
        {
            log.Entries.Add("begin");
            return ValueTask.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (log.Failure is { } failure)
            {
                return Task.FromException(failure);
            }

            log.Entries.Add("save");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            log.Entries.Add("dispose");
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}
