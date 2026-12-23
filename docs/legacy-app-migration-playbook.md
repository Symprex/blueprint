# Legacy Blueprint → Source-Generated Blueprint: Migration Playbook

This document is the step-by-step guide for migrating all 22 services of a large consuming app from the legacy in-tree Blueprint framework to the new source-generated Blueprint.

## Table of Contents

1. [Migration Strategy](#migration-strategy)
2. [Proof-of-Compatibility Approach](#proof-of-compatibility-approach)
3. [Pre-Migration: Framework Gaps to Close](#pre-migration-framework-gaps-to-close)
4. [Service-by-Service Migration Steps](#service-by-service-migration-steps)
5. [OpenAPI & TypeScript Client Generation](#openapi--typescript-client-generation)
6. [BlueprintHttpClient Migration](#blueprinthttpclient-migration)
7. [Testing Infrastructure](#testing-infrastructure)
8. [Rebus Integration](#rebus-integration)
9. [Hangfire Integration](#hangfire-integration)
10. [Marten Integration](#marten-integration)
11. [Performance Validation](#performance-validation)
12. [Rollback Strategy](#rollback-strategy)

---

## Migration Strategy

### Approach: Worktree Playground + Incremental Service Migration

We use a **Git worktree** of the consuming app as a migration playground. This avoids touching the main branch while giving us a real compilation target.

```powershell
# Create a migration worktree
cd D:\Projects\Contoso
git worktree add D:\Projects\Contoso-BlueprintMigration main -b blueprint-sourcegen-migration
```

### Migration Order (by dependency risk, lowest first)

### Legacy App Scale (measured)

| Metric | Count |
|--------|-------|
| Total projects | ~158 |
| Microservices (API hosts) | 16+ |
| Operations (ICommand/IQuery) | ~240+ |
| `[Resource(...)]` usage | 349 |
| `[FromResource(...)]` (legacy inheritance) | 158 |
| ContosoNouns constants | 96 |
| Gateway projects | 5 |
| Contract assemblies | ~14 |
| Test projects | 42 |
| SMTP subsystem projects | 59 |

### Migration Order (risk-prioritized, not just size)

Migrate by **risk profile** — validate the highest-risk patterns early, then expand.
Gateways migrate AFTER the services they call are stable.

| Tier | Services | Ops | Risk Focus |
|------|----------|-----|------------|
| **Tier 0** | Isolated contract compilation test | — | Prove compile-time compatibility |
| **Tier 1 — Proof** | Analytics (2 ops), EventStore (2 ops) | 4 | Simplest services, minimal auth, Marten only |
| **Tier 2 — Auth spike** | Templates (1 op), Generation (6 ops, query-only) | 7 | Validate auth + tenant flow end-to-end |
| **Tier 3 — Persistence + messaging** | Outlook (11 ops), Import (11 ops) | 22 | Commands, Rebus events, Marten persistence |
| **Tier 4 — Gateway** | VCard (8 ops + gateway), ETA (5 ops + gateway) | 13 | First gateway migrations, BlueprintHttpClient |
| **Tier 5 — Medium** | Microsoft365 (4 ops + gateway), Partners (17 ops + gateway), Subscriptions (26 ops) | 47 | Multiple gateways, partner auth context |
| **Tier 6 — High complexity** | Billing (38 ops), Identity (42 ops), Admin | 80+ | Financial ops, OAuth2 provider, admin tooling |
| **Tier 7 — Highest** | Portal (70 ops) | 70 | Largest, most middleware, most Rebus subscriptions |
| **Separate track** | SMTP subsystem (59 projects) | ? | Discovery needed — may not be Blueprint-based |

### Pre-Migration Audit (per service, before touching code)

Each service MUST complete these audits before migration begins:

#### Serialization Audit (LOW RISK)
The legacy app already uses System.Text.Json (STJ) for all API request/response serialization.
Newtonsoft.Json is only used for Marten document storage (via `JsonNetSerializer`).
The new Blueprint requires an app-owned `JsonSerializerContext` — missing/incomplete
coverage fails build (`BP007`/`BP006`).

1. Inventory all HTTP body types (request + response) — these need `[JsonSerializable]`
2. Verify NodaTime serialization already uses `NodaTime.Serialization.SystemTextJson`
3. Create `JsonSerializerContext` with all body types declared
4. Include `ProblemDetails` and `ValidationProblemDetails` (required by `BP006`)

**No Newtonsoft → STJ migration needed for API serialization.** The only Newtonsoft
dependency is in Marten's `JsonNetSerializer` for document persistence, which is
independent of Blueprint's API serialization and remains unchanged.

#### Auth Audit
1. Count `[Resource]` vs `[FromResource]` operations
2. Map `{Auth:...}` template patterns used
3. Identify tenant-scoped vs partner-scoped vs internal operations
4. Document claim-to-context mappings from `ContosoUserAuthorisationContext`

#### OpenAPI Baseline (HARD GATE)
1. Capture current OpenAPI JSON: `curl http://localhost:{port}/openapi -o openapi-baseline.json`
2. Capture current TypeScript client output (`api.ts` from Handlebars generator)
3. These become the diff baseline — **service does not ship until OpenAPI diff is reviewed
   and TypeScript Handlebars generator produces equivalent output**

#### Dependency Audit
1. List all `Blueprint.*` package references
2. List all middleware in the pipeline
3. Identify custom middleware needing migration

---

## Proof-of-Compatibility Approach

### Step 1: Copy a Contract Project and Compile

```powershell
# Copy a small contract project to a temp location
Copy-Item -Recurse D:\Projects\Contoso\src\Apps\Analytics\Contoso.Analytics.Contract `
  D:\Projects\blueprint-source-gen\.scratch\compat-test\Analytics.Contract

# Create a minimal .csproj that references new Blueprint
# Build and check for compile errors
```

**What we're testing:**
- `ICommand<T>` / `IQuery<T>` interfaces compile
- `[RootLink]`, `[SelfLink]`, `[Link]` attributes compile
- `[Resource]`, `[FromResource]` attributes compile
- `[HttpGet]`, `[HttpPost]` etc. compile
- Return types (`OkResult<T>`, `ResourceEvent<T>`, `StatusCodeResult`, etc.) compile
- `ApiResource` base class compiles

### Step 2: Compile a Service Project

Copy the simplest service (Analytics) alongside its contract, add new Blueprint references, and compile:

```powershell
# Check: does the generated executor compile?
# Check: do handlers resolve correctly?
# Check: does Startup.cs wire up with AddBlueprintApi<T, TExec>()?
```

### Step 3: Run Existing Tests Against New Blueprint

```powershell
# Copy the test project too
# Re-target to new Blueprint
# Run: do existing unit tests pass?
```

### Step 4: OpenAPI Shape Comparison

```powershell
# Start old service, capture OpenAPI JSON
# Start new service, capture OpenAPI JSON
# Diff the two — document breaking changes for TS client
```

---

## Pre-Migration: Framework Gaps to Close

Based on analysis of the legacy app, these gaps need closing in `Symprex/blueprint` before migration:

### Type Compatibility Matrix

| Legacy App Type | Source | New Blueprint Equivalent | Action |
|---|---|---|---|
| `IQuery<T>` | Legacy Blueprint | `Blueprint.Model.IQuery<T>` | Namespace change only |
| `ICommand<T>` | Legacy Blueprint | `Blueprint.Model.ICommand<T>` | Namespace change only |
| `ApiResource` | Legacy Blueprint | `Blueprint.Http.ApiResource` (Runtime.Model) | Same base class, new namespace |
| `[SelfLink]` | Legacy Blueprint | Source-generated by `LinkGenerationModule` | Same syntax, auto-generated |
| `[RootLink]` | Legacy Blueprint | Source-generated by `LinkGenerationModule` | Same syntax, auto-generated |
| `[Resource(noun, verb, key)]` | App custom | `Blueprint.Model.Attributes.ResourceAttribute` | **Constructor compatible** — same (noun, verb, resourceKeyTemplate) signature |
| `PagedApiResource<T>` | Legacy Blueprint | `Blueprint.Runtime.Model.PagedApiResource<T>` | Namespace change |
| `OrderedPagedQuery` | Legacy Blueprint | `Blueprint.Runtime.Model.OrderedPagedQuery` | Namespace change |
| `ResourceEvent<T>` | Legacy Blueprint | `Blueprint.Runtime.Exec.ResourceEvent<T>` | **No change needed** — identical type, BP108 recognises `ICommand<ResourceEvent<T>>` directly |
| `ResourceEventDefinitionFactory` | Legacy Blueprint | `Blueprint.Runtime.Http.ResourceEventDefinition` | **No change needed** — same `For<TResource, TDomain>()` factory API |
| `StatusCodeResult` | Legacy Blueprint | `Blueprint.Runtime.Exec.StatusCodeResult` | Namespace change |
| `ApiId` | App custom | **Keep in the app** | No change needed |
| `TenantOrderedPagedQuery<T>` | App custom | **Keep in the app** (update base class import) | Carries forward |
| `TenantPagedApiResource<T>` | App custom | **Keep in the app** (update base class import) | Carries forward |
| `ContosoNouns` / `ContosoVerbs` | App custom | **Keep in the app** | No change needed |

**Key insight:** `[SelfLink]` and `[RootLink]` attributes are **source-generated into the consuming project** by the `LinkGenerationModule`. The legacy app's operations can use them with the same syntax as today — no attribute class definition needed in the app's code.

**Key insight:** New Blueprint's `[Resource(noun, verb, resourceKeyTemplate)]` constructor is compatible with the legacy app's usage. The app can either (a) use the new Blueprint `ResourceAttribute` directly or (b) keep its custom one since the source generator matches by attribute name, not type identity.

### Compile-Time Proof Results

A compile-time proof project (`.scratch/legacy-app-proof/`) validated the legacy app's patterns against the source generator on .NET 10. The proof now covers:

- **Query operations** (GET) with `IQuery<T>` returning `ApiResource`
- **Command operations** returning `ResourceEvent<T>` (POST, PUT)
- **Command operations** returning `ResourceEvent<T>` with key-only events (DELETE)
- **Command operations** returning `AcceptedResult` (HTTP 202 long-running)
- **Command operations** returning `NoResultOperationResult` (HTTP 204 fire-and-forget)
- **`[ResourceEventFamily]`** with source-generated event records (Created, Updated, Deleted)
- **`[Resource]` authorization** with noun/verb constants
- **`[FromHeader]` binding** (e.g. idempotency keys)
- **`ApiId` value-type route parameters** (handled via `[TypeConverter]` — no app changes needed)
- **Validation attributes** (`[Required]`, `[MaxLength]`, `[StringLength]`, `[MinLength]`)
- **`IValidatableObject`** cross-property validation (e.g. conditional required fields)
- **`ApiOperations` external handler classes** with `InvokeAsync` methods, backed by Blueprint's `BlueprintApiOperations` base class when needed
- **Paged resource returns** with `TenantPagedApiResource<T>` pattern

**Result: builds successfully with 0 errors, 1 advisory warning** after applying these requirements:

| Requirement | Details |
|---|---|
| **`partial` keyword** | All operation classes must be `partial` (BP001 diagnostic) |
| **`[TypeConverter]` types work automatically** | `ApiId`, `FolderReference`, `Role`, and NodaTime `Instant` all have `[TypeConverter]` attributes — Blueprint generates `TypeDescriptor.GetConverter()` calls for route/query binding with try/catch error handling. **No IParsable or TryParse needed.** |
| **Abstract generic bases must NOT implement IOperation** | `TenantOrderedPagedQuery<T>` must NOT extend `IQuery<T>` — only concrete leaf classes should, because `IOperation` requires `static abstract Configure()` which cannot be satisfied by an open generic. |
| **ResourceAttribute namespace ambiguity** | If the app imports both its own `ResourceAttribute` namespace and `Blueprint.Model.Attributes`, a CS0104 ambiguity error occurs. Solution: use explicit `using ContosoResource = Contoso.Common.Authorisation.ResourceAttribute;` or only import one namespace. |
| **ProblemDetails in JsonSerializerContext** | The `JsonSerializerContext` must include `ProblemDetails` and `ValidationProblemDetails` for HTTP error responses (BP006 diagnostic). |
| **Value-type link properties** | Fixed in source generator: custom struct types like `ApiId` in link URL placeholders now generate correct code without `?.` operator or `== null` checks. |
| **ResourceEvent<T> works unchanged** | `ICommand<ResourceEvent<T>>` return types work as-is. No migration to `ResourceEventResult<T>` needed. JSON serialization includes `$object`, `data`, and enum string values matching legacy shape. |
| **Handler migration** | Handlers using the app's own `ApiOperations` base class continue to work when that base inherits `BlueprintApiOperations` for property injection. Blueprint discovers `InvokeAsync`, `HandleAsync`, `Handle`, and `Invoke` methods. External handler classes with constructor DI are also supported. **No method renaming required.** |

### Legacy App Pattern Compatibility (Gap Analysis)

Cross-referenced the legacy app's codebase patterns against Blueprint source-gen support. **Result: 14/14 patterns fully supported.** All of its patterns have Blueprint equivalents.

| Legacy App Pattern | Status | Blueprint Location |
|---|---|---|
| `ResourceEvent<T>` (via ResourceEventResult) | ✅ | Runtime/Exec/ResourceEventResult.cs |
| `StateBasedLinkChecker<T,R>` | ✅ | Runtime/Authorization/StateBasedLinkChecker.cs |
| `HttpResult` | ✅ | Runtime/Http/HttpResult.cs |
| `IPropertyPopulator` (SetTenantMiddleware equiv) | ✅ | Runtime/Middleware/IPropertyPopulator.cs |
| Handler discovery (OperationsHandlerScanner equiv) | ✅ | SourceGenerator/Generators/Pipelines/HandlerDiscovery.cs |
| `[ServiceApiInclude]` (gateway API client decl) | ✅ | `[BlueprintClientInclude]`, completed by SourceGenerator/Generators/Clients/TypedClientGenerator.cs |
| `UpdateJwt(jwt)` | ✅ | `WithCredential(new BearerTokenCredential(jwt))` (HttpClient/IUpstreamCredential.cs) |
| `ModifyOptionsFor` | ✅ | `partial void OnConfigure(Op, ref CallOptions?)` per included operation |
| `DefaultModifyRequest` | ✅ | `protected WithRequestModifier(Action<HttpRequestMessage>)` |
| `PagedApiResource`/`OrderedPagedQuery` | ✅ | Runtime.Model/PagedApiResource.cs |
| `ResourceEventDefinition` factory | ✅ | Runtime/Http/ResourceEventDefinition.cs |
| `IApiAuthoriser` | ✅ | Runtime/Authorization/IApiAuthoriser.cs |
| `FromHeader` attribute | ✅ | Runtime.Model/Attributes/FromHeaderAttribute.cs |
| `BackgroundTaskCollector` | ✅ | Testing/BackgroundTaskCollector.cs |
| `FakeBus` (Rebus test double) | ✅ External | Use `Rebus.TestHelpers` NuGet package directly |
| `Expandable<T>` / `IResourceExpander` | ✅ | SourceGenerator/Modules/ResourceExpansion + Runtime/Expansion |
| `[AlwaysExpand]` attribute | ✅ | Runtime.Model/AlwaysExpandAttribute.cs |

**Resource expansion note:** Blueprint source-gen has **compile-time** resource expansion support that replaces the legacy app's runtime `ResourceExpandMiddleware`. The `ResourceExpansionModule` discovers `Expandable<T>` properties at compile time and generates typed expansion calls in the `PostExecution` pipeline stage. The app's `IResourceExpander` implementations (e.g., `AzureAdGroupApiResourceExpander`) can be ported directly — the interface is identical. The `?expand=` and `?expand[]=` query parameter parsing, comma-separated values, and case-insensitive matching are all handled by `ResourceExpansionRuntime`.

**Gateway migration note:** `[ServiceApiInclude]` and `ServiceApiSourceGenerator` are replaced by Blueprint's `[BlueprintClient]` and `[BlueprintClientInclude(typeof(Op))]`. The hand-written `partial` class keeps its shape; the generator completes it into `I{Class}` with one `Task<R> {Name}Async(Op operation, CallOptions? options = null, CancellationToken cancellationToken = default)` per include (`{Name}` is the type name minus one trailing `Command` or `Query`), exactly the legacy generator's interface shape, so call sites do not change. The legacy extension points map as follows:

| Legacy app | Blueprint |
|---|---|
| `[ServiceApiInclude(typeof(Op))]` | `[BlueprintClientInclude(typeof(Op))]` |
| `ServiceApiSourceGenerator` | `[BlueprintClient]` on the partial class (`TypedClientGenerator`) |
| `UpdateJwt(jwt)` | `WithCredential(new BearerTokenCredential(jwt))`, which returns a new client and leaves the original unchanged |
| `ModifyOptionsFor` | `partial void OnConfigure(Op operation, ref CallOptions? options)`, one per included operation |
| `DefaultModifyRequest` | `protected WithRequestModifier(Action<HttpRequestMessage>)`, callable from public methods that are copied onto the interface. Request URIs are still relative when modifiers run |
| Constructor-injected dependencies | A `private readonly` field with no initialiser becomes a constructor parameter after the transport |

Construct a client as `new XApi(new BlueprintHttpClient(httpClient, jsonOptions), …)`. Register it with `services.AddBlueprintClient<IXApi, XApi>((sp, client) => …)`, the call shape the legacy app uses today: it now returns the `IHttpClientBuilder`, takes no `contractsAssembly` argument and requires `XApi` to be a generated client (`IBlueprintClient<XApi>`). Request-shaping order is `OnConfigure`, the call's own `ModifyRequest`, each `WithRequestModifier` in the order added, then the credential last. See [Typed Clients](integration-packages.md#typed-clients) for the full behaviour and the BPCL diagnostics ([diagnostic reference](diagnostic-reference.md#typed-http-clients-bpcl)). The older `TypedHttpClientExtensionsGenerator`, which generates extension methods on `BlueprintHttpClient<TApp>`, now emits only for an app carrying `[BlueprintHttpClientExtensions]`. The full before/after list, including the wire changes, is in the [consumer migration guide](consumer-migration-guide.md#migrating-legacy-service-clients-to-blueprint-clients).

**App-owned source generator coexistence:** the legacy app has 3 custom generators in `Contoso.SourceGenerators` that are **orthogonal** to Blueprint source-gen and **must coexist** during and after migration:

| App Generator | Trigger | What It Generates | Blueprint Equivalent |
|---|---|---|---|
| `DtoSourceGenerator` | `[DtoMap(Type)]` | DTO mapping classes with `MapFrom(source)` | None — app-specific |
| `MetricsSourceGenerator` | `[AppCounter<T>]` | OpenTelemetry counter classes | None — app-specific |
| `ServiceApiSourceGenerator` | `[ServiceApiInclude(typeof(Op))]` | Service client interface + implementation | `[BlueprintClient]` / `[BlueprintClientInclude(typeof(Op))]` (`TypedClientGenerator`) |

Both toolchains emit `.g.cs` files with no name collisions. During migration, the app's generators keep running unchanged; Blueprint source-gen is additive. **Do not remove the app's generators.**

### Critical (Must Fix)

| Gap | Description | Status |
|-----|-------------|--------|
| **InvokeAsync handler pattern** | The legacy app's operations use `InvokeAsync()` instance methods with DI parameters, not separate `IApiOperationHandler<T>` classes. The source generator must support this "inline handler" pattern. | ✅ Already supported |
| **`IReturn<T>` marker interface** | Used by `BlueprintHttpClient` to associate operations with response types. | ✅ Available in `Blueprint.Runtime.Model` |
| **`{Auth:PropertyName}` resource key placeholders** | The legacy app uses `{Auth:AccountId}` in resource templates. Source gen must expand these from `IUserAuthorisationContext`. | ✅ Implemented (BPAU007) |
| **`ResourceEvent<T>` return type** | The legacy app's operations return `ResourceEvent<T>` extensively. Source gen must handle this as a valid result type. | ✅ Implemented |
| **`ApiResource` base class** | The legacy app's resources extend `ApiResource`. Must be available in new Blueprint. | ✅ Available in Runtime.Model |
| **`StatusCodeResult`** | The legacy app uses `StatusCodeResult` for non-content responses. | ✅ Available in `Blueprint.Runtime.Exec` |
| **`PlainTextResult`** | Used for proxied responses. | ✅ Implemented |
| **`BlueprintHttpClient`** | Inter-service HTTP calls using operation metadata. | ✅ Implemented in `Blueprint.HttpClient` package |
| **`TestApiOperationExecutor` equivalent** | In-memory test executor for unit/integration testing. | ✅ `BlueprintTestHost` in `Blueprint.Testing` package |
| **`[Permission]`/`[PermissionFor]` removal** | The legacy app doesn't use these. Remove from source generator. | ✅ **Done** — removed in this session |
| **Route deduplication** | Deduplicate ASP.NET endpoints by (route, operation) pair. | ✅ **Done** — implemented in this session |

### Important (Should Fix)

| Gap | Description | Status |
|-----|-------------|--------|
| **Rebus integration package** | `Blueprint.Rebus` — message subscription, outbox pattern | ✅ Implemented in `Blueprint.Rebus` |
| **Hangfire integration package** | `Blueprint.Tasks.Hangfire` — background task scheduling | ✅ Implemented in `Blueprint.Tasks.Hangfire` + `Blueprint.Hangfire` |
| **`OperationsHandlerScanner`** | Legacy app convention: scan `ApiOperations` base classes for handler methods | ✅ Not needed — source gen discovers `InvokeAsync` inline handlers and the app can keep its own `ApiOperations` name by inheriting `BlueprintApiOperations` |
| **NSwag → Built-in OpenAPI** | The legacy app uses NSwag server-side for OpenAPI. New Blueprint has built-in OpenAPI with pluggable security schemes. Custom Handlebars TS generator is unchanged. | ✅ Feature-complete, all required OpenAPI extensions emitted |
| **`FromResourceAttribute` with path** | `[FromResource(typeof(X), "/Tenants/{Auth:AccountId}")]` — path override variant | ✅ Supported via `PropertyOwnershipModule` |
| **`Link` attribute (non-self, non-root)** | `[Link(typeof(Resource), "/path", Rel = "name")]` — arbitrary HATEOAS links | ✅ Implemented |

### Nice to Have

| Gap | Description | Status |
|-----|-------------|--------|
| **`AppDefinition` pattern** | The legacy app uses `AppDefinition.Instance` for service-level configuration | Consumer-side pattern, no framework change needed |
| **Convention test infrastructure** | `MustHaveResourceAttributesConventionSpecification` etc. | Consumer-side, document migration |
| **`IRegistry` modular DI** | The legacy app uses `IRegistry` pattern for service discovery | Consumer-side, no framework change needed |
| **Pluggable OpenAPI security schemes** | Custom auth schemes beyond Bearer JWT | ✅ Implemented — `OpenApiInfoOptions.SecuritySchemes` |
| **OpenAPI HATEOAS metadata** | `x-links` vendor extension per operation | Low priority — links are runtime, not schema-level |

---

## Automated Migration Report (Blueprint.Codemod)

Before manually migrating any service, run the codemod tool to generate a
machine-readable migration report identifying all BPMIG diagnostics.

### Prerequisites

- The app's solution must build cleanly (`dotnet build Contoso.sln`)
- Blueprint.Codemod must be built (`dotnet build src\Blueprint.Codemod\Blueprint.Codemod.csproj -c Release`)

### Running the Codemod

```powershell
# From the blueprint repo root
dotnet run --project src\Blueprint.Codemod\Blueprint.Codemod.csproj -c Release -- \
  --solution D:\Projects\Contoso\Contoso.sln \
  --output .scratch\codemod-report
```

This produces:
- JSON migration report on stdout (pipe to file with `> report.json`)
- Reviewable artifact files in the `--output` directory

### Apply Mode (after review)

```powershell
dotnet run --project src\Blueprint.Codemod\Blueprint.Codemod.csproj -c Release -- \
  --solution D:\Projects\Contoso\Contoso.sln \
  --apply
```

### Current Status

> **Note:** As of initial proof work, the legacy app has ~95 build errors in the main
> branch. The codemod requires a clean build. Fix the app's build issues before
> running the codemod.

---

## Service-by-Service Migration Steps

### Per-Service Checklist

For each service, follow these steps:

#### 1. Create the BlueprintApp Root

```csharp
// Before (legacy Startup.cs)
services.AddBlueprintApi(b => b
    .ConfigureCommon(AppDefinition.Instance)
    .Http(h => { /* ... */ })
    .Operations(o => o.ScanCallingAssembly())
    .Executors(e => e.AddScanner<OperationsHandlerScanner>())
);

// After (new)
// In a new file: AnalyticsBlueprintApp.cs
[BlueprintAppScan(FromAssemblyOf = typeof(FindSentEmailsQuery))]
public partial class AnalyticsBlueprintApp : BlueprintApp { }
```

#### 2. Make Operations Partial

All operation classes need the `partial` keyword:

```csharp
// Before
public class FindSentEmailsQuery : IQuery<FindSentEmailsQuery.Result> { ... }

// After
public partial class FindSentEmailsQuery : IQuery<FindSentEmailsQuery.Result> { ... }
```

**Automation:** The migration analyzer `BPMIG300` flags non-partial operations.

#### 3. Update Attribute Namespaces

```csharp
// Before
using Blueprint.Configuration;
using Blueprint.Authorisation;

// After
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Model;
```

**Automation:** The codemod CLI handles namespace migration automatically.

#### 4. Update Service Registration

```csharp
// Before
services.AddBlueprintApi(b => { ... });
app.UseBlueprintApi();

// After
services.AddBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddAuditSink<ContosoAuditSink>();
    blueprint.AddResourceAuthorizationProvider<ContosoResourceAuthorizationProvider>();
    blueprint.AddUserAuthorisationContextFactory<ContosoUserContextFactory>();
    blueprint.AddBackgroundTaskScheduler<HangfireTaskScheduler>();
    blueprint.AddUnitOfWork<MartenUnitOfWork>(); // if applicable

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info =>
    {
        info.Title = "Analytics API";
        info.Version = "1.0";
    });
});

app.UseEndpoints(endpoints =>
{
    endpoints.MapBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>();
});
```

The base path and the OpenAPI description are declared in `AddBlueprintApi`, so that `BlueprintEmitOpenApi` can write
`Spec/openapi.json` at build time without starting the service (see [openapi-migration.md](openapi-migration.md)). The
older form, `MapBlueprintApi<TApp, TExec>("api/", configureOpenApi: ...)`, still works, but cannot be combined with
`BlueprintEmitOpenApi`, which never reaches `MapBlueprintApi`.

#### 5. Update Project References

```xml
<!-- Before -->
<ProjectReference Include="..\..\Blueprint\Blueprint\Blueprint.csproj" />
<ProjectReference Include="..\..\Blueprint\Blueprint.Http\Blueprint.Http.csproj" />
<ProjectReference Include="..\..\Blueprint\Blueprint.OpenApi\Blueprint.OpenApi.csproj" />

<!-- After -->
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.Runtime\Blueprint.Runtime.csproj" />
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.Runtime.Model\Blueprint.Runtime.Model.csproj" />
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.Validation\Blueprint.Validation.csproj" />
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.SourceGenerator\Blueprint.SourceGenerator.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false" />
```

#### 6. Migrate Handler Pattern

The legacy app uses two handler patterns:

**Pattern A: Inline `InvokeAsync`** (most common — ~600+ operations)
```csharp
// Already supported by source generator — no change needed
public partial class LoadAnalyticsQuery : IQuery<ProxyResult>
{
    public async Task<ProxyResult> InvokeAsync(
        IUserAuthorisationContext identity,
        HttpRequest request,
        CancellationToken token)
    {
        // Implementation unchanged
    }
}
```

**Pattern B: Separate handler class** (used via `OperationsHandlerScanner`)
```csharp
// The source generator discovers handlers from BlueprintApiOperations-derived
// base classes automatically. All four conventions are supported: Invoke,
// InvokeAsync, Handle, HandleAsync — NO rename needed.
public class AnalyticsOperations : BlueprintApiOperations
{
    public async Task<Result> HandleAsync(FindSentEmailsQuery query, ...) { ... }
}
```

#### 6b. ResourceEvent Return Types (NO CHANGE REQUIRED)

Legacy app commands that return `ResourceEvent<T>` using `ResourceEventDefinitionFactory` work **unchanged** with new Blueprint. The source generator recognises `ICommand<ResourceEvent<T>>` as a valid declared result contract (BP108 fix). No migration to `[ResourceEventFamily]` or `ResourceEventResult<T>` is required.

```csharp
// Legacy app pattern — works AS-IS with new Blueprint (no changes needed)
public static class FolderEvents
{
    private static readonly ResourceEventDefinitionFactoryWithMapper<FolderApiResource, Folder> Factory =
        ResourceEventDefinition.For<FolderApiResource, Folder>(f => new GetFolderQuery { Id = f.Id });

    public static readonly ResourceEventDefinitionWithMapper<FolderApiResource, Folder> Created = Factory.Created();
    public static readonly ResourceEventDefinitionWithMapper<FolderApiResource, Folder> Updated = Factory.Updated();
    public static readonly ResourceEventDefinitionWithMapper<FolderApiResource, Folder> Deleted = Factory.Deleted();
}

// Command declares ICommand<ResourceEvent<FolderApiResource>> — unchanged
public partial class CreateFolderCommand : ICommand<ResourceEvent<FolderApiResource>> { ... }

// Handler returns ResourceEvent<T> — unchanged
public ResourceEvent<FolderApiResource> Handle(CreateFolderCommand cmd)
{
    var folder = new Folder { ... };
    _session.Store(folder);
    return FolderEvents.Created.New(folder);
}
```

**Key points:**
- `ResourceEvent<T>` return type is fully supported — no need to change to `ResourceEventResult<T>`
- `ResourceEventDefinitionFactory` / `ResourceEventDefinition.For(...)` works unchanged
- JSON serialisation includes `$object: "event"` discriminator and string `changeType` (fixed)
- `IResourceEventAuditSink` integration fires for `ResourceEvent` results automatically
- The `[ResourceEventFamily]` pattern is available as an **optional** future improvement but is NOT required for migration

**Optional future improvement:** `[ResourceEventFamily]` with generated event records is available for
new code or gradual refactoring, but should NOT be part of the initial migration to avoid unnecessary churn.

#### 7. Verify and Run Tests

```powershell
# Build the service
dotnet build

# Run unit tests
dotnet test

# Compare OpenAPI output
# Run integration tests
```

---

## Concrete Example: Analytics Service Migration

This section walks through the actual Analytics service migration using real code from the legacy app.

### Current State

Analytics has 3 HTTP operations + ~25 Rebus event handlers:

| Operation | Type | Route | Auth |
|---|---|---|---|
| `IngestCampaignEventCommand` | `ICommand<StatusCodeResult>` | `POST /track/{type}` | `[AllowAnonymous]` |
| `GetSentEmailQuery` | `IQuery<SentEmailApiResource>` | `GET /tenants/{TenantId}/sent-emails/{Id}` | `[Resource(SentEmail, Read)]` |
| `FindSentEmailsQuery` | `TenantOrderedPagedQuery<SentEmailApiResource>` | `GET /tenants/{TenantId}/sent-emails` | `[Resource(SentEmail, Read)]` |

**Handler pattern:** `InvokeAsync` on operation class (IngestCampaignEventCommand) and separate handler classes (queries).
**Auth:** `[Resource(ContosoNouns.SentEmail, ContosoVerbNames.Read, "/Tenants/{TenantId}/SentEmails/{Id}")]`
**Serialization:** Already using `SystemTextJson` with NodaTime — no Newtonsoft migration needed.
**DB:** Dapper + PostgreSQL (no Marten).
**Rebus handlers:** CampaignEventHandler, DisclaimerEventHandler, EmailSentEventHandler, GroupEventHandler, SignatureEventHandler, UserEventHandler, etc. — these are `IHandleMessages<T>` implementations (not Blueprint operations) and continue to work via `Blueprint.Rebus`.

### Step-by-Step Transformation

#### A. Create BlueprintApp

```csharp
// New file: AnalyticsBlueprintApp.cs
using Blueprint;
using Contoso.Analytics.Contract.Api;

namespace Contoso.Analytics;

[BlueprintAppScan(FromAssemblyOf = typeof(GetSentEmailQuery))]
public partial class AnalyticsBlueprintApp : BlueprintApp { }
```

#### B. Make Operations Partial

```csharp
// Before
public class GetSentEmailQuery : IQuery<SentEmailApiResource>

// After
public partial class GetSentEmailQuery : IQuery<SentEmailApiResource>
```

#### C. Move Handler Logic Into Operations (or keep separate)

**Option 1: Inline handler** (preferred for simple operations)
```csharp
public partial class GetSentEmailQuery : IQuery<SentEmailApiResource>
{
    [Required]
    [FromAuthContext]
    public ApiId TenantId { get; set; }

    [Required]
    public string Id { get; set; } = null!;

    public async Task<SentEmailApiResource> HandleAsync(
        AnalyticsDatabase analyticsDatabase)
    {
        // Handler logic moved here from GetSentEmailQueryHandler
    }
}
```

**Option 2: Keep separate handler** (register as `IApiOperationHandler<T>`)
```csharp
public class GetSentEmailQueryHandler : IApiOperationHandler<GetSentEmailQuery>
{
    private readonly AnalyticsDatabase _db;
    public GetSentEmailQueryHandler(AnalyticsDatabase db) => _db = db;

    public async ValueTask<object> Handle(GetSentEmailQuery op, ApiOperationContext ctx)
    {
        // Existing logic, adapted signature
    }
}
```

#### D. Update Startup.cs

```csharp
// Before
services.AddBlueprintApi(b => b
    .ConfigureCommon(AppDefinition.Instance)
    .Http(h => { h.Json(j => j.SerializerOptions.ConfigureForNodaTime(...)); })
    .RebusConsumer(r => { r.Subscribe<CampaignEditedEvent>(); /* ... */ })
    .Executors(e => e.AddScanner<OperationsHandlerScanner>())
    .Operations(o => o.ScanCallingAssembly().Scan(typeof(IAnalyticsApi).Assembly))
    .AddAuthentication(a => a.UseContextLoader<ContosoUserAuthorisationContextFactory>())
    .AddAuthorisation()
    .UseRebus());

// After
services.AddBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider<ContosoResourceAuthorizationProvider>();
    blueprint.AddUserAuthorisationContextFactory<ContosoUserAuthorisationContextFactory>();

    blueprint.ConfigureJson(json =>
    {
        json.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    });

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info =>
    {
        info.Title = AppDefinition.Instance.OpenApiTitle;
        info.Version = "1.0";
    });
});

services.AddBlueprintRebus(rebus =>
{
    rebus.Subscribe<CampaignEditedEvent>();
    rebus.Subscribe<CampaignCreatedEvent>();
    // ... all subscriptions
});

// In Configure:
app.UseEndpoints(endpoints =>
{
    endpoints.MapBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>();
});
```

#### E. Update .csproj References

```xml
<!-- Remove -->
<ProjectReference Include="..\..\Blueprint\Blueprint\Blueprint.csproj" />
<ProjectReference Include="..\..\Blueprint\Blueprint.Http\Blueprint.Http.csproj" />

<!-- Add -->
<ProjectReference Include="path\to\Blueprint.Runtime\Blueprint.Runtime.csproj" />
<ProjectReference Include="path\to\Blueprint.Runtime.Model\Blueprint.Runtime.Model.csproj" />
<ProjectReference Include="path\to\Blueprint.SourceGenerator\Blueprint.SourceGenerator.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false" />
<ProjectReference Include="path\to\Blueprint.Rebus\Blueprint.Rebus.csproj" />
```

#### F. Verify

1. `dotnet build` — should compile with source-gen generating executor + descriptors
2. Compare OpenAPI output against baseline
3. Run existing tests (update test infrastructure if needed)

---

## Concrete Example: EventStore Service Migration

EventStore has 2 HTTP operations (both queries), focused on audit event retrieval.

### Current State

| Operation | Type | Route | Auth |
|---|---|---|---|
| `GetApiEventQuery` | `IQuery<ApiEventApiResource>` | `GET /tenants/{TenantId}/apiEvents/{Id}` | `[Resource(ApiEvent, Read)]` |
| `GetApiEventsQuery` | `IQuery<ApiEventListApiResource>` | `GET /tenants/{TenantId}/apiEvents` | `[Resource(ApiEvent, Read)]` |

**Handler pattern:** `HandleAsync` on separate handler classes.
**Auth:** `[Resource(ContosoNouns.ApiEvent, ContosoVerbNames.Read, "/Tenants/{TenantId}")]`
**DB:** Repository pattern (IApiEventRepository).
**Rebus:** `BusResourceEventAuditRepository` publishes `ResourceEventCreatedEvent` via Rebus.

### Step-by-Step Transformation

#### A. Create BlueprintApp

```csharp
[BlueprintAppScan(FromAssemblyOf = typeof(GetApiEventQuery))]
public partial class EventStoreBlueprintApp : BlueprintApp { }
```

#### B. Make Operations Partial

```csharp
// GetApiEventQuery.cs
[SelfLink(typeof(ApiEventApiResource), "/tenants/{TenantId}/apiEvents/{Id}")]
[Resource("ApiEvent", "Read")]
public partial class GetApiEventQuery : IQuery<ApiEventApiResource>
{
    [Required] public string TenantId { get; set; } = null!;
    [Required] public string Id { get; set; } = null!;

    public async Task<ApiEventApiResource> HandleAsync(IApiEventRepository repository)
    {
        // Port handler logic from GetApiEventQueryHandler
    }
}
```

#### C. Startup Changes

```csharp
services.AddBlueprintApi<EventStoreBlueprintApp, EventStoreBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider<ContosoResourceAuthorizationProvider>();

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info => { info.Title = "EventStore API"; info.Version = "1.0"; });
});

app.MapBlueprintApi<EventStoreBlueprintApp, EventStoreBlueprintAppExecutor>();
```

#### D. Verify

Same as Analytics: build, OpenAPI diff, test migration.

---

## Concrete Example: Templates Service Migration

Templates is the simplest service — one single query operation.

### Current State

| Operation | Type | Route | Auth |
|---|---|---|---|
| `GetTemplatesQuery` | `IQuery<TemplateApiResource[]>` | `GET /templates` | `[MustBeAuthenticated]` |

**Handler pattern:** `HandleAsync` on separate handler class.
**Auth:** `[MustBeAuthenticated]` (no resource-based auth).
**DB:** Custom `TemplateLoader` service.
**Dependencies:** Minimal — good canary for basic migration.

### Step-by-Step Transformation

#### A. Create BlueprintApp

```csharp
[BlueprintAppScan(FromAssemblyOf = typeof(GetTemplatesQuery))]
public partial class TemplatesBlueprintApp : BlueprintApp { }
```

#### B. Make Operations Partial

```csharp
[SelfLink(typeof(PagedApiResource<TemplateApiResource>), "/templates")]
[HttpGet]
[MustBeAuthenticated]
public partial class GetTemplatesQuery : IQuery<TemplateApiResource[]>
{
    public async Task<TemplateApiResource[]> HandleAsync(TemplateLoader templateLoader)
    {
        // Port handler logic
    }
}
```

#### C. Startup Changes

```csharp
services.AddBlueprintApi<TemplatesBlueprintApp, TemplatesBlueprintAppExecutor>(blueprint =>
{
    // No resource auth needed — only [MustBeAuthenticated]
    blueprint.ConfigureJson(json =>
    {
        json.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    });

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info => { info.Title = "Templates API"; info.Version = "1.0"; });
});

app.MapBlueprintApi<TemplatesBlueprintApp, TemplatesBlueprintAppExecutor>();
```

#### D. Verify

This is the ideal "smoke test" service — if Templates migrates cleanly, the basic
infrastructure is correct.

---

## Concrete Example: Generation Service Migration

Generation is medium complexity — 6 operations with Marten, Rebus, and Hangfire.

### Current State

| Operation | Type | Route | Auth |
|---|---|---|---|
| `GenerateSignatureCommand` | `IQuery<GeneratedSignatureApiResource>` | `POST /signatures/generate` | `[AllowAnonymous]` |
| `GenerateUserTemplateCommand` | `ICommand<GeneratedUserTemplateApiResource>` | `POST /templates/tenants/{TenantId}/users/{UserId}/generate` | `[AllowAnonymous]` |
| `GetGenerationLogQuery` | `IQuery<GenerationLogApiResource>` | `GET /logs/{TenantId}/{Id}` | `[Resource(GenerationLog, Read)]` |
| `GetTenantMetadataCommand` | `IQuery<TenantMetadataApiResource>` | `POST /tenant-metadata` | `[AllowAnonymous]` |
| `GetTenantRelayStatusQuery` | `IQuery<OkResult<TenantRelayStatusApiResource>>` | `GET /tenant-metadata/relay-status` | `[AllowAnonymous]` |
| `MatchSignaturesQuery` | `IQuery<SignaturePreviewApiResource>` | `POST /signatures/match` | `[Resource(CompiledSignature, Read)]` + `[Resource(MyCompiledSignature, Read)]` |

**Handler pattern:** Mixed — `InvokeAsync` and `HandleAsync`.
**Auth:** Mix of `[AllowAnonymous]` and `[Resource]` with multiple scope pairs on MatchSignaturesQuery.
**DB:** Marten (`IDocumentSession`) for document queries and batch operations.
**Rebus:** `IBus` for publishing events (UserSeenForInjectionEvent, etc.).
**Hangfire:** Background job processing for signature generation.

### Key Migration Notes

1. **MatchSignaturesQuery has dual `[Resource]` attributes** — both CompiledSignature/Read and MyCompiledSignature/Read.
   Blueprint handles this with any-of semantics: if the user has either scope, authorization passes.

2. **GenerateSignatureCommand is typed as IQuery but uses POST** — this is because it has side effects
   (generating signatures) but returns a result. Use `[HttpPost]` to keep the POST method.

3. **Marten IDocumentSession** — inject directly via handler DI parameters. Blueprint.Marten's
   `MartenUnitOfWork` handles `SaveChangesAsync` in the UnitOfWork pipeline stage.

4. **Complex handler dependencies** (5-7 parameters) — Blueprint's handler DI injection supports this.
   Example: `InvokeAsync(GenerateSignatureCommand, IDocumentSession, IOptions<InjectionOptions>,
   ITenantDetailsLoader, VerboseLoggingManager, ISignatureGenerator, IBus, ISignatureGenerationLogStore)`.

5. **Rebus event handler** (`EnableVerboseGenerationLoggingHandler`) — this is an `IHandleMessages<T>`
   implementation, not a Blueprint operation. It continues to work via Blueprint.Rebus.

### Step-by-Step Transformation

#### A. Create BlueprintApp

```csharp
[BlueprintAppScan(FromAssemblyOf = typeof(GenerateSignatureCommand))]
public partial class GenerationBlueprintApp : BlueprintApp { }
```

#### B. Operations (example: MatchSignaturesQuery)

```csharp
[RootLink("/signatures/match")]
[HttpPost]
[Resource("CompiledSignature", "Read")]
[Resource("MyCompiledSignature", "Read")]
public partial class MatchSignaturesQuery : IQuery<SignaturePreviewApiResource>
{
    // Properties...

    public async Task<SignaturePreviewApiResource> InvokeAsync(
        MatchSignaturesQuery query,
        IDocumentSession db,
        ISignatureGenerator generator,
        IBus bus,
        BillingApiStateLoader billingLoader)
    {
        // Existing handler logic
    }
}
```

#### C. Startup Changes

```csharp
services.AddBlueprintApi<GenerationBlueprintApp, GenerationBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider<ContosoResourceAuthorizationProvider>();
    blueprint.AddUnitOfWork<MartenUnitOfWork>();
    blueprint.AddBackgroundTaskScheduler<HangfireTaskScheduler>();

    blueprint.ConfigureJson(json =>
    {
        json.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    });

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info => { info.Title = "Generation API"; info.Version = "1.0"; });
});

