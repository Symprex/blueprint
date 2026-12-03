using Blueprint.Runtime.Exec;

namespace Blueprint.Auditing;

/// <summary>
/// Abstraction for writing audit records after successful operation execution. A completion observer calls it, once the executor has the operation's final result.
/// Implementations must persist independently of the ambient unit-of-work scope because
/// the audit sink is called after persistence has already committed.
/// </summary>
/// <remarks>
/// Auditing is best-effort: if the sink throws, the failure is recorded as an activity event
/// but the executor still returns the successful operation result to the caller. Implementations that
/// require transactional audit guarantees should manage their own persistence boundary.
/// <para>
/// Where it falls relative to a root operation's Rebus transaction: the records of operations executed nested under it
/// by the time of the root's Order 950 step (those its handler executes) are written there, inside the root's transaction
/// and before its background tasks are flushed. The records of nested operations executed later, by an
/// <c>IResourceExpander</c> or a later step, are written by the pipeline's last step, after the transaction has
/// completed, outside it. The root's own record is written once the pipeline has returned, after the flush and the
/// transaction, outside it. Only a sink that sends messages for the record of a nested operation its handler executed
/// joins the transaction.
/// </para>
/// </remarks>
public interface IAuditSink
{
    /// <summary>
    /// Records an audit entry for a completed operation execution.
    /// </summary>
    /// <param name="context">The operation execution context (operation instance, user, service provider).</param>
    /// <param name="result">The handler result indicating the outcome.</param>
    /// <param name="cancellationToken">
    /// A cancellation token. The completion observer passes <see cref="System.Threading.CancellationToken.None"/>
    /// so that audit writes complete even when the HTTP request is cancelled.
    /// </param>
    /// <returns>A task that completes when the audit record is persisted.</returns>
    Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken);
}
