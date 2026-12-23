using System.Collections.Immutable;

namespace Blueprint.Model;

/// <summary>
/// Feature data the source generator sets on the descriptor of an operation that forwards to an inner operation
/// (<c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c>), or names one with <c>[UpstreamLinks&lt;TInner&gt;]</c>:
/// which <c>[BlueprintClient]</c> reaches the inner service, and the rels looked for on each resource type, those the inner
/// operation's own links write on it or the one <c>[UpstreamLinks&lt;TInner&gt;]</c> names. A link to the operation is
/// shown on a resource that was read with <c>$links</c> only when they held one of those rels.
/// </summary>
/// <param name="Client">The <c>[BlueprintClient]</c> class that includes the inner operation, which names the inner service in the log of a hidden link.</param>
/// <param name="Rels">The rels looked for, by the type of the resource the operation's link is on.</param>
public sealed record UpstreamLinkGateFeatureData(Type Client, ImmutableDictionary<Type, ImmutableArray<string>> Rels);
