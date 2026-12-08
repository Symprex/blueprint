using System.Collections.Concurrent;
using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Rebus;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Testing;
using Microsoft.Extensions.DependencyInjection;
using Rebus.Bus;
using Rebus.Messages;
using Rebus.Retry.Simple;
using Rebus.Timeouts;
using Rebus.Transport;
using Rebus.Transport.InMem;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #206: an operation delivered as a Rebus message is in the inbox of an app that registers an
/// <see cref="IMessageInbox"/>. Its message id is recorded in the inbox with the pipeline's own save, and a redelivery
/// of the same id to the same queue is acknowledged and dropped without running the handler (ADR 0004).
/// </summary>
/// <remarks>
/// Each test runs a real bus on the in-memory transport, through <c>AddBlueprintRebus</c>, the real
/// <see cref="BlueprintApiActivator"/> and the generated pipelines of <see cref="IntegrationTestBlueprintApp"/>, with the
/// in-memory inbox. A redelivery is the same message sent again with the same <c>rbs2-msg-id</c>, as an outbox that sends
/// a message twice, or a transport that delivers it twice, gives it.
/// <c>RebusInboxPostgresIntegrationTests</c> proves the same against the Marten store.
/// </remarks>
public sealed class RebusInboxIntegrationTests : IDisposable
{
    private const string InputQueue = "rebus-inbox-tests";
    private const string ErrorQueue = "error";

    private static readonly DateTimeOffset _start = new(2030, 6, 1, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(30);

    private readonly InMemNetwork _network = new();
    private readonly RebusInboxProbe _probe = new();
    private readonly AdjustableTimeProvider _time = new(_start);
    private readonly RecordingTimeoutManager _timeoutManager = new();

    private ServiceProvider? _services;

    private IBus Bus => this._services!.GetRequiredService<IBus>();

    private InMemoryMessageInboxEntries Records => this._services!.GetRequiredService<InMemoryMessageInboxEntries>();

    public void Dispose()
    {
        this._services?.Dispose();
    }

    [Fact]
    public async Task A_redelivered_message_is_acknowledged_and_dropped_without_running_its_handler()
    {
        this.StartBus();
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(1, "the redelivery is dropped before its handler");
        this._network.GetCount(ErrorQueue).Should().Be(0, "a dropped redelivery is acknowledged, not failed");
    }

    [Fact]
    public async Task A_dropped_redelivery_is_not_audited_as_its_handled_delivery_was()
    {
        var audit = new CountingAuditSink();
        this.StartBus(services => services.AddSingleton<IAuditSink>(audit));
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(1, "the redelivery is dropped before its handler");
        audit.Recorded(typeof(InboxRebusCommand)).Should().Be(1, "only the delivery that ran the handler is an execution to audit");
    }

    [Fact]
    public async Task The_message_id_is_recorded_with_the_handlers_save_and_kept_for_seven_days_by_default()
    {
        this.StartBus();
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);
        await this.SendMarkerAndWaitAsync();

        var record = this.Records.Committed.Should().ContainSingle().Subject;
        record.Id.Should().Be(MessageInboxEntry.CreateId(InputQueue, messageId));
        record.HandledAt.Should().Be(_start);
        record.ExpiresAt.Should().Be(_start.AddDays(7));
    }

