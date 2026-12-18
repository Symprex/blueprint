using JetBrains.Annotations;

namespace Blueprint.Rebus;

/// <summary>
/// Options for the Rebus inbox, which drops a redelivered message rather than handle it again (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// Configure with <c>services.Configure&lt;RebusInboxOptions&gt;(...)</c>.
/// </remarks>
[PublicAPI]
public sealed class RebusInboxOptions
{
    /// <summary>
    /// Gets or sets how long a handled message's id is kept, during which a redelivery of it is dropped: seven days by
    /// default, so it outlasts Rebus's own retries and a replay from the error queue. Must be positive. The message
    /// inbox's clean-up deletes the id once it has expired.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
}
