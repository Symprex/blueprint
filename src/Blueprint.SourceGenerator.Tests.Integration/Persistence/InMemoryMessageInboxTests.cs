using AwesomeAssertions;
using Blueprint.Messaging;
using Blueprint.Persistence;
using Blueprint.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Persistence;

/// <summary>
/// The in-memory message inbox holds to the store's contract as the Marten inbox does: an entry is written by its unit of
/// work's save, with the change, or not at all, and one another delivery committed first makes that save throw
/// <see cref="ConcurrencyConflictException"/> before the change is written (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
public class InMemoryMessageInboxTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Marking_a_message_another_delivery_committed_makes_the_save_throw_a_concurrency_conflict_and_write_nothing()
    {
        await using var provider = Build();
        await SaveAsync(provider, Entry("message-1"));

        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IMessageInbox>().MarkHandled(Entry("message-1", expiresAt: _now.AddDays(2)));

        var save = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        (await save.Should().ThrowAsync<ConcurrencyConflictException>()).Which.InnerException.Should().NotBeNull();
        provider.GetRequiredService<SaveLog>().Saves.Should().Be(1, "the change is not saved without its entry");
        provider.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().ContainSingle()
            .Which.ExpiresAt.Should().Be(_now.AddDays(1), "the entry committed first stands");
    }

    [Fact]
    public async Task Two_entries_with_one_id_in_one_unit_of_work_clash_as_two_inserts_would_and_write_nothing()
    {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var inbox = scope.ServiceProvider.GetRequiredService<IMessageInbox>();

        inbox.MarkHandled(Entry("message-1"));
        inbox.MarkHandled(Entry("message-1", expiresAt: _now.AddDays(2)));

        var save = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        await save.Should().ThrowAsync<ConcurrencyConflictException>();
        provider.GetRequiredService<SaveLog>().Saves.Should().Be(0, "the change is not saved without its entries");
        provider.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_fails_commits_none_of_its_entries()
    {
        await using var provider = Build(static log => log.Failure = new InvalidOperationException("The database is down."));
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IMessageInbox>().MarkHandled(Entry("message-1"));

        var save = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("The database is down.");
        provider.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().BeEmpty();
    }

    private static MessageInboxEntry Entry(string messageId, DateTimeOffset? expiresAt = null)
    {
        return new MessageInboxEntry
        {
            Id = MessageInboxEntry.CreateId("input", messageId),
            HandledAt = _now,
            ExpiresAt = expiresAt ?? _now.AddDays(1),
        };
    }

    private static async Task SaveAsync(ServiceProvider provider, MessageInboxEntry entry)
    {
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IMessageInbox>().MarkHandled(entry);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
    }

    private static ServiceProvider Build(Action<SaveLog>? log = null)
    {
        var saveLog = new SaveLog();
        log?.Invoke(saveLog);

        var services = new ServiceCollection();
        services.AddSingleton(saveLog);
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(_now));
        services.AddScoped<IUnitOfWork, CountingUnitOfWork>();
        services.AddInMemoryMessageInbox();

        return services.BuildServiceProvider();
    }

    /// <summary>What the app's unit of work was asked to do.</summary>
    private sealed class SaveLog
    {
        public int Saves { get; set; }

        public Exception? Failure { get; set; }
    }

    private sealed class CountingUnitOfWork(SaveLog log) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (log.Failure is { } failure)
            {
                return Task.FromException(failure);
            }

            log.Saves++;
            return Task.CompletedTask;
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
