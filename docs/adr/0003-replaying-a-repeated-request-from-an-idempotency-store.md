# ADR 0003: Replaying a repeated request from an idempotency store

- **Status:** Accepted (2026-12-01)
- **Date:** 2026-12-01
- **Issues:** Symprex/blueprint#203 and #213 (resource events), part of #199. Builds on #200 / #202 (ADR 0001).

## Context

A client request that starts work can be sent twice: a double submit, or a retry after a network error or a 5xx.
Without a key each send does the work again. Blueprint's client can already send an `Idempotency-Key` header
(`CallOptions.ModifyRequest`), but nothing on the server reads it, stores it or replays a result.

The first version of #203 also tried to make a handler's **outside calls** repeatable, with ids and downstream keys
derived from the request key. That direction was dropped on 2026-12-01 (agreed with barclayadam):
an API handler makes no third-party writes; it changes our own state, and outside writes go through the outbox to
message handlers keyed by message id. So this store is about one thing: **a repeated request gets the first request's
answer, and its change is committed once.**

ADR 0001 already gives the concurrency half: an operation marked `[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]`
(`[RetryOn("db-concurrency-conflict")]`, named `[RetryOnConflict]` when ADR 0001 was written) is rerun in a fresh scope and unit of work when its save is refused
because another request wrote first.

## Decision

### Opting in

An operation opts in by declaring **one string property marked `[IdempotencyKey]`**, bound from the
`Idempotency-Key` header (`[FromHeader("Idempotency-Key")]`). Being a property, the key travels through `[Expose]`
gateways and typed clients like any other header-bound property. The key is stored **where the work commits**: an
`[Expose]` forwarder carries the property and forwards the header, but is not itself opted in and needs no store.

