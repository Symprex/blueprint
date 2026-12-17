using Blueprint.SourceGenerator.Planning;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes the PostExecution render step that marks the operation's commit point, with its handler's result, once its
/// handler has succeeded, after its unit-of-work save and outbox commit, where it has them
/// (<c>PipelineHelpers.MarkCommitted</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operation's own <c>IAuditSink</c> record is not written here: the completion observer <c>AddBlueprintApi</c> registers
/// writes it when an <c>IAuditSink</c> is registered, once the executor shell has the final result (#241). That observer, not
/// this module, honours <c>[DoNotAudit]</c> and emits the <c>blueprint.audit.*</c> events. What it records is the result this
/// step marks, so that a step after the commit point that fails the execution, such as the background task flush, a
/// resource expansion or the Rebus transaction's completion, does not leave it unaudited. An execution that never reaches this step is audited only when its
/// final result is successful.
/// </para>
/// <para>
/// This module runs at Order=950, after <see cref="UnitOfWorkModule"/> (Order=900) and <see cref="MessageOutboxModule"/>
/// (Order=920), and before <see cref="BackgroundTaskFlushModule"/> (Order=1000). Its step is success-guarded, so it is rendered
/// with theirs, before the Rebus transaction completes and before resource expansion. Every pipeline has it, one with
/// nothing to save included (a query's, a <c>[DoNotSaveChanges]</c> operation's, a gateway forward's): with no save or
/// outbox commit to make, its commit point is straight after its handler, so such an execution that a later step fails
/// is still marked, and so still audited.
/// </para>
/// </remarks>
public sealed class AuditingModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(AuditingModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(AuditingModule);

    /// <inheritdoc />
    public int Order => 950;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderMarkCommitted);
    }

    private static void RenderMarkCommitted(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("MarkCommitted(context, handlerResult);");
    }
}
