using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.MessageInbox;
using Blueprint.Messaging;
using Marten;
using Marten.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #206, with no database: <c>AddMartenMessageInbox()</c> registers the inbox on its own, apart from any idempotency
/// store, with a conjoined, expiry-indexed document and its clean-up; and an inbox whose entries would not be kept apart by
/// tenant refuses to be used (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// <see cref="MartenMessageInboxPostgresTests"/> proves the inbox's contract against a real PostgreSQL.
/// </remarks>
public class MartenMessageInboxTests
{
    [Fact]
    public async Task AddMartenMessageInbox_registers_the_inbox_and_its_hourly_clean_up_and_no_idempotency_store()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDocumentSession>(_ => throw new InvalidOperationException("Not resolved here."));
        services.AddMartenMessageInbox();

        services.Should().Contain(static d => d.ServiceType == typeof(IMessageInbox));
        services.Should().NotContain(static d => d.ServiceType == typeof(IIdempotencyStore), "the inbox does not depend on, or register, an idempotency store");
        services.Should().Contain(static d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ExpiredMessageInboxEntryCleanupService));

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ExpiredMessageInboxEntryCleanupOptions>>().Value;
        options.Interval.Should().Be(TimeSpan.FromHours(1));
        options.Enabled.Should().BeTrue();

        var storeOptions = NewOptions();

        foreach (var configure in provider.GetServices<IConfigureMarten>())
        {
            configure.Configure(provider, storeOptions);
        }

        using IDocumentStore store = new DocumentStore(storeOptions);
        var mapping = store.Options.FindOrResolveDocumentType(typeof(MessageInboxEntry));
        mapping.TenancyStyle.Should().Be(TenancyStyle.Conjoined);
        mapping.IndexesFor("expires_at").Should().NotBeEmpty("expired entries are found by it, to be replaced or deleted");
    }

    [Fact]
    public void Calling_AddMartenMessageInbox_twice_registers_the_inbox_and_its_clean_up_once()
    {
        var services = new ServiceCollection();
        services.AddMartenMessageInbox();
        services.AddMartenMessageInbox();

        services.Should().ContainSingle(static d => d.ServiceType == typeof(IMessageInbox));
        services.Should().ContainSingle(static d => d.ImplementationType == typeof(ExpiredMessageInboxEntryCleanupService));
    }

    [Fact]
    public async Task An_inbox_whose_entries_would_not_be_kept_apart_by_tenant_refuses_to_look_up_or_mark_one()
    {
        using var store = new DocumentStore(NewOptions());
        await using var session = store.LightweightSession("tenant-a");
        var inbox = new MartenMessageInbox(session, TimeProvider.System);

        var lookUp = () => inbox.HasHandledAsync("orders", "message-1").AsTask();
        var mark = () => inbox.MarkHandled(new MessageInboxEntry { Id = MessageInboxEntry.CreateId("orders", "message-1") });

        (await lookUp.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddBlueprintMessageInboxEntries()*");
        mark.Should().Throw<InvalidOperationException>().WithMessage("*AddBlueprintMessageInboxEntries()*");
        session.PendingChanges.Operations().Should().BeEmpty();
    }

    [Fact]
    public void An_entry_id_keeps_a_queue_and_key_that_contain_its_separator_apart_from_another_pair()
    {
        MessageInboxEntry.CreateId("orders/a", "b").Should().NotBe(MessageInboxEntry.CreateId("orders", "a/b"));
        MessageInboxEntry.CreateId("orders", "a/b").Should().Be("orders/a%2Fb");
    }

    private static StoreOptions NewOptions()
    {
        var options = new StoreOptions();

        // Never connected to: building the store and opening a session touch no database.
        options.Connection("Host=localhost;Database=blueprint_unused");

        return options;
    }
}
