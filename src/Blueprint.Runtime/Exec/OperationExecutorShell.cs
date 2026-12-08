using System.Collections.Concurrent;
using System.Diagnostics;
using Blueprint.Auditing;
using Blueprint.Authorization;
using Blueprint.Diagnostics;
using Blueprint.Middleware;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Middleware;
using Blueprint.Tenancy;

namespace Blueprint;

/// <summary>
/// Base class for generated operation executor pipelines that centralises activity lifecycle, structured logging,
/// and exception translation so individual pipelines only implement the operation-specific execution core.
/// </summary>
/// <remarks>
/// The shell also resolves and caches common cross-cutting services (tenancy, property population, auditing)
/// so that every generated pipeline shares the same field layout without per-pipeline field duplication.
/// Generated code references the protected properties to invoke these services at the correct pipeline stage.
/// The shell itself tells the <see cref="IOperationCompletionObserver"/>s that apply to the operation of each execution's
/// final result, after exception translation, so they see every outcome however the operation is hosted. A nested
/// execution is part of its root's and tells none of them.
/// </remarks>
public abstract class OperationExecutorShell : IOperationExecutorPipeline
{
    // Caches derived name strings so 540+ pipelines sharing the same operation type name
    // reuse a single interned instance instead of allocating per-pipeline.
    private static readonly ConcurrentDictionary<string, (string LoggerCategory, string ActivityName)> _nameCache = new(StringComparer.Ordinal);

    private static readonly Action<ILogger, string, Exception?> _logApiOperationExecuting =
        LoggerMessage.Define<string>(
            LogLevel.Debug,
            new EventId(1, "ApiOperationExecuting"),
            "Executing API operation {OperationType} with handler");

