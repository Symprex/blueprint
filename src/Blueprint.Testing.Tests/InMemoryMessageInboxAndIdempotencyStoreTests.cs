using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Messaging;
using Blueprint.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.Testing.Tests;

/// <summary>
/// An app that registers both in-memory stores, in either order, gets both written by the one save: each wraps the unit of
/// work registered before it, so both are in the save chain. Each store's guard used to accept only its own wrapper as the
/// outermost unit of work, so whichever was registered first refused every write.
/// </summary>
public class InMemoryMessageInboxAndIdempotencyStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_both_stores_registered_in_either_order_one_save_writes_an_inbox_entry_and_an_idempotency_record(bool inboxFirst)
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork, NoOpUnitOfWork>();

        if (inboxFirst)
        {
            services.AddInMemoryMessageInbox();
            services.AddInMemoryIdempotencyStore();
        }
        else
        {
            services.AddInMemoryIdempotencyStore();
            services.AddInMemoryMessageInbox();
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IMessageInbox>().MarkHandled(new MessageInboxEntry
        {
            Id = MessageInboxEntry.CreateId("orders", "message-1"),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", "key-1"),
            StatusCode = 200,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        provider.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().ContainSingle();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_unit_of_work_registered_after_both_stores_still_makes_each_refuse_a_write()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork, NoOpUnitOfWork>();
        services.AddInMemoryMessageInbox();
        services.AddInMemoryIdempotencyStore();
        services.AddScoped<IUnitOfWork, NoOpUnitOfWork>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var mark = () => scope.ServiceProvider.GetRequiredService<IMessageInbox>().MarkHandled(new MessageInboxEntry { Id = "orders/message-1" });
        var add = () => scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(new IdempotencyRecord { Id = "CreateWidget/user-1/key-1" });

        mark.Should().Throw<InvalidOperationException>().WithMessage("*AddInMemoryMessageInbox*");
        add.Should().Throw<InvalidOperationException>().WithMessage("*AddInMemoryIdempotencyStore*");
    }

    private sealed class NoOpUnitOfWork : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
