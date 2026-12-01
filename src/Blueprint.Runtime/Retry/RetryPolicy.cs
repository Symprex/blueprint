using Blueprint.Persistence;

namespace Blueprint.Retry;

/// <summary>
/// A named retry policy: which failures rerun an operation whose <c>[RetryOn]</c> names it, how many times, and how long
/// to wait before each rerun. Blueprint has <see cref="RetryOnAttribute.DbConcurrencyConflict"/> built in; an application
/// registers its own with <c>AddRetryPolicy(name, p =&gt; …)</c> (<see cref="RetryPolicyBuilder"/>). A generated pipeline
/// finds each policy its operation names in the <see cref="IRetryPolicyRegistry"/>, once, when it is made.
/// </summary>
/// <remarks>
/// <para>
/// Immutable, so one instance serves every operation that names it, on every request. An operation that asks for its own
/// number of reruns is given a copy with that number, and the same cooldowns; the registered policy is unchanged.
/// </para>
/// <para>
/// A policy decides which failures are rerun, never whether the operation is safe to run again: marking the operation is
/// that statement. Every attempt runs in a DI scope of its own, as
/// <see cref="Blueprint.Runtime.Exec.PipelineHelpers.ExecuteRetryingAsync{TPipeline}"/> describes.
/// </para>
/// </remarks>
public sealed class RetryPolicy
{
    /// <summary>
    /// The longest cooldown a policy may have: the longest a timer waits (<see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>),
    /// so that a longer one is refused where it is set rather than by the timer, after an operation's first failure.
    /// </summary>
    private static readonly TimeSpan _maxCooldown = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly Func<Exception, bool> _matches;
    private readonly TimeSpan[] _cooldowns;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicy"/> class.
    /// </summary>
    /// <param name="name">The name an operation's <c>[RetryOn]</c> names the policy by.</param>
    /// <param name="times">How many times an operation is rerun under the policy, after its first attempt.</param>
    /// <param name="matches">Whether a failure is one the policy reruns.</param>
    /// <param name="cooldowns">
    /// The wait before each rerun, in order, already checked (<see cref="CheckCooldowns"/>) and owned by the policy alone;
    /// <see langword="null"/> or empty for none.
    /// </param>
    /// <param name="jittered">Whether each wait is a random part of its cooldown rather than all of it.</param>
    internal RetryPolicy(string name, int times, Func<Exception, bool> matches, TimeSpan[]? cooldowns = null, bool jittered = false)
    {
        this.Name = name;
        this.Times = times;
        this._matches = matches;
        this._cooldowns = cooldowns ?? [];
        this.Jittered = jittered;
    }

    /// <summary>
    /// Gets the name an operation's <c>[RetryOn]</c> names the policy by, compared ordinally.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets how many times an operation is rerun under the policy, after its first attempt, unless the operation asks for
    /// its own number.
    /// </summary>
    public int Times { get; }

    /// <summary>
    /// Gets a value indicating whether each wait is a random part of its cooldown (<see cref="RetryPolicyBuilder.WithJitter"/>).
    /// </summary>
    internal bool Jittered { get; }

    /// <summary>
    /// Whether <paramref name="exception"/>, which an attempt threw or returned in its <see cref="Blueprint.Runtime.Exec.UnhandledExceptionResult"/>,
    /// is a failure the policy reruns.
    /// </summary>
    /// <param name="exception">The attempt's failure.</param>
    /// <returns><see langword="true"/> when the policy reruns it.</returns>
    internal bool Matches(Exception exception)
    {
        return this._matches(exception);
    }

