using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Diagnostics;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tasks;
using Blueprint.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #241: an <see cref="IOperationCompletionObserver"/> is told of every outcome of every operation it applies to,
/// once the shell has translated any exception, with the start time read from the host's <see cref="TimeProvider"/>, the
/// elapsed time and the HTTP status the result is written with. An observer never changes the result.
/// </summary>
public class CompletionObserverIntegrationTests
{
    /// <summary>How long the observed operation's handler keeps busy, measured on the monotonic clock.</summary>
    internal static readonly TimeSpan Work = TimeSpan.FromMilliseconds(5);

    // An instant no real clock reads by chance, so a start time equal to it came from the host's TimeProvider
    private static readonly DateTimeOffset Start = new(2026, 3, 14, 9, 26, 53, TimeSpan.Zero);

    public enum ThrowsIn
    {
        AppliesTo,
        OnCompletedSynchronously,
        OnCompletedAsynchronously,
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_applying_observer_is_told_of_a_success_in_turn_with_its_start_elapsed_time_and_HTTP_status(bool yields)
    {
        var log = new CompletionLog();
        await using var provider = BuildProvider(
            services => services.AddSingleton(log),
            static b => b.AddOperationCompletionObserver<FirstObserver>().AddOperationCompletionObserver<SecondObserver>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery { Yield = yields }, inRequest: true);

        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("observed");

        // The first observer waits before it records, so were the two run together the second would record first
        log.Entries.Select(static e => e.Observer).Should().Equal("first", "second");
        log.Entries[1].Completion.Elapsed.Should().Be(log.Entries[0].Completion.Elapsed, "the operation is timed once, before any observer runs");

        foreach (var (_, completion) in log.Entries)
        {
            completion.Context.Should().BeSameAs(context);
            completion.Result.Should().BeSameAs(result);
            completion.StartedAt.Should().Be(Start, "the start is read from the host's clock before the handler moves it on");
            completion.Elapsed.Should().BeGreaterThanOrEqualTo(Work);
            completion.HttpStatusCode.Should().Be(200);
            completion.IsCommitted.Should().BeTrue();
            completion.CommittedResult.Should().BeSameAs(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_applying_observer_is_told_of_a_thrown_exception_as_the_UnhandledExceptionResult_returned(bool yields)
    {
        var log = new CompletionLog();
        await using var provider = BuildProvider(
            services => services.AddSingleton(log),
            static b => b.AddOperationCompletionObserver<FirstObserver>().AddOperationCompletionObserver<SecondObserver>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery { Yield = yields, Fail = true }, inRequest: true);

        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>()
            .Which.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("The operation failed");
        log.Entries.Select(static e => e.Observer).Should().Equal("first", "second");

        foreach (var (_, completion) in log.Entries)
        {
            completion.Result.Should().BeSameAs(result, "observers are told once the shell has translated the exception");
            completion.StartedAt.Should().Be(Start);
            completion.Elapsed.Should().BeGreaterThanOrEqualTo(Work);
            completion.HttpStatusCode.Should().Be(500, "an exception that is not an ApiException is written as a 500");
        }
    }

    [Fact]
    public async Task With_an_app_result_writer_registered_the_HTTP_status_is_unknown_rather_than_the_mapped_one()
    {
        // The status used to be mapped as Blueprint writes it, though an app's IHttpResultWriter may write any result with a
        // status of its own: an exception written as a 400 in a legacy envelope was reported as the 500 Blueprint would write.
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services.AddSingleton<IOperationCompletionObserver>(observer),
            static builder => builder.AddHttpResultWriter<DecliningResultWriter>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery { Fail = true }, inRequest: true);

        await executor.ExecuteAsync(context);

        observer.Completions.Should().ContainSingle().Which.HttpStatusCode.Should().BeNull();
    }

    [Fact]
    public async Task An_exception_thrown_before_a_pipeline_returns_is_observed_as_the_UnhandledExceptionResult_returned()
    {
        // A generated pipeline is async, so its exceptions arrive in the task it returns; a hand-written one can throw first
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services.AddSingleton<IOperationCompletionObserver>(observer));
        var pipeline = new ThrowingBeforeReturningPipeline(new PipelineServices(provider));
        var (_, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: true);

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>()
            .Which.Exception.Message.Should().Be("Thrown before the pipeline returned");
        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.Result.Should().BeSameAs(result);
        completion.StartedAt.Should().Be(Start);
        completion.HttpStatusCode.Should().Be(500);
    }

    [Fact]
    public async Task An_operation_executed_outside_an_HTTP_request_is_observed_with_no_HTTP_status()
    {
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services.AddSingleton<IOperationCompletionObserver>(observer));
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        await executor.ExecuteAsync(context);

        observer.Completions.Should().ContainSingle().Which.HttpStatusCode.Should().BeNull();
    }

