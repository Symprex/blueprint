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
/// A link is hidden only on evidence: a resource read from JSON with <c>$links</c> (<see cref="ApiResource.ReadRels"/>), an
/// empty one included, of a type the inner operation links, that held none of the inner operation's rels for that type. A
/// Blueprint service checks the links of every resource it writes, nested ones included, so a rel it left out is one it
/// hid. Anything else is decided by the gateway's own checks alone: no resource (a listing), a resource built by the
/// gateway or read with no <c>$links</c>, and one of a type the inner operation links none of (the inner service cannot
/// vouch for it). Types are matched exactly, as links are registered and written by the resource's exact type on both sides.
/// </para>
/// <para>
/// Which service wrote the resource is not known here. BPGW040 warns at build time where another client's service links a
/// gated type, whose resources would be judged on the wrong service's rels.
/// </para>
/// </remarks>
internal sealed class UpstreamLinkVisibilityAuthoriser : ILinkVisibilityAuthoriser
{
    private static readonly Task<ExecutionAllowed> _notWrittenUpstream = Task.FromResult(
        ExecutionAllowed.No(
            "The upstream service did not write the inner operation's link on the resource",
            "Cannot perform operation at this time.",
            ExecutionAllowedFailureType.Authorisation));

    private readonly ILogger<UpstreamLinkVisibilityAuthoriser> _logger;

    /// <summary>
    /// Initialises a new instance of the <see cref="UpstreamLinkVisibilityAuthoriser"/> class.
    /// </summary>
    /// <param name="logger">Told, at trace level, which inner service hid which link.</param>
    public UpstreamLinkVisibilityAuthoriser(ILogger<UpstreamLinkVisibilityAuthoriser> logger)
    {
        this._logger = logger;
    }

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
        if (resource is not ApiResource { ReadRels: { } readRels }
            || !descriptor.TryGetFeatureData<UpstreamLinkGateFeatureData>(out var gate)
            || !gate.Rels.TryGetValue(resource.GetType(), out var rels))
        {
            return ExecutionAllowed.YesTask;
        }

        foreach (var rel in rels)
        {
            if (readRels.Contains(rel))
            {
                return ExecutionAllowed.YesTask;
            }
        }

        if (this._logger.IsEnabled(LogLevel.Trace))
        {
            this._logger.LogTrace(
                "Link hidden: the upstream service did not write its own link on the resource. upstream_client={UpstreamClient} rel={Rel} resource_type={ResourceType} operation_type={OperationType}",
                gate.Client.Name,
                string.Join(", ", rels),
                resource.GetType().Name,
                descriptor.OperationType.Name);
        }

        return _notWrittenUpstream;
    }
}
