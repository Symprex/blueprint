using Blueprint.Runtime.Http;

namespace Blueprint.Runtime.Exec;

/// <summary>
/// The outcome of one execution of an operation, as an <see cref="IOperationCompletionObserver"/> is told of it: its
/// context, its final result, when it started and how long it took.
/// </summary>
/// <remarks>
/// <para>
/// A struct, so telling an observer allocates nothing, and one that more can be added to without breaking an observer
/// that reads only what is here now.
/// </para>
/// <para>
/// The start is read once from the host's <see cref="TimeProvider"/> (the system clock when it has none), and the elapsed
/// time measured on the monotonic clock, so adjusting the wall clock while the operation runs does not distort it.
/// </para>
/// </remarks>
public readonly struct OperationCompletion
{
    /// <summary>
    /// Initialises a new instance of the <see cref="OperationCompletion"/> struct. The executor shell makes one for every
    /// execution an observer applies to; an observer's own tests may make one to tell it of an outcome.
    /// </summary>
    /// <param name="context">The context the operation executed with.</param>
    /// <param name="result">The final result the operation returned.</param>
    /// <param name="startedAt">When the execution started, by the wall clock.</param>
    /// <param name="elapsed">How long the execution took, by the monotonic clock.</param>
    public OperationCompletion(ApiOperationContext context, OperationResult result, DateTimeOffset startedAt, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(result);

        this.Context = context;
        this.Result = result;
        this.StartedAt = startedAt;
        this.Elapsed = elapsed;
    }

    /// <summary>
    /// Gets the context the operation executed with: its descriptor, operation and caller. The executor shell tells no
    /// observer of an operation executed nested, so of a root's only.
    /// </summary>
    public ApiOperationContext Context { get; }

    /// <summary>
    /// Gets the final result the operation returned. A failure is the <see cref="UnhandledExceptionResult"/> or
    /// <see cref="ValidationFailedResult"/> the executor shell translated a thrown exception into;
    /// <see cref="OperationResult.WasSuccessful"/> tells a success from a failure.
    /// </summary>
    public OperationResult Result { get; }

    /// <summary>
    /// Gets the result the operation's handler returned, as its generated pipeline marked it on reaching its commit point:
    /// after its unit-of-work save and outbox commit, where it has them. <see langword="null"/> when the execution never
    /// reached that point, because it failed first or was answered from an idempotency record, or when its pipeline is
    /// hand-written and marks none. The executor shell sets it; an observer's own tests may set it to tell it of an
    /// execution that reached its commit point.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is set even when <see cref="Result"/> is a failure: a step after the commit point, such as the flush of background
    /// tasks, a resource expansion or the completion of the Rebus transaction, can still fail the execution. An observer
    /// that records what an operation did, as the audit sink does, records this rather than <see cref="Result"/>. A
    /// <c>[RetryOn]</c> execution has its last attempt's, or none, never an earlier attempt's.
    /// </para>
    /// <para>
    /// Reaching its commit point does not mean an operation saved anything. Every generated pipeline marks it, so one with
    /// nothing to save (a query, an operation with <c>[DoNotSaveChanges]</c> or with no unit of work registered, a gateway
    /// forward) is marked as well, straight after its handler where there is no save or outbox commit to make. Such an
    /// execution that a later step fails is still marked, and so still audited.
    /// </para>
    /// </remarks>
    public OperationResult? CommittedResult { get; init; }

    /// <summary>
    /// Gets a value indicating whether the execution reached its commit point (after its unit-of-work save and outbox
    /// commit, where it has them): whether <see cref="CommittedResult"/> is set.
    /// </summary>
    public bool IsCommitted => this.CommittedResult is not null;

    /// <summary>
    /// Gets when the execution started, read once from the host's <see cref="TimeProvider"/>.
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Gets how long the execution took, measured on the monotonic clock. It covers the operation's pipeline, from before
    /// it starts to its final result, and not the writing of an HTTP response, which comes after.
    /// </summary>
    public TimeSpan Elapsed { get; }

    /// <summary>
    /// Gets when the execution ended: <see cref="StartedAt"/> plus <see cref="Elapsed"/>.
    /// </summary>
    public DateTimeOffset EndedAt => this.StartedAt + this.Elapsed;

    /// <summary>
    /// Gets the HTTP status the result is written with, as <see cref="HttpStatusMapping.GetStatusCode"/> maps
    /// it, or <see langword="null"/> when the operation was not executed in an HTTP request, its result writes no status
    /// of its own, or the app has registered an <see cref="IHttpResultWriter"/>, which may write any result with a status of
    /// its own that cannot be known before it has written it. A <see cref="ValidationFailedResult"/> or
    /// <see cref="UnhandledExceptionResult"/> of an operation whose descriptor does not declare that failure outcome is
    /// <see langword="null"/> too, as the executor writes no response for it.
    /// </summary>
    /// <remarks>
    /// It is mapped from the result rather than read from the response, which is not yet written when observers are told.
    /// It is mapped each time it is read, so an observer that never reads it pays nothing for it.
    /// </remarks>
    public int? HttpStatusCode =>
        this.Context.HttpContext is null || this.Context.ServiceProvider.GetService(typeof(IHttpResultWriter)) is not null
            ? null
            : this.Result is ValidationFailedResult or UnhandledExceptionResult
                && !HttpOperationResultExecutor.DescriptorSupportsFailureResult(this.Context.Descriptor, this.Result)
                ? null
                : HttpStatusMapping.GetStatusCode(this.Result);
}
