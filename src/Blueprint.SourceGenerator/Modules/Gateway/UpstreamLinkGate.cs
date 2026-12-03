using System.Collections.Immutable;
using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;
using CSharpSymbolDisplay = Microsoft.CodeAnalysis.CSharp.SymbolDisplay;

namespace Blueprint.SourceGenerator.Modules.Gateway;

/// <summary>
/// What an operation that forwards to an inner operation (<c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c>),
/// or names one with <c>[UpstreamLinks&lt;TInner&gt;]</c> (D6), gates its links on (D4, D8, D11): the <c>[BlueprintClient]</c>
/// that includes <c>TInner</c>, and the rels looked for on each resource type: the one <c>[UpstreamLinks&lt;TInner&gt;]</c>
/// names, for each type the operation links, or else those <c>TInner</c>'s own <c>[Link]</c> and <c>[SelfLink]</c>
/// attributes write, read from the contract symbol so that an inner operation in a referenced assembly is resolved as one in
/// the compilation is.
/// </summary>
internal sealed class UpstreamLinkGate
{
    private const string UpstreamLinksAttributeMetadataName = "Blueprint.Model.Attributes.UpstreamLinksAttribute`1";

    private UpstreamLinkGate(string client, IReadOnlyList<(string ResourceType, ImmutableArray<string> Rels)> rels)
    {
        this.Client = client;
        this.Rels = rels;
    }

    /// <summary>
    /// Gets the <c>global::</c>-qualified <c>[BlueprintClient]</c> that includes the inner operation.
    /// </summary>
    public string Client { get; }

    /// <summary>
    /// Gets the rels, ordinally sorted, by the <c>global::</c>-qualified resource type, ordinally sorted.
    /// </summary>
    public IReadOnlyList<(string ResourceType, ImmutableArray<string> Rels)> Rels { get; }

