using Blueprint.Model;
using Blueprint.Persistence;

namespace Blueprint.Testing;

/// <summary>
/// The unit of work <see cref="InMemoryIdempotencyStoreServiceCollectionExtensions.AddInMemoryIdempotencyStore"/> registers
/// in place of the app's own, so that the app's save writes the scope's idempotency records with its change, as the
/// operation's session writes the Marten store's.
/// </summary>
/// <remarks>
/// Everything else goes to the app's unit of work: its begin, its save, and the check Blueprint.Rebus makes after a commit
/// for work queued once the save has been made.
/// </remarks>
internal sealed class InMemoryIdempotencyUnitOfWork : IUnitOfWork, IUnitOfWorkSaveGuard
{
    private readonly IUnitOfWork _inner;
    private readonly InMemoryIdempotencyStore _store;

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryIdempotencyUnitOfWork"/> class.
    /// </summary>
    /// <param name="inner">The app's unit of work.</param>
    /// <param name="store">The scope's store, whose records this unit of work's save writes.</param>
    public InMemoryIdempotencyUnitOfWork(IUnitOfWork inner, InMemoryIdempotencyStore store)
    {
        this._inner = inner;
        this._store = store;
    }

    /// <inheritdoc />
    public ValueTask BeginAsync(object operation, ApiOperationDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        return this._inner.BeginAsync(operation, descriptor, cancellationToken);
    }

    /// <inheritdoc />
    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return this._store.HasPending
            ? this._store.SaveAsync(this._inner.SaveChangesAsync, cancellationToken)
            : this._inner.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void ThrowIfChangedSinceSave()
    {
        (this._inner as IUnitOfWorkSaveGuard)?.ThrowIfChangedSinceSave();
    }
}
