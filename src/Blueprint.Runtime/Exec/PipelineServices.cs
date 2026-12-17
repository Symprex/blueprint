using Blueprint.Auditing;
using Blueprint.Authorization;
using Blueprint.Http;
using Blueprint.Runtime.Middleware;
using Blueprint.Tenancy;
using Microsoft.Extensions.Options;

namespace Blueprint.Runtime.Exec;

/// <summary>
/// Bundles the cross-cutting services that every generated pipeline needs so they are resolved once
/// at executor construction time rather than once per pipeline. For an application with 540 operations
/// this eliminates ~6,000 redundant DI lookups at startup (12 services × 540 pipelines → 12 + 540).
/// </summary>
/// <remarks>
/// <para>
/// Created inside the generated executor constructor and passed to each pipeline's
/// <see cref="OperationExecutorShell(ILoggerFactory, string, PipelineServices, bool)"/> overload.
/// Not registered in DI — the executor owns its lifetime, and all properties are effectively immutable
/// after construction because they capture singleton/root-scoped instances.
/// </para>
/// <para>
/// The <see cref="ServiceProvider"/> property is retained so that pipeline-specific cached services
/// (e.g. handler constructor dependencies discovered by <c>HandlerExecutionModule</c>) can still be
/// resolved during pipeline construction using the same root provider.
/// </para>
/// </remarks>
public sealed class PipelineServices
{
    /// <summary>
    /// Initialises a new <see cref="PipelineServices"/> by resolving all cross-cutting services from
    /// the supplied root <paramref name="serviceProvider"/>.
    /// </summary>
    /// <param name="serviceProvider">The root DI container built after all consumer registrations.</param>
    public PipelineServices(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        this.ServiceProvider = serviceProvider;
        this.TenantAccessor = serviceProvider.GetService<ITenantAccessor>();
        this.TenantResolver = serviceProvider.GetService<ITenantResolver>();
        this.PropertyPopulators = PipelineHelpers.ResolveServiceArray<IPropertyPopulator>(serviceProvider);
#pragma warning disable CS0618 // Kept, obsolete, for hand-written pipelines until the next major version
        this.AuditSink = serviceProvider.GetService<IAuditSink>();
#pragma warning restore CS0618
        this.ResourceAuthorizationProviders = PipelineHelpers.ResolveServiceArray<IResourceAuthorizationProvider>(serviceProvider);
        this.ApiAuthorisers = PipelineHelpers.ResolveServiceArray<IApiAuthoriser>(serviceProvider);
        this.OperationAuthorisers = PipelineHelpers.ResolveServiceArray<IOperationAuthoriser>(serviceProvider);
        this.UserAuthorisationContextFactory = serviceProvider.GetService<IUserAuthorisationContextFactory>();
        this.ResourceEventAuditSink = serviceProvider.GetService<IResourceEventAuditSink>();
        this.CompletionObservers = PipelineHelpers.ResolveServiceArray<IOperationCompletionObserver>(serviceProvider);
        this.TimeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

        var blueprintJsonOpts = serviceProvider.GetService<IOptions<BlueprintJsonOptions>>();
        this.BodyJsonOptions = blueprintJsonOpts?.Value?.SerializerOptions;

        // Cache scoped service registrations to avoid per-request DI lookups that would
        // activate an unused scoped instance. Uses IServiceProviderIsService when available
        // (always present in the MS DI container) for zero-activation existence checks.
        // When IServiceProviderIsService is unavailable (e.g. test doubles), defaults to true
        // to preserve backward-compatible runtime behaviour.
        var isService = serviceProvider.GetService<IServiceProviderIsService>();
        this.HasBackgroundTaskScheduler = isService?.IsService(typeof(Blueprint.Tasks.IBackgroundTaskScheduler)) ?? true;
        this.HasUnitOfWork = isService?.IsService(typeof(Blueprint.Persistence.IUnitOfWork)) ?? true;
        this.HasMessageOutbox = isService?.IsService(typeof(Blueprint.Messaging.IMessageOutbox)) ?? true;
    }

    /// <summary>
    /// The root service provider for resolving pipeline-specific cached services that are not part
    /// of the common cross-cutting set (e.g. handler constructor dependencies).
    /// </summary>
    public IServiceProvider ServiceProvider { get; }

    /// <inheritdoc cref="OperationExecutorShell.TenantAccessor"/>
    public ITenantAccessor? TenantAccessor { get; }

    /// <inheritdoc cref="OperationExecutorShell.TenantResolver"/>
    public ITenantResolver? TenantResolver { get; }

    /// <inheritdoc cref="OperationExecutorShell.PropertyPopulators"/>
    public IPropertyPopulator[] PropertyPopulators { get; }

    /// <inheritdoc cref="OperationExecutorShell.AuditSink"/>
    [Obsolete("The completion observer AddBlueprintApi registers calls the IAuditSink for every operation, so a pipeline that calls it as well writes each record twice. Stop calling the sink from the pipeline. AuditSink will be removed in the next major version.")]
    public IAuditSink? AuditSink { get; }

    /// <inheritdoc cref="OperationExecutorShell.ResourceAuthorizationProviders"/>
    public IResourceAuthorizationProvider[] ResourceAuthorizationProviders { get; }

    /// <inheritdoc cref="OperationExecutorShell.ApiAuthorisers"/>
    public IApiAuthoriser[] ApiAuthorisers { get; }

    /// <inheritdoc cref="OperationExecutorShell.OperationAuthorisers"/>
    public IOperationAuthoriser[] OperationAuthorisers { get; }

    /// <inheritdoc cref="OperationExecutorShell.UserAuthorisationContextFactory"/>
    public IUserAuthorisationContextFactory? UserAuthorisationContextFactory { get; }

    /// <inheritdoc cref="OperationExecutorShell.ResourceEventAuditSink"/>
    public IResourceEventAuditSink? ResourceEventAuditSink { get; }

    /// <inheritdoc cref="OperationExecutorShell.BodyJsonOptions"/>
    public System.Text.Json.JsonSerializerOptions? BodyJsonOptions { get; }

    /// <summary>
    /// Gets every registered <see cref="IOperationCompletionObserver"/>, in registration order, or an empty array when none
    /// is. The shell filters them per pipeline and tells those that apply; generated code never reads them.
    /// </summary>
    internal IOperationCompletionObserver[] CompletionObservers { get; }

    /// <summary>
    /// Gets the host's <see cref="System.TimeProvider"/>, or the system clock when it has none, from which the shell reads
    /// an observed execution's start.
    /// </summary>
    internal TimeProvider TimeProvider { get; }

    /// <summary>
    /// Indicates whether <c>IBackgroundTaskScheduler</c> is registered in the container.
    /// When <c>false</c>, generated pipelines skip the per-request DI lookup and flush call,
    /// eliminating ~50ns of unnecessary scoped service activation per request.
    /// </summary>
    public bool HasBackgroundTaskScheduler { get; }

    /// <summary>
    /// Indicates whether <c>IUnitOfWork</c> is registered in the container.
    /// When <c>false</c>, generated command pipelines skip the per-request DI lookup.
    /// </summary>
    public bool HasUnitOfWork { get; }

    /// <summary>
    /// Indicates whether <c>IMessageOutbox</c> is registered in the container.
    /// When <c>false</c>, generated command pipelines skip the per-request DI lookup.
    /// </summary>
    public bool HasMessageOutbox { get; }
}
