using Blueprint.Model;
using Blueprint.Persistence;

namespace Blueprint.Testing;

/// <summary>
/// Wraps an app's <see cref="IUnitOfWork"/> so that its save commits the entries its scope's
/// <see cref="InMemoryMessageInbox"/> holds, with that save or not at all.
/// </summary>
internal sealed class InMemoryMessageInboxUnitOfWork : IUnitOfWork, IUnitOfWorkSaveGuard, IInMemoryUnitOfWorkWrapper
{
    private readonly IUnitOfWork _inner;
    private readonly InMemoryMessageInbox _inbox;
    private bool _saved;

    /// <inheritdoc />
    public IUnitOfWork Inner => this._inner;

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryMessageInboxUnitOfWork"/> class.
    /// </summary>
    /// <param name="inner">The app's unit of work.</param>
    /// <param name="inbox">The scope's inbox, whose entries this unit of work's save writes.</param>
    public InMemoryMessageInboxUnitOfWork(IUnitOfWork inner, InMemoryMessageInbox inbox)
    {
        this._inner = inner;
        this._inbox = inbox;
    }

    /// <inheritdoc />
    public ValueTask BeginAsync(object operation, ApiOperationDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        return this._inner.BeginAsync(operation, descriptor, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (this._inbox.HasPending)
        {
            await this._inbox.SaveAsync(this._inner.SaveChangesAsync, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await this._inner.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        this._saved = true;
    }

    /// <inheritdoc />
    public void ThrowIfChangedSinceSave()
    {
        if (this._saved && this._inbox.HasPending)
        {
            throw new InvalidOperationException(
                "A message was marked handled after the unit of work was saved, so its entry will never be written. Mark it "
                + "before the save, as the Rebus inbox does, so the entry commits with the change it answers for.");
        }

        (this._inner as IUnitOfWorkSaveGuard)?.ThrowIfChangedSinceSave();
    }
}
