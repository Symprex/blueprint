using System.Diagnostics;
using AwesomeAssertions;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205: a retry policy may wait before each rerun, a cooldown per rerun (<c>RetryWithCooldown</c>), optionally
/// jittered (<c>WithJitter</c>), on the host's <see cref="TimeProvider"/>. The wait begins once the failed attempt's scope
/// is disposed; an operation cancelled while it waits is answered with its last failure, and not rerun.
/// </summary>
/// <remarks>
/// <para>
/// Run through the pipeline's own resolution and retry loop, as <see cref="RetryPolicyIntegrationTests"/> explains, with a
/// <see cref="FakeTimeProvider"/> among the host's services. Every attempt here completes synchronously, so a run that is
/// started and not awaited has, by the time it returns, gone as far as its first wait.
/// </para>
/// <para>
/// The clock is advanced from a thread-pool thread (<see cref="AdvanceAsync"/>), where the wait's continuation runs inline
/// inside <see cref="FakeTimeProvider.Advance"/>: once it returns, the rerun it released has run. On the test's own thread
/// the continuation would be queued to xUnit's synchronisation context instead, and a "not yet" assertion would pass
/// however short the wait was.
/// </para>
/// </remarks>
public class RetryPolicyCooldownTests
{
    private const string Flaky = "flaky";

