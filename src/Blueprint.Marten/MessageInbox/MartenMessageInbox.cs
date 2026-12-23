using Blueprint.Messaging;
using Blueprint.Persistence;
using Marten;
using Marten.Storage;

namespace Blueprint.Marten.MessageInbox;

/// <summary>
/// The Marten <see cref="IMessageInbox"/>: each entry is a <see cref="MessageInboxEntry"/> document in the app's own
/// database, inserted into the handler's <see cref="IDocumentSession"/> so that the unit of work save that commits the
/// handler's change commits the entry with it, or neither. Register it with
/// <see cref="MartenServiceCollectionExtensions.AddMartenMessageInbox"/>.
/// </summary>
/// <remarks>
/// <para>
/// An entry is inserted, never stored: inserting one whose id another delivery has committed makes the save fail with
/// Marten's <c>DocumentAlreadyExistsException</c>, which <see cref="MartenUnitOfWork"/> raises as a
/// <see cref="ConcurrencyConflictException"/>. An expired entry is replaced by a hard delete queued in the same session
/// ahead of the insert, which takes the row only if it has expired by this inbox's clock, so a live entry stays and the
/// insert clashes with it.
/// </para>
/// <para>
/// Entries belong to the tenant of the session: the document is conjoined, which
/// <see cref="MartenServiceCollectionExtensions.AddBlueprintMessageInboxEntries"/> configures. An inbox whose document is not
/// conjoined, because its options never had that called, refuses to look up or mark an entry.
/// </para>
/// <para>
/// <see cref="HasHandledAsync"/> queries the table rather than loading the document, so the session never tracks an entry:
/// a lookup that finds an expired one is followed by the insert of its replacement in the same session, and an
/// identity-map session refuses a second instance of a document it is tracking.
/// </para>
/// </remarks>
public sealed class MartenMessageInbox : IMessageInbox
{
    private readonly IDocumentSession _session;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initialises a new instance of the <see cref="MartenMessageInbox"/> class.
    /// </summary>
    /// <param name="session">The handler's session, which its unit of work saves.</param>
    /// <param name="timeProvider">The clock an entry's expiry is judged by.</param>
    public MartenMessageInbox(IDocumentSession session, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this._session = session;
        this._timeProvider = timeProvider;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The inbox's <see cref="MessageInboxEntry"/> document is not conjoined.</exception>
    public async ValueTask<bool> HasHandledAsync(string queue, string messageKey, CancellationToken cancellationToken = default)
    {
        this.ThrowIfNotConjoined();

        var id = MessageInboxEntry.CreateId(queue, messageKey);
        var now = this._timeProvider.GetUtcNow();

        return await this._session.Query<MessageInboxEntry>().AnyAsync(entry => entry.Id == id && entry.ExpiresAt > now, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The inbox's <see cref="MessageInboxEntry"/> document is not conjoined.</exception>
    public void MarkHandled(MessageInboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        this.ThrowIfNotConjoined();

        var id = entry.Id;
        var now = this._timeProvider.GetUtcNow();

        // Hard, so a store that soft-deletes its documents does not leave the row behind for the insert to clash with.
        this._session.HardDeleteWhere<MessageInboxEntry>(committed => committed.Id == id && committed.ExpiresAt <= now);
        this._session.Insert(entry);
    }

    /// <summary>
    /// Throws when <paramref name="options"/> do not make the <see cref="MessageInboxEntry"/> document conjoined, with an
    /// indexed <c>expires_at</c> column.
    /// </summary>
    /// <param name="options">The options the document store was built with.</param>
    /// <exception cref="InvalidOperationException">The document is not conjoined, or has no <c>expires_at</c> column.</exception>
    internal static void ThrowIfNotConjoined(IReadOnlyStoreOptions options)
    {
        var mapping = options.FindOrResolveDocumentType(typeof(MessageInboxEntry));

        if (mapping.TenancyStyle != TenancyStyle.Conjoined
            || !mapping.DuplicatedFields.Any(static field => field.ColumnName == "expires_at"))
        {
            throw new InvalidOperationException(
                "The MessageInboxEntry document is not conjoined with an expires_at column, so one tenant's handled messages "
                + "could be taken for another's. Call AddBlueprintMessageInboxEntries() on the StoreOptions the document store "
                + "is built from: AddMartenMessageInbox() does so for a store configured with AddMarten(), but not for "
                + "StoreOptions a consumer builds itself.");
        }
    }

    private void ThrowIfNotConjoined()
    {
        ThrowIfNotConjoined(this._session.DocumentStore.Options);
    }
}
