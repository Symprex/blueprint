using System.Collections.Frozen;
using System.Security.Claims;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Authorization;

/// <summary>
/// A production-ready <see cref="IResourceAuthorizationProvider"/> that evaluates
/// scope-pair claims from the authenticated principal. This is the authorization model
/// used by legacy Blueprint consumers where JWT tokens carry scope claims in <c>{noun}::{verb}</c>
/// format (e.g. <c>"Template::Read"</c>, <c>"User::Manage"</c>).
/// </summary>
/// <remarks>
/// <para>
/// This provider uses any-of semantics: the caller is authorized if any declared
/// scope pair on the operation matches any scope claim in the principal's identity.
/// </para>
/// <para>
/// The scope claim type defaults to <c>"scope"</c> which matches
/// the standard OAuth2 convention. The separator is configurable via the constructor
/// (default <c>"::"</c> for the <c>WithCrudVerbHierarchy</c> factory,
/// matching the common <c>Noun::Verb</c> convention).
/// </para>
/// <para>
/// Optionally, a set of ignored scopes can be provided to skip
/// non-API scopes such as <c>"openid"</c> or <c>"profile"</c>.
/// </para>
/// <para>
/// <b>Verb hierarchy:</b> When verb inclusions are configured via the constructor
/// (e.g. <c>"Manage" → [Create, Read, Update, Delete]</c>), a claim carrying a parent
/// verb will also satisfy requirements for any of its included child verbs. For example,
/// if a user has scope <c>"User::Manage"</c> and the operation requires
/// <c>[Resource("User", "Read")]</c>, the check succeeds because <c>Manage</c> includes
/// <c>Read</c>. This matches the usual verb expansion model.
/// </para>
/// <para>
/// <b>Legacy scope mapping:</b> When a <see cref="LegacyScopeMapperFunc"/> is provided,
/// scope claims that do not directly match any required pair are remapped through the
/// function before a second match attempt. This supports backwards-compatible tokens
/// after scope renames (e.g. <c>"CompiledSignature::Read"</c> → <c>"MyCompiledSignature::Read"</c>).
/// </para>
/// </remarks>
public class ScopePairClaimAuthorizationProvider : IResourceAuthorizationProvider
{
    /// <summary>
    /// The message a denial carries, which titles the 403 the caller sees. The reason, which names the scopes, is logged only.
    /// </summary>
    public const string DeniedMessage = "You do not have enough permissions to perform this operation";

    private static readonly ValueTask<ExecutionAllowed> _allowed = new(ExecutionAllowed.Yes);

    private static readonly ValueTask<ExecutionAllowed> _unauthenticated = new(ExecutionAllowed.No(
        "The caller is not authenticated, so it holds no scope claims",
        DeniedMessage,
        ExecutionAllowedFailureType.Authorisation));

    private static readonly ValueTask<ExecutionAllowed> _noScopeClaims = new(ExecutionAllowed.No(
        "The caller holds no API scope claims",
        DeniedMessage,
        ExecutionAllowedFailureType.Authorisation));

    private readonly string _scopeClaimType;
    private readonly string _separator;
    private readonly FrozenSet<string> _ignoredScopes;
    private readonly LegacyScopeMapperFunc? _legacyScopeMapper;
    private readonly bool _allowWhenNoScopeClaims;
    private readonly bool _allowUnauthenticated;
    private readonly StringComparison _scopeComparison;

    // Which parent verbs also satisfy a required verb, e.g. a "Manage" claim also satisfies a "Create" requirement.
    private readonly VerbHierarchy _verbHierarchy;

    /// <summary>
    /// The standard verb hierarchy where <c>Manage</c> includes all CRUD verbs.
    /// Matches the usual convention: a scope claim of <c>User::Manage</c> also
    /// satisfies <c>User::Create</c>, <c>User::Read</c>, <c>User::Update</c>, and <c>User::Delete</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> StandardCrudVerbHierarchy =
        new Dictionary<string, string[]>
        {
            ["Manage"] = ["Create", "Read", "Update", "Delete"],
        };

    private static readonly Dictionary<string, string[]> _standardCrudVerbHierarchy =
        new()
        {
            ["Manage"] = ["Create", "Read", "Update", "Delete"],
        };