    [Fact]
    public async Task An_observer_that_does_not_apply_to_an_operation_is_never_told_of_it_and_each_observer_is_asked_once()
    {
        var elsewhere = new TargetedObserver(appliesTo: typeof(UnobservedCompletionQuery));
        var everywhere = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services
            .AddSingleton<IOperationCompletionObserver>(elsewhere)
            .AddSingleton<IOperationCompletionObserver>(everywhere));

        for (var i = 0; i < 2; i++)
        {
            var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);
            await executor.ExecuteAsync(context);
        }

        elsewhere.Completions.Should().BeEmpty();
        everywhere.Completions.Should().HaveCount(2);
        elsewhere.AskedAbout.Should().Equal([typeof(CompletionObserverQuery)], "an observer decides once per operation, not per execution");
        everywhere.AskedAbout.Should().Equal([typeof(CompletionObserverQuery)]);
    }

    [Theory]
    [InlineData(ThrowsIn.AppliesTo)]
    [InlineData(ThrowsIn.OnCompletedSynchronously)]
    [InlineData(ThrowsIn.OnCompletedAsynchronously)]
    public async Task An_observer_that_throws_leaves_the_result_as_it_was_and_the_next_observer_is_still_told(ThrowsIn throwsIn)
    {
        using var activity = new Activity("completion-observer-failure").Start();
        var throwing = new ThrowingObserver(throwsIn);
        var next = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services
            .AddSingleton<IOperationCompletionObserver>(throwing)
            .AddSingleton<IOperationCompletionObserver>(next));
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: true);
        context.Activity = activity;

        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("observed");
        next.Completions.Should().ContainSingle().Which.Result.Should().BeSameAs(result);
        throwing.Told.Should().Be(throwsIn == ThrowsIn.AppliesTo ? 0 : 1, "an observer whose AppliesTo throws does not apply");

        var failed = activity.Events.Should().ContainSingle(static e => e.Name == "blueprint.observer.failed").Subject;
        var tags = failed.Tags.ToDictionary(static t => t.Key, static t => t.Value);
        tags["blueprint.operation.type"].Should().Be("CompletionObserverQuery");
        tags["blueprint.observer.type"].Should().Be(typeof(ThrowingObserver).FullName);
        tags["exception.type"].Should().Be(typeof(InvalidOperationException).FullName);
        tags["exception.message"].Should().Be("The observer failed");
    }

    [Theory]
    [InlineData(ThrowsIn.AppliesTo)]
    [InlineData(ThrowsIn.OnCompletedSynchronously)]
    [InlineData(ThrowsIn.OnCompletedAsynchronously)]
    public async Task An_observer_that_throws_with_no_activity_to_record_it_on_is_logged_as_a_warning(ThrowsIn throwsIn)
    {
        // A failure used to be recorded only as an activity event, so a host with no listener, or an unsampled trace, lost it
        var logged = new ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)>();
        await using var provider = BuildProvider(services => services
            .AddSingleton<ILoggerProvider>(new RecordingLoggerProvider(logged))
            .AddSingleton<IOperationCompletionObserver>(new ThrowingObserver(throwsIn)));
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        Activity.Current = null;
        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>();
        var warning = logged.Should().ContainSingle(static e => e.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(typeof(ThrowingObserver).FullName).And.Contain("CompletionObserverQuery");
        warning.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("The observer failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_observer_runs_in_the_host_activity_not_the_ended_pipeline_one_whether_the_operation_yields_or_not(bool yields)
    {
        // Without a listener the pipeline starts no activity, and there would be nothing for Activity.Current to be left on
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == BlueprintActivitySource.ActivitySource.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var host = new Activity("host-request").Start();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services.AddSingleton<IOperationCompletionObserver>(observer));
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery { Yield = yields }, inRequest: true);

        await executor.ExecuteAsync(context);

        observer.ActivitiesAtCompletion.Should().ContainSingle().Which.Should().BeSameAs(host);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_observer_is_told_under_the_tenant_the_pipeline_resolved_and_the_caller_keeps_its_own(bool yields)
    {
        // The pipeline sets the tenant in its own execution context, which does not flow back to the shell, whether or not
        // the pipeline completes synchronously
        await using var provider = BuildProvider(
            static _ => { },
            static b => b.AddTenancy<AsyncLocalTenantAccessor, TenantClaimResolver>().AddOperationCompletionObserver<TenantRecordingObserver>());
        var accessor = provider.GetRequiredService<ITenantAccessor>();
        var observer = provider.GetServices<IOperationCompletionObserver>().OfType<TenantRecordingObserver>().Single();
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery { Yield = yields }, inRequest: true);
        context.UserPrincipal = TenantClaimResolver.PrincipalOf("tenant-7");
        accessor.Current = "host-tenant";

        await executor.ExecuteAsync(context);

        observer.Tenants.Should().Equal("tenant-7");
        accessor.Current.Should().Be("host-tenant", "the operation's tenant is the observers', not left to the caller");
    }

    [Fact]
    public async Task An_observer_of_an_execution_that_resolved_no_tenant_is_told_under_the_callers()
    {
        await using var provider = BuildProvider(
            static _ => { },
            static b => b.AddTenancy<AsyncLocalTenantAccessor, TenantClaimResolver>().AddOperationCompletionObserver<TenantRecordingObserver>());
        var accessor = provider.GetRequiredService<ITenantAccessor>();
        var observer = provider.GetServices<IOperationCompletionObserver>().OfType<TenantRecordingObserver>().Single();
        var pipeline = new ThrowingBeforeReturningPipeline(new PipelineServices(provider));
        var (_, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: true);
        context.UserPrincipal = TenantClaimResolver.PrincipalOf("tenant-7");
        accessor.Current = "host-tenant";

        await pipeline.ExecuteAsync(context);

        observer.Tenants.Should().Equal(["host-tenant"], "a pipeline that never resolved a tenant set none to carry to its observers");
        accessor.Current.Should().Be("host-tenant");
    }

    [Fact]
    public async Task A_context_executed_again_that_fails_before_resolving_a_tenant_is_observed_under_the_callers_not_the_last_executions()
    {
        await using var provider = BuildProvider(
            static _ => { },
            static b => b.AddTenancy<AsyncLocalTenantAccessor, TenantClaimResolver>().AddOperationCompletionObserver<TenantRecordingObserver>());
        var accessor = provider.GetRequiredService<ITenantAccessor>();
        var observer = provider.GetServices<IOperationCompletionObserver>().OfType<TenantRecordingObserver>().Single();
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: true);
        context.UserPrincipal = TenantClaimResolver.PrincipalOf("tenant-7");
        accessor.Current = "host-tenant";

        await executor.ExecuteAsync(context);

        // Fails before its tenant resolution, as an authentication or binding failure does
        var result = await new ThrowingBeforeReturningPipeline(new PipelineServices(provider)).ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>();
        observer.Tenants.Should().Equal(["tenant-7", "host-tenant"], "the second execution resolved no tenant of its own to carry");
    }

    [Fact]
    public async Task A_failure_after_the_commit_is_observed_as_committed_with_the_handlers_result_and_audited_as_it()
    {
        // A failure after the save, here the background task flush's, used to leave the change saved and unaudited: the
        // audit sink was told only of the final result, which had failed.
        var log = new AuditLog();
        var saves = new SaveCount();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services
                .AddSingleton(log)
                .AddSingleton(saves)
                .AddScoped<IUnitOfWork, CountingUnitOfWork>()
                .AddScoped<IBackgroundTaskScheduler, FailingScheduler>()
                .AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        var result = await executor.ExecuteAsync(context);

        saves.Saves.Should().Be(1);
        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Message.Should().Be("The flush failed");

        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.Result.Should().BeSameAs(result);
        completion.IsCommitted.Should().BeTrue("the handler's change was saved before the flush failed");
        completion.CommittedResult.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("observed");

        log.Records.Should().Equal([(typeof(CompletionObserverQuery), false)], "what was saved is audited, once");
        log.LastResult.Should().BeSameAs(completion.CommittedResult);
    }

    [Fact]
    public async Task A_failure_after_the_commit_point_of_an_operation_that_saves_nothing_is_observed_as_committed_and_audited()
    {
        // [DoNotSaveChanges] leaves its pipeline no save to mark the commit point after: it is marked straight after the
        // handler, so a later step that fails it still leaves it marked, and audited, though it saved nothing.
        var log = new AuditLog();
        var saves = new SaveCount();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services
                .AddSingleton(log)
                .AddSingleton(saves)
                .AddScoped<IUnitOfWork, CountingUnitOfWork>()
                .AddScoped<IBackgroundTaskScheduler, FailingScheduler>()
                .AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>());
        var (executor, context) = CreateContext(provider, new DoNotSaveChangesCommand(), inRequest: false);

        var result = await executor.ExecuteAsync(context);

        saves.Saves.Should().Be(0, "a [DoNotSaveChanges] operation saves nothing");
        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Message.Should().Be("The flush failed");

        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.IsCommitted.Should().BeTrue("its commit point, straight after its handler, came before the flush");
        completion.CommittedResult!.WasSuccessful.Should().BeTrue();

        log.Records.Should().Equal([(typeof(DoNotSaveChangesCommand), false)], "an execution that reached its commit point is audited, once");
        log.LastResult.Should().BeSameAs(completion.CommittedResult);
    }

    [Fact]
    public async Task A_failure_of_the_save_is_observed_as_not_committed_and_is_not_audited()
    {
        var log = new AuditLog();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services
                .AddSingleton(log)
                .AddScoped<IUnitOfWork, FailingUnitOfWork>()
                .AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Message.Should().Be("The save failed");
        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.IsCommitted.Should().BeFalse();
        completion.CommittedResult.Should().BeNull();
        log.RecordCallCount.Should().Be(0);
    }

    [Fact]
    public async Task A_context_executed_again_that_fails_before_its_commit_is_observed_as_not_committed_and_is_not_audited()
    {
        var log = new AuditLog();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services.AddSingleton(log).AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>());
        var (executor, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        await executor.ExecuteAsync(context);

        // Fails before its handler, as an authentication or binding failure does
        var result = await new ThrowingBeforeReturningPipeline(new PipelineServices(provider)).ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>();
        observer.Completions.Select(static c => c.IsCommitted).Should().Equal([true, false], "the second execution committed nothing of its own");
        log.RecordCallCount.Should().Be(1, "only the first execution committed anything to audit");
    }

    [Fact]
    public async Task A_success_of_a_pipeline_that_marks_no_commit_is_observed_as_not_committed_and_is_still_audited()
    {
        // A hand-written pipeline marks no commit point, so its success is audited as every success was before the mark
        var log = new AuditLog();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services.AddSingleton(log).AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>());
        var (_, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        var result = await new SucceedingWithoutCommitMarkPipeline(new PipelineServices(provider)).ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("hand-written");
        observer.Completions.Should().ContainSingle().Which.IsCommitted.Should().BeFalse();
        log.Records.Should().Equal([(typeof(CompletionObserverQuery), false)]);
        log.LastResult.Should().BeSameAs(result);
    }

    [Fact]
    public async Task A_retried_execution_is_not_observed_as_committed_by_an_attempt_it_reran()
    {
        // An attempt that has saved and published nothing is rerun after its commit point, as when a resource expansion of
        // an operation with no unit of work fails in a way its policy reruns
        var log = new AuditLog();
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(
            services => services.AddSingleton(log).AddSingleton<IOperationCompletionObserver>(observer),
            static b => b.AddAuditSink<TestAuditSink>().AddRetryPolicy("flaky", static p => p.On<TimeoutException>().Times(1)));
        var policies = PipelineHelpers.ResolveRetryPolicies(provider, nameof(CompletionObserverQuery), [new Blueprint.Retry.RetryPolicyUse("flaky", 0)]);
        var pipeline = new CommittingThenRerunPipeline(new PipelineServices(provider), policies);
        var (_, context) = CreateContext(provider, new CompletionObserverQuery(), inRequest: false);

        var result = await pipeline.ExecuteAsync(context);

        pipeline.Attempts.Should().Be(2);
        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Message.Should().Be("The rerun failed before its commit point");
        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.IsCommitted.Should().BeFalse("the attempt that reached its commit point was thrown away");
        log.RecordCallCount.Should().Be(0);
    }

    [Fact]
    public async Task A_nested_execution_is_not_observed_and_the_root_that_executed_it_is()
    {
        // A nested execution used to be observed, as nested, ahead of its root. Nested executions only load a resource
        // event's data for its root, so no observer, the audit sink's included, has anything to do with them.
        var observer = new TargetedObserver(appliesTo: null);
        await using var provider = BuildProvider(services => services.AddSingleton<IOperationCompletionObserver>(observer));
        var (executor, context) = CreateContext(provider, new NestingCompletionObserverQuery(), inRequest: true);

        var result = await executor.ExecuteAsync(context);

        result.Should().BeOfType<OkResult<string>>().Which.Content.Should().Be("nested observed");
        var completion = observer.Completions.Should().ContainSingle().Subject;
        completion.Context.Should().BeSameAs(context);
        completion.Result.Should().BeSameAs(result);
    }

    [Fact]
    public void A_nested_execution_reads_no_clock_and_allocates_what_it_does_with_no_observer_registered()
    {
        var unobservedClock = new CountingTimeProvider();
        var observedClock = new CountingTimeProvider();
        using var unobserved = BuildProvider(static _ => { }, clock: unobservedClock);
        using var observed = BuildProvider(
            static services => services.AddSingleton<IOperationCompletionObserver>(new TargetedObserver(appliesTo: null)),
            clock: observedClock);

        var withNone = MeasureAllocations(unobserved, nested: true);
        var withOneApplying = MeasureAllocations(observed, nested: true);

        withOneApplying.Should().Be(withNone, "a nested execution takes the unobserved fast path, whatever observers apply");
        observedClock.Reads.Should().Be(0, "a nested execution is never timed");
    }

    [Fact]
    public void With_no_observer_applying_a_pipeline_reads_no_clock_and_allocates_what_it_does_with_none_registered()
    {
        var unobservedClock = new CountingTimeProvider();
        var observedElsewhereClock = new CountingTimeProvider();
        using var unobserved = BuildProvider(static _ => { }, clock: unobservedClock);
        using var observedElsewhere = BuildProvider(
            static services => services.AddSingleton<IOperationCompletionObserver>(new TargetedObserver(appliesTo: typeof(CompletionObserverQuery))),
            clock: observedElsewhereClock);

        var withNone = MeasureAllocations(unobserved);
        var withNoneApplying = MeasureAllocations(observedElsewhere);

        withNoneApplying.Should().Be(withNone, "an observer that does not apply adds nothing to the synchronous fast path");
        observedElsewhereClock.Reads.Should().Be(0, "no completion is timed when no observer applies");
    }

    /// <summary>Keeps the calling thread busy for <paramref name="duration"/> by the monotonic clock.</summary>
    /// <param name="duration">How long to keep busy.</param>
    internal static void KeepBusyFor(TimeSpan duration)
    {
        var started = Stopwatch.GetTimestamp();

        while (Stopwatch.GetElapsedTime(started) < duration)
        {
            Thread.SpinWait(100);
        }
    }

    private static long MeasureAllocations(ServiceProvider provider, bool nested = false)
    {
        const int WarmUps = 3;
        const int Measured = 50;

        var executor = provider.GetRequiredService<IntegrationTestBlueprintAppExecutor>();
        var pipeline = executor.GetPipeline(typeof(UnobservedCompletionQuery));
        var contexts = new ApiOperationContext[WarmUps + Measured];

        for (var i = 0; i < contexts.Length; i++)
        {
            var context = CreateContext(provider, new UnobservedCompletionQuery(), inRequest: false).Context;
            contexts[i] = nested ? context.CreateNested(new UnobservedCompletionQuery(), skipAuthorisation: true) : context;
        }

        for (var i = 0; i < WarmUps; i++)
        {
            pipeline.ExecuteAsync(contexts[i]).IsCompletedSuccessfully.Should().BeTrue();
        }

        // Every measured execution completes synchronously, on this thread, and nothing it allocates is counted elsewhere
        var thread = Environment.CurrentManagedThreadId;
        var incomplete = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = WarmUps; i < contexts.Length; i++)
        {
            if (!pipeline.ExecuteAsync(contexts[i]).IsCompletedSuccessfully)
            {
                incomplete++;
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        incomplete.Should().Be(0, "the pipeline completes synchronously");
        Environment.CurrentManagedThreadId.Should().Be(thread);

        return allocated;
    }

    private static ServiceProvider BuildProvider(
        Action<IServiceCollection> configureServices,
        Action<BlueprintServiceBuilder>? configure = null,
        TimeProvider? clock = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(clock ?? new FakeTimeProvider(Start));
        configureServices(services);
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);

        return services.BuildServiceProvider();
    }

    private static (IntegrationTestBlueprintAppExecutor Executor, ApiOperationContext Context) CreateContext(ServiceProvider provider, IOperation operation, bool inRequest)
    {
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(provider.CreateScope().ServiceProvider, app, app.FindOperation(operation.GetType())!, CancellationToken.None)
        {
            Operation = operation,
            SkipAuthorisation = true,
            HttpContext = inRequest ? new DefaultHttpContext() : null,
        };

        return (provider.GetRequiredService<IntegrationTestBlueprintAppExecutor>(), context);
    }

    private sealed class DecliningResultWriter : IHttpResultWriter
    {
        public ValueTask<bool> TryWriteAsync(HttpContext httpContext, ApiOperationContext operationContext, OperationResult result)
        {
            return ValueTask.FromResult(false);
        }
    }

    private sealed class RecordingLoggerProvider(ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> logged) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
        {
            return new RecordingLogger(logged);
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> logged) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            logged.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class CompletionLog
    {
        public List<(string Observer, OperationCompletion Completion)> Entries { get; } = [];
    }

    private sealed class FirstObserver(CompletionLog log) : IOperationCompletionObserver
    {
        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return descriptor.OperationType == typeof(CompletionObserverQuery);
        }

        public async ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            // Waits rather than yields: a yielded continuation can run at once on another of the runner's threads, and
            // record first even were the two observers run together
            await Task.Delay(20);
            log.Entries.Add(("first", completion));
        }
    }

    private sealed class SecondObserver(CompletionLog log) : IOperationCompletionObserver
    {
        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return descriptor.OperationType == typeof(CompletionObserverQuery);
        }

        public ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            log.Entries.Add(("second", completion));
            return default;
        }
    }

    /// <summary>Applies to the operation of type <c>appliesTo</c>, or to every operation when it is <see langword="null"/>.</summary>
    private sealed class TargetedObserver(Type? appliesTo) : IOperationCompletionObserver
    {
        public List<Type> AskedAbout { get; } = [];

        public List<OperationCompletion> Completions { get; } = [];

        public List<Activity?> ActivitiesAtCompletion { get; } = [];

        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            this.AskedAbout.Add(descriptor.OperationType);

            return appliesTo is null || descriptor.OperationType == appliesTo;
        }

        public ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            this.Completions.Add(completion);
            this.ActivitiesAtCompletion.Add(Activity.Current);
            return default;
        }
    }

    private sealed class ThrowingObserver(ThrowsIn throwsIn) : IOperationCompletionObserver
    {
        public int Told { get; private set; }

        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return throwsIn == ThrowsIn.AppliesTo ? throw new InvalidOperationException("The observer failed") : true;
        }

        public ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            this.Told++;

            return throwsIn == ThrowsIn.OnCompletedSynchronously
                ? throw new InvalidOperationException("The observer failed")
                : ThrowAfterYieldingAsync();

            static async ValueTask ThrowAfterYieldingAsync()
            {
                await Task.Yield();
                throw new InvalidOperationException("The observer failed");
            }
        }
    }

    /// <summary>Records the ambient tenant each time it is told of a completion.</summary>
    private sealed class TenantRecordingObserver(ITenantAccessor tenantAccessor) : IOperationCompletionObserver
    {
        public List<string?> Tenants { get; } = [];

        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return true;
        }

        public ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            this.Tenants.Add(tenantAccessor.Current);
            return default;
        }
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private int _reads;

        public int Reads => this._reads;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref this._reads);
            return Start;
        }
    }

    private sealed class ThrowingBeforeReturningPipeline(PipelineServices services)
        : OperationExecutorShell(NullLoggerFactory.Instance, "ThrowingBeforeReturning", services, suppressActivity: true)
    {
        protected override ValueTask<OperationResult> ExecuteCoreAsync(ApiOperationContext context)
        {
            throw new InvalidOperationException("Thrown before the pipeline returned");
        }
    }

    private sealed class SucceedingWithoutCommitMarkPipeline(PipelineServices services)
        : OperationExecutorShell(NullLoggerFactory.Instance, "SucceedingWithoutCommitMark", services, suppressActivity: true)
    {
        protected override ValueTask<OperationResult> ExecuteCoreAsync(ApiOperationContext context)
        {
            return new ValueTask<OperationResult>(new OkResult<string>("hand-written"));
        }
    }

    /// <summary>
    /// A hand-written <c>[RetryOn]</c> pipeline whose first attempt reaches its commit point and then fails in a way its
    /// policy reruns, and whose rerun fails before its own.
    /// </summary>
    private sealed class CommittingThenRerunPipeline(PipelineServices services, Blueprint.Retry.RetryPolicy[] policies)
        : OperationExecutorShell(NullLoggerFactory.Instance, "CommittingThenRerun", services, suppressActivity: true)
    {
        public int Attempts { get; private set; }

        protected override ValueTask<OperationResult> ExecuteCoreAsync(ApiOperationContext context)
        {
            return PipelineHelpers.ExecuteRetryingAsync(this, context, policies, static (pipeline, attempt) => pipeline.AttemptAsync(attempt), this.Logger);
        }

        private ValueTask<OperationResult> AttemptAsync(ApiOperationContext context)
        {
            if (++this.Attempts > 1)
            {
                throw new InvalidOperationException("The rerun failed before its commit point");
            }

            PipelineHelpers.MarkCommitted(context, new OkResult<string>("the first attempt's"));

            throw new TimeoutException("The first attempt failed after its commit point");
        }
    }

    private sealed class SaveCount
    {
        public int Saves { get; set; }
    }

    private sealed class CountingUnitOfWork(SaveCount count) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            count.Saves++;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingUnitOfWork : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromException(new InvalidOperationException("The save failed"));
        }
    }

    private sealed class FailingScheduler : IBackgroundTaskScheduler
    {
        public IScheduledBackgroundTask Enqueue(IBackgroundTask task)
        {
            throw new NotSupportedException();
        }

        public IScheduledBackgroundTask Schedule(IBackgroundTask task, TimeSpan delay)
        {
            throw new NotSupportedException();
        }

        public ValueTask RunNowAsync()
        {
            return ValueTask.FromException(new InvalidOperationException("The flush failed"));
        }
    }
}

