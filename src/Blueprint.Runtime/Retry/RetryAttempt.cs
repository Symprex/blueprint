namespace Blueprint.Retry;

/// <summary>
/// Whether the code running is an attempt of a <c>[RetryOn]</c> operation, which the retry wrapper may throw away and rerun.
/// Set by <see cref="Blueprint.Runtime.Exec.PipelineHelpers.ExecuteRetryingAsync{TPipeline}"/> for the attempts it runs, and
/// flows into them and the nested executions they run, never back to the host.
/// </summary>
/// <remarks>
/// What an attempt does outside its own scope has to wait for the attempt to succeed. The Rebus bus reads this to hold
/// back a deferred or forwarded copy of the message being handled, which goes out in that message's transaction rather than
/// the attempt's, until the attempt's own transaction commits.
/// </remarks>
internal static class RetryAttempt
{
    private static readonly AsyncLocal<bool> _running = new();

    /// <summary>
    /// Gets or sets whether the code running is an attempt of a <c>[RetryOn]</c> operation.
    /// </summary>
    internal static bool IsRunning
    {
        get => _running.Value;
        set => _running.Value = value;
    }
}
