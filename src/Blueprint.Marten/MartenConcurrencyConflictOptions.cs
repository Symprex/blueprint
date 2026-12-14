using JetBrains.Annotations;

namespace Blueprint.Marten;

/// <summary>
/// Which failures of a save, besides Marten's own concurrency exceptions, <see cref="MartenUnitOfWork"/> raises as a
/// <see cref="Persistence.ConcurrencyConflictException"/>. Add to it with
/// <c>TreatUniqueViolationAsConcurrencyConflict</c> (<see cref="MartenServiceCollectionExtensions"/>).
/// </summary>
[PublicAPI]
public sealed class MartenConcurrencyConflictOptions
{
    /// <summary>
    /// Gets the unique and primary-key constraints whose violation (PostgreSQL <c>23505</c>) by SQL the save runs, such as
    /// SQL queued with <see cref="global::Marten.IDocumentOperations.QueueSqlCommand"/>, is a concurrency conflict.
    /// </summary>
    public ISet<UniqueConstraint> UniqueConstraints { get; } = new HashSet<UniqueConstraint>();
}
