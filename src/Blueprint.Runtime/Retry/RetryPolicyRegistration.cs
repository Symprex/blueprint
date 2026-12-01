namespace Blueprint.Retry;

/// <summary>
/// A named retry policy registered with the application's services, which the <see cref="IRetryPolicyRegistry"/> holds
/// beside Blueprint's built-in ones. <c>AddRetryPolicy</c> registers one; a package that extends Blueprint, which has
/// the service collection but not the app's <c>BlueprintServiceBuilder</c>, registers its own as a singleton:
/// <c>services.AddSingleton(new RetryPolicyRegistration(name, p =&gt; …))</c>.
/// </summary>
/// <remarks>
/// The policy is made here, so a mistake in it is refused where it is registered. A name registered twice, or that of a
/// built-in policy, is refused when the registry is made, which is the first time every registration can be seen
/// together.
/// </remarks>
public sealed class RetryPolicyRegistration
{
    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyRegistration"/> class.
    /// </summary>
    /// <param name="name">The name an operation's <c>[RetryOn]</c> names the policy by, compared ordinally.</param>
    /// <param name="configure">Describes the policy: what it reruns on, how many times, and how long it waits before each rerun.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The policy's Times is outside 1 to 5, or a cooldown no timer can wait.</exception>
    /// <exception cref="InvalidOperationException">The policy reruns on nothing.</exception>
    public RetryPolicyRegistration(string name, Action<RetryPolicyBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new RetryPolicyBuilder();
        configure(builder);

        this.Policy = builder.Build(name);
    }

    /// <summary>
    /// Gets the policy.
    /// </summary>
    public RetryPolicy Policy { get; }
}
