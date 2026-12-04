namespace Blueprint.Marten.Idempotency;

/// <summary>
/// Options for <see cref="ExpiredIdempotencyRecordCleanupService"/>.
/// </summary>
/// <remarks>
/// Configure with <c>services.Configure&lt;ExpiredIdempotencyRecordCleanupOptions&gt;(...)</c>.
/// </remarks>
public sealed class ExpiredIdempotencyRecordCleanupOptions
{
    /// <summary>
    /// Gets or sets how often expired records are deleted: hourly by default. Must be positive.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets how many expired records one delete statement removes: 10000 by default. A pass repeats the statement
    /// until one deletes fewer, so a large backlog is cleared in pieces that each stay short. Must be positive.
    /// </summary>
    public int BatchSize { get; set; } = 10_000;

    /// <summary>
    /// Gets or sets a value indicating whether the service deletes expired records. Turn it off where another job, or a
    /// database policy, removes them. Expired records are never replayed whether or not they are deleted.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
