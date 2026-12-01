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
    /// its own after the handler to be refused. Another policy reruns on what the handler throws, so it needs no save.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithoutSave = new(
        id: "BPP003",
        title: "[RetryOn(\"db-concurrency-conflict\")] needs a unit of work save",
        messageFormat: "[RetryOn(\"db-concurrency-conflict\")] on '{0}' has nothing to rerun: the operation has [DoNotSaveChanges], so the pipeline makes no save of its own after the handler to be refused",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[RetryOn(\"db-concurrency-conflict\")] reruns an operation whose unit of work save, made by the generated pipeline after the handler, is refused. An operation with [DoNotSaveChanges] saves for itself, and its own save's refusal is not rerun. Remove one of the two attributes. Other retry policies rerun on what the operation throws, and may be used with [DoNotSaveChanges].");

    /// <summary>
    /// BPP004: <c>[RetryOn]</c> on an operation with <c>[NoRebusTransaction]</c>, whose sends join the host's transaction and
    /// so survive a failed attempt.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithoutRebusTransaction = new(
        id: "BPP004",
        title: "[RetryOn] needs the pipeline's Rebus transaction",
        messageFormat: "[RetryOn({1})] on '{0}' would send a failed attempt's messages: with [NoRebusTransaction] they join the host's transaction, which the rerun does not discard",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A rerun is safe only if what the failed attempt sent is discarded with it. The pipeline's own Rebus transaction is disposed uncompleted when an attempt fails, dropping its messages. With [NoRebusTransaction] there is none, and a message sent through IBus goes out with the host's transaction (a received message's) or at once. Remove one of the two attributes.");

    /// <summary>
    /// BPP005: <c>[RetryOn]</c> names a number of reruns outside 1 to <c>RetryOnAttribute.MaxTimes</c>. Left out, the
    /// policy's own applies.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnCountOutOfRange = new(
        id: "BPP005",
        title: "[RetryOn] must rerun 1 to 5 times",
        messageFormat: "[RetryOn({2}, Times = {0})] on '{1}' must ask for 1 to 5 reruns",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each rerun runs the whole pipeline again in a fresh scope. Fewer than one does nothing: leave Times out for as many as the policy says. A failure that persists through five reruns will not be fixed by more, and the caller is better answered with it.");

    /// <summary>
    /// BPP006: <c>[RetryOn]</c> on an operation with a <c>Stream</c> property, which the first attempt reads to its end and
    /// a rerun would be handed at its end.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithStream = new(
        id: "BPP006",
        title: "[RetryOn] cannot rerun an operation that reads a stream",
        messageFormat: "[RetryOn({2})] on '{0}' would rerun it with '{1}' already read: a stream is read once, so the rerun would see an empty body",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A Stream property, or one of a type derived from Stream, is handed the request body as it arrives, unbuffered, or a stream its in-process caller made. The first attempt reads it, and a rerun is handed the same stream at its end, so it would save an empty upload. Remove [RetryOn], or take the body as something that can be read again, such as a byte array or a multipart file.");

    /// <summary>
    /// BPP007: <c>[RetryOn]</c> on a background task, whose context the task executor restores into the task's own scope,
    /// which an attempt's scope would not have.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnOnBackgroundTask = new(
        id: "BPP007",
        title: "[RetryOn] cannot rerun a background task",
        messageFormat: "[RetryOn({1})] on '{0}' would run it without its restored context: a background task's tenant and user are restored into its own scope, and each attempt runs in a scope of its own",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The task executor restores the context captured when the task was scheduled (IBackgroundTaskContextProvider.RestoreContext) into the scope it creates for the task. Every [RetryOn] attempt runs in a scope of its own, which would not have it. Remove [RetryOn] and let the task runner retry the failed task, which restores its context each time.");

    /// <summary>
    /// BPP008: <c>[RetryOn]</c> names no policy: its name is null, empty or whitespace, which no policy can be registered
    /// under. Any other name compiles; whether a policy has it is known only to the running application.
    /// </summary>
    public static readonly DiagnosticDescriptor RetryOnWithoutPolicyName = new(
        id: "BPP008",
        title: "[RetryOn] must name a retry policy, once",
        messageFormat: "[RetryOn({0})] on '{1}' {2}",
        category: Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[RetryOn] reruns an operation when an attempt fails in a way its named retry policy covers. A policy is registered under a name that is not empty or whitespace: \"db-concurrency-conflict\" (RetryOnAttribute.DbConcurrencyConflict) is built in, and the application registers others with AddRetryPolicy. An operation names each policy once, since a second attribute for it would never be reached: the first, in source order, owns every failure the policy matches. Whether a non-empty name is registered is checked when the application's pipelines are made.");
}