The generator marks the operation's descriptor as idempotent, as it marks `AnonymousAccessAllowed`. A stored key
**brings the `db-concurrency-conflict` rerun with it** (ADR 0001): a concurrent duplicate needs the rerun to replay the
winner, so the pipeline adds it after any policies the operation's own `[RetryOn]` names, and one the operation names
itself keeps its `Times` (decided 2026-12-03, on review of #216). A key the operation only forwards (`Forwarded = true`)
stores nothing and brings no rerun. The generator refuses at compile time:

- `[IdempotencyKey]` on an operation that cannot be rerun (BPP009): ADR 0001's own refusals of the rerun
  (`[DoNotSaveChanges]`, `[NoRebusTransaction]`, streams, background tasks);
- `[IdempotencyKey]` on an `[AllowAnonymous]` operation — with no caller, the scope cannot keep one client from
  replaying another's result;
- more than one `[IdempotencyKey]` property, or one that is not a string;
- an operation whose result cannot be stored and replayed (BPP012): a file, stream, proxy or plain-text result, a
  resource event with no declared resource type, content with `Expandable<T>` properties, or a `Results<>` union of
  more than one content type.

### Failing hard

- An opted-in operation and **no `IIdempotencyStore` registered**: the host fails at startup, listing the operations,
  test hosts included. The first call throws too, for a host that skips hosted services. Running the handler without
  idempotency is never a fallback.
- **The key is optional unless forced** (decided 2026-12-03, #213). A public API cannot make its older clients upgrade, so opting an operation in must not break a client that sends no key. A request without a key (null or
  empty) runs as it would without the store: nothing is looked up or recorded, and a rerun simply runs it again. Forcing is a separate, explicit choice, per operation with `[IdempotencyKey(Required = true)]` or per app with
  `RequireIdempotencyKeys()`, both of which set `ApiOperationDescriptor.IdempotencyKeyForced`; a forced key that is missing
  is a **400**, and its OpenAPI header is `required`. A key of only whitespace, or over 255 characters, is a **400** either way,
  so the 400 is listed for every operation with a key.

### The store

`IIdempotencyStore`, in `Blueprint.Persistence`, is optional; an app with no idempotent operations registers nothing.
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
| `Id` | `{scope}/{caller}/{key}`, with `%` and `/` escaped in each part so no two parts can run together. The scope is the operation's name; a later Rebus inbox uses the handler's name and the message id as the key. |
| tenant | From the session's conjoined tenancy, not the id. So the key is scoped to **operation + caller + tenant**. |
| `RequestHash` | SHA-256 of the bound operation, serialised with the app's JSON context, leaving out the `[IdempotencyKey]` property, properties bound from the caller's auth context, and system properties such as a `CancellationToken`. The raw body is not kept by Blueprint; the bound operation is, and survives reruns. |
| `StatusCode`, `Headers` | What the result set. |
| `Content` | The result's content as JSON, read back as the operation's declared result type. Absent for a record that only says "processed" (the inbox's shape). |
| `ResourceEvent` | For a resource event's result (#213): its kind, event id, change type, resource id, the metadata and changed values its handler gave it, its correlation id, and its self query (as JSON with its operation type's full name) when its data was not given. Never its `SecureData`. Absent for any other result, and for the inbox. |
| `CreatedAt`, `ExpiresAt` | `ExpiresAt` is indexed, for the clean-up. 24 hours by default, settable per operation. |

### The pipeline

After authorisation (the caller is known) and validation, before the unit of work begins:

1. no key (null or empty) → run as without the store, unless the key is forced → 400; a key of only whitespace or over
   255 characters → 400;
2. a live record for scope + caller + key in the tenant:
   - same `RequestHash` → **replay**: rebuild the result from the record, regenerate its links against the current request's base
     URI, restore its status code (and, for a 200, the headers the result set), add `Idempotent-Replayed: true`, and return without running
     the handler or beginning the unit of work;
   - different `RequestHash` → **422**;
3. no live record → run the handler; on a successful result with a status below 400, add the record to the store
   before the save (before the self query's save, for a self-queried resource event), so the record and the change
   commit together. Any other result records nothing, so a retry runs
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
session is also discarded with its scope. A **nested** execution ignores the key, as it ignores `[RetryOn]`: its root owns the save.

### Resource events (#213)

Most commands of a typical app answer with a resource event, so the store records and replays resource events as it does
any other result, with these differences.

- **The record is added before the self query's save.** A self-queried event (a legacy `ResourceEvent` with a self query,
  or a `DeferredResourceEventResult<T>`) saves the unit of work before its self query runs, so the query can read the
  change. A record added at the usual place, after that, would be written by a later save, apart from the change: a
  concurrent duplicate's change would commit before its record clashed. For such an operation the generator adds the record
  as the handler returns, so the self query's save writes the record and the change together, and refuses both.
- **A self-queried event's data is not stored; a replay runs the self query again.** The data does not exist when the
  record must be written. Storing it would take a second write after the self query, which could fail on its own and
  leave records without data anyway. And the self query means the resource as it is now, which is what a `GET` of the
  event's `Location` answers. A replay runs it as the first answer did (the app's executor, authorisation skipped, best
  effort) with nothing to save first. An event whose handler gave its data has that data stored as the record's content.
- **`SecureData` is never stored.** It is the event's bag for what must not be kept; a replay answers without it.
- **A replay rebuilds the event**, regenerating its links, `href` and a created event's `Location`. A legacy event is
  stamped again with the replaying request's caller and request metadata, and nothing is audited.