    /// <summary>
    /// Initialises a new instance of the <see cref="ScopePairClaimAuthorizationProvider"/> class
    /// with default settings: <c>"scope"</c> claim type, <c>"::"</c> separator, and the standard
    /// OAuth2 non-API scopes (<c>openid</c>, <c>profile</c>, <c>email</c>, <c>offline_access</c>) ignored.
    /// </summary>
    public ScopePairClaimAuthorizationProvider()
        : this("scope", "::", ["openid", "profile", "email", "offline_access"])
    {
    }

    /// <summary>
    /// Creates a provider with the standard CRUD verb hierarchy where <c>Manage</c> includes
    /// <c>Create</c>, <c>Read</c>, <c>Update</c>, and <c>Delete</c>. This is the recommended
    /// configuration for any application using the standard noun/verb authorization model.
    /// Uses the <c>"::"</c> separator matching the <c>Noun::Verb</c> convention.
    /// </summary>
    /// <param name="additionalIgnoredScopes">
    /// Extra scope values to ignore beyond the defaults (<c>openid</c>, <c>profile</c>, <c>email</c>,
    /// <c>offline_access</c>). For example, an app may ignore a legacy <c>Contoso.ReadWrite.All</c> scope.
    /// </param>
    /// <returns>A configured provider with CRUD verb hierarchy.</returns>
    public static ScopePairClaimAuthorizationProvider WithCrudVerbHierarchy(
        params string[] additionalIgnoredScopes)
    {
        return WithCrudVerbHierarchy(separator: "::", legacyScopeMapper: null, allowWhenNoScopeClaims: false, additionalIgnoredScopes);
    }

    /// <summary>
    /// Creates a provider with the standard CRUD verb hierarchy and a configurable separator and
    /// optional legacy scope mapper. For services using <c>Noun::Verb</c> scopes, the separator is <c>"::"</c> matching
    /// the <c>Noun::Verb</c> convention.
    /// </summary>
    /// <param name="separator">
    /// The separator between noun and verb in scope claim values (e.g. <c>"::"</c> for
    /// <c>"Template::Read"</c>, or <c>"."</c> for <c>"Template.Read"</c>).
    /// </param>
    /// <param name="legacyScopeMapper">
    /// Optional function that maps legacy scope claim values to replacement values.
    /// When a scope claim does not directly match any required scope pair, this function is called
    /// to see if the claim maps to one or more newer scope values that might match.
    /// </param>
    /// <param name="allowWhenNoScopeClaims">
    /// When <see langword="true"/>, authenticated identities that carry no API scope claims
    /// (after filtering ignored scopes) are automatically granted access. This matches the common
    /// convention where admin/service tokens without explicit scopes have full access.
    /// Defaults to <see langword="false"/> (deny when no scopes).
    /// </param>
    /// <param name="additionalIgnoredScopes">
    /// Extra scope values to ignore beyond the defaults (<c>openid</c>, <c>profile</c>, <c>email</c>,
    /// <c>offline_access</c>).
    /// </param>
    /// <returns>A configured provider with CRUD verb hierarchy.</returns>
    public static ScopePairClaimAuthorizationProvider WithCrudVerbHierarchy(
        string separator,
        LegacyScopeMapperFunc? legacyScopeMapper,
        bool allowWhenNoScopeClaims = false,
        params string[] additionalIgnoredScopes)
    {
        IEnumerable<string> allIgnored = ["openid", "profile", "email", "offline_access"];

        if (additionalIgnoredScopes.Length > 0)
        {
            allIgnored = allIgnored.Concat(additionalIgnoredScopes);
        }

        return new ScopePairClaimAuthorizationProvider("scope", separator, allIgnored, _standardCrudVerbHierarchy, legacyScopeMapper, allowWhenNoScopeClaims);
    }

