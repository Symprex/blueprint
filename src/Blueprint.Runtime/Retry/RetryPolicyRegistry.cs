using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Retry;

/// <summary>
/// The <see cref="IRetryPolicyRegistry"/> <c>AddBlueprintApi</c> registers, which holds Blueprint's built-in policies
/// (<see cref="BuiltInRetryPolicies"/>).
/// </summary>
/// <remarks>
/// The built-in policies belong to the registry itself, not to registrations in the service collection, so they are known
/// whatever order a host's registrations ran in, however many times it called <c>AddBlueprintApi</c>, and by a pipeline
/// made where no registry is registered at all (<see cref="BuiltIn"/>).
/// </remarks>
internal sealed class RetryPolicyRegistry : IRetryPolicyRegistry
{
    private readonly Dictionary<string, RetryPolicy> _policies = new(StringComparer.Ordinal);

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryPolicyRegistry"/> class, holding the built-in policies.
    /// </summary>
    public RetryPolicyRegistry()
    {
        foreach (var policy in BuiltInRetryPolicies.All)
        {
            this._policies.Add(policy.Name, policy);
        }
    }

    /// <summary>
    /// Gets a registry of the built-in policies alone, for a pipeline made where no <see cref="IRetryPolicyRegistry"/> is
    /// registered: a host that does not call <c>AddBlueprintApi</c>.
    /// </summary>
    public static RetryPolicyRegistry BuiltIn { get; } = new();

    /// <inheritdoc />
    public bool TryGet(string name, [NotNullWhen(true)] out RetryPolicy? policy)
    {
        return this._policies.TryGetValue(name, out policy);
    }
}
