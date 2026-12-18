using JetBrains.Annotations;

namespace Blueprint.Messaging;

/// <summary>
/// An <see cref="IMessageOutbox"/> that can say whether it holds messages its <see cref="IMessageOutbox.CommitAsync"/>
/// has yet to commit.
/// </summary>
/// <remarks>
/// The Rebus inbox asks before it records a delivery (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md): the generated pipeline commits the outbox after the save
/// that would commit the record, so a commit that then failed would leave the retry dropped and the messages never sent. A
/// delivery whose outbox holds messages is not recorded. An outbox that does not implement this is taken to hold some.
/// </remarks>
[PublicAPI]
public interface IMessageOutboxBuffer
{
    /// <summary>
    /// Gets a value indicating whether messages have been enqueued that have not yet been committed.
    /// </summary>
    bool HasPendingMessages { get; }
}
