using System.Diagnostics;
using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Proves that a sink registered with <c>AddAuditSink</c> is called by the built-in completion observer: on
/// success only, never for <c>[DoNotAudit]</c> or a nested operation, with the <c>blueprint.audit.*</c> events on
/// the context's activity, and best-effort (sink exceptions do not break the pipeline).
/// </summary>
public class AuditingModuleIntegrationTests
{
    [Fact]
    public async Task When_handler_succeeds_then_audit_sink_is_called()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().NotBeOfType<ValidationFailedResult>();
        log.RecordCallCount.Should().Be(1, "audit sink should be called exactly once after successful handler execution");
        log.LastContext.Should().BeSameAs(context);
        log.LastResult.Should().BeSameAs(result);
    }

    [Fact]
    public async Task When_handler_fails_validation_then_audit_sink_is_not_called()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());

        // RequiredField is left null to trigger validation failure
        var (pipeline, context) = CreateContext(provider, new AuditableWriteCommand());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<ValidationFailedResult>();
        log.RecordCallCount.Should().Be(0, "audit sink should NOT be called when validation fails");
    }

    [Fact]
    public async Task When_handler_throws_then_audit_sink_is_not_called()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new CompletionObserverQuery { Fail = true });

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>();
        log.RecordCallCount.Should().Be(0, "audit sink should NOT be called when the handler throws");
    }

    [Fact]
    public async Task When_no_audit_sink_registered_then_pipeline_completes_without_error()
    {
        await using var provider = BuildProvider(new AuditLog(), static _ => { });
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task When_AddAuditSink_is_called_twice_then_each_success_is_audited_once()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>().AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        await pipeline.ExecuteAsync(context);

        log.RecordCallCount.Should().Be(1, "the sink is one service, however often it is registered, and is told once");
    }

    [Fact]
    public async Task When_the_sink_is_registered_directly_then_a_success_is_audited()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.Services.AddSingleton<IAuditSink, TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        await pipeline.ExecuteAsync(context);

        log.RecordCallCount.Should().Be(1);
    }

    [Fact]
    public async Task When_no_audit_sink_is_registered_then_the_audit_observer_applies_to_no_operation()
    {
        await using var provider = BuildProvider(new AuditLog(), static _ => { });
        var observer = provider.GetServices<IOperationCompletionObserver>().Should().ContainSingle().Subject;
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();

        observer.AppliesTo(app.FindOperation(typeof(AuditableQuery))!).Should().BeFalse("there is no sink to call, so no completion is timed");
    }

    [Fact]
    public async Task When_audit_sink_throws_then_pipeline_still_returns_success()
    {
        await using var provider = BuildProvider(new AuditLog(), static b => b.AddAuditSink<ThrowingAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        var result = await pipeline.ExecuteAsync(context);

        // Best-effort: even though the sink threw, the pipeline returns the handler result
        result.Should().BeOfType<OkResult<string>>();
    }

    [Fact]
    public async Task When_operation_has_DoNotAudit_then_audit_sink_is_not_called()
    {
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new NonAuditableQuery());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>();
        log.RecordCallCount.Should().Be(0, "audit sink should NOT be called for [DoNotAudit] operations");
    }

    [Fact]
    public async Task When_an_operation_is_nested_then_only_the_root_is_audited()
    {
        // The nested operation's record used to be queued on the root and written ahead of the root's own
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new NestingCompletionObserverQuery());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>();
        log.Records.Should().Equal([(typeof(NestingCompletionObserverQuery), false)]);
    }

    [Fact]
    public async Task When_the_audit_sink_executes_an_operation_nested_then_the_root_is_audited_once_and_nothing_is_left_for_it_to_write()
    {
        // The sink is told after the root's pipeline has written what its nested operations left it. A nested operation
        // the sink executed used to queue its record on the root all the same, where it was never written.
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<NestingAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>();
        ((NestingAuditSink)provider.GetRequiredService<IAuditSink>()).NestedResults
            .Should().ContainSingle().Which.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("auditable-result");

        // Whatever is left on the root is completed, as its pipeline's last step completes it
        await PipelineHelpers.CompleteDeferredNestedEffectsAsync(context, result);

        log.Records.Should().Equal(
            [(typeof(AuditableQuery), false)],
            "the root is audited once, and the operation its sink executed nested is not audited at all");
    }

    [Fact]
    public async Task When_tenancy_is_registered_then_the_sink_records_under_the_tenant_the_operation_ran_under()
    {
        // Before #241 the sink ran inside the pipeline, after its tenant resolution; it runs after the pipeline now, whose
        // ambient tenant does not flow back
        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddTenancy<AsyncLocalTenantAccessor, TenantClaimResolver>().AddAuditSink<TenantRecordingAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());
        context.UserPrincipal = TenantClaimResolver.PrincipalOf("tenant-7");

        await pipeline.ExecuteAsync(context);

        log.Tenants.Should().Equal("tenant-7");
    }

    [Fact]
    public async Task When_handler_succeeds_with_activity_then_audit_events_include_operation_type_and_trace_context()
    {
        using var activity = new Activity("audit-correlation-test");
        activity.Start();

        var log = new AuditLog();
        await using var provider = BuildProvider(log, static b => b.AddAuditSink<TestAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());
        context.Activity = activity;

        await pipeline.ExecuteAsync(context);

        // The pipeline should emit blueprint.audit.started and blueprint.audit.succeeded events
        var events = activity.Events.ToList();
        events.Should().Contain(
            static e => e.Name == "blueprint.audit.started",
            "audit started event should be emitted before calling the sink");
        events.Should().Contain(
            static e => e.Name == "blueprint.audit.succeeded",
            "audit succeeded event should be emitted after successful sink call");

        // The started event should include the operation type tag
        var startedEvent = events.First(static e => e.Name == "blueprint.audit.started");
        startedEvent.Tags.Should().Contain(
            tag => tag.Key == "blueprint.operation.type" && (string)tag.Value! == "AuditableQuery",
            "audit started event should include the operation type name");
    }

    [Fact]
    public async Task When_audit_sink_throws_with_activity_then_failed_event_includes_exception_and_operation_type()
    {
        using var activity = new Activity("audit-failure-correlation-test");
        activity.Start();

        await using var provider = BuildProvider(new AuditLog(), static b => b.AddAuditSink<ThrowingAuditSink>());
        var (pipeline, context) = CreateContext(provider, new AuditableQuery());
        context.Activity = activity;

        await pipeline.ExecuteAsync(context);

        var events = activity.Events.ToList();

        // Should have started event and failed event (no succeeded)
        events.Should().Contain(
            static e => e.Name == "blueprint.audit.started",
            "audit started event should still be emitted even when the sink will fail");
        events.Should().NotContain(
            static e => e.Name == "blueprint.audit.succeeded",
            "audit succeeded event should NOT be emitted when the sink throws");
        events.Should().Contain(
            static e => e.Name == "blueprint.audit.failed",
            "audit failed event should be emitted when the sink throws");

        // The failed event should include exception details and operation type
        var failedEvent = events.First(static e => e.Name == "blueprint.audit.failed");
        failedEvent.Tags.Should().Contain(
            tag => tag.Key == "blueprint.operation.type" && (string)tag.Value! == "AuditableQuery",
            "audit failed event should include the operation type name");
        failedEvent.Tags.Should().Contain(
            tag => tag.Key == "exception.type" && ((string)tag.Value!).Contains("InvalidOperationException"),
            "audit failed event should include the exception type");
        failedEvent.Tags.Should().Contain(
            tag => tag.Key == "exception.message" && (string)tag.Value! == "Simulated audit sink failure",
            "audit failed event should include the exception message");
    }

    [Fact]
    public async Task When_operation_has_DoNotRecordPerformanceMetrics_then_no_activity_is_created()
    {
        await using var provider = BuildProvider(new AuditLog(), static _ => { });
        var (pipeline, context) = CreateContext(provider, new NoMetricsQuery());

        // Capture the current activity before pipeline execution
        var activityBefore = Activity.Current;

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>();
        ((OkResult<string>)result).Content.Should().Be("no-metrics");

        // The pipeline should NOT have started its own pipeline activity
        // (Activity.Current should either be null or whatever it was before,
        // not a new "NoMetricsQueryPipeline" activity)
        Activity.Current.Should().Be(activityBefore,
            "pipeline should not create a trace activity for [DoNotRecordPerformanceMetrics] operations");
    }

    private static ServiceProvider BuildProvider(AuditLog log, Action<BlueprintServiceBuilder> configure)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(log);

        // The nested operation's handler takes the host's clock
        services.AddSingleton(TimeProvider.System);
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);

        return services.BuildServiceProvider();
    }

    private static (IOperationExecutorPipeline Pipeline, ApiOperationContext Context) CreateContext(ServiceProvider provider, IOperation operation)
    {
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(provider.CreateScope().ServiceProvider, app, app.FindOperation(operation.GetType())!, CancellationToken.None)
        {
            Operation = operation,
            SkipAuthorisation = true,
        };

        var executor = provider.GetRequiredService<IntegrationTestBlueprintAppExecutor>();

        return (executor.GetPipeline(operation.GetType()), context);
    }
}

