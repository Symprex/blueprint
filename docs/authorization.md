# Authorization Model

Blueprint provides a compile-time authorization model based on resource scope pairs: a **noun** (the resource type) and a **verb** (the action being performed). At source generation time, operations decorated with `[Resource]` or `[FromResource]` get a static `ScopePair[]` field baked into their pipeline — zero allocation at runtime.

---

## Quick Start

```csharp
// Declare scope requirements on an operation
[Resource("Template", "Read")]
[SelfLink(typeof(TemplateApiResource), "/templates/{Id}")]
[HttpGet]
public partial class GetTemplateQuery : IQuery<OkResult<TemplateApiResource>>
{
    public required string Id { get; set; }
}

// Multiple [Resource] attributes use any-of semantics:
// the caller must satisfy at least one scope pair.
[Resource("Template", "Create")]
[Resource("Template", "Manage")]
[Link(typeof(TemplateApiResource), "/templates")]
[HttpPost]
public partial class CreateTemplateCommand : ICommand<ResourceEventResult<TemplateApiResource>>
{
    public required string Name { get; set; }
}
```

---

## Attribute Reference

### `[Resource(noun, verb)]`

Declares a resource permission scope requirement. The caller must hold a matching scope claim (e.g. `"Template.Read"` in their JWT).

```csharp
[Resource("Template", "Read")]                          // Simple scope pair
[Resource("Tenant", "Manage", "/Tenants/{Auth:AccountId}")]  // With resource key template
```

| Parameter | Description |
|-----------|-------------|
| `noun` | Resource type (e.g. `"Template"`, `"Tenant"`, `"User"`) |
| `verb` | Action verb (e.g. `"Read"`, `"Create"`, `"Update"`, `"Delete"`, `"Manage"`) |
| `resourceKeyTemplate` | Optional hierarchical resource key for instance-level authorization |

Operations with `[Resource]` **implicitly require authentication** — the pipeline checks `IsAuthenticated` before evaluating scope pairs.

### `[FromResource(typeof(SourceOperation))]`

Inherits scope pairs from another operation. Useful when a mutation's scope requirements match the query that fetches the same resource.

```csharp
[FromResource(typeof(GetTemplateQuery))]                             // Inherit scope pairs
[FromResource(typeof(GetTemplateQuery), "/Tenants/{Auth:AccountId}/Templates/{Id}")]  // Override template
```

- Only direct `[Resource]` declarations on the source type are inherited (not transitive).
- Cannot combine with `[Resource]` on the same operation (compile-time error BPAU005).
- When `resourceKeyTemplate` is provided, it overrides all inherited templates.

### Reading the declarations at runtime

The generator records what these attributes declare on each operation's descriptor, so an app that needs it, to map roles to operations or list an operation's permissions, reads it there instead of reflecting over the attributes:

| Feature data | Present when | Carries |
|---|---|---|
| `OperationAccessFeatureData` | An access attribute is declared | `Mode`: `Anonymous` (`[AllowAnonymous]`), `Authenticated` (`[MustBeAuthenticated]` with no scope pairs) or `Permissioned` (`[Resource]`/`[FromResource]`, which wins over `[MustBeAuthenticated]`) |
| `OperationAuthorizationFeatureData` | The operation is permissioned | `ScopePairs`, each with its effective template; `InheritedFrom`, the `[FromResource]` source operation; `InheritedTemplateOverride`, the template `[FromResource]` gave |
| `OperationAuthenticationFeatureData` | The pipeline checks identity | `Requirement`: what is enforced, which for an HTTP operation that declares nothing is `Authenticated` by default |

```csharp
if (descriptor.TryGetFeatureData<OperationAuthorizationFeatureData>(out var authorization))
{
    var pairs = authorization.ScopePairs;          // any-of
    var source = authorization.InheritedFrom;       // null for a direct [Resource]
}
```

`OperationAccessFeatureData` is absent for an operation that declares no access attribute; use it, not `OperationAuthenticationFeatureData`, to tell `[MustBeAuthenticated]` from no declaration.

To map scope pairs to operations under the app's verb hierarchy, use `ScopePairOperationIndex` rather than reading `ScopePairs` yourself: see [Verb hierarchy and the scope pair index](#verb-hierarchy-and-the-scope-pair-index).

---

## Resource Key Templates

Resource key templates enable instance-level authorization. Tokens in the template are expanded at runtime using operation properties and authentication context.

### Token Syntax

