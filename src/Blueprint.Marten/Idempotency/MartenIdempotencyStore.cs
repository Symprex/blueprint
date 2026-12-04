using Blueprint.Idempotency;
using Blueprint.Persistence;
using Marten;
using Marten.Storage;

namespace Blueprint.Marten.Idempotency;

/// <summary>
/// The Marten <see cref="IIdempotencyStore"/>: each record is an <see cref="IdempotencyRecord"/> document in the app's own
/// database, inserted into the operation's <see cref="IDocumentSession"/> so that the unit of work save that commits the
/// change commits the record with it, or neither. Register it with
/// <see cref="MartenServiceCollectionExtensions.AddMartenIdempotencyStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// A record is inserted, never stored: inserting one whose id another request has committed makes the save fail with
/// Marten's <c>DocumentAlreadyExistsException</c>, which <see cref="MartenUnitOfWork"/> raises as a
/// <see cref="ConcurrencyConflictException"/>, the refused save that <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c>
/// reruns. A store or upsert would overwrite the winner's record instead.
/// </para>
/// <para>
/// An expired record is replaced by a hard delete queued in the same session ahead of the insert, which takes the row only
/// if its <see cref="IdempotencyRecord.ExpiresAt"/> has passed by this store's clock, the one the pipeline judges expiry by.
/// So a live record stays and the insert clashes with it. Two requests that replace one expired record at once both queue
/// the delete, but the second's waits for the first's transaction, then finds the row gone, and its insert clashes with the
/// first's record, as it would have with no expired one. That guarantee holds under READ COMMITTED, Marten's default and
/// PostgreSQL's: under REPEATABLE READ or SERIALIZABLE the second writer is refused with SQLSTATE 40001 instead.
/// </para>
/// <para>
/// Records belong to the tenant of the session: the document is conjoined, which
/// <see cref="MartenServiceCollectionExtensions.AddBlueprintIdempotencyRecords"/> configures. A store whose document is not
/// conjoined, because its options never had that called, refuses to find or add a record rather than let one tenant's
/// keys be answered with, or clash with, another's.
/// </para>
/// <para>
/// <see cref="FindAsync"/> reads the record's JSON rather than loading the document, so the session never tracks it: the
/// pipeline finds an expired record and then adds its replacement in the same session, and an identity-map session refuses
/// a second instance of a document it is tracking.
/// </para>
/// </remarks>
public sealed class MartenIdempotencyStore : IIdempotencyStore
{
    private readonly IDocumentSession _session;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initialises a new instance of the <see cref="MartenIdempotencyStore"/> class.
    /// </summary>
    /// <param name="session">The operation's session, which its unit of work saves.</param>
    /// <param name="timeProvider">The clock a committed record's expiry is judged by, as the pipeline judges it.</param>
    public MartenIdempotencyStore(IDocumentSession session, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this._session = session;
        this._timeProvider = timeProvider;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The store's <see cref="IdempotencyRecord"/> document is not conjoined.</exception>
    public async ValueTask<IdempotencyRecord?> FindAsync(string scope, string caller, string key, CancellationToken cancellationToken = default)
    {
        this.ThrowIfNotConjoined();

        using var json = new MemoryStream();

        if (!await this._session.Json.StreamById<IdempotencyRecord>(IdempotencyRecord.CreateId(scope, caller, key), json, cancellationToken))
        {
            return null;
        }

        json.Position = 0;

        return await this._session.DocumentStore.Options.Serializer().FromJsonAsync<IdempotencyRecord>(json, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The store's <see cref="IdempotencyRecord"/> document is not conjoined.</exception>
    public void Add(IdempotencyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        this.ThrowIfNotConjoined();

        var id = record.Id;
        var now = this._timeProvider.GetUtcNow();

        // Hard, so a store that soft-deletes its documents does not leave the row behind for the insert to clash with.
        this._session.HardDeleteWhere<IdempotencyRecord>(committed => committed.Id == id && committed.ExpiresAt <= now);
        this._session.Insert(record);
    }

    private void ThrowIfNotConjoined()
    {
        ThrowIfNotConjoined(this._session.DocumentStore.Options);
    }

    /// <summary>
    /// Throws when <paramref name="options"/> do not make the <see cref="IdempotencyRecord"/> document conjoined.
    /// </summary>
    /// <param name="options">The options the document store was built with.</param>
    /// <exception cref="InvalidOperationException">The document is not conjoined, or has no <c>expires_at</c> column.</exception>
    internal static void ThrowIfNotConjoined(IReadOnlyStoreOptions options)
    {
        var mapping = options.FindOrResolveDocumentType(typeof(IdempotencyRecord));

        if (mapping.TenancyStyle != TenancyStyle.Conjoined)
        {
            throw new InvalidOperationException(
                "The IdempotencyRecord document is not conjoined, so one tenant's idempotency keys would be answered with, or "
                + "clash with, another's. Call AddBlueprintIdempotencyRecords() on the StoreOptions the document store is built "
                + "from: AddMartenIdempotencyStore() does so for a store configured with AddMarten(), but not for StoreOptions a "
                + "consumer builds itself.");
        }

        // A blanket policy can make the document conjoined without the duplicated column that expired records are found by.
        if (!mapping.DuplicatedFields.Any(static field => field.ColumnName == "expires_at"))
        {
            throw new InvalidOperationException(
                "The IdempotencyRecord document has no expires_at column, which a replaced or expired record is found by, though "
                + "it is conjoined. Call AddBlueprintIdempotencyRecords() on the StoreOptions the document store is built from: "
                + "AddMartenIdempotencyStore() does so for a store configured with AddMarten(), but not for StoreOptions a "
                + "consumer builds itself.");
        }
    }
}
