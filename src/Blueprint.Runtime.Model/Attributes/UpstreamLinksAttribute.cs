namespace Blueprint.Model.Attributes;

/// <summary>
/// Gates the links to a gateway operation with a hand-written handler on the links the upstream service wrote for
/// <typeparamref name="TInner"/>, as <see cref="ExposeAttribute{TInner}"/> and <see cref="ForwardsToAttribute{TInner}"/>
/// operations are gated with no attribute: a link to the operation shows on a resource the upstream answered only where
/// the upstream wrote <typeparamref name="TInner"/>'s link on it. On an <see cref="ExposeAttribute{TInner}"/> or
/// <see cref="ForwardsToAttribute{TInner}"/> operation it names the same <typeparamref name="TInner"/>, to set
/// <see cref="Rel"/>; naming another is an error (BPGW037).
/// </summary>
/// <remarks>
/// <para>
/// The rel looked for on a resource is <see cref="Rel"/> when it is set, for every resource type the operation links.
/// Otherwise it is each rel <typeparamref name="TInner"/>'s own <c>[Link]</c> and <c>[SelfLink]</c> attributes write on the
/// resource's type, any one of which shows the link; a link of the operation to a type <typeparamref name="TInner"/> links
/// none of stays gateway-only, which BPGW036 reports.
/// </para>
/// <para>
/// A resource vouches for any link on the <c>$links</c> it was read with. The <c>[BlueprintClient]</c> that includes
/// <typeparamref name="TInner"/> says which service that is, so exactly one must (BPGW037), and BPGW040 warns when another
/// client's service links the same type. A handler that maps what it read to a resource of another type carries the links
/// onto that resource with <see cref="ApiResource.CopyReadLinksFrom"/>, and sets <see cref="Rel"/>, as
/// <typeparamref name="TInner"/> links only its own types. A resource read with no <c>$links</c>, or built by the gateway, is
/// decided by the gateway's own link checks alone.
/// </para>
/// <para>
/// <see cref="IgnoreUpstreamLinksAttribute"/> on the same operation turns gating off.
/// </para>
/// </remarks>
/// <typeparam name="TInner">The upstream operation whose link on a resource vouches for this operation's.</typeparam>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class UpstreamLinksAttribute<TInner> : Attribute
    where TInner : class, IOperation
{
    /// <summary>
    /// Gets or sets the rel of the upstream's link that vouches for the operation's links, as the upstream writes it in
    /// <c>$links</c> and compared ordinally; <see langword="null"/>, the default, for the rels of
    /// <typeparamref name="TInner"/>'s own links on each resource type.
    /// </summary>
    /// <remarks>
    /// An empty or whitespace rel is an error (BPGW037): no upstream writes a link under one, so it would hide the
    /// operation's links on every resource.
    /// </remarks>
    public string? Rel { get; set; }
}
