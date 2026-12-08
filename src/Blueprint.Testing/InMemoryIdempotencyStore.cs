using Blueprint.Idempotency;
using Blueprint.Persistence;
using Blueprint.Tenancy;

namespace Blueprint.Testing;

/// <summary>
/// An <see cref="IIdempotencyStore"/> over <see cref="InMemoryIdempotencyRecords"/>, for running operations with an
/// <see cref="IdempotencyKeyAttribute"/> property in tests. Register it with
/// <see cref="InMemoryIdempotencyStoreServiceCollectionExtensions.AddInMemoryIdempotencyStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// It holds to the store's contract as the Marten store does. One instance per scope holds the records added in that scope's
/// unit of work until its <see cref="IUnitOfWork.SaveChangesAsync"/>, which commits them and the change together: a record
/// another request committed first makes that save throw <see cref="ConcurrencyConflictException"/> and write nothing; a
/// failed save commits none of them. Until committed a record is not found, as an uncommitted row is not seen by another
/// transaction.
/// </para>
/// <para>
/// Records belong to the tenant <see cref="ITenantAccessor.Current"/> names when they are found or added, so a key in one
/// tenant is never answered with, nor clashes with, another's.
/// </para>
/// </remarks>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly InMemoryIdempotencyRecords _records;
    private readonly ITenantAccessor? _tenantAccessor;
    private readonly IServiceProvider _services;
    private readonly List<(string Tenant, IdempotencyRecord Record)> _pending = [];

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryIdempotencyStore"/> class.
    /// </summary>
    /// <param name="records">The committed records.</param>
    /// <param name="tenantAccessor">The current tenant, or <see langword="null"/> when the app has no tenants.</param>
    /// <param name="services">The scope's services, whose <see cref="IUnitOfWork"/> writes this store's records.</param>
    internal InMemoryIdempotencyStore(InMemoryIdempotencyRecords records, ITenantAccessor? tenantAccessor, IServiceProvider services)
    {
        this._records = records;
        this._tenantAccessor = tenantAccessor;
        this._services = services;
    }

    /// <summary>
    /// Gets a value indicating whether records have been added that this scope's save has not committed yet.
    /// </summary>
    internal bool HasPending => this._pending.Count > 0;

    private string Tenant => this._tenantAccessor?.Current ?? string.Empty;

    /// <inheritdoc />
    public ValueTask<IdempotencyRecord?> FindAsync(string scope, string caller, string key, CancellationToken cancellationToken = default)
    {
        return new ValueTask<IdempotencyRecord?>(this._records.Find(this.Tenant, IdempotencyRecord.CreateId(scope, caller, key)));
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The scope's <see cref="IUnitOfWork"/> is not the one that writes this store's records, because one was registered
    /// after <see cref="InMemoryIdempotencyStoreServiceCollectionExtensions.AddInMemoryIdempotencyStore"/>.
    /// </exception>
    public void Add(IdempotencyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!InMemoryUnitOfWorkChain.Contains<InMemoryIdempotencyUnitOfWork>(this._services.GetService<IUnitOfWork>()))
        {
            throw new InvalidOperationException(
                "An idempotency record was added in a scope whose unit of work will not write it: the IUnitOfWork resolved is not "
                + "the one AddInMemoryIdempotencyStore wraps. Register the app's IUnitOfWork before calling AddInMemoryIdempotencyStore.");
        }

        this._pending.Add((this.Tenant, record));
    }

    /// <summary>
    /// Saves the unit of work with this scope's records, committing them once <paramref name="save"/> has succeeded.
    /// </summary>
    /// <param name="save">The app's unit of work save.</param>
    /// <param name="cancellationToken">Cancellation token for the save.</param>
    /// <returns>A task that completes once the save and the records are committed.</returns>
    internal async Task SaveAsync(Func<CancellationToken, Task> save, CancellationToken cancellationToken)
    {
        await this._records.SaveAsync(this._pending, save, cancellationToken).ConfigureAwait(false);

        this._pending.Clear();
    }
}
