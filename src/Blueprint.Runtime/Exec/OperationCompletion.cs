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
    /// Gets the context the operation executed with: its descriptor, operation, caller and
    /// <see cref="ApiOperationContext.IsNested"/>.
    /// </summary>
    public ApiOperationContext Context { get; }

    /// <summary>
    /// Gets the final result the operation returned. A failure is the <see cref="UnhandledExceptionResult"/> or
    /// <see cref="ValidationFailedResult"/> the executor shell translated a thrown exception into;
    /// <see cref="OperationResult.WasSuccessful"/> tells a success from a failure.
    /// </summary>
    public OperationResult Result { get; }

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
    /// A nested execution shares its root's HTTP request, so it has the status its own result maps to, though only the
    /// root's result is written. It is mapped each time it is read, so an observer that never reads it pays nothing for it.
    /// </remarks>
    public int? HttpStatusCode =>
        this.Context.HttpContext is null || this.Context.ServiceProvider.GetService(typeof(IHttpResultWriter)) is not null
            ? null
            : this.Result is ValidationFailedResult or UnhandledExceptionResult
                && !HttpOperationResultExecutor.DescriptorSupportsFailureResult(this.Context.Descriptor, this.Result)
                ? null
                : HttpStatusMapping.GetStatusCode(this.Result);
}