services.AddBlueprintRebus(rebus =>
{
    rebus.Subscribe<EnableVerboseGenerationLogging>();
});

app.MapBlueprintApi<GenerationBlueprintApp, GenerationBlueprintAppExecutor>();
```

#### D. Verify

In addition to standard checks, Generation requires:
- Marten document session injection works
- Hangfire background task scheduling works
- Multiple `[Resource]` attributes produce correct any-of authorization
- `OkResult<T>.WithCacheControl()` cache headers are preserved

---

## OpenAPI & TypeScript Client Generation

### Current Legacy App Setup
- Uses NSwag on the **server side** for OpenAPI document generation (NJsonSchema-based)
- TypeScript API clients are generated using **custom Handlebars templates** (NOT NSwag CLI)
- Three frontend apps each have their own generator: Admin, Portal, Partners
- Generator lives in `frontend/apps/{app}/src/openapi/generator/index.mts`
- Templates: `api.handlebars`, `apiInner.handlebars`, `model.handlebars`, `index.handlebars`
- OpenAPI specs are saved to disk (e.g. `src/Apps/Portal/.../Spec/openapi.json`)
- TS generation runs via `npm run openapi` in each frontend app

### Critical OpenAPI Features Used by the Legacy App's TypeScript Generator

| Feature | Used By Templates | Blueprint Status |
|---------|-------------------|------------------|
| `operationId` | Method naming (`apiInner.handlebars`) | ✅ Emitted |
| `tags` | API class grouping | ✅ Emitted |
| `$ref` to `components/schemas` | Type resolution | ✅ Emitted |
| `parameters` array | Method signatures | ✅ Emitted |
| `requestBody` | POST/PUT body param | ✅ Emitted |
| `responses` | Return types | ✅ Emitted |
| `enum` values | Enum generation (`model.handlebars`) | ✅ Emitted |
| `x-links` | HATEOAS method generation | ✅ Emitted |
| `x-enumNames` | Enum member naming | ✅ Emitted (+ `x-enum-varnames`) |
| `nullable` | Optional type unions | ✅ Emitted |
| `oneOf` | Discriminated unions | ✅ Emitted |
| `required` array | Optional vs required params | ✅ Emitted |
| `title` on properties | NOT USED by templates | ✅ Safe to omit |

### Migration Path

1. **New Blueprint replaces NSwag server-side**: Built-in OpenAPI generator replaces
   `NSwag.AspNetCore` + `NJsonSchema` on the server. The custom Handlebars TypeScript
   generator is unchanged — it continues reading OpenAPI JSON from disk.

2. **Verify OpenAPI shape compatibility**:
   ```powershell
   # Start old service, save spec
   curl http://localhost:5000/openapi -o old-spec.json

   # Start new service, save spec
   curl http://localhost:5000/api/.blueprint/openapi.json -o new-spec.json

   # Compare with openapi-diff or manual review
   npx openapi-diff old-spec.json new-spec.json
   ```

3. **Key differences to document**:
   - Endpoint path: the document is at `/api/.blueprint/openapi.json`, and legacy's `/api/openapi` still serves it (or
     the Scalar page for a browser), so callers of the legacy address need no change
   - `operationId` format: the same as legacy — `Query`/`Command` removed anywhere in the C# type name, then legacy's
     PascalCasing, which folds acronyms (`GetTemplate` for `GetTemplateQuery`, `GetvCardConfiguration` for
     `GetVCardConfigurationQuery`, `GetInvoicesv2` for `GetInvoicesV2Query`)
     — the app's `PortalOperationScannerConvention` strips app prefix; declare
     `[BlueprintAppOperationNames(Remove = "Portal")]` on the app root
   - Response shapes: `200 OK` vs `201 Created` — new Blueprint infers from result types
   - Security scheme: New Blueprint writes `bearerAuth` with document-level hoisting
   - Schema naming: Configurable via `SchemaNameFormatter` delegate
   - **Query parameter naming**: Legacy Blueprint uses **PascalCase** (`?Id=...&TenantId=...`);
     new Blueprint uses **camelCase** (`?id=...&tenantId=...`), matching `System.Text.Json`
     naming policy and modern REST conventions. TypeScript clients that construct query URLs
     will need the parameter names updated to lowercase-first. This affects `parameters` entries
     in the OpenAPI spec and all query string construction in frontend code.

4. **TS client generation command** (post-migration):
   ```powershell
   # Save the new OpenAPI spec to disk (replacing the old one)
   curl http://localhost:5000/api/.blueprint/openapi.json -o src/Apps/Portal/.../Spec/openapi.json
   
   # Run the existing Handlebars generator unchanged
   cd frontend/apps/portal && npm run openapi
   ```

5. **Schema naming convention**: New Blueprint uses full CLR type name with underscores
   (e.g., `Contoso_Portal_Contract_Api_TemplateApiResource`). Legacy Blueprint
   used shorter names. Configure via `SchemaNameFormatter`:
   ```csharp
   blueprint.ConfigureOpenApi(options =>
   {
       options.SchemaNameFormatter = clrName => clrName
           .Replace("Contoso.", "")
           .Replace("ApiResource", "")
           .Replace(".", "");
   });
   ```

### Action Items
- [ ] Create an OpenAPI comparison test that captures old vs new specs *(requires running the legacy app's services)*
- [ ] Verify Handlebars templates produce identical `api.ts` from new spec *(diff test)*
- [ ] Document any `operationId` or schema naming differences for frontend team

---

## BlueprintHttpClient Migration

### Current Architecture
- `BlueprintHttpClient` wraps `HttpClient` for typed inter-service calls
- Operations implement `IReturn<TResponse>` marker interface
- Client reads operation metadata (`ApiDataModel`) to build HTTP requests
- Handles JSON serialization, validation errors (422), and API errors (4xx+)
- 238 lines of implementation in `Contoso.Common.Core`

### New Architecture

**Option A: Source-Generated HTTP Client** (preferred)
The source generator can emit a typed HTTP client per `BlueprintApp`:

```csharp
// Generated: AnalyticsBlueprintAppHttpClient
public sealed class AnalyticsBlueprintAppHttpClient
{
    // Generated per-operation methods with typed input/output
    public Task<FindSentEmailsQuery.Result> CallAsync(
        FindSentEmailsQuery query,
        CallOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Generated: knows the HTTP method, URL template, and response type at compile time
        // No reflection, no ApiDataModel lookup
    }
}
```

**Option B: Runtime Client with Generated Metadata** (simpler migration)
Keep `BlueprintHttpClient` but feed it source-generated metadata instead of runtime-discovered metadata. The client reads from `BlueprintApp.Operations` instead of `ApiDataModel`.

### Action Items
- [x] `Blueprint.HttpClient` project exists with `BlueprintHttpClient<TApp>` using generated descriptors
- [x] `TypedHttpClientExtensionsGenerator` generates per-operation extension methods
- [x] Gateway sample project (`Blueprint.SourceGenerator.Sample.Gateway`) with 6 E2E tests proves inter-service HTTP client story
- [x] 12 HTTP client tests covering: GET queries, POST commands, validation errors, not-found, conflict, delete

### Gateway Migration Pattern

The legacy app's gateways use typed API client interfaces to call downstream services. The migration
replaces the old `ServiceApiInclude` attribute + code-generated typed client with the
generated `[BlueprintClient]` typed client (a mockable `IXApi`/`XApi` pair).

#### Current Legacy App Gateway Architecture

Each gateway project:
1. Defines its own operations (e.g., `VCardGatewayGenerateVCardQuery`)
2. Injects a typed API client (e.g., `IVCardApi`) via constructor parameter injection
3. Registers the client via `services.AddBlueprintClient<IVCardApi, VCardApi>(...)` (the same call after migration, where `VCardApi` is a generated `[BlueprintClient]`)
4. Uses an `IOperationScannerConvention` to strip the gateway prefix from operation names

**Typed Client Registration (legacy app):**
```csharp
// Current legacy app pattern in VCardGatewayRegistry.cs
services.AddBlueprintClient<IVCardApi, VCardApi>((s, c) =>
{
    HttpClientHelpers.AddAuthorizationHeaderIfPresent(s, c);
    c.BaseAddress = new Uri($"{internalServiceEndpoints.VCard}/api/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
```

**Handler Pattern (legacy app):**
```csharp
public class VCardGatewayGenerateVCardQueryHandler : BlueprintApiOperations
{
    public async Task<HttpResult> HandleAsync(
        VCardGatewayGenerateVCardQuery operation,
        IVCardApi vCardApi,        // injected typed API client
        ILogger<...> logger)
    {
        var result = await vCardApi.GenerateVCardAsync(new GenerateVCardQuery { ... });
        return new PlainTextResult(result.RenderedTemplate) { ContentType = "text/vcard" };
    }
}
```

#### Migrated Gateway Architecture

**Step 1: Declare the client as a generated `[BlueprintClient]`, keeping `IVCardApi`:**
```csharp
// The generator completes this class and emits IVCardApi with one method per included operation.
[BlueprintClient]
[BlueprintClientInclude(typeof(GenerateVCardQuery))]
public partial class VCardApi;
```

**Step 2: Register it for the caller.** `AddCallerBlueprintClient` is `AddBlueprintClient` with the caller's
`Authorization` header applied to each resolved client as a per-call credential, so the token is no longer copied onto
the named client's default headers:
```csharp
services.AddCallerBlueprintClient<IVCardApi, VCardApi>((s, c) =>
{
    c.BaseAddress = new Uri($"{internalServiceEndpoints.VCard}/api/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
```

**Step 3: Handlers keep injecting `IVCardApi`:**
```csharp
public async Task<HttpResult> HandleAsync(
    VCardGatewayGenerateVCardQuery operation,
    IVCardApi vCardApi,        // unchanged: still the mockable interface
    ILogger<...> logger)
{
    var result = await vCardApi.GenerateVCardAsync(new GenerateVCardQuery { ... });
    return new PlainTextResult(result.RenderedTemplate) { ContentType = "text/vcard" };
}
```

**Alternative: an app-bound client.** Where the gateway wants no hand-declared client class, register
`BlueprintHttpClient<VCardBlueprintApp>` instead and call the generated extension methods
(`[BlueprintHttpClientExtensions]`). This replaces `IVCardApi` in every handler, so it is a larger change and not the
default path:
```csharp
services.AddBlueprintHttpClient<VCardBlueprintApp>((sp, client) =>
{
    HttpClientHelpers.AddAuthorizationHeaderIfPresent(sp, client);
    client.BaseAddress = new Uri($"{internalServiceEndpoints.VCard}/api/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

// In the handler:
var result = await vCardClient.GenerateVCardAsync(new GenerateVCardQuery { TenantId = tenantId, UserId = userId });
```

**Step 4: Operation scanner convention replacement:**

The legacy app's gateways use `IOperationScannerConvention` to strip prefixes from operation names
(e.g., `VCardGatewayGenerateVCardQuery` → `GeneratevCard` in the API surface: legacy's casing had already folded the
second `VCard` to `vCard`, so only the leading `VCardGateway` matched).

In new Blueprint, operation names are formed as legacy formed them (`Query`/`Command` removed anywhere, then legacy's
PascalCasing). The convention is replicated by declaring `[BlueprintAppOperationNames(Remove = "VCardGateway")]` on the
gateway's `BlueprintApp` root, which removes every occurrence of that text from the cased name of each operation it hosts
(`VCardGatewayGenerateVCardQuery` → `VCardGatewayGeneratevCard` → `GeneratevCard`), for the descriptor and so for every
reader of its name.
Renaming the gateway operations directly remains an alternative.

#### Legacy App Gateway Inventory

| Gateway | Operations | Downstream Clients | Scanner Convention |
|---------|-----------|-------------------|-------------------|
| VCard.Gateway | 1 | `IVCardApi` | Strips "VCardGateway" |
| Microsoft365.Gateway | 1 | `IMicrosoft365Api` | Strips "Microsoft365Gateway" |
| ETA.Gateway | 2 | `IExchangeTransportAgentApi`, `IGenerationApi` | None |
| Import.Gateway | 8 | `IImportServiceApi` | Strips "ImportGateway" |
| Partners.Gateway | 0 (proxy) | `IPartnersApi`, `IIdentityApi`, `IPortalApi` | Strips "PartnersGateway" |

#### Key Differences

| Aspect | Legacy App | Blueprint Source-Gen (interface-preserving) | Alternative: app-bound client |
|--------|---------------|---------------------|---------------------|
| Client type | Interface + class (`IVCardApi` / `VCardApi`) | Same pair; `VCardApi` is a generated `[BlueprintClient]` | `BlueprintHttpClient<VCardBlueprintApp>` |
| Registration | `AddBlueprintClient<IVCardApi, VCardApi>` | `AddCallerBlueprintClient<IVCardApi, VCardApi>` | `AddBlueprintHttpClient<VCardBlueprintApp>` |
| Handler dependency | `IVCardApi` | `IVCardApi` (unchanged) | `BlueprintHttpClient<VCardBlueprintApp>` |
| Method generation | Old Blueprint codegen → methods on class | Source generator → methods on the client class, each calling its operation's builders with the reader its call plan selects | Source generator → extension methods |
| Metadata source | `ServiceApiInclude` + `ApiDataModel` | None at run time: the generator emits each call from a compile-time call plan (HTTP method, URL, reader and request metadata), so no app or descriptor registration is needed | Generated `ApiOperationDescriptor` |
| Auth propagation | `HttpClientHelpers.AddAuthorizationHeaderIfPresent` | Per-call `CallerAuthorizationCredential`, applied by the registration | Same (configuration callback) |
| URL construction | Runtime from `ApiDataModel` | Typed per-operation builders the generator emits (`Op.Http.BuildUrl` / `AppendQueryString`) | Source-generated `BuildUrl()` |
| Error handling | `ApiException` | `ApiException` (same shape) | `ApiException` (same shape) |

---

## Testing Infrastructure

### Current Legacy App Testing
- `TestApiOperationExecutor`: In-memory executor for unit tests
- `ApiOperationContextSetup`: Fluent context builder
- `ResultTestingExtensions`: Result type assertions
- 42 test projects, xUnit + FluentAssertions + NSubstitute

### New Testing Infrastructure

We need to provide:

1. **`BlueprintTestExecutor<TApp, TExec>`** — In-memory executor
   ```csharp
   var executor = BlueprintTestExecutor.Create<MyApp, MyAppExecutor>(
       services => { /* register test doubles */ });

   var result = await executor.ExecuteAsync(new GetTemplateQuery { Id = "123" });
   result.Should().BeOfType<OkResult<Template>>();
   ```

2. **`BlueprintTestContext`** — Test context builder
   ```csharp
   var context = executor.CreateContext(new GetTemplateQuery { Id = "123" })
       .WithUser(claims => claims.AddClaim("sub", "user-1"))
       .WithService<ITemplateStore>(mockStore);
   ```

3. **Assertion extensions** — For result types
   ```csharp
   result.ShouldBeOk<Template>(t => t.Id.Should().Be("123"));
   result.ShouldBeNotFound();
   result.ShouldBeValidationFailed("Name", "Name is required");
   ```

### Action Items
- [x] Create `Blueprint.Testing` project in Symprex/blueprint — **Done** (`Blueprint.Testing` with 69 tests)
- [x] Implement `BlueprintTestHost` using generated pipelines — **Done** (WebApplicationFactory-based fixture)
- [x] Implement context builder with user/service configuration — **Done** (claim-based identity helpers, tenant context)
- [x] Implement result assertion extensions — **Done** (result type assertions)
- [x] Port the legacy app's key test patterns to validate infrastructure — **Done** (documented in `docs/testing-migration.md`)

---

## Rebus Integration

### Current Legacy App Pattern
```csharp
// Startup
.RebusConsumer(c =>
{
    c.Subscribe<TenantSignedUpEvent>();
    c.Subscribe<ImportRunStartedEvent>();
    // ... 17+ subscriptions per service
})

// BlueprintRebusConfiguration registers Rebus message types as Blueprint operations
// Messages are dispatched through the Blueprint pipeline (validation, auth, etc.)
```

### New Blueprint Integration

`Blueprint.Rebus` and its auto-detecting pipeline module are already implemented.
When a consumer project references `Blueprint.Rebus`, the `RebusTransactionModule`
activates automatically — no companion generator or manual module composition required:

```csharp
// Registration — Rebus subscriptions are registered alongside Blueprint
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddRebus(rebus =>
    {
        rebus.Subscribe<TenantSignedUpEvent>();
        rebus.Subscribe<ImportRunStartedEvent>();
    });
});
```

**Implementation (already complete):**
- `RebusTransactionModule` auto-detects Rebus in the compilation and adds transaction start/commit steps
- No companion generator needed — module is in the default pipeline config
- `[NoRebusTransaction]` attribute to opt out of transaction wrapping per operation
- Message types registered as Blueprint operations via `IHandleMessages<T>` discovery
- Outbox pattern integration with `IMessageOutbox` + `Blueprint.Marten`
- Transaction coordination with UnitOfWork via `OutboxPublishingSessionListener`

**Legacy app Rebus scale (measured):**
- 54+ `IHandleMessages<T>` implementations across all services
- `BlueprintRebusConfiguration.Subscribe<T>()` pattern for message subscriptions
- `RebusHandleMessageOperationExecutorBuilderScanner` auto-discovers handlers
- Portal has the most subscriptions (~17+ event types)

### Message Routing

The legacy app uses `[BusMessage("queueName", topicName: "topic")]` + `RebusTypeBasedAttributeRouter` for routing messages to the correct queue. Blueprint now has equivalent support:

```csharp
// In contract assembly (references Blueprint.Runtime.Model only, no Rebus dependency)
[BusMessage("analytics-queue", TopicName = "campaign-edited")]
public class CampaignEditedEvent { ... }

// In service startup — registers router + topic convention in one call
services.AddRebus(configure => configure
    .Routing(r => r.UseBusMessageAttributeRouting())
    // ...
);
```

**Routing components:**
- `[BusMessage]` attribute in `Blueprint.Runtime.Model.Messaging` — lightweight, no Rebus dependency
- `BusMessageAttributeRouter` : `IRouter` — reads queue name from attribute
- `BusMessageTopicNameConvention` : `ITopicNameConvention` — reads topic from attribute, falls back to Rebus default
- `UseBusMessageAttributeRouting()` extension — one-liner registration for both router + convention

**App custom topic convention:** the app's `SimplifiedTypeTopicNameConvention` (strips `Contoso.` prefix, kebab-cases) is handled by subclassing `BusMessageTopicNameConvention` and overriding `GetDefaultTopicName()`:

```csharp
public class ContosoTopicNameConvention : BusMessageTopicNameConvention
{
    public ContosoTopicNameConvention(BusMessageRoutingResolver resolver) : base(resolver) { }

    protected override string GetDefaultTopicName(Type messageType)
        => messageType.FullName!.Replace("Contoso.", "").Kebaberize();
}

// Registration
services.AddRebus(configure => configure
    .Routing(r => r.UseBusMessageAttributeRouting(new ContosoTopicNameConvention(new BusMessageRoutingResolver())))
);
```

### Action Items
- [x] Create `Blueprint.Rebus` project — **Done**
- [x] Implement `BlueprintRebusMessageHandler` — **Done** (auto-detecting module)
- [x] Implement `AddRebus()` extension on `BlueprintServiceBuilder` — **Done**
- [x] Add Rebus integration tests — **Done** (Blueprint.Rebus has test coverage)
- [x] Auto-detect Rebus in default pipeline config — **Done** (no companion generator needed)
- [x] Add `[BusMessage]` attribute-based routing — **Done** (31 tests, commit `d969243a`)
- [ ] Test with Azure Service Bus transport (requires the legacy app's infrastructure)

---

## Hangfire Integration

### Current Legacy App Pattern
```csharp
// BlueprintTasksBuilder.UseHangfire() registers:
// - IBackgroundTaskScheduleProvider (HangfireBackgroundTaskScheduleProvider)
// - IRecurringTaskProvider (HangfireRecurringTaskProvider)
```

### New Blueprint Integration

`Blueprint.Tasks.Hangfire` and `Blueprint.Hangfire` are already implemented:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddBackgroundTaskScheduler<HangfireBackgroundTaskScheduler>();
    blueprint.AddRecurringTaskProvider<HangfireRecurringTaskProvider>();
});
```

**Legacy app Hangfire patterns (measured):**
- Custom `RecurringJobPartitionedSqlServerStorage` for multi-tenant job isolation
- `RecurringJobManagerRegistrationHostedService` registers recurring jobs at startup
- `TriggerScheduledMessageCommand` operation for Hangfire job management
- The custom storage class is app-specific and stays in the app

### Action Items
- [x] Create `Blueprint.Tasks.Hangfire` project — **Done** (also `Blueprint.Hangfire` for scheduling)
- [x] Implement `HangfireBackgroundTaskScheduler : IBackgroundTaskScheduler` — **Done**
- [x] Implement recurring task support — **Done** (`HangfireRecurringTaskProvider`)

---

## Authorization Migration

The legacy app has a layered authorization model that maps cleanly to new Blueprint's split interfaces:

### Current Legacy App Authorization Stack

| Class | Role | New Blueprint Equivalent |
|-------|------|-------------------------|
| `ScopeApiAuthoriser` | Checks OAuth scopes + tenant access | Register as `IApiAuthoriser` (backward compatible) |
| `ContosoClaimsApiAuthoriser` | Claims-based resource permission checks | Register as `IApiAuthoriser` |
| `IContosoResourceKeyExpander` (async) | Expands resource keys via DB lookups | Custom `IApiAuthoriser` implementation (see below) |
| `IContosoClaimInspector` (async) | Inspects claims with async expansion | Consumer-side interface, called from authoriser |
| `ResourcePermissionsFeatureData` | Per-operation resource key templates + scope pairs | Set via runtime `SetFeatureData<T>()` during startup |

### Migration Approach

#### 1. Keep `ScopeApiAuthoriser` / `ContosoClaimsApiAuthoriser` As-Is

New Blueprint's `IApiAuthoriser : IOperationAuthoriser, ILinkVisibilityAuthoriser` is backward-compatible:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    // These work unchanged — they implement IApiAuthoriser
    blueprint.AddOperationAuthoriser<ScopeApiAuthoriser>();
    blueprint.AddOperationAuthoriser<ContosoClaimsApiAuthoriser>();
});
```

Since v1.0.6 every operation is authorised as legacy's `AuthorisationMiddlewareBuilder` authorised it, including one with
no `[RootLink]`, `[SelfLink]` or `[Link]` executed in process (its user is the context's `UserPrincipal`): with no user it
is refused ("Access denied. Anonymous access is not allowed.", which `ApiFixture` throws as legacy's
`UnauthorizedException`), and by a user these authorisers are asked. Neither happens for an operation whose descriptor
allows anonymous access or an execution that skips authorisation. A background task's descriptor allows it as it is made,
and every message subscribed in a Startup's `AddBlueprintRebusConsumer` allows it from start-up, as legacy's
`RebusScannerConvention` made it — so a message runs without reaching `ContosoClaimsApiAuthoriser` whether `ApiFixture`
executes it with no user or with the ambient one. An unlinked operation that is neither, executed in a test with no user,
must be given one, as it had to be under legacy. See the v1.0.6 behaviour change in
[consumer-migration-guide.md](consumer-migration-guide.md).

#### 2. Populate `ResourcePermissionsFeatureData` at Startup

Legacy Blueprint populated this during `DataModel.Build()`. In the new model, populate it after registration:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.ConfigureApp(app =>
    {
        // Populate resource permissions from [Resource] attributes at startup
        foreach (var descriptor in app.Operations)
        {
            var resourceAttrs = descriptor.OperationType
                .GetCustomAttributes<ResourceAttribute>(inherit: true);

            if (resourceAttrs.Length > 0)
            {
                descriptor.SetFeatureData(new ResourcePermissionsFeatureData
                {
                    ResourceKeyTemplates = resourceAttrs
                        .Select(a => a.Template)
                        .ToArray(),
                    ExpectedOneOfScopePairs = resourceAttrs
                        .Select(a => new ScopePair(a.Noun, a.Verb))
                        .ToArray(),
                    SpecialPermission = descriptor.OperationType
                        .GetCustomAttribute<AllowAnonymousAttribute>(),
                });
            }
        }
    });
});
```

#### 3. `IContosoResourceKeyExpander` (Async) — No Framework Change Needed

The app's async expander is a consumer-level concern. The async expansion runs INSIDE `ContosoClaimsApiAuthoriser.CanExecuteOperationAsync()`, which is already called from the generated pipeline's authorization stage (via `IApiAuthoriser`). The pipeline awaits it — no synchronous constraint.

#### 4. Removed `[Permission]`/`[PermissionFor]` from Blueprint

The legacy app exclusively uses `[Resource]`-based authorization, so Blueprint no longer carries built-in
`[Permission]` or `[PermissionFor]` attribute support. The framework now stays focused on
resource-based authorization through `[Resource]`, `IResourceAuthorizationProvider`, and
consumer-defined `IApiAuthoriser` seams.

`[Resource]` remains the preferred hot path:

- Generated per-operation static scope-pair arrays (zero allocation on hot path)
- Inline scope comparison where possible
- `ScopeApiAuthoriser` uses `StringBuilderPool` for scope key construction — preserve this
- The `Manage` composite verb (implies Create+Read+Update+Delete) is handled in `ScopeApiAuthoriser`
  consumer code, not in the framework

**Measured legacy app authorization patterns:**
- 96 distinct resource nouns (ContosoNouns)
- 4 simple verbs (Create, Read, Update, Delete) + 1 composite (Manage)
- `{Auth:AccountId}` resolves to `TenantId ?? PartnerId ?? "Contoso"`
- `{Auth:Id}` resolves to subject (sub) claim
- `{Auth:IdentityId}` resolves to ContosoIdentityId claim

---

## Marten Integration

### Current Legacy App Pattern

The legacy app uses Marten for event sourcing and document storage, integrated with Blueprint's UnitOfWork:

```csharp
// CommitMartenTransactionScopeMiddleware commits IDocumentSession after handler
```

### New Blueprint Integration

The `AddUnitOfWork<T>()` extension handles this:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddUnitOfWork<MartenUnitOfWork>();
});
```

The generated pipeline calls `IUnitOfWork.CommitAsync()` after successful handler execution, then `IUnitOfWork.RollbackAsync()` on failure — matching the legacy app's middleware behavior without the middleware abstraction.

> **Status:** `Blueprint.Marten`, `Blueprint.Tasks.Hangfire`, and `Blueprint.Rebus`
> all exist with tests. No new packages needed — only app-specific implementations of
> the unit-of-work and auth provider interfaces.

---

## Legacy App Middleware → Blueprint Module Mapping

The legacy app uses 10+ custom `IMiddlewareBuilder` implementations registered in the Blueprint pipeline.
In the source-generated Blueprint, these become **compile-time pipeline modules** — the source generator
emits the correct pipeline steps directly, so no runtime middleware discovery or registration is needed.

| Legacy App Middleware | Pipeline Stage | Blueprint Module/Replacement | Notes |
|---|---|---|---|
| `SetTenantMiddleware` | Authentication | ASP.NET Core middleware (before Blueprint) | See [Multi-Tenancy Migration](#multi-tenancy-migration) |
| `AuthenticationMiddlewareBuilder` | Authentication | `AuthenticationModule` (built-in) | Auto-generated; checks `[MustBeAuthenticated]` / presence of `[Resource]` |
| `UserContextLoaderMiddlewareBuilder` | Authentication | `UserContextModule` (built-in) | Auto-generated; calls `IUserAuthorisationContextFactory` |
| `AuthorisationMiddlewareBuilder` | Authorisation | `AuthorizationModule` (built-in) | Auto-generated; compile-time resource key expansion via `ResourceKeyTemplateParser` |
| `ValidationMiddlewareBuilder` | Validation | `ValidationModule` (built-in) | Auto-generated; source-gen emits typed validation calls per property |
| `LoggingMiddlewareBuilder` | Setup | Activity/structured logging (built-in) | Auto-generated; OpenTelemetry-compatible activity spans per operation |
| `AuditMiddleware` | Setup | `AuditModule` (built-in) | Auto-generated; resource event tracking |
| `ResourceEventHandlerMiddlewareBuilder` | PostExecution | `ResourceEventModule` (built-in) | Auto-generated; publishes `ResourceEvent` to `IResourceEventAuditRepository` |
| `BackgroundTaskRunnerMiddleware` | PostExecution | `BackgroundTaskFlushModule` (built-in) | Auto-generated; flushes enqueued tasks on success |
| `LinkGeneratorMiddlewareBuilder` | PostExecution | `LinkGenerationModule` (built-in) | Auto-generated; compile-time `CompiledUrlBuilder` lambdas |
| `ResourceExpandMiddleware` | PostExecution | `ResourceExpansionModule` (built-in) | Auto-generated; compile-time `Expandable<T>` discovery |
| `SaveMartenChangesMiddleware` | PostExecution | `UnitOfWorkModule` (built-in) | Auto-generated; calls `IUnitOfWork.CommitAsync()` / `RollbackAsync()` |
| `UseMartenAsOutboxMiddleware` | PostExecution | `MessageOutboxModule` (built-in) | Auto-generated; commits `IMessageOutbox` on success |
| `StartRebusTransactionScopeMiddleware` | Execution | `RebusTransactionModule` (auto-detecting) | Auto-detects when `Blueprint.Rebus` is referenced; adds transaction start/commit |
| `CommitRebusTransactionScopeMiddleware` | Execution | `RebusTransactionModule` (auto-detecting) | Same as above; unless `[NoRebusTransaction]` attribute present |
| `ContosoLinkGeneratorMiddleware` | PostExecution | Custom `IResourceLinkGenerator` | App-specific link generation; port to `IResourceLinkGenerator` implementation |

**Key insight:** In legacy Blueprint, middleware classes are discovered and registered at runtime.
In source-generated Blueprint, the source generator statically analyses each operation's attributes
and interfaces at compile time, then emits only the relevant pipeline steps. This means:

- **No middleware registration code needed** — the generator decides which steps to include.
- **Zero runtime discovery overhead** — no reflection, no middleware builder scanning.
- **Custom pipeline behavior** uses `IResourceLinkGenerator`, `IResourceExpander`,
  `IResourceAuthorizationProvider`, `IUserAuthorisationContextFactory`, etc. — interface
  implementations registered in DI, invoked by generated pipeline code.

---

## Performance Validation

### Comparison Testing Strategy

Use **NBomber** for load testing and **BenchmarkDotNet** for micro-benchmarks.

#### NBomber Load Tests

```
tests/Blueprint.Performance.LoadTests/
├── Scenarios/
│   ├── SimpleQueryScenario.cs      # GET /health — baseline
│   ├── AuthenticatedQueryScenario.cs # GET /templates/{id} — with JWT
│   ├── CommandScenario.cs          # POST /templates — with body + validation
│   ├── ValidationFailureScenario.cs # POST with invalid body
│   └── InterServiceCallScenario.cs  # BlueprintHttpClient call
├── LegacyBaseline/                  # Same scenarios against old Blueprint
│   └── ...
└── Reports/                         # Auto-generated comparison reports
```

#### BenchmarkDotNet Micro-Benchmarks

```
tests/Blueprint.Performance.Benchmarks/
├── PipelineExecutionBenchmark.cs   # Execute pipeline directly
├── ValidationBenchmark.cs          # Validation fast-path vs runtime
├── SerializationBenchmark.cs       # JSON response serialization
├── OpenApiRenderingBenchmark.cs    # OpenAPI document generation
├── DescriptorLookupBenchmark.cs    # Operation descriptor resolution
├── SourceGeneratorBenchmark.cs     # Generator compilation time
└── Results/                        # Saved benchmark results
```

#### Profiling

```powershell
# CPU profiling with dotnet-trace
dotnet-trace collect --process-id <pid> --providers Microsoft-DotNETCore-SampleProfiler

# Allocation profiling
dotnet-trace collect --process-id <pid> --providers Microsoft-Windows-DotNETRuntime:0x1:5

# Generator compilation profiling
dotnet build -bl  # binary log
dotnet-trace collect -- dotnet build src/Blueprint.SourceGenerator.Sample/...
```

### Key Metrics to Compare

| Metric | Legacy Blueprint | New Blueprint | Target |
|--------|-----------------|---------------|--------|
| Pipeline latency (minimal query) | TBD (runtime) | **3.0 μs** (BDN MediumRun) | ≥ legacy |
| Pipeline latency (validated query) | TBD (runtime) | **16.6 μs** | ≤ legacy |
| Pipeline latency (full command) | TBD (runtime) | **18.6 μs** | ≤ legacy |
| Memory per request (minimal query) | TBD | **4.05 KB** | < legacy |
| Memory per request (full command) | TBD | **8.66 KB** | < legacy |
| Auth check latency | TBD (runtime) | **55–192 ns** (7 scenarios) | negligible |
| Auth allocation | TBD | **40–104 B** per check | negligible |
| Serialization (source-gen) | TBD | **265 ns / 56 B** | < legacy |
| Deserialization (property-by-property) | TBD | **110 ns / 120 B** | < legacy |
| Compilation time (generator, 100 ops) | N/A | **340 ms / 28 MB** | < 5s ✅ |
| Compilation time (generator, 500 ops) | N/A | **845 ms / 140 MB** | < 5s ✅ |
| Validation failure (no exception) | TBD (throws) | **16.3 μs** (short-circuit) | 10x faster ✅ |

> **Note:** Legacy Blueprint metrics require running the legacy app's services against the old framework.
> New Blueprint numbers are from BenchmarkDotNet MediumRun (.NET 10.0.8).
> Full results in [`docs/benchmark-results.md`](benchmark-results.md).

### Action Items
- [x] Create `Blueprint.LoadTests` project with NBomber — **Done** (9 scenarios)
- [x] Create `Blueprint.SourceGenerator.Benchmarks` project with BenchmarkDotNet — **Done** (8 benchmark suites)
- [ ] Run baseline benchmarks against legacy Blueprint *(requires running the legacy app's services)*
- [ ] Run benchmarks against new Blueprint and capture results *(requires a production-equivalent workload)*
- [ ] Document comparison in `docs/performance/` *(after above baselines)*
- [x] Profile generator compilation with dotnet-trace — **Done** (guide in `docs/performance-profiling.md`)
- [x] Profile runtime pipeline execution — **Done** (guide in `docs/performance-profiling.md`)

---

## Rollback Strategy

Since migration uses a Git worktree:
- The app's main branch is untouched until migration is proven
- Each service migration is a separate PR
- If a service has issues, revert its PR independently
- Legacy Blueprint source stays in-tree until all services are migrated
- Both old and new Blueprint can coexist temporarily (different namespace prefixes if needed)

---

## Appendix: File Inventory

### Legacy App Operation Counts by Service

| Service | Queries | Commands | Total |
|---------|---------|----------|-------|
| Portal | ~80 | ~100 | ~180 |
| Billing | ~15 | ~25 | ~40 |
| Templates | ~20 | ~15 | ~35 |
| Identity | ~15 | ~20 | ~35 |
| Import | ~10 | ~15 | ~25 |
| Analytics | ~8 | ~5 | ~13 |
| Microsoft365 | ~10 | ~10 | ~20 |
| VCard | ~5 | ~8 | ~13 |
| Partners | ~5 | ~8 | ~13 |
| EventStore | ~5 | ~5 | ~10 |
| ExchangeTransportAgent | ~5 | ~5 | ~10 |
| Outlook | ~5 | ~5 | ~10 |
| Subscriptions | ~5 | ~5 | ~10 |
| Admin | ~10 | ~15 | ~25 |
| **Total** | **~198** | **~241** | **~648** |

### Key Legacy App Files to Reference

| File | Purpose |
|------|---------|
| `src/Core/Contoso.Common.Core/Api/BlueprintHttpClient.cs` | Inter-service HTTP client |
| `src/Core/Contoso.Common/Configuration/BlueprintApiBuilderExtensions.cs` | Common Blueprint config |
| `src/Core/Contoso.BlueprintRebus/BlueprintRebusConfiguration.cs` | Rebus integration |
| `src/Blueprint/Blueprint.Tasks.Hangfire/BlueprintTasksBuilderExtensions.cs` | Hangfire integration |
| `src/Blueprint/Blueprint.Testing/TestApiOperationExecutor.cs` | Test executor |
| `src/Core/Contoso.Common.Core/Authorisation/ResourceAttribute.cs` | Auth attributes |

---

## Route Deduplication

### Problem

Multiple `[Link]`/`[SelfLink]` attributes on one operation are valid for HATEOAS — one
operation can be a "self" link for multiple resource types. But each unique
(RoutingUrl, OperationType) pair should only produce **one** ASP.NET Core endpoint.

Currently, if an operation has `[SelfLink(typeof(A), "/items/{Id}")]` and
`[Link(typeof(B), "/items/{Id}", Rel = "related")]`, Blueprint would register
two ASP.NET Core endpoints for the same route+method+operation combination.

### Solution

In `EndpointRouteBuilderExtensions.MapBlueprintApi()`:
1. Deduplicate by `(routeTemplate, operationType)` before calling `endpoints.Map*()`
2. Cross-operation route collisions (different operations, same route+method) should be
   a build diagnostic, not silent dedupe
3. HATEOAS link metadata remains unchanged — all links are still available in descriptors

### Impact on the Legacy App

The legacy app's operations frequently declare both `[SelfLink]` and `[Link]` with the same URL
but different `Rel` values. After deduplication, each unique route maps to exactly one
ASP.NET Core endpoint, while the HATEOAS `$links` dictionary still contains all
declared link relations.

---

## Authorization Migration (Detailed)

### Legacy App Authorization Architecture

The legacy app uses a layered authorization model with four distinct concerns:

```
JWT Token (Contoso Bearer)
  ↓
ClaimsIdentity extracted
  ↓
ContosoUserAuthorisationContext built from claims
  ↓
SetTenantMiddleware sets ICurrentTenantAccessor
  ↓
ScopeApiAuthoriser validates OAuth scope claims
  ↓
ContosoClaimsApiAuthoriser checks [Resource] attribute claims
  ↓
IContosoClaimInspector validates demanded claim against user claims
```

### Legacy App JWT Claim Types

The custom claim types used by the legacy app (defined in `ContosoJwtClaimTypes`):

| Claim Type | Example Value | Purpose |
|---|---|---|
| `contoso_tenant_id` | `"tenant-abc-123"` | Tenant context |
| `contoso_partner_id` | `"partner-xyz"` | Partner context |
| `contoso_identity_id` | `"user-456"` | Identity provider user ID |
| `contoso_assigned_role` | `"Admin:Resource/Key"` | Role + resource key pair |
| `contoso_assigned_scope_pair` | `"Template:Read:/Tenants/abc/Templates"` | Noun:Verb:ResourceKey |
| `contoso_language` | `"en-GB"` | User language preference |
| `contoso_theme` | `"dark"` | UI theme |

### AccountId Resolution

```csharp
// Legacy app pattern — falls back through three levels:
string AccountId => TenantId ?? PartnerId ?? "Contoso";
```

This is critical for `{Auth:AccountId}` template expansion in resource keys.

### Migration: ContosoClaimsApiAuthoriser → IResourceAuthorizationProvider

The `ContosoClaimsApiAuthoriser` and `ScopeApiAuthoriser` collapse into a single
`IResourceAuthorizationProvider` implementation:

```csharp
/// <summary>
/// Replaces both ContosoClaimsApiAuthoriser and ScopeApiAuthoriser in the new Blueprint.
/// The generated pipeline calls this with pre-extracted scope pairs from [Resource] attributes.
/// </summary>
public class ContosoResourceAuthorizationProvider : IResourceAuthorizationProvider
{
    private readonly IContosoClaimInspector _claimInspector;

    public ContosoResourceAuthorizationProvider(IContosoClaimInspector claimInspector)
    {
        _claimInspector = claimInspector;
    }

    public async Task<bool> IsAuthorizedAsync(
        ApiOperationContext context,
        ClaimsPrincipal principal,
        IReadOnlyList<ScopePair> requiredScopePairs,
        CancellationToken ct)
    {
        var identity = principal.Identity as ClaimsIdentity;
        if (identity is not { IsAuthenticated: true })
            return false;

        // Port ScopeApiAuthoriser logic — check OAuth scope claims
        var scopeClaims = identity.FindAll("scope").Select(c => c.Value).ToHashSet();
        if (scopeClaims.Count > 0)
        {
            // Filter out well-known OpenID scopes
            scopeClaims.ExceptWith(["openid", "profile"]);

            // Check if any scope matches the required noun:verb pairs
            bool scopeMatch = false;
            foreach (var pair in requiredScopePairs)
            {
                if (scopeClaims.Contains($"{pair.Noun}:{pair.Verb}") ||
                    scopeClaims.Contains($"{pair.Noun}.ReadWrite.All"))
                {
                    scopeMatch = true;
                    break;
                }
            }

            if (!scopeMatch)
                return false;
        }

        // Port ContosoClaimsApiAuthoriser logic — check resource claims
        var authContext = context.UserAuthorisationContext as ContosoUserAuthorisationContext;
        if (authContext == null)
            return false;

        foreach (var pair in requiredScopePairs)
        {
            // Build demanded claim from scope pair + resource key template
            var demandedClaim = new Claim("resource", $"{pair.Noun}/{pair.Verb}");
            if (await _claimInspector.IsDemandedClaimFulfilledAsync(authContext, demandedClaim))
                return true;
        }

        return false;
    }
}
```

### Migration: AuthResourceKeyTemplateExpander

The legacy app uses `AuthResourceKeyTemplateExpander` to expand `{Auth:AccountId}` and `{Auth:Id}`
in resource key templates. Blueprint's `ResourceKeyTemplateExpander` already supports this:

```csharp
// Legacy app expander (migrate as-is):
public class ContosoResourceKeyTemplateExpander : IResourceKeyTemplateExpander
{
    public string Expand(string template, ApiOperationContext context, object resource)
    {
        var authContext = context.UserAuthorisationContext as ContosoUserAuthorisationContext;

        return template
            .Replace("{Auth:AccountId}", authContext?.AccountId ?? "anonymous")
            .Replace("{Auth:Id}", authContext?.Id ?? "anonymous");
    }
}
```

### Migration: ContosoUserAuthorisationContextFactory

This factory is performance-critical (called on every request). Keep the existing
implementation and register it via Blueprint's `AddUserAuthorisationContextFactory<T>()`:

```csharp
// In Startup.cs registration:
blueprint.AddUserAuthorisationContextFactory<ContosoUserAuthorisationContextFactory>();
```

The factory parses JWT claims using direct loops (not LINQ) for performance:
- `sub` → Id
- `contoso_tenant_id` → TenantId
- `contoso_partner_id` → PartnerId
- `contoso_identity_id` → IdentityId
- `contoso_assigned_role` → AssignedRole list
- `contoso_assigned_scope_pair` → AssignedScopePair list

### What Changes

| Aspect | Legacy App | New Blueprint |
|---|---|---|
| Resource attribute | `[Resource(noun, verb, "/path")]` | `[Resource("noun", "verb")]` — path removed |
| Scope authoriser | `ScopeApiAuthoriser` (separate class) | Merged into `IResourceAuthorizationProvider` |
| Resource authoriser | `ContosoClaimsApiAuthoriser` (separate class) | Merged into `IResourceAuthorizationProvider` |
| Template expansion | `AuthResourceKeyTemplateExpander` | `IResourceKeyTemplateExpander` (same pattern) |
| User context factory | `ContosoUserAuthorisationContextFactory` | Same class, registered via `AddUserAuthorisationContextFactory<T>()` |
| Claim inspector | `IContosoClaimInspector` | Reuse existing implementation |
| Pipeline stages | Separate middleware classes | Source-generated pipeline steps |

### What Stays the Same

- JWT Bearer scheme (`Contoso`) — unchanged, runs in ASP.NET Core pipeline
- `ContosoUserAuthorisationContext` — unchanged, reuse existing class
- `IContosoClaimInspector` — unchanged, reuse existing implementation
- Claim types (`contoso_tenant_id`, etc.) — unchanged
- AccountId resolution logic — unchanged

---

## Multi-Tenancy Migration

### Current Legacy App Pattern

`SetTenantMiddleware` runs in the Authentication pipeline stage:
1. Extracts `contoso_tenant_id` claim from JWT
2. Sets `ICurrentTenantAccessor.Current = tenantId`
3. Logs tenant ID to Serilog `IDiagnosticContext`
4. Auto-populates `TenantId` property on operations (if property is `ApiId` type and writable)

### Blueprint TenantModule (Compile-Time Replacement)

Blueprint's `TenantModule` replaces `SetTenantMiddleware` entirely with compile-time code generation:

1. **Detects `TenantId` property** at compile time on each operation
2. **Generates direct assignment** — no reflection, no property populator loop
3. **Supports multiple types**: `string`, `IParsable<T>`, `TryParse`, `[TypeConverter]` (e.g. `ApiId`); `[BlueprintAppTenancy(TenantIdType = typeof(ApiId))]` on the app root fills only an `ApiId` or `ApiId?`, as `SetTenantMiddleware` did, and an init-only `TenantId` is never filled
4. **Guards against route-bound override**: Only populates if property is default-valued
5. **Sets OpenTelemetry tag** `enduser.tenant_id` (replaces Serilog enrichment)
6. **Calls `ITenantResolver.ResolveTenantId(ClaimsPrincipal)`** for claim extraction

### Migration Steps

```csharp
// 1. Implement ITenantResolver (replaces claim extraction in SetTenantMiddleware)
public class ContosoTenantResolver : ITenantResolver
{
    public string? ResolveTenantId(ClaimsPrincipal principal)
        => (principal.Identity as ClaimsIdentity)?.FindFirst("contoso_tenant_id")?.Value;
}

// 2. Register in DI (Blueprint registration handles ITenantAccessor automatically)
blueprint.AddTenantResolver<ContosoTenantResolver>();

// 3. On each app root that ran SetTenantMiddleware, fill only an ApiId or ApiId? TenantId, as it did; a string
//    TenantId the request leaves out then stays null, as it did
[BlueprintAppScan]
[BlueprintAppTenancy(TenantIdType = typeof(ApiId))]
public partial class PortalBlueprintApp : BlueprintApp;

// 4. Delete SetTenantMiddleware — it is no longer needed
```

### What Changes

| Aspect | Legacy App | New Blueprint |
|---|---|---|
| Tenant extraction | `SetTenantMiddleware` (runtime) | `ITenantResolver` impl (compile-time pipeline) |
| Property population | Middleware reflection loop | Compile-time generated assignment |
| Logging enrichment | Serilog `IDiagnosticContext` | OpenTelemetry `Activity.SetTag()` |
| Accessor interface | `ICurrentTenantAccessor` | `ITenantAccessor` (identical API) |

### What Stays the Same

- `TenantId` property on operations — unchanged
- Tenant ID claim type (`contoso_tenant_id`) — unchanged
- Marten tenant scoping using accessor — unchanged

---

## Consolidated Compatibility Matrix

All patterns audited and verified across the legacy app's codebase:

| Pattern | Legacy App Usage | Blueprint Status | Migration Impact |
|---------|-----------|-----------------|-----------------|
| `ICommand<T>` / `IQuery<T>` | ~240+ operations | ✅ Identical | Add `partial` keyword |
| `[Resource(noun, verb)]` | 349 usages | ✅ Built-in | Remove URL template (3rd param) |
| `[FromResource(typeof(X))]` | 158 usages | ✅ Built-in | Remove URL template |
| `[Link]` / `[SelfLink]` | ~200+ | ✅ Identical | No change |
| `IHandleMessages<T>` (Rebus) | 70+ handlers | ✅ Identical interface | Startup config only |
| `IRecurringTaskScheduler` | 16 schedulers | ✅ Identical interface | One `AddRecurringTaskScheduler<T>()` per |
| `ResourceEvent<T>` | 50+ usages | ✅ Identical | No change (use `Blueprint.Http.ResourceEvent<T>`) |
| Background tasks | 40+ usages | ✅ Identical | No change |
| `TenantId` population | 100+ operations | ✅ Compile-time | Implement `ITenantResolver`, delete middleware |
| `IPropertyPopulator` | 0 usages | N/A | Not used in the legacy app |
| `CallAsync` (HTTP gateway) | ~20 files | ✅ Generated client | The compat shims were removed; the calls move to `[BlueprintClient]` generated clients (same `IXApi` method shapes) |
| Custom middleware | 14+ builders | ⚠️ Remove | Replaced by source-gen modules |
| Test `ApiFixture` | 42 test projects | ✅ All APIs match | Alias `ApiFixture` → `BlueprintTestFixture` |
| Test `Authentication` | Every test file | ✅ All APIs match | No change (Set/As/MakeAnonymous identical) |
| Test `FakeBus` | Many test files | ✅ `TestMessageCollector` | `GetServiceAs<IBus, TestMessageCollector>()` |
| Test `BackgroundTaskCollector` | Many test files | ✅ Identical | No change |
| `IUserAuthorisationContextFactory` | Per-service | ✅ Identical | Register via `AddUserAuthorisationContextFactory<T>()` |

### Key App-Specific Classes That Stay Unchanged

These app classes are compatible as-is with the new Blueprint:

1. `ContosoUserAuthorisationContext` — domain auth context
2. `ContosoUserAuthorisationContextFactory` — JWT claim parser
3. `IContosoClaimInspector` + implementations — claim inspection logic
4. `AuthResourceKeyTemplateExpander` → implements `IResourceKeyTemplateExpander`
5. All `IHandleMessages<T>` handler classes (70+)
6. All `IRecurringTaskScheduler` implementations (16)
7. All handler classes (business logic unchanged)

### New Blueprint Pattern

Blueprint handles tenancy at compile time through two modules:

1. **TenantModule** — populates `TenantId` property from auth claims during pipeline Population stage
2. **`[FromAuthContext]`** — marks the property as auth-populated, excluding it from HTTP binding and OpenAPI

**Per-operation migration:**
```csharp
// Before (legacy app): TenantId appears in request body / query params (OpenAPI workaround needed)
public class GetSentEmailQuery : IQuery<SentEmailApiResource>
{
    public ApiId TenantId { get; set; }
    public string Id { get; set; }
}

// After (Blueprint): TenantId excluded from body/query, populated from auth claims
public partial class GetSentEmailQuery : IQuery<SentEmailApiResource>
{
    [FromAuthContext]
    public ApiId TenantId { get; set; }

    [Required]
    public string Id { get; set; } = null!;
}
```

**Key rules:**
- Add `[FromAuthContext]` to non-route `TenantId` properties → excluded from OpenAPI
- If `TenantId` is in a route placeholder (e.g. `/tenants/{TenantId}/items`), route wins
- `[FromAuthContext]` + `[FromRoute]` is allowed (route takes precedence, no diagnostic)
- `[FromAuthContext]` + `[FromBody/Query/Header]` is a compile error (BPPO006)
- Inherited: base class `TenantOperation` with `[FromAuthContext]` applies to all derived operations

**Tenant accessor (app-owned, unchanged):**
```csharp
// ASP.NET Core middleware (runs before Blueprint pipeline)
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var tenantId = context.User.FindFirst("contoso_tenant_id")?.Value;
        var accessor = context.RequestServices.GetRequiredService<ICurrentTenantAccessor>();
        accessor.Current = tenantId;
    }
    await next();
});
```

The tenant accessor is a scoped DI service — it survives the full request including
Marten queries, Rebus message headers, and background task context propagation.

---

## Improvement Roadmap (Blueprint source-gen)

These items should be tracked and implemented in the `Symprex/blueprint` repo
to support a smooth legacy app migration.

### Immediate (blocks migration proof)
1. ✅ **Route deduplication** — One ASP.NET endpoint per unique route+operation pair. **Done.**
2. ✅ **Auth spike integration test** — Prove tenant/partner/internal auth flow end-to-end. **Done.** Integration tests cover auth, 401/403, and resource key expansion.
3. ✅ **Permission/PermissionFor removal** — the legacy app only uses `[Resource]`. **Done.**

### Before Tier 3 migration
4. ✅ **Verify Blueprint.Marten outbox + Rebus transaction ordering** — **Verified.**
   The Category-based ordering (Core=0 < Consumer=1) ensures all core PostExecution
   steps (UoW.SaveChanges → MessageOutbox.Commit → Audit.Record → BackgroundTask.Flush)
   complete BEFORE RebusTransactionScope.CompleteAsync(). The `using var` scope wraps
   everything from Setup through PostExecution. Generated code confirmed in snapshot:
   `RebusTransactionModuleTests.When_composed_with_pipeline_generator_then_snapshot_includes_rebus_scope`.
   Plan-level ordering proven by:
   `When_composed_with_core_modules_then_rebus_complete_is_after_uow_and_outbox`.
5. ✅ **Verify Blueprint.Testing ApiFixture** — Must support CommandAsync, QueryAsync,
   MessageAsync, BackgroundTaskAsync, tenant auth context switching.
   **Done.** `BlueprintTestHost` provides `ExecuteAsync`, `ExecuteAsync<T>`,
   `ExecuteExpectingValidationFailureAsync`. `BlueprintTestContext` supports
   `WithUser`, `WithTenant`, `WithScopePairs`, `SkipAuthorisation`, `WithAuthorisationContext`.
   Test doubles: `BackgroundTaskCollector`, `TestMessageCollector`, `InMemoryUnitOfWork`,
   `NullRecurringTaskProvider`.
6. ✅ **Serialization guide** — `docs/serialization-migration.md` covering
   `JsonSerializerContext` setup, NodaTime STJ integration, and `BP006`/`BP007`
   diagnostics. **Done.**

### Before Tier 4 migration (gateways)
7. ✅ **Second sample project** — `Blueprint.SourceGenerator.Sample.Gateway` +
   `Blueprint.SourceGenerator.Sample.Gateway.Contract` with 3 operations
   (Create, Get, List templates). Wired to upstream via `BlueprintHttpClient<SampleBlueprintApp>`.
   E2E tests in `Blueprint.EndToEnd.Tests/GatewayRoundTripTests.cs` prove the full
   gateway→upstream flow on real Kestrel with a test JWT issuer (list, get, create,
   validation, 404, round-trip).
   **Done.**
8. ✅ **OpenAPI shape comparison** — `docs/openapi-migration.md` with diff analysis,
   NSwag compatibility notes, and TypeScript generation verification. **Done.**

### Ongoing
9. ✅ **NBomber load tests** — `Blueprint.LoadTests` with 9 scenarios:
   get_templates_list, get_template_by_id, create_template_command, update_template_put,
   delete_template, validation_failure_fast_path, authorization_denied, openapi_spec_fetch,
   health_check. Uses `TestServer` with real ASP.NET Core pipeline. **Done.**
10. ✅ **BenchmarkDotNet runtime benchmarks** — 8 benchmark suites:
    BlueprintApp registration, endpoint mapping, link generation, executor dispatch,
    full pipeline, property population, source generator compilation, validation pipeline.
    Results in `docs/benchmark-results.md`. **Done.**
11. ✅ **Profiling guide** — `docs/performance-profiling.md` with dotnet-trace,
    dotnet-counters, dotnet-gcdump, and compiler profiling guidance. **Done.**

### Record All Results
All benchmarks, load test results, profiling findings, and migration learnings
should be recorded in the `docs/` folder:

| Document | Content |
|----------|---------|
| `docs/legacy-app-migration-playbook.md` | This document — step-by-step guide |
| `docs/openapi-migration.md` | ✅ OpenAPI shape comparison, NSwag compatibility |
| `docs/serialization-migration.md` | ✅ JsonSerializerContext setup, NodaTime, BP006/BP007 (the legacy app already uses STJ) |
| `docs/testing-migration.md` | ✅ Legacy app test pattern → Blueprint.Testing mapping |
| `docs/performance-profiling.md` | ✅ Profiling guide with dotnet-trace/counters/gcdump |
| `docs/integration-packages.md` | ✅ Marten/Rebus/Hangfire/HttpClient/Testing package reference |
| `docs/benchmark-results.md` | ✅ BenchmarkDotNet compiler, pipeline, and link generation benchmark results |
| `docs/performance-results.md` | 🔲 NBomber load test results (run `Blueprint.LoadTests` to capture) |

---

## Key Risks and Mitigations

| Risk | Severity | Mitigation |
|------|----------|------------|
| Serialization shape drift | **LOW** | The legacy app already uses STJ; only need `JsonSerializerContext` with `[JsonSerializable]` entries |
| Auth/tenant semantics change silently | **HIGH** | Early auth spike (Tier 2), 401/403 behavior tests, claim expansion tests |
| OpenAPI shape change breaks TS clients | **HIGH** | Hard gate: OpenAPI diff + NSwag generation per service before shipping |
| Multi-tenancy context loss | **HIGH** | ASP.NET Core middleware approach, integration tests with tenant context |
| Marten outbox + Rebus ordering change | **LOW** ✅ | Verified: Category sorting ensures UoW→Outbox before Rebus.CompleteAsync |
| Performance regression | **MEDIUM** | NBomber baselines before/after, BenchmarkDotNet per-stage |
| Gateway calls break | **MEDIUM** | Migrate gateways AFTER target services are stable (Tier 4+) |
| SMTP subsystem entangled | **LOW** | Separate discovery track — may not need migration |
| Config/resource collision in worktree | **LOW** | Isolated infra: ports, DBs, ASB topics, Hangfire schemas, appsettings |

---

## Appendix A: Analytics Service — Concrete Migration Recipe

The Analytics service is the legacy app's smallest service (3 operations, 12 Rebus handlers, 0 test projects)
and serves as the template migration for all other services.

### A.1 Inventory

| Item | Count | Details |
|------|-------|---------|
| Operations | 3 | `GetSentEmailQuery`, `FindSentEmailsQuery`, `IngestCampaignEventCommand` |
| Rebus handlers | 12 | Campaign/Signature/Disclaimer/User/Group/Email/Login/Survey event handlers |
| Rebus subscriptions | 31 | Registered in `Startup.ConfigureServices` |
| Resource classes | 2 | `SentEmailApiResource`, `GenerationSummaryApiResource` |
| Database | PostgreSQL (Dapper) | No Marten — uses raw SQL via `AnalyticsDatabase` |
| Test projects | 0 | No existing tests to migrate |
| NodaTime types | `Instant`, `Instant?` | On `SentEmailApiResource.SentAt` and `FindSentEmailsQuery.StartDate/EndDate` |

### A.2 Contract Assembly Changes

**File: `Contoso.Analytics.Contract.csproj`**

```xml
<!-- ADD: Blueprint source generator analyzer reference -->
<ItemGroup>
  <ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.SourceGenerator\Blueprint.SourceGenerator.csproj"
                    OutputItemType="Analyzer"
                    ReferenceOutputAssembly="false" />
  <ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.Runtime.Model\Blueprint.Runtime.Model.csproj" />
