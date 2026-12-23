using AwesomeAssertions;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Testing;
using Microsoft.Extensions.DependencyInjection;
using Rebus.Bus;
using Rebus.Handlers;
using Rebus.Messages;
using Rebus.Retry.Simple;
using Rebus.Transport;
using Rebus.Transport.InMem;

namespace Blueprint.Rebus.Tests;

/// <summary>
/// Issue #206: a message handled by plain <see cref="IHandleMessages{TMessage}"/> is in the inbox of an app that registers
/// an <see cref="IMessageInbox"/>. Its id is recorded with the unit of work save that <see cref="BlueprintApiActivator"/>
/// makes on commit, and a redelivery of the same id to the same queue is acknowledged without running the handlers
/// (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// A real bus on the in-memory transport, configured through <c>AddBlueprintRebus</c>, with the in-memory inbox. A
/// redelivery is the same message sent again with the same <c>rbs2-msg-id</c>.
/// </remarks>
public sealed class PlainHandlerInboxTests : IDisposable
{
    private const string InputQueue = "plain-handler-inbox-tests";
    private const string ErrorQueue = "error";

    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(30);

    private readonly InMemNetwork _network = new();
    private readonly HandledLog _log = new();

    private ServiceProvider? _services;

    private IBus Bus => this._services!.GetRequiredService<IBus>();

    public void Dispose()
    {
        this._services?.Dispose();
    }

    [Fact]
    public async Task A_redelivered_message_is_acknowledged_without_running_its_handlers()
    {
        this.StartBus(static services =>
        {
            services.AddScoped<IHandleMessages<InboxMessage>, FirstHandler>();
            services.AddScoped<IHandleMessages<InboxMessage>, SecondHandler>();
        });
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Should().Equal("first", "second", "marker");
        this.ErrorDetails().Should().BeNull("a dropped redelivery is acknowledged, not failed");

        var record = this._services!.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().ContainSingle().Subject;
        record.Id.Should().Be(MessageInboxEntry.CreateId(InputQueue, messageId), "the record is keyed by the queue the message was received from");
    }

    [Fact]
    public async Task A_message_whose_handler_is_marked_NoRebusInbox_is_handled_again()
    {
        this.StartBus(static services =>
        {
            services.AddScoped<IHandleMessages<InboxMessage>, FirstHandler>();
            services.AddScoped<IHandleMessages<InboxMessage>, OptedOutHandler>();
        });
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Should().Equal("first", "opted-out", "first", "opted-out", "marker");
    }