| Token | Resolves From | Example |
|-------|---------------|---------|
| `{PropertyName}` | Operation property | `{Id}`, `{TenantId}` |
| `{Auth:AccountId}` | `IUserAuthorisationContext.AccountId` | User's account |
| `{Auth:Id}` | `IUserAuthorisationContext.Id` | User's internal ID |
| `{Auth:IdentityId}` | `IUserAuthorisationContext.IdentityId` | Identity provider ID |
| `{Auth:Email}` | `IUserAuthorisationContext.Email` | User's email |
| `{Auth:Name}` | `IUserAuthorisationContext.Name` | User's display name |
| `{PropertyName:SubProp}` | Property sub-property (e.g. `{Campaign:Id}`) | Nested value access |

### Example

```csharp
[Resource("Template", "Read", "/Tenants/{Auth:AccountId}/Templates/{Id}")]
public partial class GetTemplateQuery : IQuery<OkResult<TemplateApiResource>>
{
    public required string Id { get; set; }
}
```

Generated pipeline code (compile-time):
```csharp
// Inline expansion at runtime with direct property access (no reflection, no static field)
var authorizationDenial = await PipelineHelpers.CheckResourceAuthorizationAsync(
    context,
    httpContext.User,
    this.ResourceAuthorizationProviders,
    new ResolvedScopePair(
        "Template",
        "Read",
        "/Tenants/{Auth:AccountId}/Templates/{Id}",
        $"/Tenants/{context.UserAuthorisationContext?.AccountId}/Templates/{operation.Id}"),
    httpContext.RequestAborted);
```

All token expansion uses direct property access — no regex, no reflection, no string manipulation beyond the interpolation.

---

## Authorization Provider

### `IResourceAuthorizationProvider`

The single authorization interface. Receives pre-expanded `ResolvedScopePair` values — the generated pipeline resolves all template tokens before calling the provider.

```csharp
public interface IResourceAuthorizationProvider
{
    ValueTask<ExecutionAllowed> AuthorizeAsync(
        ApiOperationContext operationContext,
        ClaimsPrincipal principal,
        ResourceAuthorizationRequest request,
        CancellationToken cancellationToken);
}
```

`ResourceAuthorizationRequest` carries the operation being authorised (`Descriptor`), its `ScopePairs`, and the `Mode` the provider is asked in: `Execute`, `Link` with the linked `Resource`, or `Listing` when an operation is listed before any resource exists (an authorisation manifest). Read `request.Descriptor`, not the context's: when links are written, the context is the operation that returned the resource, and the request's descriptor is the linked one.

### Link visibility

