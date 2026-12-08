using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Blueprint.Auditing;

/// <summary>
/// The <see cref="IOperationCompletionObserver"/> <c>AddBlueprintApi</c> registers, once, for whatever <see cref="IAuditSink"/>
/// the container holds: it records every execution of an operation not marked <see cref="DoNotAuditAttribute"/> that reached
/// its commit point. With no sink registered it applies to no operation, so none is timed.
/// </summary>
/// <remarks>
/// <para>
/// It writes through <see cref="PipelineHelpers.ExecuteAuditSinkAsync"/>, so what an <see cref="IAuditSink"/> has always been
/// given is unchanged: the <c>blueprint.audit.*</c> events, recorded on the activity of the context (the host's, which is
/// still open here, rather than the pipeline's, which has been disposed), and the best-effort swallowing of a sink that
/// throws.
/// </para>
/// <para>
/// It records <see cref="OperationCompletion.CommittedResult"/>, the handler's result as the generated pipeline marked it at
/// its commit point (after its unit-of-work save and outbox commit, where it has them), whenever there is one, even when a
/// later step, such as the background task flush, a resource expansion or the Rebus transaction's completion, failed the
/// execution. Every generated pipeline marks that point, so a query or a <c>[DoNotSaveChanges]</c> operation, which saves
/// nothing, is still recorded when a later step fails it. An execution with none is recorded only when its final result
/// is a success, as one of a hand-written pipeline, which marks no commit point, is. So a failure before the commit point
/// is never recorded, and nor is a result replayed from an idempotency record: the request that ran its handler was
/// recorded, and a repeat answered with its result is not recorded again. Nor is a Rebus redelivery the inbox dropped
/// before its handler, as the delivery that ran it was recorded. The record is written after the pipeline's
/// background tasks are flushed, not before.
/// </para>
/// <para>
/// An operation executed nested is never recorded: the executor shell tells no observer of it, as it is part of its
/// root's execution, which is recorded.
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
        // A replay from an idempotency record, or a redelivery the Rebus inbox dropped, was audited when its handler ran
        if (completion.Context.IsIdempotentReplay || completion.Context.IsDroppedRedelivery)
        {
            return default;
        }

        // One that reached its commit point is recorded however it then ended; one that marked none only when it succeeded
        var recorded = completion.CommittedResult ?? (completion.Result.WasSuccessful ? completion.Result : null);

        if (recorded is null)
        {
            return default;
        }

        return new ValueTask(PipelineHelpers.ExecuteAuditSinkAsync(
            auditSink!,
            completion.Context,
            recorded,
            completion.Context.Descriptor.OperationType.Name));
    }
}