</ItemGroup>

<!-- REMOVE: old SourceGenerators analyzer if it scans for Blueprint patterns -->
```

**File: `AnalyticsApi.cs`** — Already `partial`, replace `[ServiceApiInclude]` with `[BlueprintClient]` and `[BlueprintClientInclude]`:

```csharp
// BEFORE
[UsedImplicitly]
[ServiceApiInclude(typeof(GetSentEmailQuery))]
[ServiceApiInclude(typeof(FindSentEmailsQuery))]
public partial class AnalyticsApi;

// AFTER — stays a generated client (IAnalyticsApi + AnalyticsApi)
[UsedImplicitly]
[BlueprintClient]
[BlueprintClientInclude(typeof(GetSentEmailQuery))]
[BlueprintClientInclude(typeof(FindSentEmailsQuery))]
public partial class AnalyticsApi;
```

**File: `Api/GetSentEmailQuery.cs`** — Add `partial`:

```csharp
// BEFORE
[SelfLink(typeof(SentEmailApiResource), "/tenants/{TenantId}/sent-emails/{Id}")]
[PublicAPI]
[Resource(ContosoNouns.SentEmail, ContosoVerbNames.Read, "/Tenants/{TenantId}/SentEmails/{Id}")]
public class GetSentEmailQuery : IQuery<SentEmailApiResource>
{
    [Required] public ApiId TenantId { get; set; }
    [Required] public string Id { get; set; } = null!;
}

