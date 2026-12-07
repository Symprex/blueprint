using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Contributes a render step at the end of the Validation stage that calls <c>IUnitOfWork.BeginAsync</c> before the
/// handler, and a PostExecution render step that calls <c>IUnitOfWork.SaveChangesAsync</c> after successful handler
/// execution. Participates for every operation without <c>[DoNotSaveChanges]</c> — commands,
/// background tasks and queries alike — and skips gracefully at runtime if no <c>IUnitOfWork</c> is registered in DI.
/// </summary>
/// <remarks>
/// <para>
/// This is legacy's rule: Signature365's <c>SaveMartenChangesMiddleware</c> matched any operation whose type had no
/// <c>[DoNotSaveChanges]</c> (Signature365 <c>8b40ecc961</c>, <c>Common/Data/Marten/SaveMartenChangesMiddleware.cs:24-29</c>),
/// so a query's pipeline saved its session too (Portal <c>Microsoft365AddOnConnectQueryExecutorPipeline.cs:133-134</c>).
/// Legacy left the save out of a nested execution (<c>SupportsNestedExecution =&gt; false</c>), which this framework
/// makes only for a resource event's self query, sharing its command's session. So a query's save, and that of any
/// operation that is neither a command nor a background task (<see cref="IsSkippedWhenNested"/>), is skipped when the
/// context is nested. A command's and a background task's save runs nested or not, as it always has here.
/// </para>
/// <para>
/// The begin step follows the save's rule, nested skip included. It is rendered once the operation is authorised and
/// validated, so a refused or invalid request begins nothing, and before the Rebus transaction scope opens (a Consumer
/// module, so later in the stage), so a unit of work enlisted in that scope has already begun. It lets a unit of work over
/// a relational session open its transaction before the handler writes, as Timestamp's legacy
/// <c>NHibernateBeforeMiddleware</c> did; without it, writes the session issues before the save commit on their own and
/// survive a handler that then throws.
/// </para>
/// <para>
/// Disposal of the unit-of-work instance is owned by the DI scope, not by this module.
/// Implementations should register as scoped services so the container manages their lifetime.
/// </para>
/// <para>
/// This module orders before <see cref="BackgroundTaskFlushModule"/> to ensure that persistence
/// is committed before background tasks are dispatched, preserving read-your-writes semantics
/// for any tasks that reference the committed data.
/// </para>
/// </remarks>
public sealed class UnitOfWorkModule : IBlueprintSourceGeneratorModule, IPipelineContributor
{
    /// <summary>
    /// The most reruns <c>[RetryOn]</c> may ask for: <c>Blueprint.Retry.RetryOnAttribute.MaxTimes</c>, which the
    /// generator, a netstandard2.0 assembly that does not reference the runtime, cannot read.
    /// </summary>
    private const int MaxRetryTimes = 5;

    /// <summary>
    /// The reruns a <c>[RetryOn]</c> without <c>Times</c> is generated with, which the runtime reads as "as many as the
    /// policy says" (<c>Blueprint.Retry.RetryPolicy.WithTimes</c>), so an application's configuration of the policy
    /// applies.
    /// </summary>
    private const int PolicyTimes = 0;

    /// <summary>
    /// Blueprint's built-in policy for a refused save, <c>Blueprint.Retry.RetryOnAttribute.DbConcurrencyConflict</c>:
    /// the one policy that needs the pipeline's save (BPRT001).
    /// </summary>
    private const string DbConcurrencyConflictPolicy = "db-concurrency-conflict";