    /// <summary>
    /// How long to wait before rerun <paramref name="rerun"/>: the cooldown at that position in the policy's list, or its
    /// last for a rerun beyond the list; with jitter, a uniformly random part of it, in whole milliseconds.
    /// </summary>
    /// <remarks>
    /// Full jitter spreads out the reruns of requests that failed together, so they do not all meet a recovering store
    /// at the same moment again. Whole milliseconds are what a timer waits, so the wait reported is the wait waited.
    /// </remarks>
    /// <param name="rerun">The rerun about to be made under this policy, from 1.</param>
    /// <param name="random">The source of the jitter, asked for one <see cref="Random.NextDouble"/> when it is used.</param>
    /// <returns>The wait; <see cref="TimeSpan.Zero"/> when the policy has no cooldowns.</returns>
    internal TimeSpan CooldownBefore(int rerun, Random random)
    {
        if (this._cooldowns.Length == 0)
        {
            return TimeSpan.Zero;
        }

        var cooldown = this._cooldowns[Math.Min(rerun, this._cooldowns.Length) - 1];

        return this.Jittered
            ? TimeSpan.FromMilliseconds(Math.Floor(cooldown.TotalMilliseconds * random.NextDouble()))
            : cooldown;
    }

    /// <summary>
    /// The policy as an operation that asks for <paramref name="times"/> reruns uses it.
    /// </summary>
    /// <param name="times">
    /// The reruns the operation asks for, 1 to <see cref="RetryOnAttribute.MaxTimes"/>; or 0, which a
    /// <c>[RetryOn]</c> without <c>Times</c> is generated with, for the policy's own.
    /// </param>
    /// <returns>This policy when it already allows that many; otherwise a copy that does, with the same cooldowns.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is outside 0 to 5.</exception>
    internal RetryPolicy WithTimes(int times)
    {
        return times == 0 || times == this.Times
            ? this
            : new RetryPolicy(this.Name, CheckTimes(times), this._matches, this._cooldowns, this.Jittered);
    }

    /// <summary>
    /// The policy with its cooldowns changed, as <c>ConfigureRetryPolicy</c> changes them.
    /// </summary>
    /// <param name="cooldowns">
    /// The new cooldowns, already checked (<see cref="CheckCooldowns"/>); empty for none; or <see langword="null"/> to keep
    /// the policy's own.
    /// </param>
    /// <param name="jitter">
    /// <see langword="true"/> to jitter the cooldowns. <see langword="false"/> keeps the policy's own choice, so that new
    /// cooldowns for a jittered policy are jittered too.
    /// </param>
    /// <returns>The changed policy.</returns>
    internal RetryPolicy WithCooldowns(TimeSpan[]? cooldowns, bool jitter)
    {
        return new RetryPolicy(this.Name, this.Times, this._matches, cooldowns ?? this._cooldowns, this.Jittered || jitter);
    }

    /// <summary>
    /// Refuses a number of reruns outside 1 to <see cref="RetryOnAttribute.MaxTimes"/>, the range BPP005 holds an
    /// operation's <c>Times</c> to, wherever an application sets one.
    /// </summary>
    /// <param name="times">The reruns asked for.</param>
    /// <returns><paramref name="times"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is outside 1 to 5.</exception>
    internal static int CheckTimes(int times)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(times, RetryOnAttribute.MaxTimes);

        return times;
    }

    /// <summary>
    /// Refuses a cooldown a timer cannot wait, wherever an application sets one, and copies the list, so that the caller's
    /// array, changed afterwards, does not change the policy.
    /// </summary>
    /// <param name="cooldowns">The cooldowns asked for.</param>
    /// <returns>A copy of <paramref name="cooldowns"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cooldowns"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A cooldown is negative (<see cref="Timeout.InfiniteTimeSpan"/> among them), or longer than a timer waits, about 49.7 days.
    /// </exception>
    internal static TimeSpan[] CheckCooldowns(TimeSpan[] cooldowns)
    {
        ArgumentNullException.ThrowIfNull(cooldowns);

        foreach (var cooldown in cooldowns)
        {
            if (cooldown < TimeSpan.Zero || cooldown > _maxCooldown)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cooldowns),
                    cooldown,
                    $"A retry policy's cooldown is waited on a timer, so it must be from zero to {_maxCooldown}.");
            }
        }

        return [.. cooldowns];
    }
}
