using AwesomeAssertions;
using Blueprint.Marten.MessageInbox;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Rebus;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Rebus.Bus;
using Rebus.Handlers;
using Rebus.Messages;
using Rebus.Retry.Simple;
using Rebus.Routing.TypeBased;
using Rebus.Transport;
using Rebus.Transport.InMem;

namespace Blueprint.Marten.Rebus.Tests;

/// <summary>
/// Issue #206, end to end against a real PostgreSQL: a plain handler that stores a document and sends a message through an
/// app's own Marten outbox is in the inbox. The message id is inserted into the handler's own session, so the
/// document, the outbox row and the id commit together, and a redelivery stores and sends nothing (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// <para>
/// The outbox is the one <see cref="OutboxDrainPostgresTests"/> uses to stand in for an app's own: a transport decorator that
/// holds a send in an enlisted transaction, an enlistment that records the transaction, and a drain listener that writes
/// the held messages as outbox rows during the save. A message the outbox later sends keeps its <c>rbs2-msg-id</c>, so a
/// receiver's inbox drops it if the outbox sends it twice.
/// </para>
/// <para>
/// They need a database, so they are <see cref="PostgresFactAttribute"/>s.
/// </para>
/// </remarks>
public class PlainHandlerInboxPostgresTests
{
    private const string QueueA = "inbox-orders-a";
    private const string QueueB = "inbox-orders-b";

    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(30);

    [PostgresFact]
    public async Task A_redelivered_message_stores_and_sends_nothing_and_its_id_commits_with_the_first_change()
    {
        await using var database = await PostgresTestStore.CreateAsync(static o => o.AddBlueprintMessageInboxEntries());
        var network = new InMemNetwork();
        var recorder = new Recorder();
        database.Store.Options.AddBlueprintOutboxListener(new DrainListener(database.OutboxTable));
        await using var endpoint = StartEndpoint(database, network, QueueA, recorder);
        var messageId = Guid.NewGuid().ToString();

        await endpoint.Bus.SendLocal(new PlaceOrder("ORD-1"), WithMessageId(messageId));
        await WaitForAsync(network, () => recorder.Completed >= 1);
        await endpoint.Bus.SendLocal(new PlaceOrder("ORD-1"), WithMessageId(messageId));
        await WaitForAsync(network, () => recorder.Completed >= 2);

        ErrorDetails(network).Should().BeNull();
        recorder.HandlerRuns.Should().Be(1, "the redelivery is dropped before the handler");
        (await database.ReadOutboxIdsAsync()).Should().Equal("ORD-1-placed");
        (await OrderIdsAsync(database)).Should().Equal("ORD-1");
        (await RecordIdsAsync(database)).Should().Equal(MessageInboxEntry.CreateId(QueueA, messageId));
    }

    [PostgresFact]
    public async Task One_id_delivered_to_two_queues_is_handled_once_by_each()
    {
        await using var database = await PostgresTestStore.CreateAsync(static o => o.AddBlueprintMessageInboxEntries());
        var network = new InMemNetwork();
        var recorderA = new Recorder();
        var recorderB = new Recorder();
        database.Store.Options.AddBlueprintOutboxListener(new DrainListener(database.OutboxTable));
        await using var endpointA = StartEndpoint(database, network, QueueA, recorderA);
        await using var endpointB = StartEndpoint(database, network, QueueB, recorderB);
        var messageId = Guid.NewGuid().ToString();

        await endpointA.Bus.SendLocal(new PlaceOrder("ORD-A"), WithMessageId(messageId));
        await endpointA.Bus.Advanced.Routing.Send(QueueB, new PlaceOrder("ORD-B"), WithMessageId(messageId));
        await WaitForAsync(network, () => recorderA.Completed >= 1 && recorderB.Completed >= 1);

        ErrorDetails(network).Should().BeNull();
        recorderA.HandlerRuns.Should().Be(1);
        recorderB.HandlerRuns.Should().Be(1, "the id is keyed by the queue it was received from, as a published event reaches each subscriber");
        (await OrderIdsAsync(database)).Should().Equal("ORD-A", "ORD-B");
        (await RecordIdsAsync(database)).Should().BeEquivalentTo(
            MessageInboxEntry.CreateId(QueueA, messageId),
            MessageInboxEntry.CreateId(QueueB, messageId));
    }

    private static Endpoint StartEndpoint(PostgresTestStore database, InMemNetwork network, string queue, Recorder recorder)
    {
        network.CreateQueue("orders-placed");

        var services = new ServiceCollection().AddLogging();

        // An empty app, so the message takes the plain (non-operation) handler path.
        services.AddSingleton(new BlueprintApp());
        services.AddSingleton(new BlueprintRebusConfiguration());
        services.AddSingleton(recorder);
        services.AddSingleton(TimeProvider.System);
        services.AddBlueprintMarten();
        services.AddScoped<IDocumentSession>(_ => database.Store.LightweightSession());
        services.AddScoped<IMessageInbox, MartenMessageInbox>();
        services.AddScoped<EnlistedTransaction>();
        services.AddScoped<IRebusTransactionEnlistment, OutboxEnlistment>();
        services.AddScoped<IHandleMessages<PlaceOrder>, PlaceOrderHandler>();
        services.AddBlueprintRebus((_, configurer) => configurer
            .Transport(t => t.UseInMemoryTransport(network, queue))
            .Routing(static r => r.TypeBased().Map<OrderPlaced>("orders-placed"))
            .Options(static o =>
            {
                o.RetryStrategy(maxDeliveryAttempts: 1);
                o.SetNumberOfWorkers(1);
                o.SetMaxParallelism(1);
                o.Decorate<ITransport>(static c => new OutboxTransport(c.Get<ITransport>()));
            }));

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        provider.StartRebus();

        return new Endpoint(provider);
    }

