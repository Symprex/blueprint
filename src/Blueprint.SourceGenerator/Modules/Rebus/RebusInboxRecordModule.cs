using Blueprint.SourceGenerator.Planning;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes the PostExecution step that adds a message's Rebus inbox record once its handler has succeeded, for the
/// save that commits the change to write it (ADR 0004). <see cref="RebusTransactionModule"/> looks the message up before
/// the handler and keeps the record; this adds it.
/// </summary>
/// <remarks>
/// <para>
/// After the handler, not before it: a save the handler or a nested command makes on its own would otherwise commit the
/// record, and a failure after it would leave the retry dropped, the message's work unfinished. Before any save of the
/// change: a Core module at Order -10, so ahead of <see cref="ResourceEventSelfQueryModule"/> (-5), whose self query saves
/// first, and of <see cref="UnitOfWorkModule"/>'s save. <see cref="RebusTransactionModule"/> is a Consumer module, whose
/// steps render after every Core one, so the step cannot be its own.
/// </para>
/// <para>
/// The runtime does nothing when the lookup kept no record: a nested context, an operation that is not the delivered message,
/// a host with no store, or a delivery whose handler deferred or forwarded its message.
/// </para>
/// </remarks>
public sealed class RebusInboxRecordModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(RebusInboxRecordModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(RebusInboxRecordModule);

    /// <inheritdoc />
    public int Order => -10;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        if (!RebusTransactionModule.IsInInbox(context))
        {
            return;
        }

        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.AddRenderStep(PipelineStage.PostExecution, RenderRecord);
    }

    private static void RenderRecord(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("// Rebus inbox: the delivered message is recorded once its handler has succeeded, before any save of the change");
        context.WriteStatement("if (handlerResult.WasSuccessful)");
        context.WriteStatement("{");
        context.WriteStatement("    global::Blueprint.Rebus.RebusInbox.Record(context);");
        context.WriteStatement("}");
    }
}
