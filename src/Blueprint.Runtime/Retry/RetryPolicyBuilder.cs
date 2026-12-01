using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Retry;

/// <summary>
/// Describes a retry policy an application registers with <c>AddRetryPolicy(name, p =&gt; …)</c>: which failures it
/// reruns an operation on (<see cref="On{TException}"/>) and how many times (<see cref="Times"/>).
/// </summary>
/// <remarks>
/// <para>
/// The policy is made from the builder once, when it is registered, and is immutable from then on: a builder kept and
/// changed afterwards changes nothing. Only the policy's <see cref="Times"/> can be changed after that, by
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
    /// <c>[RetryOn]</c> asks for its own number: 1 to <see cref="Blueprint.Persistence.RetryOnAttribute.MaxTimes"/>.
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

        return new RetryPolicy(name, this._times, exception => MatchesAnywhere(matchers, exception));
    }

    /// <summary>
    /// Whether any of <paramref name="matchers"/> matches <paramref name="exception"/> or an exception inside it.
    /// </summary>
    /// <remarks>
    /// An exception's inner exceptions are fixed when it is made, so the chain cannot lead back to an exception already
    /// seen, and the walk ends. An <see cref="AggregateException"/>'s <see cref="Exception.InnerException"/> is the first
    /// of its <see cref="AggregateException.InnerExceptions"/>, so only those are walked.
    /// </remarks>
    private static bool MatchesAnywhere(Func<Exception, bool>[] matchers, Exception exception)
    {
        foreach (var matcher in matchers)
        {
            if (matcher(exception))
            {
                return true;
            }
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (MatchesAnywhere(matchers, inner))
                {
                    return true;
                }
            }

            return false;
        }

        return exception.InnerException is { } innerException && MatchesAnywhere(matchers, innerException);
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
