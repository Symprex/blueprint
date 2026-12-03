# ADR 0003: Replaying a repeated request from an idempotency store

- **Status:** Accepted (2026-12-01)
- **Date:** 2026-12-01
- **Issues:** Symprex/blueprint#203, part of #199. Builds on #200 / #202 (ADR 0001).

## Context

A client request that starts work can be sent twice: a double submit, or a retry after a network error or a 5xx.
Without a key each send does the work again. Blueprint's client can already send an `Idempotency-Key` header
(`CallOptions.ModifyRequest`), but nothing on the server reads it, stores it or replays a result.

The first version of #203 also tried to make a handler's **outside calls** repeatable, with ids and downstream keys
derived from the request key. That direction was dropped on 2026-12-01 ("Our State First", agreed with barclayadam):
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
- an operation whose result cannot be stored and replayed (a file, stream, proxy or plain-text result).

### Failing hard

- An opted-in operation and **no `IIdempotencyStore` registered**: the host fails at startup, listing the operations,
  test hosts included. The first call throws too, for a host that skips hosted services. Running the handler without
  idempotency is never a fallback.
- **The key is optional unless forced** (decided 2026-12-03, #213). A public API, or the Import API, cannot make its older
  clients upgrade, so opting an operation in must not break a client that sends no key. A request without a key (null or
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
   before the save, so the record and the change commit together. Any other result records nothing, so a retry runs
   the handler again.

A replay returns before the steps after the save, so it does not repeat the outbox commit, the audit or the background
task flush. It also skips resource expansion, so the generator refuses `[IdempotencyKey]` on a result with expandable
properties, as it does on a `Results<>` union of different content types, whose content could not be read back as one
type.

An expired record is treated as absent. A **concurrent duplicate** finds no record, runs, and clashes on the insert: a
refused save, which the key's `db-concurrency-conflict` rerun repeats in a fresh scope, and the rerun finds the winner's
record and replays it. A **nested** execution ignores the key, as it ignores `[RetryOn]`: its root owns the save.

### Resource events (#213, decided 2026-12-03)

Most Signature365 commands answer with a resource event, so the store first refused them (BPP012) and now replays them.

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
  data has no declared type, and a resource with `Expandable<T>` properties, which a replay would leave unexpanded.

Considered and rejected: storing the data with a second write after the self query (above); keeping the refusal and
asking each command to move to a stored-content result (it would block every Signature365 adoption on a rewrite of 289
commands).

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
  operation is written with one save, the pipeline's, as "Our State First" already asks.
- The store is shaped for a Rebus inbox (a later piece under #199): a record with no content, scoped by handler, keyed
  by message id.

## Alternatives considered

- **Require the key on every opted-in operation**, as this ADR first decided. Rejected on 2026-12-03 (#213): turning
  the store on for a public API, or the Import API, would break every client that sends no key, and those clients cannot
  be made to upgrade. Requiring it stays available as an explicit choice, per operation or per app.

- **Keep the key on the document the operation creates, per operation**, as Signature365 already does by hand. Its
  tenant signup stores the key as a reference on the new tenant and looks it up first. Its survey responses store it
  in a column with a unique index, and treat a refused insert as a repeat of the response that won. That needs no
  Blueprint change, and it would do for one create that makes one document and makes no outside calls, as Signature365
  #8019's quote does once "Our State First" moves its Chargebee writes into outbox messages. Rejected as the general
  answer:
  - It only fits an operation that creates exactly one document, which can carry the key and be read back as the
    answer. An update, a command that writes more than one document, or a result that is not the stored document has
    nowhere to put the key.
  - Each operation solves the hard parts again by hand, and Signature365's two copies differ:
    - The tenant signup has no unique index, so two signups at once can both create a tenant.
    - Neither tells a changed request from a repeat: the same key with a different body gets the first result
      silently, not a 422.
    - Neither scopes the key to the caller.
    - The survey pattern saves outside the pipeline's unit of work, in a session and outbox of its own, so that a
      refused insert publishes nothing.
  - Nothing documents or checks it: no required header in OpenAPI, no compile-time refusal of an unsafe use, and no
    startup check.

  Signature365's survey pattern is what this store does, made specific to one document. The store does it once, in the
  pipeline seams app code cannot reach: after authorisation and validation, before the unit of work begins, and in the
  same save as the change.
- **Derive ids and downstream keys from the request key**, so a handler's outside calls repeat safely (the first
  #203). Rejected by "Our State First": outside writes leave the API handler, so nothing in it needs a stable outside
  key.
- **Read the raw header in a module** instead of a property. Rejected: a gateway would drop it, and it could not be
  set by a typed client or a test without an HTTP request.
- **Run without idempotency when no store is registered**, with a warning. Rejected: it fails silently on exactly the
  path the key exists to protect.
- **Hash the raw request body.** Rejected: Blueprint does not keep it once bound, and a non-HTTP caller has none.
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
