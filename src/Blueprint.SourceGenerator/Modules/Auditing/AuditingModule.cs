using Blueprint.SourceGenerator.Planning;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes a PostExecution render step that writes the audit records operations executed nested under
/// the operation left it, once it has succeeded.
/// </summary>
/// <remarks>
/// <para>
/// The operation's own <c>IAuditSink</c> record is not written here: the completion observer <c>AddBlueprintApi</c> registers
/// writes it when an <c>IAuditSink</c> is registered, once the executor shell has the final result and after background tasks are flushed (#241). That
/// observer, not this module, honours <c>[DoNotAudit]</c> and emits the <c>blueprint.audit.*</c> events.
/// </para>
/// <para>
/// This module runs at Order=950, after <see cref="UnitOfWorkModule"/> (Order=900) and before
/// <see cref="BackgroundTaskFlushModule"/> (Order=1000), so the records of nested operations capture committed state.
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

        context.RequireAsync();

        // The operation's own record is written by the completion observer AddBlueprintApi registers (#241); what is left here
        // is the write of the records operations it executed nested left it, once it succeeds (#204, ADR 0002).
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderDeferredNestedAudits);
    }

    private static void RenderDeferredNestedAudits(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("await WriteDeferredNestedAuditsAsync(context).ConfigureAwait(false);");
    }
}
