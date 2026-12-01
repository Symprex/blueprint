using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Retry;

/// <summary>
/// The retry policies an application knows, by name: Blueprint's built-in ones
/// (<see cref="Blueprint.Persistence.RetryOnAttribute.DbConcurrencyConflict"/>) and those registered with
/// <c>AddRetryPolicy</c> or as a <see cref="RetryPolicyRegistration"/>, as <c>ConfigureRetryPolicy</c> changed them. A
/// generated pipeline looks up every policy its operation's <c>[RetryOn]</c> names here, once, when it is made, and fails
/// there when one is missing rather than run the operation without its reruns.
/// </summary>
/// <remarks>
/// A singleton, registered by <c>AddBlueprintApi</c>. A pipeline made where none is registered knows Blueprint's built-in
/// policies only.
/// </remarks>
public interface IRetryPolicyRegistry
{
    /// <summary>
    /// Finds the policy named <paramref name="name"/>, compared ordinally.
    /// </summary>
    /// <param name="name">The policy's name.</param>
    /// <param name="policy">The policy, when one has that name.</param>
    /// <returns><see langword="true"/> when a policy has that name.</returns>
    bool TryGet(string name, [NotNullWhen(true)] out RetryPolicy? policy);
}
