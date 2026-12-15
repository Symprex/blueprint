using Blueprint.Retry;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Blueprint.Marten;

/// <summary>
/// The retry policies <see cref="MartenServiceCollectionExtensions.AddBlueprintMarten(IServiceCollection)"/> registers, for an operation's
/// <c>[RetryOn]</c> to name.
/// </summary>
public static class MartenRetryPolicies
{
    /// <summary>
    /// The name of the policy that reruns an operation whose database call failed in a way a rerun can get past: the
    /// connection dropped, or the server was shutting down or not yet accepting connections (<see cref="IsTransient"/>).
    /// Twice, after 200 ms and then 1 s, each wait a random part of that, so requests that failed together do not all
    /// return at once.
    /// </summary>
    /// <remarks>
    /// Without Marten, the name is unknown, and a pipeline whose operation names it fails when it is made. As with every
    /// policy, naming it in <c>[RetryOn]</c> is the operation's statement that it is safe to run again.
    /// </remarks>
    public const string TransientDb = "transient-db";

    private static readonly RetryPolicyRegistration _transientDb = new(
        TransientDb,
        static p => p
            .On<NpgsqlException>(IsTransient)
            .UnlessCancelled()
            .Times(2)
            .RetryWithCooldown(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1))
            .WithJitter());

    /// <summary>
    /// Whether <paramref name="exception"/>, the Npgsql exception somewhere inside a failed save or query, is one a rerun
    /// can get past: it says itself that it is transient (<see cref="NpgsqlException.IsTransient"/>), or it is the
    /// server's report of an administrator's shutdown (<c>57P01</c>), a crash shutdown (<c>57P02</c>), not being able to
    /// connect now (<c>57P03</c>) or a protocol violation (<c>08P01</c>).
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns><see langword="true"/> when a rerun may succeed.</returns>
    public static bool IsTransient(NpgsqlException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception.IsTransient
               || exception is PostgresException { SqlState: "57P01" or "57P02" or "57P03" or "08P01" };
    }

    /// <summary>
    /// Registers <see cref="TransientDb"/>, unless it already is.
    /// </summary>
    /// <param name="services">The service collection.</param>
    internal static void AddTransientDb(IServiceCollection services)
    {
        // A host may call both AddBlueprintMarten overloads or either twice, so this registration is added once. Only this
        // instance counts: a transient-db the app registered itself, before or after, is for the registry to refuse.
        if (services.Any(static d => ReferenceEquals(d.ImplementationInstance, _transientDb)))
        {
            return;
        }

        services.Add(ServiceDescriptor.Singleton(_transientDb));
    }
}
