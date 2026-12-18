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
/// for work queued once the save has been made, which also reports a record this scope's store holds after the save.
/// </remarks>
internal sealed class InMemoryIdempotencyUnitOfWork : IUnitOfWork, IUnitOfWorkSaveGuard, IInMemoryUnitOfWorkWrapper
{
    private readonly IUnitOfWork _inner;
    private readonly InMemoryIdempotencyStore _store;
    private bool _saved;

    /// <inheritdoc />
    public IUnitOfWork Inner => this._inner;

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
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (this._store.HasPending)
        {
            await this._store.SaveAsync(this._inner.SaveChangesAsync, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await this._inner.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        this._saved = true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A record this scope's store holds after the save is one no save will write, as an <c>Insert</c> queued on a saved
    /// Marten session is; the app's unit of work cannot see it, so it is checked here.
    /// </remarks>
    public void ThrowIfChangedSinceSave()
    {
        if (this._saved && this._store.HasPending)
        {
            throw new InvalidOperationException(
                "An idempotency record was added after the unit of work was saved, so it will never be written. Add it before "
                + "the save, as the generated pipeline does, so the record commits with the change it answers for.");
        }

        (this._inner as IUnitOfWorkSaveGuard)?.ThrowIfChangedSinceSave();
    }
}
