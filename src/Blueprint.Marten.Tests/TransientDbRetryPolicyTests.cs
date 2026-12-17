using System.Net.Sockets;
using AwesomeAssertions;
using Blueprint.Retry;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #205: the <c>transient-db</c> retry policy <see cref="MartenServiceCollectionExtensions.AddBlueprintMarten(IServiceCollection)"/>
/// registers, and the failures <see cref="MartenRetryPolicies.IsTransient"/> accepts.
/// </summary>
/// <remarks>
/// The Postgres proof, a real unit of work rerun after a real 40001 and 57P01, is in the source generator integration
/// tests' <c>TransientDbPostgresTests</c>.
/// </remarks>
public class TransientDbRetryPolicyTests
{
    public static TheoryData<Exception, bool> Failures()
    {
        return new TheoryData<Exception, bool>
        {
            // NpgsqlException { IsTransient: true }: the connection dropped under the command.
            { new NpgsqlException("connection lost", new IOException("reset")), true },
            { new NpgsqlException("connection lost", new SocketException()), true },
            { new NpgsqlException("timed out", new TimeoutException()), true },

            // The server's own shutdown and start-up states.
            { Postgres("57P01"), true },
            { Postgres("57P02"), true },
            { Postgres("57P03"), true },
            { Postgres("08P01"), true },

            // Serialisation failure and deadlock: Npgsql reports both as transient, so a bare one is matched too.
            { Postgres("40001"), true },
            { Postgres("40P01"), true },

            // A failure of the statement itself, which a rerun would only repeat.
            { Postgres("23505"), false },
            { Postgres("42P01"), false },
            { Postgres("42601"), false },
            { Postgres("22003"), false },
            { new NpgsqlException("no cause"), false },
            { new NpgsqlException("cancelled", new OperationCanceledException()), false },
        };
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void IsTransient_accepts_only_failures_a_rerun_can_get_past(Exception failure, bool expected)
    {
        MartenRetryPolicies.IsTransient((NpgsqlException)failure).Should().Be(expected);
    }

    [Fact]
    public void AddBlueprintMarten_registers_transient_db_once_however_often_it_is_called()
    {
        var services = new ServiceCollection();

        services.AddBlueprintMarten();
        services.AddBlueprintMarten();
        services.AddBlueprintMartenWithTenancy();

        var policies = RegisteredPolicies(services);

        policies.Should().ContainSingle().Which.Name.Should().Be("transient-db");
        policies[0].Times.Should().Be(2);
    }

    [Fact]
    public void The_policy_is_named_by_the_constant()
    {
        MartenRetryPolicies.TransientDb.Should().Be("transient-db");
    }

    private static List<RetryPolicy> RegisteredPolicies(IServiceCollection services)
    {
        return services
            .Where(static d => d.ServiceType == typeof(RetryPolicyRegistration))
            .Select(static d => ((RetryPolicyRegistration)d.ImplementationInstance!).Policy)
            .ToList();
    }

    private static PostgresException Postgres(string sqlState)
    {
        return new PostgresException("message", "ERROR", "ERROR", sqlState);
    }
}