// AFTER — only add `partial`
[SelfLink(typeof(SentEmailApiResource), "/tenants/{TenantId}/sent-emails/{Id}")]
[PublicAPI]
[Resource(ContosoNouns.SentEmail, ContosoVerbNames.Read, "/Tenants/{TenantId}/SentEmails/{Id}")]
public partial class GetSentEmailQuery : IQuery<SentEmailApiResource>
{
    [Required] public ApiId TenantId { get; set; }
    [Required] public string Id { get; set; } = null!;
}
```

**File: `Api/FindSentEmailsQuery.cs`** — Add `partial`:

```csharp
// BEFORE
[RootLink("/tenants/{TenantId}/sent-emails")]
[PublicAPI]
[Resource(ContosoNouns.SentEmail, ContosoVerbNames.Read, "/Tenants/{TenantId}/SentEmails")]
public class FindSentEmailsQuery : TenantOrderedPagedQuery<SentEmailApiResource>

// AFTER — add partial, and ensure IQuery<T> is on THIS class (not just inherited)
[RootLink("/tenants/{TenantId}/sent-emails")]
[PublicAPI]
[Resource(ContosoNouns.SentEmail, ContosoVerbNames.Read, "/Tenants/{TenantId}/SentEmails")]
public partial class FindSentEmailsQuery
    : TenantOrderedPagedQuery<SentEmailApiResource>, IQuery<TenantPagedApiResource<SentEmailApiResource>>