    private static readonly Action<ILogger, string, Exception?> _logNonFatalException =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(4, "Non500Exception"),
            "A non-5xx ApiException has occurred with message {ExceptionMessage}");

    private static readonly Action<ILogger, string, Exception?> _logUnhandledException =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(5, "UnhandledException"),
            "An unhandled exception has occurred with message {ExceptionMessage}");

    private static readonly Action<ILogger, string?, string, Exception?> _logObserverFailed =
        LoggerMessage.Define<string?, string>(
            LogLevel.Warning,
            new EventId(6, "CompletionObserverFailed"),
            "The completion observer {ObserverType} failed for operation {OperationType}; the operation's result is unchanged");

    private readonly ILogger _logger;
    private readonly string _operationTypeName;
    private readonly string _activityName;
    private readonly bool _suppressActivity;
    private readonly IServiceProvider? _rootServiceProvider;
    private readonly IOperationCompletionObserver[] _completionObservers;
    private readonly TimeProvider _timeProvider;
    private BlueprintAppExecutor? _executorCached;
    private bool _executorResolved;

    // The completion observers that apply to this pipeline's operation, filtered on its first execution and kept, as the
    // authoriser arrays are: the answer depends only on the descriptor, so a benign race computes the same array twice.
    private IOperationCompletionObserver[]? _applicableCompletionObservers;

    /// <summary>
    /// Gets the pipeline-scoped logger created from the <see cref="ILoggerFactory"/> supplied at construction time.
    /// Generated pipelines use this when injecting <c>ILogger</c> into handler base-class properties
    /// (e.g., the <c>BlueprintApiOperations.Logger</c> pattern used by Signature 365 handlers).
    /// </summary>
    protected ILogger Logger => this._logger;

    /// <summary>
    /// Gets the tenant accessor cached at pipeline construction time, or <see langword="null"/> when
    /// first-class tenancy is not registered. Generated tenant module code reads this to store the
    /// resolved tenant ID during the Population stage.
    /// </summary>
    protected ITenantAccessor? TenantAccessor { get; }

    /// <summary>
    /// Gets the tenant resolver cached at pipeline construction time, or <see langword="null"/> when
    /// first-class tenancy is not registered. Generated tenant module code reads this to resolve the
    /// tenant from the authenticated principal during the Population stage.
    /// </summary>
    protected ITenantResolver? TenantResolver { get; }

    /// <summary>
    /// Gets the property populators resolved at pipeline construction time. Returns an empty array
    /// when no populators are registered. Generated property population module code iterates this
    /// during the Population stage.
    /// </summary>
    protected IPropertyPopulator[] PropertyPopulators { get; }

    // Lazily-filtered populator array. Populated on first request when the descriptor is available.
    private IPropertyPopulator[]? _applicablePropertyPopulators;

    /// <summary>
    /// Returns the subset of <see cref="PropertyPopulators"/> that apply to the given operation descriptor.
    /// Populators implementing <see cref="ITargetedPropertyPopulator"/> are filtered by their
    /// <see cref="ITargetedPropertyPopulator.AppliesTo"/> method; those implementing only
    /// <see cref="IPropertyPopulator"/> always apply. The result is cached for the pipeline lifetime.
    /// </summary>
    /// <param name="descriptor">The operation descriptor used to filter targeted populators.</param>
    /// <returns>A cached array containing only the populators that apply to this pipeline's operation.</returns>
    protected IPropertyPopulator[] GetApplicablePropertyPopulators(ApiOperationDescriptor descriptor)
    {
        return this._applicablePropertyPopulators ??= FilterApplicablePopulators(this.PropertyPopulators, descriptor);
    }

    private static IPropertyPopulator[] FilterApplicablePopulators(IPropertyPopulator[] all, ApiOperationDescriptor descriptor)
    {
        if (all.Length == 0)
        {
            return all;
        }

        // Check if any populator implements ITargetedPropertyPopulator — if none do, return original array
        var hasTargeted = false;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i] is ITargetedPropertyPopulator)
            {
                hasTargeted = true;
                break;
            }
        }

        if (!hasTargeted)
        {
            return all;
        }

        // Count applicable populators
        var count = 0;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i] is ITargetedPropertyPopulator targeted)
            {
                if (targeted.AppliesTo(descriptor))
                {
                    count++;
                }
            }
            else
            {
                // Non-targeted populators always apply
                count++;
            }
        }

        if (count == all.Length)
        {
            return all;
        }

        if (count == 0)
        {
            return [];
        }

        var result = new IPropertyPopulator[count];
        var idx = 0;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i] is ITargetedPropertyPopulator targeted)
            {
                if (targeted.AppliesTo(descriptor))
                {
                    result[idx++] = all[i];
                }
            }
            else
            {
                result[idx++] = all[i];
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the audit sink cached at pipeline construction time, or <see langword="null"/> when
    /// auditing is not configured. Generated pipelines no longer read it: the sink is called by the completion
    /// observer <c>AddBlueprintApi</c> registers (it applies when an <see cref="IAuditSink"/> is registered), for every
    /// operation, hand-written pipelines' included, so a pipeline that still calls the sink itself writes a second record.
    /// </summary>
    [Obsolete("The completion observer AddBlueprintApi registers calls the IAuditSink for every operation, so a pipeline that calls it as well writes each record twice. Stop calling the sink from the pipeline. AuditSink will be removed in the next major version.")]
    protected IAuditSink? AuditSink { get; }

    /// <summary>
    /// Gets the resource authorization providers cached at pipeline construction time, in registration order, or an
    /// empty array when none is registered. Each receives pre-expanded resource keys (compile-time string interpolation)
    /// for zero-reflection authorization checks, and every one must allow.
    /// </summary>
    protected IResourceAuthorizationProvider[] ResourceAuthorizationProviders { get; }

    /// <summary>
    /// Gets the API authoriser instances cached at pipeline construction time. Returns an empty
    /// array when no authorisers are registered. Generated authorisation module code iterates this
    /// during the Authorisation stage to apply business-level authorization rules.
    /// </summary>
    protected IApiAuthoriser[] ApiAuthorisers { get; }

    /// <summary>
    /// Gets the per-operation authoriser instances cached at pipeline construction time. Returns an
    /// empty array when no operation authorisers are registered. Generated authorisation module code
    /// iterates this alongside <see cref="ApiAuthorisers"/> during the Authorisation stage.
    /// </summary>
    protected IOperationAuthoriser[] OperationAuthorisers { get; }

    // Lazily-filtered authoriser arrays. Populated on first request when the descriptor is available.
    // Thread-safe via benign race: deterministic result + immutable array = safe to double-compute.
    private IApiAuthoriser[]? _applicableApiAuthorisers;
    private IOperationAuthoriser[]? _applicableOperationAuthorisers;

    /// <summary>
    /// Returns the subset of <see cref="ApiAuthorisers"/> that apply to the given operation descriptor.
    /// Lazily computed on first request and cached for the lifetime of the pipeline. Since
    /// <see cref="IApiAuthoriser.AppliesTo"/> is deterministic per descriptor, this eliminates
    /// N virtual calls per request (where N = total authorisers that DON'T apply to this operation).
    /// </summary>
    /// <param name="descriptor">The operation descriptor used to filter authorisers via <see cref="IOperationAuthoriser.AppliesTo"/>.</param>
    /// <returns>A cached array containing only the authorisers that apply to this pipeline's operation.</returns>
    protected IApiAuthoriser[] GetApplicableApiAuthorisers(ApiOperationDescriptor descriptor)
    {
        return this._applicableApiAuthorisers ??= FilterApplicable(this.ApiAuthorisers, descriptor);
    }

    /// <summary>
    /// Returns the subset of <see cref="OperationAuthorisers"/> that apply to the given operation descriptor.
    /// Lazily computed on first request and cached for the lifetime of the pipeline.
    /// </summary>
    /// <param name="descriptor">The operation descriptor used to filter operation authorisers via <see cref="IOperationAuthoriser.AppliesTo"/>.</param>
    /// <returns>A cached array containing only the operation authorisers that apply to this pipeline's operation.</returns>
    protected IOperationAuthoriser[] GetApplicableOperationAuthorisers(ApiOperationDescriptor descriptor)
    {
        return this._applicableOperationAuthorisers ??= FilterApplicable(this.OperationAuthorisers, descriptor);
    }

    private static T[] FilterApplicable<T>(T[] all, ApiOperationDescriptor descriptor)
        where T : IOperationAuthoriser
    {
        if (all.Length == 0)
        {
            return all;
        }

        // Count applicable first to avoid intermediate list allocation
        var count = 0;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i].AppliesTo(descriptor))
            {
                count++;
            }
        }

        // Fast path: all apply — return original array (no allocation)
        if (count == all.Length)
        {
            return all;
        }

        // Fast path: none apply — return empty array
        if (count == 0)
        {
            return [];
        }

        var result = new T[count];
        var idx = 0;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i].AppliesTo(descriptor))
            {
                result[idx++] = all[i];
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the user authorisation context factory cached at pipeline construction time, or
    /// <see langword="null"/> when none is registered. Generated authentication module code calls
    /// this to load the user context after identity verification, making claims-based context
    /// available for authorization template expansion.
    /// </summary>
    protected IUserAuthorisationContextFactory? UserAuthorisationContextFactory { get; }

    /// <summary>
    /// Gets the resource-event audit sink cached at pipeline construction time, or
    /// <see langword="null"/> when none is registered. Generated resource-event audit module code
    /// calls this in the PostExecution stage to record resource creation/update/deletion events.
    /// </summary>
    protected IResourceEventAuditSink? ResourceEventAuditSink { get; }

    /// <summary>
    /// Gets the <see cref="BlueprintAppExecutor"/> used for nested operation dispatch (e.g. resolving
    /// <see cref="Blueprint.Http.ResourceEvent.SelfQuery"/>). Lazily resolved from the root service
    /// provider on first access to avoid circular-dependency issues during construction: the executor
    /// creates pipelines, each of which would eagerly resolve the executor that is still being built.
    /// </summary>
    protected BlueprintAppExecutor? Executor
    {
        get
        {
            if (!this._executorResolved)
            {
                this._executorCached = this._rootServiceProvider is not null
                    ? Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<BlueprintAppExecutor>(this._rootServiceProvider)
                    : null;
                this._executorResolved = true;
            }

            return this._executorCached;
        }
    }

    /// <summary>
    /// Gets the <see cref="System.Text.Json.JsonSerializerOptions"/> used for body deserialization,
    /// cached at pipeline construction time. Contains custom converters (e.g. NodaTime) configured
    /// via <see cref="Blueprint.Http.BlueprintJsonOptions"/>. Passed through to
    /// <see cref="PipelineHelpers.ReadJsonBodyAsync{TOperation}"/> so that the generated
    /// <c>PopulateFromJsonBody</c> delegate can use converters for complex types without per-request
    /// DI resolution.
    /// </summary>
    protected System.Text.Json.JsonSerializerOptions? BodyJsonOptions { get; }

    /// <summary>
    /// Indicates whether <c>IBackgroundTaskScheduler</c> is registered in the DI container.
    /// When <c>false</c>, generated pipelines skip the flush call entirely, avoiding a per-request
    /// scoped service activation for operations that never schedule background tasks.
    /// </summary>
    protected bool HasBackgroundTaskScheduler { get; }

    /// <summary>
    /// Indicates whether <c>IUnitOfWork</c> is registered in the DI container.
    /// When <c>false</c>, generated command pipelines skip the save-changes call.
    /// </summary>
    protected bool HasUnitOfWork { get; }

    /// <summary>
    /// Indicates whether <c>IMessageOutbox</c> is registered in the DI container.
    /// When <c>false</c>, generated command pipelines skip the outbox commit call.
    /// </summary>
    protected bool HasMessageOutbox { get; }

    /// <summary>
    /// Initialises a new instance of <see cref="OperationExecutorShell"/> with the supplied logger factory and
    /// operation type name used for activity tracing and structured log entries.
    /// </summary>
    /// <param name="loggerFactory">The logger factory that creates the pipeline-scoped logger instance.</param>
    /// <param name="operationTypeName">The short operation type name used in activity names and log messages.</param>
    /// <param name="suppressActivity">
    /// When <c>true</c>, the pipeline will not create a trace <see cref="Activity"/> for this operation.
    /// Logging, audit sinks, and exception handling remain active.
    /// </param>
    /// <remarks>
    /// Kept for backward compatibility with companion generators that do not pass <c>IServiceProvider</c>.
    /// Common cross-cutting services are not resolved — subclasses must manage their own fields.
    /// </remarks>
    protected OperationExecutorShell(ILoggerFactory loggerFactory, string operationTypeName, bool suppressActivity = false)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationTypeName);

        var (loggerCategory, activityName) = _nameCache.GetOrAdd(
            operationTypeName,
            static name => (string.Concat(name, "ExecutorPipeline"), string.Concat(name, "Pipeline")));

        this._logger = loggerFactory.CreateLogger(loggerCategory);
        this._operationTypeName = operationTypeName;
        this._activityName = activityName;
        this._suppressActivity = suppressActivity;
        this.PropertyPopulators = [];
        this.ResourceAuthorizationProviders = [];
        this.ApiAuthorisers = [];
        this.OperationAuthorisers = [];
        this._completionObservers = [];
        this._timeProvider = TimeProvider.System;
    }

    /// <summary>
    /// Initialises a new instance of <see cref="OperationExecutorShell"/> with the supplied logger factory,
    /// operation type name, and service provider. Common cross-cutting services (tenancy, property population,
    /// auditing) are resolved once from the root <paramref name="serviceProvider"/> and cached for the
    /// pipeline's lifetime, eliminating per-pipeline field duplication in generated code.
    /// </summary>
    /// <param name="loggerFactory">The logger factory that creates the pipeline-scoped logger instance.</param>
    /// <param name="operationTypeName">The short operation type name used in activity names and log messages.</param>
    /// <param name="serviceProvider">The root service provider used to resolve cached cross-cutting services.</param>
    /// <param name="suppressActivity">
    /// When <c>true</c>, the pipeline will not create a trace <see cref="Activity"/> for this operation.
    /// Logging, audit sinks, and exception handling remain active.
    /// </param>
    /// <remarks>
    /// Retained for backward compatibility with companion generators that have not yet adopted the
    /// <see cref="PipelineServices"/> overload. Prefer the <see cref="PipelineServices"/> constructor
    /// for new code — it avoids redundant DI lookups when many pipelines share the same service set.
    /// </remarks>
    protected OperationExecutorShell(ILoggerFactory loggerFactory, string operationTypeName, IServiceProvider serviceProvider, bool suppressActivity = false)
        : this(loggerFactory, operationTypeName, suppressActivity)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        this.TenantAccessor = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<ITenantAccessor>(serviceProvider);
        this.TenantResolver = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<ITenantResolver>(serviceProvider);
        this.PropertyPopulators = PipelineHelpers.ResolveServiceArray<IPropertyPopulator>(serviceProvider);
