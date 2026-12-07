namespace Blueprint.Http;

/// <summary>
/// Provides persistence for resource event audit records. Implementations store the before/after
/// state of resources as they change through Blueprint operations, enabling audit trails and
/// change history.
/// </summary>
/// <remarks>
/// <para>
/// The generated pipeline calls <see cref="AddAsync"/> for every legacy <see cref="ResourceEvent"/> a command raises,
/// unless the operation's type carries <c>[DoNotAudit]</c>, at the command's commit point: once the event is stamped and
/// has its href, after the command's unit-of-work save and outbox commit, and before its background task flush and its
/// resource expansion. So data the handler gave the event itself arrives unexpanded, <c>[AlwaysExpand]</c> properties
/// included, where legacy Blueprint's <c>ResourceEventHandler</c> added it last, with that data expanded; data its self
/// query loaded arrives as that query's own pipeline returned it, which expands its own resource, as in legacy. It
/// does not call <see cref="GetCurrentDataAsync"/>, which legacy called for an updated event to fill its changed values.
/// An operation executed nested is not recorded: it is part of its root's execution.
/// </para>
/// <para>
/// In an operation executed inside a Rebus transaction, it is called before that transaction completes. A message it sends
/// through the bus joins the transaction, which sends it as it completes, or drops it when a later step fails first. Work
/// it queues on the operation's own scoped Marten <c>IDocumentSession</c> without saving it is never written, as that
/// session has already been saved: with an outbox enlisted in the transaction, the unit of work's save guard
/// (<c>MartenUnitOfWork.ThrowIfChangedSinceSave</c>) fails the transaction's completion for it, so the operation fails
/// after its data has been committed. Save a session of the repository's own, or send through the bus.
/// </para>
/// <para>
/// Implementations should persist independently of the ambient unit-of-work scope to ensure
/// audit records survive even when the main transaction is rolled back.
/// </para>
/// </remarks>
public interface IResourceEventAuditRepository
{
    /// <summary>
    /// Retrieves the current state of a resource identified by its canonical <paramref name="href"/>
    /// before a mutation is applied. This becomes the "before" snapshot in the resource event.
    /// </summary>
    /// <param name="href">The canonical self-link URL of the resource.</param>
    /// <param name="resourceType">The CLR type of the resource, used for deserialization hints.</param>
    /// <returns>The current state of the resource, or <c>null</c> if no prior state exists.</returns>
    Task<object?> GetCurrentDataAsync(string href, Type resourceType);

    /// <summary>
    /// Persists a resource event audit record containing the operation metadata, before/after state,
    /// and contextual information (user, timestamp, correlation IDs).
    /// </summary>
    /// <param name="resourceEvent">The resource event to persist.</param>
    /// <returns>A task that completes when the event has been durably stored.</returns>
    Task AddAsync(ResourceEvent resourceEvent);
}
