using JetBrains.Annotations;

namespace Blueprint.Messaging;

/// <summary>
/// An <see cref="IMessageInbox"/>'s record that a received message was handled: no more than its id and how long it is
/// remembered.
/// </summary>
[PublicAPI]
public sealed class MessageInboxEntry
{
    /// <summary>
    /// Gets or sets the entry's id, made by <see cref="CreateId"/> from the queue and the message's key.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when the message's handler succeeded.
    /// </summary>
    public DateTimeOffset HandledAt { get; set; }

    /// <summary>
    /// Gets or sets when the entry expires, after which a redelivery of the message is handled again.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Makes the id of the entry for the message with <paramref name="messageKey"/> received from <paramref name="queue"/>:
    /// the two joined by a <c>/</c>, each with its <c>%</c> and <c>/</c> escaped, so no two pairs make the same id.
    /// </summary>
    /// <param name="queue">The address of the queue the message was received from.</param>
    /// <param name="messageKey">The key of the message within that queue.</param>
    /// <returns>The id.</returns>
    /// <exception cref="ArgumentException"><paramref name="queue"/> or <paramref name="messageKey"/> is empty.</exception>
    public static string CreateId(string queue, string messageKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentException.ThrowIfNullOrEmpty(messageKey);

        return Escape(queue) + "/" + Escape(messageKey);

        static string Escape(string part)
        {
            return part.Replace("%", "%25", StringComparison.Ordinal).Replace("/", "%2F", StringComparison.Ordinal);
        }
    }
}
