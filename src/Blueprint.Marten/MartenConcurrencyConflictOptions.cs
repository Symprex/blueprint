using JetBrains.Annotations;

namespace Blueprint.Marten;

/// <summary>
/// Which failures of a save, besides Marten's own concurrency exceptions, <see cref="MartenUnitOfWork"/> raises as a
/// <see cref="Persistence.ConcurrencyConflictException"/>. Add to it with
/// <see cref="MartenServiceCollectionExtensions.TreatUniqueViolationAsConcurrencyConflict"/>.
/// </summary>
[PublicAPI]
public sealed class MartenConcurrencyConflictOptions
{
    /// <summary>
    /// Gets the unique and primary-key constraints whose violation (PostgreSQL <c>23505</c>) by SQL the save runs, such as
    /// SQL queued with <see cref="global::Marten.IDocumentOperations.QueueSqlCommand"/>, is a concurrency conflict: a name on
    /// its own (<c>stream_events_pkey</c>) matches the constraint in any schema, and one qualified by its schema
    /// (<c>ledger.stream_events_pkey</c>) only in that schema. A name with a dot is read as qualified. Names are matched
    /// exactly, as PostgreSQL reports them.
    /// </summary>
    public ISet<string> UniqueConstraints { get; } = new HashSet<string>(StringComparer.Ordinal);
}
