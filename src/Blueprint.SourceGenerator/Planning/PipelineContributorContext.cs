using Blueprint.SourceGenerator.Emit;
using Blueprint.SourceGenerator.Generators.Pipelines.Model;
using Blueprint.SourceGenerator.Helpers;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Planning;

/// <summary>
/// Context passed to pipeline contributors. Passed by value to avoid heap allocations
/// during pipeline plan building (21 modules × 500 operations = 10,500 instances per generation).
/// All reference fields point to shared mutable state owned by the plan builder.
/// </summary>
public readonly struct PipelineContributorContext
{
    private readonly string _contributorId;
    private readonly OperationModel _operation;
    private readonly PipelinePlan _plan;
    private readonly IOperationLookup _operationLookup;
    private readonly OperationHandlerModel? _handler;
    private readonly string? _tenantIdTypeName;

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineContributorContext"/> class.
    /// </summary>
    /// <param name="contributorId">The active contributor identifier.</param>
    /// <param name="operation">The current operation.</param>
    /// <param name="plan">The pipeline plan under construction.</param>
    /// <param name="operationLookup">A lookup for related operations.</param>
    /// <param name="handler">The discovered handler metadata when available.</param>
    public PipelineContributorContext(
        string contributorId,
        OperationModel operation,
        PipelinePlan plan,
        IOperationLookup operationLookup,
        OperationHandlerModel? handler = null)
        : this(contributorId, operation, plan, operationLookup, handler, tenantIdTypeName: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PipelineContributorContext"/> class for an operation hosted by an app
    /// that declares its <c>TenantId</c> type.
    /// </summary>
    /// <param name="contributorId">The active contributor identifier.</param>
    /// <param name="operation">The current operation.</param>
    /// <param name="plan">The pipeline plan under construction.</param>
    /// <param name="operationLookup">A lookup for related operations.</param>
    /// <param name="handler">The discovered handler metadata when available.</param>
    /// <param name="tenantIdTypeName">
    /// The fully qualified name of the app's <c>[BlueprintAppTenancy(TenantIdType = ...)]</c>, or <see langword="null"/>.
    /// </param>
    public PipelineContributorContext(
        string contributorId,
        OperationModel operation,
        PipelinePlan plan,
        IOperationLookup operationLookup,
        OperationHandlerModel? handler,
        string? tenantIdTypeName)
    {
        this._contributorId = contributorId;
        this._operation = operation;
        this._plan = plan;
        this._operationLookup = operationLookup;
        this._handler = handler;
        this._tenantIdTypeName = tenantIdTypeName;
    }

    /// <summary>
    /// Gets the current operation metadata.
    /// </summary>
    public OperationModel Operation => this._operation;

    /// <summary>
    /// Gets the discovered handler metadata when available.
    /// </summary>
    public OperationHandlerModel? Handler => this._handler;

    /// <summary>
    /// Gets the fully qualified name (<see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>, a <c>Nullable&lt;T&gt;</c>
    /// given as its <c>T</c>) of the only <c>TenantId</c> type the hosting app has filled from the caller's tenant, from
    /// its <c>[BlueprintAppTenancy(TenantIdType = ...)]</c>, or <see langword="null"/> when it declares none.
    /// </summary>
    public string? TenantIdTypeName => this._tenantIdTypeName;

    /// <summary>
    /// Adds a render step for the active contributor.
    /// </summary>
    /// <param name="stage">The target stage.</param>
    /// <param name="render">The contributor-owned render callback.</param>
    public void AddRenderStep(PipelineStage stage, Action<PipelineRenderContext> render)
    {
        this._plan.AddRenderStep(new PipelineRenderStep(stage, this._contributorId, render));
    }

    /// <summary>
    /// Adds a render step that will be wrapped inside a consolidated
    /// <c>if (handlerResult.WasSuccessful)</c> guard by the code generator. Multiple modules
    /// that call this method produce a single outer guard block instead of each emitting its own
    /// <c>WasSuccessful</c> check, eliminating repeated virtual-dispatch calls in the generated pipeline.
    /// </summary>
    /// <param name="stage">The target stage.</param>
    /// <param name="render">The contributor-owned render callback (should NOT emit its own WasSuccessful guard).</param>
    public void AddSuccessGuardedRenderStep(PipelineStage stage, Action<PipelineRenderContext> render)
    {
        this._plan.AddRenderStep(new PipelineRenderStep(stage, this._contributorId, render, requiresSuccessGuard: true));
    }

    /// <summary>
    /// Marks the generated pipeline as requiring an async method signature even when
    /// the handler itself is synchronous. Use when a contributor adds render steps that
    /// emit <c>await</c> expressions (for example async body reading in the Population stage).
    /// </summary>
    public void RequireAsync()
    {
        this._plan.RequiresAsync = true;
    }

    /// <summary>
    /// Suppresses the Activity/trace span normally created by <c>OperationExecutorShell</c>.
    /// Use for operations where per-invocation tracing would create excessive noise.
    /// </summary>
    public void SuppressActivity()
    {
        this._plan.SuppressActivity = true;
    }

    /// <summary>
    /// Makes the generated pipeline rerun its body, in a fresh scope, up to <paramref name="times"/> times when an attempt
    /// fails in a way the retry policy named <paramref name="policy"/> covers (<c>[RetryOn]</c>). Each call adds a policy
    /// after those already added.
    /// </summary>
    /// <param name="policy">The policy's name, as the attribute gives it.</param>
    /// <param name="times">How many reruns, 1 to 5; or 0, for as many as the registered policy says.</param>
    public void RetryOn(string policy, int times)
    {
        this._plan.AddRetryPolicy(new RetryPolicyUse(policy, times));
    }

    /// <summary>
    /// Makes the generated pipeline rerun its body as <see cref="RetryOn"/> does, but only for a request that sent an
    /// app-wide idempotency key to an app that opted in to them (#242), after the policies <see cref="RetryOn"/> added. Any
    /// other request runs with those policies alone, as it would without the call.
    /// </summary>
    /// <param name="policy">The policy's name.</param>
    /// <param name="times">How many reruns, 1 to 5; or 0, for as many as the registered policy says.</param>
    public void RetryOnWhenAppWideIdempotencyKeySent(string policy, int times)
    {
        this._plan.AddAppWideIdempotencyKeyRetryPolicy(new RetryPolicyUse(policy, times));
    }

    /// <summary>
    /// Declares that the handler result variable is guaranteed to be a successful
    /// <c>OperationResult</c> at compile time (e.g. <c>OkResult&lt;T&gt;</c>
    /// or <c>NoResultOperationResult</c>). When set, the code generator omits the
    /// <c>if (handlerResult.WasSuccessful)</c> guard around PostExecution steps,
    /// eliminating a virtual dispatch and branch per request.
    /// </summary>
    public void DeclareHandlerResultAlwaysSuccessful()
    {
        this._plan.HandlerResultAlwaysSuccessful = true;
    }

    /// <summary>
    /// Registers a variable produced by the active contributor.
    /// </summary>
    /// <param name="key">The variable key.</param>
    /// <param name="availableFrom">The stage at which the value is available.</param>
    /// <param name="sourceKind">The source kind for the value.</param>
    /// <param name="lifetime">The variable lifetime.</param>
    /// <param name="allowMultiple">Whether multiple producers are allowed for the same key.</param>
    public void RegisterVariable(
        VariableKey key,
        PipelineStage availableFrom,
        VariableSourceKind sourceKind,
        VariableLifetime lifetime,
        bool allowMultiple = false)
    {
        this._plan.EnsureContribution(availableFrom, this._contributorId);
        this._plan.VariableRegistry.RegisterVariable(
            new VariableRegistration(
                key,
                ProducerId: this._contributorId,
                AvailableFrom: availableFrom,
                SourceKind: sourceKind,
                Lifetime: lifetime,
                AllowMultiple: allowMultiple));
    }

    /// <summary>
    /// Registers a variable required by the active contributor.
    /// </summary>
    /// <param name="key">The variable key.</param>
    /// <param name="requiredBy">The stage by which the variable must be available.</param>
    /// <param name="isRequired">Whether the value is required.</param>
    public void RequireVariable(VariableKey key, PipelineStage requiredBy, bool isRequired = true)
    {
        this._plan.EnsureContribution(requiredBy, this._contributorId);
        this._plan.VariableRegistry.RequireVariable(
            new VariableRequirement(key, this._contributorId, requiredBy, isRequired));
    }

    /// <summary>
    /// Finds a related operation by its metadata name.
    /// </summary>
    /// <param name="metadataName">The metadata name to resolve.</param>
    /// <returns>The matching operation model, if found.</returns>
    public OperationModel? FindOperationByMetadataName(string metadataName)
    {
        return this._operationLookup.FindByMetadataName(metadataName);
    }

    /// <summary>
    /// Finds any named type by its metadata name.
    /// </summary>
    /// <param name="metadataName">The metadata name to resolve.</param>
    /// <returns>The matching type symbol, if found.</returns>
    public INamedTypeSymbol? FindTypeByMetadataName(string metadataName)
    {
        return this._operationLookup.FindTypeByMetadataName(metadataName);
    }

    /// <summary>
    /// Adds a diagnostic to the active pipeline plan.
    /// </summary>
    /// <param name="diagnostic">The diagnostic to add.</param>
    public void AddDiagnostic(DiagnosticInfo diagnostic)
    {
        this._plan.AddDiagnostic(diagnostic);
    }

    /// <summary>
    /// Registers a class-level helper method (or other member) on the generated pipeline class.
    /// The callback is deferred until code generation applies it to the <see cref="ClassBuilder"/>
    /// before the source is built, so the member is present alongside <c>ExecuteAsync</c>.
    /// </summary>
    /// <param name="configure">A callback that receives the pipeline class builder and adds the member.</param>
    internal void AddDeferredClassMember(Action<ClassBuilder> configure)
    {
        this._plan.AddDeferredClassMember(configure);
    }

    /// <summary>
    /// Registers a singleton service to be pre-resolved from the root <c>IServiceProvider</c>
    /// in the pipeline constructor and cached as a private readonly field. Use this to eliminate
    /// per-request <c>GetService</c> calls for services that are guaranteed singletons.
    /// </summary>
    /// <param name="fieldName">The private field name (e.g. <c>_propertyPopulators</c>).</param>
    /// <param name="serviceTypeName">The fully-qualified service type for the field declaration.</param>
    /// <param name="resolutionExpression">
    /// The C# expression to resolve the service. May reference <c>serviceProvider</c>.
    /// </param>
    /// <param name="isNullable">Whether the resolved service may be null.</param>
    public void CacheService(string fieldName, string serviceTypeName, string resolutionExpression, bool isNullable = false)
    {
        this._plan.CacheService(fieldName, serviceTypeName, resolutionExpression, isNullable);
    }

    /// <summary>
    /// Finds all self-link URL templates declared for the given resource type across the compilation.
    /// </summary>
    /// <param name="resourceType">The resource type symbol to look up self-link templates for.</param>
    /// <returns>Self-link binding information, which may be empty when no self-links target this resource type.</returns>
    public IReadOnlyList<SelfLinkBindingInfo> FindSelfLinksForResourceType(INamedTypeSymbol resourceType)
    {
        return this._operationLookup.FindSelfLinksForResourceType(resourceType);
    }
}
