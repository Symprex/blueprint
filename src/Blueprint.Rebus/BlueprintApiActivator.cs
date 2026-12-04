using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Microsoft.Extensions.DependencyInjection;
using Rebus.Activation;
using Rebus.Bus;
using Rebus.Handlers;
using Rebus.Pipeline;
using Rebus.Transport;

namespace Blueprint.Rebus;

/// <summary>
/// A <see cref="IHandlerActivator" /> that enables integration of a Blueprint pipeline with
/// Rebus, in that any operations that are registered in the given <see cref="BlueprintAppExecutor" />
/// will be executed through the generated pipeline when received as Rebus messages.
/// </summary>
/// <remarks>
/// <para>
/// Each message type is resolved to a <see cref="BlueprintApp.FindOperation"/> descriptor once
/// and then cached. A fresh DI scope is created per-message to match the Blueprint execution model.
/// </para>
/// <para>
/// For an operation, that scope lives inside the cached handler's <c>Handle</c>. For any other message, the
/// <see cref="IHandleMessages{TMessage}"/> registered in DI are resolved from a scope owned by the Rebus
/// transaction context, because Rebus calls <c>Handle</c> after <see cref="GetHandlers{TMessage}"/> has returned.
/// That scope, and every scoped dependency of those handlers, is disposed when Rebus disposes the transaction
/// context: after the handlers, and after whichever commit or rollback and ack or nack callbacks Rebus runs for
/// the outcome, whether the message succeeded or not.
/// </para>
/// <para>
/// The <see cref="Persistence.IUnitOfWork"/> of that scope, when one is registered, is saved when Rebus commits the
/// transaction, so the writes those handlers made through it are persisted exactly when the delivery succeeds. The
/// background tasks they enqueued through the scope's <see cref="Tasks.IBackgroundTaskScheduler"/> are released straight
/// after that save, and never for a delivery that failed.
/// </para>
/// <para>
/// When a unit of work is registered the transaction is also enlisted in the consumer's <see cref="IRebusTransactionEnlistment"/>s,
/// so a copy of the message that a handler defers or forwards through the <see cref="IBus"/> that <c>AddBlueprintRebus</c>
/// registers is sent in a transaction of its own instead, after the save, and only for a delivery that succeeds
/// (<see cref="IncomingMessageCopyTransaction"/>): an outbox would need the database to hold it, which may well be why the
/// message is being deferred.
/// </para>
/// </remarks>
public sealed class BlueprintApiActivator : IContainerAdapter
{
    private const string InboxCheckedKey = "blueprint-rebus-inbox-checked";

    private readonly ConcurrentDictionary<Type, object> _typesToHandler = new();
    private readonly IServiceProvider _serviceProvider;
    private readonly BlueprintApp _app;

    /// <summary>
    /// Initializes a new instance of the <see cref="BlueprintApiActivator"/> class.
    /// </summary>
    /// <param name="serviceProvider">The root service provider used for scope creation.</param>
    public BlueprintApiActivator(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        this._serviceProvider = serviceProvider;
        this._app = serviceProvider.GetRequiredService<BlueprintApp>();
    }

    /// <summary>
    /// Gets or sets the address of the queue this activator's bus receives from, which the Rebus inbox keys a handled
    /// message's record by, so one id delivered to several queues is handled once by each (<see cref="RebusInbox"/>).
    /// </summary>
    /// <remarks>
    /// <c>AddBlueprintRebus</c> sets it from the bus's transport as the bus is made. A consumer that configures Rebus with
    /// this activator itself sets it, or every queue's records share one caller, <c>unknown</c>.
    /// </remarks>
    public string? InputQueueAddress { get; set; }

