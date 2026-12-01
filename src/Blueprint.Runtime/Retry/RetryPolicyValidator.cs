using Blueprint.Model;
using Blueprint.Persistence;

namespace Blueprint.Retry;

/// <summary>
/// Stops a host from starting when an operation's <c>[RetryOn]</c> names a retry policy no one registered.
/// </summary>
/// <remarks>
/// <para>
/// A generated pipeline fails in its constructor for the same mistake, but that is when the operation is first made, which
/// may be well after start-up, and it names only its own operation. This reads every operation's <see cref="RetryOnAttribute"/>
/// and reports all the unknown names together, so one deployment shows every mistake, not one per restart.
/// </para>
/// <para>
/// It checks every <see cref="BlueprintApp"/> the provider has, one per <c>AddBlueprintApi</c> call, and reports a declaration
/// once however many of them have its operation. It runs twice: as a hosted service, as the host starts, and from the
/// executor <c>AddBlueprintApi</c> registers, before any of its pipelines is made (<see cref="ThrowIfAnyUnregistered(IServiceProvider)"/>),
/// because <c>MapBlueprintApi</c> and a Rebus handler resolve the executor before the host's hosted services start.
/// </para>
/// <para>
/// It is given the <see cref="IRetryPolicyRegistry"/>, which is made when first resolved and refuses a duplicate name or a
/// change to a policy no one registered. Resolving it here is what makes those start-up errors too.
/// </para>
/// </remarks>
internal sealed class RetryPolicyValidator : IHostedService
{
    private readonly IEnumerable<BlueprintApp> _apps;
    private readonly IRetryPolicyRegistry _registry;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyValidator"/> class.
    /// </summary>
    /// <param name="apps">Every app registered, whose operations are checked.</param>
    /// <param name="registry">The registry their policies are looked up in.</param>
    public RetryPolicyValidator(IEnumerable<BlueprintApp> apps, IRetryPolicyRegistry registry)
    {
        this._apps = apps;
        this._registry = registry;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">An operation's <c>[RetryOn]</c> names a policy that is not registered.</exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ThrowIfAnyUnregistered(this._apps, this._registry);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks every app <paramref name="services"/> has against its registry, as a pipeline made from it would look its
    /// policies up: Blueprint's built-in policies alone when no registry is registered.
    /// </summary>
    /// <param name="services">The root service provider the executor is made from.</param>
    /// <exception cref="InvalidOperationException">An operation's <c>[RetryOn]</c> names a policy that is not registered.</exception>
    internal static void ThrowIfAnyUnregistered(IServiceProvider services)
    {
        ThrowIfAnyUnregistered(
            services.GetServices<BlueprintApp>(),
            services.GetService<IRetryPolicyRegistry>() ?? RetryPolicyRegistry.BuiltIn);
    }

    private static void ThrowIfAnyUnregistered(IEnumerable<BlueprintApp> apps, IRetryPolicyRegistry registry)
    {
        var unknown = new List<(string? Policy, string Operation)>();

        // By type, not name: two apps may hold the same operation, and two operations may share a name.
        var reported = new HashSet<(string? Policy, Type Operation)>();

        foreach (var app in apps)
        {
            foreach (var descriptor in app.Operations)
            {
                foreach (var attribute in descriptor.TypeAttributes)
                {
                    // A null name is looked up by nothing: the registry refuses it with an exception that names no operation.
                    if (attribute is RetryOnAttribute retryOn
                        && (retryOn.Policy is null || !registry.TryGet(retryOn.Policy, out _))
                        && reported.Add((retryOn.Policy, descriptor.OperationType)))
                    {
                        unknown.Add((retryOn.Policy, descriptor.OperationType.Name));
                    }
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
    }
}
