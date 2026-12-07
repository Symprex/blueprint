using Blueprint.Model;

namespace Blueprint.Runtime.Exec;

/// <summary>
/// Is told of the outcome of every execution of the operations it applies to, success or failure, once the outcome is
/// final: for telemetry such as recording which clients call which operations, and how they fare.
/// </summary>
/// <remarks>
/// <para>
/// Register one with <c>AddOperationCompletionObserver&lt;T&gt;()</c>, as a singleton; several may be. The executor shell
/// tells them, so an operation is observed however it is executed: over HTTP, from a message or as a background task. An
/// operation executed nested in another is not observed: it is part of its root's execution, which is, and it takes the
/// fast path of an operation no observer applies to.
/// </para>
/// <para>
/// A failure can come after the operation reached its commit point: a generated pipeline marks that point after its
/// unit-of-work save and outbox commit, where it has them, and before its background task flush, its resource expansion
/// and its Rebus transaction's completion, any of which can still fail it. <see cref="OperationCompletion.CommittedResult"/>
/// is the handler's result as marked there, set even when <see cref="OperationCompletion.Result"/> is that failure, and
/// <see cref="OperationCompletion.IsCommitted"/> says whether there is one. It does not mean anything was saved: every
/// generated pipeline marks it, one with nothing to save (a query's, a <c>[DoNotSaveChanges]</c> operation's) included,
/// so such an execution that a later step fails is still marked.
/// </para>
/// <para>
/// <see cref="AppliesTo"/> is asked once per operation, the first time it executes, and the answer kept for the
/// executor's lifetime. An operation no observer applies to is executed exactly as it would be with none registered: its
/// completion is not timed and nothing is allocated for it.
/// </para>
/// <para>
/// The observers that apply are told one after another, in registration order, after the shell has translated any
/// exception into the result the operation returns, so a failure arrives as an <see cref="UnhandledExceptionResult"/> or
/// <see cref="ValidationFailedResult"/>. The result is returned to the host only once every observer has finished, so an
/// observer that does slow work delays every operation it applies to; hand such work off rather than await it.
/// </para>
/// <para>
/// Though the pipeline has returned, observers are told as it left the operation: under the tenant its tenant resolution
/// made current in the <c>ITenantAccessor</c> (the caller's own, when it resolved none), and, for a <c>[RetryOn]</c>
/// operation executed outside an HTTP request, with the context's <see cref="ApiOperationContext.ServiceProvider"/> still
/// the scope of the attempt whose result it is, which is disposed once every observer has been told. Should disposing it
/// fail, the result returned to the host is that failure, an <see cref="UnhandledExceptionResult"/>, though every observer
/// was told of the result before it, a success included. The other way round, should the <c>ITenantAccessor</c> refuse
/// the tenant as the executor makes it current again, before any observer is told, the result returned is that failure,
/// an <see cref="UnhandledExceptionResult"/>, and no observer is told of it, though the operation may have succeeded and
/// committed its change.
/// </para>
/// <para>
/// An observer never changes the outcome. One that throws, from <see cref="AppliesTo"/> or
/// <see cref="OnCompletedAsync"/>, is recorded as a <c>blueprint.observer.failed</c> event on the operation's
/// <see cref="ApiOperationContext.Activity"/>, and the next observer is still told; one whose <see cref="AppliesTo"/>
/// throws is treated as not applying. An observer is not cancelled with the operation, and as a singleton may be told of
/// many executions at once.
/// </para>
/// </remarks>
public interface IOperationCompletionObserver
{
    /// <summary>
    /// Determines whether this observer is told of the executions of the given operation. Asked once per operation, so it
    /// must answer from the descriptor alone.
    /// </summary>
    /// <param name="descriptor">The operation's descriptor.</param>
    /// <returns><see langword="true"/> to be told of every execution of the operation; otherwise <see langword="false"/>.</returns>
    bool AppliesTo(ApiOperationDescriptor descriptor);

    /// <summary>
    /// Is told of an execution of an operation this observer applies to, once its result is final.
    /// </summary>
    /// <param name="completion">The execution's context, result and timing.</param>
    /// <returns>A task that completes when the observer has finished with the completion.</returns>
    ValueTask OnCompletedAsync(OperationCompletion completion);
}
