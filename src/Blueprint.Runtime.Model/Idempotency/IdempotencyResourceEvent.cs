using Blueprint.Model;
using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// The resource event an <see cref="IdempotencyRecord"/> answers with: what a replay rebuilds the event from (ADR 0003, #213).
/// </summary>
/// <remarks>
/// <para>
/// Never holds the event's <c>SecureData</c>, which is kept out of the store: a replay answers without it.
/// </para>
/// <para>
/// An event's data is the record's <see cref="IdempotencyRecord.Content"/> when the handler gave it. A self-queried event's is
/// not stored: its record is added before the self query's save, so it commits with the change, and a replay runs
/// <see cref="SelfQuery"/> again for the resource as it is now, as a <c>GET</c> of the event's <c>Location</c> would.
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
    /// Gets or sets the id of the resource the event changed, or <see langword="null"/> when it was not known before the self
    /// query, which a replay derives it from again.
    /// </summary>
    public string? ResourceId { get; set; }

    /// <summary>
    /// Gets or sets the full name of the event's self query's operation type, which a replay finds it among the app's
    /// operations by, or <see langword="null"/> when the event has no self query to run.
    /// </summary>
    public string? SelfQueryOperation { get; set; }

    /// <summary>
    /// Gets or sets the event's self query as JSON, written with the app's serializer, or <see langword="null"/> when it has
    /// none.
    /// </summary>
    public string? SelfQuery { get; set; }

    /// <summary>
    /// Gets or sets the metadata the handler gave the event, as a JSON object, or <see langword="null"/> when it gave none.
    /// What the pipeline stamps on a legacy event (its caller's and request's metadata) is stamped again for the replay.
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
    /// <summary>A legacy <c>Blueprint.Http.ResourceEvent</c>, answered as a 200 with the event.</summary>
    ResourceEvent = 0,

    /// <summary>A <c>ResourceEventResult&lt;T&gt;</c>, whose data the handler gave.</summary>
    ResourceEventResult = 1,

    /// <summary>A <c>DeferredResourceEventResult&lt;T&gt;</c>, whose data its self query loads.</summary>
    DeferredResourceEventResult = 2,

    /// <summary>A <c>KeyOnlyResourceEventResult</c>, which has no data.</summary>
    KeyOnlyResourceEventResult = 3,
}
