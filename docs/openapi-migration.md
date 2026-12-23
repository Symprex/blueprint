# OpenAPI Migration Guide

This document covers how Blueprint source-gen renders OpenAPI documents, differences from the legacy Blueprint OpenAPI output, and how to ensure TypeScript client generation produces equivalent output after migration.

---

## OpenAPI Document Location

| Stack | Endpoint |
|---|---|
| Legacy Blueprint | `/api/openapi.json` or configured path |
| Blueprint Source-Gen | `/{basePath}/.blueprint/openapi.json`, and legacy's `/{basePath}/openapi` (the same document, or a Scalar page for a browser) |

The new Blueprint pre-renders the OpenAPI document at startup and serves it as a static response, making it faster than runtime-generated documents. A process that builds many hosts, such as a test suite that builds one per test, can set `BlueprintHttpOptions.RenderOpenApiDocumentOnFirstRequest` to render it on the first request (or first read of `PreRenderedOpenApiDocumentHolder.Document`, which writing it at build time makes) instead; a document that cannot be rendered then fails that request rather than the startup.

---

## Writing `Spec/openapi.json` at build time

Set `BlueprintEmitOpenApi` on the app's project and every build writes its document:

```xml
<PropertyGroup>
  <BlueprintEmitOpenApi>true</BlueprintEmitOpenApi>
  <!-- Optional. The default is Spec/openapi.json, relative to the project. -->
  <BlueprintOpenApiPath>Spec/openapi.json</BlueprintOpenApiPath>
</PropertyGroup>
```

Or for one build only:

```powershell
dotnet build src/MyApi -p:BlueprintEmitOpenApi=true
```

The target comes with the `Blueprint.Runtime` package (its `buildTransitive` folder), so an app that references the
package directly or through another package has it. Only app projects act on the property; libraries and test
projects ignore it, so it can be passed to a whole solution's build, which writes each app's own `Spec/openapi.json`. A project that references `Blueprint.Runtime` as a project imports
`src/Blueprint.Runtime/buildTransitive/Blueprint.Runtime.targets` itself, as the sample gateway does.

An app with `TargetFrameworks` writes its document from one framework's build: the first it lists, or the one
`BlueprintOpenApiTargetFramework` names. Framework builds may run in parallel, so letting each write the one file would
race. A build of another framework alone (`dotnet build -f net8.0`) builds that framework too, so the document is still
written. Naming a framework the app does not target fails the build.

The document is written from what `AddBlueprintApi` declares, so declare where the API is mapped and how it is described
there, and call `MapBlueprintApi` without arguments:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.UseBasePath("api/");
    blueprint.ConfigureOpenApi(info => { info.Title = "My API"; info.Version = "1.0.0"; });
    blueprint.ConfigureOpenApiOperations(operations => { /* processors */ });
});

