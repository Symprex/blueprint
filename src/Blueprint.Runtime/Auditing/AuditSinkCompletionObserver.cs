using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Blueprint.Auditing;

/// <summary>
/// The <see cref="IOperationCompletionObserver"/> <c>AddBlueprintApi</c> registers, once, for whatever <see cref="IAuditSink"/>
/// the container holds: it records the successful executions of every operation not marked <see cref="DoNotAuditAttribute"/>.
/// With no sink registered it applies to no operation, so none is timed.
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
/// successful and is never recorded. Nor is a result replayed from an idempotency record: the request that ran its handler
/// was recorded, and a repeat answered with its result is not recorded again. The record is written after the pipeline's background tasks are flushed, not before.
/// </para>
/// </remarks>
/// <param name="auditSink">The sink to write the records to, or <see langword="null"/> when none is registered.</param>
internal sealed class AuditSinkCompletionObserver(IAuditSink? auditSink) : IOperationCompletionObserver
{
    /// <summary>Registers the observer once, however often this is called.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    internal static IServiceCollection Register(IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationCompletionObserver, AuditSinkCompletionObserver>(
            static sp => new AuditSinkCompletionObserver(sp.GetService<IAuditSink>())));

        return services;
    }

    /// <inheritdoc />
    public bool AppliesTo(ApiOperationDescriptor descriptor)
    {
        if (auditSink is null)
        {
            return false;
        }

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
        // A result replayed from an idempotency record was audited when its handler made it.
        if (!completion.Result.WasSuccessful || completion.Context.IsIdempotentReplay)
        {
            return default;
        }

        return new ValueTask(PipelineHelpers.ExecuteAuditSinkAsync(
            auditSink!,
            completion.Context,
            completion.Result,
            completion.Context.Descriptor.OperationType.Name));
    }
}
