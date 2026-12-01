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
    /// <exception cref="ArgumentOutOfRangeException">The Times set is outside 1 to 5, or a cooldown no timer can wait.</exception>
    /// <exception cref="ArgumentNullException">The cooldowns set are <see langword="null"/>.</exception>
    public RetryPolicyChange(string name, Action<RetryPolicyOverrides> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var overrides = new RetryPolicyOverrides();
        configure(overrides);

        this.Name = name;
        this.Times = overrides.NewTimes;
        this.Cooldowns = overrides.NewCooldowns;
        this.Jitter = overrides.NewJitter;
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
    /// Gets the policy's new cooldowns, or <see langword="null"/> to keep its own. The array is the change's own copy,
    /// never written to, so a later <c>RetryWithCooldown</c> on the overrides it came from does not reach it.
    /// </summary>
    public TimeSpan[]? Cooldowns { get; }

    /// <summary>
    /// Gets a value indicating whether the change jitters the policy's cooldowns; <see langword="false"/> keeps its own choice.
    /// </summary>
    public bool Jitter { get; }

    /// <summary>
    /// The policy with this change made.
    /// </summary>
    /// <param name="policy">The registered policy, or another change's result.</param>
    /// <returns>The changed policy.</returns>
    public RetryPolicy ApplyTo(RetryPolicy policy)
    {
        var changed = this.Times is { } times ? policy.WithTimes(times) : policy;

        return this.Cooldowns is null && !this.Jitter ? changed : changed.WithCooldowns(this.Cooldowns, this.Jitter);
    }
}
