using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Auditing;

/// <summary>
/// The <see cref="IOperationCompletionObserver"/> <c>AddAuditSink</c> registers for an <see cref="IAuditSink"/>: it records
/// the successful executions of every operation not marked <see cref="DoNotAuditAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// It writes through <see cref="PipelineHelpers.ExecuteAuditSinkAsync"/>, so what an <see cref="IAuditSink"/> has always been
/// given is unchanged: the <c>blueprint.audit.*</c> events, recorded on the activity of the context (the host's, which is
/// still open here, rather than the pipeline's, which has been disposed), the best-effort swallowing of a sink that throws,
/// and the deferral of a nested operation's record to its root, which writes it once it has succeeded.
/// </para>
/// <para>
/// Observers are told after the executor shell has translated any exception, so a failure arrives as a result that is not
/// successful and is never recorded. The record is written after the pipeline's background tasks are flushed, not before.
/// </para>
/// </remarks>
/// <param name="auditSink">The sink to write the records to.</param>
internal sealed class AuditSinkCompletionObserver(IAuditSink auditSink) : IOperationCompletionObserver
{
    /// <inheritdoc />
    public bool AppliesTo(ApiOperationDescriptor descriptor)
    {
        foreach (var attribute in descriptor.TypeAttributes)
        {
            if (attribute is DoNotAuditAttribute)
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public ValueTask OnCompletedAsync(OperationCompletion completion)
    {
        if (!completion.Result.WasSuccessful)
        {
            return default;
        }

        return new ValueTask(PipelineHelpers.ExecuteAuditSinkAsync(
            auditSink,
            completion.Context,
            completion.Result,
            completion.Context.Descriptor.OperationType.Name));
    }
}
