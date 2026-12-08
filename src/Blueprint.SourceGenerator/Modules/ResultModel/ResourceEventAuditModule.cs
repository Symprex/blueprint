using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes a PostExecution render step that stamps a legacy resource event, makes its href, and records a
/// resource-event audit entry via <c>IResourceEventAuditSink</c> when handler execution returns a
/// <c>ResourceEventResult</c>, <c>KeyOnlyResourceEventResult</c> or <c>ResourceEvent</c>.
/// </summary>
/// <remarks>
/// <para>
/// This module only activates for commands whose declared result contract includes a resource-event result type. A query
/// that returns one, as Signature365's AdminPortal injection override queries return the event Subscriptions gave them,
/// passes it on untouched: legacy's <c>ResourceEventHandlerMiddlewareBuilder</c> matched commands only (Signature365
/// <c>8b40ecc961</c>, <c>ResourceEventHandlerMiddlewareBuilder.cs:12-15</c>), so a query's event was never stamped, given
/// an href or audited. That covers the <c>IResourceEventAuditSink</c> too, which legacy did not have.
/// </para>
/// <para>
/// It runs at Order=960, at the commit: after <see cref="UnitOfWorkModule"/> (900), <see cref="MessageOutboxModule"/>
/// (920) and the commit mark (<see cref="AuditingModule"/>, 950), and before <see cref="BackgroundTaskFlushModule"/> (1000)
/// and <see cref="ResourceExpansionModule"/> (1010). Its step is success-guarded, so it is rendered with theirs, before the
/// Rebus transaction completes, and a step after the commit that fails, the flush or an expansion, no longer leaves what
/// was saved unaudited. So the event is stamped, given its href and audited as it was committed, before this pipeline
/// expands it: data the handler gave it unexpanded, and data its self query loaded as that query's own pipeline expanded
/// it. Legacy's <c>ResourceEventHandlerMiddlewareBuilder</c> ran last, after its save,
/// background task runner and <c>ResourceExpandMiddleware</c> (Signature365 <c>8b40ecc961</c>,
/// <c>AzureAdOauthReturnCommandExecutorPipeline.cs:136-149</c>), and so audited the event expanded
/// (<c>Blueprint.Http/Middleware/ResourceEventHandler.cs:38-39</c>, <c>:54-65</c>, <c>:72-77</c>). That parity no longer
/// holds, and is given up for an audit that a later failure cannot lose: the response is still expanded, after the
/// audit. Guarding the step changes nothing else, as every result it acts on is a successful one.
/// </para>
/// <para>
/// Inside the Rebus transaction, a message the sink or the <c>IResourceEventAuditRepository</c> sends through the bus
/// joins it, after the save, and goes out as the transaction completes, or not at all when a later step fails first. Run
/// last, the audit used to come after the transaction had completed, where such a send joined nothing: Rebus refused it,
/// or dropped it unsent. That holds for a sink or repository that sends through the bus or saves a session of its own.
/// One that stores on the operation's scoped Marten <c>IDocumentSession</c> without saving it queues work after that
/// session's save, which is never written: with an outbox enlisted in the transaction, the save guard
/// (<c>MartenUnitOfWork.ThrowIfChangedSinceSave</c>) now fails the transaction's completion for it, so the operation fails
/// after its data has committed, where run last that work was silently lost.
/// </para>
/// <para>
/// Resource-event auditing is best-effort: sink failures are caught and emitted as
/// <c>blueprint.resource_event_audit.failed</c> activity events but do not propagate
/// as pipeline failures.
/// </para>
/// <para>
/// The contract is save-only by design. There is no read-back, no ChangedValues, and no
/// GetCurrentDataAsync. The sink receives the stable event identity and resource identity.
/// </para>
/// </remarks>
public sealed class ResourceEventAuditModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(ResourceEventAuditModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(ResourceEventAuditModule);

    /// <inheritdoc />
    public int Order => 960;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        if (!IsCommand(context.Operation.TypeSymbol))
        {
            return;
        }

        var castTypeName = GetResourceEventCastType(context.Operation.TypeSymbol);
        if (castTypeName is null)
        {
            return;
        }

        var operationTypeName = context.Operation.TypeName;

        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.RequireAsync();
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, ctx => RenderResourceEventAudit(ctx, operationTypeName));
    }

    private static void RenderResourceEventAudit(PipelineRenderContext context, string operationTypeName)
    {
        context.WriteBlankLine();

        // Delegate to shared helper — avoids duplicating the pattern match, null check,
        // try/catch, and activity event recording across every resource-event pipeline. The pipeline's own logger logs a
        // failed audit repository, as legacy's pipeline logged the exception that escaped into its catch.
        context.WriteStatement(
            $"await ExecuteResourceEventAuditSinkAsync(this.ResourceEventAuditSink, context, handlerResult, this.Logger, \"{operationTypeName}\").ConfigureAwait(false);");
    }

    /// <summary>
    /// Whether the operation is a command, the only kind whose resource events legacy's
    /// <c>ResourceEventHandlerMiddlewareBuilder</c> handled: it matched <c>operation.IsCommand</c> (Signature365
    /// <c>8b40ecc961</c>, <c>ResourceEventHandlerMiddlewareBuilder.cs:12-15</c>), which is
    /// <c>typeof(ICommand).IsAssignableFrom(OperationType)</c> (<c>ApiOperationDescriptor.cs:124</c>). A background task is
    /// not one.
    /// </summary>
    private static bool IsCommand(INamedTypeSymbol operationType)
    {
        return operationType.AllInterfaces.Any(static candidate =>
            candidate.Name is "ICommand"
            && candidate.IsInNamespace("Blueprint", "Model"));
    }

    /// <summary>
    /// Determines the fully-qualified cast type name for pattern matching the handler result.
    /// Returns null if the operation does not declare a resource-event result type.
    /// <c>ResourceEventResult</c>, <c>KeyOnlyResourceEventResult</c>, and <c>ResourceEvent</c>
    /// are all supported resource-event result hierarchies that require audit sink execution.
    /// </summary>
    /// <remarks>
    /// A <c>Results&lt;T1, T2&gt;</c> declares one of its members, so it is a resource-event result when any member is: legacy's
    /// <c>ResourceEventHandler</c> matched the event its command returned, not the command's declared type (Signature365
    /// <c>8b40ecc961</c>, <c>ResourceEventHandler.cs:26-30</c>).
    /// </remarks>
    private static string? GetResourceEventCastType(INamedTypeSymbol operationType)
    {
        var declaredResultType = OperationResultContractHelper.GetDeclaredOperationResultType(operationType);
        if (declaredResultType is null)
        {
            return null;
        }

        if (OperationResultContractHelper.TryGetResultsUnionMembers(declaredResultType, out var unionMembers))
        {
            return unionMembers.Select(GetResourceEventCastTypeOf).FirstOrDefault(static castType => castType is not null);
        }

        return GetResourceEventCastTypeOf(declaredResultType);
    }

    private static string? GetResourceEventCastTypeOf(ITypeSymbol declaredResultType)
    {
        for (var current = declaredResultType; current is not null; current = current.BaseType)
        {
            if (current.IsInNamespace("Blueprint", "Runtime", "Exec"))
            {
                if (current.Name == "ResourceEventResult")
                {
                    return "Blueprint.Runtime.Exec.ResourceEventResult";
                }

                if (current.Name == "KeyOnlyResourceEventResult")
                {
                    return "Blueprint.Runtime.Exec.KeyOnlyResourceEventResult";
                }

                // DeferredResourceEventResult<T> is mutated in-place (ResolvedContent populated),
                // so the audit module still needs to activate and extract event info from it
                if (current.Name == "DeferredResourceEventResult")
                {
                    return "Blueprint.Runtime.Exec.IDeferredResourceEventResult";
                }
            }

            if (current.IsInNamespace("Blueprint", "Http")
                && current.Name == "ResourceEvent")
            {
                return "Blueprint.Http.ResourceEvent";
            }
        }

        return null;
    }
}
