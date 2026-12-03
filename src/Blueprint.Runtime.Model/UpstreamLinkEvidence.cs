using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Model;

/// <summary>
/// Which links an upstream Blueprint service wrote on a resource, and which <c>[BlueprintClient]</c> read it from that
/// service: the evidence a gateway's link to an operation it forwards upstream is gated on, so that a link the upstream
/// hid (by its own link checkers, with the caller's credential) is hidden by the gateway too.
/// </summary>
/// <remarks>
/// <para>
/// Recorded on each <see cref="ApiResource"/> a Blueprint client's transport reads where the upstream checks links: the
/// content it answers and a collection's items, as its link generation walks them. A resource held in a property, or one
/// read any other way, a request body a host reads included, has none. Only the rels are kept, never the links: their hrefs
/// name the upstream host, and <see cref="ApiResource.Links"/> is never read from JSON.
/// </para>
/// <para>
/// <see cref="TryGet"/> reads it, for an <c>ILinkVisibilityAuthoriser</c> of a gateway's own; <see cref="CopyTo"/> carries
/// it onto a resource a hand-written handler maps what it read to. Only a Blueprint client's transport records it.
/// </para>
/// <para>
/// Immutable, so one instance can be shared by every resource read with no links, and by a resource it is copied onto.
/// </para>
/// </remarks>
public sealed class UpstreamLinkEvidence
{
    private readonly string[] _rels;

    /// <summary>
    /// Initialises a new instance of the <see cref="UpstreamLinkEvidence"/> class.
    /// </summary>
    /// <param name="client">The <c>[BlueprintClient]</c> class whose transport read the resource.</param>
    /// <param name="rels">The rels of the resource's <c>$links</c>, as the upstream wrote them; empty for none.</param>
    internal UpstreamLinkEvidence(Type client, string[] rels)
    {
        this.Client = client ?? throw new ArgumentNullException(nameof(client));
        this._rels = rels ?? throw new ArgumentNullException(nameof(rels));
    }

    /// <summary>
    /// Gets the <c>[BlueprintClient]</c> class whose transport read the resource. A link is gated on this evidence only
    /// when the operation it links to forwards through this same client: another client's service writes none of its rels.
    /// </summary>
    public Type Client { get; }

    /// <summary>
    /// Gets the rels of the resource's <c>$links</c>, as the upstream wrote them; empty when it wrote none, or no <c>$links</c>.
    /// </summary>
    internal IReadOnlyList<string> Rels => this._rels;

    /// <summary>
    /// Gets the evidence recorded on a resource, if any.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="evidence">The evidence, or <see langword="null"/> when the resource has none.</param>
    /// <returns>
    /// <see langword="true"/> when a Blueprint client's transport read the resource where the upstream checks links, or a
    /// handler copied such a resource's evidence onto it; <see langword="false"/> for any other resource, such as one built
    /// in this service.
    /// </returns>
    public static bool TryGet(ApiResource resource, [NotNullWhen(true)] out UpstreamLinkEvidence? evidence)
    {
        ArgumentNullException.ThrowIfNull(resource);

        evidence = resource.UpstreamLinkEvidence;

        return evidence is not null;
    }

    /// <summary>
    /// Carries the evidence of a resource read from upstream onto another resource, of any type, such as the one a
    /// hand-written gateway handler maps it to, so that links to an operation gated with <c>[UpstreamLinks&lt;TInner&gt;]</c>
    /// are decided on <paramref name="target"/> as they would be on <paramref name="source"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="target"/> is left with exactly <paramref name="source"/>'s evidence, replacing any it had, and with
    /// none when <paramref name="source"/> has none. Only the one resource's: a resource held in either's properties, or a
    /// collection's items, is copied by its own call.
    /// </para>
    /// <para>
    /// A link to a type of the handler's own is gated only by an operation that names the rel it is gated on
    /// (<c>[UpstreamLinks&lt;TInner&gt;(Rel = "…")]</c>), as the upstream operation links only its own types.
    /// </para>
    /// </remarks>
    /// <param name="source">The resource as the upstream answered it.</param>
    /// <param name="target">The resource the gateway answers in its place.</param>
    public static void CopyTo(ApiResource source, ApiResource target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        // Shared, not cloned: the evidence is immutable.
        target.UpstreamLinkEvidence = source.UpstreamLinkEvidence;
    }

    /// <summary>
    /// Returns whether the upstream wrote a link with the given rel, compared ordinally as <c>$links</c> keys are.
    /// </summary>
    /// <param name="rel">The rel.</param>
    /// <returns><see langword="true"/> when the resource arrived with a link of that rel.</returns>
    public bool HasRel(string rel)
    {
        ArgumentNullException.ThrowIfNull(rel);

        return Array.IndexOf(this._rels, rel) >= 0;
    }
}
