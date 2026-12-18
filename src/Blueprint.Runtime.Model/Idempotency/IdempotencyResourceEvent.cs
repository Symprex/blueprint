using Blueprint.Model;
using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// The resource event an <see cref="IdempotencyRecord"/> answers with: what a replay rebuilds the event from (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, #213).
/// </summary>
/// <remarks>
/// <para>
/// Never holds the event's <c>SecureData</c>, which is kept out of the store: a replay answers without it.
/// </para>
/// <para>
/// The event's data is the record's <see cref="IdempotencyRecord.Content"/>, as the handler gave it, and a replay answers
/// with it as it was, never loading the resource again. A legacy <c>ResourceEvent</c> is never recorded, so a key on an
/// operation that returns one is refused at compile time (BPP012).
/// </para>
/// </remarks>
[PublicAPI]
public sealed class IdempotencyResourceEvent
{
    /// <summary>
    /// Gets or sets which result the event was, and so what a replay rebuilds.
    /// </summary>
    public IdempotencyResourceEventKind Kind { get; set; }

    /// <summary>
    /// Gets or sets the event's id.
    /// </summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the event's change type.
    /// </summary>
    public ChangeType ChangeType { get; set; }

    /// <summary>
    /// Gets or sets the id of the resource the event changed, or <see langword="null"/> when the event had none.
    /// </summary>
    public string? ResourceId { get; set; }

    /// <summary>
    /// Gets or sets the metadata the handler gave the event, as a JSON object, or <see langword="null"/> when it gave none.
    /// </summary>
    public string? Metadata { get; set; }

    /// <summary>
    /// Gets or sets the event's changed values, as a JSON object, or <see langword="null"/> when it had none.
    /// </summary>
    public string? ChangedValues { get; set; }

    /// <summary>
    /// Gets or sets the correlation id the handler gave the event, or <see langword="null"/> when the pipeline was to stamp
    /// it, which it does again for the replay.
    /// </summary>
    public string? CorrelationId { get; set; }
}

/// <summary>
/// Which resource event result an <see cref="IdempotencyResourceEvent"/> was. Stored, so a value is never renumbered.
/// </summary>
[PublicAPI]
public enum IdempotencyResourceEventKind
{
    /// <summary>A <c>ResourceEventResult&lt;T&gt;</c>, whose data the handler gave.</summary>
    ResourceEventResult = 1,

    /// <summary>A <c>KeyOnlyResourceEventResult</c>, which has no data.</summary>
    KeyOnlyResourceEventResult = 2,
}
