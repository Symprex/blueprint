namespace Blueprint.Retry;

/// <summary>
/// What <c>ConfigureRetryPolicy(name, p =&gt; …)</c> may change about a registered retry policy, Blueprint's built-in ones
/// included: how many times it reruns an operation, and how long it waits before each rerun. Never what it reruns on,
/// which has no method here, so that <c>db-concurrency-conflict</c> keeps the one match every operation naming it relies on.
/// </summary>
/// <remarks>
/// Each method changes only what it names, and the policy keeps the rest of its own.
/// </remarks>
public sealed class RetryPolicyOverrides
{
    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyOverrides"/> class, for <c>ConfigureRetryPolicy</c> to
    /// hand to the application's delegate.
    /// </summary>
    internal RetryPolicyOverrides()
    {
    }

    /// <summary>
    /// Gets the reruns <see cref="Times"/> set, or <see langword="null"/> to keep the policy's.
    /// </summary>
    internal int? NewTimes { get; private set; }

    /// <summary>
    /// Gets the cooldowns <see cref="RetryWithCooldown"/> set, a copy of the application's; or <see langword="null"/> to
    /// keep the policy's.
    /// </summary>
    internal TimeSpan[]? NewCooldowns { get; private set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="WithJitter"/> was called.
    /// </summary>
    internal bool NewJitter { get; private set; }

    /// <summary>
    /// Sets how many times the policy reruns an operation, after its first attempt, unless the operation's
    /// <c>[RetryOn]</c> asks for its own number: 1 to <see cref="Blueprint.Persistence.RetryOnAttribute.MaxTimes"/>.
    /// </summary>
    /// <param name="times">How many reruns.</param>
    /// <returns>These overrides.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is outside 1 to 5.</exception>
    public RetryPolicyOverrides Times(int times)
    {
        this.NewTimes = RetryPolicy.CheckTimes(times);

        return this;
    }

    /// <summary>
    /// Replaces the policy's cooldowns, as <see cref="RetryPolicyBuilder.RetryWithCooldown"/> describes them; with none,
    /// the policy reruns at once. A policy that jitters its cooldowns jitters these too.
    /// </summary>
    /// <param name="cooldowns">The wait before each rerun, in order; each from zero to about 49.7 days, the longest a timer waits.</param>
    /// <returns>These overrides.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cooldowns"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A cooldown is negative, or longer than a timer waits.</exception>
    public RetryPolicyOverrides RetryWithCooldown(params TimeSpan[] cooldowns)
    {
        this.NewCooldowns = RetryPolicy.CheckCooldowns(cooldowns);

        return this;
    }

    /// <summary>
    /// Jitters the policy's cooldowns, as <see cref="RetryPolicyBuilder.WithJitter"/> describes.
    /// </summary>
    /// <returns>These overrides.</returns>
    public RetryPolicyOverrides WithJitter()
    {
        this.NewJitter = true;

        return this;
    }
}