    /// <inheritdoc />
    public string ModuleId => nameof(UnitOfWorkModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(UnitOfWorkModule);

    /// <inheritdoc />
    public int Order => 900;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [nameof(HandlerExecutionModule)];

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        var operationType = context.Operation.TypeSymbol;

        // Checked whether or not this pipeline saves: a resource event's self query saves before it runs, even under
        // [DoNotSaveChanges], and answers a conflict with the same factory.
        var concurrencyConflictFactory = ResolveConcurrencyConflictFactory(context, operationType);

        // Before the save is looked for: a policy other than db-concurrency-conflict reruns an operation that does not save.
        foreach (var retryPolicy in ResolveRetryPolicyUses(context, operationType))
        {
            context.RetryOn(retryPolicy.Policy, retryPolicy.Times);
        }

        // A key the operation stores brings the rerun that answers a concurrent duplicate with the first request's result
        // (ADR 0003), after the operation's own policies. One it names itself keeps its Times; one that cannot be rerun is
        // BPP009, which IdempotencyKeyModule reports.
        if (ImpliesConcurrencyConflictRetry(operationType))
        {
            context.RetryOn(DbConcurrencyConflictPolicy, PolicyTimes);
        }
        else if (!NamesConcurrencyConflictRetry(operationType)
            && IdempotencyKeyModule.IsAppWideIdempotencyKeyEligible(operationType, context.FindTypeByMetadataName))
        {
            // #242: an app-wide key brings the same rerun, but only to a request that sent one to an app that opted in, so
            // an app that did not, and a request without a key, are rerun only as the operation itself says.
            context.RetryOnWhenAppWideIdempotencyKeySent(DbConcurrencyConflictPolicy, PolicyTimes);
        }

        if (!SavesUnitOfWork(operationType))
        {
            return;
        }

        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        var isSkippedWhenNested = IsSkippedWhenNested(operationType);
        var saveArguments = concurrencyConflictFactory is null
            ? "context.ServiceProvider, context.OperationCancelled"
            : "context.ServiceProvider, context.OperationCancelled, " + concurrencyConflictFactory;

        context.RequireAsync();
        context.AddRenderStep(PipelineStage.Validation, isSkippedWhenNested ? RenderBeginUnlessNested : RenderBegin);
        context.AddSuccessGuardedRenderStep(
            PipelineStage.PostExecution,
            ctx => RenderSaveChanges(ctx, isSkippedWhenNested ? "if (this.HasUnitOfWork && !context.IsNested)" : "if (this.HasUnitOfWork)", saveArguments));
    }

