using System.Collections.Concurrent;
using Blueprint.Idempotency;
using Blueprint.Persistence;

namespace Blueprint.Testing;

/// <summary>
/// The committed records of <see cref="InMemoryIdempotencyStore"/>: its table, shared by every scope of the service provider
/// it is registered in, so a test can see what a pipeline committed.
/// </summary>
/// <remarks>
/// <para>
/// Records are committed only by a unit of work save (see
/// <see cref="InMemoryIdempotencyStoreServiceCollectionExtensions.AddInMemoryIdempotencyStore"/>), and one save that carries
/// records commits at a time, as a database would make a second insert of a key wait for the first to commit. A save that
/// carries a record whose id is committed and live in its tenant throws <see cref="ConcurrencyConflictException"/> before
/// the unit of work saves anything, so neither the change nor the record is written; one whose committed record has expired
/// replaces it.
/// </para>
/// </remarks>
public sealed class InMemoryIdempotencyRecords
{
    private readonly ConcurrentDictionary<(string Tenant, string Id), IdempotencyRecord> _committed = new();
    private readonly SemaphoreSlim _commit = new(1, 1);
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryIdempotencyRecords"/> class.
    /// </summary>
    /// <param name="timeProvider">The clock a committed record's expiry is judged by.</param>
    public InMemoryIdempotencyRecords(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        this._timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets every committed record, of every tenant.
    /// </summary>
    public IReadOnlyList<IdempotencyRecord> Committed => this._committed.Values.ToList();

    /// <summary>
    /// Finds the committed record with <paramref name="id"/> in <paramref name="tenant"/>, expired or not.
    /// </summary>
    /// <param name="tenant">The tenant, or <see langword="null"/> for none.</param>
    /// <param name="id">The record's id.</param>
    /// <returns>The record, or <see langword="null"/>.</returns>
    public IdempotencyRecord? Find(string? tenant, string id)
    {
        return this._committed.TryGetValue((tenant ?? string.Empty, id), out var record) ? record : null;
    }

    /// <summary>
    /// Saves the unit of work with <paramref name="pending"/>: throws <see cref="ConcurrencyConflictException"/> without
    /// saving when one of them is committed and live already, and otherwise commits them once <paramref name="save"/> has
    /// succeeded.
    /// </summary>
    /// <param name="pending">The records the scope added, each with the tenant it was added in.</param>
    /// <param name="save">The app's unit of work save.</param>
    /// <param name="cancellationToken">Cancellation token for the save.</param>
    /// <returns>A task that completes once the save and the records are committed.</returns>
    /// <exception cref="ConcurrencyConflictException">A record with one of the ids is committed and live.</exception>
    internal async Task SaveAsync(
        IReadOnlyList<(string Tenant, IdempotencyRecord Record)> pending,
        Func<CancellationToken, Task> save,
        CancellationToken cancellationToken)
    {
        await this._commit.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var now = this._timeProvider.GetUtcNow();
            var adding = new HashSet<(string, string)>();

            foreach (var (tenant, record) in pending)
            {
                var live = this._committed.TryGetValue((tenant, record.Id), out var committed) && committed.ExpiresAt > now;

                if (live || !adding.Add((tenant, record.Id)))
                {
                    throw new ConcurrencyConflictException(
                        "Another request with the same idempotency key was saved first. Retry the request to be answered with its result.",
                        new InvalidOperationException($"An idempotency record with the id '{record.Id}' has already been inserted."));
                }
            }

            await save(cancellationToken).ConfigureAwait(false);

            foreach (var (tenant, record) in pending)
            {
                this._committed[(tenant, record.Id)] = record;
            }
        }
        finally
        {
            this._commit.Release();
        }
    }
}
