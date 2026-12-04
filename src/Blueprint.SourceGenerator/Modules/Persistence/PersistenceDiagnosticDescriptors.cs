using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Diagnostics for an operation's unit of work persistence, reported by <see cref="UnitOfWorkModule"/>.
/// </summary>
internal static class PersistenceDiagnosticDescriptors
{
    private const string Category = "Blueprint.Persistence";

    /// <summary>
    /// BPP002: a <c>[ConcurrencyConflictError]</c> names no static <c>ApiExceptionFactory</c> of the operation it is applied to, so
    /// the pipeline has no factory to answer a concurrency conflict with.
    /// </summary>
    public static readonly DiagnosticDescriptor ConcurrencyConflictErrorIsNotAFactory = new(
        id: "BPP002",
        title: "[ConcurrencyConflictError] must name a static ApiExceptionFactory",
        messageFormat: "[ConcurrencyConflictError(\"{0}\")] on '{1}' names no static ApiExceptionFactory field or property of '{1}' called '{0}' that the generated pipeline can read",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[ConcurrencyConflictError] names, usually with nameof, a static ApiExceptionFactory field or property declared on the operation class itself. The generated pipeline, a class of its own, reads it to answer a unit of work save that meets a concurrency conflict, so it cannot be private or have a private getter, and must be public when the operation comes from a referenced assembly.");

    /// <summary>
    /// BPP009: an <c>[IdempotencyKey]</c> operation that cannot be rerun on a refused save, so a concurrent duplicate whose
    /// record insert is refused could not be answered with the winner's replay.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyCannotRerun = new(
        id: "BPP009",
        title: "An [IdempotencyKey] operation must be one Blueprint can rerun",
        messageFormat: "'{0}' has an [IdempotencyKey], which reruns it when a concurrent duplicate's save is refused so that the duplicate gets the first request's result, but {1}. Remove what stops the rerun, or the [IdempotencyKey]; to only pass a key on to another service, mark it [IdempotencyKey(Forwarded = true)].",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Two requests with one key can both find no record and both try to add it; the unit of work save refuses the second. A stored key makes the pipeline rerun the operation on that refusal, as [RetryOn(RetryOnAttribute.DbConcurrencyConflict)] does, and the rerun finds the first's record and replays it. An operation with [DoNotSaveChanges] or [NoRebusTransaction], a background task, or one that reads a Stream cannot be rerun.");

    /// <summary>
    /// BPP010: an <c>[IdempotencyKey]</c> operation that is <c>[AllowAnonymous]</c>, whose key has no caller to be scoped to.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyOnAnonymousOperation = new(
        id: "BPP010",
        title: "[IdempotencyKey] cannot be used on an [AllowAnonymous] operation",
        messageFormat: "'{0}' has an [IdempotencyKey] and [AllowAnonymous]: a key is scoped to the caller, and an anonymous caller has none, so one caller could replay another's result. Remove [AllowAnonymous], or the [IdempotencyKey].",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A stored result is looked up by the operation, the caller and the key. An anonymous request has no caller, so any request that guessed or reused a key would be answered with another's result. Require authentication, or do not store the operation's results.");

    /// <summary>
    /// BPP011: an operation with more than one <c>[IdempotencyKey]</c> property, one that is not a <see cref="string"/>, or a
    /// <c>RetainForHours</c> that is not between 1 and 87600.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyPropertyInvalid = new(
        id: "BPP011",
        title: "[IdempotencyKey] must be on one string property, with a RetainForHours of 1 to 87600 if set",
        messageFormat: "'{0}' has an invalid [IdempotencyKey]: {1}",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "An operation's key is one string, bound from the Idempotency-Key header, which Blueprint picks: the property needs no binding attribute, and any other than [FromHeader(\"Idempotency-Key\")] is refused. Put [IdempotencyKey] on exactly one property of type string. If RetainForHours is set it must be a positive number of hours, at most 87600 (ten years); leave it unset to use the store-wide retention.");

    /// <summary>
    /// BPP012: an <c>[IdempotencyKey]</c> operation whose declared result cannot be stored and replayed.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyResultNotReplayable = new(
        id: "BPP012",
        title: "[IdempotencyKey] needs a result that can be stored and replayed",
        messageFormat: "'{0}' has an [IdempotencyKey], but its declared result {1}",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A replay answers a repeat from the stored status code, headers and JSON content. A file, stream, proxied or plain text result has no content to store; a resource event with no declared resource type (a non-generic ResourceEvent or ResourceEventResult) has data a replay cannot read back as one type; a resource event whose data a self query loads after the save (a DeferredResourceEventResult<T> or a ResourceEvent) cannot have that data in the record the save writes, and a replay never loads the resource again; content with Expandable<T> properties would be stored unexpanded, as a replay does not expand it again; and a Results<> union of more than one content type cannot be read back as one. Remove [IdempotencyKey], or return a result with one stored content type.");

    /// <summary>
    /// BPP013: an <c>[IdempotencyKey]</c> operation whose declared result is never recorded, so the key never replays.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyResultNeverRecorded = new(
        id: "BPP013",
        title: "[IdempotencyKey] on a result that is never recorded",
        messageFormat: "'{0}' has an [IdempotencyKey], but its declared result {1}, which is never recorded, so a repeat with the same key runs again",
        category: Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A replay answers a repeat from the stored status code, headers and JSON content. A RedirectResult, or an HttpResult other than a plain text or proxied one, writes its own response, which a record does not store, so the record step stores nothing and a repeat with the same key runs its handler again. Nothing is answered wrongly, but the key does nothing. Return a result with JSON content to have repeats replayed, or remove [IdempotencyKey].");
}
