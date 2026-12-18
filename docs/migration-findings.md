# Legacy Blueprint → Blueprint Source-Gen: Migration Findings

> Living reference for migrating a large legacy Blueprint consumer ("the consumer" below).
> This version keeps the quick-reference tables, removes session history, and consolidates duplicate findings by domain.

## Status Summary

| Area | Status | Notes |
|------|--------|-------|
| Compile-time proof | ✅ Done | `.scratch/legacy-proof/` compiles all 16 services, ~200+ ops (Analytics, EventStore, Templates, Generation, Outlook, VCard, ETA, Billing, Subscriptions, Microsoft365, Import, Partners, Identity, Admin, Portal) |
| Authorization model | ✅ Verified | 349 `[Resource]` usages and 158 `[FromResource]` usages map directly to source-gen Blueprint |
| Scope-pair provider | ✅ Done | `ScopePairClaimAuthorizationProvider` now matches the consumer (`"::"`, CRUD hierarchy, ignored scopes, `allowWhenNoScopeClaims`) |
| Claims-based auth removal | ✅ Done | Legacy claims-only authorization layer was removed; resource-based auth is the only path |
| First-class tenancy | ✅ Done | `TenantModule` replaces runtime tenant population at compile time |
| TenantId binding | ✅ Done | A `TenantId` is bound from the request and published like any other property, as legacy did; `[FromAuthContext]` takes it from the claims alone |
| Caller-named tenant | ✅ Done | `TenantModule` fills `TenantId` only for an authenticated caller who left it unset (as legacy `SetTenantMiddleware` did); refusing another tenant is the authorisers' job, as it was |
| Testing host/executor parity | ✅ Verified | `BlueprintTestHost.ExecuteAsync()` maps 1:1 to legacy `TestApiOperationExecutor.ExecuteAsync()` |
| Fixture/factory compatibility shims | ✅ Done | `BlueprintTestFixture`, factory, auth, bus, task, and Marten helpers cover legacy-style test APIs |
| OpenAPI base shape | ✅ Verified | `operationId`, tags, `x-links`, enum metadata, request/response `$ref`, and error schemas match the consumer's expectations |
| TypeScript generation hard gate | ✅ Analysed | The consumer uses custom Handlebars generators in admin/portal/partners; required compatibility flags are known |
| OpenAPI well-known endpoints | ✅ Done | `/.well-known/openapi` (RFC 9264) and `/.well-known/api-catalog` (RFC 9727) are built in |
| Serialization | ✅ Done | STJ pipeline, NodaTime support, ResourceEvent envelope fixes, and serializer-context wiring are complete |
| Marten integration | ✅ Done | `IUnitOfWork`, scoped tenant sessions, and outbox support are in place |
| Rebus integration | ✅ Done | Auto-detecting modules, transaction scope, subscriptions, and handler discovery are ready |
| Hangfire integration | ✅ Done | Schedule providers, recurring tasks, and queue selection are supported; the consumer keeps custom partitioned storage/admin ops |
| HTTP client / gateway support | ✅ Done | `CallOptions`, JWT forwarding, `StatusCodeResult`, `PlainTextResult`, `ProxyResult`, and timeout mapping are supported |
| Handler discovery | ✅ Verified | Inline `Invoke`/`InvokeAsync`/`Handle`/`HandleAsync` plus external handler classes all work |
| BlueprintApiOperations base class | ✅ Verified | `Context`, `Identity`, `Logger`, `CancellationToken`, `HttpContext`, `HttpRequest`, and `HttpResponse` map directly |
| ResourceEvent contract | ✅ Verified | Both `ResourceEvent<T>` (legacy, 253 of the consumer's operations) and `ResourceEventResult<T>` (new) are supported by the source generator — zero-churn on return types |
| Compile-time diagnostics | ✅ Done | Auth, property ownership, HTTP, link, validation, result, and serializer diagnostics cover the migration surface |
| ApiExceptionFactory resolution | ✅ Done | Field references (e.g. `CommonApiExceptions.NotFound`) resolved via semantic model; no BP010 warnings for the consumer's pattern |
| BP001 ApiResource partial | ✅ Done | Downgraded from Error to Warning; non-partial resources work with virtual `Object` fallback |
| Codemod run | ⚠️ Figures superseded 2026-09-17 | Original run found 10 BPMIG diagnostics across 158 projects; a fresh scan against 162 projects found 15 emitted IDs (BPMIG202 stays disabled) and 3,795 instances, including two IDs — BPMIG203, BPMIG402 — this run did not cover. See "Codemod Results" below; the scan baseline is kept in the consumer's own repository |
| Pipeline helper extraction | ✅ Done | JSON, auth, validation, UoW, outbox, HATEOAS, and audit steps are centralized in `PipelineHelpers` |
| Runtime hot-path optimization | ✅ Done | Binding helpers, async fast-paths, pre-sized collections, cached API catalog, and auth structs reduce overhead |
| Benchmarks and load tests | ✅ Done | 7 benchmark classes, 7 auth benchmark scenarios, and 9 NBomber scenarios documented |
| Profiling guide | ✅ Done | `docs/performance-profiling.md` is the source of truth for deeper profiling workflow |
| AOT/trim analyzer compliance | ✅ Done | Both `Blueprint.Runtime.Model` and `Blueprint.Runtime` pass `EnableTrimAnalyzer=true` and `EnableAotAnalyzer=true` with 0 warnings |
| IParsable culture correctness | ✅ Done | Generated `TryParse` calls use `CultureInfo.InvariantCulture` (not `null`) matching `TypeDescriptor.ConvertFromInvariantString` semantics |
| BPPO011 AOT migration warning | ✅ Done | Upgraded from Info to Warning; types with only `[TypeConverter]` (no `IParsable<T>`) now emit a build warning guiding migration |

## Consumer Scale

| Metric | Count / Note |
|--------|--------------|
| Total projects | ~158 |
| Blueprint-consuming services | 16+ services; later full-service inventories counted 18 service hosts |
| SMTP subsystem | 59 projects; excluded from Blueprint migration scope |
| Operations (HTTP-focused, authoritative) | ~540 (294 commands + 246 queries); repo-wide count including non-HTTP is 632 |
| `[Resource(...)]` usages | 349 |
| `[FromResource(...)]` usages | 158 |
| Unique nouns in active use | 81; the consumer also defines 96 noun constants |
| Operations using `ApiId` | 530 |
| `TenantId` properties | 281 auto-populated in migration-focused audits; 354 total `TenantId` occurrences across broader scans |
| Services using `SetTenantMiddleware` | 9/18 in the full service inventory |
| Services using Marten | 12/18 |
| Services using Rebus | 17/18 |
| Services using HATEOAS links | 5/18 |
| Gateway projects | 5 |
| `IHandleMessages<T>` handlers | 68 confirmed in the full service scan; earlier spot audits reported ~70–85+ |
| Recurring scheduler implementations | ~16 |
| Committed `openapi.json` files | 21 |
| Consumer test projects | 42 total; many are SMTP or legacy-framework tests rather than migration-critical HTTP tests |
| Proof-project generated files | 183 (63 Blueprint + 120 STJ) |
| Estimated pipeline IL savings | ~25,000+ lines across the ~540 HTTP operation set |

> Count discrepancies in the original file came from different audit scopes. This rewrite keeps both numbers where they were materially different and explains the scope change.

## Authorization

### Resource attributes and compatibility
The consumer uses resource-based authorization almost exclusively. The migration surface is stable: 349 operations use `[Resource(noun, verb, resourceKeyTemplate)]`, 158 use `[FromResource(typeof(X), template)]`, and the new Blueprint keeps those shapes unchanged apart from namespace updates. `[AllowAnonymous]` is already supported for 57+ operations, `[MustBeAuthenticated]` is unchanged, and there is no `Permission` / `PermissionFor` branch to preserve because source-gen Blueprint is intentionally resource-only.

| Authorization inventory | Count / note |
|---|---|
| `[Resource(...)]` usages | 349 |
| `[FromResource(...)]` usages | 158 |
| Unique nouns in active use | 81 |
| Consumer noun constants defined | 96 |
| Most common template | `/Tenants/{TenantId}` (~115 usages) |
| Auth-context template | `/Tenants/{Auth.AccountId}` (~70 usages, migrated from `{Auth:AccountId}`) |
| Multi-resource operations | ~20 OR-logic authorization cases |
| Anonymous HTTP operations | 57+ |

### Scope-pair provider and legacy defaults
`ScopePairClaimAuthorizationProvider` is the direct replacement for the legacy `ScopeApiAuthoriser`. The critical compatibility details are now baked in: the consumer uses `"::"` as the separator, `Manage` expands to `Create/Read/Update/Delete`, and the provider exposes `allowWhenNoScopeClaims: true` for the consumer’s “no scopes means full access” model. The implementation also preserves the ignored-scope behavior for `Contoso.ReadWrite.All`, `ContosoReadWrite`, `ContosoAdmin.ReadWrite.All`, `ContosoAdmin.ReadWrite`, and `ContosoPartner.ReadWrite`.

```csharp
blueprint.AddResourceAuthorizationProvider(
    ScopePairClaimAuthorizationProvider.WithCrudVerbHierarchy(
        separator: "::",
        legacyScopeMapper: ContosoLegacyScopeMapper.Map,
        allowWhenNoScopeClaims: true,
        additionalIgnoredScopes:
        [
            "Contoso.ReadWrite.All",
            "ContosoReadWrite",
            "ContosoAdmin.ReadWrite.All",
            "ContosoAdmin.ReadWrite",
            "ContosoPartner.ReadWrite",
        ]));
```

### Auth-path performance work
The auth hot path was de-duplicated and optimized for the consumer's scale. `ScopePair` and `ResolvedScopePair` are now `readonly record struct`s, single-scope operations use a zero-allocation `SingleItemList<T>` enumerator, `MatchesScopePair` uses span-based comparison, and cached `Task<bool>` results remove repeated `Task.FromResult` allocations. Separate auth benchmarks now cover exact match, hierarchy match, multi-scope scans, failure, and the consumer-specific `allowWhenNoScopeClaims` fast path.

### Template expansion and compile-time validation
Blueprint's `ResourceKeyTemplateParser` now covers the legacy token surface without reflection or regex. The template syntax is unified:
- **Dot (.) = property path navigation** — `{Auth.AccountId}`, `{TenantId.Value}`, `{Auth.Id}`
- **Colon (:) = fallback** — `{TenantId:PartnerId}`, `{Id:IdentityId}`, `{Auth.AccountId:TenantId}`

The old `{Auth:X}` special-case syntax has been replaced by `{Auth.X}` dot-notation. "Auth" is simply a well-known first segment that routes resolution to the authorization context. This means:
- `{Auth.AccountId}`, `{Auth.Id}`, `{Auth.IdentityId}`, `{Auth.Email}`, `{Auth.Name}` resolve from the user auth context
- The consumer's `AccountId = TenantId ?? PartnerId ?? "Symprex"` rule is preserved via `IUserAuthorisationContext`
- Cross-domain fallback works naturally: `{Auth.AccountId:TenantId}` (try auth, fallback to operation property)
- Property tokens such as `{Id}` are rendered as inline interpolation, value types use `.ToString()`
- Invalid property references fail at compile time via `BPAU004`/`BPAU007`
- Link templates support fallback too: `{UserTenantId:TenantId}` tries primary, then alternate on resource

The consumer's custom runtime expanders (`AuthResourceKeyTemplateExpander`, `PropertyResourceKeyTemplateExpander`) have been replaced by Blueprint's built-in `ResourceKeyTemplateExpander` which handles all syntax uniformly with compiled property accessor caching.

### Context loading and consumer-owned auth concerns
Blueprint’s `IUserAuthorisationContext` is a 1:1 fit for the consumer’s context shape: `IsActive`, `IsAnonymous`, `Id`, `IdentityId`, `AccountId`, `Email`, `Name`, and `PopulateMetadata` all carry over directly. Consumer-specific JWT parsing stays consumer-owned: `ContosoUserAuthorisationContextFactory`, `IContosoResourceKeyExpander`, `IRoleToApiOperationMapper`, legacy scope remapping, role-group expansion, and wildcard resource-key behavior remain consumer concerns because they encode domain rules rather than Blueprint framework behavior.

### JWT claim inventory
The migration only needs the framework to pass through the claims the consumer already uses. The important claim set is: `scope` (`Noun::Verb`), `sub`, `ContosoTenantId`, `ContosoPartnerId`, `ContosoIdentityId`, `ContosoRoleGroup`, `ContosoAssignedRole`, and `ContosoAssignedScopePair`. Blueprint now documents the recommended registration pattern for such a consumer in `docs/authorization.md`, including the correct `"::"` separator and the full ignored-scope list.

| Claim / concept | Consumer meaning | Blueprint seam |
|---|---|---|
| `scope` | Direct API authorization in `Noun::Verb` form | `ScopePairClaimAuthorizationProvider` |
| `ContosoTenantId` / `ContosoPartnerId` | Tenant/partner context and `AccountId` derivation | `IUserAuthorisationContext` + tenant resolver |
| `ContosoIdentityId` | Internal identity tracking | `IUserAuthorisationContext.IdentityId` |
| `ContosoRoleGroup` / `ContosoAssignedRole` | Consumer role-group expansion | Consumer-owned auth-context factory / helpers |
| `ContosoAssignedScopePair` | Direct scope grants | Parsed into scope-pair authorization |
| AccountId fallback | `TenantId ?? PartnerId ?? "Symprex"` | `{Auth.AccountId}` template expansion (dot-notation) |

### What stays consumer-owned in authorization
Some auth pieces should remain explicitly outside Blueprint so the migration does not overreach. `ContosoUserAuthorisationContextFactory` keeps parsing consumer-specific claims, `IContosoResourceKeyExpander` keeps handling hierarchical resource expansion, and `IRoleToApiOperationMapper` continues to power role-to-operation UI/reporting because it is a presentation concern that already reads `[Resource]` metadata directly.

| Consumer-owned auth concern | Why it stays outside Blueprint |
|---|---|
| `ContosoUserAuthorisationContextFactory` | Parses consumer-specific JWT claims and account derivation rules |
| `IContosoResourceKeyExpander` | Encodes consumer-specific hierarchical resource expansion |
| Legacy scope mapper | Knows consumer-specific scope renames and migration behavior |
| Role/group expansion helpers | Reflect the consumer's product-role semantics, not framework semantics |
| `IRoleToApiOperationMapper` | Drives UI/reporting over operation metadata rather than pipeline execution |

### Authorization audit notes worth preserving
The deeper audits all reached the same practical conclusion even when they used different wording: the consumer’s auth model is already a Blueprint-shaped model. There are no migration-blocking permission systems hiding behind the old runtime, the verb hierarchy matches exactly, wildcard expansion remains consumer-owned, and the outstanding work is registration plus context loading rather than attribute or handler rewrites.

## Tenancy

### `SetTenantMiddleware` → `TenantModule`
The consumer’s legacy `SetTenantMiddleware` did four things: read the tenant claim, set the ambient tenant accessor, enrich Serilog diagnostic context, and populate `operation.TenantId` when possible. The compile-time `TenantModule` now replaces the first, second, and fourth pieces without reflection. Serilog enrichment is intentionally left as ordinary ASP.NET Core middleware because it is logging infrastructure, not operation-planning logic.

### Tenant ownership rules and spoofing prevention
A `TenantId` is bound from the request (route, query string or body) and published in the OpenAPI document like any other property, as legacy Blueprint bound it. `TenantModule` then fills it from the ambient tenant only when the caller is authenticated and the request left it unset, as the legacy `SetTenantMiddleware` did: "we will NOT override any existing data because we want the auth system to ensure correct responses if the user does not have access to the tenant". A caller-named tenant is therefore refused by the authorisers, not ignored. Up to v1.0.2 a non-route `TenantId` was classified `AuthContext` and never read from the request, which broke callers that name a tenant (an admin app asking a tenant-facing app about a tenant); v1.0.3 restores legacy's binding. `[FromAuthContext]` still takes a `TenantId` from the claims alone.

### Binding support for real consumer types
Tenant auto-population is no longer limited to `string`. The generated code now supports `string`, `IParsable<T>`, `TryParse`, and `[TypeConverter]` types, which matters because the consumer commonly uses `ApiId` for `TenantId`. Legacy's `SetTenantMiddleware` filled only an `ApiId` or `ApiId?` that was writable and not init-only, so an app root that ran it declares `[BlueprintAppTenancy(TenantIdType = typeof(ApiId))]`, and a `string` `TenantId` the request leaves out stays null there, as it did. An init-only `TenantId` is never filled. A minimal resolver is enough for the migration:

```csharp
public sealed class ContosoTenantResolver : ITenantResolver
{
    public string? ResolveTenantId(ClaimsPrincipal? principal)
        => principal?.FindFirst("ContosoTenantId")?.Value;
}
```

### What is and is not tenant-populated
The consumer's property-population story is much narrower than the duplicated notes implied. There is no custom `IPropertyPopulator` layer to port: the meaningful custom behavior is only `TenantId`. `PartnerId` (~35–40 properties, depending on scope) and `UserId` (~8 properties) are route/body-bound rather than tenant-populated, so the regular property-ownership rules already cover them. This is why compile-time `TenantModule` + `PropertyOwnershipModule` replace the consumer's entire populator story rather than merely part of it.

### Ambient tenancy and persistence
The consumer’s `ICurrentTenantAccessor` pattern maps directly to Blueprint `ITenantAccessor`, and the wider tenant model stays consumer-owned. Marten conjoined tenancy (`TenancyStyle.Conjoined`, `IHaveTenantId`, `store.IdentitySession(tenantId)`), the consumer’s tenant-specific auth-resource expansion, and message-body tenant propagation all remain application concerns layered on top of Blueprint’s ambient tenant seam.

### Practical migration note
The tenancy migration is small but important: register an `ITenantResolver`, keep any tenant-aware logging middleware, let `TenantModule` set the accessor and operation property, declare `[BlueprintAppTenancy(TenantIdType = typeof(ApiId))]` on each app root that ran `SetTenantMiddleware`, and remove legacy `SetTenantMiddleware` registrations from services that previously added it. Key facts: 9/18 services use `SetTenantMiddleware`, 281 operations have auto-populated `TenantId`, and `PartnerId`/`UserId` are ordinary route/body inputs not requiring middleware.

## Testing

### Corrected primary test pattern
The most important testing correction is that the consumer’s real migration path is `TestApiOperationExecutor.ExecuteAsync()` → `BlueprintTestHost.ExecuteAsync()`. Earlier notes over-emphasized fixture/factory APIs; the later audit showed the dominant legacy pattern is executor-style operation execution, HTTP context creation, and optional per-call auth configuration. That is good news because the core execution shape maps 1:1.

### Fixture/factory compatibility surface
Blueprint.Testing still added a broad legacy-friendly convenience surface because it reduces churn in mixed or future migrations. `BlueprintTestFixtureFactory<TApp, TExec>`, `BlueprintTestFixture<TApp, TExec>`, `QueryAsync`, `CommandAsync`, `BackgroundTaskAsync`, `MessageAsync(retryAttempts)`, `RunAllPublishedMessagesAsync`, and `RunAndConsumeAllPublishedMessagesAsync` all exist and intentionally mirror the older fixture-centric style.

| Legacy pattern | Blueprint equivalent | Notes |
|---|---|---|
| `TestApiOperationExecutor.ExecuteAsync(op)` | `BlueprintTestHost.ExecuteAsync(op)` | Primary 1:1 mapping |
| `CreateStandalone(...)` | `BlueprintTestHostBuilder<TApp,TExec>.Create().Build()` | Standalone host |
| `CreateHttp(...)` | `BlueprintTestHostBuilder<TApp,TExec>.Create().BuildHttp()` | HTTP-enabled host |
| `fixture.QueryAsync<T>(query)` | `fixture.QueryAsync<T>(query)` | Convenience shim |
| `fixture.CommandAsync<T>(cmd)` | `fixture.CommandAsync<T>(cmd)` | Convenience shim |
| `fixture.BackgroundTaskAsync(task)` | `fixture.BackgroundTaskAsync(task)` | Clears auth, like legacy |
| `fixture.MessageAsync(msg, retryAttempts)` | `fixture.MessageAsync(msg, retryAttempts)` | Retry support preserved |
| `Authentication.Set / As / MakeAnonymous / AsAnonymous` | Same names on `TestAuthenticationManager` | API-compatible |
| `fixture.Bus` / `fixture.Tasks` | Same properties | `Bus` aliases `Messages` |
| `GetOptions<T>()` / `GetServiceAs<S,I>()` | Same helper shape | Safe test-double access |

### Auth, bus, and background-task helpers
The compatibility work intentionally kept the small ergonomic details that matter in large test suites. `BlueprintTestFixture.Bus` aliases `Messages`, `TestMessageCollector.Should()` returns `this` so FluentAssertions chains read like the legacy FakeBus helpers, `BackgroundTaskCollector.All` combines enqueued and scheduled work, and `WrapConfigureAnonymous` now uses a cached no-op delegate so anonymous task/message tests do not allocate a closure per execution.

### Exception and assertion behavior
`BlueprintTestHost.ExecuteAsync<T>` rethrows original exceptions using `ExceptionDispatchInfo`, so legacy-style exception assertions still work without wrapper surprises. `BlueprintTestExecutionException` carries `ValidationErrors` and `IsValidationFailure`, the bus collector exposes `HavePublishedSingle<T>()`, `HavePublished<T>()`, `NotHavePublished<T>()`, `HaveSent<T>()`, and `HavePublishedAny<T>()`, and `BackgroundTaskAsync` / `MessageAsync` clear auth automatically to preserve legacy semantics.

### Marten testing helpers and consumer-owned helpers
`Blueprint.Testing.Marten` now provides `WithDatabaseAsync` overloads, `LoadFromDatabaseAsync`, `AllAsync`, and `AllIncludingDeletedAsync`, which cover the common legacy per-tenant session patterns. The truly domain-specific helpers remain in the consumer: `AuthenticateAsTenantAdministrator`, partner/tenant user factories, signup/login flows, `ApiFixtureDbExtensions`, and any helpers that know the consumer's claim types, role groups, or tenancy key conventions.

### Testing scale and migration risk
The consumer's repository has 42 test projects, but many are SMTP-specific or legacy. Approximate API-surface scan: ~3,000 `CommandAsync<T>`, ~2,200 `QueryAsync<T>`, ~230 `MessageAsync(...)`, ~750 bus assertions, ~1,500 `Authentication.As(...)`, ~100 background-task assertions. `ExecuteAsync(...)` is the primary test path; `CommandAsync`/`QueryAsync` are kept as convenience shims. Migration cost is in factory/host setup, not assertion rewrites.

### What remains consumer-owned in tests
Claim-building helpers such as `AuthenticateAsTenantAdministrator`, user-signup/login flows, tenant-aware Marten extensions, and any helpers that assume the consumer's role names or claim types stay in the consumer's test projects. Blueprint.Testing is deliberately assertion-library-agnostic and identity-model-agnostic.
## OpenAPI / TypeScript

### OpenAPI shape: what must match
The migration gate is not NSwag compatibility; it is raw OpenAPI JSON compatibility with the consumer’s custom Handlebars generators. The good news is that the critical shape already matches: `operationId` is formed as legacy formed it (`Query`/`Command` removed anywhere, then legacy's acronym-folding PascalCasing, so `GetVCardConfigurationQuery` is `GetvCardConfiguration`), tags come from the last namespace segment, `x-links` uses `{ rel, operationId, method }`, `x-enumNames` is emitted, request and response bodies use `$ref` to component schemas, and nullable properties stay in OpenAPI 3.0-style `nullable: true` form.

| Aspect | Legacy / NSwag | Blueprint source-gen | Migration note |
|--------|---------------------|----------------------|----------------|
| OpenAPI version | `3.0.0` | `3.0.4` by default | Set `OpenApiVersion = "3.0.0"` if tooling demands it |
| `operationId` | Class name without `Query`/`Command`, legacy-PascalCased (`GetvCardConfiguration`) | Same | Required by TS generator and the consumer's route guards |
| Tags | Last namespace segment | Same | Verified against the admin and portal apps' tag inventories |
| `x-links` | Present on schemas | Same structure | Required for HATEOAS client methods |
| Enum metadata | `x-enumNames` | `x-enumNames` + `x-enum-varnames` | Superset |
| Request body schema | Direct or `$ref` | `$ref` to components | Compatible |
| Response schema | Usually `200` | Semantic `2xx` + optional synthetic `200` | Requires flag for TS return types |
| Error content-type | Negotiated: `application/json` with no `Accept` or `*/*` | `application/problem+json` by default | Wire: `BlueprintHttpOptions.NegotiateErrorContentType`; document: `UsePlainJsonForErrorResponses` |
| Generic schema naming | `TypeOfArg` pattern | Same after fixes | Critical for TS generation |
| `additionalProperties: false` | Present on object schemas | Present after fix | Needed for strict TS schemas |

### The required compatibility flags
The consumer’s TypeScript generator hardcodes `responses["200"]` when determining the success return type, so migrated services that return semantic `201` / `202` / `204` responses need the compatibility alias. For legacy error content-type compatibility, keep plain JSON errors enabled when the downstream frontend assumes them.

```csharp
app.MapBlueprintApi<App, AppExecutor>(
    configureOpenApi: o =>
    {
        o.OpenApiVersion = "3.0.0";                 // only if older tooling requires it
        o.UseStatus200ForSuccessResponses = true;   // hard gate for legacy TS generators
        o.UsePlainJsonForErrorResponses = true;     // when legacy clients expect application/json
    });
```

### The consumer’s actual TypeScript generation architecture
All three frontend apps (`admin`, `portal`, `partners`) use custom Handlebars generators, not NSwag. Each app has `api.handlebars`, `apiInner.handlebars`, `model.handlebars`, and `index.handlebars` under `frontend/apps/{app}/src/openapi/generator/`, driven by `index.mts`. The generator reads committed `Spec/openapi.json` files from disk, emits `api.ts` with model classes, AJV schemas, RTTI metadata, HATEOAS helpers, `setData()` constructors, and per-tag API classes, and is run through `npm run openapi`.

| Frontend app | Spec source | Generated output |
|---|---|---|
| admin | `src/Apps/Admin/.../Spec/openapi.json` | `frontend/apps/admin/src/openapi/api.ts` |
| portal | `src/Apps/Portal/.../Spec/openapi.json` | `frontend/apps/portal/src/openapi/api.ts` |
| partners | `src/Apps/Partners/.../Spec/openapi.json` | `frontend/apps/partners/src/openapi/api.ts` |

| Template / helper | Purpose |
|---|---|
| `api.handlebars` | Top-level `api.ts` generation |
| `apiInner.handlebars` | Per-tag API classes |
| `model.handlebars` | Model/resource classes and enum metadata |
| `index.handlebars` | Entry-point generation |
| `pathGenerator` | URL/path construction |
| `ajvSchema` | AJV schema emission |
| `withOperation` | Links `operationId` back to operation metadata |
| `camelcase` / `requiresRtti` | Naming + RTTI generation helpers |

| Generator input | Why it matters |
|---|---|
| `operationId` | Becomes method names in generated API classes |
| `tags` | Groups operations into API classes |
| `responses["200"]` | Drives the success return-type inference |
| `x-links` | Generates typed HATEOAS helper methods and `can*` guards |
| `x-enumNames` | Preserves enum names for client-side model generation |
| Request-body schema | Distinguishes payload methods from parameter-only methods |
| Full component schemas | Feeds AJV validation and RTTI metadata |

### Tag and document inventory
The legacy and new tag algorithms are identical, which matters because tag changes rename generated API classes. Detailed audits found 25 unique tags in the admin app, 42 in the portal app, and the same “last namespace segment” rule in both systems. The repo also has 21 committed `openapi.json` files, so spec diffing is a normal part of the consumer's development workflow rather than a one-off migration exercise.

### Response-shape notes that are easy to lose
The TypeScript generator does not care about everything in the document equally. It ignores property-title trivia, tolerates empty-description omission, and does not require OpenAPI 3.1 features, but it does care about body-bearing `200` responses, `nullable: true`, named component schemas such as `ResourceEventOfFoo`, and stable schema-key shortening. Keeping those items explicit prevents re-introducing the same compatibility discussions later.

### Concrete schema and document fixes already applied
The long duplicate trail in the original document all collapsed to the same cluster of OpenAPI fixes. Generic component names now use the `TypeOfArg` pattern correctly, generic responses now point at the right `$ref`, `ResourceEventOf{T}` is emitted as a named component instead of being inlined incorrectly, enum-valued body and response properties render as `oneOf: [{ $ref: ... }]`, and `additionalProperties: false` is emitted for object schemas with declared properties. The renderer also handles `[JsonExtensionData]`, `Dictionary<string, string[]>`, RFC-compliant `ProblemDetails` `type`/`title`, the `Link` schema component, and request-body `$ref` emission.

| OpenAPI fix cluster | Why it mattered |
|---|---|
| Generic schema key normalization | Prevented malformed keys such as truncated generic names |
| Generic response `$ref` projection | Stopped body schemas disappearing from responses |
| `ResourceEventOf{T}` named components | Kept TS generators aligned with the real HTTP envelope |
| Enum component refs | Avoided inline enum duplication and preserved stable client codegen |
| `additionalProperties: false` | Preserved strict typed-object generation in frontend models |
| Request-body `$ref` rendering | Matched the way the consumer’s generator already resolves schema references |

### NodaTime, tags, and other shape-sensitive details
OpenAPI projection now recognizes eight NodaTime types without adding a NodaTime package dependency to the runtime library. `Instant`, `OffsetDateTime`, `ZonedDateTime`, and `LocalDateTime` map to `string/date-time`; `LocalDate` to `string/date`; `LocalTime` to `string/time`; and `Duration`, `Period`, and `Offset` to `string/duration`. Tag derivation remains identical to the legacy code (`namespace.Split('.').Last()`), which produced 25 unique tags in the admin app and 42 in the portal app during the detailed audits.

### `$links`, link metadata, and HATEOAS expectations
The TypeScript templates depend on both the `$links` payload property and the `x-links` OpenAPI extension. Blueprint now provides both in the same shape the consumer expects: `$links` is serialized from `ApiResource.Links`, `x-links` lists non-self links as `{ rel, operationId, method }`, and the `Link` component schema exposes `href` plus nullable `type`. That is enough for the existing templates to generate `can{Operation}` guards and typed link-following methods without a frontend rewrite.

### Disk export and well-known endpoints
The new runtime serves the document at `/.well-known/openapi` and the API catalog at `/.well-known/api-catalog`, and it also supports the legacy-friendly disk export workflow through `host.OutputOpenApi()`. That mirrors the committed-spec pattern already used in the consumer's repository, where 21 `openapi.json` files are checked in under service `Spec/` folders and treated as generator inputs for the frontends.

### Known differences that are real but manageable
A few differences are real and should stay visible in the migration notes because they affect consumers. The TypeScript generator only reads `responses["200"]`, which is why the synthetic success alias matters. Query-string generation in new Blueprint-generated HTTP client extensions uses camelCase property names instead of PascalCase (the change only affects code using the new generated client, not hand-built URLs that already use the correct casing), so any frontend code that hand-builds URLs needs to be updated. Property-title emission and empty-description omission may produce diffs, but the templates do not depend on those fields.


### Representative tag inventories
The detailed tag inventories are worth preserving because tag changes rename generated API classes. The admin app’s 25-tag set included areas such as Accounts, Authorisation, BusQueues, Config, Import, Invoices, Microsoft365, PartnerUsers, Tenants, TenantUsers, and TransactionalEmail. The portal app’s 42-tag set expanded that list with areas such as Analytics, Campaigns, Dashboard, ExchangeTransportAgent, Folders, Outlook, Roles, Rules, Search, Signatures, Surveys, Sync, Templates, Users, and VCard.

### Verification workflow per migrated service
The final migration gate remains a per-service spec and client diff. Generate the new OpenAPI document, compare it with the committed baseline, run the existing Handlebars generator unchanged, and inspect the resulting `api.ts` diff rather than assuming theoretical compatibility is enough.

```bash
curl http://localhost:5000/.well-known/openapi.json > openapi-new.json
diff src/Apps/Portal/.../Spec/openapi.json openapi-new.json
cd frontend/apps/portal
npm run openapi -- ../../../openapi-new.json
diff src/openapi/api.ts src/openapi/api.ts.bak
```

## Serialization

### Consumer JSON baseline
The consumer already uses `System.Text.Json` for HTTP payloads and keeps Newtonsoft.Json only for Marten persistence. The important baseline settings are camelCase naming, case-insensitive property lookup, `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`, `JsonStringEnumConverter`, and NodaTime configuration through `ConfigureForNodaTime(DateTimeZoneProviders.Tzdb)`. It also carries a small set of application-owned converters such as `ApiId`, `FolderReference`, `Role`, `ObjectValue`, `BigInteger`, and `ProblemDetails`.

### Serializer-context wiring and the read-only options fix
Blueprint’s `ConfigureJson()` and serializer-context flow now matches what migrated services need. A key bug was fixed in `ApplySerializerOptions`: the runtime no longer freezes shared `JsonSerializerOptions` prematurely when building the context, and instead creates the context from a copy while composing resolvers safely. One operational gotcha remains worth keeping in this doc: do not build or consume a serializer context from app JSON options before `MapBlueprintApi`, because the options become read-only once the app pipeline is locked.

### Handler and ResourceEvent migration pattern

**This is the highest-churn migration step**, affecting ~254 ICommand operations and all handler files.

**Operations**: the consumer declares `ICommand<ResourceEvent<T>>` (from `Blueprint.Http`). New Blueprint requires `ICommand<ResourceEventResult<T>>` (from `Blueprint.Runtime.Exec`). This is a mechanical find-and-replace across all command operations.

**Handlers**: the consumer implements `IApiOperationHandler<TOperation, TResult>`. New Blueprint uses convention-based discovery — plain classes with `Handle`/`HandleAsync`/`Invoke`/`InvokeAsync` methods. The interface does not exist in new Blueprint; handlers just declare a method accepting the operation type and returning the result type.

**ResourceEventFamily pattern**: New Blueprint uses `[ResourceEventFamily]` + `[ResourceEventReason]` on partial record types. The source generator creates implicit conversion operators so handlers return event records that auto-convert to `ResourceEventResult<T>`:

```csharp
// Declare the family (one per resource type)
[ResourceEventFamily(typeof(TemplateApiResource), ResourceObject = "template")]
public static partial class TemplateResourceEvents
{
    [ResourceEventReason(ChangeType.Created, "created")]
    public sealed partial record Created(TemplateApiResource Resource);

    [ResourceEventReason(ChangeType.Updated, "updated")]
    public sealed partial record Updated(TemplateApiResource Resource);
}

// Handler returns the event record (auto-converts to ResourceEventResult<T>)
public ResourceEventResult<TemplateApiResource> Handle(CreateTemplateCommand cmd)
    => new TemplateResourceEvents.Created(new TemplateApiResource { Id = "..." });
```

**BPRE006 diagnostic**: Resource types used in resource event families must have a public `Id` property. Consumer resources that use `TenantId` or other identifiers need a computed `public string Id => TenantId;` property added.

**Codemod coverage**: The `ResourceEvent<T>` → `ResourceEventResult<T>` and `IApiOperationHandler` → convention-based handler changes are mechanical and should be handled by a codemod pass.

### ResourceEvent wire-format compatibility
Several duplicated findings all boiled down to one serialization requirement: the legacy `ResourceEvent` wire format must stay stable. The new runtime now writes the envelope directly with `Utf8JsonWriter`, emits `$object = "event"`, serializes `ResourceEventChangeType` as a string enum instead of `0/1/2`, and includes the full envelope surface (`eventId`, `changeType`, `created`, `resourceObject`, `href`, `data`, `metadata`, `secureData`, `changedValues`, `correlationId`). That keeps both HTTP output and generated OpenAPI schemas aligned with the consumer’s existing clients.

| ResourceEvent envelope field | Why it stays visible in the migration doc |
|---|---|
| `$object` | Legacy clients expect the discriminator value `"event"` |
| `eventId` | Preserved event identity |
| `changeType` | Must serialize as enum text, not integer values |
| `created` | Preserved audit timestamp |
| `resourceObject` / `href` | Needed by HATEOAS-aware clients |
| `data` | Typed payload for the actual resource |
| `metadata` | Consumer-owned event metadata bag |
| `secureData` | Part of the established legacy wire shape |
| `changedValues` | Preserves partial-change information |
| `correlationId` | Required for downstream traceability |

### Body-reading and primitive fast paths
JSON body parsing now avoids unnecessary fallback work. Reference-type body readers explicitly guard `JsonTokenType.Null`, nullable primitives use direct `Utf8JsonReader.GetXxx()` paths instead of `JsonSerializer.Deserialize<T?>()`, and `ReadJsonBodyAsync` already passes the operation object into the populate delegate so generated lambdas can be `static` and closure-free. Those improvements matter at the consumer's scale because POST/PUT operations are common and the old document repeatedly flagged body-reading overhead.

### Buffering and serializer requirements
`SerializeResourceEventEnvelope` now uses a `[ThreadStatic]` pooled `ArrayBufferWriter<byte>` to cut per-request allocation churn on event-heavy services. Separately, the serializer contract requirement is now explicit and enforced: every app must include `ProblemDetails` and `ValidationProblemDetails` in its `JsonSerializerContext`, and `BP006` fails the build when they are missing.

| Serialization gotcha | Consolidated guidance |
|---|---|
| NodaTime at runtime | Keep `ConfigureForNodaTime(DateTimeZoneProviders.Tzdb)` in service JSON configuration |
| `Duration` formatting | The consumer uses the NodaTime string format (`"2:30:00"`), not ISO-8601 duration literals |
| Custom converters | Keep consumer-owned converters registered through the app serializer context / STJ options |
| Body-null handling | Reference-type bodies need explicit null-token handling; this is already built into generated readers |
| Problem details | Always include `ProblemDetails` and `ValidationProblemDetails` in the serializer context |

### Serialization summary
The combined effect of these changes is that migration risk is mostly configuration risk, not runtime-framework risk. The consumer still owns some converters and Marten serialization choices, but the Blueprint runtime now preserves the wire formats and envelope shapes that the repo’s HTTP clients, OpenAPI generators, and persistence layers actually depend on.

| Converter / serializer concern | Ownership |
|---|---|
| `ApiIdJsonConverter` | Consumer-owned converter; works unchanged in STJ serializer context |
| `FolderReference` / `Role` converters | Consumer-owned |
| `ObjectValue` / dictionary-object converters | Consumer-owned |
| NodaTime serialization | Service configuration concern, not a Blueprint built-in package dependency |
| Marten `JsonNetSerializer` | Consumer-owned persistence choice |
| Problem-details JSON shape | Framework concern; now enforced and stable |

## Persistence (Marten / Rebus / Hangfire)

### Marten integration and what stays consumer-owned
Blueprint now covers the framework-side Marten story through `IUnitOfWork` and `MartenUnitOfWork`, but it does not absorb application-specific persistence policy. The consumer still owns conjoined tenancy (`TenancyStyle.Conjoined`, `IHaveTenantId`), the choice to use `JsonNetSerializer` for Marten JSONB storage, custom Npgsql handlers like `ApiId`, and any per-service registries or listeners such as `TimestampTrackedEntityListener`. The migration only needs Blueprint to cooperate with those choices, not replace them.

### Outbox and ordering
The consumer’s custom outbox remains application-owned, but the framework seams now line up cleanly. `MartenOutboxStorage`, `OutboxClientTransportDecorator`, and `OutboxForwarder` stay in the consumer, while Blueprint exposes `IMessageOutbox` and helper stages that preserve the right ordering. The final order is deliberately stronger than the legacy pipeline notes implied: save unit of work, commit message outbox, then complete the outer messaging scope, which is safer than committing messaging before persistence.

### Rebus handler and subscription compatibility
There is no handler rewrite to do for Rebus. The consumer’s `IHandleMessages<T>` classes stay unchanged, subscriptions are still declared with `Subscribe<T>()`, one-way clients and `IMessageContext` continue to work, and the source-generated path auto-detects the runtime types it needs. The startup transformation is the only meaningful change: replace legacy `apiBuilder.RebusConsumer(...)` patterns with `services.AddBlueprintRebusConsumer(...)`, and let the generated `RebusTransactionModule` and `MartenScopeModule` take over the transaction plumbing.

### Rebus routing and opt-outs
Blueprint.Rebus already carries the seams the consumer needs for co-located routing configuration. `[NoRebusTransaction]` remains the compile-time opt-out, `BusMessageAttributeRouter` supports `[BusMessage("queue", topicName: "topic")]`, and the consumer can keep its custom simplified topic-name convention without asking Blueprint to understand the consumer's namespaces. This is another place where the original file repeated the same conclusion in several sections: handler code is stable, startup wiring changes.

### Hangfire scheduling, queues, and recurring work
`Blueprint.Tasks.Hangfire` now covers the shared scheduling surface. `[Queue("portal")]` is honored, `BackgroundTaskEnvelope.GetQueueName()` reads queue attributes, `HangfireBackgroundTaskScheduleProvider` and `HangfireRecurringTaskProvider` map cleanly onto the legacy abstraction, and scheduler implementations keep the same `IRecurringTaskScheduler` interface. The notable migration wrinkle is registration style: source-gen Blueprint uses explicit `AddRecurringTaskScheduler<T>()`, so the consumer needs one DI registration per scheduler implementation rather than runtime auto-discovery.

### What stays with the consumer in Hangfire
The platform-specific Hangfire pieces do not belong in Blueprint and do not need to. The consumer keeps `RecurringJobPartitionedSqlServerStorage`, its three admin operations (`TriggerScheduledMessageCommand`, `RequeueMessageCommand`, `DeleteMessageCommand`), its service-specific queue naming conventions, and any decision not to expose the Hangfire dashboard publicly. Blueprint only needs to schedule and execute through those seams, which it now does.

### Concrete recurring job inventory
The important recurring-job examples are still worth keeping in one place because they are representative migration tests: tenant hard delete, user-group hard delete, Graph webhook renewal, Entra ID import, domain-info refresh, and billing cleanup. Those all map cleanly onto the new scheduling abstractions and prove that the consumer’s recurring-workload shape is ordinary rather than exotic.

| Recurring/background workload | Typical consumer example |
|---|---|
| Tenant cleanup | `TenantHardDeleteRecurringTaskScheduler` |
| User-group cleanup | `UserGroupHardDeleteBackgroundTaskScheduler` |
| Graph subscription renewal | `GraphWebhookRecurringTaskScheduler` |
| Entra ID import | `Microsoft365RecurringTaskScheduler` |
| Domain refresh | `DomainInfoRefreshTask` |
| Billing cleanup | `BillingSoftDeleteScheduler` |

| Representative service inventory | Notes |
|---|---|
| Portal | Marten + Rebus + tenant middleware + HATEOAS + resource expansion |
| Billing | Marten + Rebus + resource events; no tenant middleware |
| Analytics | Rebus-heavy read-oriented service; no Marten |
| Partners | Marten + Rebus + tenant middleware + HATEOAS |
| Outlook | Marten + Rebus + tenant middleware |
| VCard | Marten + Rebus + tenant middleware + HATEOAS |
| Templates | Minimal host; no Marten, no HATEOAS |
| Generation | Marten + Rebus; no tenant middleware |
| Identity | Rebus + auth-heavy startup; no Marten |
| EventStore | Rebus + tenant middleware; event-oriented host |
| Import | Marten + Rebus + tenant middleware |
| Microsoft365 | Marten + Rebus; background-task heavy |

| Service capability snapshot | Consolidated count |
|---|---|
| Services using Marten | 12/18 |
| Services using Rebus | 17/18 |
| Services using `SetTenantMiddleware` | 9/18 |
| Services using HATEOAS links | 5/18 |
| Gateway-style hosts | 5 |
| Scheduler implementations | ~16 |

### Consumer-owned infrastructure that should remain consumer-owned
Several persistence and messaging pieces are intentionally not Blueprint features: `RecurringJobPartitionedSqlServerStorage`, consumer-specific outbox tables and forwarders, service-specific topic conventions, and admin operations over Hangfire state. The framework now provides the execution seams those pieces need, which is enough for migration without turning Blueprint into a copy of the consumer's infrastructure.

### Registration delta summary
The main migration delta is registration style, not behavioral support. Marten moves to explicit `AddUnitOfWork<MartenUnitOfWork>()`, Rebus subscriptions move to `AddBlueprintRebusConsumer(...)`, recurring schedulers become explicit `AddRecurringTaskScheduler<T>()` registrations, and the rest of the infrastructure stays consumer-owned behind those hooks.

| Legacy startup pattern | Source-gen equivalent |
|---|---|
| `.ConfigureCommon(AppDefinition.Instance)` | Keep `AppDefinition`, but register explicit Blueprint services instead of runtime conventions |
| `.Http(h => h.Json(...))` | `ConfigureJson(...)` + app serializer context |
| `.Operations(o => o.Scan(...))` | `[BlueprintAppScan]` on the app model |
| `.AddOpenApi(...)` | `MapBlueprintApi(configureOpenApi: ...)` |
| `.AddAuthentication(a => a.UseContextLoader<T>())` | Register auth context / auth provider through DI |
| `.AddAuthorisation()` | Implicit when auth-bearing operations exist; configure provider explicitly |
| `.Pipeline(p => p.AddMiddleware<SetTenantMiddleware>(...))` | `TenantModule` + `ITenantResolver` |
| `.UseRebusAndMarten()` | `AddUnitOfWork<MartenUnitOfWork>()` + Blueprint.Rebus + outbox seams |
| `.AddResourceEvents<T>()` | `AddResourceEventAuditSink<T>()` |
| `.AddHateoasLinks()` / `.UseResourceExpansion()` | Built-in link/expansion support plus app-owned expanders |

### Startup-audit conclusion
The service audit consistently found a uniform startup style across the consumer's repository. That is why the migration guidance can stay concise: most services differ in which infrastructure seams they register, not in the structure of the migration itself.

## Pipeline Optimizations

### Shared helper extraction
Most of the old file’s pipeline findings collapsed into a simple summary: the source generator now emits compact orchestration and pushes the reusable heavy lifting into `PipelineHelpers`. That includes JSON body reading, authentication and resource authorization, validation, audit, tenant resolution, route/query/header/cookie binding, unit-of-work save, message-outbox commit, background-task flush, HATEOAS population, and ResourceEvent self-query resolution.

| Pattern | Extraction |
|---------|------------|
| JSON body reading | `ReadJsonBodyAsync` |
| Authentication / authorization | `CheckAuthenticationAsync`, `RunAuthorisersAsync`, `CheckResourceAuthorizationAsync` |
| Validation | Fast-path validators + `ValidateIValidatableObject<T>` |
| Audit | `ExecuteAuditSinkAsync`, `ExecuteResourceEventAuditSinkAsync` |
| Tenant resolution | `ResolveTenant` |
| Binding | `BindRouteValue<T>`, `BindQueryValue<T>`, `BindQueryArray<T>`, `BindHeaderValue<T>`, `BindCookieValue<T>` |
| Persistence | `SaveUnitOfWorkAsync`, `CommitMessageOutboxAsync` |
| Background tasks | `FlushBackgroundTasksAsync` |
| Links | `PopulateHateoasLinksAsync` |
| ResourceEvent post-processing | `ResolveResourceEventSelfQueryAsync`, consolidated post-success helpers |

### Estimated code-size impact
At the consumer's scale the helper extraction is not cosmetic. The migration-focused audits estimate roughly 25,000 saved lines of generated pipeline IL/text across the ~540 HTTP-operation set, including large wins from body reading, HATEOAS population, audit extraction, and shared post-success orchestration. The original file had many separate “optimization” entries, but they all pointed to the same conclusion: there is no remaining high-value extraction opportunity of the same size.

### Base-class field hoisting and executor shell work
Cross-cutting service lookups were hoisted out of individual generated pipelines and into the executor shell. `PipelineServices` and `OperationExecutorShell` now cache shared dependencies such as `ITenantAccessor`, `ITenantResolver`, `IPropertyPopulator[]`, audit sinks, authorisers, and resource-authorization providers, removing thousands of duplicate field declarations and repeated constructor resolution lines. The important invariant is unchanged: only storage and resolution moved, not pipeline-stage ordering.

### Generator-time performance improvements
Incremental generator work was trimmed across the board. `ToDisplayString` namespace churn was replaced with structural namespace checks, `CompilationOperationLookup` caches repeated `FindTypeByMetadataName` calls, validation caches `GetAttributes()` results, `DescriptorPlan.Equals` short-circuits on counts before `SequenceEqual`, `ExternalHandlerIndex` is dictionary-backed instead of linear, property-ownership scans were flattened into a single pass, and small list/collection helpers were rewritten to avoid conversion churn. These changes matter because the consumer is large enough for incremental-generator costs to be visible.

| Generator/runtime optimization | Consolidated effect |
|---|---|
| `CompilationOperationLookup` cache | Eliminates repeated metadata-name lookups per compilation |
| `ExternalHandlerIndex` dictionary | O(1) handler lookups instead of linear scans |
| `DescriptorPlan.Equals` count check | Avoids unnecessary sequence comparisons |
| Attribute caching in validation | Reduces repeated `GetAttributes()` work |
| Single-pass property ownership | Avoids repeated scans through the same symbols |
| Pre-sized endpoint collections | Reduces startup reallocations for large apps |
| Cached API catalog bytes | Avoids re-rendering static discovery documents |
| Shared auth structs/lists | Reduces allocations on every authorized request |

### Runtime hot-path work
The runtime side also shed unnecessary work. Binding helpers use static parse delegates, several helper methods gained non-async fast paths to skip state-machine allocation on the common path, `LinkGeneratorHandler` avoids async machinery when there is no content to decorate, `CreateNested()` now preserves the parent data dictionary correctly, endpoint-registration collections are pre-sized from `BlueprintApp.OperationCount`, route collisions emit structured warnings, and the API catalog response is cached as pre-rendered bytes until the public host changes.

### Validation fast paths
The migration notes repeatedly revisited validation, but the consolidated result is straightforward: compile-time validation now covers the consumer's full DataAnnotations surface with 43 fast-path strategies, zero reflection on success, lazy `List<ValidationResult>` creation, cached attribute access, cached regexes for `[RegularExpression]`, and a helper for lazy error accumulation. The consumer’s validation story remains DataAnnotations-based; there is no FluentValidation migration branch hiding elsewhere.

### Micro-optimizations called out explicitly
A few small optimizations were notable enough to keep even after consolidation. `ReadJsonBodyAsync` now supports static delegates; `FlushBackgroundTasksAsync` uses `ValueTask.IsCompletedSuccessfully` before calling `.AsTask()`; auth uses `SingleItemList<T>` for the common one-scope case; API catalog output is pre-rendered; and route+operation endpoint deduplication uses `HashSet<(Route, OperationType)>` with cross-operation collision logging.

### Benchmarks, load tests, and performance references
The performance evidence is broader than a single microbenchmark. The repo now includes seven benchmark classes, a dedicated `AuthorizationBenchmarks` suite with seven realistic scenarios drawn from the consumer, and nine NBomber scenarios covering GET/POST/PUT/DELETE, validation, auth, OpenAPI, and health endpoints. The headline runtime numbers are still useful: minimal query ~1.9 µs / 2.51 KB, validated query ~13 µs / 5.12 KB, full-stack command ~14.3 µs / 5.73 KB, and hot-path link generation ~71 ns. For deeper investigation, `docs/performance-profiling.md` is the maintained reference.

| Benchmark snapshot | Mean | Allocated |
|---|---:|---:|
| Minimal query | ~1.9 µs | 2.51 KB |
| Validated query (valid) | ~13.0 µs | 5.12 KB |
| Full-stack command (valid) | ~14.3 µs | 5.73 KB |
| Link generation (typed resource) | ~71 ns | 208 B |

| Authorization benchmark scenarios | Purpose |
|---|---|
| Exact match | Single required scope |
| Hierarchy match | `Manage` satisfying CRUD |
| No scopes / full access | The consumer's `allowWhenNoScopeClaims` fast path |
| Many scopes / exact match | Realistic multi-scope principal |
| Many scopes / many required | Worst-case positive scan |
| Failure path | Worst-case negative scan |
| Unresolved scope pair | Legacy comparison path |

### Performance conclusion
The consolidated performance story is simple: the generated pipelines are already well-optimized, the remaining micro-optimizations are either startup-only or error-path-only, and there is no evidence that pipeline overhead is a migration blocker relative to normal network, host, or database latency.

## HTTP Client / Gateway

### `CallAsync`, `SendAsync`, and minimal migration churn
The consumer's gateways use `BlueprintHttpClient.CallAsync<TResponse>(IReturn<TResponse>, CallOptions?, CancellationToken)`, so the client once kept `CallAsync` shims that delegated to `SendAsync` and a compatibility base for older consumer-generated partial classes. Those shims were removed in the next major release: the consumer's clients move to generated `[BlueprintClient]` classes (see the [consumer migration guide](consumer-migration-guide.md#migrating-legacy-service-clients-to-blueprint-clients)), and the non-generic `BlueprintHttpClient` is now the concrete transport. `CallOptions` is intentionally the same simple shape—`Action<HttpRequestMessage>? ModifyRequest`—and generated typed client extensions also carry `CallOptions` overloads so existing gateway call sites can stay almost unchanged.

### Token forwarding and registration pattern
The gateway auth story is also direct. `HttpClientTokenForwarding.ForwardAuthorizationHeader(sp, client)` now replaces the consumer’s older manual helper and forwards the inbound `Authorization` (and related request metadata) into downstream service calls. The new registration pattern is therefore concise and explicit:

```csharp
services.AddBlueprintHttpClient<BackendApp>((sp, client) =>
{
    client.BaseAddress = new Uri("https://backend/api/");
    HttpClientTokenForwarding.ForwardAuthorizationHeader(sp, client);
});
```

### Response handling and resilience
BlueprintHttpClient now covers the legacy result surface that was duplicated across several findings. It recognizes `StatusCodeResult` subclasses by matching their static `Instance` singleton, handles `PlainTextResult` for non-JSON payloads such as `text/vcard`, maps `TaskCanceledException` to `RequestTimeout`, maps `HttpRequestException` to `InternalServerError`, and uses cached property metadata plus efficient query-string building to avoid per-request reflection churn.

A 204 for `SendAsync<T>`/the since-removed `CallAsync<T>` is read as legacy's client read it (v1.0.3; it was `default` before): as a result
the host writes as an empty 204 (`HttpNoContentResult`, a deleted `KeyOnlyResourceEventResult`,
`StatusCodeResult.NoContent`), as `StatusCodeResult.NoContent.Instance` when `T` can hold a `StatusCodeResult` (`object`,
`OperationResult`), and otherwise as an `InvalidOperationException` ("Could not understand the response of calling …").
An error problem's `type`, `title`, `detail`, `instance` and `status` are matched by their exact names, as legacy's
converter matched them, so one written in another casing is an extension.

### ResourceEvent HTTP-client fix
A real compatibility gap did exist for typed `ResourceEvent<T>` HTTP responses. Because the base `ResourceEvent.Data` property is `object?` and the typed `new TResource? Data` property is ignored during default STJ deserialization, the client could surface `JsonElement` instead of `TResource`. The fix is explicit envelope parsing in `SendResourceEventEnvelopeAsync<TResource>()`, which reconstructs a properly typed `ResourceEvent<TResource>` including `$object`, event metadata, and the typed `data` payload. Its `metadata`, `secureData` and `changedValues` are read as `SendAsync` reads a resource event's (below): a number as an `int`, or a `double` when it is no `int` (v1.0.3; every number was a `double` before).

`SendAsync<T>`/the since-removed `CallAsync<T>` (and a `Results<,>` member) read every generic resource event type the host writes —
`ResourceEvent<T>`, `ResourceCreated<T>`, `ResourceUpdated<T>`, `ResourceDeleted<T>` — as legacy's
`JsonConverterFactoryForResourceEventOfT` did (`ResourceEventReader`): an instance of the requested type with each wire
property set by name, never through the subclasses' `eventSubId` constructor (which System.Text.Json cannot bind), and a
dictionary's numbers, strings and booleans read as `int`, `string` and `bool`.

### Gateway patterns proven in the consumer
The gateway architecture is not exotic and no longer needs to be treated as a risk area. The five confirmed gateway projects cover the main patterns the framework must support: plain forwarding, multi-service aggregation, fallback/error handling, file-upload forwarding, and response-header shaping such as cache control. `ProxyResult` is now a built-in `HttpResult` subtype for downstream pass-through responses, so gateway code does not need a private compatibility wrapper.

| Gateway | Pattern |
|---------|---------|
| Import.Gateway | File upload forwarding |
| ExchangeTransportAgent.Gateway | Multi-service aggregation |
| Partners.Gateway | Service forwarding |
| VCard.Gateway | Fallback/error-handling gateway |
| Microsoft365.Gateway | Service forwarding |

### Typed client generation and coexistence
The consumer’s custom `ServiceApiSourceGenerator` is orthogonal to Blueprint source generation, not a blocker. It generated typed interfaces over `BlueprintHttpClient.CallAsync`; Blueprint now replaces it with `[BlueprintClient]`, which generates the same interface shape. Both toolchains can coexist during migration, and the framework now routes typed `ResourceEvent<T>` returns through the manual envelope parser so those generated client layers do not lose fidelity.

| HTTP-client fact | Consolidated finding |
|---|---|
| `CallAsync` usage | The corrected audit found 11 production usages, all in generated or typed-client HTTP paths rather than test infrastructure; they move to generated clients now that the shims are removed |
| `CallOptions` | Same `ModifyRequest` shape as legacy |
| Query-string casing | New generated clients use camelCase query keys; legacy Blueprint URLs were PascalCase |
| `StatusCodeResult` handling | Reflection-based `Instance` matching keeps singleton result semantics |
| `PlainTextResult` handling | Needed for the consumer's text/vcard and similar non-JSON responses |
| `ProxyResult` | Built-in `HttpResult` for downstream response pass-through |

### Gateway migration summary
The repeated gateway findings all resolve to the same practical rule: keep forwarding/aggregation logic in the consumer, keep typed client generators if they still provide value, and let Blueprint.HttpClient own transport mechanics such as URL generation, token forwarding, error mapping, and `ResourceEvent` envelope parsing.

| Gateway behavior | Supported path |
|---|---|
| Plain forwarding | `BlueprintHttpClient<TApp>` request generation + response handling |
| Multi-service aggregation | Consumer-owned handler logic composing multiple downstream calls |
| Fallback on downstream failure | Consumer-owned `try/catch` around client calls |
| Downstream pass-through response | `ProxyResult` |
| JWT forwarding | `HttpClientTokenForwarding.ForwardAuthorizationHeader(...)` |
| Typed client wrappers | Keep the consumer's generator or move gradually to Blueprint-generated extensions |

### Hosting details that stay outside Blueprint
Health checks and CORS are still ordinary ASP.NET Core concerns rather than Blueprint-specific migration items. The consumer can keep `services.AddHealthChecks()` and `MapContosoHealthChecks()` alongside `MapBlueprintApi()`, preserve the existing `/health`, `/health/readiness`, and `/health/liveness` layout, and continue to use any separate `HEALTHCHECK_PORT` deployment pattern without framework interference.

## Operation Patterns

### Handler discovery: inline and external patterns both work
The consumer uses two HTTP handler shapes in meaningful numbers: inline operation methods (`Invoke`, `InvokeAsync`, `Handle`, `HandleAsync`) and external `*Handler : ApiOperations` classes whose first method parameter is the operation type. Blueprint’s handler discovery now supports both without an `IApiOperationHandler<T>` interface, and the later audits confirmed that this covers the consumer's real mix rather than just the sample app.

| Handler pattern | Consolidated count / note |
|---|---|
| Inline operation handlers | ~247 in the deeper Portal audit |
| External `*Handler : ApiOperations` classes | ~81 in the deeper Portal audit |
| Rebus `IHandleMessages<T>` handlers | 68 confirmed in the full service scan |
| Supported method names | `Invoke`, `InvokeAsync`, `Handle`, `HandleAsync` |
| Handler constructor DI | Rich constructor injection is supported; multiple infra services are fine |

### `BlueprintApiOperations` base class parity
`BlueprintApiOperations` is the Blueprint base class that preserves the legacy `ApiOperations` property-injection seam without colliding with consumer-defined `ApiOperations` types. Blueprint injects `Context`, `Identity`, `Logger`, `CancellationToken`, `HttpContext`, `HttpRequest`, and `HttpResponse` in the same shape the consumer expects, and it also auto-detects those property injections across the type hierarchy. That means the consumer can keep its own `ApiOperations` type name and have it inherit from `BlueprintApiOperations`.

| Injected member | Migration note |
|---|---|
| `Context` | Same `ApiOperationContext` concept and usage |
| `Identity` | Same `IUserAuthorisationContext` seam |
| `Logger` | Same handler-level logger pattern |
| `CancellationToken` | Same pipeline-injected cancellation source |
| `HttpContext` | Computed from `Context`, no separate migration seam |
| `HttpRequest` / `HttpResponse` | Same convenience surface as legacy `ApiOperations` |
| `ClaimsPrincipal` | Available through handler/property injection when needed |

### Return-type compatibility
The return-type audit is stronger than the original document’s scattered notes suggested. `ResourceEvent<T>`, `ResourceCreated<T>`, `ResourceUpdated<T>`, `ResourceDeleted<T>`, `StatusCodeResult.Accepted/Created/NoContent/OK`, `PlainTextResult`, `HttpResult`, plain `ApiResource` responses, `ListApiResource<T>`, `PagedApiResource<T>`, and consumer-owned list subclasses all work. The consumer does not use `Results<T1,T2>` unions in practice, and `IReturn<T>` is largely a client-side concern rather than the dominant operation interface shape.

| Return-type inventory | Count / note |
|---|---|
| `ResourceEvent<T>` commands | 254 in the deeper command audit; the dominant command return type |
| `StatusCodeResult.Accepted` | 19 |
| `StatusCodeResult.NoContent` | 2 |
| `StatusCodeResult.Created` | 1 |
| `StatusCodeResult.OK` | 1 |
| Direct API-resource query returns | 170+ |
| `ListApiResource<T>` queries | 40+ |
| `PagedApiResource<T>` queries | 17 |
| `PlainTextResult` queries | 9 |

### ResourceEvent conveniences and audit seams
The legacy ResourceEvent API surface survives in the new model. Convenience factories (`ResourceCreated<T>`, `ResourceUpdated<T>`, `ResourceDeleted<T>`), self-query constructors, `ResourceEventDefinition.For(new Query())` inference from `IQuery<T>`, and `IResourceEventAuditRepository`-style sinks are all available. The runtime now recognizes `Blueprint.Http.ResourceEvent<T>` as a valid declared result contract, uses the full envelope schema in OpenAPI, and passes the full `OperationResult` into `IResourceEventAuditSink` so the consumer can keep publishing audit events through its existing bus-aware repository logic.

### Control attributes and compile-time behavior
The control-attribute story is complete and does not need to be rediscovered service-by-service. `[DoNotSaveChanges]` removes the UoW step for any operation (its guard, `BPP001`, retired in v1.0.3 when queries began to save), `[NoRebusTransaction]` skips the Rebus transaction wrapper, `[DoNotAudit]` strips audit work at compile time, `[Sensitive]` emits ordered sensitive-field metadata, `[AlwaysExpand]` forces resource expansion, `[AllowAnonymous]` short-circuits auth checks, and `[UnexposedOperation]` keeps internal operations out of the HTTP host and OpenAPI document.

| Attribute | Consolidated behavior |
|-----------|------------------------|
| `[DoNotSaveChanges]` | Compile-time UoW skip, for any operation (`BPP001` retired in v1.0.3) |
| `[NoRebusTransaction]` | Compile-time Rebus transaction opt-out |
| `[DoNotAudit]` | Compile-time audit-step removal |
| `[Sensitive]` | Ordered sensitive-field metadata emitted at compile time |
| `[AlwaysExpand]` | Compile-time unconditional expansion |
| `[AllowAnonymous]` | Compile-time auth short-circuit |
| `[UnexposedOperation]` | Hidden from HTTP exposure and OpenAPI |

### Link generation, expansion, and link checkers
The consumer’s higher-level HATEOAS patterns all map cleanly now. `[Link]` and `[SelfLink]` are supported, `StateBasedLinkChecker<TOperation, TResource>` has the same API the consumer expects, resource expansion works through `IResourceExpander<T>`, and self-link duplication in generated pipelines was removed so multiple operations that declare the same self route do not emit duplicate `AddLink("self")` calls. The shared host-exposure helper also centralized route extraction across link and HTTP metadata flows.

### Nested execution and executor flow
> **Superseded (2026-12-15).** Nested execution was removed in 4.0: `CreateNested`, `Parent` and `IsNested` no longer exist, and neither do resource-event self queries. `ExecuteWithNewScopeAsync` remains. See [Resource events carry their own data; self queries and nested execution are removed](adr/2026-12-15-resource-events-carry-their-own-data.md). The paragraph below is kept as the record of the time.

Nested execution is not a missing feature. Blueprint already supports `ApiOperationContext.CreateNested(...)`, `ExecuteAsync(...)`, and `ExecuteWithNewScopeAsync(...)`, which covers the consumer’s internal operation chaining in places like task dispatch and post-create resource fetches. The `CreateNested()` data-dictionary bug called out in the original file was fixed so nested contexts now share the parent data bag correctly.

### ApiId, binding, and compile-time ownership
`ApiId` deserves one clear paragraph rather than several scattered notes. Blueprint route/query binding already supports `[TypeConverter]` types through `TypeDescriptor.GetConverter(...)`, JSON body binding works through the consumer-owned `JsonConverter<ApiId>`, and tenant auto-population can use the same type path. The only remaining recommendation is performance-related: add `TryParse(string?, out ApiId)` or `IParsable<ApiId>` to unlock the allocation-free fast path and eliminate the informational `BPPO011` diagnostic.

```csharp
public static bool TryParse(string? value, out ApiId result)
{
    if (TryHydrate(value, out var apiId))
    {
        result = apiId;
        return true;
    }

    result = default;
    return false;
}
```

### Patterns that are explicitly not blockers
Two often-repeated “gaps” are now explicitly closed out. First, the consumer does not rely on custom message-population sources or property-populator interfaces beyond `TenantId`, so there is no runtime populator subsystem to recreate. Second, `IFormFile` / multipart handling is not a migration blocker because the consumer's operations audit found no relevant non-SMTP usage that would force a first-class framework change.

### Binding and operation-shape details worth preserving
A few smaller compatibility fixes are easy to lose if the document is too aggressively compressed. `[TypeConverter]` route/query binding works today, but `ApiId` would be faster with `TryParse`; `[FromAuthContext(ClaimType = ...)]` exists for non-tenant auth-populated properties; `QueryOrderDefinition` now accepts the nullable-bool constructor form the consumer uses; and handler DI parameter injection works for rich constructors, including the consumer's handlers with multiple infrastructure dependencies.

### Consumer-owned generators and adjacent tooling
The consumer’s `DtoSourceGenerator`, `MetricsSourceGenerator`, and legacy `ServiceApiSourceGenerator` are orthogonal to Blueprint source generation rather than blocked by it. Likewise, the old `Blueprint.Compiler` runtime Roslyn compiler is simply superseded by source generation; it is historical context, not a migration feature gap.

| Resource / helper type | Migration stance |
|---|---|
| `ListApiResource<T>` | Built into Blueprint |
| `PagedApiResource<T>` | Built into Blueprint |
| `ContinuationPagedApiResource<T>` | Built into Blueprint |
| `TenantListApiResource<T>` | Consumer-owned thin wrapper over shared collection types |
| `PartnerListApiResource<T>` | Consumer-owned thin wrapper over shared collection types |
| `ResourceEvent<ListApiResource<T>>`-style nesting | Supported; no longer considered a gap |

| Adjacent generator / tool | Migration stance |
|---|---|
| `DtoSourceGenerator` | Consumer-specific; no Blueprint overlap |
| `MetricsSourceGenerator` | Consumer-specific; no Blueprint overlap |
| `ServiceApiSourceGenerator` | Optional coexistence path until generated HTTP-client extensions fully replace it |
| `Blueprint.Compiler` | Historical runtime compiler; superseded by source generation |

### Resource and collection model notes
The collection and resource types that show up repeatedly in the consumer are already present where they need to be. `ListApiResource<T>`, `PagedApiResource<T>`, and `ContinuationPagedApiResource<T>` are part of Blueprint; tenant- and partner-specific list wrappers stay in the consumer when they encode its semantics rather than generic transport concerns. This is also why `ResourceEvent<ListApiResource<T>>` and similar nested shapes are no longer treated as gaps.

## Compile-Time Diagnostics

### Authorization and resource-template diagnostics
The migration now fails early when auth metadata is wrong. `BPAU004` reports nonexistent template-property references, `BPAU008` warns when resource attributes are placed on a background task, where they have no effect, and `BPAU003` covers special-permission validation such as anonymous/authenticated markers. This replaces a large class of runtime surprises that the legacy stack could only detect indirectly.

### Property-ownership diagnostics
The property-ownership diagnostics are important because they describe most migration mistakes precisely. `BPPO006` catches mixed ownership such as `[FromAuthContext]` plus `[FromBody]`, `BPPO009` flags claim-based auth mapping on non-string properties, `BPPO010` warns when auth and route ownership overlap, `BPPO011` points out TypeConverter-only binding paths that would be faster with `TryParse`, `BPPO012` fails unresolved route placeholders, and `BPPO013` warns about nullable route parameters that can never actually be omitted.

### HTTP and link diagnostics
HTTP-shape conflicts are handled at compile time instead of by endpoint surprises. `BPOA002` reports conflicting HTTP method attributes, `BPLG001` validates link attributes and placeholder usage, and `BPLG007` now reports route collisions between different operations that claim the same route+method pair. That route-collision diagnostic aligns with the runtime endpoint-collision warning added during startup registration.

### Validation, result, and serializer diagnostics
The remaining migration-critical diagnostics cluster around operation definitions and serializer setup. `BPV012` warns about meaningless `[Required]` usage on non-nullable value types, `BPV013` highlights `IValidatableObject` participation, `BP001` / `BP002` / `BP005` / `BP104` / `BP108` cover invalid pipeline and result declarations, `BP006` enforces serializer-context coverage for problem details, `BP009` catches duplicate descriptor names (as legacy named them: `Query`/`Command` removed anywhere, then cased), and `BP010` rejects unevaluable `ApiExceptionFactory` initializers.

### `ApiExceptionFactory` moved to compile time
The `ApiExceptionFactory` work deserves to stay visible because it is a concrete migration win. `ApiExceptionFactoryModule` now scans operation fields at compile time, extracts status-code metadata from enum/int/cast initializers, projects those responses into OpenAPI, and raises `BP010` when it cannot evaluate an initializer safely. That replaces the old runtime reflection convention and directly benefits the handful of the consumer's operations that use `ApiExceptionFactory` patterns.

### Code fixes for migration-heavy diagnostics
The diagnostic story is backed by actual IDE help. `Blueprint.SourceGenerator.CodeFixes` ships an `AddPartialModifierCodeFixProvider` for `BP001` / `BP002` / `BP005` / `BP104`, supports Fix All in Solution, and was split into its own project to satisfy RS1038. That matters for large migrations because “make 240+ operation types partial” is realistic work only if the code fix can do it at solution scale.

| Diagnostic family | Codes consolidated here |
|---|---|
| Authorization | `BPAU003`, `BPAU004`, `BPAU008` |
| Property ownership | `BPPO006`, `BPPO009`, `BPPO010`, `BPPO011`, `BPPO012`, `BPPO013` |
| HTTP / links | `BPOA002`, `BPLG001`, `BPLG007` |
| Validation | `BPV012`, `BPV013` |
| Result / serializer / naming | `BP001`, `BP002`, `BP005`, `BP006`, `BP009`, `BP010`, `BP104`, `BP108` |

### Diagnostic philosophy after consolidation
The best way to read the diagnostics section is that Blueprint now prefers compile-time proof over runtime repair. Invalid templates, bad route placeholders, duplicate names, unsupported ownership combinations, and missing serializer metadata now fail or warn close to the source rather than surfacing only after a service boots or a frontend consumes the wrong document.

| Common migration mistake | Diagnostic family that catches it |
|---|---|
| Bad `{Auth:...}` or `{Property}` token | `BPAU004` |
| Resource auth on the wrong operation kind | `BPAU008` |
| Mixed property ownership sources | `BPPO006` / `BPPO010` |
| Route placeholder mismatch | `BPPO012` / `BPLG001` |
| TypeConverter-only binding path | `BPPO011` |
| Duplicate operation names once `Query`/`Command` is removed and the name cased | `BP009` |
| Missing problem-details serializer metadata | `BP006` |
| Invalid `ApiExceptionFactory` initializer | `BP010` |
| Route/method collisions | `BPLG007` |

## Codemod Results

### Consumer codemod run summary

> **Superseded 2026-09-17.** The run described below scanned the consumer's solution at 158 projects
> and found 10 `BPMIG` diagnostics; it predates `BPMIG203` (added after this document was written)
> and never picked up `BPMIG402`. A fresh Blueprint.Codemod review-mode scan against the current
> 162-project solution found **15 emitted IDs and 3,795 instances** (`BPMIG202` stays disabled by
> default and is never emitted). That scan is committed in the consumer's own repository, which also records that
> only 160 of the 162 projects' SARIF output was observed before the tool's own cleanup ran — so
> its totals are a well-evidenced floor, not a proven-complete count. Re-run before relying on
> either set of figures for sizing; both go stale as the consumer's solution moves.

The codemod was run against the consumer's solution (158 projects) and found 10 `BPMIG` diagnostics across four buckets. The duplicates in the old document can be replaced with the simple summary below: some items are pure deletion, some require startup/config rewrites, some require consumer extension updates, and a few remain deliberate design-review checkpoints. The fresh 2026-09-17 scan noted above adds two more IDs to the same four buckets — `BPMIG203` to consumer-extension rewrite, `BPMIG402` to auto-fixable — without changing the shape of the split.

> The bucket table below also moves `BPMIG300` from "Manual design review" to "Auto-fixable" and
> adds `BPMIG303` (missing from the original bucket table entirely, though it was scanned). Both
> have a code-fix provider in `Blueprint.Migration.Analyzers.CodeFixes`
> (`LegacyNamespaceCodeFixProvider`, `LegacyRemovedNamespaceCodeFixProvider`) and are in
> `TransformationApplier.SupportedDiagnosticIds` — the original "Manual design review" label for
> BPMIG300 contradicted the toolchain description two sections below it.

| Bucket | IDs | Consolidated action |
|--------|-----|---------------------|
| Auto-fixable | `BPMIG001`, `BPMIG002`, `BPMIG003`, `BPMIG300`, `BPMIG303`, `BPMIG400`, `BPMIG401`, `BPMIG402` | Remove redundant setup, update namespaces, add `partial` where required, add missing `using` for relocated types |
| Configuration required | `BPMIG100`, `BPMIG101` | Move legacy `AddOpenApi(...)` / `AddAuthentication(...)` configuration to the new seams |
| Consumer-extension rewrite | `BPMIG200`, `BPMIG201`, `BPMIG203` | Update `FromResource(...)` usage, verify `{Auth:...}` template handling, and rewrite `[Resource]` resource-key templates whose placeholders are not all auth claims |
| Manual design review | `BPMIG301`, `BPMIG302` | Middleware-to-module review and startup rewrite |

| BPMIG code | Practical meaning |
|---|---|
| `BPMIG001` | Remove redundant `AddOpenApi()` |
| `BPMIG002` | Remove redundant `AddHateoasLinks()` |
| `BPMIG003` | Remove redundant `AddAuthorisation()` |
| `BPMIG100` | Move configured OpenAPI customization to `MapBlueprintApi(...)` |
| `BPMIG101` | Move configured authentication/context-loader setup to the new seam |
| `BPMIG200` | Migrate legacy `FromResource(...)` forms |
| `BPMIG201` | Verify `{Auth:...}` placeholder handling |
| `BPMIG203` | Rewrite `[Resource]` resource-key template — auto-fixable only when every placeholder is an auth claim, otherwise manual |
| `BPMIG300` | Update legacy Blueprint namespaces |
| `BPMIG301` | Review `IMiddlewareBuilder` usage and replace with modules or ASP.NET middleware |
| `BPMIG302` | Replace legacy `BlueprintApiBuilder` startup flow |
| `BPMIG400` | Add `partial` to operation types |
| `BPMIG401` | Add `partial` to API-resource types |
| `BPMIG402` | Add missing `using` for a relocated Blueprint type |

### Auto-fix and review details
The high-volume mechanical changes are well understood. `BPMIG400` adds `partial` to operation types (731 instances in the 2026-09-17 scan baseline above), `BPMIG401` does the same for resource types (166 instances), and the legacy activation cleanup removes redundant `AddOpenApi()`, `AddHateoasLinks()`, and `AddAuthorisation()` calls because those features are now implied by the generated app model. `BPMIG202` is no longer a blocker at all because abstract generic base operations are already supported; it was downgraded to an informational path and stays `isEnabledByDefault: false`, so it is never emitted by a scan.

### Code-fix coverage in the codemod toolchain
The codemod story is not just “report and stop.” `LegacyActivationCodeFixProvider` handles the redundant-activation cleanups, `MissingPartialCodeFixProvider` covers both partial-class diagnostics, and the separate Blueprint code-fix project covers the related BP* diagnostics inside the IDE. Together, that means the migration’s highest-volume edits are mostly mechanical and tool-assisted rather than handwritten.

### Tooling issues found and fixed during the consumer run
Two codemod/tooling failures were worth preserving because they explain why earlier session notes were noisy. First, SARIF output originally concatenated because all projects wrote to the same file; that was fixed with per-project SARIF paths driven by `$(MSBuildProjectName)`. Second, the codemod originally failed the entire analysis when the consumer's build had unrelated CA*/SA*/CS* warnings; it now reports `BPMIG` findings even when non-migration diagnostics are present and only throws when the build fails with zero migration findings.

### Proof-project and migration mechanics
The proof project remains useful because it compresses the real migration mechanics into one place. The successful compile proved the required shape: operations and resources become `partial`, services provide a `BlueprintApp` plus `[BlueprintAppScan]`, apps add a serializer context with `ProblemDetails` / `ValidationProblemDetails`, and startup wiring moves from fluent runtime registration to explicit app/executor registration plus per-service OpenAPI configuration. The proof currently emits 46 generated files.

### What the codemod does not try to own
A few items were intentionally left outside codemod automation. Service-specific JWT context loaders, consumer resource-key expansion, custom middleware that is really application middleware, custom typed-client generators, and operational concerns such as health checks or GraphProxy hosting are all still consumer decisions. The migration is therefore mostly mechanical, but it is not meant to erase every consumer-specific seam.

| Mechanical migration checklist | Why it stays explicit |
|---|---|
| Add `partial` to operation and resource types | Required for generation; codemod/code fixes can do most of it |
| Create `BlueprintApp` + `[BlueprintAppScan]` | Replaces runtime operation scanning |
| Add serializer context with problem-details types | Required for STJ + OpenAPI correctness |
| Rewrite startup registration | The largest non-mechanical service-level change |
| Re-register auth / tenant / Marten / Rebus / Hangfire seams | Consumer-specific DI still matters |
| Run OpenAPI + TypeScript diff | Final compatibility gate per service |

## Open Questions

### Resolved questions
All of the historical open questions in the original document are now resolved, so they can stay as a short checklist instead of a running log:

1. OpenAPI endpoint path → use RFC 9264 `/.well-known/openapi`.
2. Pipeline IL duplication → major duplication is already extracted into `PipelineHelpers`.
3. Tenant resolution ordering → tenant resolution belongs in the generated pipeline, not custom runtime middleware.
4. Property-populator elimination → yes; `TenantModule` + compile-time ownership rules replace the meaningful legacy populator behavior.
5. `{Auth:...}` template expansion → supported through compile-time template parsing and `FromResource` overrides.
6. Handlebars template compatibility → the required OpenAPI features are known and emitted.
7. `StateBasedLinkChecker` → implemented with the same API shape.
8. Inline `InvokeAsync` convention → supported alongside `Invoke`, `Handle`, and `HandleAsync`.
9. Proxy result handling → `ProxyResult` is now a first-class `HttpResult` subtype.
10. Exception translation ordering → Blueprint preserves ordered, overlap-checked exception policy resolution.
11. `Permission` / `PermissionFor` cleanup → not applicable; source-gen Blueprint is already resource-only.
12. Custom middleware blockers → all confirmed legacy middleware patterns now map to modules or ordinary ASP.NET Core middleware.

### Remaining hard gates and watch items
The migration is ready, but a few items still deserve explicit verification during each real service move:

- **Per-service TypeScript verification**: generate the new OpenAPI document, run the existing Handlebars generator unchanged, and diff `api.ts`.
- **Status-code compatibility flag**: enable `UseStatus200ForSuccessResponses` anywhere a frontend still assumes `responses["200"]` is the only success schema.
- **Error content-type compatibility**: enable `BlueprintHttpOptions.NegotiateErrorContentType` (the wire) and `UsePlainJsonForErrorResponses` (the document) when older clients assume `application/json` rather than `application/problem+json`. The OpenAPI flag alone changes only the document.
- **Query-string casing**: legacy PascalCase query parameters become camelCase in the new client path; hand-built URLs must be updated.
- **Serilog tenant enrichment**: keep it as standard ASP.NET Core middleware; it is not a `TenantModule` responsibility.
- **`ApiId` performance**: add `TryParse` / `IParsable<ApiId>` if the info-level TypeConverter fallback warning becomes noise or invalid-input cost matters.

### Recommended migration order
The most stable migration order is now clear from the consolidated findings: (1) make operations/resources `partial`; (2) add `BlueprintApp` and serializer context; (3) rewrite startup registration and tenant/auth DI; (4) verify OpenAPI output and TypeScript generation; (5) swap service-to-service clients and Rebus/Hangfire registrations; (6) only then trim any remaining consumer-owned compatibility layers that are no longer useful.

## AOT / Trim Safety

### Current state (post-audit)
Both `Blueprint.Runtime.Model` and `Blueprint.Runtime` pass `dotnet build /p:EnableTrimAnalyzer=true /p:EnableAotAnalyzer=true` with **zero warnings**. The source generator's generated code is also AOT-safe since it avoids reflection and uses compile-time patterns.

### Remaining AOT architectural notes
| Area | Status | Note |
|------|--------|------|
| `CompiledPropertyAccessor` | Annotated | Uses `Expression.Compile()` — annotated with `[RequiresDynamicCode]`. Source-generated `CompiledUrlBuilder` bypasses this for all known types. |
| `ResourceKeyTemplateExpander` | Annotated | Uses `CompiledPropertyAccessor` — annotated with `[RequiresDynamicCode]`. Could be replaced with source-generated property accessor delegates in future. |
| Cross-property validation | Suppressed | 6 validation attributes use `CrossPropertyAccessorCache` — suppressed since validation is inherently reflection-based. |
| JSON serialization fallback | Suppressed | `HttpOperationResultExecutor` prefers app-owned `JsonSerializerContext` and falls back to `DefaultJsonTypeInfoResolver`. AOT consumers must ensure full type coverage. |
| `JsonStringEnumConverter` | Suppressed | `BlueprintJsonOptions.CreateDefaultOptions()` uses untyped converter. AOT consumers should register typed `JsonStringEnumConverter<TEnum>` converters. |
| `EnumUtilities` | ✅ Fixed | Generic overloads `GetDescriptions<T>()`/`GetDescriptionsWithKeys<T>()` added; `Type`-based overloads marked `[Obsolete]`. |
| `TypeDescriptor.GetConverter` | Compile-time warning | BPPO011 (now Warning severity) fires for types with only `[TypeConverter]` and no `IParsable<T>`. Migration path: implement `IParsable<T>`. |

### Consumer migration path for AOT
The consumer's `ApiId` already implements `IParsable<ApiId>`, so the primary binding type is AOT-safe. Any additional consumer value types that use only `[TypeConverter]` should add `IParsable<T>` to silence BPPO011 and enable AOT-safe binding.

## Resource Events — Source-Generation Feasibility

### Current state
Resource events are already partially source-generated via `ResourceEventFamilySourceGenerator`. The compile-time infrastructure exists:
- `@ResourceEventFamily` marks static partial classes as event families
- `@ResourceEventReason(ChangeType, reason)` marks nested event records
- Source gen emits stable `EventId` constants and implicit conversion operators
- `ResourceEventMetadataModule` (Order=56) extracts compile-time metadata for OpenAPI/discrimination
- `ResourceEventAuditModule` (Order=960, at the commit, before `ResourceExpansionModule` at 1010) injects post-execution auditing
- `ResourceEventSelfQueryModule` (Order=-5) resolves `SelfQuery` before link generation

### Consumer resource event usage
Only **3 operations** currently produce resource events in the consumer (all DELETE):
- `AdminDeletePartnerUserCommand` → `ResourceDeleted<PartnerUserApiResource>`
- `PortalDeleteTenantUserCommand` → `ResourceDeleted<TenantUserApiResource>`
- `PartnersGatewayDeletePartnerUserCommand` → `ResourceDeleted<PartnerUserApiResource>`

The publication path: Handler → `ResourceEventAuditModule` → `IResourceEventAuditRepository` → `BusResourceEventAuditRepository` → Rebus → EventStore service.

### Feasibility assessment
| Aspect | Assessment |
|--------|-----------|
| Dual-path concern | **Minimal** — only 3 operations use resource events |
| Existing source-gen | **Already done** — `ResourceEventFamilySourceGenerator` handles event family codegen |
| Runtime handler | **Complete** — `HttpOperationResultExecutor` handles `ResourceEventResult<T>`, `KeyOnlyResourceEventResult`, and legacy `ResourceEvent<T>` |
| Migration effort | **Low** — The consumer's 3 operations already return the correct types |
| Full source-gen (eliminating dual-path) | **Not urgent** — the infrastructure gap is in the Rebus publishing layer (hand-written `BusResourceEventAuditRepository`), not in Blueprint |

### Recommendation
No immediate action needed. The dual-path exists only because legacy `ResourceEvent<T>` is still supported alongside `ResourceEventResult<T>`. With only 3 of the consumer's operations affected, the migration cost is trivial when ready. The next step would be declarative Rebus subscription registration (already handled by `RebusTransactionModule`).

## Link Generation — Compile-Time Optimization Analysis

### Current hot path (per request)
For a response with N resources, each with L links and A applicable authorizers:
```
Total async auth calls = N × L × A
```
For the consumer's typical paginated list (20 items, 3 links, 2 authorizers): **120 async authorization checks**.

### Already-optimized areas
| Optimization | Status |
|--------------|--------|
| Compiled URL builders | ✅ Source-generated, zero-allocation string interpolation |
| `AppliesTo()` caching | ✅ Static per-operation-type, evaluated once at startup |
| Self-link inline generation | ✅ Compile-time, bypasses full HATEOAS check |
| PropertyInfo caching | ✅ Static reflection cache for fallback paths |
| Guid URL formatting | ✅ `ISpanFormattable.TryFormat` directly into buffer |
| Fallback semantics | ✅ `{Primary:Fallback}` emits null-coalescing at compile time |

### Resource descriptor concept (future opportunity)
A compile-time "resource descriptor" could centralize per-resource metadata:
- All links targeting the resource, keyed by rel
- Resource-level authorizer applicability (skip all links if resource-level auth denies)
- Resource capabilities (partial response, event publishing, caching policies)
- Compile-time verification that all links reference valid resource types

The main win would be **resource-level early-out authorization**: if a resource-level check denies access, skip all link evaluations for that resource entirely. This could reduce the 120-call worst case to 20 (one per resource).

### Static authorizer determination
Authorizer `AppliesTo()` is already cached statically. For further optimization:
- **Attribute-based authorizers** (95% of the consumer's cases): deterministic, could be pre-computed by source gen
- **Interface-based authorizers**: fully deterministic, compile-time inferrable
- **Configuration-based authorizers** (rare): cannot be determined statically

### Recommendation
The current performance is acceptable at the consumer's scale. The "resource descriptor" concept is a good future enhancement but not a migration blocker. The highest-value next step would be:
1. Pre-compute per-resource link sets at startup (already done via `GetLinksForResource()`)
2. Resource-level early-out authorization (new: skip all links if resource access denied)
3. Batch authorization checks for same-authorizer across links (optimization only)