    [Fact]
    public async Task A_message_with_another_id_is_handled()
    {
        this.StartBus();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(Guid.NewGuid().ToString()));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(Guid.NewGuid().ToString()));
        await this.WaitForAsync(() => this._probe.Handled >= 2);

        this._probe.Handled.Should().Be(2);
    }

    [Fact]
    public async Task An_operation_marked_NoRebusInbox_is_handled_again_when_redelivered()
    {
        this.StartBus();
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new NoInboxRebusCommand(), WithMessageId(messageId));
        await this.Bus.SendLocal(new NoInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(2, "the opt-out runs the handler again");
        this.Records.Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_records_retention_is_counted_from_when_the_handler_succeeded_not_from_the_lookup()
    {
        // A handler that takes longer than the retention would otherwise write a record that had already expired, and an
        // immediate redelivery would run it again.
        this.StartBus(static services => services.Configure<RebusInboxOptions>(static o => o.Retention = TimeSpan.FromHours(1)));
        this._probe.OnHandled = () => this._time.Advance(TimeSpan.FromHours(2));
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);
        await this.SendMarkerAndWaitAsync();
        this._probe.OnHandled = null;

        var record = this.Records.Committed.Should().ContainSingle().Subject;
        record.HandledAt.Should().Be(_start.AddHours(2));
        record.ExpiresAt.Should().Be(_start.AddHours(3));

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(1, "the redelivery straight after the slow handler is dropped");
    }

    [Fact]
    public async Task A_redelivery_after_the_configured_retention_is_handled_again()
    {
        this.StartBus(static services => services.Configure<RebusInboxOptions>(static o => o.Retention = TimeSpan.FromHours(1)));
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);
        await this.SendMarkerAndWaitAsync();

        this.Records.Committed.Should().ContainSingle().Which.ExpiresAt.Should().Be(_start.AddHours(1));

        this._time.Advance(TimeSpan.FromMinutes(59));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(1, "within the retention the redelivery is dropped");

        this._time.Advance(TimeSpan.FromMinutes(1));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 2);
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(2, "once the id has expired the message is handled again");
        this.Records.Committed.Should().ContainSingle().Which.ExpiresAt.Should().Be(_start.AddHours(2), "the expired record is replaced");
    }

    [Fact]
    public async Task A_delivery_whose_handler_fails_records_nothing_so_the_retry_runs_it()
    {
        this.StartBus(maxDeliveryAttempts: 2);
        var messageId = Guid.NewGuid().ToString();
        this._probe.FailNext = 1;

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 1);
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(2, "Rebus's own retry runs the failed delivery again");
        this._network.GetCount(ErrorQueue).Should().Be(0);
        this.Records.Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_deferred_message_is_handled_when_it_comes_back_although_it_keeps_its_id()
    {
        this.StartBus();
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new DeferringInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);

        this._probe.Handled.Should().Be(2, "a deferral is the handler asking to be run again, not a redelivery");
        this._timeoutManager.Deferrals.Should().ContainSingle().Which[Headers.MessageId].Should().Be(messageId);
    }

    [Fact]
    public async Task An_app_without_a_message_inbox_has_no_inbox()
    {
        this.StartBus(registerInbox: false);
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);

        (this._network.GetNextOrNull(ErrorQueue)?.Headers.GetValueOrDefault(Headers.ErrorDetails)).Should().BeNull();
        this._probe.Handled.Should().Be(2);
    }

    [Fact]
    public async Task An_app_with_an_idempotency_store_but_no_message_inbox_has_no_inbox()
    {
        this.StartBus(static services => services.AddInMemoryIdempotencyStore(), registerInbox: false);
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);

        this._probe.Handled.Should().Be(2, "an idempotency store answers repeated requests; only a message inbox drops a redelivery");
        this._services!.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty("the store holds no message ids");
    }

    [Fact]
    public async Task A_retention_that_is_not_positive_fails_the_delivery()
    {
        this.StartBus(static services => services.Configure<RebusInboxOptions>(static o => o.Retention = TimeSpan.Zero));

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(Guid.NewGuid().ToString()));
        await this.WaitForAsync(() => this._network.GetCount(ErrorQueue) > 0);

        this._network.GetCount(ErrorQueue).Should().Be(1);
        this._probe.Handled.Should().Be(0);
    }

    [Fact]
    public async Task A_message_id_that_looks_like_a_deferred_copys_key_is_not_taken_for_one()
    {
        // The key of a deferred copy adds its defer count to the id. Joined as they are, the copy of "order" deferred once and
        // a message whose own id is "order#defer-1" would share a key, and whichever came second would be dropped.
        this.StartBus();
        var deferredCopy = new Dictionary<string, string> { [Headers.MessageId] = "order", [Headers.DeferCount] = "1" };

        await this.Bus.SendLocal(new InboxRebusCommand(), deferredCopy);
        await this.WaitForAsync(() => this._probe.Committed >= 1);
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId("order#defer-1"));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(2, "two different messages are each handled");
        this.Records.Committed.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_nested_commands_save_does_not_mark_the_message_handled_when_the_root_then_fails()
    {
        // The nested command saves the unit of work the root shares. A record added before the root's handler ran would be
        // committed by that save, and the retry of the root's failure would be dropped, its work never finished.
        this.StartBus(maxDeliveryAttempts: 2);
        this._probe.FailNext = 1;
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new NestingInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);
        await this.SendMarkerAndWaitAsync();

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(2, "the retry of the root's failure runs it again");
        this.Records.Committed.Should().ContainSingle("the retry that succeeded recorded the message");
    }

    [Fact]
    public async Task A_handlers_own_save_does_not_mark_the_message_handled_when_the_handler_then_fails()
    {
        this.StartBus(maxDeliveryAttempts: 2);
        this._probe.FailNext = 1;
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new SavingInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 2);
        await this.SendMarkerAndWaitAsync();

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(2, "the retry of the handler's failure runs it again");
    }

    [Fact]
    public async Task A_delivery_whose_handler_defers_its_message_is_not_recorded_so_a_redelivery_of_it_runs_again()
    {
        // The deferred copy is sent after the save, outside any outbox. Were the delivery recorded, a copy lost after that
        // save would leave the message dropped on redelivery and its work never done; unrecorded, the redelivery defers again.
        this.StartBus();
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new DeferringInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Committed >= 2);
        await this.SendMarkerAndWaitAsync();

        this.Records.Committed.Should().ContainSingle("only the deferred copy, which completed the work, is recorded")
            .Which.Id.Should().EndWith("#defer-1");

        await this.Bus.SendLocal(new DeferringInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Handled >= 3);

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(3, "the deferring delivery recorded nothing, so its redelivery is handled");
    }

    [Fact]
    public async Task Without_an_outbox_a_delivery_whose_send_fails_after_the_save_is_not_dropped_on_its_retry()
    {
        // With no outbox enlisted, what the handler sends goes to the transport only after the save has committed. Had the
        // save committed an inbox record, a send that then failed would leave the retry dropped and the message never sent.
        this.StartBus(maxDeliveryAttempts: 2, enlistOutbox: false);
        this._probe.FailNextSend = true;
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new SendingInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Sent >= 1);
        await this.SendMarkerAndWaitAsync();

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(2, "the retry of the failed send runs the handler again");
        this._probe.Sent.Should().Be(1, "the message the failed send lost is sent by the retry");
        this.Records.Committed.Should().BeEmpty("with no outbox enlisted, a delivery's sends are not durable, so it is not recorded");
    }

    [Fact]
    public async Task A_delivery_whose_handler_enqueues_a_background_task_is_not_recorded_so_a_failed_dispatch_is_retried()
    {
        // Background tasks are dispatched after the save. Had the save committed an inbox record, a dispatch that then
        // failed would leave the retry dropped and the task never dispatched.
        this.StartBus(maxDeliveryAttempts: 2, blueprint: static b => b.AddBackgroundTaskScheduleProvider<InboxTaskScheduleProvider>());
        this._probe.FailNextDispatch = true;
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new EnqueuingInboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Dispatched >= 1);

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(2, "the retry of the failed dispatch runs the handler again");
        this._probe.Dispatched.Should().Be(1, "the task the failed dispatch lost is dispatched by the retry");
        this.Records.Committed.Should().BeEmpty("a delivery whose tasks are dispatched after the save is not recorded");
    }

    [Fact]
    public async Task A_delivery_in_a_scope_with_a_message_outbox_that_may_hold_messages_is_not_recorded_so_a_failed_commit_is_retried()
    {
        // The pipeline commits an IMessageOutbox after the save. Had the save committed an inbox record, a commit that then
        // failed would leave the retry dropped and the outbox's messages never sent.
        this.StartBus(static services => services.AddScoped<Blueprint.Messaging.IMessageOutbox, FailingMessageOutbox>(), maxDeliveryAttempts: 2);
        this._probe.FailNextDispatch = true;
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.WaitForAsync(() => this._probe.Dispatched >= 1);

        this.ErrorDetails().Should().BeNull();
        this._probe.Handled.Should().Be(2, "the retry of the failed outbox commit runs the handler again");
        this._probe.Dispatched.Should().Be(1, "the retry's outbox commit succeeds");
        this.Records.Committed.Should().BeEmpty("an outbox that cannot say it is empty may hold messages it commits after the save");
    }

    [Fact]
    public async Task A_delivery_whose_message_outbox_says_it_holds_nothing_is_recorded()
    {
        this.StartBus(static services => services.AddScoped<Blueprint.Messaging.IMessageOutbox, EmptyMessageOutbox>());
        var messageId = Guid.NewGuid().ToString();

        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.Bus.SendLocal(new InboxRebusCommand(), WithMessageId(messageId));
        await this.SendMarkerAndWaitAsync();

        this._probe.Handled.Should().Be(1, "the redelivery is dropped");
        this.Records.Committed.Should().ContainSingle();
    }

    private string? ErrorDetails()
    {
        return this._network.GetNextOrNull(ErrorQueue)?.Headers.GetValueOrDefault(Headers.ErrorDetails);
    }

    private static Dictionary<string, string> WithMessageId(string messageId)
    {
        return new Dictionary<string, string> { [Headers.MessageId] = messageId };
    }

    /// <summary>
    /// Sends a marker after the message under test and waits for it: one worker handles one message at a time, so once the
    /// marker is handled the message before it has been, or dropped. Waited for after a save, it is also the point the
    /// in-memory inbox has committed that save's entries, which it does only once the save returns.
    /// </summary>
    private async Task SendMarkerAndWaitAsync()
    {
        var markers = this._probe.Markers;

        await this.Bus.SendLocal(new InboxMarkerRebusCommand());
        await this.WaitForAsync(() => this._probe.Markers > markers);

        this._probe.Markers.Should().Be(markers + 1, "the marker must have been handled for this to prove anything");
    }

    private void StartBus(Action<IServiceCollection>? configure = null, bool registerInbox = true, int maxDeliveryAttempts = 1, bool enlistOutbox = true, Action<BlueprintServiceBuilder>? blueprint = null)
    {
        var services = new ServiceCollection().AddLogging();

        services.AddSingleton(this._probe);
        services.AddSingleton<TimeProvider>(this._time);
        services.AddScoped<IUnitOfWork, ProbeUnitOfWork>();

        if (enlistOutbox)
        {
            services.AddScoped<IRebusTransactionEnlistment, StandInOutbox>();
        }

        if (registerInbox)
        {
            services.AddInMemoryMessageInbox();
        }

        configure?.Invoke(services);

        services.AddBlueprintRebusConsumer(static _ => { });
        services.AddBlueprintRebus((_, configurer) => configurer
            .Transport(t => t.UseInMemoryTransport(this._network, InputQueue))
            .Timeouts(t => t.Register(_ => this._timeoutManager))
            .Options(o =>
            {
                o.RetryStrategy(maxDeliveryAttempts: maxDeliveryAttempts);
                o.SetNumberOfWorkers(1);
                o.SetMaxParallelism(1);
                o.Decorate<ITransport>(c => new SendFailingTransport(c.Get<ITransport>(), this._probe));
            }));
        services.AddIntegrationTestBlueprintApi(blueprint);

        this._services = services.BuildServiceProvider();

        this._services.GetRequiredService<IntegrationTestBlueprintAppExecutor>();
        this._services.StartRebus();
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + _waitLimit;

        while (!condition() && this._network.GetCount(ErrorQueue) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    /// <summary>A unit of work that counts its saves as the commits of the handlers that ran in its scope.</summary>
    private sealed class ProbeUnitOfWork(RebusInboxProbe probe) : IUnitOfWork
    {
        private bool _handled;

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            if (probe.TakeHandledInScope())
            {
                this._handled = true;
            }

            if (this._handled)
            {
                probe.RecordCommit();
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>An audit sink that counts the executions it is given, by operation type.</summary>
    private sealed class CountingAuditSink : IAuditSink
    {
        private readonly ConcurrentDictionary<Type, int> _recorded = new();

        public int Recorded(Type operationType)
        {
            return this._recorded.GetValueOrDefault(operationType);
        }

        public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
        {
            this._recorded.AddOrUpdate(context.Operation.GetType(), 1, static (_, count) => count + 1);

            return Task.CompletedTask;
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by)
        {
            this._now += by;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return this._now;
        }
    }

    /// <summary>
    /// Fails the first send of <see cref="InboxSentRebusCommand"/> once asked to, as a transport that is down would: when the
    /// transaction it was sent in commits, after the save, which is when Rebus's own transports send.
    /// </summary>
    private sealed class SendFailingTransport(ITransport inner, RebusInboxProbe probe) : ITransport
    {
        public string Address => inner.Address;

        public void CreateQueue(string address)
        {
            inner.CreateQueue(address);
        }

        public Task Send(string destinationAddress, TransportMessage message, ITransactionContext context)
        {
            if (message.Headers.GetValueOrDefault(Headers.Type, string.Empty).Contains(nameof(InboxSentRebusCommand), StringComparison.Ordinal)
                && probe.TakeFailNextSend())
            {
                context.OnCommit(static _ => Task.FromException(new InvalidOperationException("The transport is down, as the test asked.")));

                return Task.CompletedTask;
            }

            return inner.Send(destinationAddress, message, context);
        }

        public Task<TransportMessage> Receive(ITransactionContext context, CancellationToken cancellationToken)
        {
            return inner.Receive(context, cancellationToken);
        }
    }

    /// <summary>A timeout manager that records each deferral and hands it back as due at its next poll.</summary>
    private sealed class RecordingTimeoutManager : ITimeoutManager
    {
        private readonly ConcurrentQueue<DueMessage> _pending = new();

        public ConcurrentQueue<Dictionary<string, string>> Deferrals { get; } = new();

        public Task Defer(DateTimeOffset approximateDueTime, Dictionary<string, string> headers, byte[] body)
        {
            this.Deferrals.Enqueue(new Dictionary<string, string>(headers));
            this._pending.Enqueue(new DueMessage(headers, body, static () => Task.CompletedTask));

            return Task.CompletedTask;
        }

        public Task<DueMessagesResult> GetDueMessages()
        {
            var due = new List<DueMessage>();

            while (this._pending.TryDequeue(out var message))
            {
                due.Add(message);
            }

            return Task.FromResult(new DueMessagesResult(due, static () => Task.CompletedTask));
        }
    }
}

/// <summary>Records what the handlers of the inbox tests' messages did.</summary>
public sealed class RebusInboxProbe
{
    private int _handled;
    private int _committed;
    private int _markers;
    private int _failNext;
    private int _handledInScope;
    private int _sent;
    private int _dispatched;
    private int _failNextDispatch;
    private int _failNextSend;

    /// <summary>Gets or sets what a handler runs as it records its run.</summary>
    public Action? OnHandled { get; set; }

    /// <summary>Gets how many times a handler ran.</summary>
    public int Handled => Volatile.Read(ref this._handled);

    /// <summary>Gets how many saves followed a handler that ran.</summary>
    public int Committed => Volatile.Read(ref this._committed);

    /// <summary>Gets how many markers were handled.</summary>
    public int Markers => Volatile.Read(ref this._markers);

    /// <summary>Sets how many of the next handler runs throw.</summary>
    public int FailNext
    {
        set => Volatile.Write(ref this._failNext, value);
    }

    /// <summary>Records a handler run, throwing when it is one of those set to fail.</summary>
    public void RecordHandled()
    {
        this.OnHandled?.Invoke();
        Interlocked.Increment(ref this._handled);

        if (Interlocked.Decrement(ref this._failNext) >= 0)
        {
            throw new InvalidOperationException("The handler failed, as the test asked.");
        }

        Interlocked.Exchange(ref this._handledInScope, 1);
    }

    /// <summary>Gets how many background tasks were dispatched.</summary>
    public int Dispatched => Volatile.Read(ref this._dispatched);

    /// <summary>Sets whether the next dispatch of a background task fails.</summary>
    public bool FailNextDispatch
    {
        set => Volatile.Write(ref this._failNextDispatch, value ? 1 : 0);
    }

    /// <summary>Records a dispatch, failing it when one was set to fail.</summary>
    public void RecordDispatch()
    {
        if (Interlocked.Exchange(ref this._failNextDispatch, 0) == 1)
        {
            throw new InvalidOperationException("The task store is down, as the test asked.");
        }

        Interlocked.Increment(ref this._dispatched);
    }

    /// <summary>Gets how many <see cref="InboxSentRebusCommand"/>s were received.</summary>
    public int Sent => Volatile.Read(ref this._sent);

    /// <summary>Sets whether the next send of an <see cref="InboxSentRebusCommand"/> fails.</summary>
    public bool FailNextSend
    {
        set => Volatile.Write(ref this._failNextSend, value ? 1 : 0);
    }

    /// <summary>Takes whether the next send is to fail.</summary>
    /// <returns>Whether it is.</returns>
    public bool TakeFailNextSend()
    {
        return Interlocked.Exchange(ref this._failNextSend, 0) == 1;
    }

    /// <summary>Records an <see cref="InboxSentRebusCommand"/> received.</summary>
    public void RecordSent()
    {
        Interlocked.Increment(ref this._sent);
    }

    /// <summary>Records a marker.</summary>
    public void RecordMarker()
    {
        Interlocked.Increment(ref this._markers);
    }

    /// <summary>Records a save that followed a handler run.</summary>
    public void RecordCommit()
    {
        Interlocked.Increment(ref this._committed);
    }

    /// <summary>Takes whether a handler ran since the last save, as one worker runs one message at a time.</summary>
    /// <returns>Whether one did.</returns>
    public bool TakeHandledInScope()
    {
        return Interlocked.Exchange(ref this._handledInScope, 0) == 1;
    }
}

/// <summary>A message in the inbox.</summary>
public partial class InboxRebusCommand : ICommand
{
    public static void Handle(InboxRebusCommand operation, RebusInboxProbe probe)
    {
        probe.RecordHandled();
    }
}

/// <summary>A message taken out of the inbox.</summary>
[NoRebusInbox]
public partial class NoInboxRebusCommand : ICommand
{
    public static void Handle(NoInboxRebusCommand operation, RebusInboxProbe probe)
    {
        probe.RecordHandled();
    }
}

/// <summary>A message in the inbox whose handler defers it on its first delivery.</summary>
public partial class DeferringInboxRebusCommand : ICommand
{
    public static Task HandleAsync(DeferringInboxRebusCommand operation, IBus bus, RebusInboxProbe probe)
    {
        probe.RecordHandled();

        return probe.Handled == 1
            ? bus.Advanced.TransportMessage.Defer(TimeSpan.FromMinutes(5))
            : Task.CompletedTask;
    }
}

/// <summary>A message sent after another, to know that the other has been handled or dropped.</summary>
[NoRebusInbox]
public partial class InboxMarkerRebusCommand : ICommand
{
    public static void Handle(InboxMarkerRebusCommand operation, RebusInboxProbe probe)
    {
        probe.RecordMarker();
    }
}

/// <summary>A message in the inbox whose handler runs a nested command, which saves, before it records its own run.</summary>
public partial class NestingInboxRebusCommand : ICommand
{
    public static async Task HandleAsync(NestingInboxRebusCommand operation, ApiOperationContext context, BlueprintAppExecutor executor, RebusInboxProbe probe)
    {
        var nested = await executor.ExecuteAsync(context.CreateNested(new NestedSavingInboxCommand(), skipAuthorisation: true));

        if (nested is UnhandledExceptionResult { Exception: { } exception })
        {
            throw exception;
        }

        probe.RecordHandled();
    }
}

/// <summary>A command run nested, whose pipeline saves the unit of work it shares with its root.</summary>
public partial class NestedSavingInboxCommand : ICommand
{
    public static void Handle(NestedSavingInboxCommand operation)
    {
    }
}

/// <summary>A message in the inbox whose handler saves the unit of work itself before it records its own run.</summary>
public partial class SavingInboxRebusCommand : ICommand
{
    public static async Task HandleAsync(SavingInboxRebusCommand operation, IUnitOfWork unitOfWork, RebusInboxProbe probe)
    {
        await unitOfWork.SaveChangesAsync(CancellationToken.None);

        probe.RecordHandled();
    }
}

/// <summary>A message in the inbox whose handler sends another message.</summary>
public partial class SendingInboxRebusCommand : ICommand
{
    public static Task HandleAsync(SendingInboxRebusCommand operation, IBus bus, RebusInboxProbe probe)
    {
        probe.RecordHandled();

        return bus.SendLocal(new InboxSentRebusCommand());
    }
}

/// <summary>The message <see cref="SendingInboxRebusCommand"/> sends.</summary>
[NoRebusInbox]
public partial class InboxSentRebusCommand : ICommand
{
    public static void Handle(InboxSentRebusCommand operation, RebusInboxProbe probe)
    {
        probe.RecordSent();
    }
}

/// <summary>
/// Stands in for an app's outbox: an enlistment that does nothing, so the transaction counts as one an outbox is enlisted in
/// and the inbox is on. These tests send nothing that an outbox would hold.
/// </summary>
public sealed class StandInOutbox : IRebusTransactionEnlistment
{
    /// <inheritdoc />
    public ValueTask EnlistAsync(ITransactionContext transactionContext, IServiceProvider services, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}

/// <summary>A message in the inbox whose handler enqueues a background task.</summary>
public partial class EnqueuingInboxRebusCommand : ICommand
{
    public static void Handle(EnqueuingInboxRebusCommand operation, Blueprint.Tasks.IBackgroundTaskScheduler scheduler, RebusInboxProbe probe)
    {
        probe.RecordHandled();
        scheduler.Enqueue(new InboxBackgroundTask());
    }
}

/// <summary>The background task <see cref="EnqueuingInboxRebusCommand"/> enqueues.</summary>
public partial class InboxBackgroundTask : Blueprint.Tasks.IBackgroundTask
{
    public static void Handle(InboxBackgroundTask task)
    {
    }
}

/// <summary>Dispatches background tasks into the probe, failing one when asked, as a task store that is down would.</summary>
public sealed class InboxTaskScheduleProvider(RebusInboxProbe probe) : Blueprint.Tasks.IBackgroundTaskScheduleProvider
{
    /// <inheritdoc />
    public Task<string> EnqueueAsync(Blueprint.Tasks.BackgroundTaskEnvelope envelope)
    {
        probe.RecordDispatch();

        return Task.FromResult("job");
    }

    /// <inheritdoc />
    public Task<string> ScheduleAsync(Blueprint.Tasks.BackgroundTaskEnvelope envelope, TimeSpan delay)
    {
        return this.EnqueueAsync(envelope);
    }

    /// <inheritdoc />
    public Task<string> EnqueueChildAsync(Blueprint.Tasks.BackgroundTaskEnvelope envelope, string parentId, Blueprint.Tasks.BackgroundTaskContinuationOptions options)
    {
        return this.EnqueueAsync(envelope);
    }
}

/// <summary>An <see cref="Blueprint.Messaging.IMessageOutbox"/> whose commit fails once when asked to, and cannot say what it holds.</summary>
public sealed class FailingMessageOutbox(RebusInboxProbe probe) : Blueprint.Messaging.IMessageOutbox
{
    /// <inheritdoc />
    public Task CommitAsync(CancellationToken cancellationToken)
    {
        probe.RecordDispatch();

        return Task.CompletedTask;
    }
}

/// <summary>An <see cref="Blueprint.Messaging.IMessageOutbox"/> that holds nothing and says so.</summary>
public sealed class EmptyMessageOutbox : Blueprint.Messaging.IMessageOutbox, Blueprint.Messaging.IMessageOutboxBuffer
{
    /// <inheritdoc />
    public bool HasPendingMessages => false;

    /// <inheritdoc />
    public Task CommitAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
