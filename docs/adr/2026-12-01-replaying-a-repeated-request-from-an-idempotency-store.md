# Replaying a repeated request from an idempotency store

- **Status:** Accepted (2026-12-01)
- **Date:** 2026-12-01
- **Issues:** Symprex/blueprint#203, #213 (resource events) and #250 (the `IdempotencyKey` type), part of #199. Builds on #200 / #202 ([Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)).

## Context

A client request that starts work can be sent twice: a double submit, or a retry after a network error or a 5xx.
Without a key each send does the work again. Blueprint's client can already send an `Idempotency-Key` header
(`CallOptions.ModifyRequest`), but nothing on the server reads it, stores it or replays a result.

The first version of #203 also tried to make a handler's **outside calls** repeatable, with ids and downstream keys
derived from the request key. That direction was dropped on 2026-12-01 (agreed with barclayadam):
an API handler makes no third-party writes; it changes our own state, and outside writes go through the outbox to
message handlers keyed by message id. So this store is about one thing: **a repeated request gets the first request's
answer, and its change is committed once.**

[Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md) already gives the concurrency half: an operation marked `[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]`
(`[RetryOn("db-concurrency-conflict")]`, named `[RetryOnConflict]` when [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md) was written) is rerun in a fresh scope and unit of work when its save is refused
because another request wrote first.

## Decision

### Opting in

