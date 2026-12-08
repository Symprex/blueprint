using AwesomeAssertions;
using Blueprint.Marten;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205: the shape of the <c>transient-db</c> policy <c>AddBlueprintMarten</c> registers, as the registry holds it,
/// and that it matches the exceptions Marten 6.4.2 puts around Npgsql's, with no database. The Postgres proof is
/// <see cref="TransientDbPostgresTests"/>.
/// </summary>
public class TransientDbPolicyTests
{
    [Fact]
    public void The_policy_reruns_twice_after_200_ms_then_1_s_jittered()
    {
        var policy = Resolve();

        policy.Times.Should().Be(2);
        policy.Jittered.Should().BeTrue();

        // A draw of one half of the cooldown shows both the cooldowns and the jitter: without jitter the waits are whole.
        policy.CooldownBefore(1, new FixedRandom(0.5)).Should().Be(TimeSpan.FromMilliseconds(100));
        policy.CooldownBefore(2, new FixedRandom(0.5)).Should().Be(TimeSpan.FromMilliseconds(500));
        policy.CooldownBefore(3, new FixedRandom(0.5)).Should().Be(TimeSpan.FromMilliseconds(500), "a rerun past the list waits the last cooldown");
    }

    [Fact]
    public void The_policy_matches_the_command_exception_Marten_puts_around_a_shutdown()
    {
        var failure = new MartenCommandException(new NpgsqlCommand("select 1"), Postgres("57P01"));

        Resolve().Matches(failure).Should().BeTrue();
    }

    [Fact]
    public void The_policy_matches_the_concurrent_update_exception_Marten_puts_around_a_serialisation_failure()
    {
        var failure = new ConcurrentUpdateException(Postgres("40001"));

        Resolve().Matches(failure).Should().BeTrue();
    }

    [Fact]
    public void The_policy_does_not_match_a_failure_of_the_statement_itself_inside_Marten_s()
    {
        var failure = new MartenCommandException(new NpgsqlCommand("select 1"), Postgres("23505"));

        Resolve().Matches(failure).Should().BeFalse();
    }

    [Fact]
    public void The_policy_does_not_match_a_bare_cancellation()
    {
        Resolve().Matches(new OperationCanceledException()).Should().BeFalse();
    }

    [Fact]
    public void The_policy_does_not_match_a_cancellation_that_wraps_a_transient_failure()
    {
        // The chain walk finds the shutdown inside, but the operation was cancelled: it is not a failure a rerun gets past.
        Resolve().Matches(new OperationCanceledException("cancelled", Postgres("57P01"))).Should().BeFalse();
        Resolve().Matches(new TaskCanceledException("cancelled", new NpgsqlException("lost", new IOException("reset")))).Should().BeFalse();
    }

    [Fact]
    public void The_policy_matches_a_transient_failure_that_wraps_nothing_cancelled()
    {
        Resolve().Matches(new InvalidOperationException("wrapped", Postgres("57P01"))).Should().BeTrue();
    }

    [Fact]
    public void An_app_policy_named_transient_db_conflicts_when_it_is_registered_before_AddBlueprintMarten()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            static b => b.AddRetryPolicy(MartenRetryPolicies.TransientDb, static p => p.On<TimeoutException>()));
        services.AddBlueprintMarten();
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IRetryPolicyRegistry>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"transient-db\"*registered more than once*");
    }

    [Fact]
    public void An_app_policy_named_transient_db_conflicts_when_it_is_registered_after_AddBlueprintMarten()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintMarten();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            static b => b.AddRetryPolicy(MartenRetryPolicies.TransientDb, static p => p.On<TimeoutException>()));
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IRetryPolicyRegistry>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"transient-db\"*registered more than once*");
    }

    private static RetryPolicy Resolve()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(static _ => { });
        services.AddBlueprintMarten();

        using var provider = services.BuildServiceProvider();

        return PipelineHelpers.ResolveRetryPolicies(provider, nameof(NotRetryingEnsureCommand), [new RetryPolicyUse(MartenRetryPolicies.TransientDb, 0)])[0];
    }

    private static PostgresException Postgres(string sqlState)
    {
        return new PostgresException("message", "ERROR", "ERROR", sqlState);
    }

    private sealed class FixedRandom(double draw) : Random
    {
        public override double NextDouble()
        {
            return draw;
        }
    }
}
