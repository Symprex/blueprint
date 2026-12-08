using Blueprint.Runtime.Exec;

namespace Blueprint.Auditing;

/// <summary>
/// Abstraction for recording resource-event audit entries after successful handler execution
/// returns a <see cref="ResourceEventResult"/>, <see cref="KeyOnlyResourceEventResult"/>,
/// or <see cref="Blueprint.Http.ResourceEvent"/>.
/// Implementations must persist independently of the ambient unit-of-work scope.
/// </summary>
/// <remarks>
/// <para>
/// Resource-event auditing is best-effort: if the sink throws, the generated pipeline emits
/// a diagnostic activity event but still returns the successful result to the caller.
/// </para>
/// <para>
/// The generated pipeline records the entry at the operation's commit point: after its unit-of-work save and outbox
/// commit, where it has them, and before it flushes its background tasks, expands its result or completes its Rebus
/// transaction. So a step after the commit point that fails does not lose the entry, and the event is given as it was
/// committed: stamped, with its href, before the operation's own pipeline expands it. Data the handler gave the event
/// itself arrives unexpanded, <c>[AlwaysExpand]</c> properties included; data its self query loaded arrives as that query's
/// own pipeline returned it, which expands its own resource. An operation executed nested is not recorded: it is part of its root's execution.
/// </para>
/// <para>
/// A message the sink sends through the bus joins the operation's Rebus transaction, which sends it as it completes, or
/// drops it when a later step fails first. Work the sink queues on the operation's own scoped Marten
/// <c>IDocumentSession</c> without saving it is never written, as that session has already been saved: with an outbox
/// enlisted in the transaction, the unit of work's save guard (<c>MartenUnitOfWork.ThrowIfChangedSinceSave</c>) fails
/// the transaction's completion for it, so the operation fails after its data has been committed. Save a session of the
/// sink's own, or send through the bus.
/// </para>
/// <para>
/// The <see cref="RecordAsync"/> method receives both the extracted event/resource identity
/// and the full <see cref="OperationResult"/> so implementations that need the payload
/// (e.g. to publish the resource body to a message bus) can cast to the concrete type.
/// </para>
/// </remarks>
public interface IResourceEventAuditSink
{
    /// <summary>
    /// Records a resource-event audit entry for a completed operation that returned a resource-event result.
    /// </summary>
    /// <param name="eventId">The stable event identity (e.g. "template.created").</param>
    /// <param name="resourceId">The stable resource identity associated with the event.</param>
    /// <param name="handlerResult">The full handler result. Cast to <see cref="Blueprint.Http.ResourceEvent"/>
    /// or <see cref="ResourceEventResult"/> to access the resource payload, metadata, etc.</param>
    /// <param name="context">The operation execution context.</param>
    /// <param name="cancellationToken">
    /// A cancellation token. The generated pipeline passes <see cref="CancellationToken.None"/>
    /// so that audit writes complete even when the HTTP request is cancelled.
    /// </param>
    /// <returns>A task that completes when the resource-event audit record is persisted.</returns>
    Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken);
}
