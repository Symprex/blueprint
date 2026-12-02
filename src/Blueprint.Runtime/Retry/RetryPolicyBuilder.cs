using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Retry;

/// <summary>
/// Describes a retry policy an application registers with <c>AddRetryPolicy(name, p =&gt; …)</c>: which failures it
/// reruns an operation on (<see cref="On{TException}"/>), how many times (<see cref="Times"/>), and how long it waits
/// before each rerun (<see cref="RetryWithCooldown"/>, <see cref="WithJitter"/>).
/// </summary>
/// <remarks>
/// <para>
/// The policy is made from the builder once, when it is registered, and is immutable from then on: a builder kept and
/// changed afterwards changes nothing. Only the policy's <see cref="Times"/> and cooldowns can be changed after that, by
/// <c>ConfigureRetryPolicy</c>, never what it matches.
/// </para>
/// <para>
/// A policy decides which failures are rerun, never whether the operation is safe to run again: an operation's
/// <c>[RetryOn]</c> is that statement.
/// </para>
/// </remarks>
public sealed class RetryPolicyBuilder
{
    private readonly List<Func<Exception, bool>> _matchers = [];
    private int _times = 1;
    private TimeSpan[] _cooldowns = [];
    private bool _jitter;
    private bool _unlessCancelled;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyBuilder"/> class, for <see cref="RetryPolicyRegistration"/>
    /// to hand to the application's delegate.
    /// </summary>
    internal RetryPolicyBuilder()
    {
    }

    /// <summary>
    /// Reruns the operation when an attempt fails with a <typeparamref name="TException"/>, or one derived from it, that
    /// <paramref name="when"/> accepts, whether it is the exception the attempt fails with or one inside it. Each call
    /// adds to the failures the policy reruns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The exception is looked for where a store or Blueprint puts the one it wraps: the failure itself, its
    /// <see cref="Exception.InnerException"/> and that one's, and each of an <see cref="AggregateException"/>'s inner
    /// exceptions, however deep. A refused save, for one, reaches the pipeline as an <c>ApiException</c> around the
    /// store's exception, and a driver's exception inside the store's own.
    /// </para>
    /// <para>
    /// A <paramref name="when"/> that throws is taken as not accepting the exception, so the failure goes through: a thrown
    /// failure is matched inside an exception filter, which takes an exception thrown there as false, and a returned one
    /// is taken the same way.
    /// </para>
    /// </remarks>
    /// <typeparam name="TException">The exception the policy reruns on.</typeparam>
    /// <param name="when">Whether a given exception is one to rerun on; <see langword="null"/> accepts every one.</param>
    /// <returns>This builder.</returns>
    public RetryPolicyBuilder On<TException>(Func<TException, bool>? when = null)
        where TException : Exception
    {
        this._matchers.Add(when is null
            ? static exception => exception is TException
            : exception => exception is TException match && Accepts(when, match));

        return this;
    }

    /// <summary>
    /// Sets how many times the policy reruns an operation, after its first attempt, unless the operation's
    /// <c>[RetryOn]</c> asks for its own number: 1 to <see cref="Blueprint.Retry.RetryOnAttribute.MaxTimes"/>.
    /// Once, if never set.
    /// </summary>
    /// <param name="times">How many reruns.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="times"/> is outside 1 to 5.</exception>
    public RetryPolicyBuilder Times(int times)
    {
        this._times = RetryPolicy.CheckTimes(times);

        return this;
    }

