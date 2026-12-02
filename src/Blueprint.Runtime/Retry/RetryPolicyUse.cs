namespace Blueprint.Retry;

/// <summary>
/// An operation's use of a named retry policy, as its <c>[RetryOn]</c> declares it: the policy's name, and how many times
/// the operation asks to be rerun under it. The generated pipeline declares its operation's uses and resolves them once,
/// when it is made, through <see cref="Blueprint.Runtime.Exec.PipelineHelpers.ResolveRetryPolicies"/>.
/// </summary>
/// <remarks>
/// Made by generated code from an attribute the generator has already checked (BPRT003, BPRT006), not by an application.
/// </remarks>
/// <param name="Policy">The policy's name, as <see cref="RetryPolicy.Name"/>.</param>
/// <param name="Times">
/// How many times the operation is rerun under the policy, after its first attempt, 1 to 5; or 0, for a
/// <c>[RetryOn]</c> that leaves <c>Times</c> out, for as many as the policy says (<see cref="RetryPolicy.Times"/>).
/// </param>
public readonly record struct RetryPolicyUse(string Policy, int Times);