// In Configure, or after builder.Build():
endpoints.MapBlueprintApi<MyApp, MyAppExecutor>();
```

`ConfigureOpenApiSchemas` takes the schema processors. `MapBlueprintApi`'s own arguments still work for an app that
does not write its document at build time, but once `AddBlueprintApi` declares any of these, passing them to
`MapBlueprintApi` as well throws, so the document written at build time cannot differ from the one the app serves.

After the build, the target runs the built app in **document-only mode**:

- The app's `Main` runs, in the `Development` environment as `dotnet run` would run it (`BlueprintOpenApiEnvironment`
  names another), only as far as building its host: `WebApplication.CreateBuilder(...).Build()`,
  `Host.CreateDefaultBuilder(...).Build()`, or `Host.CreateApplicationBuilder(...).Build()`. That registers the app's
  services, a `Startup` class's `ConfigureServices` included.
- As soon as the host is built, the document is written and the process exits. Nothing after that runs: no hosted
  service starts, no port is bound, `Startup.Configure` and the middleware are never set up, and no code between
  building the host and running it is reached. An app needs no checks for whether it is only writing its document.
  EF Core's design-time tools (`dotnet ef`) stop an app at the same point.
- The file is written only when the document has changed, so a build that changes nothing in the API leaves the file
  and its timestamp untouched. A file that differs only in its line endings counts as unchanged.
- An app whose `AddBlueprintApi` declares no base path, or whose document cannot be rendered, fails the build with the
  app's error. So does an app that exits without building its host.
- The file at `BlueprintOpenApiPath` is not published with the app. The web SDK would otherwise publish it as content,
  and an app that references another app would publish both specs at one path and fail (`NETSDK1152`).

What still runs before the host is built is the app's own registration code and its configuration sources. A
configuration source that reaches a network service at start-up, such as Azure Key Vault, needs that service at build
time too; most apps add one only outside `Development`. An app that never stops on its own (for example, one that never
calls `AddBlueprintApi`) is ended after `BlueprintOpenApiTimeout` milliseconds (120000 by default), which fails the
build.
This replaces `host.OutputOpenApi()`, which wrote the same file only from a `DEBUG` build run by hand in the
`Development` environment. `OutputOpenApi` still works and is obsolete; remove the call when the property is set. It
will be removed in the next major version.

### A CI gate on the spec

A committed spec is only useful if it is current. With `BlueprintEmitOpenApi` set, CI can check that and then compare it
against the base branch. These steps are PowerShell, as on a `windows-latest` runner (`shell: pwsh` elsewhere).

1. **Fail when the committed spec is stale.** The build rewrites the file only if the API changed, so a diff means the
   pull request changed the API without committing the regenerated spec:

   ```powershell
   $spec = 'src/MyApi/Spec/openapi.json'

   dotnet build src/MyApi -c Release -p:BlueprintEmitOpenApi=true
   if ($LASTEXITCODE -ne 0) { throw 'The build failed, so the spec was not regenerated.' }

   git ls-files --error-unmatch -- $spec
   if ($LASTEXITCODE -ne 0) { throw "$spec is not committed: build with -p:BlueprintEmitOpenApi=true and commit it." }

   git diff --exit-code -- $spec
   if ($LASTEXITCODE -ne 0) { throw "$spec is out of date: build with -p:BlueprintEmitOpenApi=true and commit it." }
   ```

   Each step checks `$LASTEXITCODE` itself, because PowerShell does not stop when a native command fails: without the
   first check a failed build leaves the committed spec as it was, and the diff passes. `git diff` does not see an
   untracked file, so without the second a pull request that deletes the spec passes too.

   For an app that uses `[Expose<T>]`, this is how drift in an inner operation shows up: a new inner property becomes a
   spec diff in the pull request that adds it.

2. **Fail on breaking changes.** Compare the base branch's spec with the pull request's using
   [oasdiff](https://github.com/oasdiff/oasdiff):

   ```powershell
   git show "origin/main:$spec" | Set-Content -Encoding utf8NoBOM base-openapi.json
   if ($LASTEXITCODE -ne 0) { throw "origin/main has no $spec to compare with." }

   oasdiff breaking base-openapi.json $spec --fail-on ERR
   if ($LASTEXITCODE -ne 0) { throw "$spec has breaking changes against origin/main." }
   ```

   Run it after step 1, which proves that `$spec` is the committed, current document. An API that is new in the pull
   request has no base spec, so skip this step for it.

   The checkout needs the base branch's history (`fetch-depth: 0` with `actions/checkout`). oasdiff also publishes a
   GitHub Action, `oasdiff/oasdiff-action/breaking`, that takes the same two files.

Which changes a team accepts, and how it versions an API that must break, is the team's own policy; this recipe only
reports them.

---

## Key Differences

### 1. Operation IDs

| Aspect | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Format | Class name with `Query`/`Command` removed, then PascalCased | The same |
| Example | `GetTemplate` (from `GetTemplateQuery`), `GeneratevCard` (from `GenerateVCardQuery`) | The same |

Operation IDs are derived exactly as legacy Blueprint derived them
(`ApiOperationDescriptor`: `Name.Replace("Query", "").Replace("Command", "").ToPascalCase()`): both words are removed
wherever they occur in the class name, and legacy's `ToPascalCase` then lower-cases every capital after the first
character that is not followed by a lower-case letter (except an `A` or `I` after a lower-case letter), so acronyms fold —
`GetVCardConfigurationQuery` is `GetvCardConfiguration`, `GetItemsETagQuery` is `GetItemseTag`, `GetHTMLPreviewQuery` is
`GethtmlPreview`. Legacy consumers'
generated TypeScript clients and route guards use those exact names. A type named only `Query` or `Command` keeps its
name rather than legacy's empty one.

### 2. Path Conventions

| Aspect | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Base path | Configurable | `basePath` parameter |
| Route source | `[Link]`/`[SelfLink]` URLs | Same attributes |
| Parameter style | `{Id}` | `{Id}` (same) |

Routes come from the same `[Link]`/`[SelfLink]` attributes, so paths should be identical.

### 3. HTTP Methods

| Aspect | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Method source | `[HttpGet]`/`[HttpPost]` etc. | Same attributes |
| Default | GET for queries | GET for queries (same) |

### 4. Response Status Codes

This is the most likely area of difference.

| Scenario | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Success (query) | 200 | 200 |
| Success (command) | 200 | 200 (or 201 for `CreatedResult`) |
| Validation failure | 422 | 422 |
| Not found | 404 | 404 |
| Unauthorized | 401 | 401 |
| Forbidden | 403 | 403 |
| Server error | 500 | 500 |

**Potential difference:** If legacy operations return `StatusCodeResult.NoContent` (204) or `StatusCodeResult.Accepted` (202), the new Blueprint may document these differently. Check each operation's result type.

### 5. Request/Response Schemas

| Aspect | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Schema source | Reflection at startup | Source-gen metadata |
| Property names | camelCase (Newtonsoft) | camelCase (STJ) |
| Nullable handling | Optional in Newtonsoft | Explicit in STJ |
| Enum format | String (StringEnumConverter) | String (JsonStringEnumConverter) |
| Date format | ISO 8601 | ISO 8601 (same) |
| NodaTime types | Custom converter shapes | May differ with STJ converter |

**Key risk:** NodaTime serialization shape may differ between Newtonsoft and STJ converters. Test with actual payloads.

### 6. Security Schemes

| Aspect | Legacy Blueprint | Blueprint Source-Gen |
|---|---|---|
| Scheme type | Bearer (JWT) | Bearer (JWT) — configurable |
| Location | Header `Authorization` | Header `Authorization` |
| OpenAPI definition | Via `AddOpenApi()` config | Via `configureOpenApi` parameter |

A legacy consumer may use IdentityServer4 for OAuth2. The OpenAPI security scheme should be configured in the `configureOpenApi` callback:

```csharp
app.MapBlueprintApi<MyApp, MyAppExecutor>(
    basePath: "/api/",
    configureOpenApi: options =>
    {
        options.Title = "Templates API";
        options.Version = "1.0";
        // Security scheme configuration is in OpenApiSchemaProcessorOptions
    },
    configureOpenApiSchemas: schemas =>
    {
        // Register schema processors for custom types
    },
    configureOpenApiOperations: operations =>
    {
        // Per-operation processors (e.g., remove TenantId from public spec)
    });
