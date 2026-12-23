---
name: using-blueprint
description: Use when building, migrating, or debugging a consumer application that uses Blueprint's source-generated operation, app-registration, and HTTP execution model, especially when adopting it from legacy Blueprint
---

# Using Blueprint

## Overview

Blueprint is compile-time-first. Consumer code describes operations and app roots so the generator can emit descriptors, registrations, pipelines, and executors. Runtime code should consume generated knowledge, not rediscover the API surface at startup.

## When to Use

- Adding a Blueprint operation, app root, or HTTP host
- Migrating a legacy Blueprint app to source-generated Blueprint
- Diagnosing missing generated descriptors, registrations, routes, or executor behavior
- Understanding which compile-time contract a consumer repo must satisfy

Do not use this skill to change Blueprint internals in `Symprex/blueprint`; use `extending-blueprint` for that.

**REQUIRED BACKGROUND:** Use `using-dotnet` and `dotnet-advisor` when the consumer repo is .NET-based. This skill adds Blueprint-specific contract guidance on top of that baseline.

## Quick reference

| Concern | Consumer contract |
| --- | --- |
| Operation type | Implement `ICommand` or `IQuery`, which extend `IOperation` |
| Descriptor | Expect `static ApiOperationDescriptor Configure()` to be the contract entry point |
| Multiple outcomes | Use `Results<T1, T2>` when an operation contract needs to declare one of two host-agnostic semantic result shapes; both T1 and T2 must be `OperationResult` subtypes (e.g., `Results<OkResult<T>, NotFoundResult<T>>` or `Results<ResourceEventResult<T>, ConflictResult<T>>`); implicit conversion from T1/T2 makes handler returns ergonomic but derived types like `TemplateResourceEvents.Published` need an explicit cast to the base union member type |
| Resource-event discriminator | When a body-bearing `Blueprint.Runtime.Exec.ResourceEventResult<T>` should participate in later descriptor/OpenAPI discrimination, declare `[ResourceEvent("...")]` on the payload type `T` so the event identity is part of the compile-time contract |
| App root | Create a `partial` `BlueprintApp` with `[BlueprintAppScan]`; use `FromAssemblyOf = typeof(...)` when operations live in another assembly. A scan that finds no operations is `BP003` (usually the wrong assembly); an app with none yet, such as a bus-only app, sets `AllowEmpty = true` on its scan, gets an executor with no operations, and registers through `AddBlueprintApi` like any other app — never hand-register an empty `BlueprintApp` |
| Operation grouping | Use `[ApiOperations("Billing")]` on an HTTP-exposed operation when the OpenAPI tag/group should come from an explicit grouped-operation name instead of the namespace-derived fallback |
| Serializer context | If the app maps Blueprint through the HTTP host (`MapBlueprintApi<...>()`) and any scanned operation can produce a body-bearing HTTP response contract, declare `[BlueprintAppSerializerContext(JsonSerializerContextType = typeof(AppJsonContext))]` on the `BlueprintApp` root so the build can prove the app-owned `JsonSerializerContext` covers those generated HTTP contracts; missing declaration now fails with `BP007`, incomplete declared coverage fails with `BP006`, and the generated app now persists both the declared serializer-context type and the declared `JsonSerializable(...)` body-type inventory (`BlueprintApp.AppOwnedSerializerContextType` / `AppOwnedSerializerContextBodyTypeNames`) as the compile-time/OpenAPI ownership seam rather than a runtime serializer switch |
| Operation names | Descriptor names are legacy Blueprint's: `Query` and then `Command` are removed wherever they occur in the type name, and the result is PascalCased with acronyms folded, so `GetSentEmailQuery` is `GetSentEmail` but `GenerateVCardQuery` is `GeneratevCard` and `GetHTMLPreviewQuery` is `GethtmlPreview` — expect those `operationId`s, and `BP009` when two operations end up with the same one. When an app prefixes its operations (for example `PortalResetActiveUsersCommand`) but its API should expose `ResetActiveUsers`, declare `[BlueprintAppOperationNames(Remove = "Portal")]` on the `BlueprintApp` root rather than renaming the OpenAPI output: it renames the operations for every reader of `ApiOperationDescriptor.Name` in that app (`operationId`, request-body schema keys, `x-links`, and code reading `link.OperationDescriptor.Name` such as an auth-manifest query, but not the compile-time manifest artifacts, which are keyed by type), removes every occurrence from that cased name, leaves resource schema names alone, and fails with `BP011` if two operations end up with the same name or one ends up with none |
| Generator wiring | Reference Blueprint's generator as an analyzer so compile-time generation runs; in this repo the sample uses `ProjectReference` with `OutputItemType="Analyzer"` and `ReferenceOutputAssembly="false"` |
| HTTP host | Declare the base path and OpenAPI description in `AddBlueprintApi` (`UseBasePath`, `ConfigureOpenApi`, `ConfigureOpenApiSchemas`, `ConfigureOpenApiOperations`), then map the generated surface with `MapBlueprintApi<TApp, TExec>()`. The older `MapBlueprintApi<TApp, TExec>(basePath, configureOpenApi: ...)` still works, but cannot be combined with `BlueprintEmitOpenApi`, which writes `Spec/openapi.json` at build time without reaching `MapBlueprintApi` |
| Authorization | `[Resource("noun", "verb")]` for scope-pair auth; `[FromResource(typeof(X))]` for scope inheritance; `[AllowAnonymous]` for public access; `[MustBeAuthenticated]` for identity-only checks without scopes |
| Sensitive data | `[Sensitive]` on properties signals audit sinks to redact/mask that data |
| Audit opt-out | `[DoNotAudit]` on a class opts out of automatic audit recording |
| Trace opt-out | `[DoNotRecordPerformanceMetrics]` on a class suppresses Activity/trace span creation |
| Validation | Prefer declarative `ValidationAttribute` usage; Blueprint generates validation from those contracts, and the current retained Blueprint-specific set now includes `Blueprint.Validation.GreaterThanPropertyAttribute`, `Blueprint.Validation.LessThanPropertyAttribute`, `Blueprint.Validation.GreaterThanAttribute`, and `Blueprint.Validation.LessThanAttribute` |
| Debugging | Prefer build diagnostics, generated output, manifests, and sample patterns over runtime guesswork |

## Advanced analyzer extensions

- Companion analyzer packages should derive from Blueprint's default descriptor/pipeline generator composition instead of replacing the built-in module set wholesale.
- Package-owned exception translators belong in generator modules that contribute through `IExceptionTranslationContributor`; that keeps ordering/conflict diagnostics and descriptor failure metadata aligned with Blueprint's built-in translators.

## Consumer companion generator packages

A consumer package can ship companion generators that extend Blueprint's compile-time behavior for custom hosts:

1. **Companion descriptor generator** — derives from `OperationDescriptorSourceGenerator`, calls `CreateDefaultConfig(new CustomHostModule())` in the constructor. Adds host exposure and custom descriptor metadata for operations matching a consumer-defined marker interface.
2. **Companion pipeline generator** — derives from `OperationExecutorPipelineSourceGenerator`, calls `CreateDefaultConfig(new CustomPipelineModule())` in the constructor. Adds host-specific pipeline steps conditionally for marked operations.
3. Both generators can run in the same compilation without conflicts (descriptor files use `*_Descriptor.g.cs` hint names, pipeline files use `*ExecutorPipeline.g.cs`).

### Custom host registration pattern

- Implement `IBlueprintSourceGeneratorModule`, `IDescriptorContributor`, and `IEnabledHostContributor` on a single module
- Set `Category = BlueprintModuleCategory.Core` and `Order = 0` (host modules MUST be Core to run before projection modules)
- Return the custom host name from `IEnabledHostContributor.HostNames` (e.g., `["messaging"]`)
- In `ContributeToDescriptor`, check `context.GetOperationTypeSymbol().AllInterfaces` for the consumer marker interface, then call `context.AddMetadata(new HostExposureRegistration("messaging", locationInfo))`

### Conditional pipeline module pattern

