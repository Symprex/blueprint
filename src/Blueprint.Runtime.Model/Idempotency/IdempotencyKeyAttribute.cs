using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// Marks the one property of an operation that carries the client's idempotency key, so that a repeat of a request already
/// answered gets the first answer again instead of being run again. The property is an <see cref="IdempotencyKey"/>?,
/// which is only ever a valid key; any other type is refused at compile time (BPP011).
/// </summary>
/// <remarks>
/// <para>
/// The property is bound from the <c>Idempotency-Key</c> header of draft-ietf-httpapi-idempotency-key-header, which Blueprint
/// picks: it needs no <c>[FromHeader]</c>, and any other binding is refused (BPP011). A key sent as the draft's quoted
/// Structured Field String is the same key as its value sent bare.
/// </para>
/// <para>
/// Once the request is authorised and validated, and before its unit of work begins, the generated pipeline looks the key
/// up in the <see cref="IIdempotencyStore"/>. A record for the same operation, caller and tenant whose request hash matches
/// is replayed: its status code, headers and content are restored, its links are made again for this request, and the
/// handler does not run. Otherwise the handler runs, and its successful result is added to the store before the unit of
/// work save, so the record and the change commit together or not at all.
/// </para>
/// <para>
/// The key is scoped to the operation, the caller (<c>IUserAuthorisationContext.Id</c>) and the tenant, so one caller never
/// gets another's result. A nested execution ignores it: its root owns the save. A stored key brings the
/// <c>db-concurrency-conflict</c> rerun with it, so a concurrent duplicate, whose insert of the record is refused, is rerun
/// and replays the winner's record. A replay answers with what was stored, never with the resource loaded again. A
/// legacy <c>ResourceEvent</c> is never stored, so a key on an operation that returns one is refused (BPP012). Being a
/// property, the key travels through an <c>[Expose]</c> gateway as any other header-bound property does. See
/// <c>docs/adr/0003-replaying-a-repeated-request-from-an-idempotency-store.md</c>.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class IdempotencyKeyAttribute : Attribute
{
    /// <summary>
    /// Gets or sets how many hours a record of this operation answers a repeat of its key, instead of the store-wide
    /// <see cref="IdempotencyOptions.Retention"/> (a day by default). Left unset it is the
    /// store-wide retention; setting one that is not positive, or is more than 87600 (ten years), is refused at compile time (BPP011).
    /// </summary>
    public int RetainForHours { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the key is only forwarded: the operation sends it on, as a header, to a
    /// downstream operation that stores it, and stores nothing itself. A forwarded key needs no <see cref="IIdempotencyStore"/>,
    /// gets no concurrency rerun and none of the store's compile-time checks, and the pipeline neither looks it up nor
    /// records it. The OpenAPI document still describes the <c>Idempotency-Key</c> header, and the 400 and 422 the downstream
    /// operation answers with, which the forward passes back. Like any key, the header is optional unless forced, with
    /// <see cref="Required"/> or the app's <c>RequireIdempotencyKeys()</c>. An <c>[Expose]</c> gateway is documented so
    /// without it.
    /// </summary>
    public bool Forwarded { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a request must send the key. By default it is optional, so a client that does
    /// not know about the key keeps working: a request with a key is answered from the store when it repeats, and a request
    /// without one runs as it would without the store. Set to <see langword="true"/> to answer a request without a key with a
    /// 400 (<c>idempotency_key_invalid</c>), and to mark the header required in the OpenAPI document. An app can force every
    /// operation's key with <c>RequireIdempotencyKeys()</c> instead. A key that is sent but is not an <see cref="IdempotencyKey"/>
    /// (only whitespace, over 255 characters, or a character outside visible ASCII and space) is a 400 either way.
    /// </summary>
    public bool Required { get; set; }
}
