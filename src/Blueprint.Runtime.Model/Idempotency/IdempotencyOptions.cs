using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// Options for the <see cref="IIdempotencyStore"/> that apply to every operation with an
/// <see cref="IdempotencyKeyAttribute"/> property (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// Configure with <c>services.Configure&lt;IdempotencyOptions&gt;(...)</c>.
/// </remarks>
[PublicAPI]
public sealed class IdempotencyOptions
{
    /// <summary>
    /// Gets or sets how long a record answers a repeat of its key, for an operation whose
    /// <see cref="IdempotencyKeyAttribute.RetainForHours"/> is not set: a day by default. Must be positive.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(24);
}