    private static Dictionary<string, string> WithMessageId(string messageId)
    {
        return new Dictionary<string, string> { [Headers.MessageId] = messageId };
    }

    private static string? ErrorDetails(InMemNetwork network)
    {
        return network.GetNextOrNull("error")?.Headers.GetValueOrDefault(Headers.ErrorDetails);
    }

    private static async Task WaitForAsync(InMemNetwork network, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + _waitLimit;

        while (!condition() && network.GetCount("error") == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // A wait that ended on its deadline, or on a failed delivery, proves nothing about the deliveries it waited for.
        // Counted, not read: reading a failed delivery takes it off the error queue, where the caller asserts there is none.
        condition().Should().BeTrue("every delivery waited for must have completed ({0} in the error queue)", network.GetCount("error"));
    }

    private static async Task<IReadOnlyList<string>> OrderIdsAsync(PostgresTestStore database)
    {
        await using var query = database.Store.QuerySession();

        var orders = await query.Query<OrderDocument>().ToListAsync();

        return orders.Select(static o => o.Id).Order(StringComparer.Ordinal).ToList();
    }

    private static async Task<IReadOnlyList<string>> RecordIdsAsync(PostgresTestStore database)
    {
        await using var query = database.Store.QuerySession();

        var records = await query.Query<MessageInboxEntry>().ToListAsync();

        return records.Select(static r => r.Id).ToList();
    }

    /// <summary>A message the handler handles.</summary>
    /// <param name="OrderId">The order placed.</param>
    public sealed record PlaceOrder(string OrderId);

    /// <summary>The message the handler sends.</summary>
    /// <param name="OrderId">The order placed.</param>
    public sealed record OrderPlaced(string OrderId);

    /// <summary>An order the handler stores.</summary>
    public sealed class OrderDocument
    {
        /// <summary>Gets or sets the id.</summary>
        public string Id { get; set; } = string.Empty;
    }

    private sealed class Endpoint(ServiceProvider provider) : IAsyncDisposable
    {
        public IBus Bus => provider.GetRequiredService<IBus>();

        public ValueTask DisposeAsync()
        {
            return provider.DisposeAsync();
        }
    }

    private sealed class Recorder
    {
        private int _handlerRuns;
        private int _completed;

        public int HandlerRuns => Volatile.Read(ref this._handlerRuns);

        /// <summary>Gets how many deliveries have finished, handled or dropped.</summary>
        public int Completed => Volatile.Read(ref this._completed);

        public void RecordHandlerRun()
        {
            Interlocked.Increment(ref this._handlerRuns);
        }

        public void RecordCompleted()
        {
            Interlocked.Increment(ref this._completed);
        }
    }

    /// <summary>The transaction an outbox is enlisted in, kept in the scope for the drain.</summary>
    private sealed class EnlistedTransaction
    {
        public ITransactionContext? Transaction { get; set; }
    }

    /// <summary>Enlists the outbox, and records when the delivery's transaction ends, handled or dropped.</summary>
    private sealed class OutboxEnlistment(EnlistedTransaction enlisted, Recorder recorder) : IRebusTransactionEnlistment
    {
        public ValueTask EnlistAsync(ITransactionContext transactionContext, IServiceProvider services, CancellationToken cancellationToken)
        {
            transactionContext.Items[OutboxTransport.HeldKey] = new List<TransportMessage>();
            enlisted.Transaction = transactionContext;

            transactionContext.OnDisposed(_ => recorder.RecordCompleted());

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Holds a send in an enlisted transaction instead of sending it; sends anything else.</summary>
    private sealed class OutboxTransport(ITransport inner) : ITransport
    {
        public const string HeldKey = "test-outbox-held";

        public string Address => inner.Address;

        public void CreateQueue(string address)
        {
            inner.CreateQueue(address);
        }

        public Task Send(string destinationAddress, TransportMessage message, ITransactionContext context)
        {
            if (context.Items.TryGetValue(HeldKey, out var held))
            {
                ((List<TransportMessage>)held).Add(message);

                return Task.CompletedTask;
            }

            return inner.Send(destinationAddress, message, context);
        }

        public Task<TransportMessage> Receive(ITransactionContext context, CancellationToken cancellationToken)
        {
            return inner.Receive(context, cancellationToken);
        }
    }

    /// <summary>Writes the messages held in the enlisted transaction as outbox rows, during the save.</summary>
    private sealed class DrainListener(string outboxTable) : DocumentSessionListenerBase
    {
        public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            var transaction = MartenScopeAccessor.Current?.GetService<EnlistedTransaction>()?.Transaction;

            if (transaction is null || !transaction.Items.TryGetValue(OutboxTransport.HeldKey, out var held))
            {
                return Task.CompletedTask;
            }

            var messages = (List<TransportMessage>)held;

            foreach (var message in messages)
            {
                session.QueueSqlCommand(
                    $"insert into {outboxTable} (id, body) values (?, ?)",
                    message.Headers[Headers.MessageId],
                    message.Headers[Headers.Type]);
            }

            messages.Clear();

            return Task.CompletedTask;
        }
    }

    private sealed class PlaceOrderHandler(IDocumentSession session, IBus bus, Recorder recorder) : IHandleMessages<PlaceOrder>
    {
        public async Task Handle(PlaceOrder message)
        {
            recorder.RecordHandlerRun();

            session.Store(new OrderDocument { Id = message.OrderId });

            // A fixed id, so the row can be asserted on.
            await bus.Send(new OrderPlaced(message.OrderId), new Dictionary<string, string> { [Headers.MessageId] = message.OrderId + "-placed" });
        }
    }
}