    /// <summary>
    /// The retry policies the operation's <c>[RetryOn]</c> attributes name, in source order, each with the reruns it asks
    /// for, <see cref="PolicyTimes"/> when it leaves <c>Times</c> out. An attribute that cannot be honoured is left out,
    /// and this module reports it: BPRT006 for a null, empty or whitespace name, or a name an earlier attribute already
    /// has, BPRT001 for <c>db-concurrency-conflict</c> under <c>[DoNotSaveChanges]</c>, BPRT002 under
    /// <c>[NoRebusTransaction]</c>, BPRT003 for a <c>Times</c> given outside 1 to 5, BPRT004 with a <c>Stream</c> property,
    /// BPRT005 on a background task (ADR 0001).
    /// </summary>
    /// <remarks>
    /// Any other name is accepted: the policies are registered by the application, which the generator cannot see, and
    /// the generated pipeline fails as it is made when its policy is not registered. Each attribute is checked and
    /// reported on its own, so two wrong ones are two diagnostics at their own locations.
    /// </remarks>
    private static List<RetryPolicyUse> ResolveRetryPolicyUses(PipelineContributorContext context, INamedTypeSymbol operationType)
    {
        var uses = new List<RetryPolicyUse>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var attribute in operationType.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: "RetryOnAttribute" } attributeClass
                && attributeClass.IsInNamespace("Blueprint", "Retry")
                && ResolveRetryPolicyUse(context, operationType, attribute, seen) is { } use)
            {
                uses.Add(use);
            }
        }

        return uses;
    }

    private static RetryPolicyUse? ResolveRetryPolicyUse(PipelineContributorContext context, INamedTypeSymbol operationType, AttributeData attribute, HashSet<string> seen)
    {
        var location = attribute.ApplicationSyntaxReference is { } reference
            ? LocationInfo.CreateFrom(reference.GetSyntax())
            : LocationInfo.CreateFrom(operationType.Locations.First());

        var policy = attribute.ConstructorArguments is [{ Value: string name }] ? name : null;

        // The name as the attribute is written, for the diagnostics to quote.
        var written = policy is null ? "null" : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(policy, quote: true);

        if (string.IsNullOrWhiteSpace(policy))
        {
            context.AddDiagnostic(new DiagnosticInfo(
                RetryDiagnosticDescriptors.RetryOnWithoutPolicyName,
                location,
                [written, operationType.Name, "names no retry policy: give the name of one Blueprint has built in, such as \"db-concurrency-conflict\", or one the application registers with AddRetryPolicy"]));
            return null;
        }

        // The first attribute for a name owns every failure its policy matches, so a second could never be reached.
        if (!seen.Add(policy!))
        {
            context.AddDiagnostic(new DiagnosticInfo(
                RetryDiagnosticDescriptors.RetryOnWithoutPolicyName,
                location,
                [written, operationType.Name, "names a retry policy the operation already names: an operation names each policy once, with the Times it asks for"]));
            return null;
        }

        if (policy == DbConcurrencyConflictPolicy && !SavesUnitOfWork(operationType))
        {
            context.AddDiagnostic(new DiagnosticInfo(RetryDiagnosticDescriptors.RetryOnWithoutSave, location, [operationType.Name]));
            return null;
        }

        if (RebusTransactionModule.HasNoRebusTransactionAttribute(operationType))
        {
            context.AddDiagnostic(new DiagnosticInfo(RetryDiagnosticDescriptors.RetryOnWithoutRebusTransaction, location, [operationType.Name, written]));
            return null;
        }

        if (IsBackgroundTask(operationType))
        {
            context.AddDiagnostic(new DiagnosticInfo(RetryDiagnosticDescriptors.RetryOnOnBackgroundTask, location, [operationType.Name, written]));
            return null;
        }

        if (FindStreamProperty(operationType) is { } stream)
        {
            context.AddDiagnostic(new DiagnosticInfo(RetryDiagnosticDescriptors.RetryOnWithStream, location, [operationType.Name, stream.Name, written]));
            return null;
        }

        // Only a Times the attribute names is checked and passed on: left out, the policy's own applies.
        var times = PolicyTimes;

        foreach (var argument in attribute.NamedArguments)
        {
            if (argument is not { Key: "Times", Value.Value: int named })
            {
                continue;
            }

            if (named is < 1 or > MaxRetryTimes)
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    RetryDiagnosticDescriptors.RetryOnCountOutOfRange,
                    location,
                    [named.ToString(System.Globalization.CultureInfo.InvariantCulture), operationType.Name, written]));
                return null;
            }

            times = named;
        }

        return new RetryPolicyUse(policy!, times);
    }

    /// <summary>
    /// The operation's first <c>Stream</c> property, its own, inherited or contributed by <c>[Expose&lt;TInner&gt;]</c>, as
    /// HTTP binding reads them, which an attempt reads once (BPRT004).
    /// </summary>
    private static IPropertySymbol? FindStreamProperty(INamedTypeSymbol operationType)
    {
        // A MemoryStream or a FileStream an in-process caller hands over is read once just the same.
        return Planning.OperationPropertyModelBuilder.FindProperty(
            operationType,
            static type => Planning.OperationPropertyModelBuilder.IsOrDerivesFrom(type, PropertyOwnershipModule.IsStreamType));
    }

    /// <summary>
    /// The expression for the <c>ApiExceptionFactory</c> the operation's <c>[ConcurrencyConflictError]</c> names, which the save
    /// is passed so a concurrency conflict is answered with the operation's own 409; <see langword="null"/> when it names none,
    /// so the save answers with Blueprint's default, or names no static factory of its own, which is BPP002.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Like a <c>[TranslateError]</c> target, the member is looked for on the operation class only, and may be a field or
    /// a property, read through its getter each time a save meets a concurrency conflict.
    /// </para>
    /// <para>
    /// Unlike one, it is read by the generated pipeline, a class of its own, so it must be readable from there: never a
    /// private member or getter. An operation in this compilation shares the pipeline's assembly, so an internal member
    /// will do. One scanned from a referenced assembly has its pipeline compiled here, in another assembly, so its member,
    /// and every type containing it, must be public.
    /// </para>
    /// </remarks>
    private static string? ResolveConcurrencyConflictFactory(PipelineContributorContext context, INamedTypeSymbol operationType)
    {
        if (ApiExceptionFactoryResolver.GetConcurrencyConflictError(operationType).FirstOrDefault() is not { } factory)
        {
            return null;
        }

        var expression = GetConcurrencyConflictFactoryExpression(operationType);

        if (expression is null)
        {
            var attribute = operationType.GetAttributes().First(static attr => attr.AttributeClass?.Name is "ConcurrencyConflictErrorAttribute");
            var location = attribute.ApplicationSyntaxReference is { } reference
                ? LocationInfo.CreateFrom(reference.GetSyntax())
                : LocationInfo.CreateFrom(operationType.Locations.First());

            context.AddDiagnostic(new DiagnosticInfo(
                PersistenceDiagnosticDescriptors.ConcurrencyConflictErrorIsNotAFactory,
                location,
                [factory, operationType.Name]));

            return null;
        }

        return expression;
    }

    /// <summary>
    /// The expression for the factory the operation's <c>[ConcurrencyConflictError]</c> names, when it names one the generated
    /// pipeline can read (see <see cref="ResolveConcurrencyConflictFactory"/>); otherwise <see langword="null"/>, and this module
    /// reports why. Shared with the resource event self query, whose save before the query is answered the same way.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns>The expression, or <see langword="null"/>.</returns>
    internal static string? GetConcurrencyConflictFactoryExpression(INamedTypeSymbol operationType)
    {
        if (ApiExceptionFactoryResolver.GetConcurrencyConflictError(operationType).FirstOrDefault() is not { } factory)
        {
            return null;
        }

        var isFromSource = !operationType.DeclaringSyntaxReferences.IsEmpty;
        var isFactory = operationType.GetMembers(factory).Any(member => member.IsStatic
            && (isFromSource ? ApiExceptionFactoryResolver.CanRead(member, operationType.ContainingAssembly) : IsPublicAll(member))
            && member switch
            {
                IFieldSymbol field => IsApiExceptionFactory(field.Type),
                IPropertySymbol property => property.GetMethod is not null && IsApiExceptionFactory(property.Type),
                _ => false,
            });

        // `nameof(@event)` is "event", which must be written `@event` to compile.
        return isFactory
            ? operationType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + ValidationSymbolHelpers.EscapeIdentifier(factory)
            : null;
    }

    private static bool IsPublicAll(ISymbol member)
    {
        if (member is IPropertySymbol { GetMethod.DeclaredAccessibility: not Accessibility.Public })
        {
            return false;
        }

        for (var current = member; current is not null and not INamespaceSymbol; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsApiExceptionFactory(ITypeSymbol type)
    {
        // The metadata name carries no nullable annotation, which ToString() would ("ApiExceptionFactory?").
        return type is INamedTypeSymbol named
               && (named.ToFullMetadataName() == "Blueprint.ApiExceptionFactory" || named.InheritsFrom("Blueprint.ApiExceptionFactory"));
    }

    /// <summary>
    /// Whether the pipeline generated for <paramref name="operationType"/> saves the unit of work: any operation without
    /// <c>[DoNotSaveChanges]</c>, as legacy's <c>SaveMartenChangesMiddleware</c> matched (Signature365 <c>8b40ecc961</c>,
    /// <c>Common/Data/Marten/SaveMartenChangesMiddleware.cs:24-29</c>).
    /// </summary>
    /// <remarks>
    /// The one definition of that condition, shared with modules that must know whether a save will follow — the Rebus
    /// transaction enlists its outbox only where one does, and the debug manifest reports it.
    /// </remarks>
    /// <param name="operationType">The operation type.</param>
    /// <returns><see langword="true"/> when the generated pipeline contains the unit of work save.</returns>
    internal static bool SavesUnitOfWork(INamedTypeSymbol operationType)
    {
        return !HasDoNotSaveChangesAttribute(operationType);
    }

    /// <summary>
    /// Why the operation cannot be rerun on a refused save, the clause BPP009 quotes, or <see langword="null"/> when it can:
    /// the conditions <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c> is held to (BPRT001, BPRT002, BPRT004, BPRT005).
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    internal static string? GetConcurrencyRerunRefusal(INamedTypeSymbol operationType)
    {
        if (!SavesUnitOfWork(operationType))
        {
            return "it has [DoNotSaveChanges], so there is no save to write the record with or to refuse a duplicate's";
        }

        if (RebusTransactionModule.HasNoRebusTransactionAttribute(operationType))
        {
            return "it has [NoRebusTransaction], so a message a refused attempt sends would not be discarded with it";
        }

        if (IsBackgroundTask(operationType))
        {
            return "it is a background task, which is never rerun";
        }

        if (FindStreamProperty(operationType) is { } stream)
        {
            return $"it reads the Stream property '{stream.Name}', which a rerun would find already read";
        }

        return null;
    }

    /// <summary>
    /// Whether the pipeline adds the <c>db-concurrency-conflict</c> rerun for the key the operation stores: it has one, does
    /// not name the policy itself, and can be rerun.
    /// </summary>
    private static bool ImpliesConcurrencyConflictRetry(INamedTypeSymbol operationType)
    {
        return IdempotencyKeyModule.FindIdempotencyKeyProperty(operationType) is not null
            && !NamesConcurrencyConflictRetry(operationType)
            && GetConcurrencyRerunRefusal(operationType) is null;
    }

    /// <summary>
    /// Whether the operation names the <c>db-concurrency-conflict</c> rerun in its own <c>[RetryOn]</c>.
    /// </summary>
    private static bool NamesConcurrencyConflictRetry(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static attribute =>
            attribute.AttributeClass is { Name: "RetryOnAttribute" } attributeClass
            && attributeClass.IsInNamespace("Blueprint", "Retry")
            && attribute.ConstructorArguments is [{ Value: DbConcurrencyConflictPolicy }]);
    }

    /// <summary>
    /// Whether the unit of work begin and save are left out of a nested execution of
    /// the pipeline generated for <paramref name="operationType"/>: any operation that is neither a command nor a
    /// background task.
    /// </summary>
    /// <remarks>
    /// Legacy left all of them out of every nested execution (<c>SupportsNestedExecution =&gt; false</c> on
    /// <c>SaveMartenChangesMiddleware</c>, <c>UseMartenAsOutboxMiddleware</c> and the Rebus scope middlewares;
    /// <c>Blueprint/CodeGennedExecutor.cs:99-100</c>). The one nested execution this framework makes is a resource event's
    /// self query, which shares its command's scope and session, so a query must not save it there. Commands and background
    /// tasks took part before queries did, nested or not, and still save part-way when nested (ADR 0001, ADR 0002). The Rebus
    /// transaction scope is left out of every nested execution (#204).
    /// </remarks>
    /// <param name="operationType">The operation type.</param>
    /// <returns><see langword="true"/> when the generated code checks <c>context.IsNested</c> first.</returns>
    internal static bool IsSkippedWhenNested(INamedTypeSymbol operationType)
    {
        return !IsCommand(operationType) && !IsBackgroundTask(operationType);
    }

    private static void RenderBegin(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("if (this.HasUnitOfWork)");
        context.WriteStatement("{");
        context.WriteStatement("    await BeginUnitOfWorkAsync(context).ConfigureAwait(false);");
        context.WriteStatement("}");
    }

    private static void RenderBeginUnlessNested(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("if (this.HasUnitOfWork && !context.IsNested)");
        context.WriteStatement("{");
        context.WriteStatement("    await BeginUnitOfWorkAsync(context).ConfigureAwait(false);");
        context.WriteStatement("}");
    }

    private static void RenderSaveChanges(PipelineRenderContext context, string guard, string arguments)
    {
        context.WriteBlankLine();
        context.WriteStatement(guard);
        context.WriteStatement("{");
        context.WriteStatement("    await SaveUnitOfWorkAsync(" + arguments + ").ConfigureAwait(false);");
        context.WriteStatement("}");
    }

    /// <summary>
    /// Whether the operation implements <c>ICommand</c>.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns>Whether it is a command.</returns>
    internal static bool IsCommand(INamedTypeSymbol operationType)
    {
        return operationType.AllInterfaces.Any(static candidate =>
            candidate.Name is "ICommand"
            && candidate.IsInNamespace("Blueprint", "Model"));
    }

    private static bool IsBackgroundTask(INamedTypeSymbol operationType)
    {
        return operationType.AllInterfaces.Any(static candidate =>
            candidate.Name is "IBackgroundTask"
            && candidate.IsInNamespace("Blueprint", "Tasks"));
    }

    private static bool HasDoNotSaveChangesAttribute(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static attr =>
            attr.AttributeClass?.Name is "DoNotSaveChangesAttribute"
            && attr.AttributeClass.IsInNamespace("Blueprint", "Persistence"));
    }
}