    private readonly FakeTimeProvider _clock = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_rerun_starts_only_once_its_cooldown_has_passed(bool returned)
    {
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2).RetryWithCooldown(Ms(100), Ms(300))));
        var attempts = new Attempts(returned, failures: 2);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(1);
        await this.AdvanceAsync(99);
        attempts.Runs.Should().Be(1, "the first rerun waits 100 ms");
        await this.AdvanceAsync(1);
        attempts.Runs.Should().Be(2);
        await this.AdvanceAsync(299);
        attempts.Runs.Should().Be(2, "the second rerun waits 300 ms");
        await this.AdvanceAsync(1);
        attempts.Runs.Should().Be(3);
        (await run).Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public async Task The_wait_begins_after_the_failed_attempts_scope_is_disposed()
    {
        // Disposing the scope rolls back the attempt's transaction: held through the cooldown, it would keep its locks.
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100))));
        var attempts = new Attempts(returned: false, failures: 1);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(1, "the rerun is waiting for the clock");
        attempts.Scopes[0].Disposed.Should().BeTrue();

        await this.AdvanceAsync(100);
        (await run).Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public async Task A_rerun_past_the_end_of_the_list_waits_the_last_cooldown()
    {
        // The policy reruns once and the operation asks for three: the operation's own Times keep the policy's cooldowns.
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100), Ms(300))));
        var attempts = new Attempts(returned: false, failures: 3);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 3), attempts);

        await this.AdvanceAsync(100);
        attempts.Runs.Should().Be(2);
        await this.AdvanceAsync(300);
        attempts.Runs.Should().Be(3);
        await this.AdvanceAsync(299);
        attempts.Runs.Should().Be(3, "the third rerun waits the last cooldown, 300 ms");
        await this.AdvanceAsync(1);
        attempts.Runs.Should().Be(4);
        (await run).Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public void A_policy_without_a_cooldown_reruns_at_once()
    {
        using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2)));
        var attempts = new Attempts(returned: false, failures: 2);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        run.IsCompletedSuccessfully.Should().BeTrue("nothing waited on the clock, which never moved");
        attempts.Runs.Should().Be(3);
    }

    [Fact]
    public void Db_concurrency_conflict_reruns_at_once()
    {
        // #202's rerun, unchanged: the built-in policy has no cooldown unless an app configures one.
        using var provider = this.BuildProvider(static _ => { });
        var attempts = new Attempts(returned: false, failures: int.MaxValue, static () => RefusedSave());

        var run = RunAsync(provider, new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), attempts);

        run.IsCompletedSuccessfully.Should().BeTrue("nothing waited on the clock, which never moved");
        attempts.Runs.Should().Be(2);
    }

    [Fact]
    public void A_jittered_cooldown_of_zero_reruns_at_once()
    {
        using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(TimeSpan.Zero).WithJitter()));
        var attempts = new Attempts(returned: false, failures: 1);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        run.IsCompletedSuccessfully.Should().BeTrue("nothing waited on the clock, which never moved");
        attempts.Runs.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_during_a_cooldown_the_operation_is_answered_with_its_last_failure_and_not_rerun(bool returned)
    {
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(3).RetryWithCooldown(Ms(100))));
        using var cancellation = new CancellationTokenSource();
        var attempts = new Attempts(returned, failures: int.MaxValue);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts, cancellation.Token);
        await this.AdvanceAsync(100);
        attempts.Runs.Should().Be(2, "the second attempt has failed and its rerun is waiting");

        await cancellation.CancelAsync();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));
        await this.AdvanceAsync(1_000);

        attempts.Runs.Should().Be(2);

        if (returned)
        {
            outcome.Thrown.Should().BeNull();
            outcome.Result.Should().BeSameAs(attempts.Results[1], "the last attempt's failure is answered as it was returned");
        }
        else
        {
            outcome.Thrown.Should().BeSameAs(attempts.Failures[1], "the last attempt's failure is answered as it was thrown");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_once_its_cooldown_is_over_but_before_the_rerun_starts_the_operation_is_answered_with_its_last_failure_and_not_rerun(bool returned)
    {
        // The wait has ended when the cancellation comes, so nothing cancels the wait itself: the operation must look again
        // before it reruns, or the rerun runs with a cancelled token.
        using var cancellation = new CancellationTokenSource();
        await using var provider = this.BuildProvider(
            static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(3).RetryWithCooldown(Ms(100))),
            clock: new CancelledAsTheWaitEnds(cancellation));
        var attempts = new Attempts(returned, failures: int.MaxValue);

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(30));

        attempts.Runs.Should().Be(1);

        if (returned)
        {
            outcome.Thrown.Should().BeNull();
            outcome.Result.Should().BeSameAs(attempts.Results[0], "the failure it waited after is answered as it was returned");
        }
        else
        {
            outcome.Thrown.Should().BeSameAs(attempts.Failures[0], "the failure it waited after is answered as it was thrown");
        }
    }

    [Fact]
    public async Task A_jittered_rerun_starts_by_the_time_its_cooldown_has_passed()
    {
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(1_000)).WithJitter()));
        var attempts = new Attempts(returned: false, failures: 1);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);
        await this.AdvanceAsync(1_000);

        attempts.Runs.Should().Be(2, "full jitter waits a part of the cooldown, never more");
        (await run).Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.25, 250)]
    [InlineData(0.5, 500)]
    public void A_jittered_cooldown_is_the_part_of_it_the_random_draw_gives(double draw, int expectedMilliseconds)
    {
        var policy = this.Resolve(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(1_000)).WithJitter()));

        policy.CooldownBefore(1, new FixedRandom(draw)).Should().Be(Ms(expectedMilliseconds));
    }

    [Fact]
    public async Task Each_rerun_is_logged_and_recorded_with_its_policy_and_cooldown()
    {
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2).RetryWithCooldown(Ms(100), Ms(300))));
        var attempts = new Attempts(returned: false, failures: 2);
        var logger = new CapturingLogger();
        using var activity = new Activity("retry-test").Start();

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts, logger: logger, activity: activity);
        await this.AdvanceAsync(100);
        await this.AdvanceAsync(300);
        await run;

        activity.Events.Select(static e => e.Name).Should().Equal("blueprint.operation.retry", "blueprint.operation.retry");
        activity.Events.Select(static e => e.Tags.ToDictionary(static t => t.Key, static t => t.Value)).Should().BeEquivalentTo(
            [
                new Dictionary<string, object?>
                {
                    ["blueprint.retry.policy"] = Flaky,
                    ["blueprint.operation.rerun"] = 1,
                    ["blueprint.retry.times"] = 2,
                    ["blueprint.retry.cooldown_ms"] = 100d,
                },
                new Dictionary<string, object?>
                {
                    ["blueprint.retry.policy"] = Flaky,
                    ["blueprint.operation.rerun"] = 2,
                    ["blueprint.retry.times"] = 2,
                    ["blueprint.retry.cooldown_ms"] = 300d,
                },
            ],
            static o => o.WithStrictOrdering());

        logger.Entries.Select(static e => e.EventId.Id).Should().Equal(35, 35);
        logger.Entries[0].Message.Should().Contain(Flaky).And.Contain("100 ms").And.Contain("1 of 2");
        logger.Entries[1].Message.Should().Contain(Flaky).And.Contain("300 ms").And.Contain("2 of 2");
    }

    [Fact]
    public async Task A_jittered_reruns_wait_is_logged_and_recorded_as_it_was_waited()
    {
        // What explains the request's latency is the wait itself, not the cooldown it was drawn from.
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100)).WithJitter()));
        var attempts = new Attempts(returned: false, failures: 1);
        var logger = new CapturingLogger();
        using var activity = new Activity("retry-test").Start();

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts, logger: logger, activity: activity);

        var waited = 0;

        while (attempts.Runs < 2 && waited <= 100)
        {
            await this.AdvanceAsync(1);
            waited++;
        }

        await run;

        waited.Should().BeLessThanOrEqualTo(100);
        activity.Events.Should().ContainSingle().Which.Tags.Should().Contain(new KeyValuePair<string, object?>("blueprint.retry.cooldown_ms", (double)waited));
        logger.Entries.Should().ContainSingle().Which.Message.Should().Contain($"{waited} ms");
    }

    [Fact]
    public async Task ConfigureRetryPolicy_replaces_a_policys_cooldowns()
    {
        await using var provider = this.BuildProvider(static b => b
            .AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100)))
            .ConfigureRetryPolicy(Flaky, static p => p.RetryWithCooldown(Ms(500))));
        var attempts = new Attempts(returned: false, failures: 1);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        await this.AdvanceAsync(499);
        attempts.Runs.Should().Be(1);
        await this.AdvanceAsync(1);
        attempts.Runs.Should().Be(2);
        (await run).Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public async Task ConfigureRetryPolicy_gives_db_concurrency_conflict_a_cooldown()
    {
        await using var provider = this.BuildProvider(static b => b.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.RetryWithCooldown(Ms(200))));
        var attempts = new Attempts(returned: false, failures: int.MaxValue, static () => RefusedSave());

        var run = RunAsync(provider, new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), attempts);

        await this.AdvanceAsync(199);
        attempts.Runs.Should().Be(1);
        await this.AdvanceAsync(1);
        attempts.Runs.Should().Be(2);
        (await run).Thrown.Should().BeOfType<ApiException>();
    }

    [Fact]
    public void ConfigureRetryPolicy_without_a_cooldown_removes_the_wait()
    {
        using var provider = this.BuildProvider(static b => b
            .AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100)).WithJitter())
            .ConfigureRetryPolicy(Flaky, static p => p.RetryWithCooldown()));
        var attempts = new Attempts(returned: false, failures: 1);

        var run = RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        run.IsCompletedSuccessfully.Should().BeTrue("nothing waited on the clock, which never moved");
        attempts.Runs.Should().Be(2);
    }

    [Fact]
    public void ConfigureRetryPolicy_keeps_a_policys_jitter_when_it_replaces_its_cooldowns()
    {
        // Dropping it unasked would line the reruns of many requests up again, against a store that is recovering.
        var policy = this.Resolve(static b => b
            .AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(1_000)).WithJitter())
            .ConfigureRetryPolicy(Flaky, static p => p.RetryWithCooldown(Ms(2_000))));

        policy.CooldownBefore(1, new FixedRandom(0.25)).Should().Be(Ms(500));
    }

    [Fact]
    public void ConfigureRetryPolicy_can_jitter_a_policys_own_cooldowns()
    {
        var policy = this.Resolve(static b => b
            .AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(1_000)))
            .ConfigureRetryPolicy(Flaky, static p => p.WithJitter()));

        policy.CooldownBefore(1, new FixedRandom(0.25)).Should().Be(Ms(250));
    }

    [Fact]
    public void ConfigureRetryPolicy_of_times_alone_keeps_the_policys_cooldowns_and_jitter()
    {
        var policy = this.Resolve(static b => b
            .AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(100), Ms(300)).WithJitter())
            .ConfigureRetryPolicy(Flaky, static p => p.Times(3)));

        policy.Times.Should().Be(3);
        policy.CooldownBefore(2, new FixedRandom(0.5)).Should().Be(Ms(150));
    }

    [Fact]
    public void A_registered_policys_cooldowns_are_not_changed_through_the_array_they_were_given()
    {
        var added = new[] { Ms(100) };
        var configured = new[] { Ms(200) };
        using var provider = this.BuildProvider(b => b
            .AddRetryPolicy(Flaky, p => p.On<FlakyException>().RetryWithCooldown(added))
            .AddRetryPolicy("other", static p => p.On<FlakyException>())
            .ConfigureRetryPolicy("other", p => p.RetryWithCooldown(configured)));

        added[0] = Ms(5_000);
        configured[0] = Ms(5_000);

        var policies = PipelineHelpers.ResolveRetryPolicies(provider, nameof(NotRetryingEnsureCommand), [new RetryPolicyUse(Flaky, 0), new RetryPolicyUse("other", 0)]);
        policies[0].CooldownBefore(1, Random.Shared).Should().Be(Ms(100));
        policies[1].CooldownBefore(1, Random.Shared).Should().Be(Ms(200));
    }

    public static TheoryData<TimeSpan> UnwaitableCooldowns()
    {
        return new TheoryData<TimeSpan>
        {
            TimeSpan.FromTicks(-1),
            Timeout.InfiniteTimeSpan,

            // A timer waits at most uint.MaxValue - 1 ms.
            TimeSpan.FromMilliseconds(uint.MaxValue),
            TimeSpan.MaxValue,
        };
    }

    [Theory]
    [MemberData(nameof(UnwaitableCooldowns))]
    public void A_cooldown_no_timer_can_wait_is_refused_where_it_is_set(TimeSpan cooldown)
    {
        // Refused here, at startup, rather than by the timer after an operation's first failure.
        var builder = Builder();

        var add = () => builder.AddRetryPolicy(Flaky, p => p.On<FlakyException>().RetryWithCooldown(Ms(100), cooldown));
        var configure = () => builder.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, p => p.RetryWithCooldown(cooldown));

        add.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("cooldowns");
        configure.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("cooldowns");
    }

    [Fact]
    public void The_longest_cooldown_a_timer_can_wait_is_accepted()
    {
        var add = () => Builder().AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(TimeSpan.Zero, TimeSpan.FromMilliseconds(uint.MaxValue - 1)));

        add.Should().NotThrow();
    }

    [Fact]
    public void A_missing_cooldown_list_is_refused()
    {
        var add = () => Builder().AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(null!));
        var configure = () => Builder().ConfigureRetryPolicy(Flaky, static p => p.RetryWithCooldown(null!));

        add.Should().Throw<ArgumentNullException>().WithParameterName("cooldowns");
        configure.Should().Throw<ArgumentNullException>().WithParameterName("cooldowns");
    }

    [Fact]
    public async Task Without_a_TimeProvider_among_the_hosts_services_the_wait_is_on_the_system_clock()
    {
        await using var provider = this.BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().RetryWithCooldown(Ms(1))), withClock: false);
        var attempts = new Attempts(returned: false, failures: 1);

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts).WaitAsync(TimeSpan.FromSeconds(30));

        attempts.Runs.Should().Be(2);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    private static TimeSpan Ms(int milliseconds)
    {
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static ApiException RefusedSave()
    {
        return new ApiException("Refused", new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")), 409);
    }

    private static BlueprintServiceBuilder Builder()
    {
        BlueprintServiceBuilder? builder = null;
        new ServiceCollection().AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(b => builder = b);

        return builder!;
    }

    /// <summary>
    /// Runs <paramref name="attempts"/> as the retry wrapper of an operation whose <c>[RetryOn]</c> is
    /// <paramref name="use"/>, with the policies resolved as the operation's generated pipeline resolves them.
    /// </summary>
    private static async Task<Outcome> RunAsync(
        ServiceProvider provider,
        RetryPolicyUse use,
        Attempts attempts,
        CancellationToken cancellationToken = default,
        ILogger? logger = null,
        Activity? activity = null)
    {
        var policies = PipelineHelpers.ResolveRetryPolicies(provider, nameof(NotRetryingEnsureCommand), [use]);
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();

        using var hostScope = provider.CreateScope();
        var context = new ApiOperationContext(hostScope.ServiceProvider, app, app.FindOperation(typeof(NotRetryingEnsureCommand)), cancellationToken)
        {
            Activity = activity,
        };

        try
        {
            return new Outcome(await PipelineHelpers.ExecuteRetryingAsync(attempts, context, policies, static (a, c) => a.RunAsync(c), logger ?? NullLogger.Instance), null);
        }
        catch (Exception e)
        {
            return new Outcome(null, e);
        }
    }

    /// <summary>Advances the clock from a thread-pool thread, so what it releases runs before this completes.</summary>
    private Task AdvanceAsync(int milliseconds)
    {
        return Task.Run(() => this._clock.Advance(Ms(milliseconds)));
    }

    private ServiceProvider BuildProvider(Action<BlueprintServiceBuilder> configure, bool withClock = true, TimeProvider? clock = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);
        services.AddScoped<ScopeProbe>();

        if (withClock)
        {
            services.AddSingleton<TimeProvider>(clock ?? this._clock);
        }

        return services.BuildServiceProvider();
    }

    private RetryPolicy Resolve(Action<BlueprintServiceBuilder> configure)
    {
        using var provider = this.BuildProvider(configure);

        return PipelineHelpers.ResolveRetryPolicies(provider, nameof(NotRetryingEnsureCommand), [new RetryPolicyUse(Flaky, 0)])[0];
    }

    private sealed record Outcome(OperationResult? Result, Exception? Thrown);

    /// <summary>
    /// The attempts of one operation: the first <paramref name="failures"/> fail, thrown or returned, with what
    /// <paramref name="failure"/> makes (a <see cref="FlakyException"/> when it is not given), and the rest succeed. Each
    /// records the scoped <see cref="ScopeProbe"/> of the scope it ran in.
    /// </summary>
    private sealed class Attempts(bool returned, int failures, Func<Exception>? failure = null)
    {
        public List<ScopeProbe> Scopes { get; } = [];

        public List<Exception> Failures { get; } = [];

        public List<OperationResult> Results { get; } = [];

        public int Runs => this.Scopes.Count;

        public ValueTask<OperationResult> RunAsync(ApiOperationContext context)
        {
            this.Scopes.Add(context.ServiceProvider.GetRequiredService<ScopeProbe>());

            if (this.Runs > failures)
            {
                return new ValueTask<OperationResult>(NoResultOperationResult.Instance);
            }

            var exception = failure?.Invoke() ?? new FlakyException();
            this.Failures.Add(exception);

            if (!returned)
            {
                return ValueTask.FromException<OperationResult>(exception);
            }

            var result = new UnhandledExceptionResult(exception);
            this.Results.Add(result);

            return new ValueTask<OperationResult>(result);
        }
    }

    /// <summary>A scoped service that knows when its scope is disposed.</summary>
    private sealed class ScopeProbe : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            this.Disposed = true;
        }
    }

    /// <summary>
    /// A clock on which every wait is over as soon as it begins, and which then cancels <paramref name="cancellation"/>,
    /// before what waited can go on: the timer fires inside <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>,
    /// so the delay has completed, not been cancelled, by the time the token is.
    /// </summary>
    private sealed class CancelledAsTheWaitEnds(CancellationTokenSource cancellation) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            cancellation.Cancel();

            return new SpentTimer();
        }

        private sealed class SpentTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return false;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A random source whose every draw is <paramref name="draw"/>.</summary>
    private sealed class FixedRandom(double draw) : Random
    {
        public override double NextDouble()
        {
            return draw;
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<(EventId EventId, string Message)> _entries = [];

        public IReadOnlyList<(EventId EventId, string Message)> Entries
        {
            get
            {
                lock (this._entries)
                {
                    return [.. this._entries];
                }
            }
        }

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
            lock (this._entries)
            {
                this._entries.Add((eventId, formatter(state, exception)));
            }
        }
    }
}
