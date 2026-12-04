using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes a Rebus <c>RebusTransactionScope</c> that wraps handler execution, ensuring
/// messages published during the pipeline are batched and only sent after successful completion.
/// </summary>
/// <remarks>
/// <para>
/// This module generates:
/// <list type="bullet">
/// <item><description>
/// A <c>using var rebusScope = new RebusTransactionScope();</c> as the last step of the Validation stage: after the tenant
/// is resolved and the operation authorised and validated, and before the handler, where legacy's
/// <c>StartRebusTransactionScopeMiddleware</c> opened it. So a message sent while the tenant is resolved, a property
/// populated or the operation authorised is sent at once, as legacy sent it, rather than held in the scope and dropped
/// when validation or authorisation then refuses the operation
/// </description></item>
/// <item><description>
/// In a pipeline that saves a unit of work and when Blueprint.Rebus is referenced, straight after the scope opens and in
/// the same render step, so nothing can come between them, a call to
/// <c>Blueprint.Rebus.RebusTransactionEnlistment.EnlistAsync</c> with the scope's transaction, guarded by an
/// <c>IUnitOfWork</c> being registered, as legacy enlisted, before the handler sends anything
/// </description></item>
/// <item><description>An <c>await rebusScope.CompleteAsync();</c> in the PostExecution stage after handler success</description></item>
/// </list>
/// </para>
/// <para>
/// Nothing that runs before the Validation stage's end uses the scope: no other module renders a reference to it, and the
/// only thing that could depend on it being ambient earlier is a send from one of those steps, which legacy sent outside
/// any scope.
/// </para>
/// <para>
/// Every operation participates — commands, background tasks and queries alike — as legacy's
/// <c>StartRebusTransactionScopeMiddleware</c> matched any operation without <c>[NoRebusTransaction]</c> (Signature365
/// <c>8b40ecc961</c>, <c>BlueprintRebus/StartRebusTransactionScopeMiddleware.cs:25-30</c>; Portal
/// <c>Microsoft365AddOnConnectQueryExecutorPipeline.cs:114-131</c> opens, enlists and completes a query's scope).
/// Operations decorated with <c>[NoRebusTransaction]</c> (or the full name
/// <c>Blueprint.Rebus.NoRebusTransactionAttribute</c>) are excluded from transaction wrapping. No scope is opened, so nothing
/// is enlisted or completed, when the context is nested: the operation runs inside its root's scope, as legacy ran every
/// nested pipeline without these middlewares (<c>SupportsNestedExecution =&gt; false</c>), and its sends go out with the
/// root's. A nested command used to open one of its own, so its sends escaped a root that then failed (#204, ADR 0002).
/// </para>
/// <para>
/// A pipeline that runs while another Rebus transaction is ambient — a background task executed from inside a message
/// handler, for example — opens a scope of its own: Rebus nests the scope and restores the outer one when it is
/// disposed, so the inner operation's messages are sent when it completes, not when the outer transaction does.
/// </para>
/// <para>
/// This module is included in the default pipeline configuration and auto-detects Rebus
/// availability by checking for <c>Rebus.Transport.RebusTransactionScope</c> in the
/// compilation. When Rebus is not referenced, the module silently no-ops. This eliminates
/// the need for consumer companion generators to manually compose the module.
/// </para>
/// </remarks>
public sealed class RebusTransactionModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    private const string RebusTransactionScopeType = "Rebus.Transport.RebusTransactionScope";
    private const string NoRebusTransactionAttributeName = "NoRebusTransactionAttribute";
    private const string RebusTransactionEnlistmentType = "Blueprint.Rebus.RebusTransactionEnlistment";
    private const string RebusInboxType = "Blueprint.Rebus.RebusInbox";
    private const string NoRebusInboxAttributeName = "NoRebusInboxAttribute";

    /// <inheritdoc />
    public string ModuleId => nameof(RebusTransactionModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Consumer;

    /// <inheritdoc />
    public string ContributorId => nameof(RebusTransactionModule);

    /// <inheritdoc />
    public int Order => 50;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        // Auto-detect: only activate when Rebus is referenced in the compilation
        if (context.FindTypeByMetadataName(RebusTransactionScopeType) is null)
        {
            return;
        }

        // The inbox needs the save that writes its record, and Blueprint.Rebus, which defines it (ADR 0004).
        var inbox = IsInInbox(context);

        // Skip operations that have opted out of Rebus transaction wrapping. Such an operation is still in the inbox: its
        // record commits with its save, so a redelivery after that save is dropped, although what it sent went out at once.
        if (HasNoRebusTransactionAttribute(context.Operation.TypeSymbol))
        {
            if (inbox)
            {
                CacheHasRebus(context);
                context.RequireAsync();
                context.AddRenderStep(PipelineStage.Validation, RenderInbox);
            }

            return;
        }

        CacheHasRebus(context);

        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.RequireAsync();

        // Enlist the consumer's outbox only where a unit of work save follows, and only when Blueprint.Rebus (which
        // defines the seam) is referenced: a consumer of Rebus alone must still compile.
        var enlist = UnitOfWorkModule.SavesUnitOfWork(context.Operation.TypeSymbol)
                     && context.FindTypeByMetadataName(RebusTransactionEnlistmentType) is not null;

        // Legacy opened the scope and enlisted from Execution-stage middleware added before the handler, so after the tenant
        // was set, and the operation authorised and validated: an enlistment resolving a tenant-scoped session any earlier
        // gets an untenanted one, which the handler then shares, and a message sent from those steps went out at once. The
        // last Validation step is the same point here, as this module's own Execution step would render after the handler
        // it depends on. One step for both, because two steps in one stage have no guaranteed order. The inbox follows the
        // enlistment in the same step, so the delivery is dropped before the handler and recorded in the attempt's own unit
        // of work.
        Action<PipelineRenderContext> start = (enlist, inbox) switch
        {
            (true, true) => RenderTransactionScopeStartUnlessNestedAndEnlistmentAndInbox,
            (true, false) => RenderTransactionScopeStartUnlessNestedAndEnlistment,
            (false, true) => RenderTransactionScopeStartUnlessNestedAndInbox,
            _ => RenderTransactionScopeStartUnlessNested,
        };
        context.AddRenderStep(PipelineStage.Validation, start);

        // PostExecution: complete the transaction on success
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderTransactionScopeComplete);
    }

    /// <summary>
    /// Opens the scope unless the context is nested, where the operation runs inside its root's scope, as legacy's nested
    /// pipelines did; the enlistment and completion that follow check the scope, so they are skipped with it. A nested
    /// command used to open a scope of its own and complete it as it returned, so its sends went out before its root
    /// saved, and stayed sent when that save was refused (#204, ADR 0002).
    /// </summary>
    private static void RenderTransactionScopeStartUnlessNested(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement($"using var rebusTransactionScope = this._hasRebus && !context.IsNested ? new global::{RebusTransactionScopeType}() : null;");
    }

    private static void RenderTransactionScopeStartUnlessNestedAndEnlistment(PipelineRenderContext context)
    {
        RenderTransactionScopeStartUnlessNested(context);
        RenderEnlistment(context);
    }

    private static void RenderTransactionScopeStartUnlessNestedAndEnlistmentAndInbox(PipelineRenderContext context)
    {
        RenderTransactionScopeStartUnlessNested(context);
        RenderEnlistment(context);
        RenderInbox(context);
    }

    private static void RenderTransactionScopeStartUnlessNestedAndInbox(PipelineRenderContext context)
    {
        RenderTransactionScopeStartUnlessNested(context);
        RenderInbox(context);
    }

    /// <summary>
    /// Drops a redelivered message before the handler, or records its id for the save to write (ADR 0004). Not for a nested
    /// context, whose root owns the save, and only with an <c>IUnitOfWork</c> registered, whose save writes the record.
    /// </summary>
    private static void RenderInbox(PipelineRenderContext context)
    {
        context.WriteStatement($"if (this._hasRebus && !context.IsNested && this.HasUnitOfWork && await global::{RebusInboxType}.IsHandledAsync(context).ConfigureAwait(false))");
        context.WriteStatement("{");
        context.WriteStatement($"    return global::{RebusInboxType}.Dropped;");
        context.WriteStatement("}");
    }

    private static void CacheHasRebus(PipelineContributorContext context)
    {
        // Cache a boolean field set at pipeline construction time. When no Rebus IBus is
        // registered (e.g. integration tests without messaging, or apps that reference
        // Blueprint.Rebus but only use it in a subset of hosts), the generated pipeline
        // skips the RebusTransactionScope entirely — avoiding per-request AsyncLocal writes
        // and TransactionContext allocation.
        context.CacheService(
            "_hasRebus",
            "bool",
            "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Rebus.Bus.IBus>(serviceProvider) != null");
    }

    private static void RenderEnlistment(PipelineRenderContext context)
    {
        // Before the handler sends anything; and only with an IUnitOfWork registered, so only where the save that writes
        // an enlisted outbox will actually run.
        context.WriteStatement("if (rebusTransactionScope != null && this.HasUnitOfWork)");
        context.WriteStatement("{");
        context.WriteStatement(
            $"    await global::{RebusTransactionEnlistmentType}.EnlistAsync(rebusTransactionScope.TransactionContext, context.ServiceProvider, context.OperationCancelled).ConfigureAwait(false);");
        context.WriteStatement("}");
    }

    private static void RenderTransactionScopeComplete(PipelineRenderContext context)
    {
        context.WriteBlankLine();

        if (!context.IsRetrying())
        {
            context.WriteStatement("if (rebusTransactionScope != null) await rebusTransactionScope.CompleteAsync().ConfigureAwait(false);");
            return;
        }

        // Completing sends what the attempt sent: a [RetryOn] attempt is marked first, so that no later failure reruns it and
        // sends it again.
        context.WriteStatement("if (rebusTransactionScope != null)");
        context.WriteStatement("{");
        context.WriteStatement("    MarkRetryAttemptPublished(context.ServiceProvider);");
        context.WriteStatement("    await rebusTransactionScope.CompleteAsync().ConfigureAwait(false);");
        context.WriteStatement("}");
    }

    /// <summary>
    /// Whether <paramref name="operationType"/> opts out of the pipeline's Rebus transaction with <c>[NoRebusTransaction]</c>.
    /// Shared with <see cref="UnitOfWorkModule"/>, which refuses every <c>[RetryOn]</c> there, whatever its policy (BPRT002).
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns><see langword="true"/> when the operation has <c>[NoRebusTransaction]</c>.</returns>
    internal static bool HasNoRebusTransactionAttribute(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static attr =>
            attr.AttributeClass?.Name is NoRebusTransactionAttributeName
            && attr.AttributeClass.IsInNamespace("Blueprint", "Rebus"));
    }

    /// <summary>
    /// Whether the operation is in the Rebus inbox: Rebus and Blueprint.Rebus are referenced, it saves a unit of work, which
    /// writes its record, and it has no <c>[NoRebusInbox]</c> (ADR 0004). Shared with <see cref="RebusInboxRecordModule"/>,
    /// which adds the record this module's lookup keeps.
    /// </summary>
    /// <param name="context">The operation's contributor context.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    internal static bool IsInInbox(PipelineContributorContext context)
    {
        return context.FindTypeByMetadataName(RebusTransactionScopeType) is not null
               && context.FindTypeByMetadataName(RebusInboxType) is not null
               && UnitOfWorkModule.SavesUnitOfWork(context.Operation.TypeSymbol)
               && !HasNoRebusInboxAttribute(context.Operation.TypeSymbol);
    }

    /// <summary>
    /// Whether <paramref name="operationType"/> takes itself out of the Rebus inbox with <c>[NoRebusInbox]</c>.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns><see langword="true"/> when the operation has <c>[NoRebusInbox]</c>.</returns>
    private static bool HasNoRebusInboxAttribute(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static attr =>
            attr.AttributeClass?.Name is NoRebusInboxAttributeName
            && attr.AttributeClass.IsInNamespace("Blueprint", "Rebus"));
    }
}