```

---

## OpenAPI Comparison Process

### Step 1: Capture Baseline

Before migrating a service, capture its current OpenAPI output:

```bash
# Start the current legacy service
cd <legacy app repository>
dotnet run --project src/Services/Templates/Contoso.Templates.Api

# Capture the OpenAPI document
curl http://localhost:5000/api/openapi.json | python -m json.tool > openapi-baseline.json
```

### Step 2: Capture Candidate

After migrating the service:

```bash
# Start the migrated service
dotnet run --project src/Services/Templates/Contoso.Templates.Api

# Capture the new OpenAPI document
curl http://localhost:5001/api/.blueprint/openapi.json | python -m json.tool > openapi-candidate.json
```

### Step 3: Diff

Use `oasdiff` for structured comparison:

```bash
# Install oasdiff
go install github.com/tufin/oasdiff@latest

# Breaking changes only (most critical)
oasdiff breaking openapi-baseline.json openapi-candidate.json

# Full diff
oasdiff diff openapi-baseline.json openapi-candidate.json

# Or use simple JSON diff for manual review
diff <(jq -S . openapi-baseline.json) <(jq -S . openapi-candidate.json)
```

### Step 4: TypeScript Client Generation

A legacy consumer may use **custom Handlebars templates**, not NSwag. Run its generator:

```bash
# From the relevant frontend app directory
cd <legacy app repository>\frontend\apps\portal
pnpm run openapi

