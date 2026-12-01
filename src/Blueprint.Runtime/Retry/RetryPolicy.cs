using Blueprint.Persistence;

namespace Blueprint.Retry;

/// <summary>
/// A named retry policy: which failures rerun an operation whose <c>[RetryOn]</c> names it, and how many times. Blueprint
/// has <see cref="RetryOnAttribute.DbConcurrencyConflict"/> built in; an application registers its own with
/// <c>AddRetryPolicy(name, p =&gt; …)</c> (<see cref="RetryPolicyBuilder"/>). A generated pipeline finds each policy its
/// operation names in the <see cref="IRetryPolicyRegistry"/>, once, when it is made.
/// </summary>
/// <remarks>
/// <para>
/// Immutable, so one instance serves every operation that names it, on every request. An operation that asks for its own
/// number of reruns is given a copy with that number; the registered policy is unchanged.
/// </para>
/// <para>
/// A policy decides which failures are rerun, never whether the operation is safe to run again: marking the operation is
/// that statement. Every attempt runs in a DI scope of its own, as
/// <see cref="Blueprint.Runtime.Exec.PipelineHelpers.ExecuteRetryingAsync{TPipeline}"/> describes.
/// </para>
/// </remarks>
public sealed class RetryPolicy
{
    private readonly Func<Exception, bool> _matches;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicy"/> class.
    /// </summary>
    /// <param name="name">The name an operation's <c>[RetryOn]</c> names the policy by.</param>
    /// <param name="times">How many times an operation is rerun under the policy, after its first attempt.</param>
    /// <param name="matches">Whether a failure is one the policy reruns.</param>
    internal RetryPolicy(string name, int times, Func<Exception, bool> matches)
    {
        this.Name = name;
        this.Times = times;
        this._matches = matches;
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
    /// The policy as an operation that asks for <paramref name="times"/> reruns uses it.
    /// </summary>
    /// <param name="times">
    /// The reruns the operation asks for, 1 to <see cref="RetryOnAttribute.MaxTimes"/>; or 0, which a
    /// <c>[RetryOn]</c> without <c>Times</c> is generated with, for the policy's own.
    /// </param>
    /// <returns>This policy when it already allows that many; otherwise a copy that does.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is outside 0 to 5.</exception>
    internal RetryPolicy WithTimes(int times)
    {
        return times == 0 || times == this.Times ? this : new RetryPolicy(this.Name, CheckTimes(times), this._matches);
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
}
