using AwesomeAssertions;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205: an app registers named retry policies with <c>AddRetryPolicy</c>, and an operation's <c>[RetryOn]</c>
/// reruns it under them: on the failure a policy matches, anywhere in the exception's inner chain, as many times as the
/// policy says unless the operation says otherwise.
/// </summary>
/// <remarks>
/// <para>
/// An app's policies are run here through the pipeline's own resolution and retry loop
/// (<see cref="PipelineHelpers.ResolveRetryPolicies"/>, <see cref="PipelineHelpers.ExecuteRetryingAsync{TPipeline}"/>),
/// with an attempt that fails as a test says. A generated pipeline is not used for them: every pipeline of this
/// assembly's app is made, and resolves its policies, whenever the app's executor is, so an operation here naming a
/// policy every other test's services lack would fail every executor made in this assembly. The generated wrapper
/// resolves and runs a policy the same whatever its name, as the <c>db-concurrency-conflict</c> cases below, and
/// <see cref="RetryOnIntegrationTests"/>, prove through it.
/// </para>
/// <para>
/// Where it can matter, a case runs with the attempt's failure thrown and with it returned, as an
/// <see cref="UnhandledExceptionResult"/> from a handler that hands on a nested operation's failure.
/// </para>
/// </remarks>
public class RetryPolicyIntegrationTests
{
    private const string Flaky = "flaky";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_app_policy_reruns_a_failure_it_matches_until_an_attempt_succeeds(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2)));
        var attempts = new Attempts(returned, Fails(static () => new FlakyException(), static () => new FlakyException()));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(3);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_the_policys_last_rerun_fails_too_the_failure_goes_through(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2)));
        var attempts = new Attempts(returned, Always(static () => new FlakyException()));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(3);
        outcome.Failure.Should().BeOfType<FlakyException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_the_policy_does_not_match_is_not_rerun(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2)));
        var attempts = new Attempts(returned, Always(static () => new InvalidOperationException("not flaky")));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_operations_own_times_win_over_the_policys(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().Times(2)));
        var attempts = new Attempts(returned, Always(static () => new FlakyException()));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 1), attempts);

        attempts.Runs.Should().Be(2);
        outcome.Failure.Should().BeOfType<FlakyException>();
    }

    [Fact]
    public async Task A_policy_that_does_not_say_how_many_times_reruns_once()
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>()));
        var attempts = new Attempts(returned: false, Always(static () => new FlakyException()));

        await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(2);
    }

    public static TheoryData<string, bool> MatchedFailures()
    {
        var data = new TheoryData<string, bool>();

        foreach (var shape in _failureShapes.Keys)
        {
            data.Add(shape, false);
            data.Add(shape, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MatchedFailures))]
    public async Task The_policys_exception_is_matched_wherever_it_is_in_the_failure(string shape, bool returned)
    {
        // A store wraps its driver's exception, and Blueprint wraps a refused save in an ApiException: what a policy names
        // is rarely what reaches the pipeline.
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>()));
        var attempts = new Attempts(returned, Fails(_failureShapes[shape]));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(2, "the {0} failure contains a FlakyException", shape);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_derived_exception_is_matched_by_its_base(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<IOException>()));
        var attempts = new Attempts(returned, Fails(static () => new InvalidOperationException("wrapped", new FileNotFoundException("gone"))));

        await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_exception_its_when_accepts_is_matched(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>(static e => e.IsTransient).Times(3)));

        // The second failure holds a transient FlakyException inside, after a permanent one at the top: each is asked.
        var attempts = new Attempts(
            returned,
            Fails(
                static () => new FlakyException(isTransient: true),
                static () => new FlakyException(isTransient: false, new FlakyException(isTransient: true)),
                static () => new FlakyException(isTransient: false)));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(3, "the third failure has no transient FlakyException, so it is not rerun");
        outcome.Failure.Should().BeOfType<FlakyException>().Which.IsTransient.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_when_that_throws_matches_nothing_and_the_failure_goes_through(bool returned)
    {
        // A thrown failure is matched inside an exception filter, which takes an exception thrown in it as false. A
        // returned one is taken the same way, rather than be answered with the predicate's exception.
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>(static _ => throw new InvalidOperationException("the predicate's own"))));
        var attempts = new Attempts(returned, Always(static () => new FlakyException()));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<FlakyException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_policy_with_several_exceptions_reruns_any_of_them(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>().On<TimeoutException>().Times(2)));
        var attempts = new Attempts(returned, Fails(static () => new TimeoutException(), static () => new FlakyException()));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts);

        attempts.Runs.Should().Be(3);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_operation_is_not_rerun_whatever_its_policy_matches(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<Exception>().Times(2)));
        using var cancellation = new CancellationTokenSource();
        var attempts = new Attempts(returned, Always(() =>
        {
            cancellation.Cancel();
            return new FlakyException();
        }));

        var outcome = await RunAsync(provider, new RetryPolicyUse(Flaky, 0), attempts, cancellation.Token);

        attempts.Runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<FlakyException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_attempts_unit_of_work_has_saved_is_not_rerun_and_goes_through(bool returned)
    {
        // A generated attempt commits its outbox, audits and flushes its background tasks after the save, and any of them
        // may fail in a way a policy matches. What the save wrote is committed by then: a rerun would write it, and send
        // its messages, again.
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)), withUnitOfWork: true);
        var attempts = new SavingAttempts(returned, Failing.AfterTheSave, Failing.AfterTheSave, Failing.AfterTheSave);

        var outcome = await RunAsync(provider, [new RetryPolicyUse(Flaky, 0)], attempts.RunAsync);

        attempts.Runs.Should().Be(1);
        provider.GetRequiredService<SaveCount>().Saves.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_before_the_attempts_unit_of_work_saves_is_still_rerun(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)), withUnitOfWork: true);
        var attempts = new SavingAttempts(returned, Failing.BeforeTheSave);

        var outcome = await RunAsync(provider, [new RetryPolicyUse(Flaky, 0)], attempts.RunAsync);

        attempts.Runs.Should().Be(2);
        provider.GetRequiredService<SaveCount>().Saves.Should().Be(1, "only the rerun reached its save");
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public async Task A_failure_after_a_nested_operation_has_saved_the_shared_unit_of_work_is_not_rerun()
    {
        // A nested command's pipeline saves the unit of work it shares with its root, which commits the root's writes too.
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)), withUnitOfWork: true);
        var attempts = new SavingAttempts(returned: false, Failing.AfterTheSave, Failing.AfterTheSave, Failing.AfterTheSave) { SavesNested = true };

        var outcome = await RunAsync(provider, [new RetryPolicyUse(Flaky, 0)], attempts.RunAsync);

        attempts.Runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_save_refused_after_a_nested_operation_saved_the_shared_unit_of_work_is_still_rerun()
    {
        // db-concurrency-conflict's refusal is the save's own failure, so it reruns as it always has, though a nested
        // command saved part-way first (ADR 0001: the rerun must tolerate what was saved part-way).
        var saves = new Queue<bool>([true, false, true, true]);
        await using var provider = BuildProvider(static _ => { }, services => services.AddScoped<IUnitOfWork>(_ => new ScriptedUnitOfWork(saves)));
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0)],
            async context =>
            {
                runs++;
                var nested = context.CreateNested(new NotRetryingEnsureCommand(), skipAuthorisation: true);
                await PipelineHelpers.SaveUnitOfWorkAsync(nested.ServiceProvider, nested.OperationCancelled);
                await PipelineHelpers.SaveUnitOfWorkAsync(context.ServiceProvider, context.OperationCancelled);

                return NoResultOperationResult.Instance;
            });

        runs.Should().Be(2);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Fact]
    public async Task A_save_refused_in_a_scope_of_its_own_does_not_reopen_the_rerun_of_an_attempt_that_has_saved()
    {
        // What runs in a scope of its own, an in-process task or another root operation, saves another unit of work: its
        // refusal is not the attempt's, whose own save has committed.
        var saves = new Queue<bool>([true, false]);
        await using var provider = BuildProvider(static _ => { }, services => services.AddScoped<IUnitOfWork>(_ => new ScriptedUnitOfWork(saves)));
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.SaveUnitOfWorkAsync(context.ServiceProvider, context.OperationCancelled);

                await using var own = provider.CreateAsyncScope();
                await PipelineHelpers.SaveUnitOfWorkAsync(own.ServiceProvider, context.OperationCancelled);

                return NoResultOperationResult.Instance;
            });

        runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<ApiException>();
    }

    [Fact]
    public async Task A_save_refused_after_the_attempt_has_published_is_not_rerun()
    {
        // A nested command a resource expander runs saves after the root's outbox commit. Its refusal is the save's own, but
        // a rerun would publish the root's messages again.
        var saves = new Queue<bool>([false, true]);
        await using var provider = BuildProvider(
            static _ => { },
            services =>
            {
                services.AddScoped<IUnitOfWork>(_ => new ScriptedUnitOfWork(saves));
                services.AddSingleton<CommitCount>();
                services.AddScoped<Blueprint.Messaging.IMessageOutbox, CountingOutbox>();
            });
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.CommitMessageOutboxAsync(context.ServiceProvider, context.OperationCancelled);
                await PipelineHelpers.SaveUnitOfWorkAsync(context.ServiceProvider, context.OperationCancelled);

                return NoResultOperationResult.Instance;
            });

        runs.Should().Be(1);
        provider.GetRequiredService<CommitCount>().Commits.Should().Be(1);
        outcome.Failure.Should().BeOfType<ApiException>();
    }

    [Fact]
    public async Task An_outbox_commit_that_fails_after_publishing_is_not_rerun()
    {
        // An outbox may send some messages before its commit fails: a rerun would send them again.
        await using var provider = BuildProvider(
            static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)),
            static services =>
            {
                services.AddSingleton<CommitCount>();
                services.AddScoped<Blueprint.Messaging.IMessageOutbox, FailingAfterPublishingOutbox>();
            });
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(Flaky, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.CommitMessageOutboxAsync(context.ServiceProvider, context.OperationCancelled);

                return NoResultOperationResult.Instance;
            });

        runs.Should().Be(1);
        provider.GetRequiredService<CommitCount>().Commits.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_policy_looks_at_an_exception_an_aggregate_shares_once()
    {
        // An aggregate may hold one exception twice. Twenty levels of one shared pair are 21 distinct exceptions, which a walk
        // that did not remember what it had seen visited 2,097,151 times, running the policy's predicate on each.
        var looks = 0;
        await using var provider = BuildProvider(b => b.AddRetryPolicy(Flaky, p => p.On<Exception>(_ =>
        {
            looks++;
            return false;
        })));

        Exception failure = new InvalidOperationException("the root cause");

        for (var level = 0; level < 20; level++)
        {
            failure = new AggregateException(failure, failure);
        }

        var outcome = await RunAsync(provider, [new RetryPolicyUse(Flaky, 0)], context => throw failure);

        looks.Should().Be(21);
        outcome.Failure.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task A_failure_after_the_attempt_has_written_its_audit_record_is_not_rerun()
    {
        // The audit sink swallows its own failure, but the record it wrote is out of the attempt's hands: a later failure,
        // the task flush's or a resource expansion's, must not rerun the attempt and write it again.
        var sink = new CountingAuditSink();
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)));
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(Flaky, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.ExecuteAuditSinkAsync(sink, context, NoResultOperationResult.Instance, nameof(NotRetryingEnsureCommand));

                throw new TimeoutException("a resource expansion's, after the audit");
            });

        runs.Should().Be(1);
        sink.Records.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_failure_after_the_attempts_rebus_transaction_is_marked_published_is_not_rerun()
    {
        // The generated pipeline marks the attempt as its Rebus transaction completes, which sends what the attempt sent.
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)));
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(Flaky, 0)],
            context =>
            {
                runs++;
                PipelineHelpers.MarkRetryAttemptPublished(context.ServiceProvider);

                throw new TimeoutException("a resource expansion's, after the transaction completed");
            });

        runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task An_unrelated_failure_after_a_handled_save_refusal_is_not_rerun_when_an_earlier_save_committed()
    {
        // The second save's refusal reopens the rerun only for that refusal. Caught by the handler, it must not leave a later
        // failure, which another policy matches, free to rerun and write the first save's changes again.
        var saves = new Queue<bool>([true, false, true, true]);
        await using var provider = BuildProvider(
            static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)),
            services => services.AddScoped<IUnitOfWork>(_ => new ScriptedUnitOfWork(saves)));
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), new RetryPolicyUse(Flaky, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.SaveUnitOfWorkAsync(context.ServiceProvider, context.OperationCancelled);

                try
                {
                    await PipelineHelpers.SaveUnitOfWorkAsync(context.ServiceProvider, context.OperationCancelled);
                }
                catch (ApiException)
                {
                    // Handled: the operation carries on without the second save.
                }

                throw new TimeoutException("the handler's own, after both saves");
            });

        runs.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_attempts_outbox_has_committed_is_not_rerun_though_nothing_was_saved(bool returned)
    {
        // An operation with [DoNotSaveChanges], or with no unit of work, still commits its outbox before it flushes its
        // background tasks. A rerun after that commit would publish what it committed again.
        await using var provider = BuildProvider(
            static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)),
            static services =>
            {
                services.AddSingleton<CommitCount>();
                services.AddScoped<Blueprint.Messaging.IMessageOutbox, CountingOutbox>();
            });
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(Flaky, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.CommitMessageOutboxAsync(context.ServiceProvider, context.OperationCancelled);

                var failure = new TimeoutException("the task flush's own");

                return returned ? new UnhandledExceptionResult(failure) : throw failure;
            });

        runs.Should().Be(1);
        provider.GetRequiredService<CommitCount>().Commits.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_background_task_flush_that_fails_part_way_is_not_rerun_though_nothing_was_saved_or_committed()
    {
        // The flush dispatches its tasks one by one, so one that fails may follow one already queued. With no save and no
        // outbox nothing else marks the attempt, and a rerun would queue that task again.
        await using var provider = BuildProvider(
            static b => b.AddRetryPolicy(Flaky, static p => p.On<TimeoutException>().Times(2)),
            static services =>
            {
                services.AddSingleton<DispatchCount>();
                services.AddScoped<Blueprint.Tasks.IBackgroundTaskScheduler, FailingAfterOneScheduler>();
            });
        var runs = 0;

        var outcome = await RunAsync(
            provider,
            [new RetryPolicyUse(Flaky, 0)],
            async context =>
            {
                runs++;
                await PipelineHelpers.FlushBackgroundTasksAsync(context.ServiceProvider);

                return NoResultOperationResult.Instance;
            });

        runs.Should().Be(1);
        provider.GetRequiredService<DispatchCount>().Dispatched.Should().Be(1);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_of_several_policies_reruns_its_own_failure_and_counts_its_own_reruns(bool returned)
    {
        await using var provider = BuildProvider(static b =>
        {
            b.AddRetryPolicy("flaky-a", static p => p.On<FlakyException>());
            b.AddRetryPolicy("timeouts-b", static p => p.On<TimeoutException>());
        });

        // flaky-a allows 1 rerun and timeouts-b 2: a Flaky, then two Timeouts, are three reruns in all, and the fourth run succeeds.
        var attempts = new Attempts(
            returned,
            Fails(static () => new FlakyException(), static () => new TimeoutException(), static () => new TimeoutException()));

        var outcome = await RunAsync(provider, [new RetryPolicyUse("flaky-a", 1), new RetryPolicyUse("timeouts-b", 2)], attempts);

        attempts.Runs.Should().Be(4);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_policys_reruns_are_not_counted_against_another_policy(bool returned)
    {
        await using var provider = BuildProvider(static b =>
        {
            b.AddRetryPolicy("flaky-a", static p => p.On<FlakyException>());
            b.AddRetryPolicy("timeouts-b", static p => p.On<TimeoutException>());
        });

        // Each allows one rerun: the Flaky uses flaky-a's, the first Timeout timeouts-b's, and the second Timeout goes through.
        var attempts = new Attempts(returned, static run => run == 0 ? new FlakyException() : new TimeoutException());

        var outcome = await RunAsync(provider, [new RetryPolicyUse("flaky-a", 1), new RetryPolicyUse("timeouts-b", 1)], attempts);

        attempts.Runs.Should().Be(3);
        outcome.Failure.Should().BeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_policy_that_is_spent_does_not_borrow_the_reruns_of_another(bool returned)
    {
        await using var provider = BuildProvider(static b =>
        {
            b.AddRetryPolicy("flaky-a", static p => p.On<FlakyException>());
            b.AddRetryPolicy("timeouts-b", static p => p.On<TimeoutException>());
        });
        var attempts = new Attempts(returned, Always(static () => new FlakyException()));

        var outcome = await RunAsync(provider, [new RetryPolicyUse("flaky-a", 1), new RetryPolicyUse("timeouts-b", 3)], attempts);

        attempts.Runs.Should().Be(2);
        outcome.Failure.Should().BeOfType<FlakyException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_two_policies_match_goes_to_the_first_in_source_order(bool returned)
    {
        await using var provider = BuildProvider(static b =>
        {
            b.AddRetryPolicy("any", static p => p.On<Exception>());
            b.AddRetryPolicy("flaky-a", static p => p.On<FlakyException>());
        });

        // "any" is first, so it owns the failure and its single rerun is all there is; "flaky-a" is never asked.
        var attempts = new Attempts(returned, Always(static () => new FlakyException()));

        var outcome = await RunAsync(provider, [new RetryPolicyUse("any", 1), new RetryPolicyUse("flaky-a", 4)], attempts);

        attempts.Runs.Should().Be(2);
        outcome.Failure.Should().BeOfType<FlakyException>();

        // And the other way round, the narrower policy is first and allows the 4 reruns.
        var reversed = new Attempts(returned, Always(static () => new FlakyException()));

        await RunAsync(provider, [new RetryPolicyUse("flaky-a", 4), new RetryPolicyUse("any", 1)], reversed);

        reversed.Runs.Should().Be(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_built_in_policy_and_an_app_policy_each_rerun_their_own_failure(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>()));

        // A refused save, then a flaky failure: each is the first to match its own policy, which allows one rerun.
        var attempts = new Attempts(returned, Fails(static () => RefusedSave(), static () => new FlakyException()));

        var outcome = await RunAsync(provider, [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), new RetryPolicyUse(Flaky, 0)], attempts);

        attempts.Runs.Should().Be(3);
        outcome.Result.Should().BeSameAs(NoResultOperationResult.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_built_in_policys_reruns_are_spent_on_its_own_failures_only(bool returned)
    {
        await using var provider = BuildProvider(static b => b.AddRetryPolicy(Flaky, static p => p.On<FlakyException>()));

        // The built-in's one rerun goes to the first refusal; the second goes through, though the app policy is unspent.
        var attempts = new Attempts(returned, Fails(static () => RefusedSave(), static () => RefusedSave()));

        var outcome = await RunAsync(provider, [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), new RetryPolicyUse(Flaky, 0)], attempts);

        attempts.Runs.Should().Be(2);
        outcome.Failure.Should().BeOfType<ApiException>();
    }

    [Theory]
    [InlineData("unregistered", "unregistered")]
    [InlineData(null, "")]
    public void A_policy_no_one_registered_fails_the_pipeline_with_the_shared_message(string? policy, string written)
    {
        using var provider = BuildProvider(static _ => { });

        var act = () => PipelineHelpers.ResolveRetryPolicies(provider, "EnsureReferenceCommand", [new RetryPolicyUse(policy!, 0)]);

        act.Should().Throw<InvalidOperationException>().Which.Message
            .Should().Contain("is not registered")
            .And.Contain($"[RetryOn(\"{written}\")] on EnsureReferenceCommand")
            .And.Contain("AddRetryPolicy");
    }

    [Fact]
    public async Task Db_concurrency_conflict_still_matches_only_a_refused_save_as_the_pipeline_answers_it()
    {
        // #202's match, unchanged by ConfigureRetryPolicy: the ApiException the save answers a refusal with, not a
        // ConcurrencyConflictException found further in, which a handler's own save let escape.
        await using var provider = BuildProvider(static b => b.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.Times(2)));
        var refused = new Attempts(returned: false, Always(static () => RefusedSave()));
        var wrapped = new Attempts(returned: false, Always(static () => new InvalidOperationException("wrapped", RefusedSave())));
        var bare = new Attempts(returned: false, Always(static () => new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own"))));

        await RunAsync(provider, new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), refused);
        await RunAsync(provider, new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), wrapped);
        await RunAsync(provider, new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 0), bare);

        refused.Runs.Should().Be(3);
        wrapped.Runs.Should().Be(1);
        bare.Runs.Should().Be(1);
    }

    [Fact]
    public async Task An_operation_that_does_not_name_its_times_is_rerun_as_often_as_its_policy_says()
    {
        await using var provider = BuildPipelineProvider(configure: null);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteGeneratedAsync<RetryingDataCommand>(provider);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>();
        log.Entries.Count(static e => e.StartsWith("handler", StringComparison.Ordinal)).Should().Be(2, "db-concurrency-conflict reruns once unless told otherwise");
    }

    [Fact]
    public async Task ConfigureRetryPolicy_changes_how_often_an_operation_that_does_not_name_its_times_is_rerun()
    {
        await using var provider = BuildPipelineProvider(static b => b.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.Times(3)));
        var log = provider.GetRequiredService<RetryLog>();

        await ExecuteGeneratedAsync<RetryingDataCommand>(provider);

        log.Entries.Count(static e => e.StartsWith("handler", StringComparison.Ordinal)).Should().Be(4);
    }

    [Fact]
    public async Task An_operation_that_names_its_times_keeps_them_whatever_its_policy_is_configured_to()
    {
        // RetryingEnsureCommand asks for 2.
        await using var provider = BuildPipelineProvider(static b => b.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.Times(4)));
        var log = provider.GetRequiredService<RetryLog>();

        await ExecuteGeneratedAsync<RetryingEnsureCommand>(provider);

        log.Entries.Count(static e => e.StartsWith("handler", StringComparison.Ordinal)).Should().Be(3);
    }

    private static readonly Dictionary<string, Func<Exception>> _failureShapes = new(StringComparer.Ordinal)
    {
        ["top-level"] = static () => new FlakyException(),
        ["inner"] = static () => new InvalidOperationException("wrapped", new FlakyException()),
        ["deeply inner"] = static () => new InvalidOperationException("outer", new ApplicationException("middle", new FlakyException())),
        ["second of an aggregate"] = static () => new AggregateException(new InvalidOperationException("first"), new FlakyException()),
        ["inside an aggregate inside another"] = static () => new InvalidOperationException("outer", new AggregateException(new IOException("first"), new ApplicationException("second", new FlakyException()))),
    };

    private static Func<int, Exception?> Always(Func<Exception> failure)
    {
        return _ => failure();
    }

    /// <summary>The first attempts fail with these, in order, and the rest succeed.</summary>
    private static Func<int, Exception?> Fails(params Func<Exception>[] failures)
    {
        return run => run < failures.Length ? failures[run]() : null;
    }

    private static ApiException RefusedSave()
    {
        return new ApiException("Refused", new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")), 409);
    }

    private static ServiceProvider BuildProvider(Action<BlueprintServiceBuilder> configure, bool withUnitOfWork = false)
    {
        return BuildProvider(configure, services =>
        {
            if (withUnitOfWork)
            {
                services.AddSingleton<SaveCount>();
                services.AddScoped<IUnitOfWork, CountingUnitOfWork>();
            }
        });
    }

    private static ServiceProvider BuildProvider(Action<BlueprintServiceBuilder> configure, Action<IServiceCollection> register)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);
        register(services);

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Runs <paramref name="attempts"/> as the retry wrapper of an operation whose <c>[RetryOn]</c> is
    /// <paramref name="use"/>, with the policies resolved as the operation's generated pipeline resolves them.
    /// </summary>
    private static Task<(OperationResult? Result, Exception? Failure)> RunAsync(
        ServiceProvider provider,
        RetryPolicyUse use,
        Attempts attempts,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(provider, [use], attempts, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="attempts"/> as the retry wrapper of an operation whose <c>[RetryOn]</c> attributes are
    /// <paramref name="uses"/>, in source order.
    /// </summary>
    private static Task<(OperationResult? Result, Exception? Failure)> RunAsync(
        ServiceProvider provider,
        RetryPolicyUse[] uses,
        Attempts attempts,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(provider, uses, attempts.RunAsync, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="attempt"/> as each attempt of the retry wrapper of an operation whose <c>[RetryOn]</c>
    /// attributes are <paramref name="uses"/>, in source order.
    /// </summary>
    private static async Task<(OperationResult? Result, Exception? Failure)> RunAsync(
        ServiceProvider provider,
        RetryPolicyUse[] uses,
        Func<ApiOperationContext, ValueTask<OperationResult>> attempt,
        CancellationToken cancellationToken = default)
    {
        var policies = PipelineHelpers.ResolveRetryPolicies(provider, nameof(NotRetryingEnsureCommand), uses);
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();

        using var hostScope = provider.CreateScope();
        var context = new ApiOperationContext(hostScope.ServiceProvider, app, app.FindOperation(typeof(NotRetryingEnsureCommand)), cancellationToken);

        try
        {
            var result = await PipelineHelpers.ExecuteRetryingAsync(attempt, context, policies, static (a, c) => a(c), NullLogger.Instance);

            return result is UnhandledExceptionResult { Exception: var returned } ? (null, returned) : (result, null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    private static ServiceProvider BuildPipelineProvider(Action<BlueprintServiceBuilder>? configure)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);

        services.AddSingleton(new RetryLog());
        services.AddScoped<RetryProbe>();
        services.AddScoped<IUnitOfWork, RefusingUnitOfWork>();

        return services.BuildServiceProvider();
    }

    private static async Task<OperationResult> ExecuteGeneratedAsync<T>(ServiceProvider provider)
    {
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var executor = provider.GetRequiredService<IntegrationTestBlueprintAppExecutor>();

        using var hostScope = provider.CreateScope();
        var context = new ApiOperationContext(hostScope.ServiceProvider, app, app.FindOperation(typeof(T)), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        return await executor.GetPipeline(typeof(T)).ExecuteAsync(context);
    }

    /// <summary>
    /// The attempts of one operation: each fails, thrown or returned, with what <paramref name="failureOnRun"/> gives for
    /// its run (from zero), or succeeds when it gives nothing.
    /// </summary>
    private sealed class Attempts(bool returned, Func<int, Exception?> failureOnRun)
    {
        public int Runs { get; private set; }

        public ValueTask<OperationResult> RunAsync(ApiOperationContext context)
        {
            var failure = failureOnRun(this.Runs++);

            if (failure is null)
            {
                return new ValueTask<OperationResult>(NoResultOperationResult.Instance);
            }

            return returned
                ? new ValueTask<OperationResult>(new UnhandledExceptionResult(failure))
                : ValueTask.FromException<OperationResult>(failure);
        }
    }

    /// <summary>Where a <see cref="SavingAttempts"/> run fails, if it does.</summary>
    private enum Failing
    {
        No,
        BeforeTheSave,
        AfterTheSave,
    }

    /// <summary>
    /// The attempts of an operation that saves its unit of work through the pipeline's own save
    /// (<see cref="PipelineHelpers.SaveUnitOfWorkAsync(IServiceProvider, CancellationToken)"/>), as a generated attempt does
    /// before it commits its outbox, audits and flushes its background tasks. Each run fails with a
    /// <see cref="TimeoutException"/>, thrown or returned, where <paramref name="failing"/> says for it, in order; the rest
    /// save and succeed.
    /// </summary>
    private sealed class SavingAttempts(bool returned, params Failing[] failing)
    {
        public int Runs { get; private set; }

        /// <summary>Gets a value indicating whether the save is made by a nested operation, of the unit of work it shares.</summary>
        public bool SavesNested { get; init; }

        public async ValueTask<OperationResult> RunAsync(ApiOperationContext context)
        {
            var failingAt = this.Runs < failing.Length ? failing[this.Runs] : Failing.No;
            this.Runs++;

            if (failingAt == Failing.BeforeTheSave)
            {
                return this.Fail();
            }

            var saving = this.SavesNested ? context.CreateNested(new NotRetryingEnsureCommand(), skipAuthorisation: true) : context;
            await PipelineHelpers.SaveUnitOfWorkAsync(saving.ServiceProvider, saving.OperationCancelled);

            return failingAt == Failing.AfterTheSave ? this.Fail() : NoResultOperationResult.Instance;
        }

        private OperationResult Fail()
        {
            var failure = new TimeoutException("the outbox commit timed out");

            return returned ? new UnhandledExceptionResult(failure) : throw failure;
        }
    }

    /// <summary>How many times a <see cref="CountingUnitOfWork"/> has saved, in every scope.</summary>
    private sealed class SaveCount
    {
        public int Saves { get; set; }
    }

    private sealed class CommitCount
    {
        public int Commits { get; set; }
    }

    /// <summary>Records, counting each record.</summary>
    private sealed class CountingAuditSink : Blueprint.Auditing.IAuditSink
    {
        public int Records { get; private set; }

        public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
        {
            this.Records++;

            return Task.CompletedTask;
        }
    }

    /// <summary>Publishes, counting each commit, then times out.</summary>
    private sealed class FailingAfterPublishingOutbox(CommitCount count) : Blueprint.Messaging.IMessageOutbox
    {
        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            count.Commits++;

            throw new TimeoutException("the outbox's, after it published");
        }
    }

    private sealed class DispatchCount
    {
        public int Dispatched { get; set; }
    }

    /// <summary>Flushes as a scheduler of two tasks whose first is queued and whose second times out.</summary>
    private sealed class FailingAfterOneScheduler(DispatchCount count) : Blueprint.Tasks.IBackgroundTaskScheduler
    {
        public Blueprint.Tasks.IScheduledBackgroundTask Enqueue(Blueprint.Tasks.IBackgroundTask task)
        {
            throw new NotSupportedException();
        }

        public Blueprint.Tasks.IScheduledBackgroundTask Schedule(Blueprint.Tasks.IBackgroundTask task, TimeSpan delay)
        {
            throw new NotSupportedException();
        }

        public async ValueTask RunNowAsync()
        {
            await Task.Yield();
            count.Dispatched++;

            throw new TimeoutException("the second task's");
        }
    }

    /// <summary>Commits, counting each commit.</summary>
    private sealed class CountingOutbox(CommitCount count) : Blueprint.Messaging.IMessageOutbox
    {
        public Task CommitAsync(CancellationToken cancellationToken)
        {
            count.Commits++;

            return Task.CompletedTask;
        }
    }

    /// <summary>Saves, counting each save.</summary>
    private sealed class CountingUnitOfWork(SaveCount count) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            count.Saves++;

            return Task.CompletedTask;
        }
    }

    /// <summary>Saves or refuses each save, in every scope, as <paramref name="saves"/> says in turn.</summary>
    private sealed class ScriptedUnitOfWork(Queue<bool> saves) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return saves.Dequeue()
                ? Task.CompletedTask
                : Task.FromException(new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")));
        }
    }

    /// <summary>Refuses every save, as a store does when another request always writes first.</summary>
    private sealed class RefusingUnitOfWork(RetryProbe probe) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            probe.Add("save refused");

            return Task.FromException(new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")));
        }
    }
}

/// <summary>A failure an app's retry policy reruns, when it is transient.</summary>
public sealed class FlakyException(bool isTransient = true, Exception? inner = null) : Exception("flaky", inner)
{
    /// <summary>Gets a value indicating whether the failure is transient.</summary>
    public bool IsTransient { get; } = isTransient;
}
