using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules.Gateway;

/// <summary>
/// Diagnostic descriptors for gateway operations: <c>[Expose&lt;TInner&gt;]</c>, <c>[ForwardsTo&lt;TInner&gt;]</c> and
/// the forwarding handler the pipeline generator synthesises for them (Symprex/blueprint#59, D17).
/// </summary>
internal static class GatewayDiagnosticDescriptors
{
    private const string Category = "Blueprint.Gateway";

    /// <summary>
    /// BPGW001: <c>[Expose&lt;TInner&gt;]</c> in a project that sets <c>BlueprintGatewayAllowExpose</c> to <c>false</c> (D26).
    /// </summary>
    public static readonly DiagnosticDescriptor ExposeNotAllowed = new(
        id: "BPGW001",
        title: "[Expose<TInner>] is not allowed in this project",
        messageFormat: "Operation '{0}' uses [Expose<{1}>], but this project sets BlueprintGatewayAllowExpose to false. Declare the operation's properties itself instead, so that its public contract is written out.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW002: a gateway operation that declares none of Blueprint's native authorisation attributes (D13).
    /// </summary>
    public static readonly DiagnosticDescriptor MissingAuthorisationDeclaration = new(
        id: "BPGW002",
        title: "Gateway operation must declare its authorisation",
        messageFormat: "Gateway operation '{0}' must declare its authorisation with [AllowAnonymous], [MustBeAuthenticated], [Resource] or [FromResource] from Blueprint.Model.Attributes. The inner operation's authorisation is never copied.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW003: no <c>[BlueprintClient]</c> visible to the gateway includes the inner operation (D12).
    /// </summary>
    public static readonly DiagnosticDescriptor NoClientIncludesInnerOperation = new(
        id: "BPGW003",
        title: "No [BlueprintClient] includes the inner operation",
        messageFormat: "Gateway operation '{0}' forwards to '{1}', but no [BlueprintClient] class visible to this project includes it. Add [BlueprintClientInclude(typeof({1}))] to the typed client of the upstream service.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW004: more than one <c>[BlueprintClient]</c> includes the inner operation, so the upstream is ambiguous.
    /// </summary>
    public static readonly DiagnosticDescriptor SeveralClientsIncludeInnerOperation = new(
        id: "BPGW004",
        title: "More than one [BlueprintClient] includes the inner operation",
        messageFormat: "Gateway operation '{0}' forwards to '{1}', which more than one [BlueprintClient] includes ({2}), so the upstream to call is ambiguous. Include it in one client only.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW005: a hand-written handler on an operation whose handler is generated (D12).
    /// </summary>
    public static readonly DiagnosticDescriptor HandWrittenHandlerOnForwardedOperation = new(
        id: "BPGW005",
        title: "A gateway operation's handler is generated",
        messageFormat: "Gateway operation '{0}' has a hand-written handler ({1}), but [Expose<{2}>] generates its handler. Remove the handler, or replace [Expose<{2}>] with properties and a handler of its own.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW006: an <c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c> class that declares no operation
    /// interface (D9, D10).
    /// </summary>
    public static readonly DiagnosticDescriptor MissingOperationInterface = new(
        id: "BPGW006",
        title: "A gateway operation must declare its operation interface",
        messageFormat: "'{0}' uses [{3}<{1}>] but declares no operation interface, so no generator treats it as an operation. Declare it, for example 'partial class {0} : {2}'.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW007: a <c>[Bind]</c> or <c>[Hide]</c> naming a property the inner operation has no public settable property of (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor BoundPropertyNotOnInnerOperation = new(
        id: "BPGW007",
        title: "A binding names a property the inner operation does not have",
        messageFormat: "Gateway operation '{0}' has [{1}(\"{2}\")], but '{3}' has no public settable property '{2}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW008: a <c>[Bind]</c> that sets no source or several, or a <c>[GatewayBind]</c> without <c>FromClaim</c> (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor BindingNeedsOneSource = new(
        id: "BPGW008",
        title: "A binding must set exactly one source",
        messageFormat: "[{0}(\"{1}\")] must set exactly one of {2}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW009: a <c>[Hide]</c> on a property the inner operation requires, on an operation with no map hook to fill it
    /// (D11, edge cases). With one, BPGW035 checks the hook assigns it instead.
    /// </summary>
    public static readonly DiagnosticDescriptor HiddenPropertyIsRequired = new(
        id: "BPGW009",
        title: "A required inner property cannot be hidden",
        messageFormat: "Gateway operation '{0}' hides '{1}', which '{2}' requires. Bind it with [Bind] instead, or assign it in an OnMap or OnMapAsync hook.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW010: an inner route placeholder that the gateway's routes lack and that is neither bound nor hidden (D11, edge cases).
    /// </summary>
    public static readonly DiagnosticDescriptor UnboundInnerRoutePlaceholder = new(
        id: "BPGW010",
        title: "An inner route placeholder must be in the gateway's route, bound or hidden",
        messageFormat: "Gateway operation '{0}' does not carry '{1}' in its route, but '{2}' routes by it ('{3}', the URL the forward sends). Add it to the gateway's route, or bind it with [GatewayBind] or [Bind], or hide it with [Hide] and assign it in OnMap.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW011: a binding whose source does not convert to the inner property's type (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor BindingDoesNotConvert = new(
        id: "BPGW011",
        title: "A binding's source does not convert to the inner property's type",
        messageFormat: "Gateway operation '{0}' binds '{1}' from {2}, which does not convert to '{3}'. A claim converts to any type a route value does; a property or value has to be of the inner property's type.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW012: a <c>[Bind(FromRoute)]</c> or <c>[Bind(FromProperty)]</c> naming something the gateway operation does not have,
    /// or a property it cannot read (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor BindingSourceNotOnOperation = new(
        id: "BPGW012",
        title: "A binding's source is not on the gateway operation",
        messageFormat: "Gateway operation '{0}' binds '{1}' from {2}, which is not a property it declares with a public getter. A route placeholder has to be in the gateway's own route and bind such a property, one the route fills: settable, with no [FromQuery], [FromBody], [FromHeader], [FromCookie] or [FromAuthContext].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW013: one inner property bound or hidden more than once on one operation (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor PropertyBoundTwice = new(
        id: "BPGW013",
        title: "A property can be bound or hidden only once per operation",
        messageFormat: "Gateway operation '{0}' binds or hides '{1}' more than once",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW014: an <c>OnMap</c> or <c>OnMapAsync</c> the generated forward cannot call (D11).
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidMapHook = new(
        id: "BPGW014",
        title: "A gateway operation's map hook has the wrong shape",
        messageFormat: "'{0}.{1}' is not a map hook the generated forward can call: it must be a single internal or public method, instance or static, whose first parameter is '{2}', not [Conditional], and OnMap returns void without being async while OnMapAsync returns ValueTask or Task",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW015: an operation carries more than one upstream credential attribute (D7).
    /// </summary>
    public static readonly DiagnosticDescriptor SeveralUpstreamCredentials = new(
        id: "BPGW015",
        title: "A gateway operation selects one upstream credential",
        messageFormat: "Gateway operation '{0}' carries {1} upstream credential attributes ({2}), but its forwards authenticate with one strategy. Keep one.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW016: an upstream credential attribute selects a type that is not an <c>IUpstreamCredentialStrategy</c> (D7).
    /// </summary>
    public static readonly DiagnosticDescriptor CredentialTypeIsNotAStrategy = new(
        id: "BPGW016",
        title: "The upstream credential type must be a strategy",
        messageFormat: "Gateway operation '{0}' selects '{1}' as its upstream credential strategy, but '{1}' does not implement Blueprint.HttpClient.IUpstreamCredentialStrategy",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW017: a <c>[TranslateError]</c> names no static <c>ApiExceptionFactory</c> of the class it is applied to (D8).
    /// </summary>
    public static readonly DiagnosticDescriptor TranslateErrorTargetIsNotAFactory = new(
        id: "BPGW017",
        title: "[TranslateError] must name a static ApiExceptionFactory",
        messageFormat: "[TranslateError(\"{0}\", \"{1}\")] on '{2}' names no static ApiExceptionFactory field or property of '{2}' called '{1}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW018: an attribute of a contributed property that names a type the gateway's assembly cannot access, its own or
    /// one in its arguments, so the emitted property cannot carry it (D9).
    /// </summary>
    /// <remarks>
    /// BPGW007 to BPGW017 are taken by the binding tiers (#66) and forward credentials (#69).
    /// </remarks>
    public static readonly DiagnosticDescriptor InaccessibleValidationAttribute = new(
        id: "BPGW018",
        title: "An exposed property's validation attribute must be accessible to the gateway",
        messageFormat: "Gateway operation '{0}' cannot carry [{1}] from {2}.{3}, because its assembly cannot access that attribute or a type it names, so the gateway would bind, serialize or validate {3} differently from {2}. Make those types public or visible to the gateway's assembly, or declare {3} on '{0}'.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW019: a required member of the inner operation that the generated forward cannot set (D12, D16).
    /// </summary>
    public static readonly DiagnosticDescriptor RequiredInnerMemberNotSupplied = new(
        id: "BPGW019",
        title: "A forward must set every required member of the inner operation",
        messageFormat: "Gateway operation '{0}' cannot forward to '{1}', which requires {2}, because '{0}' supplies no value of that type: it declares the property with another type, or the member is a required field. Declare it with the inner type.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW020: a property the generated forward copies to the inner operation with no public getter: one the gateway
    /// declares, which the pipeline cannot read, or the inner one, whose default the contributed property cannot start
    /// from (D9, D12).
    /// </summary>
    public static readonly DiagnosticDescriptor ForwardedPropertyNotReadable = new(
        id: "BPGW020",
        title: "A property a forward copies must have a public getter",
        messageFormat: "Gateway operation '{0}' cannot forward {1} to '{2}', because the property has no public getter, on '{0}' or on '{2}', so the generated code cannot read its value or the inner default to start from. Give it a public getter, or declare it on '{0}' with one.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW021: a binding or hide of a property the gateway operation declares itself, which would leave the declaration
    /// caller-facing (bound from the request, validated, in the schema) while the forward ignores it (D11). A <c>[Hide]</c>
    /// beside a declaration of another type is not reported: the forward never copies such a declaration, so it is the
    /// gateway's own input, which the map hook converts into the hidden inner property (#187).
    /// </summary>
    public static readonly DiagnosticDescriptor BoundPropertyDeclaredByGateway = new(
        id: "BPGW021",
        title: "A property the gateway operation declares cannot be bound or hidden from elsewhere",
        messageFormat: "Gateway operation '{0}' declares '{1}', which a binding fills from elsewhere or hides, so callers would see a property the forward ignores. Remove the declaration, or forward it with [Bind(\"{1}\", FromProperty = \"{1}\")].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW022: a declared-mode property whose type is not the type of the inner property it is matched to (D16).
    /// </summary>
    public static readonly DiagnosticDescriptor DeclaredPropertyTypeMismatch = new(
        id: "BPGW022",
        title: "A declared property must have the type of the inner property it forwards to",
        messageFormat: "Gateway operation '{0}' declares '{1}' as {2}, but it forwards to {3}.{4}, which is {5}. Declare it as {5}, rename it with [ForwardAs] so it no longer matches {4}, or fill {4} with [Bind].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW023: a <c>[ForwardAs]</c> naming no public settable property of the inner operation (D10).
    /// </summary>
    public static readonly DiagnosticDescriptor ForwardAsTargetNotOnInnerOperation = new(
        id: "BPGW023",
        title: "[ForwardAs] must name a settable property of the inner operation",
        messageFormat: "Gateway operation '{0}' forwards '{1}' as '{2}', but '{3}' has no public settable property '{2}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW024: an inner property that more than one declared property forwards to, or that a declared property forwards
    /// to although a binding fills it (D10, D11).
    /// </summary>
    public static readonly DiagnosticDescriptor InnerPropertyForwardedTwice = new(
        id: "BPGW024",
        title: "An inner property can be supplied only once",
        messageFormat: "Gateway operation '{0}' supplies {1}.{2} more than once: from {3}. Forward it from one property, or leave it to the binding.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW025: an inner property marked <c>[Required]</c> that no declared property, binding or map hook supplies (D16).
    /// </summary>
    public static readonly DiagnosticDescriptor RequiredInnerPropertyNotSupplied = new(
        id: "BPGW025",
        title: "A declared operation must supply every required property of the inner operation",
        messageFormat: "Gateway operation '{0}' forwards to '{1}', which requires {2}, but no declared property, binding or OnMap hook supplies it. Declare it, or fill it with [Bind].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW026: an inner property marked <c>[Required]</c> that only the operation's map hook could supply, which the
    /// generator does not analyse (D16).
    /// </summary>
    public static readonly DiagnosticDescriptor RequiredInnerPropertyLeftToMapHook = new(
        id: "BPGW026",
        title: "A required inner property is left to the map hook",
        messageFormat: "Gateway operation '{0}' forwards to '{1}', which requires {2}, and only its OnMap hook could supply it, which the generator cannot check. Fill it with [Bind] if a binding can, or [Hide] it if the hook sets it.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW027: a <c>[ForwardAs]</c> on a property of an operation that is not marked <c>[ForwardsTo&lt;TInner&gt;]</c>.
    /// </summary>
    public static readonly DiagnosticDescriptor ForwardAsWithoutForwardsTo = new(
        id: "BPGW027",
        title: "[ForwardAs] needs [ForwardsTo<TInner>]",
        messageFormat: "Operation '{0}' marks '{1}' with [ForwardAs], which only an operation marked [ForwardsTo<TInner>] reads. Mark the operation [ForwardsTo<TInner>], or remove the attribute.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW028: an operation marked both <c>[Expose&lt;TInner&gt;]</c> and <c>[ForwardsTo&lt;TInner&gt;]</c>.
    /// </summary>
    public static readonly DiagnosticDescriptor ExposeAndForwardsTo = new(
        id: "BPGW028",
        title: "An operation is either exposed or declared, not both",
        messageFormat: "Operation '{0}' is marked both [Expose<TInner>] and [ForwardsTo<TInner>]. Use [Expose<TInner>] to take the inner operation's properties, or [ForwardsTo<TInner>] to declare them.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW029: an inner optional route segment the forward leaves null, being neither carried nor bound, or bound to null,
    /// before one it can fill. Leaving the first out would move the second's value into its place, so the inner request
    /// builder builds no URL whenever the second has a value.
    /// </summary>
    public static readonly DiagnosticDescriptor UnfilledOptionalSegmentBeforeFilled = new(
        id: "BPGW029",
        title: "An inner optional segment must be filled when a later one is",
        messageFormat: "Gateway operation '{0}' can fill '{1}' but leaves '{2}' null, which comes before it in '{3}' ('{4}', the URL the forward sends). Without '{2}' the URL would carry '{1}' in its place, so the forward has no URL to send when '{1}' has a value. Add '{2}' to the gateway's route or bind it, hide it if the inner operation or OnMap sets it, or hide '{1}'.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW030: an inner factory whose problem type is known only at run time, re-exported by a gateway operation that
    /// declares <c>[TranslateError]</c>s (D14): its type is not a constant, or its assembly was built by a generator that
    /// indexed the status alone. Whether a translation answers it cannot be decided at compile time, so it is documented as
    /// the inner operation gives it.
    /// </summary>
    public static readonly DiagnosticDescriptor InnerFactoryTypeUnknown = new(
        id: "BPGW030",
        title: "An inner error's problem type is not known, so a translation cannot be matched to it",
        messageFormat: "Gateway operation '{0}' declares [TranslateError]s, but the problem type of '{1}' (in '{2}') is known only at run time, so it is documented with its own status whether or not a translation answers it. Give it a constant type and, if '{2}' is a reference built by an earlier Blueprint, rebuild it with this one.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW035: a <c>[Hide]</c> on a property the inner operation requires, which the operation's map hook never assigns
    /// (#175). The hook has to assign <c>inner.Property</c> unconditionally in its own body, where the check can see it: one
    /// that left it to a helper, a branch or a lambda, or dropped the line, would otherwise send the type's default without
    /// complaint.
    /// </summary>
    /// <remarks>
    /// BPGW022 to BPGW034 are taken or reserved by other gateway work.
    /// </remarks>
    public static readonly DiagnosticDescriptor HiddenRequiredPropertyNotAssignedByMapHook = new(
        id: "BPGW035",
        title: "A required inner property a gateway hides must be assigned by its map hook",
        messageFormat: "Gateway operation '{0}' hides '{1}', which '{2}' requires, but its {3} does not always assign it. Assign inner.{1} in {3}'s own body, not under an if, a loop, a try or a lambda, or bind it with [Bind].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW036: a <c>[Link]</c> or <c>[SelfLink]</c> of a gateway operation that the inner operation cannot vouch for (D5): it
    /// is <c>[UnexposedOperation]</c>, which Blueprint writes no link to, or it writes no link to the resource type. The link
    /// is shown whenever the gateway's own checks allow it, with nothing of the inner service's gating behind it.
    /// </summary>
    public static readonly DiagnosticDescriptor UpstreamCannotVouchForLink = new(
        id: "BPGW036",
        title: "The inner operation cannot vouch for a gateway link",
        messageFormat: "Gateway operation '{0}' links to '{1}', but '{2}' {3}, so the inner service's decision on that link is not applied and it is shown on the gateway's own checks alone. Declare a [Link] or [SelfLink] to '{1}' on '{2}' in the inner contract (and remove [UnexposedOperation] from it, if present), or opt out with [IgnoreUpstreamLinks].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW037: an <c>[UpstreamLinks&lt;TInner&gt;]</c> that cannot gate its operation's links (D6): the operation forwards to
    /// another inner operation (<c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c>), whose links gate it,
    /// where the attribute may only name that operation to set the rel; its <c>Rel</c> is blank, which no upstream writes a
    /// link under; or, on an operation with a hand-written handler, no single <c>[BlueprintClient]</c> includes
    /// <c>TInner</c>, so no resource is read as its service's.
    /// </summary>
    public static readonly DiagnosticDescriptor UpstreamLinksCannotGate = new(
        id: "BPGW037",
        title: "[UpstreamLinks<TInner>] cannot gate the operation's links",
        messageFormat: "Operation '{0}' has [UpstreamLinks<{1}>], which cannot gate its links: {2}. {3}.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW038: a forwarding operation (<c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c>) with links, declared
    /// in an assembly no <c>[BlueprintClient]</c> that includes <c>TInner</c> is visible to, such as a contract assembly the
    /// host's client is in. Its links cannot be gated on the inner service's checks, so they are shown on the gateway's own
    /// checks alone.
    /// </summary>
    public static readonly DiagnosticDescriptor UpstreamLinksCannotBeGated = new(
        id: "BPGW038",
        title: "No client is visible to gate a gateway operation's links",
        messageFormat: "Gateway operation '{0}' has links, but no [BlueprintClient] that includes '{1}' is visible to this assembly, so links to it cannot be gated on the inner service's link checks and are shown on the gateway's own checks alone. Reference the project of the client from this assembly (or declare the operation where the client is visible), or opt out with [IgnoreUpstreamLinks].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW039: the inner operation whose rel gates a gateway link shares that rel, on the same resource type, with another
    /// operation of its service. An app registers one link per rel and resource type, the first, so the rel on a resource
    /// may be there because the other operation's link checks passed. The gate still applies, as it can only hide a link.
    /// </summary>
    public static readonly DiagnosticDescriptor UpstreamRelIsShared = new(
        id: "BPGW039",
        title: "The rel that gates a gateway link is shared by another inner operation",
        messageFormat: "Links to gateway operation '{0}' are gated on the '{2}' rel of '{1}' on '{3}', but '{4}' writes the same rel on that type, and the inner service registers only one of them, so the link may be shown on the checks of '{4}'. Give the two links different rels in the inner contract, or opt out with [IgnoreUpstreamLinks].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// BPGW040: a gated link is on a resource type that the service of another <c>[BlueprintClient]</c> links too. A resource
    /// carries the links it was read with, not which service wrote them, so one that the other service answered is judged on
    /// that service's rels, and the link is hidden on it. The gate still applies, as with BPGW039.
    /// </summary>
    public static readonly DiagnosticDescriptor UpstreamTypeIsShared = new(
        id: "BPGW040",
        title: "The resource type of a gated gateway link is linked by another client's service too",
        messageFormat: "Links to gateway operation '{0}' on '{1}' are gated on the links the service of '{2}' writes, but '{4}' of the service of '{3}' links that type too, so on a '{1}' read from that service the link is hidden. Answer the two services' resources as different types, silence this link if the gateway never answers with a '{1}' of '{3}', or opt out with [IgnoreUpstreamLinks].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