    /// <summary>
    /// Initialises a new instance of the <see cref="ScopePairClaimAuthorizationProvider"/> class.
    /// </summary>
    /// <param name="scopeClaimType">The claim type that carries scope-pair values.</param>
    /// <param name="separator">
    /// The separator between noun and verb in scope claim values (e.g. <c>"::"</c> for
    /// <c>"Template::Read"</c>).
    /// </param>
    /// <param name="ignoredScopes">
    /// Scope values to ignore during authorization (e.g. <c>"openid"</c>, <c>"profile"</c>).
    /// When non-null and non-empty, claims matching these values are skipped entirely. The set is used exactly as given:
    /// unlike the parameterless constructor and <see cref="WithCrudVerbHierarchy(string[])"/>, this constructor adds none
    /// of the OAuth2 defaults, so a scope such as <c>offline_access</c> left out of it counts as an API scope.
    /// </param>
    /// <param name="verbInclusions">
    /// Optional verb hierarchy: maps parent verbs to the child verbs they include.
    /// For example, <c>{ "Manage": ["Create", "Read", "Update", "Delete"] }</c> means a
    /// claim of <c>"User::Manage"</c> also satisfies requirements for <c>"User::Create"</c>,
    /// <c>"User::Read"</c>, etc. This matches the usual verb expansion model. Inclusion is transitive: with
    /// <c>Admin → [Manage]</c> and <c>Manage → [Read]</c>, <c>Admin</c> satisfies <c>Read</c> too.
    /// </param>
    /// <param name="legacyScopeMapper">
    /// Optional function that maps legacy scope claim values to replacement values.
    /// When a scope claim does not directly match any required scope pair, this function is called
    /// to attempt remapping before giving up on that claim.
    /// </param>
    /// <param name="allowWhenNoScopeClaims">
    /// When <see langword="true"/>, authenticated identities that carry no API scope claims
    /// (after filtering ignored scopes) are automatically granted access. This matches the common
    /// convention where admin/service tokens without explicit scopes have full access.
    /// Defaults to <see langword="false"/> (deny when no scopes).
    /// </param>
    /// <param name="allowUnauthenticated">
    /// When <see langword="true"/>, an unauthenticated caller is allowed by this provider, which then judges only the
    /// scopes of authenticated callers. Use it when another provider registered beside this one refuses unauthenticated
    /// callers itself, as a grant check might with a 401, so this one does not refuse first with a 403.
    /// Defaults to <see langword="false"/> (deny).
    /// </param>
    /// <param name="scopeComparison">
    /// How scope text is compared: the scope claim type, the ignored scopes, each claim against a required pair's noun,
    /// separator and verb, and the verbs of <paramref name="verbInclusions"/>. <see cref="StringComparison.OrdinalIgnoreCase"/>,
    /// the default, matches <c>template::read</c> to <c>Template::Read</c> and ignores <c>OpenID</c> as <c>openid</c>;
    /// <see cref="StringComparison.Ordinal"/> does neither, as some legacy apps' own scope checks do not. Only these two are
    /// accepted.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="scopeComparison"/> is neither <see cref="StringComparison.Ordinal"/> nor
    /// <see cref="StringComparison.OrdinalIgnoreCase"/>.
    /// </exception>
    public ScopePairClaimAuthorizationProvider(
        string scopeClaimType,
        string separator,
        IEnumerable<string>? ignoredScopes = null,
        IDictionary<string, string[]>? verbInclusions = null,
        LegacyScopeMapperFunc? legacyScopeMapper = null,
        bool allowWhenNoScopeClaims = false,
        bool allowUnauthenticated = false,
        StringComparison scopeComparison = StringComparison.OrdinalIgnoreCase)
    {
        if (scopeComparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentOutOfRangeException(nameof(scopeComparison), scopeComparison, "Scopes are compared Ordinal or OrdinalIgnoreCase.");
        }

        var scopeComparer = StringComparer.FromComparison(scopeComparison);

        this._scopeComparison = scopeComparison;
        this._allowUnauthenticated = allowUnauthenticated;
        this._scopeClaimType = scopeClaimType ?? throw new ArgumentNullException(nameof(scopeClaimType));
        this._separator = separator ?? throw new ArgumentNullException(nameof(separator));
        this._ignoredScopes = ignoredScopes is not null
            ? ignoredScopes.ToFrozenSet(scopeComparer)
            : FrozenSet<string>.Empty;
        this._verbHierarchy = new VerbHierarchy(verbInclusions ?? new Dictionary<string, string[]>(), scopeComparison);
        this._legacyScopeMapper = legacyScopeMapper;
        this._allowWhenNoScopeClaims = allowWhenNoScopeClaims;
    }

