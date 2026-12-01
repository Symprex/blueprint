using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Authorization;

/// <summary>
/// Hides a gateway's link to an operation that forwards to an inner operation (<c>[Expose&lt;TInner&gt;]</c> or
/// <c>[ForwardsTo&lt;TInner&gt;]</c>) on a resource the inner service read without the inner operation's own link, so that
/// the inner service's link checkers, state-based and permission alike, decide the gateway's link with no gateway restating
/// them. Registered by <c>AddBlueprintApi</c> for every app.
/// </summary>
/// <remarks>
/// <para>
/// It applies to the descriptors the source generator sets <see cref="UpstreamLinkGateFeatureData"/> on, and is one of the
/// link checks the <see cref="IApiAuthoriserAggregator"/> composes all-of: it can only hide a link the gateway's own checks
/// would show, never show one they hide.
/// </para>
/// <para>
/// A link is hidden only on evidence: a resource whose <see cref="ApiResource.UpstreamLinkEvidence"/> was recorded by the
/// gate's own client, of a type the inner operation links, which arrived with none of the inner operation's rels for that
/// type, an empty or absent <c>$links</c> included. Anything else is decided by the gateway's own checks alone, as before
/// gating: no resource (a listing), a resource no Blueprint client read (built by the gateway, or read by a transport of
/// no client), one another client read (its service never writes this inner operation's rels), and one of a type the inner
/// operation links none of (the inner service cannot vouch for it). Types are matched exactly, as links are registered
/// and written by the resource's exact type on both sides.
/// </para>
/// </remarks>
internal sealed class UpstreamLinkVisibilityAuthoriser : ILinkVisibilityAuthoriser
{
    private static readonly Task<ExecutionAllowed> _notWrittenUpstream = Task.FromResult(
        ExecutionAllowed.No(
            "The upstream service did not write the inner operation's link on the resource",
            "Cannot perform operation at this time.",
            ExecutionAllowedFailureType.Authorisation));

    /// <inheritdoc />
    /// <remarks>
    /// Applies only to an operation the source generator gated, which carries <see cref="UpstreamLinkGateFeatureData"/>.
    /// </remarks>
    public bool AppliesTo(ApiOperationDescriptor descriptor)
    {
        return descriptor.TryGetFeatureData<UpstreamLinkGateFeatureData>(out _);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <paramref name="resource"/> is <see langword="null"/> when the aggregator is asked about a listing, which no
    /// upstream resource vouches for.
    /// </remarks>
    public Task<ExecutionAllowed> CanShowLinkAsync(ApiOperationContext operationContext, ApiOperationDescriptor descriptor, object resource)
    {
        if (resource is not ApiResource { UpstreamLinkEvidence: { } evidence }
            || !descriptor.TryGetFeatureData<UpstreamLinkGateFeatureData>(out var gate)
            || evidence.Client != gate.Client
            || !gate.Rels.TryGetValue(resource.GetType(), out var rels))
        {
            return ExecutionAllowed.YesTask;
        }

        foreach (var rel in rels)
        {
            if (evidence.HasRel(rel))
            {
                return ExecutionAllowed.YesTask;
            }
        }

        return _notWrittenUpstream;
    }
}