```

> **Migration note:** Abstract generic base classes cannot implement `static abstract IOperation.Configure()`.
> The concrete class must explicitly declare `IQuery<T>` even if the base class carried it previously.
> This affects ~15 abstract generic bases in the legacy app (e.g. `TenantOrderedPagedQuery<T>`,
> `EmailOrderedPagedQuery<T>`).

**File: `Api/Ingest/IngestCampaignEventCommand.cs`** — Add `partial`:

```csharp
// BEFORE
[AllowAnonymous]
[RootLink("/track/{type}")]
[PublicAPI]
public class IngestCampaignEventCommand : ICommand<StatusCodeResult.Accepted>

// AFTER
[AllowAnonymous]
[RootLink("/track/{type}")]
[PublicAPI]
public partial class IngestCampaignEventCommand : ICommand<StatusCodeResult.Accepted>
```

> **Note:** `IngestCampaignEventCommand` has an inline `InvokeAsync` handler — this is fully supported
> by Blueprint's handler discovery (detects `Invoke`/`InvokeAsync`/`Handle`/`HandleAsync` on the
> operation class itself).

**File: `Api/Resources/SentEmailApiResource.cs`** — Add `partial`:

```csharp
// BEFORE
public class SentEmailApiResource : ApiResource

// AFTER
public partial class SentEmailApiResource : ApiResource
```

**File: `Api/Resources/GenerationSummaryApiResource.cs`** — Add `partial`:

```csharp
// BEFORE
public class GenerationSummaryApiResource : ApiResource

