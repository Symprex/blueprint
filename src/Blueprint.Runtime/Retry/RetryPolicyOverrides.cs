namespace Blueprint.Retry;

/// <summary>
/// What <c>ConfigureRetryPolicy(name, p =&gt; …)</c> may change about a registered retry policy, Blueprint's built-in ones
/// included: how many times it reruns an operation. Never what it reruns on, which has no method here, so that
/// <c>db-concurrency-conflict</c> keeps the one match every operation naming it relies on.
/// </summary>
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
}