# This loads the OpenAPI spec from disk and generates api.ts
```

Verify the generated `api.ts` compiles and has equivalent method signatures:

```bash
npx tsc --noEmit src/openapi/generated/api.ts
```

### Hard Gate Criteria

A service migration is **blocked** if:

1. **Breaking path changes** — Any path that existed in baseline is missing or renamed
2. **Breaking schema changes** — Required properties added, types changed, enums narrowed
3. **Breaking status code changes** — Success status codes changed (200→201 etc.)
4. **TypeScript client incompatible** — Generated client has different method signatures

A service migration is **acceptable** with documentation if:

1. **Additive changes** — New paths, new optional properties, new status codes
2. **Description changes** — Different descriptions but same structure
3. **Nullable changes** — Properties that were ambiguously nullable become explicitly nullable
4. **Operation ID casing** — Same name but different casing (configure NSwag accordingly)

---

## Common Issues and Solutions

### Issue: NodaTime Schema Shape

NodaTime types (LocalDate, Instant, etc.) may serialize differently:

```json
// Newtonsoft (legacy)
{ "createdAt": "2024-01-15T10:30:00Z" }

// STJ with NodaTime.Serialization.SystemTextJson
{ "createdAt": "2024-01-15T10:30:00Z" }  // Same format, different internal handling
```

**Solution:** Use `NodaTime.Serialization.SystemTextJson` and verify JSON output matches.

### Issue: Enum Serialization

```json
// Newtonsoft with StringEnumConverter
{ "status": "Active" }

// STJ with JsonStringEnumConverter  
{ "status": "Active" }  // Same if configured correctly
```

**Solution:** Ensure `JsonStringEnumConverter` is registered in `JsonSerializerOptions`.

### Issue: Null Handling in OpenAPI Schema

Legacy Blueprint may have `"nullable": true` on properties that new Blueprint marks as `required`.

**Solution:** Use `configureOpenApiSchemas` to adjust nullable annotations:

```csharp
configureOpenApiSchemas: schemas =>
{
    schemas.AddProcessor(new NullablePropertyProcessor());
}
```

### Issue: Schema Naming Convention

Blueprint source-gen uses fully-qualified type names with underscores as schema IDs by default.
For **generic types** (e.g., `ResourceEvent<TemplateApiResource>`), Blueprint now produces
human-readable `NameOfArgument` format automatically:

```
ResourceEventResultOfTemplate     (from ResourceEventResult<TemplateApiResource>)
ListApiResourceOfTemplate         (from ListApiResource<TemplateApiResource>)
PagedApiResourceOfTemplate        (from PagedApiResource<TemplateApiResource>)
```

Common suffixes (`ApiResource`, `Resource`, `DTO`, `Response`) are stripped from the generic
argument name automatically.

For **non-generic types**, the default format is `Namespace_Type_Name` (dots → underscores).
Custom TypeScript templates of this kind use `$ref` keys for type resolution, so the exact format
matters. Use `SchemaNameFormatter` to produce short names:

```csharp
app.MapBlueprintApi<MyApp, MyAppExecutor>(
    basePath: "/api/",
    configureOpenApi: options =>
    {
        options.Title = "Templates API";
        options.SchemaNameFormatter = clrName =>
        {
            // Use last segment only: "Contoso.Api.TemplateApiResource" → "TemplateApiResource"
            var lastDot = clrName.LastIndexOf('.');
            return lastDot >= 0 ? clrName[(lastDot + 1)..] : clrName;
        };
    });