// AFTER
public partial class GenerationSummaryApiResource : ApiResource
```

### A.3 API Host Changes

**New file: `AnalyticsBlueprintApp.cs`**

```csharp
using Blueprint.Model;
using Blueprint.Model.Attributes;

namespace Contoso.Analytics;

/// <summary>
/// Blueprint application root for the Analytics service.
/// Scans the contract assembly for operations.
/// </summary>
[BlueprintAppScan(FromAssemblyOf = typeof(Contract.GetSentEmailQuery))]
[BlueprintAppSerializerContext(JsonSerializerContextType = typeof(AnalyticsJsonContext))]
public partial class AnalyticsBlueprintApp : BlueprintApp { }
```

**New file: `AnalyticsJsonContext.cs`**

```csharp
using System.Text.Json.Serialization;
using Blueprint.Http;
using Microsoft.AspNetCore.Mvc;
using Contoso.Analytics.Contract.Api.Resources;

namespace Contoso.Analytics;

[JsonSerializerOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SentEmailApiResource))]
[JsonSerializable(typeof(GenerationSummaryApiResource))]
[JsonSerializable(typeof(TenantPagedApiResource<SentEmailApiResource>))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(ValidationProblemDetails))]
public partial class AnalyticsJsonContext : JsonSerializerContext { }
```

**File: `Startup.cs`** — Replace Blueprint registration:

```csharp
// BEFORE
services.AddBlueprintApi(b => b
    .ConfigureCommon(AppDefinition.Instance)
    .Http(h => { h.Json(j => { j.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb); }); })
    .RebusConsumer(r => { /* 31 subscriptions */ })
    .Executors(e => e.AddScanner<OperationsHandlerScanner>())
    .TryConfigureForTests()
    .Operations(o => o.ScanCallingAssembly().Scan(typeof(IAnalyticsApi).Assembly))
    .AddOpenApi(o => { o.PostConfigure = d => { d.Info = new OpenApiInfo { Title = "..." }; }; })
    .AddAuthentication(a => a.UseContextLoader<ContosoUserAuthorisationContextFactory>())
    .AddAuthorisation()
    .UseRebus());

