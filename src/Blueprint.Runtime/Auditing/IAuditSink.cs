using Blueprint.Runtime.Exec;

namespace Blueprint.Auditing;

/// <summary>
/// Abstraction for writing the audit record of an operation that reached its commit point. A completion observer calls
/// it, once the executor has the operation's final result. Implementations must persist independently of the ambient
/// unit-of-work scope because the audit sink is called after persistence has already committed.
/// </summary>
/// <remarks>
/// Auditing is best-effort: if the sink throws, the failure is recorded as an activity event
/// but the executor still returns the operation's result to the caller. Implementations that
/// require transactional audit guarantees should manage their own persistence boundary.
/// <para>
/// The record is written for the result the operation's handler returned once the operation reached its commit point:
/// after its unit-of-work save and outbox commit, where it has them (<see cref="OperationCompletion.CommittedResult"/>).
/// That is written even when a later step, such as the background task flush, a resource expansion or the Rebus
/// transaction's completion, then failed the operation, whose final result is then a failure. Every generated pipeline
/// marks its commit point, one with nothing to save (a query's, a <c>[DoNotSaveChanges]</c> operation's) included, so
/// such an execution that a later step fails is recorded too. An operation whose pipeline marks no commit
/// point, a hand-written one, is recorded when it succeeds. One that fails before its commit point, or is answered from
/// an idempotency record, is not recorded.
/// </para>
/// <para>
/// Only a root operation is recorded. An operation executed nested is part of its root's execution, which the root's
/// record stands for, and is not recorded at all.
/// </para>
/// <para>
/// The record is written once the pipeline has returned, after its background tasks are flushed and its Rebus
/// transaction is completed, outside it: a message the sink sends joins no transaction of the operation's.
/// </para>
/// <para>
/// An operation delivered as a Rebus message is the exception. Its host runs it inside a transaction of the delivery's
/// own, which is still ambient when the sink is called, so a message the sink sends through the bus joins that
/// transaction. It goes out when the operation succeeds. When the operation fails after its commit point, the delivery
/// throws, the transaction is discarded and the message with it, though the sink was called; Rebus then redelivers the
/// message. A sink that must keep the record for such an operation writes it to a store of its own rather than sending
/// it.
/// </para>
/// </remarks>
public interface IAuditSink
{
    /// <summary>
    /// Records an audit entry for a completed operation execution.
    /// </summary>
    /// <param name="context">The operation execution context (operation instance, user, service provider).</param>
    /// <param name="result">
    /// The handler's result as marked at the operation's commit point, or, for an operation whose pipeline marks no commit
    /// point, its successful final result.
    /// </param>
    /// <param name="cancellationToken">
    /// A cancellation token. The completion observer passes <see cref="System.Threading.CancellationToken.None"/>
    /// so that audit writes complete even when the HTTP request is cancelled.
    /// </param>
    /// <returns>A task that completes when the audit record is persisted.</returns>
    Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken);
}
