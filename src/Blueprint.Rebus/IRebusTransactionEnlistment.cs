using JetBrains.Annotations;
using Rebus.Transport;

namespace Blueprint.Rebus;

/// <summary>
/// Enlists a consumer's resources in a Rebus transaction that a unit of work will be saved inside, before any handler
/// runs in it — typically to make the unit of work's store the transaction's outbox, so that the messages sent in the
/// transaction are written in the same database transaction as the data.
/// </summary>
/// <remarks>
/// <para>
/// Blueprint calls every registered enlistment, in registration order, through
/// <see cref="RebusTransactionEnlistment.EnlistAsync"/>, in exactly the two places where a Rebus transaction and a unit of
/// work save meet:
/// </para>
/// <list type="bullet">
/// <item><description>
/// a generated pipeline that saves a unit of work — any operation without <c>[DoNotSaveChanges]</c>, queries included,
/// but not one run nested, which joins its root's transaction — with the transaction of the
/// <c>RebusTransactionScope</c> it opens, and only when an <see cref="Persistence.IUnitOfWork"/> is registered. It
/// enlists once the tenant is resolved and the operation authorised and validated, straight before the handler, as
/// legacy did, so an enlistment resolving a tenant-scoped service gets the caller's tenant, and an operation that is
/// refused enlists nothing. The pipeline saves the unit of work before it completes the scope;
/// </description></item>
/// <item><description>
/// <see cref="BlueprintApiActivator"/>, for a received message handled by plain <c>IHandleMessages&lt;T&gt;</c>, with the
/// received message's transaction, when an <see cref="Persistence.IUnitOfWork"/> is registered. The unit of work is saved,
/// and the background tasks the handlers enqueued then released, from that transaction's first commit callback, which
/// runs before any commit callback an enlistment or a handler registers, and with that transaction as
/// <see cref="AmbientTransactionContext.Current"/>. A copy of the received message that a handler defers or forwards, through
/// the <c>IBus</c> that <c>AddBlueprintRebus</c> registers, is not sent in this transaction but in one of its own, which no
/// enlistment sees, completed after this one's commit callbacks registered before the handlers ran.
/// </description></item>
/// </list>
/// <para>
/// In both, the unit of work is saved after the handlers have returned and before Rebus sends anything, so every message
/// the handlers sent is in the transaction when the save runs. An enlistment that has those messages written into the
/// unit of work during the save — a Marten session listener added with <c>AddBlueprintOutboxListener</c>, for example —
/// commits them atomically with the data.
/// </para>
/// <para>
/// The save is not the last point at which a message can join the transaction, though:
/// </para>
/// <list type="bullet">
/// <item><description>
/// a generated pipeline commits the <see cref="Messaging.IMessageOutbox"/>, records the resource-event audit and flushes
/// the background tasks after the save and before it completes the scope, so a message any of them sends joins the
/// transaction after the save. Legacy had no such window: it completed its scope before it saved its session, and
/// flushed and audited after it had completed the scope, which was still ambient until the method returned (legacy
/// <c>AzureAdOauthReturnCommandExecutorPipeline.cs:117</c>, <c>:133-149</c> at Signature365 <c>8b40ecc961</c>). A send
/// there joined nothing. If it was the scope's first, the transport's <c>GetOrAdd</c> factory registered its commit
/// callback on the completed context, which Rebus 8.6 refuses (<c>TransactionContext.ThrowCompletedException</c>, wrapped
/// in a <c>RebusApplicationException</c>). Otherwise the queue already existed and had been sent, so the message was
/// silently dropped. Legacy's transport sent that way (<c>Common/Rebus/Outbox/OutboxClientTransportDecorator.cs:39-43</c>,
/// and Rebus's own <c>AbstractRebusTransport.Send</c> without an outbox connection), and
/// <c>RebusCommitAmbientContextTests</c> pins both;
/// </description></item>
/// <item><description>
/// for a received message, the plain handlers' background tasks are released straight after the save, and a commit
/// callback that runs after the save — one an enlistment or a handler registered — runs after it, and a message either
/// sends joins the transaction after the save too.
/// </description></item>
/// </list>
/// <para>
/// Such a message is not in the saved unit of work. An enlistment must not let it be queued into a unit of work that has
/// already saved, where nothing would ever write it: it must refuse it, or send it without the outbox.
/// </para>
/// <para>
/// Blueprint checks for that mistake. Once a transaction it enlisted has run its commit callbacks, it asks the scope's
/// unit of work, when that is an <see cref="Persistence.IUnitOfWorkSaveGuard"/> (Blueprint.Marten's is), whether work was
/// queued on it since its save, and fails the transaction's completion if so (see
/// <see cref="RebusTransactionEnlistment.EnlistAsync"/>).
/// </para>
/// <para>
/// One more limit, which nothing in Blueprint reaches today and nothing detects: a message sent from a commit callback can
/// be lost, with no error, and its send returns normally. Rebus 8.6's transport sends a transaction's messages from one
/// commit callback of its own, and registers that callback only with the transaction's first send
/// (<c>AbstractRebusTransport.Send</c>, inside its <c>GetOrAdd("outgoing-messages")</c> factory). So:
/// </para>
/// <list type="bullet">
/// <item><description>
/// a send made after that callback has run, on either kind of transaction, joins a queue that has already been sent, and
/// is never sent;
/// </description></item>
/// <item><description>
/// a send that is the transaction's first, made from a commit callback, registers the transport's callback while the
/// callbacks run. A received message's transaction, on the plain-handler path, runs it. The <c>RebusTransactionScope</c> a
/// generated pipeline opens runs only the callbacks it held when it started completing, so there the message is never
/// sent;
/// </description></item>
/// <item><description>
/// a send from a callback that runs before the transport's is sent. That is a callback registered before the
/// transaction's first send, or a received message's first callback, where Blueprint saves a plain handler's unit of
/// work.
/// </description></item>
/// </list>
/// <para>
/// Each case is pinned by <c>RebusCommitAmbientContextTests</c>. So an enlistment's commit callback must not send, or
/// must send outside the transaction.
/// </para>
/// <para>
/// Register implementations in DI; they are resolved from the operation's or message's own scope.
/// </para>
/// </remarks>
[PublicAPI]
public interface IRebusTransactionEnlistment
{
    /// <summary>
    /// Enlists in <paramref name="transactionContext"/>, before any handler runs in it.
    /// </summary>
    /// <param name="transactionContext">The Rebus transaction the unit of work will be saved inside.</param>
    /// <param name="services">The scoped service provider of the operation or message being handled.</param>
    /// <param name="cancellationToken">The cancellation token of the operation or delivery.</param>
    /// <returns>A task that completes when the enlistment is done.</returns>
    ValueTask EnlistAsync(ITransactionContext transactionContext, IServiceProvider services, CancellationToken cancellationToken);
}
