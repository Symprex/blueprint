using System.Text;
using Blueprint.SourceGenerator.Generators.Pipelines.Model;
using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Modules;
using Blueprint.SourceGenerator.Modules.Auditing;
using Blueprint.SourceGenerator.Modules.Authentication;
using Blueprint.SourceGenerator.Modules.Authorization;
using Blueprint.SourceGenerator.Modules.Observability;
using Blueprint.SourceGenerator.Modules.Tenancy;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Blueprint.SourceGenerator.Generators.Pipelines;

/// <summary>
/// Incremental source generator that discovers operation handlers and generates executor pipelines.
/// </summary>
[Generator(LanguageNames.CSharp)]
public partial class OperationExecutorPipelineSourceGenerator : IIncrementalGenerator, ITrackedSourceGenerator
{
    private readonly BlueprintSourceGenerationConfig _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationExecutorPipelineSourceGenerator"/> class with Blueprint's
    /// default pipeline-module composition.
    /// </summary>
    public OperationExecutorPipelineSourceGenerator()
        : this(CreateDefaultConfig())
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OperationExecutorPipelineSourceGenerator"/> class with an explicit
    /// module configuration. Companion generator packages can derive from this generator and extend the shared pipeline
    /// module set without copying executor-generation logic.
    /// </summary>
    /// <param name="config">The generator configuration to use.</param>
    protected OperationExecutorPipelineSourceGenerator(BlueprintSourceGenerationConfig config)
    {
        this._config = config;
    }

    /// <inheritdoc />
    public string[] StageNames { get; } = StageHelpers.FindAll(typeof(Stages));

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Stage 1: Find all BlueprintApp classes (they have BlueprintAppScan attributes)
        var appProvider = context.SyntaxProvider.ForAttributeWithMetadataName(
                "Blueprint.Model.BlueprintAppScanAttribute",
                predicate: static (syntaxNode, _) => syntaxNode is ClassDeclarationSyntax,
                transform: static (context, _) => ParseBlueprintApp(context)!)
            .WithTrackingName(Stages.FindBlueprintApp);

        // Stage 2: Combine with compilation to get operation types
        var combinedProvider = appProvider
            .Combine(context.CompilationProvider)
            .WithTrackingName(Stages.CombineWithCompilation);

        // Stage 3: Find handlers for all operations
        var handlersProvider = combinedProvider
            .Select((scanModelContext, _) => (Compilation: scanModelContext.Right, Result: FindHandlersForOperations(scanModelContext)))
            .WithTrackingName(Stages.FindHandlers);

