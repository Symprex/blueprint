namespace Blueprint.Retry;

/// <summary>
/// A change <c>ConfigureRetryPolicy</c> registers to a retry policy registered by name, which the
/// <see cref="RetryPolicyRegistry"/> applies once every policy is registered, so it may be called before or after the
/// policy's own registration.
/// </summary>
internal sealed class RetryPolicyChange
{
    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyChange"/> class, taking what <paramref name="configure"/>
    /// sets now, so neither it nor the overrides it was handed can change the policy later.
    /// </summary>
    /// <param name="name">The policy's name.</param>
    /// <param name="configure">Sets what to change.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The Times set is outside 1 to 5.</exception>
    public RetryPolicyChange(string name, Action<RetryPolicyOverrides> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var overrides = new RetryPolicyOverrides();
        configure(overrides);

        this.Name = name;
        this.Times = overrides.NewTimes;
    }

    /// <summary>
    /// Gets the name of the policy to change.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the policy's new Times, or <see langword="null"/> to keep its own.
    /// </summary>
    public int? Times { get; }

    /// <summary>
    /// The policy with this change made.
    /// </summary>
    /// <param name="policy">The registered policy, or another change's result.</param>
    /// <returns>The changed policy.</returns>
    public RetryPolicy ApplyTo(RetryPolicy policy)
    {
        return this.Times is { } times ? policy.WithTimes(times) : policy;
    }
}