Whether a link to a permissioned operation is written on a resource is decided by the same providers (Symprex/blueprint#79). `IApiAuthoriserAggregator.CanShowLinkAsync` asks them all-of, in `Link` mode:
- after the `IApiAuthoriser`s and before the `ILinkVisibilityAuthoriser`s;
- with the caller's `ApiOperationContext.UserPrincipal`, which the HTTP path sets from `HttpContext.User`;
- with the operation's keys resolved against the **resource**, by generated code.

For each resource type an operation links from (`[Link]`, `[SelfLink]`), the generator emits a resolver into the operation's descriptor, as `OperationLinkAuthorizationFeatureData`. The resolver reads the resource's properties directly, so a list's items are each decided by their own keys. Against a resource:
- `{A:B}` uses `A` when the resource type has a public property `A`, and `B` only when it does not. Whether the property exists decides, not whether its value is null, as legacy Blueprint consumers decide it.
- A null value is written as an empty segment.
- `{Auth.X}` resolves as it does at execution: from the user's context for the properties it has, otherwise from the claim of that name.
- A token that matches no property of a linked resource type is a compile-time error (`BPAU011`).

**Gateway links add an upstream check.** The default `UpstreamLinkVisibilityAuthoriser` is one more `ILinkVisibilityAuthoriser`, so it composes all-of with the rest: a gateway link to an operation with a gated inner counterpart is also hidden when the inner resource's `$links` lacked the inner rel (`UpstreamLinkEvidence`). A resource with no evidence, or evidence from another client, is decided by the checks above alone. A custom authoriser reads it with `UpstreamLinkEvidence.TryGet`. `[IgnoreUpstreamLinks]` turns it off for an operation. See [Inner link checks reach the gateway](integration-packages.md#inner-link-checks-reach-the-gateway).

A link to a permissioned operation is hidden when no resolver handles the resource's type, or no provider is registered, as its execution would be refused. Providers are not asked about an operation without scope pairs.

### Listing

An authorisation manifest lists the operations a caller may reach before any resource exists, by asking `IApiAuthoriserAggregator.CanShowLinkAsync` with no resource. The providers are then asked in `Listing` mode (Symprex/blueprint#81). The generated `OperationListingAuthorizationFeatureData` resolves the caller's `{Auth.X}` tokens as an execution does and cuts each key at its first property token, so `/Tenants/{Auth.AccountId}/Users/{Id}` is listed as the prefix `/Tenants/ten_1/Users/`. `ResourceKeyAuthorizationProvider` matches grants against a cut key prefix-compatibly, which accepts two shapes execution never honours (an exact ancestor such as `/Partners/p` for `/Partners/p/Users/`, and a grant beneath the prefix that diverges from the rest of the template), so an operation can be listed and still refused. A key with no property token is complete, and is judged as at execution. Listing mode is reached only from the aggregator: an execution is always asked in `Execute` mode.

Each `ResolvedScopePair` carries the raw template (`/Tenants/{Auth:AccountId}/Templates/{Id}`) alongside the expanded resource key (`/Tenants/abc123/Templates/42`), giving providers full context for both pattern-based and instance-level authorization decisions.

**A decision, not a yes or no.** A provider returns `ExecutionAllowed.Yes` or a denial made with `ExecutionAllowed.No(reason, message, failureType)`, and the denial is answered exactly as an `IApiAuthoriser`'s is:
- `ExecutionAllowedFailureType.Authorisation` is a `403`, any other a `401`;
- the `message` titles the problem response;
- the `reason` is logged at Information (`Permission check failed. reason=… authoriser=<provider type>`) and never written, so it may name claims and keys the caller must not see.

**Every registered provider must allow.** Providers compose all-of, like authorisers: they are asked in registration order and the first denial is the answer, so the rest are not asked. Register one provider per concern, for example one for a token's OAuth scopes and one for the caller's grants on the resource, rather than one provider that composes both.

> **Breaking change (Symprex/blueprint#77):** this replaced `Task<bool> IsAuthorizedAsync(…, IReadOnlyList<ResolvedScopePair>, …)`. A provider's `false` was always a plain `403` titled `Forbidden`; a denial is now titled with its message. Registering more than one provider used to keep only the last; now every one is asked.

**A provider is required once any operation declares scope pairs.** Without one, the checks fail closed.
- `MapBlueprintApi` throws `InvalidOperationException` at start-up, naming the operations.
- `PipelineHelpers.CheckResourceAuthorizationAsync` refuses each one with a plain `403` and logs at Error (`NoResourceAuthorizationProvider`, event 33). This catches a host that never calls `MapBlueprintApi`, such as an in-memory test host.
- Before Symprex/blueprint#41 the check passed whenever no provider was registered, letting any authenticated caller through.
- An app with no `[Resource]`/`[FromResource]` operations needs no provider.
- To let every caller through deliberately, register a provider that returns `ExecutionAllowed.Yes`.

### In-process executions

Providers are asked wherever an `IApiAuthoriser` is (Symprex/blueprint#78), not only for HTTP requests. An operation with a `[Resource]` or `[FromResource]` and no link is executed in process only, with no `HttpContext`: an unlinked operation, a Rebus message, a background task or an `ExecuteWithNewScopeAsync` call. Every permissioned pipeline, HTTP or not, calls the same `PipelineHelpers.CheckOperationResourceAuthorizationAsync` (all-of providers, fail closed with none registered):
- the principal is `context.UserPrincipal`, which over HTTP is the request's user; the cancellation is `context.OperationCancelled`, which over HTTP is the request's;
- with no authenticated principal the caller is refused as anonymous (`UnauthenticatedResult`) and no provider is asked, because a provider judges a principal's claims (over HTTP the authentication step has already refused such a caller);
- nothing is asked when `context.SkipAuthorisation` is set, as the authentication and authoriser steps do not run either; or, for an operation with no link, when its descriptor allows anonymous access, as the authorisers are not run. An operation with a link is still checked when its descriptor allows anonymous access: a Rebus consumer marks a subscribed operation's descriptor anonymous, but `MapBlueprintApi` still routes the operation when it has a URL. The generated pipeline knows which it is.

A descriptor allows anonymous access when it is `[AllowAnonymous]`, a background task, or a message a Rebus consumer subscribes to (marked when the app is made). So a subscribed message's `[Resource]` is not checked on delivery, as its authorisers are not run; the same operation executed with no such marking is.

> **Breaking change (Symprex/blueprint#78):** an in-process execution of a permissioned operation used to skip the provider, and `[Resource]` on a non-HTTP operation only drew BPAU008. It is now enforced: an app with such operations needs a registered provider and an authenticated `UserPrincipal` on the context, or the execution is refused.

### `ScopePairClaimAuthorizationProvider`

A production-ready built-in provider that implements both interfaces. It evaluates scope claims from JWT tokens using zero-allocation span-based string comparison.

```csharp
// Default: "scope" claim type, "." separator, ignored scopes for OAuth2
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider<ScopePairClaimAuthorizationProvider>();
});

// Custom configuration with verb hierarchy
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider(
        new ScopePairClaimAuthorizationProvider(
            scopeClaimType: "scope",
            separator: ".",
            ignoredScopes: ["openid", "profile", "email", "Contoso.ReadWrite.All"],
            verbInclusions: new Dictionary<string, string[]>
            {
                ["Manage"] = ["Create", "Read", "Update", "Delete"],
            }));
});
```

**Verb hierarchy**: When `Manage → [Create, Read, Update, Delete]` is configured, a user with scope `"Template.Manage"` automatically satisfies requirements for `"Template.Create"`, `"Template.Read"`, etc.

**Denials**: every denial is a `403` titled `ScopePairClaimAuthorizationProvider.DeniedMessage` ("You do not have enough permissions to perform this operation"). Its logged reason names the scope pairs required and the API scope claims the caller held.

**Verb hierarchy is transitive**: with `Admin → [Manage]` and `Manage → [Read]`, a user with `Template.Admin` satisfies `Template.Read`. Blueprint computes the closure once, at construction, and tolerates cycles.

**Exact ignored scopes**: the full constructor uses `ignoredScopes` exactly as given. Only the parameterless constructor and `WithCrudVerbHierarchy` add the OAuth2 defaults (`openid`, `profile`, `email`, `offline_access`), so leave a scope out of the set to have it count as an API scope.

**Unauthenticated callers**: refused by default. Pass `allowUnauthenticated: true` when another provider registered beside this one refuses them itself, for example with a `401`, so this one does not answer first with a `403`.

**Case**: scopes are compared case-insensitively by default, so `template::read` satisfies `Template::Read` and `OpenID` is ignored as `openid`. Pass `scopeComparison: StringComparison.Ordinal` to the full constructor to compare exactly, as some legacy consumers' own scope checks do: the scope claim type, the ignored scopes, each claim's noun, separator and verb, and the verbs of `verbInclusions` are then all case-sensitive, so `signature::read` no longer satisfies `Signature::Read` and an `OpenID` scope counts as an API scope. `Signature::Manage` still satisfies `Signature::Read` through the verb hierarchy. Only `Ordinal` and `OrdinalIgnoreCase` are accepted; any other value throws `ArgumentOutOfRangeException`.

**No-API-scope behavior**: When the user's only scopes are ignored scopes (e.g. `openid`, `Contoso.ReadWrite.All`), the `AllowWhenNoScopeClaims` virtual method is called. Override to `true` for full-access semantics (a common legacy consumer pattern).

### Verb hierarchy and the scope pair index

The verb hierarchy is the app's policy, applied at runtime: the generated feature data stays what each operation declares. An app that needs the same policy outside the provider, for example to map a role's scope pairs to the operations it may run, builds one `VerbHierarchy` and gives it to both the provider and a `ScopePairOperationIndex`, so the two cannot disagree (Symprex/blueprint#129):

```csharp
var verbs = new VerbHierarchy(
    new Dictionary<string, string[]>
    {
        ["Manage"] = ["Create", "Read", "Update", "Delete"],
        ["Archive"] = [],                       // a verb the app knows that includes nothing
    },
    StringComparison.Ordinal);

blueprint.AddResourceAuthorizationProvider(
    new ScopePairClaimAuthorizationProvider(verbs, "scope", "::", ignoredScopes: ["openid", "profile"]));

var index = new ScopePairOperationIndex(app, verbs, requireKnownVerbs: true, separator: "::");

index.OperationsFor(new ScopePair("Template", "Manage"));  // every operation Template::Manage satisfies
index.SatisfiedBy(descriptor);                              // every pair that satisfies the operation
```

| Member | Answers |
|---|---|
| `VerbHierarchy.Includes(verb)` | The verbs `verb` includes, transitively, not counting itself: `Manage` gives `Create`, `Read`, `Update`, `Delete` |
| `VerbHierarchy.IncludedIn(verb)` | The verbs that include `verb`, transitively, not counting itself: `Read` gives `Manage` |
| `VerbHierarchy.Contains(verb)` | Whether the hierarchy names `verb`, as a parent (with or without children) or a child |
| `ScopePairOperationIndex.OperationsFor(pair)` | The operations a caller holding `pair` satisfies: those declaring its noun with its verb or a verb it includes. The pair's template is ignored |
| `ScopePairOperationIndex.SatisfiedBy(descriptor)` | The pairs, without templates, any one of which satisfies the operation: each declared pair and the same noun with each verb that includes it |

- **Comparison.** The hierarchy's `StringComparison` compares verbs and, in the index, nouns. The provider overload that takes a hierarchy uses it for all scope text, as `scopeComparison` does for the dictionary constructor, so it must be `Ordinal` or `OrdinalIgnoreCase`.
- **Cycles** are tolerated: the closure stops at a verb already reached, and no verb includes itself.
- **Index contents.** The index is built once, from `app.Operations` and their `OperationAuthorizationFeatureData`, and frozen. An operation that declares no scope pair is in no pair's operations. Resource key templates play no part.
- **Unknown verbs.** By default a declared verb the hierarchy does not name is satisfied only by itself, as the provider treats it. With `requireKnownVerbs: true` the index throws `InvalidOperationException` at construction, listing each operation, noun and verb, so a typo in a `[Resource]` verb fails at startup or in a test rather than making an operation nobody's role reaches.
- **Separator.** Pass the provider's separator as `separator`. The provider matches a scope on `{noun}{separator}{verb}`, so a noun or verb containing the separator is split wherever the scope splits: holding `Template::Admin` + `Read` satisfies a declared `Template` + `Admin::Read`. Given the separator, the index matches the same way. Without it, pairs match on noun and verb as given, which agrees with the provider only while no noun or verb contains the separator.
- The dictionary constructor and `WithCrudVerbHierarchy` are unchanged; they build a `VerbHierarchy` internally.

### `ResourceKeyAuthorizationProvider`

A built-in provider for instance-level authorisation (Symprex/blueprint#80). It decides each scope pair by whether the caller holds a grant covering the pair's resource key, such as "may rename folders under `/Accounts/acc_1`". `ScopePairClaimAuthorizationProvider` checks noun and verb only; register both when you need both, and each must allow.

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint => blueprint
    .AddResourceAuthorizationProvider(ScopePairClaimAuthorizationProvider.WithCrudVerbHierarchy()) // the token's scopes
    .AddResourceKeyAuthorization()                                                                  // the caller's grants
    .AddResourceGrantSource(new ScopePairClaimResourceGrantSource("grant", "::"))
    .AddResourceKeyExpander<FolderKeyExpander>());
```

`AddResourceKeyAuthorization()` registers the provider, a singleton, once however often it is called, and the default `IResourceAccessChecker`, scoped, unless one is registered already. `AddResourceGrantSource<T>()` and `AddResourceKeyExpander<T>()` register scoped; `AddResourceGrantSource(instance)` registers a configured source as a singleton.

`AddResourceAccessChecker()` registers that default `IResourceAccessChecker` alone, on the same terms, without enlisting the provider among those every operation must satisfy. Use it when only an app's own code asks the checker, or to run it beside an existing authoriser before Blueprint enforces, as a migrating app can while it proves the two agree. `AddResourceKeyAuthorization()` calls it.

**Keys and grants.** A `ResourceKey` is a key being asked about: absolute when it starts with `/`, otherwise partial. A `ResourceGrant` is a key held, and is always absolute:
- an exact grant covers its own key alone;
- a grant ending in `/*` covers its base and every key beneath it, at a segment boundary only, so `/Accounts/acc_1/*` covers `/Accounts/acc_1/Folders/f1` and never `/Accounts/acc_12`;
- `/*` alone is the root grant, which covers every absolute key;
- comparison is ordinal, and there is no global key.

**Deciding a request.** In `Execute` and `Link` modes the request is allowed when any scope pair is. For each pair:
1. Its resolved key is demanded, as a `ResourceDemand` of `request.Descriptor` (for a link, the linked operation) and the key.
2. In `Link` mode, when the resource implements `IHaveResourceKeys` and the key is partial, the resource's own key that ends with it is demanded instead. The comparison is case-insensitive, and when several keys match, the last one wins, as in legacy consumers.
3. A partial key goes through the `IResourceKeyExpander`s in registration order, and the first answer that is not `null` is its expansion. When none handles it, the pair is denied with a reason naming the key, and a warning is logged: a grant can only ever cover an absolute key.
4. The grants of every `IResourceGrantSource` are combined, and the pair is allowed when any grant covers any of its keys.

**Refusals.**

| Case | Result |
|------|--------|
| The principal is unauthenticated, or the user context is anonymous | `401`, "Please log in" |
| The user context is not active | `401`, "Your account has been deactivated" |
| A pair has no resource key, or its key resolved empty | That pair is denied |
| No pair is satisfied, or the request has no pairs | `403`, `ResourceKeyAuthorizationProvider.DeniedMessage` |

A caller with no user context at all, as in an app without an `IUserAuthorisationContextFactory`, is judged by grants. Each reason is logged, never written.

**Grant sources.** `IResourceGrantSource.GetGrantsAsync(context, principal, operation, scopePair, ct)` returns the `ResourceGrants` the caller holds. It is given both the operation and the scope pair, so a source keyed by either fits. The built-in `ScopePairClaimResourceGrantSource(claimType, separator)` reads claims of that type whose value is `{resourceKey};{Noun}{separator}{Verb}`, such as `/Accounts/acc_1/*;Folder::Rename`:
- noun and verb match case-insensitively, and no verb implies another;
- only the claims of authenticated identities are read;
- a value without exactly one `;`, for another pair, or whose key does not start with `/` is skipped, never thrown on.

**Expanders.** `IResourceKeyExpander.ExpandAsync(partialKey, context, ct)` returns the absolute keys a partial key stands for, an empty list for a key it handles that identifies nothing (which is then denied), or `null` when the key is not its to expand.

**Keys within keys.** A key or grant an app is given, such as a stored role assignment's, can be held to the part of the hierarchy it belongs in (Symprex/blueprint#129):

| Member | Answers | Example |
|---|---|---|
| `ResourceKey.IsWithin(ancestor)` | Is this key the ancestor or beneath it? | `/Tenants/ten_1/Users/usr_1` is within `/Tenants/ten_1`; `/Tenants/ten_12` is not |
| `ResourceGrant.IsWithin(ancestor)` | Does the grant cover nothing outside the ancestor? | `/Tenants/ten_1/*` is within `/Tenants/ten_1`; `/Tenants/*` and `/*` are not |
| `ResourceKey.TryGetTopLevelPrefix(out prefix)` | Which part of the hierarchy is the key, or a template held as one, in? | `/Tenants/{Id}/Users` gives `/Tenants/`; `/` gives `/`; a partial key gives none |
| `ResourceGrant.Root` | The root grant, `/*` | |
| `ResourceGrant.TryParse(value, out _)` | Is the value absolute, as a grant must be? | |

Each stops at a segment boundary and compares ordinally, as `Covers` does. They replace the `ResourceKeyHelpers` legacy consumers wrote, with two differences: its `IsWithin` compared case-insensitively, and refused any `*` that was not a trailing `/*`, where Blueprint treats such a `*` as literal, so the grant covers only itself.

**Checking access directly.** A handler that must filter by what the caller may do with *another* operation asks its context, which every handler has without injecting anything:

```csharp
public static async Task<FolderListApiResource> HandleAsync(GetFoldersQuery query, ApiOperationContext context)
{
    var tenant = new ResourceKey($"/Tenants/{context.UserAuthorisationContext!.AccountId}");

    var canCreate = await context.CanExecuteAsync<CreateFolderCommand>(tenant);

    // ...
}
```

A handler deriving from `BlueprintApiOperations` asks `this.Context.CanExecuteAsync<T>(key)`. `CanExecuteAsync<T>(key)`, or `CanExecuteAsync(type, key)`, decides as `T`'s own execution would:
- every registered provider is asked, all-of in registration order, in `Execute` mode for `T`'s descriptor;
- each of `T`'s scope pairs *with a template* is given `key` as its resolved key, whatever the template; a pair with none is given no key, as at execution, and `ResourceKeyAuthorizationProvider` refuses it. Any pair may satisfy a provider;
- the providers are given a context for `T`, with no parent, whose `Operation` is a default instance of `T`, so a provider reading the operation's properties sees their defaults. It shares the asking context's caller, `UserAuthorisationContext`, `HttpContext`, `BaseUri` and `Data`. A provider that forwards with that context sends an idempotency key derived from the request's; for a remote check that is a command, see the 4.0.0 entry in the [consumer migration guide](consumer-migration-guide.md#upgrading-to-400);
- the caller is `context.UserPrincipal`; with no authenticated principal it is refused as anonymous (`Authentication`) and no provider is asked;
- with no provider registered it is refused, as the execution would be;
- `context.SkipAuthorisation` does not apply, because the question is about the caller, not this context's execution;
- the `IApiAuthoriser`s are not asked, because they judge an operation instance and there is none.

It returns the `ExecutionAllowed`, so a denial's reason can be logged; never write it to the response. It throws `ArgumentException` when `T` is not an operation of the app, when `T` declares no scope pairs, or when the key is empty.

When the instance is to hand, ask about it instead:

```csharp
var canRename = await context.CanExecuteAsync(new RenameFolderCommand { FolderId = folder.Id });
```

`CanExecuteAsync(operation)` decides *exactly* as that instance's execution would. Each scope pair's template is expanded from the instance and the caller by the same generated expansion as the execution's check, with the same fallbacks, value types and nested paths, and `{Auth.X}` read from `UserAuthorisationContext` and then the principal's claims. The resolver lives in `Blueprint.Runtime.Model`, so a contract assembly that references only that package still compiles. A pair with no template is given no key. The providers are given a nested context whose `Operation` *is* the instance, so a provider that judges by the operation's properties sees the real ones. In every other way it behaves as `CanExecuteAsync<T>(key)`: the same providers, caller, refusals and exceptions, and it also throws `ArgumentNullException` for a null operation. Prefer it wherever a provider reads the operation. Given only a key, such a provider sees a default instance.

The instance is judged **as given**. Execution fills some properties before it authorises: tenant resolution sets an unset `TenantId`, the registered `IPropertyPopulator`s run, a `[FromAuthContext]` property is set from the caller's claims, and an HTTP request is bound. The check does none of this, and it never changes the instance. Set any property that a scope pair's template reads, and that execution would fill, to the value execution would give it. For example, set `TenantId` to the caller's tenant.
- **Left unset**, such a property expands to an empty segment, and the key is matched like any other. It is *not* guaranteed to be refused. With `/accounts/{Auth.AccountId}/widgets/{Id}` and no `Id`, the key is `/accounts/account-9/widgets/`, which the ordinary grant `/accounts/account-9/*` still covers. So the answer is about a different key from the one execution would judge.
- **Set to another value**, it is trusted. Execution would overwrite a `[FromAuthContext]` property from the claims, but the check judges whatever the instance holds. Never build the instance from untrusted input.

A provider that judges by the operation's properties should say so, so that a key-only check fails closed instead of letting it judge a default instance:

```csharp
public sealed class TenantOwnershipProvider : IResourceAuthorizationProvider
{
    public bool ReadsOperation(ApiOperationDescriptor operation) => operation.OperationType.IsAssignableTo(typeof(ITenantOwned));

    public ValueTask<ExecutionAllowed> AuthorizeAsync(...) { /* reads ((ITenantOwned)operationContext.Operation).TenantId */ }
}
```

`ReadsOperation` is optional and defaults to `false`. When any registered provider returns `true` for `T`, `CanExecuteAsync<T>(key)` and `CanExecuteAsync(type, key)` refuse with an `Authorisation` denial that names the provider and points to `CanExecuteAsync(operation)`, and they ask no provider. Execution and `CanExecuteAsync(operation)` ignore it. Return `true` only for the operations whose properties the provider reads, so key-only checks of the others still work. Blueprint's own providers read only the scope pairs and keys, so they never declare it.

`IResourceAccessChecker.HasAccessAsync(context, principal, demand, scopePair, ct)` remains for the narrower question: the decision `ResourceKeyAuthorizationProvider` makes for one pair, without the token's scopes or the authentication checks.

---

## Compile-Time Diagnostics

| Diagnostic | Severity | Description |
|------------|----------|-------------|
| BPAU003 | Error | `[Resource]` or `[FromResource]` combined with `[AllowAnonymous]` |
| BPAU004 | Error | Empty or whitespace noun or verb in `[Resource]` |
| BPAU005 | Error | Both `[Resource]` and `[FromResource]` on the same operation |
| BPAU006 | Error | `[FromResource]` references a type with no `[Resource]` attributes |
| BPAU007 | Error | Unknown token in resource key template |
| BPAU008 | Warning | `[Resource]` or `[FromResource]` on a background task that is not exposed over HTTP and not marked `[MustBeAuthenticated]`: it allows anonymous access, so the declaration is never enforced |
| BPAU009 | Warning | The same noun and verb declared by more than one `[Resource]` on one operation |
| BPAU010 | Warning | A `{Primary:Fallback}` fallback that nothing uses: not on the operation, nor on a linked resource type that lacks the primary |
| BPAU011 | Error | A resource key template token that matches no readable public property of a resource type the operation links from, so a link from it could never be authorised |

The authentication diagnostics, BPAU001 and BPAU002, are listed with the rest in [`diagnostic-reference.md`](diagnostic-reference.md).

---

## Legacy Consumer Migration

### Attribute Mapping

```text
Legacy consumer:                                Blueprint:
────────────────────────────────────────────    ────────────────────────────────────────────
[Resource("Noun", "Verb", "/path/...")]    →    [Resource("Noun", "Verb", "/path/...")]
[FromResource(typeof(X), "/path")]         →    [FromResource(typeof(X), "/path")]
```

The attribute constructors are identical — no code changes required for `[Resource]` and `[FromResource]` declarations.

### Authorization Provider Mapping

```text
Legacy consumer:                                Blueprint:
────────────────────────────────────────────    ────────────────────────────────────────────
ScopeApiAuthoriser : IApiAuthoriser        →    ScopePairClaimAuthorizationProvider
                                                (built-in, or custom IResourceAuthorizationProvider)

ClaimsApiAuthoriser                        →    Generated pipeline code + ResourceKeyAuthorizationProvider
(with LegacyResourceAccessChecker)              (template expansion is compile-time, not runtime)

AuthResourceKeyTemplateExpander            →    ResourceKeyTemplateParser (compile-time)
{Auth:AccountId} expansion                 →    Generated inline string interpolation

ILegacyResourceKeyExpander                 →    IResourceKeyExpander
(hierarchical key expansion)

ILegacyResourceAccessChecker               →    IResourceAccessChecker

ILegacyResourceGrantsHolder                →    IResourceGrantSource, keyed by operation type
```

### User Authorization Context

A legacy consumer's `LegacyUserAuthorisationContext` maps to `IUserAuthorisationContext`:

| Legacy Property | Blueprint Property | Notes |
|---------------|-------------------|-------|
| `Id` | `Id` | Direct match |
| `IdentityId` | `IdentityId` | Direct match |
| `TenantId` | — | App-specific, add to your implementation |
| `PartnerId` | — | App-specific, add to your implementation |
| `Email` | `Email` | Direct match |
| `Name` | `Name` | Direct match |
| `AccountId` | `AccountId` | Direct match (`TenantId ?? PartnerId ?? "Symprex"`) |
| `RoleGroup` | — | App-specific |
| `AssignedRoles` | — | App-specific |
| `AssignedScopePairs` | — | App-specific |
| `IsActive` | `IsActive` | Direct match |
| `IsAnonymous` | `IsAnonymous` | Direct match |

### Full Legacy-Consumer Authorization Provider Example

The recommended approach uses the `WithCrudVerbHierarchy` factory method, which pre-configures the
standard CRUD verb hierarchy (`Manage → [Create, Read, Update, Delete]`):

```csharp
// In Startup.ConfigureServices() — preferred factory approach
services.AddBlueprintApi<PortalBlueprintApp, PortalBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider(
        ScopePairClaimAuthorizationProvider.WithCrudVerbHierarchy(
            separator: "::",              // the legacy consumer uses :: as the scope separator
            legacyScopeMapper: null,
            allowWhenNoScopeClaims: true,  // the legacy consumer grants full access when no restrictive scopes
            additionalIgnoredScopes:
            [
                "Contoso.ReadWrite.All",
                "ContosoReadWrite",
                "ContosoAdmin.ReadWrite.All",
                "ContosoAdmin.ReadWrite",
                "ContosoPartner.ReadWrite",
            ]));
});
```

Alternatively, subclass for app-specific overrides:

```csharp
public class ContosoAuthorizationProvider : ScopePairClaimAuthorizationProvider
{
    public ContosoAuthorizationProvider()
        : base(
            scopeClaimType: "scope",
            separator: "::",
            ignoredScopes:
            [
                "openid", "profile", "email", "offline_access",
                "Contoso.ReadWrite.All",
                "ContosoReadWrite",
            ],
            verbInclusions: new Dictionary<string, string[]>
            {
                ["Manage"] = ["Create", "Read", "Update", "Delete"],
            },
            allowWhenNoScopeClaims: true)
    {
    }
}
```

### What the Consumer Keeps Owning

These remain consumer-level concerns:

- **`LegacyUserAuthorisationContext`** — the consumer's implementation of `IUserAuthorisationContext` with app-specific properties
- **Grants and key expanders** — the builder of each user's per-operation grants, supplied as an `IResourceGrantSource`, and the expanders (Tenant, Folder, FieldDefinition), supplied as `IResourceKeyExpander`s. The matching is `ResourceKeyAuthorizationProvider`'s
- **Role-based convenience helpers** — `AuthenticateAsTenantAdministrator`, `AuthenticateAsPartnerUser`, etc. stay in the consumer's test helpers

### What Blueprint Handles at Compile Time

- Static `ScopePair[]` arrays per operation (zero allocation)
- Template token validation (BPAU diagnostics for invalid tokens)
- Direct property access for template expansion (no reflection)
- Authentication requirement inference from `[Resource]`
- Conflict detection (`[Resource]` + `[AllowAnonymous]`)
- `[FromResource]` scope pair inheritance resolution

---

## Performance Characteristics

| Aspect | Implementation | Cost |
|--------|---------------|------|
| Scope pair storage | `static readonly ScopePair[]` per operation | Zero per-request allocation |
| Template expansion | Inline string interpolation | One string allocation per template per request |
| Scope matching | Span-based ordinal comparison | Zero allocation per comparison |
| Ignored scope check | `FrozenSet<string>` lookup | O(1) per claim |
| Verb hierarchy | `VerbHierarchy`, a `FrozenDictionary` of each verb's transitive parents | O(1) lookup + array scan |
| Provider resolution | Resolved at startup via `PipelineServices` | Zero per-request cost |