public partial class CompletionObserverQuery : IQuery<string>
{
    public bool Yield { get; set; }

    public bool Fail { get; set; }

    public static async Task<string> HandleAsync(CompletionObserverQuery operation, TimeProvider clock)
    {
        // The host's clock moves on while the operation runs, so a start time read once it has finished would show it
        (clock as FakeTimeProvider)?.Advance(TimeSpan.FromHours(1));
        CompletionObserverIntegrationTests.KeepBusyFor(CompletionObserverIntegrationTests.Work);

        if (operation.Yield)
        {
            await Task.Yield();
        }

        return operation.Fail ? throw new InvalidOperationException("The operation failed") : "observed";
    }
}

public partial class NestingCompletionObserverQuery : IQuery<string>
{
    public static async Task<string> HandleAsync(NestingCompletionObserverQuery operation, ApiOperationContext context, BlueprintAppExecutor executor)
    {
        var nested = await executor.ExecuteAsync(context.CreateNested(new CompletionObserverQuery(), skipAuthorisation: true));

        return "nested " + ((OkResult<string>)nested).Content;
    }
}

/// <summary>Resolves a caller's tenant from its <c>tenant</c> claim.</summary>
public sealed class TenantClaimResolver : ITenantResolver
{
    /// <summary>Makes an authenticated caller of <paramref name="tenantId"/>.</summary>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <returns>The caller.</returns>
    public static ClaimsPrincipal PrincipalOf(string tenantId)
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", tenantId)], "test"));
    }

    /// <inheritdoc />
    public string? ResolveTenantId(ClaimsPrincipal principal)
    {
        return principal.FindFirst("tenant")?.Value;
    }
}

[DoNotRecordPerformanceMetrics]
public partial class UnobservedCompletionQuery : IQuery<string>
{
    public static string Handle(UnobservedCompletionQuery operation)
    {
        return "unobserved";
    }
}
