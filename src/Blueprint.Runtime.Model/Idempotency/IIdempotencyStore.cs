using Blueprint.Persistence;
using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// Keeps what an operation with an <see cref="IdempotencyKeyAttribute"/> property answered, so that a repeat of the request
/// is answered again from its <see cref="IdempotencyRecord"/> instead of being run again (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <para>
/// Optional: an app with no such operation registers none. An implementation is registered as a scoped service and holds
/// to this contract, which the generated pipeline relies on:
/// </para>
/// <list type="bullet">
/// <item>
/// A record passed to <see cref="Add"/> is written by the operation's own <see cref="IUnitOfWork.SaveChangesAsync"/>, in the
/// same transaction as the change, and is never written if that save is not. The Marten store inserts it into the
/// operation's <c>IDocumentSession</c>.
/// </item>
/// <item>
/// Adding a record whose <see cref="IdempotencyRecord.Id"/> another request has already committed makes that save throw
/// <see cref="ConcurrencyConflictException"/>: a refused save, which <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c> reruns,
/// and the rerun finds and replays the winner's record. So a store inserts and never upserts.
/// </item>
/// <item>
/// Adding a record whose committed one has expired (<see cref="IdempotencyRecord.ExpiresAt"/>) replaces it instead.
/// </item>
/// <item>
/// Records belong to the tenant of the scope they are found or added in, as the Marten store's conjoined session gives
/// them: a store never finds another tenant's record, and an add never clashes with one.
/// </item>
/// </list>
/// </remarks>
[PublicAPI]
public interface IIdempotencyStore
{
    /// <summary>
    /// Finds the committed record of <paramref name="key"/> sent by <paramref name="caller"/> to the operation
    /// <paramref name="scope"/> names, in the current tenant, whether or not it has expired: the caller decides whether an
    /// expired one still counts.
    /// </summary>
    /// <param name="scope">The operation type's full name (a message handler's name, for an inbox).</param>
    /// <param name="caller">The caller's id.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <param name="cancellationToken">Cancellation token for the read.</param>
    /// <returns>The record, or <see langword="null"/> when none has been committed.</returns>
    ValueTask<IdempotencyRecord?> FindAsync(string scope, string caller, string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds <paramref name="record"/> to the operation's unit of work, to be written by its save.
    /// </summary>
    /// <param name="record">The record of the operation's successful result.</param>
    void Add(IdempotencyRecord record);
}
