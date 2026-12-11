namespace Blueprint.Marten.MessageInbox;

/// <summary>
/// Options for <see cref="ExpiredMessageInboxEntryCleanupService"/>.
/// </summary>
/// <remarks>
/// Configure with <c>services.Configure&lt;ExpiredMessageInboxEntryCleanupOptions&gt;(...)</c>.
/// </remarks>
public sealed class ExpiredMessageInboxEntryCleanupOptions
{
    /// <summary>
    /// Gets or sets how often expired entries are deleted: hourly by default. Must be positive.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets how many expired entries one delete statement removes: 10000 by default. A pass repeats the statement
    /// until one deletes fewer, so a large backlog is cleared in pieces that each stay short. Must be positive.
    /// </summary>
    public int BatchSize { get; set; } = 10_000;

    /// <summary>
    /// Gets or sets a value indicating whether the service deletes expired entries. Turn it off where another job, or a
    /// database policy, removes them. An expired entry never drops a delivery whether or not it is deleted.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
