using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes the last PostExecution step of every pipeline, which commits, writes and flushes what operations executed
/// nested left a root that has succeeded after the root's own outbox commit, nested-audit write and task flush had run
/// (<c>PipelineHelpers.CompleteDeferredNestedEffectsAsync</c>).
/// </summary>
/// <remarks>
/// <para>
/// A nested execution leaves its outbox commit, audit record and task flush to its root (Symprex/blueprint#204, ADR 0002).
/// The root's own steps for them are success-guarded, and the generator renders every success-guarded step together, where
/// the first of them falls, so before <see cref="ResourceExpansionModule"/> (1010) and <see cref="ResourceEventAuditModule"/>
/// (1020). A query an <c>IResourceExpander</c> executes nested comes after them, and without this step what it left would
/// be dropped.
/// </para>
/// <para>
/// The step is not success-guarded, so that it renders after those steps; the runtime helper checks the result itself. A
/// <c>[DoNotPublishMessages]</c> command's handler commits its outbox itself, so its step commits none.
/// </para>
/// </remarks>
public sealed class DeferredNestedEffectsModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(DeferredNestedEffectsModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(DeferredNestedEffectsModule);

    /// <inheritdoc />
    public int Order => 1030;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        var commitsMessageOutbox = !HasDoNotPublishMessagesAttribute(context.Operation.TypeSymbol);

        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.RequireAsync();
        context.AddRenderStep(PipelineStage.PostExecution, ctx => Render(ctx, commitsMessageOutbox));
    }

    private static void Render(PipelineRenderContext context, bool commitsMessageOutbox)
    {
        context.WriteBlankLine();
        context.WriteStatement(commitsMessageOutbox
            ? "await CompleteDeferredNestedEffectsAsync(context, handlerResult).ConfigureAwait(false);"
            : "await CompleteDeferredNestedEffectsAsync(context, handlerResult, commitMessageOutbox: false).ConfigureAwait(false);");
    }

    private static bool HasDoNotPublishMessagesAttribute(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static attr =>
            attr.AttributeClass?.Name is "DoNotPublishMessagesAttribute"
            && attr.AttributeClass.IsInNamespace("Blueprint", "Messaging"));
    }
}