```

**Note:** For generic types, `FormatTypeName` is applied *before* `SanitiseSchemaKey`/`SchemaNameFormatter`,
so generic types already produce clean names regardless of custom formatter configuration.

### Legacy-compatible schema names

A consumer whose generated clients import types by the names legacy Blueprint gave them can reproduce those names:

```csharp
configureOpenApi: options =>
{
    options.SchemaNaming = OpenApiSchemaNaming.Legacy;

    // A consumer's own rule, as its legacy BlueprintSchemaNameGenerator applied it.
    options.SchemaNameFormatter = name => name.Replace("ApiResource", "").Replace("PagedOf", "Paged");
}
```

- `OpenApiSchemaNaming.Legacy` names types as NJsonSchema 11.1's `DefaultSchemaNameGenerator` did:
  `PagedApiResource<PartnerCompanyApiResource>` is `PagedApiResourceOfPartnerCompanyApiResource`, recursively for
  nested generics and joined with `And` for several arguments; `short`/`int`/`long` are `Short`/`Integer`/`Long`;
  `int?` is `NullableInteger`; an array is `X[]`; a nested type is its own simple name.
- Under it the formatter receives those names for every component — types, request bodies, ResourceEvent envelopes —
  never CLR type names, so the rule above yields `PagedPartnerCompany`, `PartnerCompany` and
  `ResourceEventOfPartnerCompany`.
- `[OpenApiSchemaName("ImportRun")]` (`Blueprint.Model.Attributes`) gives a type a name of its own, as legacy's
  `[JsonSchema("ImportRun")]` did.
- Under it every parameter's schema is titled, as legacy's root parameter schemas were, with the legacy name of the type
  a `Nullable<T>` wraps, passed through the formatter: an `ApiId` route parameter is `"ApiId"`, an `int?` query
  parameter `"Integer"`, a `string[]` one `"String[]"`.
- `options.QueryParameterNaming = OpenApiParameterNaming.PropertyName` names query parameters by their CLR properties
  (`Page`), as legacy did, instead of the camel-case name the framework's client sends (`page`). Generators that use a
  parameter's name as a method argument or query key need it; the host binds a query parameter whatever its case.
- `options.RequiredProperties = OpenApiRequiredProperties.NonNullable` marks required what legacy marked required. That
  is every property of a component or request body, and every query, header or cookie parameter, whose type is not
  nullable: a value type that is not `Nullable<T>`, or a reference type annotated as not nullable. It also marks every
  `[Required]` one, which it then does not document as nullable. The default marks required only what is declared so:
  a serializer-required member of a response type, a `[Required]` request-body property or parameter, and a route
  parameter. Generators that make an unrequired property optional (`?:`) need it to type properties as legacy clients
  did.
- `options.RequestBodyNaming = OpenApiRequestBodyNaming.OperationType` keys each request body by the operation's CLR
  type (`CreatePartnerCompanyCommand`), as legacy did, instead of the operation's name (`CreatePartnerCompany`).
  Generators that tell a command from a query by a `Command` suffix on the body's name need it.
- Types that end up with one key — two types of one simple name, or two a formatter maps together, such as
  `RuleMatchApiResource` and a `RuleMatch` of another namespace — each keep a component of their own, named as legacy
  named them: the first the document reaches keeps the name and each later one takes it with the first free counter
  from 2 (`RuleMatch2`). The document is read in the order it is written: path by path, a request body before the
  responses, a type before the types its properties reach. Legacy read it in the order its assembly declared the
  operations, which the document does not know, so where two operations reach a pair of such types in another order
  than legacy did, the two names are the other way about. And where legacy documented a response whose type took a
  name already in use as the schema already under it — a different type — this gives the response its own.
- Two components that still end up with one key, such as a request body and a type both named for one CLR type name,
  fail the render with an `InvalidOperationException` naming both, rather than producing a document in which one
  silently replaces the other.

Whatever the naming, an object nested in a body — a property, a collection's items, a dictionary's values, at any
depth — is a component of its own that the property references (wrapped in `oneOf`, beside `nullable` or
`description`, where it has either), as legacy made it. The graph is followed through the app's serializer context,
so a type that context has no metadata for (for example one used only in a request body the context does not
declare) is still an inline `object`; a type written by a converter, such as a strongly typed id, is not a
component. A request-body property whose type is an operation's own type needs no metadata: it references that
operation's request body, the one schema legacy made for the type (VCard's `PreviewVCardFieldsQuery.Body` references
`UpdateVCardFieldsCommand`). For any other undescribed type in a request body, `MapBlueprintApi` logs a warning
(category `Blueprint.OpenApi`) naming the operation, the property and the type to declare on the context. The warning
is also listed on `PreRenderedOpenApiDocument.Warnings`.

A type written by a converter is documented as legacy documented it, whatever the naming. One whose type converter
converts it to string, such as a legacy app's `ApiId`, is `{"type": "string"}` as a property, a parameter or a request
body property, where it was an unknown `{}` or an `object`. A `byte[]` is `{"type": "string", "format": "byte"}`.
Legacy took both from Newtonsoft.Json's contracts. One with only a System.Text.Json converter is still `{}`, because
legacy described its CLR properties, which are not what the converter writes.

An operation whose handler returns a legacy `Blueprint.Http.ResourceEvent<T>` (or a subclass of it) documents its
success response as the `ResourceEventOf{T}` envelope component, since that is what the host writes, not `T` alone.
Whatever the event's change type — `ResourceCreated<T>` and `ResourceDeleted<T>` included — the host sends it as a 200 with
the envelope and no `Location`, as legacy did, and the document says 200.

### Descriptions from XML documentation

Legacy described a schema, a property and a parameter by its XML documentation's `summary`, read at runtime from the
`{assembly}.xml` beside the declaring assembly. So does the document now: a response component, an enum and a request body
by its type, and each property and parameter by its member, a `[Description]` attribute winning as it did for legacy's
schemas. The text is formatted as legacy formatted it: line breaks kept and the first line's indentation removed, a
`<see cref>` written as the last segment of its target, and an `<inheritdoc/>` taken from the base class or an interface.
A request-body property or a parameter with no deployed documentation falls back to what the generator read at compile
time.

Two settings decide what there is to read:

- `<GenerateDocumentationFile>true</GenerateDocumentationFile>` on the projects that declare the API's types, which
  a consumer typically sets in a shared `Directory.Build.props`, and which puts each `.xml` beside its assembly in the
  build and publish output.
- `<CopyDocumentationFilesFromPackages>true</CopyDocumentationFilesFromPackages>` in the consuming app (for example in its root
  `Directory.Build.props`, so its test projects render the same documents). The framework's own members —
  `$object`, `$links`, `$partial`, a list's and a page's members, `Link` and the resource event envelope — are
  documented in Blueprint's packages, whose `.xml` files the SDK does not copy to the build or publish output otherwise.
  Their summaries carry legacy's wording. Two envelope members, `changeType` and `href`, are described with legacy's
  committed text, typo and all, which their corrected summaries no longer carry.

`ProblemDetails` and `ValidationProblemDetails` stay undescribed: their documentation ships only in the SDK's reference
packs, which a deployed app does not have.

### Issue: TenantId in Path Parameters

Legacy operations may expose `TenantId` as a path parameter in OpenAPI, but this is resolved from the JWT claim, not the URL.

**Solution:** Use `configureOpenApiOperations` to remove internal parameters:

```csharp
configureOpenApiOperations: operations =>
{
    operations.AddProcessor(new RemoveInternalParametersProcessor("TenantId", "PartnerId"));
}
```

---

## Per-operation input schemas

`IOperationInputSchemaProvider` gives each operation the document writes one flattened JSON Schema (draft 2020-12) of its
input, for a tool surface such as MCP or a search over the API. `AddBlueprintApi` registers it, and `MapBlueprintApi` gives
it the app's operations, so resolve it after the API is mapped:

```csharp
var schemas = app.Services.GetRequiredService<IOperationInputSchemaProvider>();
var schema = schemas.GetSchema("CreateTemplate"); // null when the app exposes no such operation
```

- **One object.** The route, query, header and body properties are the properties of one object, named as the request
  names them (the route placeholder, the query or header name, the body's JSON name). `OperationInputSchema.Properties`
  says where each is read from, so a caller holding an instance can make the request.
- **The document's own schemas.** Each property's schema, constraints and description are the ones the OpenAPI document
  gives it, operation and schema processors included, converted to JSON Schema: `nullable` becomes a `null` type, `example`
  becomes `examples`, `x-` extensions are dropped, and every component referred to is copied under `$defs`.
- **Only what the caller sends.** A `[FromAuthContext]` or runtime-set property is not in it, nor is a cookie.
- **Names must not collide.** Two properties whose names differ only by case or not at all (a `[FromQuery("name")]`
  property beside a body property `Name`, say) make the operation's schema fail with an `InvalidOperationException` that
  names both; `GetSchemas()` fails while any operation does. Under legacy naming an inherited route, query or header
  property that the document also writes in the body is one property, written once where it is bound from.
- **`OperationId`** is the `operationId` the document gives the operation at the first URL it declares.

The schemas are made the first time they are asked for, so an operation that collides fails only a caller that needs
its schema, never the app's start-up or its document.

---

## Custom TypeScript Generator

> **Some legacy consumers do not use NSwag.** They use custom Handlebars templates in each frontend app.

### Generator Architecture

| Component | Location |
|-----------|----------|
| Orchestrator | `frontend/apps/{portal,admin,partners}/src/openapi/generator/index.mts` |
| API template | `apiInner.handlebars` — generates `<Tag>Api` classes |
| Model template | `model.handlebars` — generates TypeScript interfaces |
| Entry point | `npm run openapi` — loads OpenAPI JSON from disk |

### Key Generator Behaviors

- **`determineDataType()`** resolves schema types — **throws on plain `type: object` without `$ref`**
- **Groups operations** by `tags` into `export class <Tag>Api`
- **Reads `operationId`** for method names, URL builders, and lookup keys
- **Uses `x-links`** to generate typed resource methods on model classes
- **Only reads `responses["200"]`** for return type — ignores `201`, `202`
- **Iterates only** `GET/POST/PUT/DELETE/HEAD/OPTIONS` — **skips `PATCH`**

### Compatibility Gaps (Blueprint-side Fixes)

| Gap | Description | Status |
|-----|-------------|--------|
| Inline request body schemas | `determineDataType()` rejects inline `type: object` | ✅ Fixed — now emits `$ref` to component schemas |
| Inline enum naming | Enums need component-level `title` or named types | Investigate during migration |

### Compatibility Gaps (Template-side Fixes)

| Gap | Description | Effort |
|-----|-------------|--------|
| PATCH operations skipped | Add `patch` to HTTP method iteration | Trivial |
| 201 responses treated as void | Read first `2xx` response with content | Small |
| Array query param serialization | Handle `style: form, explode: true` | Small |
| Opaque `type: object` properties | Map to `Record<string, unknown>` | Small |

These template changes are backwards-compatible with legacy Blueprint OpenAPI output.

---

## Per-Service OpenAPI Checklist

Before declaring a service migration "OpenAPI compatible":

- [ ] Captured baseline OpenAPI JSON from current service
- [ ] Generated candidate OpenAPI JSON from migrated service
- [ ] Ran `oasdiff breaking` with zero breaking changes
- [ ] Generated TypeScript client from candidate (`pnpm run openapi`)
- [ ] TypeScript client compiles cleanly (`npx tsc --noEmit`)
- [ ] Client method signatures equivalent (or changes documented)
- [ ] Verified NodaTime serialization format matches
- [ ] Verified enum serialization format matches
- [ ] Verified nullable/required property alignment
- [ ] Internal parameters (TenantId) hidden from public spec
- [ ] Security scheme configured correctly

---

## Consumer-Specific OpenAPI Configuration

### Operation Naming Convention

A legacy portal service may use a `PortalOperationScannerConvention` which strips the "Portal" prefix
from operation names. In Blueprint source-gen, declare it on the app root:

```csharp
[BlueprintAppScan(FromAssemblyOf = typeof(PortalResetActiveUsersCommand))]
[BlueprintAppOperationNames(Remove = "Portal")] // Equivalent of PortalOperationScannerConvention
public partial class PortalBlueprintApp : BlueprintApp;
```

This renames the descriptor itself, so the OpenAPI `operationId`, the request-body schema key, `x-links`
and anything reading `link.OperationDescriptor.Name` (such as `GetMyAuthManifestQuery`) all see
`ResetActiveUsers`, as they did under legacy. Do not rename through an OpenAPI operation processor
instead: that changes only the rendered `operationId` and leaves every other reader on the prefixed name.
Resource schema names keep the prefix, and `BP011` fails the build if the removal gives two operations
the same name or leaves one with an empty name.

### operationId of an operation at several URLs

An operation published at more than one URL is given a distinct `operationId` at each, as legacy's
NSwag 14.2.0 document gave it (`OpenApiDocument.GenerateOperationIds`):
- a shared id gets `All` on a collection-returning operation, unless every operation sharing it
  returns a collection;
- then the upper-cased method, when the methods differ;
- then numbers: the first URL declared keeps the name, the next is `{Name}2`, then `{Name}3`.

A legacy portal's `CheckTenantDomains` / `CheckTenantDomains2` and an admin app's
`GetAccountInjectionStatus` / `GetAccountInjectionStatus2` are named so, and a request body and an
`x-links` entry keep the operation's own name. Up to v1.0.2 every URL carried the same id. An
operation at several URLs with a request body also made the v1.0.3 document fail to render: two
components under one name. It is now written once.

### TenantId

A `TenantId` is bound from the request like any other property, so it is published where the request
carries it: a path parameter when the route has `{TenantId}`, a query parameter of a GET, a body
property otherwise — as legacy Blueprint published it. A legacy portal app removed it from its document for
operations that do not allow anonymous access, with a `ConfigureOperation` callback; port that as a
processor passed to `configureOpenApiOperations` (see the consumer migration guide). A `TenantId`
marked `[FromAuthContext]` is not read from the request and is not published.

### Security Scheme

Blueprint defaults to Bearer JWT (`bearerAuth`, type=`http`, scheme=`bearer`, bearerFormat=`JWT`),
which matches the OAuth2/JWT authentication legacy consumers typically use. Override via `OpenApiInfoOptions.SecuritySchemes`
if a different scheme is needed.
