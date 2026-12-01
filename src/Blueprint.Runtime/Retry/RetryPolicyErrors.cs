namespace Blueprint.Retry;

/// <summary>
/// The message for a <c>[RetryOn]</c> that names a retry policy no one registered, so the host's start-up check
/// (<see cref="RetryPolicyValidator"/>) and a generated pipeline made without one say it in the same words.
/// </summary>
internal static class RetryPolicyErrors
{
    /// <summary>
    /// The most declarations named in full; the rest are counted, so a large API's message stays readable.
    /// </summary>
    private const int NamedLimit = 10;

    /// <summary>
    /// Gives the message for <paramref name="declarations"/>, each a policy name with the operation whose
    /// <c>[RetryOn]</c> names it, in the order given.
    /// </summary>
    /// <param name="declarations">The unregistered names and their operations; not empty.</param>
    /// <returns>The first ten declarations, then "and N more" for any others, and what to do about them.</returns>
    public static string NotRegistered(IReadOnlyList<(string? Policy, string Operation)> declarations)
    {
        var named = string.Join(
            ", ",
            declarations.Take(NamedLimit).Select(static d => $"[RetryOn(\"{d.Policy}\")] on {d.Operation}"));
        var more = declarations.Count > NamedLimit ? $" and {declarations.Count - NamedLimit} more" : string.Empty;

        return $"A retry policy that [RetryOn] names is not registered: {named}{more}. Such an operation is refused rather " +
               "than run without its reruns. Register each policy in AddBlueprintApi with blueprint.AddRetryPolicy(name, ...), or " +
               $"name a built-in one ({string.Join(", ", BuiltInRetryPolicies.All.Select(static p => p.Name))}).";
    }
}
