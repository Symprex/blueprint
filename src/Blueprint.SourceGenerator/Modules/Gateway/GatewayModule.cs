using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules.Gateway;

/// <summary>
/// Gateway operations (Symprex/blueprint#59): checks that an operation marked <c>[Expose&lt;TInner&gt;]</c> or
/// <c>[ForwardsTo&lt;TInner&gt;]</c> declares its authorisation with Blueprint's native attributes (D13), that any
/// operation's upstream credential and error translations are valid (D7, D8; <see cref="UpstreamForwardPolicyAnalysis"/>),
/// and that only a declared-mode operation renames a property with <c>[ForwardAs]</c> (D10).
/// </summary>
/// <remarks>
/// The rest of minimal mode lives where the generator that needs it runs: the property model and its emission in
/// <see cref="OperationPropertyModelBuilder"/> and the descriptor generator (D25), the class-level checks in
/// <see cref="ExposedOperationAnalysis"/>, and the forwarding handler in <see cref="GatewayForward"/>, which the pipeline
/// generator's handler discovery falls back to (D12).
/// </remarks>
public sealed class GatewayModule : IBlueprintSourceGeneratorModule, IDescriptorContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(GatewayModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(GatewayModule);

    /// <inheritdoc />
    public int Order => 5;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [];

    /// <inheritdoc />
    public void ContributeToDescriptor(DescriptorContributorContext context)
    {
        var operationType = context.GetOperationTypeSymbol();

        // Generated and hand-written forwards read the same attributes, so every operation is checked.
        foreach (var diagnostic in UpstreamForwardPolicyAnalysis.AnalyseOperation(operationType))
        {
            context.AddDiagnostic(diagnostic);
        }

        if (DeclaredForward.FindForwardedType(operationType, out _) is null)
        {
            ReportRenamesWithoutForwardsTo(context, operationType);
        }

        // Gating, and each report of a link it leaves out, needs to know which clients there are. A lookup with no
        // compilation cannot say, which is not that there are none.
        if (context.GetCompilation() is { } compilation)
        {
            ContributeUpstreamLinkGate(context, operationType, compilation);
        }

        if (OperationPropertyModelBuilder.FindGatewayInnerType(operationType, out var exposeAttribute) is null)
        {
            return;
        }

        if (HasNativeAuthorisationDeclaration(operationType))
        {
            return;
        }

        var location = exposeAttribute?.ApplicationSyntaxReference is { } reference
            ? LocationInfo.CreateFrom(reference.GetSyntax())
            : LocationInfo.CreateFrom(operationType.Locations.First());

        context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.MissingAuthorisationDeclaration, location, [operationType.Name]));
    }

    /// <summary>
    /// Gates the operation's links on those its inner operation writes, and reports each link that is not gated, or whose gate
    /// cannot be told apart from another operation's.
    /// </summary>
    private static void ContributeUpstreamLinkGate(DescriptorContributorContext context, INamedTypeSymbol operationType, Compilation compilation)
    {
        IReadOnlyDictionary<string, List<string>> ClientIndex() => GatewayForward.GetClientIndex(compilation);

        // D6: an [UpstreamLinks<TInner>] that cannot gate the operation is refused, rather than its links left ungated unsaid.
        if (UpstreamLinkGate.FindMisuse(operationType, ClientIndex) is { } misuse)
        {
            var attributeLocation = misuse.Attribute.ApplicationSyntaxReference is { } attributeReference
                ? LocationInfo.CreateFrom(attributeReference.GetSyntax())
                : LocationInfo.CreateFrom(operationType.Locations.First());

            context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.UpstreamLinksCannotGate, attributeLocation, [operationType.Name, misuse.Inner.Name, misuse.Cause, misuse.Fix]));
        }

        // D4, D6, D12: every forwarding operation is gated, with no attribute, on the links its inner operation writes; one
        // with a hand-written handler, on those of the operation its [UpstreamLinks<TInner>] names.
        if (UpstreamLinkGate.Resolve(operationType, ClientIndex) is { } gate)
        {
            context.AddRenderStep(writer => writer.AppendLine(gate.Render()));
        }

        // D5: a link of this operation the inner operation cannot vouch for stays gateway-only, which is said, not assumed.
        foreach (var (link, resource, inner, innerUnexposed) in UpstreamLinkGate.FindUnvouchedLinks(operationType, ClientIndex))
        {
            var linkLocation = link.ApplicationSyntaxReference is { } linkReference
                ? LocationInfo.CreateFrom(linkReference.GetSyntax())
                : LocationInfo.CreateFrom(operationType.Locations.First());
            var cause = innerUnexposed ? "is [UnexposedOperation], so Blueprint writes no link to it" : "writes no link to it";

            context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.UpstreamCannotVouchForLink, linkLocation, [operationType.Name, resource.Name, inner.Name, cause]));
        }

        // A rel is all the evidence there is, so one another inner operation also writes may not be this inner operation's.
        foreach (var (at, resource, rel, inner, other) in UpstreamLinkGate.FindSharedRels(operationType, compilation))
        {
            var sharedLocation = at.ApplicationSyntaxReference is { } sharedReference
                ? LocationInfo.CreateFrom(sharedReference.GetSyntax())
                : LocationInfo.CreateFrom(operationType.Locations.First());

            context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.UpstreamRelIsShared, sharedLocation, [operationType.Name, inner.Name, rel, resource, other]));
        }

        // Nor does a resource say which service wrote its links, so another service's resource of a gated type is misjudged.
        foreach (var (link, resource, client, otherClient, other) in UpstreamLinkGate.FindTypesOtherServicesLink(operationType, compilation))
        {
            var typeLocation = link.ApplicationSyntaxReference is { } typeReference
                ? LocationInfo.CreateFrom(typeReference.GetSyntax())
                : LocationInfo.CreateFrom(operationType.Locations.First());

            context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.UpstreamTypeIsShared, typeLocation, [operationType.Name, resource, client, otherClient, other]));
        }

        // A forward is gated on its client, which a build that cannot see one gates nothing with, unsaid; where this
        // compilation also generates the forward, BPGW003 reports the same absence as an error beside this.
        if (UpstreamLinkGate.FindUnreachableClient(operationType, ClientIndex) is { } unreachableInner)
        {
            context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.UpstreamLinksCannotBeGated, LocationInfo.CreateFrom(operationType.Locations.First()), [operationType.Name, unreachableInner.Name]));
        }
    }

    /// <summary>
    /// BPGW027: a <c>[ForwardAs]</c> on an operation that no declared-mode forward reads, so the rename would do nothing.
    /// </summary>
    private static void ReportRenamesWithoutForwardsTo(DescriptorContributorContext context, INamedTypeSymbol operationType)
    {
        // The operation's own declarations, then the public ones it inherits; the most derived declaration of a name stands
        // for it, and an override carries the rename of the declaration it overrides.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in operationType.GetAllMembers())
        {
            if (member is not IPropertySymbol property
                || !seen.Add(property.Name)
                || (!SymbolEqualityComparer.Default.Equals(property.ContainingType, operationType)
                    && (property.IsStatic || property.DeclaredAccessibility != Accessibility.Public)))
            {
                continue;
            }

            if (DeclaredForward.FindForwardAs(property, out _) is { } forwardAs)
            {
                var location = forwardAs.ApplicationSyntaxReference is { } reference
                    ? LocationInfo.CreateFrom(reference.GetSyntax())
                    : LocationInfo.CreateFrom(property.Locations.First());

                context.AddDiagnostic(new DiagnosticInfo(GatewayDiagnosticDescriptors.ForwardAsWithoutForwardsTo, location, [operationType.Name, property.Name]));
            }
        }
    }

    /// <summary>
    /// Whether the operation declares one of D13's recognised attributes from <c>Blueprint.Model.Attributes</c>:
    /// <c>[AllowAnonymous]</c>, <c>[MustBeAuthenticated]</c>, <c>[Resource]</c> or <c>[FromResource]</c>. Only the
    /// operation's own attributes count; an inner operation's authorisation is never copied.
    /// </summary>
    private static bool HasNativeAuthorisationDeclaration(INamedTypeSymbol operationType)
    {
        foreach (var attribute in operationType.GetAttributes())
        {
            if (attribute.AttributeClass is { } attributeClass
                && attributeClass.Name is "AllowAnonymousAttribute" or "MustBeAuthenticatedAttribute" or "ResourceAttribute" or "FromResourceAttribute"
                && attributeClass.IsInNamespace("Blueprint", "Model", "Attributes"))
            {
                return true;
            }
        }

        return false;
    }
}