/// <summary>
/// What the <see cref="TestAuditSink"/> was called with.
/// </summary>
public sealed class AuditLog
{
    /// <summary>Gets the number of times RecordAsync was called.</summary>
    public int RecordCallCount => this.Records.Count;

    /// <summary>Gets or sets the last context passed to RecordAsync.</summary>
    public ApiOperationContext? LastContext { get; set; }

    /// <summary>Gets or sets the last result passed to RecordAsync.</summary>
    public OperationResult? LastResult { get; set; }

    /// <summary>Gets the operation type and nesting of each call, in order.</summary>
    public List<(Type OperationType, bool IsNested)> Records { get; } = [];

    /// <summary>Gets the ambient tenant of each call a <see cref="TenantRecordingAuditSink"/> was given, in order.</summary>
    public List<string?> Tenants { get; } = [];
}

/// <summary>
/// Test audit sink that records the ambient tenant it is called under.
/// </summary>
/// <param name="tenantAccessor">The ambient tenant.</param>
/// <param name="log">Where the calls are recorded.</param>
public sealed class TenantRecordingAuditSink(ITenantAccessor tenantAccessor, AuditLog log) : IAuditSink
{
    /// <inheritdoc />
    public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
    {
        log.Tenants.Add(tenantAccessor.Current);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Test audit sink that records calls for assertion.
/// </summary>
/// <param name="log">Where the calls are recorded.</param>
public sealed class TestAuditSink(AuditLog log) : IAuditSink
{
    /// <inheritdoc />
    public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
    {
        log.Records.Add((context.Descriptor.OperationType, context.IsNested));
        log.LastContext = context;
        log.LastResult = result;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Test audit sink that records calls as <see cref="TestAuditSink"/> does and, recording a root operation, executes
/// <see cref="AuditableQuery"/> nested in it, as a sink that looks something up through an operation would.
/// </summary>
/// <param name="log">Where the calls are recorded.</param>
public sealed class NestingAuditSink(AuditLog log) : IAuditSink
{
    /// <summary>Gets the results of the operations the sink executed nested, in order.</summary>
    public List<OperationResult> NestedResults { get; } = [];

    /// <inheritdoc />
    public async Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
    {
        log.Records.Add((context.Descriptor.OperationType, context.IsNested));

        if (!context.IsNested)
        {
            // Resolved as the sink runs: the executor resolves the sink as it is made
            var executor = context.ServiceProvider.GetRequiredService<BlueprintAppExecutor>();
            this.NestedResults.Add(await executor.ExecuteAsync(context.CreateNested(new AuditableQuery(), skipAuthorisation: true)));
        }
    }
}

/// <summary>
/// Audit sink that throws to prove best-effort semantics.
/// </summary>
public sealed class ThrowingAuditSink : IAuditSink
{
    /// <inheritdoc />
    public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("Simulated audit sink failure");
    }
}

/// <summary>
/// A query operation that participates in auditing.
/// </summary>
public partial class AuditableQuery : IQuery<string>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <returns>An auditable result.</returns>
    public static Task<string> HandleAsync(AuditableQuery operation)
    {
        return Task.FromResult("auditable-result");
    }
}

/// <summary>
/// A command operation that participates in auditing but can fail validation.
/// </summary>
public partial class AuditableWriteCommand : ICommand
{
    /// <summary>Gets or sets the required field (triggers validation when null).</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public string? RequiredField { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(AuditableWriteCommand operation)
    {
        return Task.CompletedTask;
    }
}

/// <summary>
/// A query operation decorated with <c>[DoNotAudit]</c> that should be excluded from audit recording.
/// </summary>
[DoNotAudit]
public partial class NonAuditableQuery : IQuery<string>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <returns>A non-audited result.</returns>
    public static Task<string> HandleAsync(NonAuditableQuery operation)
    {
        return Task.FromResult("not-audited");
    }
}

/// <summary>
/// A query operation decorated with <c>[DoNotRecordPerformanceMetrics]</c> that should suppress Activity creation.
/// </summary>
[DoNotRecordPerformanceMetrics]
public partial class NoMetricsQuery : IQuery<string>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <returns>A result without tracing overhead.</returns>
    public static Task<string> HandleAsync(NoMetricsQuery operation)
    {
        return Task.FromResult("no-metrics");
    }
}