    /// <inheritdoc/>
    public Task<IEnumerable<IHandleMessages<TMessage>>> GetHandlers<TMessage>(
        TMessage message,
        ITransactionContext transactionContext)
    {
        if (this._app.TryFindOperation(typeof(TMessage), out var descriptor))
        {
            var desc = descriptor;

            // Blueprint operation — use cached pipeline handler
            return (Task<IEnumerable<IHandleMessages<TMessage>>>)this._typesToHandler.GetOrAdd(
                typeof(TMessage),
                static (key, state) =>
                {
                    // Tag the descriptor as a Rebus message and hide from HTTP exposure. A subscribed message was marked as the
                    // app was made (RebusMessageDescriptorConvention); this marks any other operation delivered.
                    RebusMessageDescriptorConvention.MarkAsMessage(state.desc);

                    var singleHandler = (IHandleMessages<TMessage>)Activator
                        .CreateInstance(
                            typeof(BlueprintHandler<>).MakeGenericType(key),
                            state.sp,
                            state.activator)!;

                    return Task.FromResult<IEnumerable<IHandleMessages<TMessage>>>([singleHandler]);
                },
                (sp: this._serviceProvider, desc, activator: this));
        }

        return this.GetPlainHandlersAsync<TMessage>(transactionContext);
    }

    /// <summary>
    /// Resolves the plain <see cref="IHandleMessages{TMessage}"/> for a message that is not a Blueprint operation, from a
    /// fresh DI scope owned by the message's transaction.
    /// </summary>
    /// <remarks>
    /// The order in which this registers with the transaction is what an outbox depends on: the scope's disposal first,
    /// so nothing that follows can leak it; then the unit of work save, followed in the same callback by the release of
    /// the background tasks, as the first commit callback; then the consumer's <see cref="IRebusTransactionEnlistment"/>s,
    /// so any commit callback they add runs after the save and the release; and all of it before a handler runs, so
    /// before a handler first sends.
    /// </remarks>
    private async Task<IEnumerable<IHandleMessages<TMessage>>> GetPlainHandlersAsync<TMessage>(ITransactionContext transactionContext)
    {
        // Rebus calls Handle only after this method has returned, so the scope cannot end here: the transaction context
        // owns it, and it ends when Rebus disposes that context, after the handlers and the callbacks for the outcome have
        // run.
        var scope = this._serviceProvider.CreateAsyncScope();

        // Registered before resolving, so a handler or enlistment that fails cannot leak what was already resolved.
        transactionContext.OnDisposed(_ => DisposeHandlerScope(scope));

        // Registered before any handler runs, so it precedes the commit callback the transport registers when a handler
        // first sends: the handlers' writes are persisted, and the background tasks they enqueued released, before the
        // messages announcing them go out.
        //
        // This save is never taken back. When a handler fails and second-level retries are on, Rebus discards the
        // first-level sends and dispatches the failed message again in the same transaction context, but this callback,
        // and the failed handler's unsaved writes and enqueued tasks in its scope, stay registered: if that dispatch
        // succeeded, the commit would save them and release the tasks. It cannot today only because the second-level
        // dispatch asks for the handlers of Rebus's internal FailedMessageWrapper<TMessage>, which resolution by exact
        // type never finds, so that dispatch fails and nothing commits. A polymorphic resolver (Autofac's contravariant
        // resolution, say) that answered it with an IHandleMessages<IFailed<TMessage>> would make it commit, saving the
        // failed handler's writes.
        var cancellationToken = MessageContext.Current?.IncomingStepContext.Load<CancellationToken>() ?? CancellationToken.None;
        var inbox = new PlainHandlerInbox();
        transactionContext.OnCommit(_ => SaveAndReleaseAsync(scope.ServiceProvider, cancellationToken, inbox, transactionContext));

        // Only when a unit of work will be saved in this transaction: an outbox enlisted where nothing is saved would
        // never be written.
        if (IsUnitOfWorkRegistered(scope.ServiceProvider))
        {
            await RebusTransactionEnlistment.EnlistAsync(transactionContext, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);

            // The outbox is enlisted in the message's own transaction, so a copy of the message that a handler defers or forwards
            // is sent in one of its own, past the outbox, once this one commits (IncomingMessageAwareBus). Attached after the
            // enlistments, so that it is sent after the save and their commit callbacks.
            IncomingMessageCopyTransaction.Attach(transactionContext);
        }

        var handlers = scope.ServiceProvider.GetServices<IHandleMessages<TMessage>>().ToList();

        // Looked up after the enlistments, before any handler runs; the record is added only in the commit callback, once the
        // handlers have succeeded, so a save one of them makes on its own cannot commit it. Once per transaction: a
        // second-level retry dispatches the failed message again in the same transaction.
        if (handlers.Count > 0
            && MessageContext.Current is { } messageContext
            && RebusTransactionEnlistment.IsEnlisted(transactionContext)
            && transactionContext.Items.TryAdd(InboxCheckedKey, true)
            && !IsOutOfInbox(typeof(TMessage), handlers))
        {
            var lookup = await RebusInbox.LookUpAsync(scope.ServiceProvider, messageContext.Headers, this.InputQueueAddress, cancellationToken)
                .ConfigureAwait(false);

            if (lookup.IsDuplicate)
            {
                // Saves nothing and releases nothing: a save that failed here would fail a delivery already handled.
                inbox.Dropped = true;

                // Rebus fails a delivery that no handler is found for, so the dropped one is answered by a handler that does nothing.
                return [DroppedMessageHandler<TMessage>.Instance];
            }

            inbox.Pending = lookup.Pending;
        }

        return handlers;
    }