        // Stage 4: Generate pipeline classes for each operation
        context.RegisterSourceOutput(
            handlersProvider,
            (spc, context) =>
            {
                var compilation = context.Compilation;
                var result = context.Result;
                result!.ReportDiagnostics(spc, compilation);

                if (result.Value is not { } compilationModel)
                {
                    return;
                }

                var executionPlanResult = this._config.BuildExecutionPlan();
                executionPlanResult.ReportDiagnostics(spc, compilation);

                if (executionPlanResult.Value is null)
                {
                    return;
                }

                var exceptionTranslatorPolicyResult = CreateExceptionTranslatorPolicy(executionPlanResult);
                exceptionTranslatorPolicyResult.ReportDiagnostics(spc, compilation);

                if (exceptionTranslatorPolicyResult.Value is null)
                {
                    return;
                }

                var successfulHandlers = new List<OperationHandlerModel>();

                // Create an operation lookup scoped to the app's scanned assemblies so self-link
                // diagnostics only consider operations owned by this app, not transitively-referenced ones.
                var sharedOperationLookup = CompilationOperationLookup.CreateForApp(
                    compilation,
                    GeneratedNamespace.Qualify(compilationModel.AppNamespace, compilationModel.AppTypeName));

                // Generate a pipeline for each handler
                foreach (var handler in compilationModel.Handlers)
                {
                    var pipelinePlanResult = PipelinePlanBuilder.Build(
                        handler.OperationTypeFullName,
                        compilation,
                        executionPlanResult,
                        handler,
                        sharedOperationLookup,
                        compilationModel.TenantIdTypeName);
                    pipelinePlanResult.ReportDiagnostics(spc, compilation);

                    if (pipelinePlanResult.Value is null)
                    {
                        continue;
                    }

                    successfulHandlers.Add(handler);

                    var pipelineSource = PipelineCodeGenerator.GeneratePipeline(handler, pipelinePlanResult.Value);
                    spc.AddSource(
                        GeneratedNamespace.Qualify(handler.OperationNamespace, $"{handler.OperationTypeName}ExecutorPipeline.g.cs"),
                        SourceText.From(pipelineSource, Encoding.UTF8));
                }

                // An app with no operations gets an executor only when its scan allows that (AllowEmpty), so it registers
                // through AddBlueprintApi; otherwise BP003 has already failed the build.
                var isAllowedEmptyApp = compilationModel.Handlers.Count == 0 && compilationModel.AllowsEmpty;
                if (successfulHandlers.Count == 0 && !isAllowedEmptyApp)
                {
                    return;
                }

                // Generate the executor with all registrations
                var executorSource = ExecutorCodeGenerator.GenerateExecutor(
                    compilationModel with
                    {
                        Handlers = new EquatableList<OperationHandlerModel>(successfulHandlers.ToArray()),
                    });
                spc.AddSource(
                    $"{compilationModel.AppTypeName}Executor.g.cs",
                    SourceText.From(executorSource, Encoding.UTF8));
            });
    }

    /// <summary>
    /// Creates Blueprint's default pipeline-generator configuration and appends any additional modules after the built-in
    /// baseline so companion generator packages can extend the shared composition root.
    /// </summary>
    /// <param name="additionalModules">The additional modules to append.</param>
    /// <returns>The composed pipeline-generator configuration.</returns>
    protected static BlueprintSourceGenerationConfig CreateDefaultConfig(params IBlueprintSourceGeneratorModule[] additionalModules)
    {
        return new BlueprintSourceGenerationConfig(
        [
            new MartenScopeModule(),
            new RebusTransactionModule(),
            new RebusInboxRecordModule(),
            new PerformanceMetricsModule(),
            new PropertyOwnershipModule(),
            new TenantModule(),
            new PropertyPopulationModule(),
            new AuthenticationModule(),
            new AuthorizationModule(),
            new ApiAuthoriserModule(),
            new ValidationModule(),
            new HandlerExecutionModule(),
            new IdempotencyKeyModule(),
            new UnitOfWorkModule(),
            new MessageOutboxModule(),
            new AuditingModule(),
            new ResourceEventSelfQueryModule(),
            new ResourceEventAuditModule(),
            new AuditingManifestModule(),
            new BackgroundTaskFlushModule(),
            new LinkGenerationModule(),
            new ResourceExpansionModule(),
            new DeferredNestedEffectsModule(),
            new PipelineReturnModule(),
            new DefaultExceptionTranslationModule(),
            .. additionalModules,
        ]);
    }

    private static Result<PipelineExceptionTranslatorPolicy> CreateExceptionTranslatorPolicy(Result<BlueprintModuleExecutionPlan> executionPlanResult)
    {
        return executionPlanResult.Value is null
            ? Result<PipelineExceptionTranslatorPolicy>.Failure(executionPlanResult.Diagnostics)
            : PipelineExceptionTranslatorPolicy.CreateFromContributors(executionPlanResult.Value.ExceptionTranslationContributors);
    }

    /// <summary>
    /// Model representing basic info about a BlueprintApp.
    /// </summary>
    /// <param name="AppTypeName">The simple name of the BlueprintApp type.</param>
    /// <param name="AppNamespace">The namespace of the BlueprintApp, empty for the global namespace.</param>
    /// <param name="AppType">The BlueprintApp type.</param>
    /// <param name="TenantIdTypeName">
    /// The fully qualified name of the app's <c>[BlueprintAppTenancy(TenantIdType = ...)]</c>, or <see langword="null"/>.
    /// </param>
    private sealed record AppInfo(
        string AppTypeName,
        string AppNamespace,
        INamedTypeSymbol AppType,
        string? TenantIdTypeName) : IEquatable<AppInfo>
    {
        public bool Equals(AppInfo? other)
        {
            return other is null
                ? false
                : ReferenceEquals(this, other)
                ? true
                : this.AppTypeName == other.AppTypeName &&
                   this.AppNamespace == other.AppNamespace &&
                   SymbolEqualityComparer.Default.Equals(this.AppType, other.AppType) &&
                   this.TenantIdTypeName == other.TenantIdTypeName;
        }

        public override int GetHashCode()
        {
            return System.HashCode.Combine(
                this.AppTypeName,
                this.AppNamespace,
                SymbolEqualityComparer.Default.GetHashCode(this.AppType),
                this.TenantIdTypeName);
        }
    }

    /// <summary>
    /// Stage names for tracking generator performance.
    /// </summary>
    private static class Stages
    {
        public const string FindBlueprintApp = nameof(FindBlueprintApp);
        public const string CombineWithCompilation = nameof(CombineWithCompilation);
        public const string FindHandlers = nameof(FindHandlers);
    }
}
