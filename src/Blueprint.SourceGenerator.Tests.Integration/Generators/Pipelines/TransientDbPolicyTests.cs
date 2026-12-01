using Blueprint.Marten;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;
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