    /// <summary>
    /// Whether a delivery is out of the inbox: its message type, or one of the plain handlers resolved for it, is marked
    /// <see cref="NoRebusInboxAttribute"/>. The handlers share one transaction, so one record answers for all of them.
    /// </summary>
    private static bool IsOutOfInbox<TMessage>(Type messageType, List<IHandleMessages<TMessage>> handlers)
    {
        return messageType.IsDefined(typeof(NoRebusInboxAttribute), inherit: false)
               || handlers.Exists(static handler => handler.GetType().IsDefined(typeof(NoRebusInboxAttribute), inherit: false));
    }

    private static bool IsUnitOfWorkRegistered(IServiceProvider services)
    {
        return services.GetService<IServiceProviderIsService>() is { } isService
            ? isService.IsService(typeof(Persistence.IUnitOfWork))
            : services.GetService<Persistence.IUnitOfWork>() is not null;
    }

    /// <inheritdoc/>
    public void SetBus(IBus bus)
    {
        var config = this._serviceProvider.GetRequiredService<BlueprintRebusConfiguration>();

        Task.WaitAll(config.SubscribedMessages.Select(bus.Subscribe).ToArray());
    }

    /// <summary>
    /// Ends a plain handler's DI scope from <see cref="ITransactionContext.OnDisposed"/>. That is the only transaction
    /// callback Rebus invokes on every path — a context disposed without a result runs neither its commit nor its ack
    /// callbacks — and it is synchronous, so the asynchronous disposal is waited for here.
    /// </summary>
    /// <remarks>
    /// The scope is disposed asynchronously because a synchronous dispose throws on a scoped service that implements
    /// only <see cref="IAsyncDisposable"/>, leaving it and everything resolved before it undisposed. It runs on the
    /// thread pool so that waiting for it cannot deadlock on a synchronisation context held by whoever disposes the
    /// transaction context, and it completes before that disposal returns. Rebus reports an exception thrown here
    /// through the transaction context's error handling rather than to the handler.
    /// </remarks>
    /// <param name="scope">The scope the message's handlers were resolved from.</param>
    private static void DisposeHandlerScope(AsyncServiceScope scope)
    {
        Task.Run(() => scope.DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Saves a plain handler's DI scope's unit of work, then releases the background tasks its handlers enqueued, from the
    /// received message's first commit callback.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Legacy ran every subscribed message as an operation whose pipeline called
    /// <c>IBackgroundTaskScheduler.RunNowAsync()</c> after it had completed its Rebus scope and saved the Marten session,
    /// in the same <c>try</c>, so a handler or a save that threw released nothing; and its runner matched every operation,
    /// whether or not a session was saved (Signature365 <c>8b40ecc961</c>,
    /// <c>AccessTokenRenewalFailedEventExecutorPipeline.cs:74-82</c>, catch <c>:101-115</c>;
    /// <c>Blueprint.Tasks/BackgroundTaskRunnerMiddleware.cs:21-24</c>). So the tasks are released here with or without a
    /// unit of work, and only once the save has returned: in the one callback, so that a save that throws skips the release
    /// whatever Rebus does with the commit callbacks after a failing one.
    /// </para>
    /// <para>
    /// A generated pipeline orders the same steps the same way: the save, then the flush, then the completion of its Rebus
    /// scope, whose commit callbacks include an enlistment's and the transport's send. Here those callbacks were registered
    /// after this one, or by a handler's first send, so they run after it too. A task provider must therefore not send a
    /// Rebus message: it would join the transaction after an outbox's drain has run in the save.
    /// </para>
    /// <para>
    /// The scheduler is the one resolved from the handlers' own scope, so it holds what they enqueued; none is resolved
    /// when none is registered (<see cref="PipelineHelpers.FlushBackgroundTasksAsync(IServiceProvider)"/>). A release that throws fails the
    /// transaction's completion, as a save that throws does, after the save has committed.
    /// </para>
    /// </remarks>
    /// <param name="services">The service provider of the scope the message's handlers were resolved from.</param>
    /// <param name="cancellationToken">The cancellation token of the delivery.</param>
    /// <param name="inbox">The delivery's inbox outcome: dropped, which saves nothing, or the record to add before the save.</param>
    /// <param name="received">The received message's transaction, which says whether a handler deferred or forwarded it.</param>
    /// <returns>A task that completes when the unit of work has been saved and the enqueued tasks released.</returns>
    private static async Task SaveAndReleaseAsync(IServiceProvider services, CancellationToken cancellationToken, PlainHandlerInbox inbox, ITransactionContext received)
    {
        if (inbox.Dropped)
        {
            return;
        }

        // Straight before the save, so the handlers' own saves never committed it; not when a handler asked for a copy of
        // the message, which is sent after this save, outside any outbox (RebusInbox).
        if (inbox.Pending is { } pending && !RebusInbox.IsCopied(received) && !RebusInbox.HoldsUndispatchedTasks(services))
        {
            pending.Add();
        }

        await SaveHandlerUnitOfWorkAsync(services, cancellationToken).ConfigureAwait(false);
        await PipelineHelpers.FlushBackgroundTasksAsync(services).ConfigureAwait(false);
    }

    /// <summary>
    /// Saves the <see cref="Persistence.IUnitOfWork"/> of a plain handler's DI scope, if one is registered, from
    /// <see cref="ITransactionContext.OnCommit"/>. That is the point at which Rebus has decided the message succeeded:
    /// every handler has returned, and a delivery that failed or was aborted runs no commit callbacks, so nothing is
    /// saved for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Legacy Blueprint ran every subscribed message as an operation whose pipeline saved the unit of work after the
    /// handler, so plain handlers write through an injected session and rely on that save. An operation message is
    /// not saved here: its generated pipeline already saves its own unit of work.
    /// </para>
    /// <para>
    /// The unit of work is resolved from the handlers' own scope, so it is the one they wrote through. A save that
    /// throws fails the transaction's completion, so Rebus treats the delivery as failed and redelivers it.
    /// </para>
    /// <para>
    /// It is a commit callback, not an ack callback, because Rebus acks a delivery it has given up on and moved to the
    /// error queue without committing it. Saving on ack would persist the writes of a handler that threw.
    /// </para>
    /// </remarks>
    /// <param name="services">The service provider of the scope the message's handlers were resolved from.</param>
    /// <param name="cancellationToken">The cancellation token of the delivery.</param>
    /// <returns>A task that completes when the unit of work has been saved, or at once when none is registered.</returns>
    private static Task SaveHandlerUnitOfWorkAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var unitOfWork = services.GetService<Persistence.IUnitOfWork>();

        return unitOfWork is not null
            ? unitOfWork.SaveChangesAsync(cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    /// What the inbox found for a plain handler's delivery, read by its commit callback.
    /// </summary>
    private sealed class PlainHandlerInbox
    {
        /// <summary>Gets or sets a value indicating whether the delivery was dropped as a redelivery.</summary>
        public bool Dropped { get; set; }

        /// <summary>Gets or sets the record to add before the save, or <see langword="null"/> when there is none.</summary>
        public RebusInbox.PendingRecord? Pending { get; set; }
    }

    /// <summary>
    /// Answers a delivery the inbox dropped, doing nothing, so that Rebus acknowledges it.
    /// </summary>
    private sealed class DroppedMessageHandler<T> : IHandleMessages<T>
    {
        public static readonly DroppedMessageHandler<T> Instance = new();

        public Task Handle(T message)
        {
            return Task.CompletedTask;
        }
    }

#pragma warning disable CA1812 // Instantiated via Activator.CreateInstance
    private sealed class BlueprintHandler<T> : IHandleMessages<T>
#pragma warning restore CA1812
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly BlueprintApiActivator _activator;

        public BlueprintHandler(IServiceProvider serviceProvider, BlueprintApiActivator activator)
        {
            this._serviceProvider = serviceProvider;
            this._activator = activator;
        }

        /// <summary>
        /// Handles a Rebus message by creating a scoped Blueprint execution context and
        /// running the message through the generated pipeline. Unless the operation type
        /// is decorated with <see cref="NoRebusTransactionAttribute"/>, execution is wrapped
        /// in a <see cref="RebusTransactionScope"/> so that outgoing messages are batched
        /// and sent only after successful completion.
        /// </summary>
        public async Task Handle(T message)
        {
            var messageContext = MessageContext.Current;
            var cancellationToken = messageContext.IncomingStepContext.Load<CancellationToken>();

            // The scope opened below, and the one the generated pipeline opens, hide this message from Rebus, so it is kept for
            // as long as it is being handled, for what acts on it, such as deferring it (IncomingMessageAwareBus). In this async
            // method, so it never reaches the Rebus step that called it
            using var incomingMessage = IncomingMessageContext.Begin(messageContext, this._activator.InputQueueAddress);

            using var serviceScope = this._serviceProvider.CreateScope();
            var services = serviceScope.ServiceProvider;

            var executor = services.GetRequiredService<BlueprintAppExecutor>();
            var descriptor = executor.App.FindOperation(typeof(T));

            var apiContext = new ApiOperationContext(
                services,
                executor.App,
                descriptor,
                cancellationToken)
            {
                // Replace the default-constructed operation with the actual message instance
                Operation = message!,
            };

            // Store the Rebus message context so pipeline code can access it
            apiContext.Data["MessageContext"] = messageContext;

            // Wrap in Rebus transaction scope unless opted out via [NoRebusTransaction]
            var useTransaction = !typeof(T).IsDefined(typeof(NoRebusTransactionAttribute), inherit: false);

            if (useTransaction)
            {
                using var txnScope = new RebusTransactionScope();

                ThrowIfUnhandled(await executor.ExecuteAsync(apiContext));

                await txnScope.CompleteAsync();
            }
            else
            {
                ThrowIfUnhandled(await executor.ExecuteAsync(apiContext));
            }
        }

        private static void ThrowIfUnhandled(OperationResult result)
        {
            // The result goes no further than here, so nothing else would dispose an upstream response it holds.
            if (result is Blueprint.Http.ProxyResult proxy)
            {
                proxy.DownstreamResponse.Dispose();
            }

            if (result is UnhandledExceptionResult { Exception: { } exception })
            {
                ExceptionDispatchInfo.Throw(exception);
            }
        }
    }
}