- Implement `IBlueprintSourceGeneratorModule` and `IPipelineContributor`
- In `ContributeToPipeline`, check `context.Operation.TypeSymbol.AllInterfaces` for the consumer marker
- Early-return if not matched — this ensures non-matching operations get the standard pipeline
- Use `BlueprintModuleCategory.Consumer` for pipeline-only modules (ordering relative to Core modules is fine here since pipeline modules don't need to run before projection)

At runtime, `BlueprintApp.GetOperationsForHost("custom-host")` returns operations whose generated descriptors carry `OperationHostExposureFeatureData(["custom-host"])` — the runtime mechanism is completely host-name-agnostic.

## Validation contract

- Treat validation attributes as compile-time inputs first and runtime behavior second; if the build can prove the contract is wrong, expect a diagnostic instead of a runtime repair path.
- The validation pipeline plans each property independently: supported attributes generate direct inline checks (fast-paths), while unsupported attributes fall back to per-property runtime validation.
- **Standard DataAnnotations fast-paths:** `Required`, `MaxLength`, `MinLength`, `StringLength`, `EmailAddress`, `Phone`, `Url`, `Range(int,int)`, `RegularExpression` (single-arg constructor).
- **Blueprint-specific fast-paths:** `GreaterThanProperty`, `GreaterThan`, `LessThanProperty`, `LessThan`, `RequiredIf`, `RequiredIfNot`, `RequiredItemsIf`, `RequiredItemsIfNot`, `NotAllowedIf`, `NotEmptyList`, `MaxItemsList` — all in `Blueprint.Validation.*`.
- **Conditionally-required collections:** `RequiredIf`/`RequiredIfNot` do a scalar presence check, so an empty list passes even when active — the generator rejects them on collection properties (`BPV017`). Use `RequiredItemsIf`/`RequiredItemsIfNot` (non-empty when a sibling matches) or `NotEmptyList` (unconditional) instead. Being cross-property conditional, `RequiredItemsIf*` is enforced at runtime only and is absent from the OpenAPI schema.
- **Compile-time cross-property validation:** `CompareAttribute` (BPV001), `GreaterThanPropertyAttribute` (BPV002), `RequiredIfAttribute` (BPV003), `RequiredIfNotAttribute` (BPV004), `NotAllowedIfAttribute` (BPV005), `LessThanPropertyAttribute` (BPV006), `RequiredItemsIfAttribute` (BPV015), and `RequiredItemsIfNotAttribute` (BPV016) all reject invalid property references at build time.
- **OpenAPI constraint projection:** validation attributes automatically project into OpenAPI schemas — `Range` → min/max, `RegularExpression` → pattern, `MaxLength`/`MinLength`/`StringLength` → length constraints, `EmailAddress` → `format: "email"`, `Url` → `format: "uri"`, `Phone` → `format: "phone"`.
- If an HTTP-exposed operation needs a consumer-owned OpenAPI tag/group that differs from the namespace-derived fallback, declare `[ApiOperations("...")]` on the operation type; the descriptor and OpenAPI seams now prefer that explicit group name when it is present.

## Authorization contract

- **Scope-pair model:** `[Resource("noun", "verb")]` declares that an operation requires a specific scope pair. Multiple `[Resource]` attributes on one operation use any-of semantics (the caller needs at least one).
- **Scope inheritance:** `[FromResource(typeof(X))]` inherits scope pairs from another operation's direct `[Resource]` declarations (not transitive). Cannot be combined with `[Resource]` on the same operation (BPAU005).
- **Implicit authentication:** Operations with `[Resource]` or `[FromResource]` automatically require an authenticated identity; you do NOT also need `[MustBeAuthenticated]`.
- **A provider is required for scope pairs:** once any operation uses `[Resource]` or `[FromResource]`, register an `IResourceAuthorizationProvider` (`blueprint.AddResourceAuthorizationProvider<T>()`, e.g. the built-in `ScopePairClaimAuthorizationProvider`). Without one, `MapBlueprintApi` throws at start-up naming the operations, and the generated check refuses each one with a plain `403`, logged at Error. That 403 is what an in-memory test host sees, so register one there too. Before Symprex/blueprint#41 a missing provider let every authenticated caller through. An app with neither attribute needs no provider. A provider returns an `ExecutionAllowed` decision (`401`/`403` by failure type, titled with its message, reason only logged), and every registered provider must allow.
- **Instance-level grants:** `blueprint.AddResourceKeyAuthorization()` registers `ResourceKeyAuthorizationProvider`, which allows a scope pair only when the caller holds a `ResourceGrant` covering its resolved key (exact, or `/*` below a segment boundary). Supply the grants with `AddResourceGrantSource` (the built-in `ScopePairClaimResourceGrantSource` reads `{key};{Noun}::{Verb}` claims) and partial keys' expansion with `AddResourceKeyExpander<T>()`; a partial key no expander handles is denied. Handlers that filter by what the caller may do with another operation ask `context.CanExecuteAsync(operation)` when they have the instance, which expands its keys as its execution would, judging the instance as given (set what execution would populate, such as `TenantId`). They ask `context.CanExecuteAsync<TOperation>(resourceKey)` when they have only a key: that check refuses whenever a provider declares `ReadsOperation` for the operation, so use the instance overload there; `ResourceKey.IsWithin`, `ResourceGrant.IsWithin` and `ResourceKey.TryGetTopLevelPrefix` place keys and grants in the hierarchy. See `docs/authorization.md`.
- **Reading declarations at runtime:** use the descriptor's generated `OperationAccessFeatureData` (declared mode) and `OperationAuthorizationFeatureData` (scope pairs, `InheritedFrom`, `InheritedTemplateOverride`) rather than reflecting over the attributes; see `docs/authorization.md`.
- **Identity-only checks:** Use `[MustBeAuthenticated]` when the operation needs an authenticated caller but has no specific scope requirements.
- **Anonymous access:** Use `[AllowAnonymous]` for public endpoints. Cannot be combined with `[Resource]` or `[MustBeAuthenticated]` (BPAU002/BPAU003).
- **Business-level authorisers:** every operation, linked or not, is authorised unless its descriptor allows anonymous access (`[AllowAnonymous]`, a background task without `[MustBeAuthenticated]`, a message subscribed through `AddBlueprintRebusConsumer`, from start-up) or the context skips authorisation (since v1.0.6): an anonymous caller is refused (`UnauthenticatedResult`, "Access denied. Anonymous access is not allowed."), and a user is asked of the registered `IApiAuthoriser`/`IOperationAuthoriser`s. An operation with no link is executed in process, so its user is `ApiOperationContext.UserPrincipal`; a test executing one needs a user or `SkipAuthorisation`. An integration marks descriptors at start-up with an `IOperationDescriptorConvention`.
- **Compile-time diagnostics:** BPAU001 (auth on non-HTTP op), BPAU002 (conflicting AllowAnonymous + MustBeAuthenticated), BPAU003 (Resource + AllowAnonymous), BPAU004 (empty noun/verb), BPAU005 (FromResource + Resource on same op), BPAU006 (FromResource target has no Resource attrs).

## HTTP routing contract

Blueprint infers HTTP method from the operation interface convention (`IQuery` → GET, `ICommand` → POST) but allows explicit overrides:

- **Explicit method:** `[HttpGet]`, `[HttpPost]`, `[HttpPut]`, `[HttpPatch]`, `[HttpDelete]` on the operation class (from `Blueprint.Model.Attributes`)
- **Custom method:** `[HttpMethod("OPTIONS")]` for non-standard HTTP methods
- **Route registration:** Routes are declared through `[SelfLink]` or `[RootLink]` (see Link generation below), not through a separate routing attribute

### Convention defaults

| Interface | Default HTTP method |
| --- | --- |
| `IQuery<T>` | GET |
| `ICommand<T>` / `ICommand` | POST |

Override when needed (e.g., a DELETE command):

```csharp
[RootLink("/templates/{Id}")]
[HttpDelete]
public partial class ArchiveTemplateCommand : ICommand<KeyOnlyResourceEventResult>
{
    public required string Id { get; set; }
}
```

## Link generation and resource affordances

Blueprint generates HATEOAS-style `$links` on API resources using source-generated marker attributes. These attributes are emitted into the consumer compilation by the generator.

## OpenAPI metadata

Blueprint generates a complete OpenAPI document from source-generated descriptors. Several attributes and conventions control the document shape:

- **Operation grouping:** `[ApiOperations("Templates")]` sets the OpenAPI tag for an operation. The optional `Description` property sets the tag description in the document-level tags section.
- **Deprecated operations:** Apply `[Obsolete]` to an operation class; the generated OpenAPI entry sets `deprecated: true`.
- **Enum values:** Enum-typed operation properties are projected into OpenAPI schemas with their declared values.
- **Security schemes:** Operations carrying `[Resource]` or `[MustBeAuthenticated]` automatically project a security requirement in the OpenAPI document. The default scheme is `Bearer` (`http`/`bearer`/`JWT`).
- **OpenAPI document info:** Use `BlueprintHttpOptions` to configure top-level document metadata (`Contact`, `License`, `TermsOfService`) via `ConfigureHttp(...)` at registration time.
- **When the document is rendered:** by default `MapBlueprintApi` renders it as the API is mapped, so a document that cannot be rendered fails startup. A test suite that builds a host per test should set `BlueprintHttpOptions.RenderOpenApiDocumentOnFirstRequest` so hosts that never read the document never pay for rendering it.
- **Validation constraint projection:** validation attributes automatically project into OpenAPI parameter and request body schemas (see Validation section above).
- **Format hints:** `EmailAddress` → `format: "email"`, `Url` → `format: "uri"`, `Phone` → `format: "phone"`.

### SelfLink — parameterized resource link

`[SelfLink(typeof(TResource), "/route/{Param}")]` declares a "self" relation for a resource type. The route pattern contains placeholders that map to operation properties:

```csharp
[SelfLink(typeof(TemplateApiResource), "/templates/{Id}")]
[HttpGet]
public partial class GetTemplateQuery : IQuery<Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>
{
    public required string Id { get; set; }
}
```

### RootLink — collection or action link

`[RootLink("/route")]` declares a root-level route with no resource binding. Used for collection endpoints or commands that don't target a specific resource:

```csharp
[RootLink("/templates")]
[HttpPost]
public partial class CreateTemplateCommand : ICommand<ResourceEventResult<TemplateApiResource>>
{
    [Required] public string? Name { get; set; }
}
```

Every root link — each `[RootLink]`, and each `[Link(null, ...)]` — of an exposed operation is also listed by the app's **root-metadata document**, which `MapBlueprintApi` serves anonymously at `GET <basePath>`, as legacy Blueprint's `RootMetadataOperation` did: `{"$object":"root","$links":{...},"$partial":false}`, each link keyed by its `Rel`, or by the operation's own descriptor name (before any `[BlueprintAppOperationNames]` removal) when it has none, with an absolute href whose placeholders are left as a template. It is not in the OpenAPI document. An app whose own operation answers `GET` at the base path keeps that operation there instead. A route may be declared with or without a leading slash; both route under the base path with one slash.

### ApiResource and ILinkableResource

Response types that need `$links` should extend `ApiResource` (in `Blueprint.Model`):

```csharp
public partial class TemplateApiResource : ApiResource
{
    public override string Object => "template";
    public override string ResourceKey => this.Id;

    public string Id { get; private set; }
    public string Name { get; private set; }
}
```

- `Object` — the resource type discriminator serialized as `$object`
- `ResourceKey` — the stable key used for link URL generation (must match route placeholder values)
- `Links` — the `$links` dictionary populated by the generated pipeline's link generation step
- `IsPartial` — set to `true` when a list response omits expensive fields

The generated pipeline populates links automatically when the handler returns a result containing an `ILinkableResource`. The resource is linked whether it is returned bare, as the content of an `OkResult<T>`, `CreatedResult<T>` or `AcceptedResult<T>` (alone or as a `Results<T1, T2>` member), or as a resource event's data, and an idempotency replay links it again for the request it answers. Every resource reached from it through properties is linked too, once each: a resource property, the items of a list, array or dictionary held in one, and a resource inside a plain class or an expanded `Expandable<T>`. `ResourceWalker` does that walk, through a `WalkChildren` override the generator writes into each `partial` resource (call `ResourceWalker.Collect` for the resources it reaches, or implement `IResourceVisitor` and call `ResourceWalker.Walk`, to reuse it), so a resource holding resources must be `partial` (BP014 is an error otherwise); declare a property holding resources as a materialised collection (`IReadOnlyList<T>`, an array, a dictionary) and assign `.ToList()`, since an `IEnumerable<T>`, `IQueryable<T>` or `IAsyncEnumerable<T>` property of them fails the build (BP015), and a deferred sequence held through `object` or an interface fails the response. Links are derived from all operations that declare `[SelfLink(typeof(TResource), ...)]` matching the resource type.

### Route placeholder mapping

Route patterns support `{PropertyName}` syntax. The placeholder binds to the operation property of the same name. For cross-property mapping (when the operation property name differs from the resource key), use `{OperationProperty:ResourceProperty}` syntax:

```csharp
[SelfLink(typeof(TemplateApiResource), "/templates/{TemplateId:Id}")]
```

ASP.NET's inline forms bind their property from the route too: an optional placeholder `{Ext?}`, a default `{Kind=all}`, a constraint `{Id:int}` (also with an argument, `{Tag:minlength(1)=(any)}`) and a catch-all `{*rest}`. An optional or defaulted placeholder is a path parameter with `required: false` in the OpenAPI document, keyed without its `?` or `=default` (`/files/{Name}.{Ext}`); constraints stay in the key.

When the property is `null`, the generated client's URL:

- sends a defaulted placeholder's default in its place (`/kinds/all`, `/sections/all/details`);
- leaves out an optional placeholder in the run of optional segments that ends the route, with the `/` or `.` before it (`/files/abc`, `/reports/2026`), and keeps a trailing slash (`/archives/`);
- has no URL (`BuildUrl` returns `null`) where leaving it out would move another value into its place: an optional segment before one that is set (`/reports/{Year?}/{Month?}` with only `Month`), an optional placeholder after a `.` whose segment has a value with a `.` of its own (`Name = "abc.txt"` in `/files/{Name}.{Ext?}`), or an optional placeholder followed by anything else (`/notes/{Source?}/details`), which is required.

A property that cannot be `null`, such as an `int`, is always sent. A gateway forward needs a value for an inner optional or defaulted placeholder only where the client above does (BPGW010), and BPGW029 rejects a gateway that leaves an earlier optional segment `null` while it can fill a later one; `[Hide]` the earlier one if the inner operation or `OnMap` sets it.

These rules are for the route and the generated client. Resource-link interpolation (`[SelfLink]` and `[Link]` URLs filled from a resource's properties) does not read `?` or `=default`, so do not declare a resource link with one.

### Link attribute — custom relations

`[Link(typeof(TResource), "/route", Rel = "custom-rel")]` declares a named relation link:

```csharp
[Link(typeof(TemplateApiResource), "/templates/{Id}/versions", Rel = "versions")]
```

A `[Link]` without a `Rel` is keyed — in the resource's `$links` and in `x-links` — by its operation's own descriptor name, before any `[BlueprintAppOperationNames]` removal, as legacy Blueprint keyed it: `DeleteGroupCommand`'s link is `DeleteGroup`, and `GetUserVCardQuery`'s is `GetUservCard`. Two Rel-less links on one resource therefore have two keys.

### Compile-time diagnostics

- **BPLG001** — Route placeholder `{X}` does not match any public property on the operation
- **BPLG002** — Duplicate self link for the same resource type
- **BP002** — SelfLink/RootLink applied to a non-partial class (prevents generated code emission)

## Property binding contract

Blueprint's `PropertyOwnershipModule` generates HTTP request binding code at compile time. Properties are bound from different HTTP sources based on attributes and conventions.

### Binding attributes

| Attribute | Source | Notes |
| --- | --- | --- |
| `[FromRoute]` | Route segment `{Name}` | Marker only; placeholder name must match property name |
| `[FromQuery]` | Query string `?name=` | Optional `Name` property overrides the parameter name |
| `[FromHeader("X-Header")]` | HTTP header | Header name required (doesn't follow C# conventions) |
| `[FromCookie("name")]` | HTTP cookie | Cookie name required |
| `[FromBody]` | JSON request body | Marker; uses camelCase property name for field matching. On a `Stream`, the raw body (see Streaming request bodies) |

### Convention-based binding

When no explicit attribute is present, Blueprint infers binding source from context:

1. Properties whose names match route placeholders bind from **route**
2. For `GET`/`DELETE` operations (no body), remaining properties bind from **query string**
3. For `POST`/`PUT`/`PATCH` operations, remaining properties bind from **JSON body**

### Example — mixed binding

```csharp
[SelfLink(typeof(TemplateApiResource), "/templates/{Id}")]
[HttpPut]
public partial class UpdateTemplateCommand : ICommand<ResourceEventResult<TemplateApiResource>>
{
    // Bound from route (matches {Id} placeholder)
    public required string Id { get; set; }

    // Bound from JSON body (POST/PUT convention)
    [Required] public string? Name { get; set; }
    public string? HtmlSource { get; set; }

    // Bound from header explicitly
    [FromHeader("X-Correlation-Id")]
    public string? CorrelationId { get; set; }
}
```

### Streaming request bodies

An operation's body is JSON unless one of its body properties says otherwise, by its type:

- **`[FromBody] Stream`** — the property is handed the request body itself, unread, of any content type. It must be the operation's only body property (BPPO014); its other properties come from the route, query string or headers. OpenAPI documents the body as `application/octet-stream`, a binary string.
- **`IFormFile`** — the body is `multipart/form-data` (or URL-encoded): each `IFormFile` property is the file part of its camel-case name, and every other body property is the form field of that name, parsed as a query-string value is (a scalar, an enum or an array of either; BPPO016). A JSON body is refused with a 415. ASP.NET Core's form reader and its `FormOptions` limits apply: a large file is spooled to disk, so memory stays bounded. Unless the operation is `[AllowAnonymous]`, the caller's identity is checked before the form is read, so an anonymous caller gets a 401 without anything being spooled. OpenAPI documents the body as `multipart/form-data`, files as binary strings.

Neither can be on an operation that answers GET (BPPO015). Every property read from such a body needs a public getter, since the clients build the body from it, and a public or init-only setter, since the pipeline sets it (BPPO017). The generated clients — a `[BlueprintClient]`, `BlueprintHttpClient<TApp>` and a gateway's forward — send such an operation as a stream or a form too, never as JSON, through the `IHttpRequestBodyBuilder` the generator implements on it. A gateway that exposes or forwards a `Stream` body therefore streams it upstream as it arrives. A multipart one is different: the gateway's own host reads the whole inbound form first, spooling large files to disk, and only then sends the files upstream, so nothing reaches the upstream until the caller has sent everything:

```csharp
[RootLink("/templates/{Id}/source")]
[HttpPut]
public partial class ImportTemplateSourceCommand : ICommand<TemplateUploadApiResource>
{
    public required string Id { get; set; }

    [FromBody]
    public Stream Content { get; set; } = Stream.Null;
}

[Expose<ImportTemplateSourceCommand>]   // in the gateway: the inbound body goes upstream unbuffered
[RootLink("/templates/{Id}/source")]
[HttpPut]
public partial class ImportGatewayTemplateSourceCommand : ICommand<TemplateUploadApiResource>;
```

A body sent as content takes the operation's streams over: sending reads them, and disposing the request disposes them.

## Auditing and observability contract

- **Audit opt-out:** `[DoNotAudit]` (from `Blueprint.Auditing`) on an operation class stops the audit sink being called for it (the audit observer `AddBlueprintApi` registers does not apply to it).
- **Sensitive properties:** `[Sensitive]` (from `Blueprint.Auditing`) on a public property signals audit sinks and logging pipelines to redact or mask that value. Does not affect HTTP/OpenAPI contracts.
- **Trace suppression:** `[DoNotRecordPerformanceMetrics]` (from `Blueprint.Auditing`) on an operation class suppresses Activity/trace span creation for noisy or polling endpoints.
- **Generated audit events:** The audit sink completion observer emits structured `blueprint.audit.started`, `blueprint.audit.succeeded`, and `blueprint.audit.failed` activity events with `blueprint.operation.type` tags when an `IAuditSink` is registered. Trace correlation is inherent via the enclosing Activity.

## Background tasks contract

Blueprint supports deferred task execution through `IBackgroundTaskScheduler`:

1. **Declare a task operation:** Implement `ICommand<T>` (or `ICommand<NoResultOperationResult>`) and also implement `IBackgroundTask` from `Blueprint.Tasks`. Mark with `[TaskHost]` to exclude from HTTP mapping and include in the task host.
2. **Enqueue from a handler:** Inject `IBackgroundTaskScheduler` as a handler DI parameter, call `scheduler.Enqueue(new MyTask { ... })`.
3. **Generated flush:** The `BackgroundTaskFlushModule` runs at Order=1000 in PostExecution — after UoW save and audit. It calls `scheduler.FlushAsync()` only on handler success.
4. **Task host dispatch:** `BlueprintApp.GetOperationsForHost("tasks")` returns all task-marked operations. The executor finds and runs the matching pipeline when a scheduled task arrives.
5. **Outside an operation:** a task enqueued from a Razor page, controller or other request-scoped service is released only when the host registers `app.UseBlueprintTaskRunner()`, which calls `RunNowAsync()` on the request's scheduler after the rest of the pipeline returns (not when it throws), and releases nothing for a request routed to a Blueprint operation. A plain Rebus `IHandleMessages<T>`'s tasks are released by `BlueprintApiActivator` straight after its unit-of-work save.

### Implementation pattern

```csharp
// In startup
blueprint.AddBackgroundTaskScheduler<InProcessBackgroundTaskScheduler>();
// Or for production: blueprint.AddBackgroundTaskScheduler<HangfireTaskScheduler>();

// In a handler that triggers async work
public static async Task<ResourceEventResult<Template>> HandleAsync(
    PublishTemplateCommand command,
    IBackgroundTaskScheduler scheduler)
{
    var result = /* do work */;
    scheduler.Enqueue(new SendTemplateSharedNotificationTask { TemplateId = command.Id });
    return result;
}
```

The flush-on-success semantic guarantees tasks are only dispatched when the command succeeds and after the unit-of-work is committed.

## Messaging contract (Rebus)

`AddBlueprintRebus` registers the DI `IBus` as an internal decorator over the real bus (`IBusStarter.Bus` is still the raw `RebusBus`). From v1.0.7, a handler for an operation delivered as a message can work with the message it is handling, as a plain `IHandleMessages<T>` always could:

- **Defer or forward:** `bus.Advanced.TransportMessage.Defer(delay)` / `Forward(queue)` run in the incoming message's transaction. The copy goes out when that message completes, and is discarded if the handler throws. Before v1.0.7 both threw `KeyNotFoundException: 'stepContext'`.
- **Read the message:** inject Rebus' `IMessageContext` to read its headers, e.g. `Headers.DeferCount` (`rbs2-defer-count`) to cap how often a handler defers. `MessageContext.Current` stays null inside the pipeline, so correlation headers on published messages are unchanged.
- **Plain handlers with an outbox:** a plain `IHandleMessages<T>` whose transaction has an outbox enlisted defers and forwards past it. The copy is sent after the message's save succeeds, so it can defer while the database behind the outbox is down, and is discarded if the handler throws or the save fails.
- **Publish and Send are unchanged.** They still go through the pipeline's own transaction and any outbox.
- **Not covered:** `bus.Reply` from an operation handler, and an operation that a plain handler executes in process.
- **Tests:** assert on `IBusStarter.Bus`, not the DI `IBus`, when a test needs the raw `RebusBus`.
- **Inbox (redelivered messages are dropped):** opt-in: an app that registers a message inbox, `IMessageInbox` (`AddMartenMessageInbox()`, plus `StoreOptions.AddBlueprintMessageInboxEntries()` for an app that builds its own; `AddInMemoryMessageInbox()` in tests), independent of the idempotency store (registering `AddMartenIdempotencyStore()` does not turn it on), with an `IUnitOfWork` and an outbox enlisted in the transaction (an `IRebusTransactionEnlistment`; without one the inbox is off, as sends after the save would not be durable) looks each received message up before its handler runs, operation or plain `IHandleMessages<T>`: a message whose first delivery committed is acknowledged and dropped; otherwise, once the handler has succeeded and straight before the save that commits its change, its id is inserted into the handler's own unit of work and commits with that change, so a failed delivery records nothing and its retry runs, and a save the handler makes on its own never commits it. A delivery whose handler defers or forwards its own message (through the registered `IBus`) is not recorded, as that copy is sent after the save outside any outbox; nor one whose scope holds background tasks not yet dispatched (`IBackgroundTaskBuffer`; a scheduler that cannot say is taken to hold some), as they are dispatched after the save, nor one whose `IMessageOutbox` may hold messages (`IMessageOutboxBuffer`), which the pipeline commits after the save; a dropped plain delivery saves nothing. Entry (`MessageInboxEntry`, no result stored): id from the input queue (one id published to several queues is handled by each) and `rbs2-msg-id` with `%` and `#` escaped (plus `#defer-n` for a deferred copy, which is handled when it comes back). 7 days by default (`RebusInboxOptions.Retention`), cleaned up hourly by `ExpiredMessageInboxEntryCleanupService` (`ExpiredMessageInboxEntryCleanupOptions`). Opt out with `[NoRebusInbox]` on an operation, plain handler or message type (any one handler opting out takes the whole delivery out). Not for `[DoNotSaveChanges]` or `[NoRebusTransaction]`. Two concurrent deliveries both run, and the loser's save is refused then dropped on its rerun (`[RetryOn]`, the rerun an `[IdempotencyKey]` property implies, or Rebus's retry), so **outside calls still need a key derived from the message id**, the same on every attempt; the inbox cannot cover a call made before a crash. An app that passes `BlueprintApiActivator` to `Configure.With` itself sets `InputQueueAddress`. Full detail: `docs/integration-packages.md#rebus-inbox`; reasoning: `docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md`.

## Persistence contract (Unit of Work)

Blueprint's `UnitOfWorkModule` generates a `SaveChangesAsync` call for every operation at Order=900 in PostExecution:

- **Every operation:** Commands, queries and background tasks all save, as legacy's save middleware did (queries since v1.0.3; `BPP001` is retired).
- **Only on success:** Save only runs when `handlerResult.WasSuccessful` is true.
- **Optional DI:** If no `IUnitOfWork` is registered, the step is skipped gracefully.
- **DI scope owns disposal:** The unit-of-work instance is disposed by the DI container scope, not by Blueprint. Register as scoped.
- **Opt-out:** `[DoNotSaveChanges]` on any operation suppresses the generated save call.
- **A concurrency conflict is a 409, not a 500:** when the save meets a concurrency conflict, because another request wrote first, the unit of work throws `ConcurrencyConflictException` (`MartenUnitOfWork` does for Marten's `ConcurrencyException` and `DocumentAlreadyExistsException`, and for a unique violation of queued SQL on a constraint named with `TreatUniqueViolationAsConcurrencyConflict`), and the pipeline answers with a 409 problem. Name the operation's own with `[ConcurrencyConflictError(nameof(ConcurrentUpdate))]`, a static `ApiExceptionFactory` field or property of the operation class that the generated pipeline can read — not private, and public on an operation from another assembly (BPP002 otherwise), which is then documented in OpenAPI; without it the answer is Blueprint's undocumented `concurrency-conflict` (`ConcurrencyConflictErrors.Default`). So a handler that expects a clash only stores: it does not save part-way through, or in a session of its own, to catch the store's exception. Only the pipeline's own saves are mapped. A handler that saves for itself gets no 409: `IDocumentSession.SaveChangesAsync` throws Marten's exception, and `IUnitOfWork.SaveChangesAsync` throws `ConcurrencyConflictException`.
- **Rerun a find-or-create instead of catching the clash:** `[RetryOn("db-concurrency-conflict")]` (or `[RetryOn("db-concurrency-conflict", Times = n)]`, 1–5) reruns the whole operation when its save meets a concurrency conflict, each attempt (the first included) in a DI scope of its own that is disposed before the next begins, rolling back a refused attempt's transaction, so the rerun's lookup finds the winner; after the last rerun the answer is the 409. Every execution is a root and is rerun; never a cancelled one. Each rerun loads the user's authorisation context again unless the host supplied one. Safe because the refused attempt's store writes roll back, its Rebus sends (pipeline transaction), `IMessageOutbox` messages and background tasks are left uncommitted in its scope, and nothing is audited for it. Not safe by itself for what is kept or repeated: writes saved part-way (the handler's own save) stay, and direct outside calls run again — each needs an idempotency key that is the same on every rerun (from the operation's identity, e.g. the Rebus message id, never per attempt) and the same request body (Chargebee 422s a changed one), or better, move the call into an outbox message. `db-concurrency-conflict` is refused with `[DoNotSaveChanges]` (BPRT001; other policies are allowed there). Any `[RetryOn]` is refused with `[NoRebusTransaction]` (BPRT002), a count outside 1–5 (BPRT003), a `Stream` property, read once by the first attempt (BPRT004), or on a background task, whose context is restored into its own scope (BPRT005; the task runner retries it), and with a null, empty or whitespace name or the same name twice on one operation (BPRT006). **Other policies:** the attribute names a registered policy, so `[RetryOn("transient-db")]` (`MartenRetryPolicies.TransientDb`, from `AddBlueprintMarten`) reruns twice, after 200 ms and 1 s with jitter, when a database call fails transiently (a connection drop, a server shutdown). Register your own with `blueprint.AddRetryPolicy(name, p => p.On<TException>(when).Times(n).RetryWithCooldown(a, b).WithJitter())` in `AddBlueprintApi`, and change a registered or built-in policy's `Times` or cooldowns with `ConfigureRetryPolicy` (jitter can be turned on, not off). An operation may carry several `[RetryOn]`s: a failure goes to the first, in written order, whose policy matches, and each policy counts its own reruns. A name no one registered fails the host at start, or the executor as `MapBlueprintApi` or a Rebus handler first makes it, listing every one in every registered app. A failure after a save that succeeded (the outbox commit, the audit, the task flush), or once the attempt has begun to publish (its outbox commit, its Rebus transaction's completion, an audit record, its task flush), whatever was saved and whatever fails, is never rerun, whatever the policy matches; a save's own refusal or transient failure still is. The policy decides which failures rerun, never whether the operation is safe to run again: that statement is the attribute. `transient-db` can rerun after a `COMMIT` that had landed, so use it only on operations safe to rerun then (a find-or-create). Only conflicts the unit of work raises are rerun by `db-concurrency-conflict`: with Marten a version clash, or a document write refused as a duplicate on its id or on any unique index (Marten 6.4.2 raises both as `DocumentAlreadyExistsException`), so a find-or-create keyed on a unique index is rerun too; a handler that checks the key gets its validation error on the rerun. A unique violation (`23505`) of `QueueSqlCommand` SQL, or of a command the save runs on the session's connection, is one only on a constraint the app names with `services.AddBlueprintMarten(marten => marten.TreatUniqueViolationAsConcurrencyConflict("stream_events_pkey"))` (or `AddBlueprintMartenWithTenancy`; `("schema", "constraint")` for one schema only; each compared whole, never joined with a dot): name a key that is a concurrency check, such as an event table's `(stream_id, version)` primary key, never one a rerun meets again; any other (`MartenCommandException`) and a stream started under a taken id are not (500). A command the handler runs itself, before the save, is not mapped. Not for a conflict the caller can force (a client-supplied version or ETag): every attempt fails. Each rerun is the `blueprint.operation.retry` activity event (tags `blueprint.retry.policy`, `blueprint.operation.rerun`, `blueprint.retry.times`, `blueprint.retry.cooldown_ms`) and log event 35. Reasoning: `docs/adr/2026-11-27-rerunning-an-operation-after-a-refused-save.md`.
- **Answer a repeated request with the first result (idempotency key):** an operation with one property marked `[IdempotencyKey]`, of the `IdempotencyKey?` value type only (a `string` key, as 3.4.0 allowed, is BPP011; set one in process with `IdempotencyKey.Parse`; made only by `Parse`/`TryParse`, so always 1–255 characters of visible ASCII and space, a header that is not a key is the `idempotency_key_invalid` 400, JSON is a plain string, and OpenAPI writes the bounds and pattern under every naming) (`Blueprint.Idempotency`; the attribute alone binds the IETF draft's `Idempotency-Key` header, so no `[FromHeader]` is needed, `[FromHeader("Idempotency-Key")]` is redundant, any other binding is BPP011, and a quoted Structured Field String key `"abc"` is the same key as `abc` bare; the key brings the `db-concurrency-conflict` rerun that replays a concurrent duplicate, so no `[RetryOn]` is needed) gets a repeat of its key answered from a record committed with the first request's save: the result is replayed with links regenerated and `Idempotent-Replayed: true`, a changed request is a 422, and a key of only whitespace or over 255 characters a 400. **The key is optional by default:** a request without one runs as it would without the store, so older clients keep working; force it per operation with `[IdempotencyKey(Required = true)]` or per app with `RequireIdempotencyKeys()` in `AddBlueprintApi` (a missing key is then a 400, and the OpenAPI header `required`), and only results below 400 are recorded. Scoped to operation, caller and tenant (BPP010 refuses `[AllowAnonymous]`; BPP009, BPP011, BPP012 the other unsafe uses). **The host does not start without an `IIdempotencyStore`:** `AddMartenIdempotencyStore()` (plus `StoreOptions.AddBlueprintIdempotencyRecords()` for an app that builds its own), or `AddInMemoryIdempotencyStore()` in tests; an `[Expose]` gateway forwards the key and needs none, and a hand-written forward marks its key `[IdempotencyKey(Forwarded = true)]` to need none either; both still document the header as required and the 400 and 422 in OpenAPI. **Resource events replay too, from the record only** (`ResourceEventResult<T>`, `KeyOnlyResourceEventResult`): the record holds the event id, change type, resource id, metadata and the data the handler gave, **never `SecureData`**, and a replay never loads the resource again (the 201's `Location` and links regenerated). **A legacy event is BPP012** (`ResourceEvent`/`ResourceEvent<T>`/`ResourceCreated<T>`/`ResourceUpdated<T>`/`ResourceDeleted<T>`): it is never recorded, so the key would be ignored — return `ResourceEventResult<T>` with its data. BPP012 also refuses a non-generic `ResourceEvent`/`ResourceEventResult`. A replay does not repeat the outbox, audit, background tasks or expansion. 24h retention (`RetainForHours`, `IdempotencyOptions.Retention`), cleaned by `ExpiredIdempotencyRecordCleanupOptions` on the default database only. **Opt a whole app in with no key property:** `AddBlueprintApi(b => b.UseIdempotencyKeys())` (that registration only) gives every eligible command (an `ICommand<T>` a declared key would be accepted on, with none of its own, not a gateway or forward, and no `IFormFile` property) the same behaviour, the key read from `ApiOperationContext.IdempotencyKey` (an `IdempotencyKey?`) or the `Idempotency-Key` header, through the same check; an ineligible command (e.g. a legacy `ResourceEvent<T>`, or a non-generic `ICommand`) is skipped, not refused, and a Rebus-delivered (anonymous) command never takes it; the concurrency rerun applies only to a request that sent a key; `RequireIdempotencyKeys()` forces it; OpenAPI documents the header, 400 and 422 for covered commands; and `ForwardAsync(context, …)` (every `[Expose]` gateway) sends the caller's key on, derived per forward (a key the inner key property carries too, #253) and never for a caller with no identity; a client registered with `.ForwardIdempotencyKey()` does the same on its typed calls (#251). Full detail: `docs/integration-packages.md#idempotency-keys`; reasoning: `docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md`.
- **Begin before the handler:** On the same rule, the pipeline calls `IUnitOfWork.BeginAsync(operation, descriptor, ct)` after authorisation and validation and before the handler and the Rebus scope. A refused or invalid request begins nothing. The default implementation does nothing; a unit of work over a relational session (NHibernate, an EF Core explicit transaction) opens its transaction here so writes issued before the save commit with it. Nothing calls a rollback: disposing the scope's session rolls back an uncommitted transaction.

### Implementation pattern

```csharp
// In startup — EF Core example
blueprint.AddUnitOfWork<EfCoreUnitOfWork>();

// IUnitOfWork implementation
public sealed class EfCoreUnitOfWork(AppDbContext db) : IUnitOfWork
{
    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
```

Pipeline order: Authorisation → Validation → UoW Begin → Rebus scope → Handler → UoW Save (900) → Outbox Commit (920) → commit mark (`MarkCommitted`, 950) → resource-event audit (960) → Background Task Flush (1000) → Resource Expansion (1010) → Rebus completion; the audit sink is called last, by the completion observer `AddBlueprintApi` registers (applying when an `IAuditSink` is registered) once the pipeline has returned, with the result the commit mark recorded, so an execution that reached its commit point is audited even when the flush, an expansion or the Rebus completion then fails. Every pipeline has the mark, so a query or a `[DoNotSaveChanges]` operation, which saves nothing, is marked and audited too. This ensures committed state is audited and tasks reference committed data.

## Result contract

- The first public semantic-union surface is `Results<T1, T2>` in `Blueprint.Model`.
- Plain non-null handler returns currently normalize to typed `Blueprint.Runtime.Exec.OkResult<T>`, and `void`/`Task` handlers normalize to the current no-result runtime shape.
- Explicit `Blueprint.OperationResult` returns pass through unchanged; matching `OkResult<T>` handlers remain compatible with plain declared contracts like `IQuery<T>` when the payload type matches, and `Results<T1, T2>` handlers must resolve to one of the declared member result types.
- Declared semantic result contracts now also surface descriptor feature data through `OperationResultOutcomesFeatureData`, which flattens `Results<T1, T2>` into ordered `OperationResultOutcome` entries for runtime consumers that inspect `Configure()`.
- Invalid `Results<T1, T2>` contracts now also fail descriptor generation with `BP111` before `OperationResultOutcomesFeatureData` can drift away from the declared semantic member set; plain CLR payload members and nested unions are rejected rather than projected as descriptor outcomes.
- `MapBlueprintApi(...)` now starts the runtime migration away from self-executing results by translating `OkResult<T>`, `CreatedResult<T>`, `AcceptedResult<T>`, `NotFoundResult<T>`, `ConflictResult<T>`, host-neutral `NoResultOperationResult`, and the first host-owned no-content result `Blueprint.Runtime.Http.HttpNoContentResult` through `Blueprint.Runtime.Http.HttpOperationResultExecutor`; unsupported legacy results still fall back to direct `OperationResult.ExecuteAsync(...)` for now.
- Treat `NoResultOperationResult` as the default semantic success shape that currently maps to empty HTTP `200 OK`, and use `Blueprint.Runtime.Http.HttpNoContentResult` when the consumer contract intentionally needs an explicit HTTP `204 No Content` response instead of folding that transport choice back into the core result taxonomy.
- Use `Blueprint.Runtime.Exec.CreatedResult<T>` when the consumer contract should communicate "resource created" semantics with a response body; the current HTTP host maps it to JSON `201 Created`, so it stays distinct from both `OkResult<T>` (`200`) and the empty-body `KeyOnlyResourceEventResult` path.
- Use `Blueprint.Runtime.Exec.ResourceEventResult<T>` when the consumer contract needs a body-bearing resource-event shape with stable `eventId` and `resourceId` identity plus a payload; the HTTP host maps the status code based on the event's `ChangeType`: `Created` → `201 Created`, `Updated` → `200 OK`, `Deleted` → `204 No Content`. The response body is a JSON envelope with top-level `eventId`, `resourceId`, and `content`. For `Created` events, a `Location` header is set from the resource's self-link URL when available.
- When a `ResourceEventResult<T>` payload should participate in same-status descriptor/OpenAPI discrimination, declare `[ResourceEvent("...")]` on the payload type `T`; the generator now projects that compile-time event identity through `OperationResourceEventMetadataFeatureData` instead of guessing from runtime constructor calls.
- When every member of a same-status HTTP union is a body-bearing `ResourceEventResult<T>` whose payload exposes `[ResourceEvent("...")]`, the generated OpenAPI document now emits an `eventId`-discriminated `oneOf` envelope for that `201` response family rather than rejecting the union as ambiguous.
- Use `Blueprint.Runtime.Exec.AcceptedResult<T>` when the consumer contract should communicate "accepted but not yet completed" semantics with a response body; the current HTTP host maps it to JSON `202 Accepted`, so it stays distinct from both immediate `OkResult<T>` success (`200`) and created-resource responses (`201`). A typed client, an `[Expose]` gateway and `BlueprintClientStub` read one back from its content, and `Unwrap<T>()` gives its content, the result itself, or a `Results<T1, T2>` holding it.
- Use `Blueprint.Runtime.Exec.NotFoundResult<T>` when the consumer contract should communicate a missing-resource outcome with a response body; the current HTTP host maps it to JSON `404 Not Found`, so it stays distinct from success-shaped responses and from state/conflict results. See `GetTemplateQuery` in the reference app for a working `Results<OkResult<T>, NotFoundResult<T>>` example that maps to 200/404 via the generated pipeline.
- Use `Blueprint.Runtime.Exec.ConflictResult<T>` when the consumer contract should communicate a domain or state conflict with a response body; the current HTTP host maps it to JSON `409 Conflict`, so it stays distinct from success-shaped responses and can participate in declared `Results<T1, T2>` contracts without collapsing into the `200`/`201`/`202` paths. See `PublishTemplateCommand` in the reference app for a working `Results<ResourceEventResult<T>, ConflictResult<T>>` example where re-publishing returns 409.
- Treat `Blueprint.Runtime.Exec.ValidationFailedResult` as the canonical semantic validation-failure name when generated validation or consumer contracts need to talk about known input-contract failures; the older `Blueprint.Middleware.ValidationFailedOperationResult` name now exists only as a compatibility alias.
- `ValidationFailedResult` is now on the supported HTTP side of the current host boundary too: host-exposed operations may declare it, and the current HTTP host translates descriptor-advertised validation-failure families to `422 Unprocessable Entity` problem responses.
- Do not declare `Blueprint.Runtime.Exec.UnhandledExceptionResult` or `Blueprint.UnhandledExceptionOperationResult` in consumer result contracts; those names identify the generated pipeline's internal fallback shell, and `BP111` keeps them out of public semantic outcome contracts until later error-model work defines explicit translation for that boundary.
- Use `Blueprint.Runtime.Exec.KeyOnlyResourceEventResult` for the host-neutral key-only resource-event semantic shape when the result carries event/resource identity but intentionally returns no HTTP body; the HTTP host maps the status code based on the event's `ChangeType`: `Created` → `201 Created`, `Updated` → `200 OK`, `Deleted` → `204 No Content`.
- Keep `ResourceEventResult<T>` and `KeyOnlyResourceEventResult` distinct: the former is the future-friendly body-bearing event path for same-status discrimination work, while the latter stays the empty-body event path and does not qualify for that discriminator carve-out.
- A resource event carries the data its handler gave it: `.New(resource)` on a `For<T>()` definition, the mapper overload `For<TResource, TDomain>(Func<TDomain, TResource>)`, or a `ResourceEventResult<T>`. There are no self queries and no nested execution (4.0), and Blueprint no longer loads an event's data after the save. A loader the handler calls runs before the pipeline's save, so map the entity the handler holds rather than reloading what it has just added. A handler that needs another operation's work calls the code behind it. `ExecuteWithNewScopeAsync` is not a like-for-like replacement: it runs in its own scope as no caller (no user, no `HttpContext`), so an operation that needs a user is refused, and it commits by itself. See `docs/adr/2026-12-15-resource-events-carry-their-own-data.md`.
- A deleted event with no data takes its href from the URL generated on the GET query that holds the resource's self link, with every route property filled in:

  ```csharp
  return ResourceDeleted<TenantUserApiResource>.ForHref(
      PortalGetTenantUserQuery.Http.BuildUrl(new PortalGetTenantUserQuery { Id = this.Id, UserTenantId = this.UserTenantId }));
  // or, on a deleted definition made from For<T>(): CampaignEvents.Deleted.New(GetCampaignQuery.Http.BuildUrl(new GetCampaignQuery { Id = this.Id }))
  ```

  `http://` and `https://` URLs are kept; any other is joined to the request's base URI. `null` (`BuildUrl` returns it when a placeholder cannot be filled) gives no href and logs a warning. When the query uses the name `Http` itself no `BuildUrl` is generated: pass `IApiLinkGenerator.CreateUrl(query)`. Setting `Href` directly has no effect, as Blueprint overwrites it. It works on a command's event only, not one a query returns, and `New(null)` on a plain definition does not compile.
- Host-exposed operations now also fail build-time validation with `BP108` when the declared semantic result contract includes a shape that the current enabled HTTP executor path does not translate.
- Internal unhandled-fallback results remain on that unsupported side of the current host boundary, even though the HTTP host can translate descriptor-advertised fallback failures at runtime.
- Host-exposed `Results<T1, T2>` contracts now also fail build-time validation with `BP109` when multiple supported semantic result members would still collapse to the same current HTTP response shape, such as multiple `OkResult<T>` members that all translate to `200` JSON responses.
- Host-exposed `Results<T1, T2>` contracts now also fail build-time validation with `BP110` when supported members still share the same HTTP status code without explicit host/client discrimination metadata, such as `OkResult<T>` plus `NoResultOperationResult` both mapping to `200 OK`.
- Host-exposed `Results<T1, T2>` contracts now also fail build-time validation with `BP112` when they try to mix host-neutral `NoResultOperationResult` with host-owned no-content/status-only result families such as `Blueprint.Runtime.Http.HttpNoContentResult`; that semantic split is deliberate, so use one shape or the other instead of combining them.
- Use `Blueprint.Runtime.Exec.PlainTextResult` when the consumer contract should return a plain `text/plain; charset=utf-8` response body (e.g. health checks, status endpoints); the HTTP host maps it to `200 OK` with no JSON wrapping.
- Use `Blueprint.Runtime.Http.RedirectResult` when the consumer contract should redirect the client; set `Url` (required) and optionally `StatusCode` (defaults to `302 Found`). The HTTP host sets the `Location` header and returns the configured status code with no response body.
- Use `Blueprint.Runtime.Exec.FileStreamResult` when the consumer contract should stream a binary file download; set `Stream`, `ContentType`, and optionally `FileName`. When `FileName` is set, the HTTP host adds a `Content-Disposition: attachment` header. The HTTP host maps it to `200 OK` and copies the stream to the response body.
- Use `Blueprint.Runtime.Exec.ApiException` (or subclasses `NotFoundException`, `ConflictException`, `BadRequestException`, `ForbiddenException`) as an escape hatch when structured results are impractical. `ApiException.HttpStatus` controls the HTTP status code; the HTTP host translates it to a ProblemDetails response.
- Nullable plain-value handler returns are a build-time error, and broader host translation remains follow-on work.

## Service registration (DX)

Blueprint provides `ServiceCollectionExtensions` for discoverable fluent registration:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddAuditSink<MyAuditSink>();
    blueprint.AddResourceEventAuditSink<MyResourceEventAuditSink>();
    blueprint.AddResourceAuthorizationProvider<MyAuthProvider>();
    blueprint.AddBackgroundTaskScheduler<MyTaskScheduler>();
    blueprint.AddUnitOfWork<MyUnitOfWork>();
    blueprint.AddHttpResultExecutor<MyCustomExecutor>();
    blueprint.ConfigureHttp(options => options.PublicHost = "https://api.example.com");
    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info => { info.Title = "My API"; info.Version = "1.0.0"; });
});

// Then, where endpoints are mapped:
endpoints.MapBlueprintApi<MyApp, MyAppExecutor>();
```

- `AddBlueprintApi<TApp, TExec>()` registers the app and executor singletons
- `UseBasePath` and the `ConfigureOpenApi` methods declare where the API is mapped and how it is described; `MapBlueprintApi<TApp, TExec>()` reads them, and so does `BlueprintEmitOpenApi`, which writes the same document to `Spec/openapi.json` at build time (`docs/openapi-migration.md`). Passing a base path to `MapBlueprintApi` as well throws once anything is declared
- `BlueprintServiceBuilder` exposes typed methods for all Blueprint infrastructure contracts
- Scoped services (UoW, task scheduler) are registered scoped; singletons (audit, auth) as singletons
- `AddOperationCompletionObserver<T>()` registers an `IOperationCompletionObserver` (singleton; several may be). `AppliesTo(descriptor)` is asked once per operation; those that apply are told, in registration order, of every outcome — success, or a failure as the `UnhandledExceptionResult`/`ValidationFailedResult` the shell translated — through `OnCompletedAsync(OperationCompletion)`: `Context`, `Result`, `CommittedResult`/`IsCommitted` (the handler's result as the pipeline marked it on reaching its commit point, after its save and outbox commit where it has them, set even when a later step failed `Result`; every generated pipeline marks it, so a query or a `[DoNotSaveChanges]` operation, which saves nothing, is marked too; null for a failure before the commit point, a replay or a hand-written pipeline), `StartedAt` (host `TimeProvider`), `Elapsed` (monotonic), `EndedAt`, `HttpStatusCode` (null outside an HTTP request). It runs before the result reaches the host, so keep it fast. An observer that throws is recorded as a `blueprint.observer.failed` activity event and never changes the result
- `AddResourceEventAuditRepository<T>()` registers legacy's `IResourceEventAuditRepository` (scoped). The generated pipeline hands it every legacy `ResourceEvent` a command without `[DoNotAudit]` raises (a query's is passed on untouched, as legacy did), at the commit, after the outbox commit and before the flush and expansion (stamped, with its href, before the command's pipeline expands it: data the handler gave the event arrives unexpanded, unlike legacy), beside any resource-event audit sink and best-effort (a repository that throws or cannot be constructed is logged at Error by the operation's pipeline logger; the operation still succeeds)
- `ConfigureHttp` binds `BlueprintHttpOptions` for link generation base URI and error detail exposure
- `AddHttpResultWriter<T>()` registers the app's one `IHttpResultWriter` (singleton). It is offered every result an HTTP request ends with — `OkResult`, 422, 401, 403, not-found, binding failure, `UnhandledExceptionResult` (the original exception, including one that escaped the pipeline or a write) — before Blueprint writes anything; it returns `true` once it has written the whole response, or `false` to leave Blueprint's default write unchanged. Prefer it to subclassing `HttpOperationResultExecutor`, whose writes are not overridable. `HttpOperationResultExecutor.GetValidationErrors` gives a 422's `errors` keyed as Blueprint keys them

## HTTP clients contract (Blueprint.HttpClient)

Call another Blueprint service through a generated typed client, not a runtime-discovered one. Full detail: `docs/integration-packages.md` (Typed Clients) and `docs/consumer-migration-guide.md` (Migrating legacy service clients to Blueprint clients).

- **Declare it in the contract assembly:** a `partial`, top-level, non-generic class marked `[BlueprintClient]` with one `[BlueprintClientInclude(typeof(Op))]` per operation. The generator emits `I{Class}` and the implementation. An operation from a referenced assembly works if that assembly was built with Blueprint's generator.
- **Exact generated signature:** `Task<R> {Name}Async(Op operation, CallOptions? options = null, CancellationToken cancellationToken = default)`, where `{Name}` is the operation name minus one trailing `Command`/`Query`, and `R` is the declared result as written.
- **Header and cookie properties are sent for you:** every client (typed, `BlueprintHttpClient<TApp>`, a forward) sends an operation's `[FromHeader("X")]` property as header `X` and its `[FromCookie("c")]` property in the one `Cookie` header, written invariantly as the host parses it; null or empty is not sent. A header or cookie a `ModifyRequest`/`OnConfigure` hook or request modifier already set is kept, so never `Headers.Add` one just to send the property (e.g. `Idempotency-Key`): delete that hook. Such properties also stay in a non-GET's JSON body, which the host ignores. An operation from a contract built before this sends none of them.
- **Credentials:** `client.WithCredential(new BearerTokenCredential(jwt))` returns a new client; the original is unchanged. Implement `IUpstreamCredential` for other schemes; it sees the request only.
- **Extension points:** public methods are copied onto the interface; readonly fields become constructor parameters; `partial void OnConfigure(Op, ref CallOptions?)` per operation; `protected WithRequestModifier(...)`.
- **Register:** `services.AddBlueprintClient<IX, X>((sp, client) => client.BaseAddress = ...)` returns `IHttpClientBuilder`, so chain retry and other handlers on it. `X` must be a generated client (`IBlueprintClient<X>`). There is no `contractsAssembly` argument and no `RuntimeScanBlueprintApp`; both are removed.
- **Register for the caller (gateways):** `services.AddCallerBlueprintClient<IX, X>((sp, client) => client.BaseAddress = ...)` is the same registration, but each resolve of `IX` already carries the caller's `Authorization` header as a per-call `CallerAuthorizationCredential`, read once at resolve. Never copy the caller's token onto the named client's default headers. No caller (or no `Authorization` header) adds no credential, leaving any header the app configured as it is; a test double registered for `IX` beforehand stands. `User-Agent` is not forwarded: set it in the callback if the app wants it.
- **Removed:** the non-generic `CallAsync`/`SendVoidAsync` and `From<TApp>`. The operation-typed extension methods on `BlueprintHttpClient<TApp>` are opt-in: they exist only for an app carrying `[BlueprintHttpClientExtensions]`.
- **Diagnostics:** a bad client or include is a `BPCL001`-`BPCL009` build diagnostic (see `docs/diagnostic-reference.md`); fix the declaration rather than working around it at runtime.

### Forwarding from a gateway

A gateway handler that sends an inner operation on unchanged calls `ForwardAsync<TInner, TResult>` on `BlueprintHttpClient`. Full detail: `docs/integration-packages.md` (Forwarding, and Credentials and error translation).

- **Pass the operation's context:** `ForwardAsync<TInner, TResult>(context, new TInner { ... }, cancellationToken: ct)`, taking `ApiOperationContext context` as a handler parameter. Only this overload applies the gateway operation's credential and error-translation policy. The context-free `ForwardAsync<TInner, TResult>(inner, ...)` applies neither: it adds no per-call credential (only what the `HttpClient` itself is configured to send) and lets every upstream problem through unchanged. The handler generated for an `[Expose<TInner>]` operation passes its context, so it applies both, exactly as a hand-written forward does.
- **Strategies read from the inner operation:** an `IUpstreamCredentialStrategy` is given the context, the inner operation being forwarded and the attribute. Read an argument such as a tenant id property from `inner`, never the gateway operation: a property a gateway binding sets exists only on the inner one.
- **Checked at build time:** a second credential attribute (BPGW015), a credential type that is not an `IUpstreamCredentialStrategy` (BPGW016) and a `[TranslateError]` naming no static `ApiExceptionFactory` with a getter (BPGW017) fail the build rather than the first forward.
- **Default credential:** the caller's own `Authorization` header, captured per call (`CallerAuthorizationCredential`). Nothing is set on the shared `HttpClient`.
- **`[UpstreamCredential<TStrategy>]`** on the gateway operation replaces it. `TStrategy` implements `IUpstreamCredentialStrategy` and must be registered in the gateway's services (`services.AddSingleton<TStrategy>()`); an unregistered one fails the forward before anything is sent. Declare the operation in the gateway assembly, since the attribute names the gateway's strategy type.
- **A service-identity credential bypasses the upstream's check of the caller.** Give such an operation its own `[Resource(noun, verb)]` and register an `IResourceAuthorizationProvider` in the gateway, so the gateway refuses a caller without permission before it forwards.
- **`[TranslateError(fromType, nameof(Factory))]`** on the gateway operation or its `BlueprintApp` answers an upstream problem whose `type` is `fromType` as the attributed class's static `ApiExceptionFactory` member. The operation's mapping wins over the app's; untranslated problems escape unchanged.
- **Forward every field the inner operation replaces.** A forward sends a fresh `TInner`, so a property the handler leaves unset is sent as its default.
- **An `[Expose<TInner>]` operation's `OnMap(TInner inner, …)` / `OnMapAsync`** runs on the inner operation after its bindings and before the send. It may be an instance or a `static` method; make one that reads nothing of the gateway operation `static` rather than suppressing CA1822. To fill a property the inner operation requires, `[Hide]` it and assign `inner.X` unconditionally in the hook's own body (not under an `if`, a loop, a `try` or a lambda, nor after an early `return` or `goto`): no placeholder `[Bind(…, Value = …)]`. BPGW035 fails the build when the hook does not assign it, and the forward throws rather than send it null where null cannot be meant. A gateway declaration of another type than the inner property of its name, such as `ApiId TenantId` beside an inner `string TenantId`, is never copied and is the gateway's own: `[Hide]` the inner property and convert in the hook (`inner.TenantId = this.TenantId.Value`), which BPGW021 allows for that case only. Full detail: `docs/integration-packages.md` (Binding inner properties).
- **Pick the mode by shape.** `[Expose<TInner>]` republishes the inner operation's shape unchanged, its HTTP method included: leave `[HttpDelete]` and the like off an exposed operation unless it publishes a different method (#190). `[ForwardsTo<TInner>]` (declared mode) is for a public API or a shape of its own: the class writes out each property callers may set, and the generated handler copies them onto a fresh `TInner`. Neither inherits the inner operation (`class X : Inner.X` gets no generated forward); migrate one by the recipe in `docs/consumer-migration-guide.md` (Migrating a gateway operation that inherits an inner operation).
- **Declared-mode pairing:** a declared property forwards to the inner property of its name, or of the name `[ForwardAs(nameof(TInner.Y))]` gives, and must have its type (BPGW022). A rename naming no settable inner property is BPGW023, two properties or a property and a binding supplying one inner property is BPGW024, and `[ForwardAs]` without `[ForwardsTo<TInner>]` is BPGW027. A declared property with no inner counterpart is not forwarded, so it can carry input for `OnMap`. Identity properties such as `TenantId` come from `[Bind]`/`[GatewayBind]`, not declarations.
- **Test a forward with `services.StubBlueprintClient<TClient>()`** (package `Blueprint.Testing.HttpClient`), which answers and records the client's requests by inner operation type; substituting the client's interface intercepts nothing. `Received<TInner>()` and `Requests[i].Operation` show the inner operation with its `[IdempotencyKey]` property holding the key the upstream received in `Idempotency-Key`: a forward, or a `.ForwardIdempotencyKey()` client, sends the caller's key derived, so asserting the raw key fails. Full detail: `docs/integration-packages.md` (Stubbing a Blueprint client).
- **Supply every required inner property:** a `required` member nobody sets is BPGW019, one marked `[Required]` is BPGW025, or the BPGW026 warning when only the map hook could set it.
- **Inherited rules and docs:** a declared property with no validation attribute of its own is validated by the inner property's, and one with no XML docs of its own (or only `<inheritdoc cref="…"/>`) is documented by the inner property's. Rules naming another property (`[Compare]`, `[RequiredIf]`) and rules generated validation cannot apply are not inherited; the inner operation still applies them on receipt. The OpenAPI schema's constraints (`maxLength` and the like) still come from the gateway property's own attributes, so declare a rule there when the published schema must show it.

### MCP tools (`Blueprint.Mcp`)

To serve an app's operations as MCP tools, reference `Blueprint.Mcp`, call `services.AddBlueprintMcp()`, and map
`endpoints.MapBlueprintMcp<MyApp>("mcp")` **after** `MapBlueprintApi` for the same app (the tools are made from its input
schemas). Each tool is named by its operation's OpenAPI `operationId`, and a call runs through the operation's own HTTP
endpoint, signed in from the MCP request's `Authorization` header by the host's default scheme, so authentication, authorisation and validation are those of HTTP. The result's
text is the HTTP response body, `_meta.httpStatus` its status, and a 4xx or 5xx is a tool error. Detail and limits:
`docs/integration-packages.md#blueprintmcp`.

## ASP.NET Core infrastructure (consumer responsibility)

Blueprint intentionally delegates standard ASP.NET Core concerns to the consumer rather than wrapping them:

| Concern | Consumer action | Blueprint interaction |
| --- | --- | --- |
| **Authentication** | `services.AddAuthentication("Bearer").AddJwtBearer(...)` + `app.UseAuthentication()` | Blueprint's `[MustBeAuthenticated]` / `[Resource]` pipeline checks read `HttpContext.User`; the user must be populated by ASP.NET Core auth middleware before endpoint execution |
| **Authorization** | `services.AddAuthorization()` + `app.UseAuthorization()` | Blueprint enforces its own scope-pair authorization via `IResourceAuthorizationProvider`; ASP.NET Core authorization is optional but place the middleware before routing if used |
| **CORS** | `services.AddCors()` + `app.UseCors()` | None — Blueprint endpoints are just route endpoints |
| **Health checks** | `app.MapHealthChecks("/health")` | None — add alongside `MapBlueprintApi` |
| **Rate limiting** | `services.AddRateLimiter()` + `app.UseRateLimiter()` | None — standard middleware order applies |
| **Request size limits** | Kestrel `MaxRequestBodySize` or `[RequestSizeLimit]` | None |
| **OpenTelemetry** | `services.AddOpenTelemetry().WithTracing(b => b.AddSource("Blueprint"))` | Blueprint emits all spans on `BlueprintActivitySource.ActivitySourceName` |
| **JSON naming policy** | `[JsonSourceGenerationOptions(PropertyNamingPolicy = ...)]` on your `JsonSerializerContext` | The app-owned serializer context controls all serialization behavior |

### OpenTelemetry integration example

```csharp
services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(Blueprint.Diagnostics.BlueprintActivitySource.ActivitySourceName)
        .AddAspNetCoreInstrumentation());
```

Blueprint emits:
- A span per operation execution (named by operation type)
- `blueprint.audit.started/succeeded/failed` events with `blueprint.operation.type` tags
- Exception events following OTel `exception.*` semantic conventions
- `blueprint.operation.validated`, `blueprint.operation.authorized` status events

## Working loop

1. Start from the consumer contract: operation -> app root -> host wiring.
2. Check build diagnostics before editing runtime code.
3. Compare against the sample consumer story when available (`Blueprint.SourceGenerator.Sample` and `.Sample.Contract` in the Blueprint repo).
4. For migrations, work in dependency order: bootstrap and discovery, pipeline and result handling, auth and validation, resource and link behavior, OpenAPI and inspection, then consumer-specific integrations.

## Legacy Blueprint migration guide

### Migration tooling

Run the Blueprint codemod tool against your solution for a machine-readable migration report:

```bash
dotnet run --project src/Blueprint.Codemod -- --solution path/to/YourSolution.sln --output migration-report/
```

This produces:
- `codemod-report.json` — machine-readable findings classified into auto-fixable, configuration-required, consumer-extension rewrite, and manual-design-review buckets
- `codemod-report.md` — human-readable summary

### Migration diagnostics

The `Blueprint.Migration.Analyzers` package flags legacy patterns at build time:

| Diagnostic | What it flags | Action |
| --- | --- | --- |
| BPMIG001 | Redundant `AddOpenApi()` (parameterless) | Auto-fix: safe removal |
| BPMIG002 | Redundant `AddHateoasLinks()` (parameterless) | Auto-fix: safe removal (links are on by default). An app that never called it generated no links: add `DisableHateoasLinks()` by hand — no diagnostic sees an absent call |
| BPMIG003 | Redundant `AddAuthorisation()` (parameterless) | Auto-fix: safe removal |
| BPMIG100 | Configured `AddOpenApi(Action<OpenApiOptions>)` | Config-required: migrate to `ConfigureOpenApi(...)` in `AddBlueprintApi` |
| BPMIG101 | Configured `AddAuthentication(...)` | Config-required: migrate to ASP.NET Core auth middleware |
| BPMIG200 | Legacy `[FromResource(...)]` attribute | Consumer rewrite: implement `IResourceAuthorizationProvider` |
| BPMIG201 | Legacy `{Auth:...}` placeholder in URL template | Consumer rewrite: implement template expansion in auth provider |

### Key migration patterns

| Legacy pattern | New pattern |
| --- | --- |
| `BlueprintApiBuilder.AddOpenApi()` | Built-in — remove call |
| `BlueprintApiBuilder.AddHateoasLinks()` | Built-in — remove call |
| No `AddHateoasLinks()` call (the app wrote `"$links":{}`) | `AddBlueprintApi<TApp, TExec>(b => b.DisableHateoasLinks())` |
| `BlueprintApiBuilder.AddAuthorisation()` | Built-in — remove call |
| `AddOpenApi(opts => ...)` | `AddBlueprintApi<TApp, TExec>(b => b.ConfigureOpenApi(info => ...))` |
| `AddAuthentication(...)` | ASP.NET Core `UseAuthentication()` middleware |
| `ScopeApiAuthoriser` | `IResourceAuthorizationProvider` implementation |
| `[FromResource(...)]` | `[Resource("noun", "verb")]` / `[FromResource(typeof(X))]` |
| `ValidationException` throw | Generated `ValidationFailedResult` (automatic) |
| `SaveMartenChangesMiddleware` | `IUnitOfWork` implementation via `AddUnitOfWork<T>()` |
| `RebusHandleMessageScanner` | Consumer companion generator (see companion generator section) |
| `GetOpenApiQuery` operation | Built-in `/.blueprint/openapi.json` endpoint |

### Consumer-space companion packages needed

These integrations are consumer-owned by design and require companion generator packages:

1. **Persistence (Marten/EF Core)** — Implement `Blueprint.Persistence.IUnitOfWork` and register via `AddUnitOfWork<T>()`. For outbox patterns, coordinate in the `IUnitOfWork.SaveChangesAsync` implementation.
2. **Messaging (Rebus)** — Build a companion descriptor generator that derives from `OperationDescriptorSourceGenerator` to discover `IHandleMessages<T>` operations and expose them to a messaging host.
3. **Task scheduling (Hangfire)** — Implement `Blueprint.Tasks.IBackgroundTaskScheduler` and register via `AddBackgroundTaskScheduler<T>()`.

## Common mistakes

- Treating Blueprint as runtime-discovery-first
- Hand-registering operations instead of relying on generated registration
- Forgetting `partial`, `[BlueprintAppScan]`, or analyzer wiring
- Forgetting to declare `[BlueprintAppSerializerContext(...)]` for an app that maps Blueprint through `MapBlueprintApi<...>()` and has body-bearing HTTP response contracts; the current build-time repair path is to add the declaration so `BP007` can stop failing before `BP006` starts checking completeness
- Forgetting to keep `[BlueprintAppSerializerContext(...)]` aligned with the app-owned `JsonSerializerContext`; the current build-time repair path is to add the missing `JsonSerializable(typeof(...))` coverage required by `BP006`
- Leaving an `object`-typed member (or `Dictionary<string, object>`, an interface, an abstract base) reachable from a response body; `BP012` fails the build because a value of a type the context does not register would fail the response at runtime. Repair: `[BlueprintRuntimeTypes(typeof(...))]` on the member listing what it holds (each must be `[JsonSerializable]`, else `BP013`), a `[JsonConverter]` on the member, or, app-wide and at the cost of trimming/AOT, `[BlueprintAppSerializerContext(..., AllowRuntimeTypeFallback = true)]`, which writes unregistered types with reflection and logs each once. `ProblemDetails.Extensions` needs none of these: its values are always written with fallback metadata
- Expecting runtime fallbacks to repair a missing compile-time contract
- Ignoring generator diagnostics or generated output diffs

## Error handling patterns

### Discriminated union results (preferred)

Handlers should declare error outcomes in their return type for compile-time safety and OpenAPI projection:

```csharp
public Results<OkResult<Item>, NotFoundResult<Item>> Handle(GetItemQuery query)
{
    var item = db.Find(query.Id);
    return item is null
        ? new NotFoundResult<Item>(new Item { Id = query.Id })
        : new OkResult<Item>(item);
}
```

Available result types: `OkResult<T>`, `CreatedResult<T>`, `AcceptedResult<T>`, `NotFoundResult<T>`, `ConflictResult<T>`, `HttpNoContentResult`, `NoResultOperationResult`, `PlainTextResult`, `RedirectResult`, `FileStreamResult`.

### Typed exceptions (escape hatch)

For cases where structured results are impractical (deeply nested code, cross-cutting concerns), throw typed exceptions:

```csharp
throw new NotFoundException("Template 123 not found");   // → HTTP 404
throw new ConflictException("Version conflict");          // → HTTP 409
throw new BadRequestException("Invalid date range");      // → HTTP 400
throw new ForbiddenException("Insufficient permissions"); // → HTTP 403
throw new ApiException("Custom error", 422);              // → HTTP 422
```

- Exceptions with `HttpStatus < 500` are logged at `Information` level (non-fatal)
- Exceptions with `HttpStatus >= 500` are logged at `Error` level with OTel ERROR status
- In development (`ExposeExceptionDetailsInErrorResponses = true`), all exceptions expose message and stack trace
- In production, 5xx errors return a generic message; 4xx errors expose the exception message

### ExposeExceptionDetailsInErrorResponses

Configure in startup for environment-appropriate behavior:

```csharp
blueprint.ConfigureHttp(http =>
{
    http.ExposeExceptionDetailsInErrorResponses = env.IsDevelopment();
});
```

This is the canonical consumer-installable Blueprint skill. If Blueprint changes the consumer contract, update this skill in the same change as the code and docs.
