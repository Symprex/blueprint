using Blueprint.Model;
using Blueprint.Persistence;

namespace Blueprint.Retry;

/// <summary>
/// Stops a host from starting when an operation's <c>[RetryOn]</c> names a retry policy no one registered.
/// </summary>
/// <remarks>
/// <para>
/// A generated pipeline fails in its constructor for the same mistake, but that is when the operation is first made, which
/// may be well after start-up. This reads every operation's <see cref="RetryOnAttribute"/> as the host starts and reports all
/// the unknown names together, so one deployment shows every mistake, not one per restart.
/// </para>
/// <para>
/// It is given the <see cref="IRetryPolicyRegistry"/>, which is made when first resolved and refuses a duplicate name or a
/// change to a policy no one registered. Resolving it here is what makes those start-up errors too.
/// </para>
/// </remarks>
internal sealed class RetryPolicyValidator : IHostedService
{
    private readonly BlueprintApp _app;
    private readonly IRetryPolicyRegistry _registry;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyValidator"/> class.
    /// </summary>
    /// <param name="app">The app whose operations are checked.</param>
    /// <param name="registry">The registry their policies are looked up in.</param>
    public RetryPolicyValidator(BlueprintApp app, IRetryPolicyRegistry registry)
    {
        this._app = app;
        this._registry = registry;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">An operation's <c>[RetryOn]</c> names a policy that is not registered.</exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var unknown = new List<(string? Policy, string Operation)>();

        foreach (var descriptor in this._app.Operations)
        {
            foreach (var attribute in descriptor.TypeAttributes)
            {
                // A null name is looked up by nothing: the registry refuses it with an exception that names no operation.
                if (attribute is RetryOnAttribute retryOn
                    && (retryOn.Policy is null || !this._registry.TryGet(retryOn.Policy, out _)))
                {
                    unknown.Add((retryOn.Policy, descriptor.OperationType.Name));
                }
            }
        }

        if (unknown.Count > 0)
        {
            unknown.Sort(static (a, b) => string.CompareOrdinal(a.Operation, b.Operation) is var byOperation and not 0
                ? byOperation
                : string.CompareOrdinal(a.Policy, b.Policy));

            throw new InvalidOperationException(RetryPolicyErrors.NotRegistered(unknown));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
