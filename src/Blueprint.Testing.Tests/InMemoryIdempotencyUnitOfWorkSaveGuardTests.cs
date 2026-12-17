using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.Testing.Tests;

/// <summary>
/// The unit of work <see cref="InMemoryIdempotencyStoreServiceCollectionExtensions.AddInMemoryIdempotencyStore"/> registers
/// reports an idempotency record added after its save, which no save then writes, as <c>MartenUnitOfWork</c> does for one
/// queued on its session. It used to ask only the app's unit of work, which had nothing queued, so the record was lost silently.
/// </summary>
public class InMemoryIdempotencyUnitOfWorkSaveGuardTests
{
    [Fact]
    public async Task A_record_added_after_the_save_is_reported()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await unitOfWork.SaveChangesAsync();
        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1"));

        unitOfWork.Should().BeAssignableTo<IUnitOfWorkSaveGuard>()
            .Which.Invoking(static guard => guard.ThrowIfChangedSinceSave())
            .Should().Throw<InvalidOperationException>().WithMessage("*idempotency record*after*save*");
    }

    [Fact]
    public async Task A_record_added_before_the_save_is_written_and_not_reported()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1"));
        await unitOfWork.SaveChangesAsync();

        ((IUnitOfWorkSaveGuard)unitOfWork).Invoking(static guard => guard.ThrowIfChangedSinceSave()).Should().NotThrow();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_record_added_with_no_save_made_yet_is_not_reported()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(Record("key-1"));

        ((IUnitOfWorkSaveGuard)scope.ServiceProvider.GetRequiredService<IUnitOfWork>())
            .Invoking(static guard => guard.ThrowIfChangedSinceSave()).Should().NotThrow();
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork, NoOpUnitOfWork>();
        services.AddInMemoryIdempotencyStore();

        return services.BuildServiceProvider();
    }

    private static IdempotencyRecord Record(string key)
    {
        return new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", key),
            StatusCode = 200,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
    }

    private sealed class NoOpUnitOfWork : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
