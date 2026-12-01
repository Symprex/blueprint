using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Retry;

/// <summary>
/// The <see cref="IRetryPolicyRegistry"/> <c>AddBlueprintApi</c> registers, which holds Blueprint's built-in policies
/// (<see cref="BuiltInRetryPolicies"/>) and every <see cref="RetryPolicyRegistration"/> in the application's services,
/// with the changes <c>ConfigureRetryPolicy</c> made to them.
/// </summary>
/// <remarks>
/// <para>
/// The built-in policies belong to the registry itself, not to registrations in the service collection, so they are known
/// whatever order a host's registrations ran in, however many times it called <c>AddBlueprintApi</c>, and by a pipeline
/// made where no registry is registered at all (<see cref="BuiltIn"/>).
/// </para>
/// <para>
/// Every name is checked here, where every registration can be seen together: one registered twice, or with a built-in
/// policy's name, is refused rather than let one quietly win, and so is a change to a policy no one registered. The
/// registry is made the first time a pipeline that reruns its operation is.
/// </para>
/// </remarks>
internal sealed class RetryPolicyRegistry : IRetryPolicyRegistry
{
    private readonly Dictionary<string, RetryPolicy> _policies = new(StringComparer.Ordinal);

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyRegistry"/> class, holding the built-in policies and those
    /// registered, changed as configured.
    /// </summary>
    /// <param name="registrations">The policies the application and its packages registered.</param>
    /// <param name="changes">The changes <c>ConfigureRetryPolicy</c> registered, applied in the order they were.</param>
    /// <exception cref="InvalidOperationException">
    /// A name is registered more than once or is a built-in policy's, or a change names a policy that is not registered.
    /// </exception>
    public RetryPolicyRegistry(IEnumerable<RetryPolicyRegistration> registrations, IEnumerable<RetryPolicyChange> changes)
    {
        foreach (var policy in BuiltInRetryPolicies.All)
        {
            this._policies.Add(policy.Name, policy);
        }

        foreach (var registration in registrations)
        {
            var policy = registration.Policy;

            if (this._policies.TryAdd(policy.Name, policy))
            {
                continue;
            }

            throw new InvalidOperationException(IsBuiltIn(policy.Name)
                ? $"A retry policy is registered as \"{policy.Name}\", the name of a policy Blueprint has built in, which cannot be replaced: every operation that names it relies on what it reruns on. Change its Times with ConfigureRetryPolicy(\"{policy.Name}\", ...), or register this policy under a name of its own."
                : $"The retry policy \"{policy.Name}\" is registered more than once, by AddRetryPolicy or a RetryPolicyRegistration. Register each name once; change a registered policy's Times with ConfigureRetryPolicy(\"{policy.Name}\", ...).");
        }

        foreach (var change in changes)
        {
            if (!this._policies.TryGetValue(change.Name, out var policy))
            {
                throw new InvalidOperationException(
                    $"ConfigureRetryPolicy(\"{change.Name}\", ...) changes a retry policy that is not registered. Register it with AddRetryPolicy, or name one that is, built-in policies included.");
            }

            this._policies[change.Name] = change.ApplyTo(policy);
        }
    }

    /// <summary>
    /// Gets a registry of the built-in policies alone, for a pipeline made where no <see cref="IRetryPolicyRegistry"/> is
    /// registered: a host that does not call <c>AddBlueprintApi</c>.
    /// </summary>
    public static RetryPolicyRegistry BuiltIn { get; } = new([], []);

    /// <inheritdoc />
    public bool TryGet(string name, [NotNullWhen(true)] out RetryPolicy? policy)
    {
        return this._policies.TryGetValue(name, out policy);
    }

    private static bool IsBuiltIn(string name)
    {
        foreach (var policy in BuiltInRetryPolicies.All)
        {
            if (string.Equals(policy.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
