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
    /// BPP003: <c>[RetryOn("db-concurrency-conflict")]</c> on an operation with <c>[DoNotSaveChanges]</c>, whose pipeline makes no save of
    /// its own after the handler to be refused.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithoutSave = new(
        id: "BPP003",
        title: "[RetryOn(\"db-concurrency-conflict\")] needs a unit of work save",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\")] on '{0}' has nothing to rerun: the operation has [DoNotSaveChanges], so the pipeline makes no save of its own after the handler to be refused",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[RetryOn(\"db-concurrency-conflict\")] reruns an operation whose unit of work save, made by the generated pipeline after the handler, is refused. An operation with [DoNotSaveChanges] saves for itself, and its own save's refusal is not rerun. Remove one of the two attributes.");

    /// <summary>
    /// BPP004: <c>[RetryOn("db-concurrency-conflict")]</c> on an operation with <c>[NoRebusTransaction]</c>, whose sends join the host's
    /// transaction and so survive a refused attempt.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithoutRebusTransaction = new(
        id: "BPP004",
        title: "[RetryOn(\"db-concurrency-conflict\")] needs the pipeline's Rebus transaction",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\")] on '{0}' would send a refused attempt's messages: with [NoRebusTransaction] they join the host's transaction, which the rerun does not discard",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A rerun is safe only if what the refused attempt sent is discarded with it. The pipeline's own Rebus transaction is disposed uncompleted on a refusal, dropping its messages. With [NoRebusTransaction] there is none, and a message sent through IBus goes out with the host's transaction (a received message's) or at once. Remove one of the two attributes.");

    /// <summary>
    /// BPP005: <c>[RetryOn("db-concurrency-conflict")]</c> asks for a number of reruns outside 1 to <c>RetryOnAttribute.MaxTimes</c>.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnCountOutOfRange = new(
        id: "BPP005",
        title: "[RetryOn(\"db-concurrency-conflict\")] must rerun 1 to 5 times",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\", Times = {0})] on '{1}' must ask for 1 to 5 reruns",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each rerun runs the whole pipeline again in a fresh scope. Fewer than one does nothing; a save refused more than five times in a row is contention that rerunning will not fix, and the caller is better answered with the 409.");

    /// <summary>
    /// BPP006: <c>[RetryOn("db-concurrency-conflict")]</c> on an operation with a <c>Stream</c> property, which the first attempt reads to
    /// its end and a rerun would be handed at its end.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithStream = new(
        id: "BPP006",
        title: "[RetryOn(\"db-concurrency-conflict\")] cannot rerun an operation that reads a stream",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\")] on '{0}' would rerun it with '{1}' already read: a stream is read once, so the rerun would see an empty body",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A Stream property, or one of a type derived from Stream, is handed the request body as it arrives, unbuffered, or a stream its in-process caller made. The first attempt reads it, and a rerun is handed the same stream at its end, so it would save an empty upload. Remove [RetryOn], or take the body as something that can be read again, such as a byte array or a multipart file.");

    /// <summary>
    /// BPP007: <c>[RetryOn("db-concurrency-conflict")]</c> on a background task, whose context the task executor restores into the task's own
    /// scope, which an attempt's scope would not have.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnOnBackgroundTask = new(
        id: "BPP007",
        title: "[RetryOn(\"db-concurrency-conflict\")] cannot rerun a background task",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\")] on '{0}' would run it without its restored context: a background task's tenant and user are restored into its own scope, and each attempt runs in a scope of its own",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The task executor restores the context captured when the task was scheduled (IBackgroundTaskContextProvider.RestoreContext) into the scope it creates for the task. Every [RetryOn] attempt runs in a scope of its own, which would not have it. Remove [RetryOn] and let the task runner retry the failed task, which restores its context each time.");

    /// <summary>
    /// BPP008: <c>[RetryOn]</c> names a policy other than <c>db-concurrency-conflict</c>, the only one there is yet.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnUnknownPolicy = new(
        id: "BPP008",
        title: "[RetryOn] must name a known retry policy",
        messageFormat: "[RetryOn(\"{0}\")] on '{1}' names no retry policy: the only one is \"db-concurrency-conflict\"",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[RetryOn] reruns an operation when the failure its named policy covers happens. \"db-concurrency-conflict\" (RetryOnAttribute.DbConcurrencyConflict), a unit of work save refused because another request wrote first, is the only policy yet; named policies registered by the application are planned.");

    /// <summary>
    /// BPP009: an <c>[IdempotencyKey]</c> operation without <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c>, so a concurrent
    /// duplicate whose record insert is refused would be answered with the 409 rather than the winner's replay.
    /// </summary>
    public static readonly DiagnosticDescriptor IdempotencyKeyWithoutRetry = new(
        id: "BPP009",
        title: "[IdempotencyKey] needs [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]",
        messageFormat: "'{0}' has an [IdempotencyKey] but no [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]: a concurrent duplicate's record would be refused and answered with a conflict instead of the first request's result. Add [RetryOn(RetryOnAttribute.DbConcurrencyConflict)] to '{0}' itself: it is not inherited from a base class.",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Two requests with one key can both find no record and both try to add it; the unit of work save refuses the second. [RetryOn(RetryOnAttribute.DbConcurrencyConflict)] reruns it, and the rerun finds the first's record and replays it. Without it the second caller is told of a conflict.");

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
        description: "An operation's key is one string, usually bound from the Idempotency-Key header. Put [IdempotencyKey] on exactly one property of type string. If RetainForHours is set it must be a positive number of hours, at most 87600 (ten years); leave it unset to use the store-wide retention.");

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
        description: "A replay answers a repeat from the stored status code, headers and JSON content. A file, stream, proxied or plain text result has no content to store; a resource event is not replayed yet (Symprex/blueprint#213); content with Expandable<T> properties would be stored unexpanded, as a replay does not expand it again; and a Results<> union of more than one content type cannot be read back as one. Remove [IdempotencyKey], or return a result with one stored content type.");
}
