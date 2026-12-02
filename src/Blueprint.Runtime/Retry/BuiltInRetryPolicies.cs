using Blueprint.Persistence;

namespace Blueprint.Retry;

/// <summary>
/// The retry policies Blueprint knows without being told, which every <see cref="RetryPolicyRegistry"/> holds.
/// </summary>
internal static class BuiltInRetryPolicies
{
    /// <summary>
    /// Gets <see cref="RetryOnAttribute.DbConcurrencyConflict"/>, which reruns an operation whose unit of work save is refused
    /// because another request wrote first: once, unless the operation asks for more.
    /// </summary>
    /// <remarks>
    /// The refusal is the <see cref="ApiException"/> whose inner exception is a <see cref="ConcurrencyConflictException"/>:
    /// what the pipeline's save throws (<c>PipelineHelpers.SaveUnitOfWorkAsync</c>) and a resource event's self query lets
    /// through, and what an attempt returns when its handler hands on a nested command's refused save. A
    /// <see cref="ConcurrencyConflictException"/> that escapes a handler's own save is not wrapped so, and is not rerun.
    /// </remarks>
    public static RetryPolicy DbConcurrencyConflict { get; } = new(
        RetryOnAttribute.DbConcurrencyConflict,
        times: 1,
        static exception => exception is ApiException { InnerException: ConcurrencyConflictException });

    /// <summary>
    /// Gets every built-in policy.
    /// </summary>
    public static IReadOnlyList<RetryPolicy> All { get; } = [DbConcurrencyConflict];
}