// AFTER
services.AddBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>(blueprint =>
{
    blueprint.AddResourceAuthorizationProvider(
        ScopePairClaimAuthorizationProvider.WithCrudVerbHierarchy(
            separator: "::",
            legacyScopeMapper: ContosoLegacyScopeMapper.Map,
            allowWhenNoScopeClaims: true,
            additionalIgnoredScopes: [
                "Contoso.ReadWrite.All",
                "ContosoReadWrite",
                "ContosoAdmin.ReadWrite.All",
                "ContosoAdmin.ReadWrite",
                "ContosoPartner.ReadWrite"]));
    blueprint.AddUserAuthorisationContextFactory<ContosoUserAuthorisationContextFactory>();

    blueprint.ConfigureJson(json =>
    {
        json.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    });

    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info =>
    {
        info.Title = AppDefinition.Instance.OpenApiTitle;
        info.Version = "1.0";
    });
});

// Rebus subscriptions remain app-owned — registered separately
services.AddBlueprintRebus(RebusSetup.Setup(...));
```

**File: `Startup.cs` — `Configure` method:**

```csharp
// BEFORE
app.UseEndpoints(endpoints =>
{
    endpoints.MapContosoHealthChecks(this._configuration);
    endpoints.MapBlueprintApi("api/");
});