    /// <summary>
    /// Initialises a new instance of the <see cref="ScopePairClaimAuthorizationProvider"/> class that applies an app's
    /// <see cref="VerbHierarchy"/>: the same instance a <see cref="ScopePairOperationIndex"/> is given, so the two agree on
    /// which scope pairs satisfy an operation.
    /// </summary>
    /// <param name="verbHierarchy">
    /// The verb hierarchy: a claim carrying a verb also satisfies a requirement for any verb it includes. Its
    /// <see cref="VerbHierarchy.Comparison"/> is how all scope text is compared, as <c>scopeComparison</c> is for the other
    /// constructor, so it must be <see cref="StringComparison.Ordinal"/> or <see cref="StringComparison.OrdinalIgnoreCase"/>.
    /// </param>
    /// <param name="scopeClaimType">The claim type that carries scope-pair values.</param>
    /// <param name="separator">
    /// The separator between noun and verb in scope claim values (e.g. <c>"::"</c> for <c>"Template::Read"</c>).
    /// </param>
    /// <param name="ignoredScopes">
    /// Scope values to ignore during authorization, used exactly as given: none of the OAuth2 defaults is added.
    /// </param>
    /// <param name="legacyScopeMapper">
    /// Optional function that maps legacy scope claim values to replacement values, tried when a claim matches no required
    /// pair directly.
    /// </param>
    /// <param name="allowWhenNoScopeClaims">
    /// When <see langword="true"/>, authenticated identities that carry no API scope claims (after filtering ignored scopes)
    /// are granted access. Defaults to <see langword="false"/> (deny).
    /// </param>
    /// <param name="allowUnauthenticated">
    /// When <see langword="true"/>, an unauthenticated caller is allowed by this provider, which then judges only the scopes
    /// of authenticated callers. Defaults to <see langword="false"/> (deny).
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="verbHierarchy"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The hierarchy's comparison is neither <see cref="StringComparison.Ordinal"/> nor
    /// <see cref="StringComparison.OrdinalIgnoreCase"/>.
    /// </exception>
    public ScopePairClaimAuthorizationProvider(
        VerbHierarchy verbHierarchy,
        string scopeClaimType,
        string separator,
        IEnumerable<string>? ignoredScopes = null,
        LegacyScopeMapperFunc? legacyScopeMapper = null,
        bool allowWhenNoScopeClaims = false,
        bool allowUnauthenticated = false)
        : this(
            scopeClaimType,
            separator,
            ignoredScopes,
            verbInclusions: null,
            legacyScopeMapper,
            allowWhenNoScopeClaims,
            allowUnauthenticated,
            (verbHierarchy ?? throw new ArgumentNullException(nameof(verbHierarchy))).Comparison)
    {
        this._verbHierarchy = verbHierarchy;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every denial is an <see cref="ExecutionAllowedFailureType.Authorisation"/> failure (a 403) carrying
    /// <see cref="DeniedMessage"/>; its reason names the scope pairs required and the scope claims held, for the log.
    /// </remarks>
    public ValueTask<ExecutionAllowed> AuthorizeAsync(
        ApiOperationContext operationContext,
        ClaimsPrincipal principal,
        ResourceAuthorizationRequest request,
        CancellationToken cancellationToken)
    {
        var resolvedScopePairs = request.ScopePairs;

        if (resolvedScopePairs.Count == 0)
        {
            return _allowed;
        }

        var identity = principal.Identity as ClaimsIdentity;

        if (identity is not { IsAuthenticated: true })
        {
            return this._allowUnauthenticated ? _allowed : _unauthenticated;
        }

        var hasAnyScopeClaims = false;

        foreach (var claim in identity.Claims)
        {
            if (!string.Equals(claim.Type, this._scopeClaimType, this._scopeComparison))
            {
                continue;
            }

            if (this._ignoredScopes.Count > 0 && this._ignoredScopes.Contains(claim.Value))
            {
                continue;
            }

            hasAnyScopeClaims = true;

            if (this.MatchesAnyScopePair(claim.Value, resolvedScopePairs))
            {
                return _allowed;
            }

            // Legacy scope remapping: if the claim didn't directly match, try mapped values
            if (this._legacyScopeMapper is not null)
            {
                var mappedScopes = this._legacyScopeMapper(claim.Value);

                if (mappedScopes is not null)
                {
                    foreach (var mapped in mappedScopes)
                    {
                        if (this.MatchesAnyScopePair(mapped, resolvedScopePairs))
                        {
                            return _allowed;
                        }
                    }
                }
            }
        }

        if (!hasAnyScopeClaims)
        {
            return this.AllowWhenNoScopeClaims(operationContext, principal) ? _allowed : _noScopeClaims;
        }

        return new ValueTask<ExecutionAllowed>(ExecutionAllowed.No(
            this.CreateMissingScopeReason(identity, resolvedScopePairs),
            DeniedMessage,
            ExecutionAllowedFailureType.Authorisation));
    }

    /// <summary>
    /// Names the scope pairs any one of which would have satisfied the request, and the API scope claims the caller
    /// held. Built only on denial, so the allowed path never allocates it.
    /// </summary>
    private string CreateMissingScopeReason(ClaimsIdentity identity, IReadOnlyList<ResolvedScopePair> scopePairs)
    {
        var required = new List<string>(scopePairs.Count);

        foreach (var pair in scopePairs)
        {
            required.Add(pair.Noun + this._separator + pair.Verb);
        }

        var held = new List<string>();

        foreach (var claim in identity.Claims)
        {
            if (string.Equals(claim.Type, this._scopeClaimType, this._scopeComparison)
                && !this._ignoredScopes.Contains(claim.Value))
            {
                held.Add(claim.Value);
            }
        }

        return $"The caller holds none of the required scopes: {string.Join(", ", required)}. Held: {string.Join(", ", held)}";
    }

    /// <summary>
    /// Called when the authenticated identity has no API scope claims (after filtering ignored
    /// scopes). Override to allow access for identities without scopes — the default behaviour
    /// is controlled by the <c>allowWhenNoScopeClaims</c> constructor parameter (defaults to
    /// <see langword="false"/> / deny).
    /// </summary>
    /// <param name="operationContext">The current operation context.</param>
    /// <param name="principal">The authenticated principal.</param>
    /// <returns>
    /// <see langword="true"/> to allow access when no scope claims are present;
    /// <see langword="false"/> to deny.
    /// </returns>
    protected virtual bool AllowWhenNoScopeClaims(
        ApiOperationContext operationContext,
        ClaimsPrincipal principal)
    {
        return this._allowWhenNoScopeClaims;
    }

    /// <summary>
    /// Checks whether a scope value (claim or mapped) matches any of the resolved scope pairs,
    /// including verb hierarchy expansion.
    /// </summary>
    private bool MatchesAnyScopePair(string scopeValue, IReadOnlyList<ResolvedScopePair> scopePairs)
    {
        foreach (var required in scopePairs)
        {
            if (MatchesScopePair(scopeValue, required.Noun, this._separator, required.Verb, this._scopeComparison))
            {
                return true;
            }

            foreach (var parentVerb in this._verbHierarchy.IncludedIn(required.Verb))
            {
                if (MatchesScopePair(scopeValue, required.Noun, this._separator, parentVerb, this._scopeComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Zero-allocation scope-pair comparison. Checks whether <paramref name="claimValue"/> equals
    /// <c>{noun}{separator}{verb}</c> under <paramref name="comparison"/> using span slicing, avoiding the
    /// per-comparison string interpolation that would otherwise allocate on every request.
    /// </summary>
    private static bool MatchesScopePair(
        string claimValue,
        string noun,
        string separator,
        string verb,
        StringComparison comparison)
    {
        var expectedLength = noun.Length + separator.Length + verb.Length;

        if (claimValue.Length != expectedLength)
        {
            return false;
        }

        var span = claimValue.AsSpan();

        return span[..noun.Length].Equals(noun.AsSpan(), comparison)
            && span.Slice(noun.Length, separator.Length).Equals(separator.AsSpan(), comparison)
            && span[(noun.Length + separator.Length)..].Equals(verb.AsSpan(), comparison);
    }
}