An operation opts in by declaring **one property marked `[IdempotencyKey]`**, an `IdempotencyKey?` (see
[The `IdempotencyKey` type](#the-idempotencykey-type-250)), in `Blueprint.Idempotency`
(idempotency uses the unit of work, but is not persistence). Blueprint owns the header: the attribute alone binds the
property from `Idempotency-Key`, so the operation does not name it (decided 2026-12-03). A
`[FromHeader("Idempotency-Key")]` beside it is accepted but redundant, and any other binding is refused (BPP011). Being a
property, the key travels through `[Expose]` gateways and typed clients like any other header-bound property. The key is stored **where the work commits**: an
`[Expose]` forwarder carries the property and forwards the header, but is not itself opted in and needs no store.

The generator marks the operation's descriptor as idempotent, as it marks `AnonymousAccessAllowed`. A stored key
**brings the `db-concurrency-conflict` rerun with it** ([Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)): a concurrent duplicate needs the rerun to replay the
winner, so the pipeline adds it after any policies the operation's own `[RetryOn]` names, and one the operation names
itself keeps its `Times` (decided 2026-12-03, on review of #216). A key the operation only forwards (`Forwarded = true`)
stores nothing and brings no rerun. The generator refuses at compile time:

- `[IdempotencyKey]` on an operation that cannot be rerun (BPP009): [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)'s own refusals of the rerun
  (`[DoNotSaveChanges]`, `[NoRebusTransaction]`, streams, background tasks);
- `[IdempotencyKey]` on an `[AllowAnonymous]` operation — with no caller, the scope cannot keep one client from
  replaying another's result;
- more than one `[IdempotencyKey]` property, one that is not an `IdempotencyKey?` (a `string` included), or one bound from anything but the
  `Idempotency-Key` header (BPP011);
- an operation whose result cannot be stored and replayed (BPP012): a file, stream, proxy or plain-text result, a
  resource event with no declared resource type, a legacy `ResourceEvent`, content with `Expandable<T>`
  properties, or a `Results<>` union of more than one content type.


A `RedirectResult`, or an `HttpResult` other than a plain text or proxied one, is a BPP013 **warning** instead (decided
2026-12-04, on review of #242): it writes its own response, which a record does not store, so nothing is recorded and a
repeat with the same key runs again. That is safe but makes the key do nothing, and the key accepted such a result when
it shipped, so refusing it would break an existing app's build in a minor release. The app-wide key skips such a command.

### Failing hard

- An opted-in operation and **no `IIdempotencyStore` registered**: the host fails at startup, listing the operations,
  test hosts included. The first call throws too, for a host that skips hosted services. Running the handler without
  idempotency is never a fallback.
- **The key is optional unless forced** (decided 2026-12-03, #213). A public API cannot make its older clients upgrade, so opting an operation in must not break a client that sends no key. A request without a key (null or
  empty) runs as it would without the store: nothing is looked up or recorded, and a rerun simply runs it again. Forcing is a separate, explicit choice, per operation with `[IdempotencyKey(Required = true)]` or per app with
  `RequireIdempotencyKeys()`, both of which set `ApiOperationDescriptor.IdempotencyKeyForced`; a forced key that is missing
  is a **400**, and its OpenAPI header is `required`. A key of only whitespace, or over 255 characters, is a **400** either way (amended 2026-12-07, #250: so is a key with a character outside visible ASCII and space),
  so the 400 is listed for every operation with a key.

### The store

`IIdempotencyStore`, in `Blueprint.Idempotency`, is optional; an app with no idempotent operations registers nothing.
Its contract:

- **find** a record by scope, caller and key;
- **add** a record that commits atomically with the operation's `IUnitOfWork` save, where adding a record that already
  exists makes that save throw `ConcurrencyConflictException` (#198's refused save).

Blueprint ships one implementation, over Marten: `AddMartenIdempotencyStore()`. It `Insert`s the record into the
operation's own `IDocumentSession` (a `Store` or upsert would not clash), so the record and the change commit in one
transaction, in the owning app's database (records hold tenant data). It also registers a hosted service that deletes
expired records; no Hangfire is needed. Other stores (EF Core, a test store) follow the same contract.

### The record

One Blueprint-owned document, `IdempotencyRecord`:

| Field | |
| --- | --- |
| `Id` | `{scope}/{caller}/{key}`, with `%` and `/` escaped in each part so no two parts can run together. The scope is the operation type's full name, not its descriptor name: that is unique only within one app (BP009), and two apps can share a store, as a gateway can with the operation it exposes under that operation's name. Moving or renaming the type changes the scope, so a repeat across that deploy runs again. A later Rebus inbox uses the handler's name and the message id as the key. |
| tenant | From the session's conjoined tenancy, not the id. So the key is scoped to **operation + caller + tenant**. |
| `RequestHash` | SHA-256 of the bound operation, serialised with the app's JSON context, leaving out the `[IdempotencyKey]` property, properties bound from the caller's auth context, and system properties such as a `CancellationToken`. The raw body is not kept by Blueprint; the bound operation is, and survives reruns. |
| `StatusCode`, `Headers` | What the result set. |
| `Content` | The result's content as JSON, read back as the operation's declared result type. Absent for a record that only says "processed" (the inbox's shape). |
| `ResourceEvent` | For a resource event's result (#213): its kind (`ResourceEventResult<T>` or `KeyOnlyResourceEventResult`), event id, change type, resource id, the metadata and changed values its handler gave it, and its correlation id; its data is the record's `Content`. Never its `SecureData`. Absent for any other result, and for the inbox. |
| `CreatedAt`, `ExpiresAt` | `ExpiresAt` is indexed, for the clean-up. 24 hours by default, settable per operation. |

### The pipeline

After authorisation (the caller is known) and validation, before the unit of work begins:

1. no key (null or empty) → run as without the store, unless the key is forced → 400; a key of only whitespace or over
   255 characters → 400 (amended 2026-12-07, #250: or with a character outside visible ASCII and space; the check is now made when the header is bound, before authorisation);
2. a live record for scope + caller + key in the tenant:
   - same `RequestHash` → **replay**: rebuild the result from the record, regenerate its links against the current request's base
     URI, restore its status code (and, for a 200, the headers the result set), add `Idempotent-Replayed: true`, and return without running
     the handler or beginning the unit of work;
   - different `RequestHash` → **422**;
3. no live record → run the handler; on a successful result with a status below 400, add the record to the store
   before the save, so the record and the change commit together. Any other result records nothing, so a retry runs
   the handler again.

A replay returns before the steps after the save, so it does not repeat the outbox commit, the audit or the background
task flush. It also skips resource expansion, so the generator refuses `[IdempotencyKey]` on a result with expandable
properties, as it does on a `Results<>` union of different content types, whose content could not be read back as one
type.

An expired record is treated as absent. A **concurrent duplicate** finds no record, runs, and clashes on the insert: a
refused save, which the key's `db-concurrency-conflict` rerun repeats in a fresh scope, and the rerun finds the winner's
record and replays it: the first request wins, and the rerun answers as if its lookup had run after the winner
committed. The handler does not run again. The rerun is used rather than looking the record up straight after the clash
because a refused save says only that some write clashed, not which: if it was the key, the rerun's lookup replays the
winner; if it was another document the operation writes, the rerun does the work again on fresh data. The failed
session is also discarded with its scope.

### Resource events (#213)

Most commands of a typical app answer with a resource event, so the store records and replays resource events as it does
any other result, with these differences.

- **A replay answers only with what was stored; it never loads the resource again.** Only an event whose handler gave
  its data is recorded: a `ResourceEventResult<T>`, its data stored as the record's content, or a
  `KeyOnlyResourceEventResult`, which has none. Its record is added before the pipeline's save, as any other result's is.
- **A legacy `ResourceEvent` is refused (BPP012):** a `ResourceEvent`, `ResourceEvent<T>`, `ResourceCreated<T>`,
  `ResourceUpdated<T>` or `ResourceDeleted<T>`. It is never written to a record, so the key would be silently ignored.
  The fix is to return a `ResourceEventResult<T>` with its data. (Until [Resource events carry their own data; self queries and nested execution are removed](2026-12-15-resource-events-carry-their-own-data.md) removed self queries, the reason was
  that such an event's data was loaded by a self query after the save, so it could not be in the record that save wrote.)
- **`SecureData` is never stored.** It is the event's bag for what must not be kept; a replay answers without it.
- **A replay rebuilds the event**, regenerating its links, `href` and a created event's `Location`, and nothing is
  audited.
- **BPP012 also refuses what a replay cannot read back:** a non-generic `ResourceEventResult` or `ResourceEvent`, whose
  data has no declared type, and a resource with `Expandable<T>` properties, which a replay would leave unexpanded
  (#243 explores replaying those).

### The `IdempotencyKey` type (#250)

A key is declared as an `IdempotencyKey?`, a `readonly struct` that is only ever a valid key (decided 2026-12-04, on
review). It is made only by `Parse` and `TryParse`, which unquote a quoted key and check that its value
is 1 to 255 characters of visible ASCII and space (`%x20-7E`, the characters of the draft's Structured Field String)
and not only spaces. So a key that breaks the rules cannot exist as one, and every place that carries it (a command, a
forward, a typed client, the OpenAPI document) carries the rules with it.

- **The only key type (decided 2026-12-07, on review).** 3.4.0 declared a key as a `string`. A `string` key is now
  BPP011, so the runtime has one key type and one check, made where the key is made, and the pipeline only asks
  whether a key was sent. This is a breaking change: an operation with a `string` key no longer compiles until its
  property is declared `IdempotencyKey?` and anything that sets it in process calls `IdempotencyKey.Parse`. A key sent
  over HTTP is unchanged, except that one with a character outside `%x20-7E` is now refused.
- **Binding.** The generated binding reads the header through the key's check, not a value type's ordinary parse, so a
  header that is not a key is the `idempotency_key_invalid` 400, never a binding failure. It is answered when the
  request is bound, before authorisation, as every header that cannot be bound is. An empty header is no key.
- **Serialisation.** JSON writes it as a plain string, its value, and a read checks that value without unquoting it,
  failing with a `JsonException`, so a value with its own quotes reads back unchanged. A client and an `[Expose]` gateway
  send it as the header bare, or quoted when its value itself starts and ends with a quote, or starts or ends with a
  space, which HTTP drops from a header value, so the host reads back the same key. A gateway's copy keeps the type, so
  it refuses an invalid key before forwarding.
- **OpenAPI.** Its header schema is a string with `minLength: 1`, `maxLength: 512` (`IdempotencyKey.MaxHeaderLength`: the header, not the key, as a key of 255 may be sent quoted with every character escaped) and `IdempotencyKey.Pattern` under every
  schema naming. Legacy naming wrote no keywords for a 3.4.0 `string` key's header, as legacy's own document had none; the
  type is newer than that document, so nothing it would break relies on their absence.
- **Nullable only.** A non-nullable `IdempotencyKey` key is BPP011, a forwarded one included: a request without a key
  would leave it `default(IdempotencyKey)`, which has no value.
- **No lengths of its own (decided 2026-12-07, on review).** A key's `[StringLength]`, `[MaxLength]` or `[MinLength]`,
  stored or forwarded, is BPP011. Its lengths are `IdempotencyKey`'s, 1 to 255: an attribute would either repeat them or
  document lengths the type does not enforce, and DataAnnotations' own check casts the value to a `string`, which throws
  on the struct.

### Alignment with the IETF draft

The header follows draft-ietf-httpapi-idempotency-key-header (-09 when this was decided):

- **Header and value.** The header is the draft's `Idempotency-Key`, and its value a Structured Field String: a key sent
  quoted (`"abc"`, with `\"` and `\\` escapes) is unquoted, so it is the same key as `abc` sent bare.
- **Errors.** A missing key the operation requires is a 400, and a key reused for a different request a 422, each with
  a problem body, as the draft has them.
- **A concurrent duplicate differs on purpose.** The draft answers a request whose key is still in flight with a 409.
  Blueprint reruns the loser on its refused save instead, and replays the winner, which the client sees as the first
  request's success. By the time the loser's save is refused the winner has committed, so a 409 would only make the
  client retry for an answer the rerun can already give.
- **Retention is documented.** The draft says a key's expiry SHOULD be documented, and defines no header for it: a
  record is kept for 24 hours by default, set with `RetainForHours` or `IdempotencyOptions.Retention`.
- **CORS** is the app's concern, not the draft's: a browser client needs `Idempotency-Key` in the app's
  `Access-Control-Allow-Headers`.

Owning one known header also lets #242 (app-wide idempotency with no declared property) read and forward it.

### App-wide keys (#242)

Amended 2026-12-03. A declared `[IdempotencyKey]` property is a change to every operation that wants a key, and a typical
app's commands implement `ICommand` directly, with no shared base where one declaration could go. So an app can opt every
eligible command in at once, with no change to any of them:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(b => b.UseIdempotencyKeys());
```

- **Scoped to that registration's app**, as `RequireIdempotencyKeys()` is: another `AddBlueprintApi` in the host is left
  as it is.
- **Eligible commands.** The generator marks a command eligible (`ApiOperationDescriptor.AppWideIdempotencyKeyEligible`)
  when a declared key would be accepted on it: it implements `ICommand`, can be rerun on a refused save (none of BPP009's
  refusals: `[DoNotSaveChanges]`, `[NoRebusTransaction]`, a `Stream` property, a background task), is not
  `[AllowAnonymous]`, and declares a result a record can hold (BPP012's rules, and none BPP013 warns of: an `ICommand<T>`, as a
  non-generic `ICommand`'s result is known only at run time). It also declares no `[IdempotencyKey]` of its
  own, stored or `Forwarded`, and is not an `[Expose]` gateway or a declared forward, which carry the key on rather than
  store it, and has no `IFormFile` property, whose bytes the request hash does not cover. **An ineligible command is
  skipped, not refused**: an opted-in app builds with all of its existing commands, and one that cannot be replayed runs
  as before. `UseIdempotencyKeys()` sets `AppWideIdempotencyKey` and
  `IdempotencyStoreRequired` on the app's eligible commands as the app is made, so the startup check lists them when no
  store is registered.
- **The key is read from the request, not a property**: `ApiOperationContext.IdempotencyKey`, an `IdempotencyKey?`, when
  the caller set it (an in-process execution, a test), else the request's `Idempotency-Key` header, its first value, read
  through the same check a declared key's header is (#250), its quoted Structured Field String form included: a header
  that is not a key is the `idempotency_key_invalid` 400.
- **The steps are generated for every eligible command, and dormant** unless its descriptor says the app opted in. The
  lookup, the replay, the 422 and the record are a declared key's; the request hash leaves out no key property, as there
  is none, and the retention is the store-wide one.
- **The concurrency rerun applies only when the app opted in and a key was sent.** A declared key brings the
  `db-concurrency-conflict` rerun always. An app-wide one cannot: it would rerun every eligible command of every app, opted in
  or not, on a refused save that today is answered once. So the generated pipeline picks its policies per request: the
  operation's own `[RetryOn]` policies, plus `db-concurrency-conflict` only for a request that sent a key to an opted-in app.
  A request without one is run exactly as before, rerun or not as the operation itself says.
- **A declared key wins.** An operation with an `[IdempotencyKey]` property is not eligible, so its property, `Required`
  and `RetainForHours` apply as before. That stays the way to force a key, or set its retention, for one operation.
- **`RequireIdempotencyKeys()`** forces the key of every operation that has one, declared or app-wide: a request without
  one to an opted-in eligible command is a 400.
- **Forwards send the key on.** `BlueprintHttpClient.ForwardAsync(context, …)`, which every `[Expose]` gateway's generated
  forward and a hand-written forward that passes its context call, sends the incoming key (the context's, else its
  `Idempotency-Key` header) as the outgoing request's `Idempotency-Key`, unless `CallOptions.ModifyRequest` already set
  one. A key the inner operation's own key property carries is sent in its place, derived the same way (see the
  amendment below, #253). It does so whether or not either app opted in: the gateway cannot know
  whether the inner app did, a header the inner operation does not read changes nothing, and the gateway stores nothing.
  An inner app scopes a key to the operation, so a second forward to the same operation from one context would be taken
  for a repeat of the first. Every forward sends a key of its own instead: the SHA-256 hex of the full names of the
  operation forwarding (a key is scoped to the operation it was sent to, so a caller may send one key to two) and of the
  operation forwarded to, the caller's id (a forward may authenticate as the gateway, so the inner app could scope every
  caller to one identity; it is the user context's id, else the name identifier or `sub` claim of the context's
  principal, which the host copies the request's user into, with the claim's issuer, as two trusted issuers may name one
  subject)
  and the caller's key (each length-prefixed, the key unquoted) and the forward's ordinal among its context's forwards to that operation under that key.
  The encoding is unambiguous, so no forward's key is another's, one a caller could send, or one a forward a hop on
  derives, and a retry of the caller's request that forwards in the same order sends the same keys. Forwards run in
  parallel may number differently on a retry, which the inner app then refuses with a 422 rather than answering wrongly.
  A key the inner app would refuse (only whitespace, or over 255 characters; amended 2026-12-07, #250: any key `IdempotencyKey.TryParse` refuses, a tab or a non-ASCII character included) is sent on as it came, for it to refuse.
- **A caller with no identity forwards no key.** With no user context id and no authenticated principal carrying either
  claim, callers are told apart by nothing but their keys, so two who picked one key would be given each other's
  responses. A forward from such a context sends none: neither the key its request sent nor one the inner operation's own
  key property carries, where an `[Expose]` gateway or an `[IdempotencyKey(Forwarded = true)]` property copies the
  caller's; only one `CallOptions.ModifyRequest` sets is sent. This matches a declared key, which refuses a request with
  no caller id. An inner operation that forces its key (`Required = true`) therefore answers a caller-less forward with
  its 400 for a missing key.
- **Calls not handed the context (#251).** A Blueprint client registered with `ForwardIdempotencyKey()`
  (`services.AddBlueprintClient<IApi, Api>(…).ForwardIdempotencyKey()`) sends the request's key on every call it makes
  without one, such as a typed client's, derived by the same code as a forward's key, never the raw key. The opt-in is
  per client registration, so an app chooses which upstreams receive keys; `ForwardAsync(context, …)` stays on for every
  client, as a call that passes its context forwards explicitly. The host sets each HTTP request's root
  `ApiOperationContext` in the request's features, always, as it costs one set per request; the client's handler finds it through `IHttpContextAccessor` and the operation called from
  `BlueprintRequestOptions.Operation`. Only an HTTP request a Blueprint operation serves counts: background work and
  message handlers (Rebus's among them) run with none and send nothing, nor does a call for a caller with no identity or
  a request that sent no key. A key the call already has wins: one `ModifyRequest` set, the operation's own key property,
  or a forward's (so `[IdempotencyKey(Forwarded = true)]` and `[Expose]` gateways, which forward with their context, are
  left to the forward). A forward that passes its context
  decides its key itself, so the client adds none to it. The context found is the root's, so a call from an operation executed in-process
  derives its key from the root operation, and work started from a request that runs beside it (a `Task.Run`) still
  sees that request and its key.
- **OpenAPI** documents, for every opted-in eligible command, the `Idempotency-Key` header (optional unless forced, 1 to
  255 characters; amended 2026-12-07, #250: a header of 1 to 512 characters matching `IdempotencyKey.Pattern`, as a key of 255 may be sent quoted, under every naming, Legacy included, as a declared key's header is (#253 review)) and the 400 and 422, as it does a declared key's. A command the app did not cover gets neither.
- **Resource events** are recorded and replayed as for a declared key (#213). A command that returns a legacy
  `ResourceEvent` is skipped, as BPP012 refuses a declared key on it: it is never recorded.
- **The Rebus inbox** (#239) is unaffected: it keeps a delivered message's id in a store of its own, `IMessageInbox`
  ([An inbox drops a redelivered Rebus message](2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md)), not in this one. Blueprint.Rebus marks a subscribed command anonymous, and an anonymous operation never takes the app-wide
  key, so a delivery runs as before even where `RequireIdempotencyKeys()` forces keys.

This answers the two objections that first rejected reading the raw header (see Alternatives): a gateway no longer drops
the key, as the forward sends it on with no property to copy, and an in-process caller or a test sets it on the context with
no HTTP request. A typed client sends it as any header, with `CallOptions.ModifyRequest`, or, registered with
`ForwardIdempotencyKey()`, sends the request's key on derived (#251).

#### Property-carried keys are derived too (#253)

Amended 2026-12-06. A key an `[Expose]` gateway or an `[IdempotencyKey(Forwarded = true)]` property copies into the inner
operation's own key property travelled in that property's header, which the forward used to keep as it was. Behind an
upstream credential strategy that authenticates every caller as one service identity, the inner app scopes every caller's
key to that identity, so two users who chose one key shared a record: the second was given the first one's replayed
response, or a 422.

- **`ForwardAsync(context, …)` derives the key the inner operation's key property carries**, exactly as it derives the
  caller's key when no property carries one: the forwarding and forwarded-to operations, the caller's id with its claim's
  issuer, the key, and the forward's ordinal. A key copied from the caller therefore derives to the same key whether it
  travels in the property or on the context. A key the inner app would refuse is still sent as it came.
- **A caller with no identity still forwards no key**, as before, and a key `CallOptions.ModifyRequest` sets is still
  sent as it is, for every caller: the call chose it.
- **A forward that does not pass its context** (`ForwardAsync(inner)`) and a typed client's call send the property's
  key as it is. Neither knows a caller to derive from; the call chose the key.
- **Always, not only behind a shared service identity.** Deriving only when the upstream credential is not per caller
  needs a signal from the credential strategy that does not exist, and a credential can change between a request and
  its retry. A derived key costs a per-caller upstream nothing: it was already scoped to the caller.

The inner app's records are no longer under the client's key, so matching them to client keys by hand no longer works, as
for a context forward's derived key since #242. A retry that spans the upgrade is sent a different key from its first
attempt and runs again rather than replaying; no code or configuration changes.

## Consequences

- A client that sends a key can retry a create freely: it gets the first answer, and the change happens once.
- A double submit that races is answered from the winner's record, at the cost of one rerun's front half.
- A replay costs a key lookup on every opted-in request, one indexed read, before the unit of work.
- Blueprint owns a Marten document type for the first time; a consumer registers it with
  `AddMartenIdempotencyStore()` and its schema migrates with theirs.
- A request that succeeded but whose response was lost is replayed for 24 hours; after that the key is free and a
  retry does the work again.
- A replay is not byte-identical: links are regenerated against the current request's base URI, and a resource
  event's `SecureData` is not answered. Its data is what the first request returned, never the resource as it is now.
- A command that answers with a legacy `ResourceEvent` returns a `ResourceEventResult<T>` with its data before it
  can store a key.
- Only the pipeline's own save is held to the key. A save the handler makes before it commits on
  its own, so two requests at once with one key both make it, and a root that then fails leaves it. An opted-in
  operation is written with one save, the pipeline's, with its outside writes in outbox messages (see Context).
- The store is shaped for a Rebus inbox (a later piece under #199): a record with no content, scoped by handler, keyed
  by message id.

## Alternatives considered

- **Require the key on every opted-in operation**, as this ADR first decided. Rejected on 2026-12-03 (#213): turning
  the store on for a public API would break every client that sends no key, and those clients cannot be made to
  upgrade. Requiring it stays available as an explicit choice, per operation or per app.

- **Keep the key on the document the operation creates, per operation**, as an app can do by hand: store the key as a
  reference on the new document and look it up first, or in a column with a unique index, treating a refused insert as
  a repeat of the request that won. That needs no Blueprint change, and it would do for one create that makes one
  document and makes no outside calls. Rejected as the general answer:
  - It only fits an operation that creates exactly one document, which can carry the key and be read back as the
    answer. An update, a command that writes more than one document, or a result that is not the stored document has
    nowhere to put the key.
  - Each operation solves the hard parts again by hand, and hand-written copies drift apart:
    - Without a unique index, two requests at once can both create the document.
    - A changed request is not told from a repeat: the same key with a different body gets the first result
      silently, not a 422.
    - The key is not scoped to the caller.
    - For a refused insert to publish nothing, it must save outside the pipeline's unit of work, in a session and
      outbox of its own.
  - Nothing documents or checks it: no header in OpenAPI, no compile-time refusal of an unsafe use, and no startup check.

  The unique-index pattern is what this store does, made specific to one document. The store does it once, in the
  pipeline seams app code cannot reach: after authorisation and validation, before the unit of work begins, and in the
  same save as the change.
- **Derive ids and downstream keys from the request key**, so a handler's outside calls repeat safely (the first
  #203). Rejected with that direction (see Context): outside writes leave the API handler, so nothing in it needs a
  stable outside key.
- **Read the raw header in a module** instead of a property. Rejected at first: a gateway would drop it, and it could not
  be set by a typed client or a test without an HTTP request. Revisited by #242 for app-wide keys (see App-wide keys),
  which answers both: the context's forward sends the key on, and an in-process caller sets it on the context. A declared
  property stays, for an operation that forces its key or sets its own retention.
- **Have the operation name the header**, with `[FromHeader("Idempotency-Key")]` beside `[IdempotencyKey]`, as this ADR
  first decided. Rejected on 2026-12-03: every operation wrote the same header name, and a key bound from another
  header, the query or the body would be a different contract from the draft's. Blueprint binds the header itself and
  refuses any other binding (BPP011).
- **Opt in to sending keys from calls not handed the context per app** (#251), with
  `AddBlueprintApi(b => b.ForwardIdempotencyKeys())`, so every client called while the app serves a request sends one.
  Rejected for the per-client registration: an app chooses which upstreams receive keys, and a client that never sends
  one is not given the handler.
- **Opt app-wide keys in at compile time**, with an attribute on the app, so only an opted-in app's pipelines carry the
  steps. Rejected: Blueprint's other app-wide switches (`RequireIdempotencyKeys()`, the unit of work, the audit sink) are
  made on the registration and read by dormant generated code, and the dormant steps cost one flag check per request.
- **Bring the rerun with an app-wide key always**, as a declared key does. Rejected: it would rerun every eligible command
  of every app on a refused save, changing behaviour for an app that never opted in.
- **Refuse every resource event, and ask each command to return a result with stored content.** Rejected: most commands
  of a typical app return a resource event, so adopting the store would wait on rewriting them. Only a legacy
  `ResourceEvent` is refused, as it is never recorded.
- **Store a self-queried event's data with a second write after the self query.** Rejected: that write could fail on
  its own and leave a record without data.
- **Run the self query again on replay**, storing the self query in place of the data and adding the record before the
  self query's save, as #213 first did. Rejected on 2026-12-03, on review: it is not idempotent. A replay could differ
  from the first answer, returning different data, or fail if the resource had changed or been deleted since. A replay
  answers only with what was stored. (Self queries are gone since [Resource events carry their own data; self queries and nested execution are removed](2026-12-15-resource-events-carry-their-own-data.md); BPP012 still refuses a legacy event.)
- **Run without idempotency when no store is registered**, with a warning. Rejected: it fails silently on exactly the
  path the key exists to protect.
- **Hash the raw request body.** Simpler, but rejected: the body is not the whole request. A route or query value, such
  as the id in `PUT /widgets/{id}`, is bound into the operation but is not in the body, so two different requests with
  one key and one body would be taken for a repeat and the second answered with the first's result, not a 422. Blueprint
  also does not keep the body once bound, and a non-HTTP caller (an in-process execution, a test) has none. The cost of
  hashing the bound operation is one serialisation per request that sends a key; one that sends none pays nothing.
- **Store the response bytes and replay them raw.** Simpler, but links and `Location` would point at the first
  request's base URI, and there is no raw-replay path in the result executor.
- **Require `[RetryOn("db-concurrency-conflict")]` beside a stored key**, as BPP009 did until review of #216. Rejected on
  2026-12-03: this ADR first chose it so the rerun, which also answers the operation's other refused saves, stayed the
  author's statement ([Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)). But no stored key could go without it, so requiring it changed no behaviour; it only
  made every author write it and made the attribute read as a separate choice, which reviewers took it for. [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)'s
  refusals of the rerun still apply, as BPP009.
- **Scope a key by key alone, or allow anonymous operations.** Rejected: one caller could replay another's result.
- **Find opted-in operations by reflection at startup.** Rejected: the generated descriptor already carries such
  flags and works trimmed.
- **Recurring task (Hangfire) for clean-up.** Rejected: a dependency the Marten store does not otherwise need.