// AFTER
app.UseEndpoints(endpoints =>
{
    endpoints.MapContosoHealthChecks(this._configuration);
    endpoints.MapBlueprintApi<AnalyticsBlueprintApp, AnalyticsBlueprintAppExecutor>();
});
```

### A.4 Handler Changes

**File: `Api/GetSentEmailQueryHandler.cs`** — NO changes needed:

```csharp
// Already extends BlueprintApiOperations (or an app-owned ApiOperations base that inherits it), uses InvokeAsync with DI params
// Blueprint handler discovery automatically finds this pattern
public class GetSentEmailQueryHandler : BlueprintApiOperations
{
    public async Task<SentEmailApiResource> InvokeAsync(
        GetSentEmailQuery operation,
        AnalyticsDatabase analyticsDatabase) { ... }
}
```

**File: `Api/FindSentEmailsQueryHandler.cs`** — NO changes needed (same pattern).

**File: `Api/Ingest/IngestCampaignEventCommand.cs`** — NO changes needed
(inline `InvokeAsync` handler on the operation class itself).

### A.5 Rebus Handler Changes

**All 12 Rebus handlers** — NO changes needed:

```csharp
// Rebus handlers implement IHandleMessages<T> and use constructor injection
// These are NOT Blueprint operations — they're Rebus event handlers
// Blueprint.Rebus scanner discovers them automatically
public class EmailSentEventHandler : IHandleMessages<EmailSentMessage> { ... }
```

### A.6 Namespace Changes (Codemod-Automatable)

| Old Import | New Import | Files Affected |
|---|---|---|
| `using Blueprint;` | `using Blueprint.Model;` | Contract + host |
| `using Blueprint.Http;` | `using Blueprint.Http;` (same) | Contract |
| `using Blueprint.Authorisation;` | `using Blueprint.Model.Attributes;` | Contract |
| `using Blueprint.Configuration;` | Remove (no equivalent needed) | Host startup |

### A.7 Project Reference Changes

**`Contoso.Analytics.csproj`**

```xml
<!-- REMOVE all legacy Blueprint project references -->
<!-- Blueprint.csproj, Blueprint.Http.csproj, Blueprint.OpenApi.csproj -->

<!-- ADD -->
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.Runtime\Blueprint.Runtime.csproj" />
<ProjectReference Include="..\..\..\..\blueprint-source-gen\src\Blueprint.SourceGenerator\Blueprint.SourceGenerator.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false" />
```

### A.8 Verification Steps

1. **Build:** `dotnet build` — should compile with 0 errors
2. **Run:** Start service, verify health checks pass
3. **OpenAPI diff:**
   ```powershell
   # Capture baseline from current Analytics
   curl http://localhost:{port}/openapi -o openapi-baseline.json
   # Capture from migrated Analytics
   curl http://localhost:{port}/.well-known/openapi -o openapi-migrated.json
   # Diff
   diff openapi-baseline.json openapi-migrated.json
   ```
4. **Smoke test:** Call both operations via curl/Postman
5. **TypeScript client:** Run `npm run openapi` in admin app with migrated spec

### A.9 Total Change Count

| Change Type | Count | Details |
|---|---|---|
| Add `partial` keyword | 5 | 3 operations + 2 resources |
| New files | 2 | `AnalyticsBlueprintApp.cs`, `AnalyticsJsonContext.cs` |
| Modified files | 2 | `Startup.cs` (registration), `.csproj` (references) |
| Namespace changes | ~4 | Using directive updates (codemod-automatable) |
| Handler changes | 0 | All 14 handlers (2 operation + 12 Rebus) unchanged |
| IQuery<T> declaration | 1 | `FindSentEmailsQuery` must explicitly declare `IQuery<T>` |
| Test changes | 0 | No test projects exist |

**Total: ~12 file touches, 0 handler logic changes, 0 test changes.**
