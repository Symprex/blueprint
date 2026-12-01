using Blueprint.SourceGenerator.Planning;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes a PostExecution render step that flushes any background tasks enqueued during handler execution.
/// Only flushes when the handler result represents success (not a validation failure or unhandled exception).
/// The flush is skipped gracefully at runtime if no <c>IBackgroundTaskScheduler</c> is registered in DI. A nested execution
/// leaves the flush of the scheduler it shares to its root, so the tasks run once, after the root's save (#204, ADR 0002).
/// </summary>
public sealed class BackgroundTaskFlushModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(BackgroundTaskFlushModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(BackgroundTaskFlushModule);

    /// <inheritdoc />
    public int Order => 1000;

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
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderTaskFlush);
    }

    private static void RenderTaskFlush(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("if (this.HasBackgroundTaskScheduler && !context.IsNested)");
        context.WriteStatement("{");
        context.WriteStatement("    await FlushBackgroundTasksAsync(context.ServiceProvider).ConfigureAwait(false);");
        context.WriteStatement("}");
    }
}
