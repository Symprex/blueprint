using Blueprint.Messaging;
using Blueprint.Persistence;
using Blueprint.Tenancy;

namespace Blueprint.Testing;

/// <summary>
/// An <see cref="IMessageInbox"/> that keeps its entries in memory, for tests. Register it with
/// <see cref="InMemoryMessageInboxServiceCollectionExtensions.AddInMemoryMessageInbox"/>.
/// </summary>
/// <remarks>
/// Entries marked handled are held by this scoped instance until the scope's unit of work is saved, then committed to the
/// shared <see cref="InMemoryMessageInboxEntries"/> with that save, as a database inbox writes them in the save's
/// transaction. A save that fails commits none, and an entry that clashes with a live committed one fails the save with a
/// <see cref="ConcurrencyConflictException"/>. Each entry belongs to the tenant of the scope's <see cref="ITenantAccessor"/>.
/// </remarks>
public sealed class InMemoryMessageInbox : IMessageInbox
{
    private readonly InMemoryMessageInboxEntries _entries;
    private readonly ITenantAccessor? _tenantAccessor;
    private readonly IServiceProvider _services;
    private readonly List<(string Tenant, MessageInboxEntry Entry)> _pending = [];

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryMessageInbox"/> class.
    /// </summary>
    /// <param name="entries">The committed entries.</param>
    /// <param name="tenantAccessor">The current tenant, or <see langword="null"/> when the app has no tenants.</param>
    /// <param name="services">The scope's services, whose <see cref="IUnitOfWork"/> writes this inbox's entries.</param>
    internal InMemoryMessageInbox(InMemoryMessageInboxEntries entries, ITenantAccessor? tenantAccessor, IServiceProvider services)
    {
        this._entries = entries;
        this._tenantAccessor = tenantAccessor;
        this._services = services;
    }

    /// <summary>
    /// Gets a value indicating whether entries are waiting for the scope's save.
    /// </summary>
    internal bool HasPending => this._pending.Count > 0;

    private string Tenant => this._tenantAccessor?.Current ?? string.Empty;

    /// <inheritdoc />
    public ValueTask<bool> HasHandledAsync(string queue, string messageKey, CancellationToken cancellationToken = default)
    {
        return new ValueTask<bool>(this._entries.IsLive(this.Tenant, MessageInboxEntry.CreateId(queue, messageKey)));
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The scope's unit of work is not the one that writes the entries.</exception>
    public void MarkHandled(MessageInboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!InMemoryUnitOfWorkChain.Contains<InMemoryMessageInboxUnitOfWork>(this._services.GetService<IUnitOfWork>()))
        {
            throw new InvalidOperationException(
                "A message was marked handled in a scope whose unit of work will not write it: the IUnitOfWork resolved is not "
                + "the one AddInMemoryMessageInbox wraps. Register the app's IUnitOfWork before calling AddInMemoryMessageInbox.");
        }

        this._pending.Add((this.Tenant, entry));
    }

    /// <summary>
    /// Commits the pending entries with <paramref name="save"/>, or none when it fails.
    /// </summary>
    /// <param name="save">The wrapped unit of work's save.</param>
    /// <param name="cancellationToken">A token to cancel the save.</param>
    /// <returns>A task that completes once the save has.</returns>
    internal async Task SaveAsync(Func<CancellationToken, Task> save, CancellationToken cancellationToken)
    {
        await this._entries.SaveAsync(this._pending, save, cancellationToken).ConfigureAwait(false);

        this._pending.Clear();
    }
}