    /// <summary>
    /// Waits before each rerun: the first cooldown before the first rerun, the second before the second, and the last
    /// before any rerun beyond the list, as when an operation asks for more reruns than it has cooldowns:
    /// <c>RetryWithCooldown(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1))</c>. Without cooldowns, or until this
    /// is called, an operation is rerun at once. A later call replaces the list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The wait begins once the failed attempt's DI scope is disposed, so its transaction is rolled back, not held open with
    /// its locks while the operation waits. It is on the host's <see cref="TimeProvider"/>, or the system clock when the
    /// host's services have none. An operation cancelled while it waits is not rerun: it is answered with the failure it
    /// waited after.
    /// </para>
    /// <para>
    /// There is no budget across the waits: an operation answering a request keeps the caller waiting for the sum of its
    /// cooldowns as well as its attempts, so keep them short where a caller is waiting.
    /// </para>
    /// </remarks>
    /// <param name="cooldowns">The wait before each rerun, in order; each from zero to about 49.7 days, the longest a timer waits.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cooldowns"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A cooldown is negative, or longer than a timer waits.</exception>
    public RetryPolicyBuilder RetryWithCooldown(params TimeSpan[] cooldowns)
    {
        this._cooldowns = RetryPolicy.CheckCooldowns(cooldowns);

        return this;
    }

    /// <summary>
    /// Waits a random part of each cooldown rather than all of it: full jitter, a delay drawn uniformly from zero to the
    /// cooldown, afresh for every rerun. Requests that failed together, as when a store restarts, are then not all rerun
    /// against it at the same moment again. A cooldown of zero stays zero.
    /// </summary>
    /// <returns>This builder.</returns>
    public RetryPolicyBuilder WithJitter()
    {
        this._jitter = true;

        return this;
    }

    /// <summary>
    /// Makes the policy match no failure that is itself an <see cref="OperationCanceledException"/>, whatever it wraps: the
    /// exceptions inside a cancellation are not looked at. For a package whose policy names a driver's exception that a
    /// cancelled call may be wrapped around, which a rerun cannot get past.
    /// </summary>
    /// <returns>This builder.</returns>
    internal RetryPolicyBuilder UnlessCancelled()
    {
        this._unlessCancelled = true;

        return this;
    }

    /// <summary>
    /// Makes the policy the builder describes.
    /// </summary>
    /// <param name="name">The policy's name.</param>
    /// <returns>The policy, which shares nothing the builder can still change.</returns>
    /// <exception cref="InvalidOperationException"><see cref="On{TException}"/> was never called.</exception>
    internal RetryPolicy Build(string name)
    {
        if (this._matchers.Count == 0)
        {
            throw new InvalidOperationException(
                $"The retry policy \"{name}\" reruns on nothing: name the exceptions it reruns an operation on with On<TException>().");
        }

        var matchers = this._matchers.ToArray();

        // The cooldowns are the builder's own copy, which a later RetryWithCooldown replaces rather than changes.
        var unlessCancelled = this._unlessCancelled;

        return new RetryPolicy(
            name,
            this._times,
            exception => !(unlessCancelled && exception is OperationCanceledException) && MatchesAnywhere(matchers, exception),
            this._cooldowns,
            this._jitter);
    }

    /// <summary>
    /// Whether any of <paramref name="matchers"/> matches <paramref name="exception"/> or an exception inside it.
    /// </summary>
    /// <remarks>
    /// An exception's inner exceptions are fixed when it is made, so the chain cannot lead back to an exception already
    /// seen, and the walk ends. An <see cref="AggregateException"/>'s <see cref="Exception.InnerException"/> is the first
    /// of its <see cref="AggregateException.InnerExceptions"/>, so only those are walked. An aggregate may hold one exception
    /// more than once, at any depth, so each is looked at once: walked blindly, a few shared levels multiply the work.
    /// </remarks>
    private static bool MatchesAnywhere(Func<Exception, bool>[] matchers, Exception exception)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(exception);

        while (pending.TryPop(out var candidate))
        {
            if (!seen.Add(candidate))
            {
                continue;
            }

            foreach (var matcher in matchers)
            {
                if (matcher(candidate))
                {
                    return true;
                }
            }

            if (candidate is AggregateException aggregate)
            {
                // Pushed last first, so the first inner exception is looked at first, as it was.
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    pending.Push(aggregate.InnerExceptions[i]);
                }
            }
            else if (candidate.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }

        return false;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "An application's predicate may throw anything; whatever it throws, the failure is not rerun.")]
    private static bool Accepts<TException>(Func<TException, bool> when, TException exception)
        where TException : Exception
    {
        try
        {
            return when(exception);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
