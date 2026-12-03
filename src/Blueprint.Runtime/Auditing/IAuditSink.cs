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
/// are written at the root's Order 950 step, inside the root's transaction and before its background tasks are flushed,
/// while the root's own record is written once the pipeline has returned, after the flush and the transaction, outside it.
/// A sink that sends messages therefore joins the transaction for a nested operation's record and not for the root's.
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