    /// <summary>
    /// Resolves the gate of an operation.
    /// </summary>
    /// <param name="operationType">The operation.</param>
    /// <param name="clientIndex">Gets the clients that include each operation (<see cref="GatewayForward.GetClientIndex"/>); called only for an operation gated on an inner operation.</param>
    /// <returns>
    /// The gate, or <see langword="null"/> when the operation is gated on no inner operation, no single client includes the
    /// inner operation or its <c>[UpstreamLinks&lt;TInner&gt;]</c> names a blank rel (a diagnostic of its own reports each),
    /// the inner operation is <c>[UnexposedOperation]</c> (D10), no rel is looked for on any resource type, or the operation
    /// is <c>[IgnoreUpstreamLinks]</c> (D9).
    /// </returns>
    public static UpstreamLinkGate? Resolve(INamedTypeSymbol operationType, Func<IReadOnlyDictionary<string, List<string>>> clientIndex)
    {
        if (FindGatedInnerType(operationType, out var explicitRel) is not { } innerType
            || IsBlank(explicitRel)
            || !clientIndex().TryGetValue(innerType.ToFullMetadataName(), out var clients)
            || clients.Count != 1
            || IsUnexposed(innerType)
            || IsIgnored(operationType))
        {
            return null;
        }

        var byResource = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        // D11 (1): the rel [UpstreamLinks<TInner>] names is looked for on every resource type the operation links, which
        // may be a type of the gateway's own that the inner operation never links. (2): otherwise TInner's own rels.
        if (explicitRel is not null)
        {
            foreach (var attribute in operationType.GetAttributes())
            {
                if (TryGetLinkedResource(attribute, out _, out var resourceType))
                {
                    Add(resourceType, explicitRel);
                }
            }
        }
        else
        {
            // Only a type the operation itself links is looked up at run time, and an inner type it does not link may be
            // inaccessible to it, so that naming it in the descriptor would not compile.
            var linked = operationType.GetAttributes()
                .Select(static a => TryGetLinkedResource(a, out _, out var type) ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);

            foreach (var attribute in innerType.GetAttributes())
            {
                if (TryGetLink(attribute, innerType, out var resourceType, out var rel)
                    && linked.Contains(resourceType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
                {
                    Add(resourceType, rel);
                }
            }
        }

        return byResource.Count == 0
            ? null
            : new UpstreamLinkGate(clients[0], [.. byResource.Select(static p => (p.Key, p.Value.ToImmutableArray()))]);

        void Add(INamedTypeSymbol resourceType, string rel)
        {
            var key = resourceType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            if (!byResource.TryGetValue(key, out var rels))
            {
                byResource[key] = rels = new SortedSet<string>(StringComparer.Ordinal);
            }

            rels.Add(rel);
        }
    }

    /// <summary>
    /// Finds an <c>[UpstreamLinks&lt;TInner&gt;]</c> that cannot gate its operation (D6): one on an operation that forwards
    /// to another inner operation, whose links gate it instead; one whose <c>Rel</c> is blank, which no upstream writes a link
    /// under, so that every link would hide; or one on an operation with a hand-written handler whose <c>TInner</c> no single
    /// client includes, so that no resource is read as its service's. Such an attribute would otherwise leave the operation's
    /// links ungated, or always hidden, with nothing said.
    /// </summary>
    /// <param name="operationType">The operation.</param>
    /// <param name="clientIndex">Gets the clients that include each operation; called only for an operation with a hand-written handler.</param>
    /// <returns>
    /// The attribute, the operation it names, why it cannot gate and the fix; or <see langword="null"/> when the operation
    /// has none, or one that gates it. On an operation with a hand-written handler that is <c>[IgnoreUpstreamLinks]</c>,
    /// which turns gating off, its client is not asked about.
    /// </returns>
    public static (AttributeData Attribute, INamedTypeSymbol Inner, string Cause, string Fix)? FindMisuse(
        INamedTypeSymbol operationType,
        Func<IReadOnlyDictionary<string, List<string>>> clientIndex)
    {
        if (FindUpstreamLinks(operationType, out var attribute) is not { } named)
        {
            return null;
        }

        var forwarded = OperationPropertyModelBuilder.FindGatewayInnerType(operationType, out _);

        if (forwarded is not null && !SymbolEqualityComparer.Default.Equals(forwarded, named))
        {
            return (attribute, named, $"it forwards to '{forwarded.Name}', whose links gate it, and [UpstreamLinks] on an operation that forwards only names the rel of the operation it forwards to", $"Name '{forwarded.Name}' to set that rel, or remove the attribute");
        }

        // The attribute's own declaration is checked whether or not gating is on, as the operation it names is above.
        if (GetRel(attribute) is { } rel && IsBlank(rel))
        {
            return (attribute, named, $"its Rel, {CSharpSymbolDisplay.FormatLiteral(rel, quote: true)}, is blank, which no upstream writes a link under, so the link would be hidden on every resource", $"Name the rel the upstream writes, or leave Rel unset to look for the rels of {named.Name}'s own links");
        }

        // An operation that forwards has its client checked by its forward (BPGW003, BPGW004).
        if (forwarded is not null || IsIgnored(operationType))
        {
            return null;
        }

        if (!clientIndex().TryGetValue(named.ToFullMetadataName(), out var clients) || clients.Count == 0)
        {
            return (attribute, named, $"no [BlueprintClient] class visible to this project includes '{named.Name}', so no resource is read as its service's", $"Add [BlueprintClientInclude(typeof({named.Name}))] to the typed client of the upstream service, and read the resource through that client");
        }

        return clients.Count > 1
            ? (attribute, named, $"more than one [BlueprintClient] includes '{named.Name}' ({string.Join(", ", clients.Select(static c => c.Replace("global::", string.Empty)))}), so whose reads vouch for its links is ambiguous", "Include it in one client only")
            : null;
    }

    /// <summary>
    /// Gets a value that changes whenever the gate does, for the descriptor generator's cache key.
    /// </summary>
    /// <returns>The gate's client, resource types and rels.</returns>
    public string Fingerprint()
    {
        return Helpers.Fingerprint.Join(
            this.Client,
            Helpers.Fingerprint.Join([.. this.Rels.Select(static r => Helpers.Fingerprint.Join(r.ResourceType, Helpers.Fingerprint.Join([.. r.Rels])))]));
    }

    /// <summary>
    /// Finds the operation's own <c>[Link]</c> and <c>[SelfLink]</c> attributes that the inner operation cannot vouch for
    /// (D5): its client is resolved, yet the gate has no rel for the linked resource type, because the inner operation is
    /// <c>[UnexposedOperation]</c> (D10) or writes no link to that type (D11). Such a link stays gateway-only.
    /// </summary>
    /// <param name="operationType">The operation.</param>
    /// <param name="clientIndex">Gets the clients that include each operation; called only for an operation gated on an inner operation.</param>
    /// <returns>
    /// Each unvouched link: its attribute, the resource type it links to, the inner operation and whether that is unexposed.
    /// Empty when the operation is gated on no inner operation, no single client includes it, or its
    /// <c>[UpstreamLinks&lt;TInner&gt;]</c> names a blank rel, which BPGW037 reports instead.
    /// </returns>
    public static IReadOnlyList<(AttributeData Link, INamedTypeSymbol Resource, INamedTypeSymbol Inner, bool InnerUnexposed)> FindUnvouchedLinks(
        INamedTypeSymbol operationType,
        Func<IReadOnlyDictionary<string, List<string>>> clientIndex)
    {
        if (FindGatedInnerType(operationType, out var explicitRel) is not { } innerType
            || IsBlank(explicitRel)
            || !clientIndex().TryGetValue(innerType.ToFullMetadataName(), out var clients)
            || clients.Count != 1
            || IsIgnored(operationType))
        {
            return [];
        }

        var unexposed = IsUnexposed(innerType);
        var gate = unexposed ? null : Resolve(operationType, clientIndex);
        var unvouched = new List<(AttributeData, INamedTypeSymbol, INamedTypeSymbol, bool)>();

        foreach (var attribute in operationType.GetAttributes())
        {
            if (TryGetLinkedResource(attribute, out _, out var resource)
                && (gate is null || !gate.Rels.Any(r => r.ResourceType == resource.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))))
            {
                unvouched.Add((attribute, resource, innerType, unexposed));
            }
        }

        return unvouched;
    }

    /// <summary>
    /// Finds the inner operation of a forwarding operation that has links to gate, which no <c>[BlueprintClient]</c> visible
    /// to this compilation includes, so that its links cannot be gated: an operation declared in a contract assembly the
    /// client is not visible to is compiled without one, and the host that does see it only registers the operation. A hand-written
    /// operation is not asked, as BPGW037 reports it; an inner operation that several clients include is not either, which
    /// is a choice made elsewhere.
    /// </summary>
    /// <param name="operationType">The operation.</param>
    /// <param name="clientIndex">Gets the clients that include each operation; called only for a forwarding operation that links.</param>
    /// <returns>The inner operation, or <see langword="null"/> when the operation's links are gated or need no gate.</returns>
    public static INamedTypeSymbol? FindUnreachableClient(INamedTypeSymbol operationType, Func<IReadOnlyDictionary<string, List<string>>> clientIndex)
    {
        if (OperationPropertyModelBuilder.FindGatewayInnerType(operationType, out _) is not { } innerType
            || IsIgnored(operationType)
            || IsUnexposed(innerType)
            || !operationType.GetAttributes().Any(static a => TryGetLinkedResource(a, out _, out _)))
        {
            return null;
        }

        return clientIndex().TryGetValue(innerType.ToFullMetadataName(), out var clients) && clients.Count > 0
            ? null
            : innerType;
    }

    /// <summary>
    /// Renders the statement that sets the gate on the descriptor.
    /// </summary>
    /// <returns>The statement.</returns>
    public string Render()
    {
        var entries = this.Rels.Select(static r =>
            $"[typeof({r.ResourceType})] = global::System.Collections.Immutable.ImmutableArray.Create({string.Join(", ", r.Rels.Select(static rel => CSharpSymbolDisplay.FormatLiteral(rel, quote: true)))})");

        return "this.SetFeatureData(new global::Blueprint.Model.UpstreamLinkGateFeatureData("
            + $"typeof({this.Client}), "
            + $"global::System.Collections.Immutable.ImmutableDictionary.CreateRange(new global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Collections.Immutable.ImmutableArray<string>> {{ {string.Join(", ", entries)} }})));";
    }

    /// <summary>
    /// Reads a <c>[Link]</c> or <c>[SelfLink]</c> that links to a resource, with the rel the link generator keys it by:
    /// its <c>Rel</c>, else <c>"self"</c> for a self link and the operation's default rel (<see cref="LinkGenerationModule"/>) for the rest.
    /// </summary>
    private static bool TryGetLink(AttributeData attribute, INamedTypeSymbol innerType, out INamedTypeSymbol resourceType, out string rel)
    {
        rel = string.Empty;

        if (!TryGetLinkedResource(attribute, out var attributeClass, out resourceType))
        {
            return false;
        }

        var isSelfLink = attributeClass.Name == "SelfLinkAttribute";
        rel = LinkGenerationModule.GetExplicitRel(attribute, ignoreBlank: isSelfLink)
              ?? (isSelfLink ? LinkGenerationModule.SelfLinkRel : LinkGenerationModule.GetDefaultRel(innerType));

        return true;
    }

    /// <summary>
    /// Finds the inner operation an operation's links are gated on: the one it forwards to, or else the one its
    /// <c>[UpstreamLinks&lt;TInner&gt;]</c> names (D6); and the rel that attribute names, when it names the same operation.
    /// An attribute naming another operation than the one it forwards to is ignored here, and reported (<see cref="FindMisuse"/>).
    /// </summary>
    private static INamedTypeSymbol? FindGatedInnerType(INamedTypeSymbol operationType, out string? explicitRel)
    {
        var forwarded = OperationPropertyModelBuilder.FindGatewayInnerType(operationType, out _);

        if (FindUpstreamLinks(operationType, out var attribute) is { } named
            && (forwarded is null || SymbolEqualityComparer.Default.Equals(forwarded, named)))
        {
            explicitRel = GetRel(attribute);

            return named;
        }

        explicitRel = null;

        return forwarded;
    }

    /// <summary>
    /// Reads the <c>Rel</c> an <c>[UpstreamLinks&lt;TInner&gt;]</c> sets, as written: <see langword="null"/> when it sets none.
    /// </summary>
    private static string? GetRel(AttributeData upstreamLinks)
    {
        return upstreamLinks.NamedArguments.FirstOrDefault(static a => a.Key == "Rel").Value.Value as string;
    }

    /// <summary>
    /// Whether an <c>[UpstreamLinks&lt;TInner&gt;]</c> rel is set but blank, which no upstream writes a link under (BPGW037).
    /// </summary>
    private static bool IsBlank(string? explicitRel)
    {
        return explicitRel is not null && string.IsNullOrWhiteSpace(explicitRel);
    }

    /// <summary>
    /// Finds the operation an operation's <c>[UpstreamLinks&lt;TInner&gt;]</c> names.
    /// </summary>
    private static INamedTypeSymbol? FindUpstreamLinks(INamedTypeSymbol operationType, out AttributeData attribute)
    {
        foreach (var candidate in operationType.GetAttributes())
        {
            if (candidate.AttributeClass is { IsGenericType: true, TypeArguments: [INamedTypeSymbol { TypeKind: not TypeKind.Error } inner] } attributeClass
                && attributeClass.ConstructedFrom.ToFullMetadataName() == UpstreamLinksAttributeMetadataName)
            {
                attribute = candidate;

                return inner;
            }
        }

        attribute = null!;

        return null;
    }

    /// <summary>
    /// Whether the operation opts out of gating with <c>[IgnoreUpstreamLinks]</c> (D9).
    /// </summary>
    private static bool IsIgnored(INamedTypeSymbol operationType)
    {
        return operationType.GetAttributes().Any(static a => a.AttributeClass is { Name: "IgnoreUpstreamLinksAttribute" } c && c.IsInNamespace("Blueprint", "Model", "Attributes"));
    }

    /// <summary>
    /// Whether the inner operation is <c>[UnexposedOperation]</c>, which Blueprint writes no link to (D10).
    /// </summary>
    private static bool IsUnexposed(INamedTypeSymbol innerType)
    {
        return innerType.GetAttributes().Any(static a => a.AttributeClass is { Name: "UnexposedOperationAttribute" } c && c.ContainingNamespace is { Name: "Blueprint", ContainingNamespace.IsGlobalNamespace: true });
    }

    /// <summary>
    /// Reads the resource type a <c>[Link]</c> or <c>[SelfLink]</c> links to.
    /// </summary>
    private static bool TryGetLinkedResource(AttributeData attribute, out INamedTypeSymbol attributeClass, out INamedTypeSymbol resourceType)
    {
        attributeClass = null!;
        resourceType = null!;

        if (attribute.AttributeClass is not { Name: "LinkAttribute" or "SelfLinkAttribute" } linkClass
            || !linkClass.IsInNamespace("Blueprint", "Model", "Attributes")
            || attribute.ConstructorArguments is not [{ Value: INamedTypeSymbol { TypeKind: not TypeKind.Error } resource }, ..])
        {
            return false;
        }

        attributeClass = linkClass;
        resourceType = resource;

        return true;
    }
}