    [Fact]
    public async Task Without_an_outbox_a_redelivered_message_is_handled_again()
    {
        // Without an outbox the handlers' sends go to the transport after the save, so a record committed by it could
        // outlive sends that then failed; the inbox is off, and a redelivery runs as before.
        this.StartBus(static services => services.AddScoped<IHandleMessages<InboxMessage>, FirstHandler>(), enlistOutbox: false);
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Should().Equal("first", "first", "marker");
        this._services!.GetRequiredService<InMemoryMessageInboxEntries>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_whose_type_is_marked_NoRebusInbox_is_handled_again()
    {
        this.StartBus(static services => services.AddScoped<IHandleMessages<OptedOutMessage>, OptedOutMessageHandler>());
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new OptedOutMessage(), WithMessageId(messageId));
        await this.Bus.SendLocal(new OptedOutMessage(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Should().Equal("opted-out-message", "opted-out-message", "marker");
    }

    [Fact]
    public async Task A_delivery_whose_handler_fails_records_nothing_so_its_retry_runs_the_handlers()
    {
        this._log.FailNext = 1;
        this.StartBus(static services => services.AddScoped<IHandleMessages<InboxMessage>, FirstHandler>(), maxDeliveryAttempts: 2);
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._log.Entries.Count(static e => e == "first") >= 2);

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Count(static e => e == "first").Should().Be(2, "the failed delivery recorded nothing, its retry ran and recorded, and the redelivery after it is dropped");
        this.ErrorDetails().Should().BeNull();
    }

    [Fact]
    public async Task A_handlers_own_save_does_not_mark_the_message_handled_when_the_handler_then_fails()
    {
        // A record added before the handlers ran would be committed by the handler's own save, and the retry dropped.
        this._log.FailNext = 1;
        this.StartBus(static services => services.AddScoped<IHandleMessages<InboxMessage>, SavingHandler>(), maxDeliveryAttempts: 2);
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxMessage(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._log.Entries.Count(static e => e == "saving") >= 2);
        await this.SendMarkerAndWaitAsync();

        this._log.Entries.Count(static e => e == "saving").Should().Be(2, "the retry of the handler's failure runs it again");
        this.ErrorDetails().Should().BeNull();
    }

    private static Dictionary<string, string> WithMessageId(string messageId)
    {
        return new Dictionary<string, string> { [Headers.MessageId] = messageId };
    }

    private string? ErrorDetails()
    {
        return this._network.GetNextOrNull(ErrorQueue)?.Headers.GetValueOrDefault(Headers.ErrorDetails);
    }

    /// <summary>One worker handles one message at a time, so once the marker is handled every message before it has been.</summary>
    private async Task SendMarkerAndWaitAsync()
    {
        var markers = this._log.Entries.Count(static e => e == "marker");

        await this.Bus.SendLocal(new MarkerMessage());
        await this.WaitForAsync(() => this._log.Entries.Count(static e => e == "marker") > markers);

        this._log.Entries.Count(static e => e == "marker").Should().Be(markers + 1, "the marker, sent after every delivery the test checks, must have been handled");
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + _waitLimit;

        while (!condition() && this._network.GetCount(ErrorQueue) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private void StartBus(Action<IServiceCollection> configure, int maxDeliveryAttempts = 1, bool enlistOutbox = true)
    {
        var services = new ServiceCollection().AddLogging();

        // An empty app, so every message type takes the plain (non-operation) handler path.
        services.AddSingleton(new BlueprintApp());
        services.AddSingleton(new BlueprintRebusConfiguration());
        services.AddSingleton(this._log);
        services.AddScoped<HandlerRan>();
        services.AddScoped<IUnitOfWork, NothingToSaveUnitOfWork>();
        services.AddInMemoryMessageInbox();

        // Stands in for an app's outbox, so the inbox is on: these handlers send nothing an outbox would hold.
        if (enlistOutbox)
        {
            services.AddScoped<IRebusTransactionEnlistment, StandInOutbox>();
        }

        services.AddScoped<IHandleMessages<MarkerMessage>, MarkerHandler>();

        configure(services);

        services.AddBlueprintRebus((_, configurer) => configurer
            .Transport(t => t.UseInMemoryTransport(this._network, InputQueue))
            .Options(o =>
            {
                o.RetryStrategy(maxDeliveryAttempts: maxDeliveryAttempts);
                o.SetNumberOfWorkers(1);
                o.SetMaxParallelism(1);
            }));

        this._services = services.BuildServiceProvider();
        this._services.StartRebus();
    }

    public sealed class InboxMessage;

    [NoRebusInbox]
    public sealed class OptedOutMessage;

    public sealed class MarkerMessage;

    private sealed class HandledLog
    {
        private readonly List<string> _entries = [];
        private int _failNext;

        public int FailNext
        {
            set => this._failNext = value;
        }

        public List<string> Entries
        {
            get
            {
                lock (this._entries)
                {
                    return [.. this._entries];
                }
            }
        }

        public void Note(string entry)
        {
            lock (this._entries)
            {
                this._entries.Add(entry);
            }
        }

        public void Add(string entry)
        {
            lock (this._entries)
            {
                this._entries.Add(entry);
            }

            if (Interlocked.Decrement(ref this._failNext) >= 0)
            {
                throw new InvalidOperationException("The handler failed, as the test asked.");
            }
        }
    }

    /// <summary>Whether a handler ran in the delivery's scope.</summary>
    private sealed class HandlerRan
    {
        public bool Value { get; set; }
    }

    /// <summary>
    /// Saves nothing, but logs a save of a scope no handler ran in: a dropped delivery, which must not save, or a save that
    /// failed there would fail a delivery already handled.
    /// </summary>
    private sealed class StandInOutbox : IRebusTransactionEnlistment
    {
        public ValueTask EnlistAsync(ITransactionContext transactionContext, IServiceProvider services, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NothingToSaveUnitOfWork(HandlerRan ran, HandledLog log) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!ran.Value)
            {
                log.Note("save-of-a-dropped-delivery");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FirstHandler(HandledLog log, HandlerRan ran) : IHandleMessages<InboxMessage>
    {
        public Task Handle(InboxMessage message)
        {
            ran.Value = true;
            log.Add("first");

            return Task.CompletedTask;
        }
    }

    private sealed class SavingHandler(HandledLog log, HandlerRan ran, IUnitOfWork unitOfWork) : IHandleMessages<InboxMessage>
    {
        public async Task Handle(InboxMessage message)
        {
            ran.Value = true;
            await unitOfWork.SaveChangesAsync();
            log.Add("saving");
        }
    }

    private sealed class SecondHandler(HandledLog log, HandlerRan ran) : IHandleMessages<InboxMessage>
    {
        public Task Handle(InboxMessage message)
        {
            ran.Value = true;
            log.Add("second");

            return Task.CompletedTask;
        }
    }

    [NoRebusInbox]
    private sealed class OptedOutHandler(HandledLog log, HandlerRan ran) : IHandleMessages<InboxMessage>
    {
        public Task Handle(InboxMessage message)
        {
            ran.Value = true;
            log.Add("opted-out");

            return Task.CompletedTask;
        }
    }

    private sealed class OptedOutMessageHandler(HandledLog log, HandlerRan ran) : IHandleMessages<OptedOutMessage>
    {
        public Task Handle(OptedOutMessage message)
        {
            ran.Value = true;
            log.Add("opted-out-message");

            return Task.CompletedTask;
        }
    }

    [NoRebusInbox]
    private sealed class MarkerHandler(HandledLog log, HandlerRan ran) : IHandleMessages<MarkerMessage>
    {
        public Task Handle(MarkerMessage message)
        {
            ran.Value = true;
            log.Add("marker");

            return Task.CompletedTask;
        }
    }
}