- **BPP012 refuses only what a replay cannot read back:** a non-generic `ResourceEventResult` or `ResourceEvent`, whose
  data has no declared type, and a resource with `Expandable<T>` properties, which a replay would leave unexpanded
  (#243 explores replaying those).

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
  `[AllowAnonymous]`, and has a result a record can hold (BPP012's rules). It also declares no `[IdempotencyKey]` of its
  own, stored or `Forwarded`, and is not an `[Expose]` gateway or a declared forward, which carry the key on rather than
  store it. **An ineligible command is skipped, not refused**: an opted-in app builds with all of its existing commands, and
  one that cannot be replayed runs as before. `UseIdempotencyKeys()` sets `AppWideIdempotencyKey` and
  `IdempotencyStoreRequired` on the app's eligible commands as the app is made, so the startup check lists them when no
  store is registered.
- **The key is read from the request, not a property**: `ApiOperationContext.IdempotencyKey` when the caller set it (an
  in-process execution, a test), else the request's `Idempotency-Key` header, its first value, read as a declared key is,
  its quoted Structured Field String form included. A nested execution ignores it, as it ignores a declared key.
- **The steps are generated for every eligible command, and dormant** unless its descriptor says the app opted in. The
  lookup, the replay, the 422 and the record are a declared key's; the request hash leaves out no key property, as there is none, and the retention is the store-wide one.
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
  `Idempotency-Key` header) as the outgoing request's `Idempotency-Key`, unless the inner operation's own key property, or
  `CallOptions.ModifyRequest`, already set one. It does so whether or not either app opted in: the gateway cannot know
  whether the inner app did, a header the inner operation does not read changes nothing, and the gateway stores nothing.
  A forward that does not pass its context sets the header itself, with `CallOptions.ModifyRequest`.
- **OpenAPI** documents, for every opted-in eligible command, the `Idempotency-Key` header (optional unless forced, 1 to
  255 characters) and the 400 and 422, as it does a declared key's. A command the app did not cover gets neither.
- **Resource events** are recorded and replayed as for a declared key (#213). A command whose event loads its data
  with a self query after the save (a `DeferredResourceEventResult<T>`, a legacy `ResourceEvent`) is skipped, as BPP012
  refuses a declared key on it: the record that save writes cannot hold the data.
- **The Rebus inbox** (#239) is unaffected: it keys a delivered message by its message id under its own scope
  (`rebus-inbox`), and a delivered command has no request header, so its app-wide key is dormant.

This answers the two objections that first rejected reading the raw header (see Alternatives): a gateway no longer drops
the key, as the forward sends it on with no property to copy, and an in-process caller or a test sets it on the context with
no HTTP request. A typed client sends it as any header, with `CallOptions.ModifyRequest`.

## Consequences

- A client that sends a key can retry a create freely: it gets the first answer, and the change happens once.
- A double submit that races is answered from the winner's record, at the cost of one rerun's front half.
- A replay costs a key lookup on every opted-in request, one indexed read, before the unit of work.
- Blueprint owns a Marten document type for the first time; a consumer registers it with
  `AddMartenIdempotencyStore()` and its schema migrates with theirs.
- A request that succeeded but whose response was lost is replayed for 24 hours; after that the key is free and a
  retry does the work again.
- A replay is not byte-identical: links are regenerated against the current request's base URI. A self-queried
  resource event's data is loaded again, so it is the resource as it is now, and its `SecureData` is not answered.
- Only the pipeline's own save is held to the key. A save the handler or a nested command makes before it commits on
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
- **Opt app-wide keys in at compile time**, with an attribute on the app, so only an opted-in app's pipelines carry the
  steps. Rejected: Blueprint's other app-wide switches (`RequireIdempotencyKeys()`, the unit of work, the audit sink) are
  made on the registration and read by dormant generated code, and the dormant steps cost one flag check per request.
- **Bring the rerun with an app-wide key always**, as a declared key does. Rejected: it would rerun every eligible command
  of every app on a refused save, changing behaviour for an app that never opted in.
- **Refuse resource events, and ask each command to return a result with stored content.** Rejected: most commands of
  a typical app return a resource event, so adopting the store would wait on rewriting them.
- **Store a self-queried event's data with a second write after the self query.** Rejected: that write could fail on
  its own and leave a record without data, and a replay that runs the self query again answers what a `GET` of the
  event's `Location` would.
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
  author's statement (ADR 0001). But no stored key could go without it, so requiring it changed no behaviour; it only
  made every author write it and made the attribute read as a separate choice, which reviewers took it for. ADR 0001's
  refusals of the rerun still apply, as BPP009.
- **Scope a key by key alone, or allow anonymous operations.** Rejected: one caller could replay another's result.
- **Find opted-in operations by reflection at startup.** Rejected: the generated descriptor already carries such
  flags and works trimmed.
- **Recurring task (Hangfire) for clean-up.** Rejected: a dependency the Marten store does not otherwise need.