#pragma warning disable CS0618 // Kept, obsolete, for hand-written pipelines until the next major version
        this.AuditSink = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<IAuditSink>(serviceProvider);
#pragma warning restore CS0618
        this.ResourceAuthorizationProviders = PipelineHelpers.ResolveServiceArray<IResourceAuthorizationProvider>(serviceProvider);
        this.ApiAuthorisers = PipelineHelpers.ResolveServiceArray<IApiAuthoriser>(serviceProvider);
        this.OperationAuthorisers = PipelineHelpers.ResolveServiceArray<IOperationAuthoriser>(serviceProvider);
        this.UserAuthorisationContextFactory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<IUserAuthorisationContextFactory>(serviceProvider);
        this.ResourceEventAuditSink = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<IResourceEventAuditSink>(serviceProvider);
        this._completionObservers = PipelineHelpers.ResolveServiceArray<IOperationCompletionObserver>(serviceProvider);
        this._timeProvider = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<TimeProvider>(serviceProvider) ?? TimeProvider.System;

        // Store the root service provider for lazy Executor resolution — see Executor property.
        this._rootServiceProvider = serviceProvider;

        var blueprintJsonOpts = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<Microsoft.Extensions.Options.IOptions<Blueprint.Http.BlueprintJsonOptions>>(serviceProvider);
        this.BodyJsonOptions = blueprintJsonOpts?.Value?.SerializerOptions;
    }

    /// <summary>
    /// Initialises a new instance of <see cref="OperationExecutorShell"/> from a pre-resolved
    /// <see cref="PipelineServices"/> bundle. Property assignments replace per-pipeline DI lookups,
    /// so all pipelines share the same resolved service set with no redundant container queries.
    /// </summary>
    /// <param name="loggerFactory">The logger factory that creates the pipeline-scoped logger instance.</param>
    /// <param name="operationTypeName">The short operation type name used in activity names and log messages.</param>
    /// <param name="services">The pre-resolved cross-cutting service bundle created once per executor.</param>
    /// <param name="suppressActivity">
    /// When <c>true</c>, the pipeline will not create a trace <see cref="Activity"/> for this operation.
    /// Logging, audit sinks, and exception handling remain active.
    /// </param>
    protected OperationExecutorShell(ILoggerFactory loggerFactory, string operationTypeName, PipelineServices services, bool suppressActivity = false)
        : this(loggerFactory, operationTypeName, suppressActivity)
    {
        ArgumentNullException.ThrowIfNull(services);

        this.TenantAccessor = services.TenantAccessor;
        this.TenantResolver = services.TenantResolver;
        this.PropertyPopulators = services.PropertyPopulators;
#pragma warning disable CS0618 // Kept, obsolete, for hand-written pipelines until the next major version
        this.AuditSink = services.AuditSink;
#pragma warning restore CS0618
        this.ResourceAuthorizationProviders = services.ResourceAuthorizationProviders;
        this.ApiAuthorisers = services.ApiAuthorisers;
        this.OperationAuthorisers = services.OperationAuthorisers;
        this.UserAuthorisationContextFactory = services.UserAuthorisationContextFactory;
        this.ResourceEventAuditSink = services.ResourceEventAuditSink;
        this.BodyJsonOptions = services.BodyJsonOptions;
        this.HasBackgroundTaskScheduler = services.HasBackgroundTaskScheduler;
        this.HasUnitOfWork = services.HasUnitOfWork;
        this.HasMessageOutbox = services.HasMessageOutbox;
        this._completionObservers = services.CompletionObservers;
        this._timeProvider = services.TimeProvider;

        // Store the root service provider for lazy Executor resolution — see Executor property.
        this._rootServiceProvider = services.ServiceProvider;
    }

    /// <inheritdoc />
    public ValueTask<OperationResult> ExecuteAsync(ApiOperationContext context)
    {
        // A nested execution is part of its root's, which is observed in its place, so no observer is told of it
        if (context.IsNested)
        {
            return this.ExecuteAndTranslateAsync(context);
        }

        // Only an execution some observer applies to is timed: an operation with none keeps the fast path as it was
        var observers = this._applicableCompletionObservers ??= this.FilterApplicableCompletionObservers(context);

        return observers.Length == 0
            ? this.ExecuteAndTranslateAsync(context)
            : this.ExecuteObservedAsync(context, observers);
    }

    /// <summary>
    /// Executes the operation as <see cref="ExecuteAndTranslateAsync"/> does, timed, and once its result is final tells
    /// each observer in turn. An observer that throws is recorded and passed over; the result is returned as it was.
    /// </summary>
    /// <remarks>
    /// Observers are told as the pipeline left the operation, though they run after it: under the tenant its tenant
    /// resolution made current, and, for a <c>[RetryOn]</c> operation outside an HTTP request, with the context's services
    /// still those of the attempt whose result it is, whose scope is disposed, and the host's services put back, once they
    /// have been told. A failure to dispose it becomes the result, as it did when the retry wrapper disposed it, though the
    /// observers have been told of the result before it. A failure of the shell's own between the pipeline and the
    /// observers (a pipeline that returned no result, a tenant accessor that throws) is translated into the result too, and
    /// that scope is still disposed: nothing is thrown to the host.
    /// </remarks>
    private async ValueTask<OperationResult> ExecuteObservedAsync(ApiOperationContext context, IOperationCompletionObserver[] observers)
    {
        // The wall clock is read once, for the start; the duration is the monotonic clock's, which no adjustment moves
        var startedAt = this._timeProvider.GetUtcNow();
        var started = Stopwatch.GetTimestamp();
        var hostActivity = Activity.Current;

        // So the retry wrapper leaves the last attempt's scope to be disposed below, once the observers have been told
        context.IsObserved = true;

        // Only this execution's tenant resolution, replay and commit are carried: a context executed again that fails before
        // resolving a tenant is observed under the caller's tenant, and one that fails before its commit as uncommitted, not
        // as its last execution was. Unobserved, none of them is read, so they are not reset.
        context.IsTenantResolved = false;
        context.ResolvedTenantId = null;
        context.IsIdempotentReplay = false;
        context.IsDroppedRedelivery = false;
        context.CommittedResult = null;

        OperationResult result;

        try
        {
            result = await this.ExecuteAndTranslateAsync(context).ConfigureAwait(false);

            // The pipeline's span started in this method's execution context and, when it was awaited, ended in another, so here
            // it is still current though it has ended: observers run in the span that was current when the operation was entered
            Activity.Current = hostActivity;

            var completion = new OperationCompletion(context, result, startedAt, Stopwatch.GetElapsedTime(started))
            {
                CommittedResult = context.CommittedResult,
            };

            // The pipeline made its tenant current in its own execution context, which never flows back here, even when it
            // completed synchronously. Made current again in this async method's own, it never flows back to the caller
            // either. A pipeline that resolved none leaves the observers the caller's.
            if (context.IsTenantResolved && this.TenantAccessor is { } tenantAccessor)
            {
                tenantAccessor.Current = context.ResolvedTenantId;
            }

            foreach (var observer in observers)
            {
                try
                {
                    await observer.OnCompletedAsync(completion).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    this.RecordObserverFailure(context.Activity, observer, e);
                }
            }
        }
        catch (Exception e)
        {
            // An observer's own failure is caught above and never changes the result. This is the shell's: a pipeline that
            // returned no result to make a completion of, or a tenant accessor that refused the tenant. Like any other failure
            // of the execution it is translated, never thrown to the host.
            result = this.HandleException(context, e);
        }
        finally
        {
            // A context the host executes again, unobserved, has its last attempt's scope disposed by the retry wrapper
            context.IsObserved = false;

            if (context.ObservedAttemptScope is { } attempt)
            {
                context.ObservedAttemptScope = null;
                context.ServiceProvider = attempt.HostServices;

                try
                {
                    await attempt.Scope.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    result = this.HandleException(context, e);
                }
            }
        }

        return result;
    }

    private IOperationCompletionObserver[] FilterApplicableCompletionObservers(ApiOperationContext context)
    {
        var all = this._completionObservers;

        if (all.Length == 0)
        {
            return all;
        }

        // One pass, so each observer is asked once and the array holds exactly those that answered yes
        var applicable = new IOperationCompletionObserver[all.Length];
        var count = 0;

        foreach (var observer in all)
        {
            bool applies;

            try
            {
                applies = observer.AppliesTo(context.Descriptor);
            }
            catch (Exception e)
            {
                // An observer never changes an outcome, so one that cannot say whether it applies does not apply
                this.RecordObserverFailure(context.Activity, observer, e);
                applies = false;
            }

            if (applies)
            {
                applicable[count++] = observer;
            }
        }

        if (count == all.Length)
        {
            return all;
        }

        if (count == 0)
        {
            return [];
        }

        Array.Resize(ref applicable, count);

        return applicable;
    }

    private void RecordObserverFailure(Activity? activity, IOperationCompletionObserver observer, Exception exception)
    {
        // Logged as well as traced, so a host with no listener, or an unsampled trace, still sees it. An AppliesTo that
        // throws is kept as "does not apply" for the life of the pipeline, so this is the only sign that it was turned off.
        _logObserverFailed(this._logger, observer.GetType().FullName, this._operationTypeName, exception);

        if (activity == null)
        {
            return;
        }

        activity.AddEvent(new ActivityEvent("blueprint.observer.failed", default, new ActivityTagsCollection
        {
            { "blueprint.operation.type", this._operationTypeName },
            { "blueprint.observer.type", observer.GetType().FullName },
            { "exception.type", exception.GetType().FullName },
            { "exception.message", exception.Message },
            { "exception.stacktrace", exception.StackTrace },
        }));
    }

    /// <summary>
    /// Executes the operation-specific pipeline inside the operation's activity and translates any exception it throws into
    /// the result it returns, completing synchronously, with no allocation of its own, when the pipeline does.
    /// </summary>
    private ValueTask<OperationResult> ExecuteAndTranslateAsync(ApiOperationContext context)
    {
        var activity = this._suppressActivity
            ? null
            : BlueprintActivitySource.ActivitySource.StartActivity(
                this._activityName,
                ActivityKind.Internal);

        ValueTask<OperationResult> coreTask;

        try
        {
            _logApiOperationExecuting(this._logger, this._operationTypeName, null);
            coreTask = this.ExecuteCoreAsync(context);
        }
        catch (Exception e)
        {
            activity?.Dispose();
            return new ValueTask<OperationResult>(this.HandleException(context, e));
        }

        // Fast path: if the pipeline completed synchronously, avoid async state machine allocation.
        if (coreTask.IsCompletedSuccessfully)
        {
            activity?.Dispose();
            return coreTask;
        }

        return new ValueTask<OperationResult>(this.AwaitAndHandleExceptions(coreTask, context, activity));
    }

    private async Task<OperationResult> AwaitAndHandleExceptions(
        ValueTask<OperationResult> coreTask,
        ApiOperationContext context,
        Activity? activity)
    {
        try
        {
            return await coreTask.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return this.HandleException(context, e);
        }
        finally
        {
            activity?.Dispose();
        }
    }

    private OperationResult HandleException(ApiOperationContext context, Exception e)
    {
        // The handler's ProxyResult is replaced by the failure, so nothing else will ever see or dispose its response.
        if (context.UnownedProxyResult is { } abandoned)
        {
            context.UnownedProxyResult = null;
            abandoned.DownstreamResponse.Dispose();
        }

        if (e is Validation.ValidationException ve)
        {
            context.Activity?.SetTag("otel.status_code", "OK");
            return new ValidationFailedResult(ve);
        }

        if (e is System.ComponentModel.DataAnnotations.ValidationException dve)
        {
            context.Activity?.SetTag("otel.status_code", "OK");
            return ValidationMiddlewareBuilder.ToValidationFailedResult(dve);
        }

        if (e is ApiException apiException && apiException.HttpStatus < 500)
        {
            _logNonFatalException(this._logger, e.Message, e);
            context.Activity?.SetTag("otel.status_code", "OK");
        }
        else
        {
            BlueprintActivitySource.RecordException(context.Activity, e, false);
            _logUnhandledException(this._logger, e.Message, e);
            context.Activity?.SetTag("otel.status_code", "ERROR");
            context.Activity?.SetTag("otel.status_description", e.Message);
        }

        return new UnhandledExceptionResult(e);
    }

    /// <summary>
    /// Executes the operation-specific pipeline stages (population, authentication, validation, handler invocation).
    /// Generated pipelines override this method with the tailored per-operation pipeline body.
    /// Returns <see cref="ValueTask{TResult}"/> to leverage pooled async state machines on .NET 10+,
    /// eliminating per-call state machine allocation when the pipeline completes synchronously.
    /// </summary>
    /// <param name="context">The operation execution context.</param>
    /// <returns>The operation result produced by the pipeline.</returns>
    protected abstract ValueTask<OperationResult> ExecuteCoreAsync(ApiOperationContext context);
}
