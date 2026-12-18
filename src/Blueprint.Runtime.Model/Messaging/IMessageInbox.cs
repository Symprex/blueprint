using Blueprint.Persistence;
using JetBrains.Annotations;

namespace Blueprint.Messaging;

/// <summary>
/// The store of an app's message inbox: which received messages its handlers have already handled, so that a redelivery
/// of one is dropped rather than handled again (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md). Registering one is what turns the inbox on.
/// </summary>
/// <remarks>
/// <para>
/// An inbox keeps only that a message was handled, and until when to remember it. It stores no result: a redelivery is
/// acknowledged and dropped, never answered. That is why it is not an <see cref="Idempotency.IIdempotencyStore"/>,
/// whose records answer a repeated request with the response it was first given.
/// </para>
/// <para>
/// An implementation writes an entry in the same transaction as the handler's change, so the two commit together or not
/// at all: <see cref="MarkHandled"/> only queues it, and the scope's <see cref="IUnitOfWork"/> save writes it. Marking a
/// message handled that another delivery has already committed a live entry for makes that save fail with a
/// <see cref="ConcurrencyConflictException"/>, so of two deliveries handled at once only one commits.
/// </para>
/// </remarks>
[PublicAPI]
public interface IMessageInbox
{
    /// <summary>
    /// Finds whether a live entry says the message with <paramref name="messageKey"/> was handled from
    /// <paramref name="queue"/>.
    /// </summary>
    /// <param name="queue">The address of the queue the message was received from.</param>
    /// <param name="messageKey">The key of the message within that queue.</param>
    /// <param name="cancellationToken">A token to cancel the lookup.</param>
    /// <returns><see langword="true"/> when an entry for the message has been committed and has not expired.</returns>
    ValueTask<bool> HasHandledAsync(string queue, string messageKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues <paramref name="entry"/> for the scope's next unit of work save to write, replacing an expired entry for the
    /// same message.
    /// </summary>
    /// <param name="entry">The entry to write.</param>
    void MarkHandled(MessageInboxEntry entry);
}
