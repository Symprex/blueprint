# An inbox drops a redelivered Rebus message

Status: Accepted, 2026-12-02

Amended 2026-12-08: the inbox has a store of its own, `IMessageInbox`, which an app opts into, rather than reusing the
idempotency store.

Amended 2026-12-17: [Resource events carry their own data](2026-12-15-resource-events-carry-their-own-data.md) removed
nested executions and resource-event self queries, so the inbox has no nested case and a resource event commits in the
one save.

**Decision:** We will look each received Rebus message up in an opt-in inbox before its handler runs, acknowledge and
drop it if its first delivery committed, and otherwise record its id in the handler's own unit of work, so the record
commits with the handler's change or not at all.

## Context

Rebus delivers at least once. A message is redelivered when its handler or save fails (an app typically allows a few
attempts, then sends it to the error queue), when a worker dies before it acknowledges, when a transport's lease runs out,
when an outbox sends a message twice after a crash, and when someone replays the error queue. Nothing de-duplicates a
received message, so each redelivery runs its handler again.

An app can keep its API handlers to its own state: they record intent as documents and make no third-party writes, which
happen instead in Rebus message handlers, sent through the outbox in the same commit. Then the handlers that make the
outside calls are exactly the ones that run again on a redelivery.

[Replaying a repeated request from an idempotency store](2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md)
gives an app an optional `IIdempotencyStore` whose record commits atomically with the operation's unit of work save. Its
records answer a repeated request with the response it was first given, so they carry a status, headers, content and a
request hash. An inbox needs none of that.

## Decision

### A store of its own, keyed by message id and queue

The inbox will have its own narrow store, `IMessageInbox` (in `Blueprint.Messaging`, beside `IMessageOutbox`), independent
of `IIdempotencyStore`. It does two things: say whether a live entry records a message as handled, and queue an entry for
the scope's unit of work save to write. An entry, `MessageInboxEntry`, is an id, when the handler succeeded, and when it
expires; it stores no result, because a redelivery is acknowledged and dropped, never answered. `AddMartenMessageInbox()`
registers the Marten one, whose entries are documents of their own in the app's database, and `AddInMemoryMessageInbox()`
(Blueprint.Testing) an in-memory one. An app may register an inbox, an idempotency store, both or neither.

The entry's id joins two parts, each with its `%` and `/` escaped:

| Part | Value | Why |
| --- | --- | --- |
| queue | the receiving queue's address | One id delivered to several queues, as a published event is to each subscriber, is handled once by **each** (Wolverine's `MessageIdentity.IdAndDestination`). `AddBlueprintRebus` reads it from the transport. |
| message key | the `rbs2-msg-id` header with its `%` and `#` escaped, plus `#defer-{n}` when `rbs2-defer-count` is set | Rebus keeps the id when it redelivers, defers or forwards a message, and an outbox keeps it when it sends. A deferral is the handler asking to be run again, so a deferred copy is a new key. Escaped, no message id can end in what a deferred copy adds: `order#defer-1` and the copy of `order` deferred once are different keys. |

Each entry belongs to the session's tenant: an operation message's tenant is resolved before the lookup; a plain handler's
session is untenanted, as it always was. The Marten document is conjoined, with its expiry in an indexed column, as the
idempotency record's is.

Keyed by queue rather than by handler name, adding or renaming a handler does not reset the inbox, and the handlers of one
delivery, which share one transaction, share one entry.

### Eager lookup, then an insert that clashes

Before the handler runs, the id will be looked up; a live record means the delivery is **acknowledged and dropped** with
no handler work and nothing saved. Otherwise, once the handler has **succeeded** and straight before the save that commits
its change, a record is **inserted** into the handler's own unit of work and commits with that change, or not at all. So
a delivery whose handler or save fails records nothing, and its retry runs.

Not before the handler: a save the handler makes itself would commit a record added earlier, and a failure after it would
leave the retry dropped with the work unfinished.

Nor will a delivery be recorded whose handler defers or forwards the message it is handling (through the `IBus` that
`AddBlueprintRebus` registers). That copy is sent after the save and outside any outbox, so a committed record could outlive
a copy that was never sent, and the redelivery would be dropped with nothing left to do the work. Unrecorded, a redelivery
runs the handler again, as it would with no inbox; the deferred copy is a delivery, and a record, of its own. A
`[RetryOn]` attempt that asks for a copy leaves the delivery unrecorded even if a rerun does not, which only means a
redelivery runs again. Making the copy atomic with the record, an outbox for the copy, was the alternative; it is not
needed when nothing is recorded.

Nor will a delivery be recorded whose scope holds background tasks not yet dispatched: they are dispatched after the save
(a Hangfire enqueue, say), so a dispatch that failed then would leave the retry dropped and the tasks lost. The scheduler
says whether it holds any through `IBackgroundTaskBuffer`, which Blueprint's `BackgroundTaskScheduler` implements; one
that does not is taken to hold some. Likewise an `IMessageOutbox`, which the generated pipeline commits after the save: a
delivery is not recorded while it may hold messages (`IMessageOutboxBuffer`; one that cannot say is taken to hold some).

Eager, as Wolverine's `IdempotencyStyle.Eager`, because the duplicate must never reach the handler: a message handler is
where the outside call is. Insert-clash alone would run the handler and only then refuse the save, which repeats the
outside call and fails the delivery rather than acknowledging it. The insert stays as the guard for the race the lookup
cannot see: two deliveries of one message at once both find nothing and both run, and the second's save clashes with the
first's record, a `ConcurrencyConflictException`. `[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]` reruns it in a fresh
scope, or without it Rebus retries the delivery, and either way the rerun finds the record and is dropped. Both handlers
ran in that race, so their outside calls still need keys (see [The limit](#the-limit-an-outside-call-made-before-a-crash)).

### Where it runs

- **An operation delivered as a message:** the generated pipeline will look the message up in the Validation step that
  opens the Rebus transaction scope and enlists the outbox, straight after the enlistment and before the handler: after
  the tenant is resolved and the operation authorised and validated, after the unit of work began, and in each `[RetryOn]`
  attempt's own scope. It adds the record in a PostExecution step of its own (`RebusInboxRecordModule`, a Core module),
  when the handler's result succeeded and before the pipeline's one save of the change. A dropped delivery returns
  `RebusInbox.Dropped` (no result) before the handler, so nothing is saved, sent, audited or flushed, and
  `BlueprintApiActivator` returns normally, so Rebus acknowledges it. It applies only to the operation that **is** the
  message being handled, not another operation a handler executes.
- **Plain `IHandleMessages<T>`:** `BlueprintApiActivator` will look it up once per transaction, after the enlistments and
  before any handler runs. The record is added in the transaction's first commit callback, which runs only when every
  handler has succeeded, straight before the activator saves the scope's unit of work there. A dropped delivery gets one
  handler that does nothing, as Rebus fails a delivery that has no handler, and its commit callback saves and releases
  nothing: a save that failed there would fail a delivery already handled.

### Opt in per app, opt out per handler

An app will opt in by registering an `IMessageInbox`. Registering an idempotency store, for repeated HTTP requests, does
not turn it on. Once registered, the inbox is on for every message of the app that also registers an `IUnitOfWork`, in a
transaction an outbox is enlisted in: an `IRebusTransactionEnlistment` ran for it, which is that seam's purpose. There
what the handler sends, and what is published during the save, is written with the save. Without one, sends go to the
transport only after the save has committed the record, and a send that then failed would leave the retry dropped and the
message lost, so the inbox is off and a redelivery runs as before. This is the shape the inbox is for: API handlers change
our own state, and the outside calls happen in message handlers, sent through the outbox in the same commit. An app with
no inbox registered has none. `[NoRebusInbox]`, named after `[NoRebusTransaction]`, takes out:

- an operation, at compile time;
- a plain handler, or a message type: a delivery is out when its message type or **any** of the handlers resolved for it
  carries it, since they share one transaction and one record.

Use it only for a handler that is safe, and meant, to run again for the same message.

An operation with `[DoNotSaveChanges]` has no inbox: no save would write its record.

### Retention

`RebusInboxOptions.Retention` will be **7 days** by default and configurable, so an id outlasts Rebus's own retries and a
replay from the error queue. Non-positive fails the delivery. The Marten inbox's hosted clean-up
(`ExpiredMessageInboxEntryCleanupService`, configured by `ExpiredMessageInboxEntryCleanupOptions`) deletes expired entries
hourly, in every tenant; an expired entry is treated as absent, and the inbox replaces it.

### Interplay

- **`[RetryOn]`
  ([Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md)):** each
  attempt looks up and records in its own scope. A refused save from the inbox race is rerun and dropped, as above. A
  `[RetryOn("transient-db")]` rerun after a commit that landed finds the record and is dropped too. An operation with an
  `[IdempotencyKey]` property, in an app that registers both stores, gets the `db-concurrency-conflict` rerun without
  naming it, so the inbox race is settled the same way there, a missing key included.
- **Rebus's own retries:** a failed delivery committed nothing, so its retry runs. Second-level retries dispatch in the
  same transaction, where the record is already added, so the activator adds it once.
- **Resource events:** an operation answering with a resource event carries its data in the result
  ([Resource events carry their own data](2026-12-15-resource-events-carry-their-own-data.md)), so its change, its inbox
  record and its outbox rows commit in the one save, and a dropped redelivery answers with nothing. An inbox record has no
  resource event: it says only that the message was handled.
- **`[NoRebusTransaction]`:** it opens no Rebus transaction of its own, so no outbox is enlisted for it, and it is not in
  the inbox: the generator renders no inbox step, and its redeliveries run as before.
- **A deferral of Blueprint's own (not built):** Rebus's own `Defer`, through `IncomingMessageAwareBus`, is covered by the
  defer count in the key. A deferral Blueprint adds later must give the copy it schedules a key the first delivery did not
  record, as Rebus's defer count does, or the inbox drops it.

### The limit: an outside call made before a crash

The inbox records a delivery only when it commits. An outside call made before a crash, or before a save that failed,
was made, but nothing records it, so the retry makes it again. So does the losing handler in the race above. Outside steps
therefore still send a key derived from the message id, the same on every attempt, and look up before they create where
the API has no keys.

Nor can it see work queued after the record is added. The checks for undispatched background tasks and outbox messages
run when the record is added, straight before the save, so a task or outbox message queued later is dispatched after the
commit, unseen, and a failed dispatch would leave the retry dropped. That is work queued by a session listener of the
app's own while the save runs, or by a resource expander (expansion runs after the save). Nothing in Blueprint queues work
in either place. An app whose code does should write that work through its outbox, in the save's transaction, or mark the
message `[NoRebusInbox]`.

## Consequences

- Good, because a redelivered message no longer runs its handler again once its first delivery committed.
- Good, because inbox entries have a table and clean-up of their own, apart from the idempotency records, so either can
  change its storage without the other.
- Good, because a replay of the error queue for a message that **did** commit is dropped; replaying one on purpose means
  sending it with a new id, or `[NoRebusInbox]`.
- Bad, because every delivery of an app with an inbox costs one indexed read and one insert, in the transaction it already
  has.
- Bad, because an app that configures Rebus with `BlueprintApiActivator` itself, rather than `AddBlueprintRebus`, has to
  set `BlueprintApiActivator.InputQueueAddress`, or all its queues key their records under `unknown`.
- Bad, because outside calls still need keys derived from the message id: the inbox cannot cover a call made before a
  crash.

## Alternatives considered

- **Insert-clash only** (no lookup): the handler, and its outside call, runs before the clash, and the clash fails the
  delivery into the error queue rather than acknowledging it.
- **Scope by handler name**, as the idempotency-store ADR first sketched: a renamed or added handler resets the inbox, and
  a delivery's several handlers share one transaction anyway.
- **Key by message id alone:** an event published to several subscribers sharing one database would be handled by the
  first only.
- **Reuse the idempotency store**, scoped `rebus-inbox`: the two have different storage needs (an inbox stores no result),
  and registering a store for HTTP idempotency keys would silently turn message de-duplication on for every handler of the
  app.
- **Rebus's idempotent sagas** (`EnableIdempotentSagas`): only for sagas, and they keep outgoing messages in saga data.
- **Opt in per handler:** every handler that makes an outside call needs it, so forgetting one is the likely mistake. An
  app opts in once by registering an inbox, and the per-handler opt-out is the deliberate statement.
- **Record without an outbox, or keep `[NoRebusTransaction]` in the inbox:** with no outbox the handler's sends reach the
  transport only after the save has committed the record, so a send that failed then would leave the retry dropped and the
  message lost. Persisting those sends atomically with the record is what an outbox is, so the inbox requires one.

## References

- Symprex/blueprint#206: the transactional Rebus inbox; part of #199.
- Symprex/blueprint#239: the pull request that builds it.
- Symprex/blueprint#203 and #216: the idempotency store this builds on.
- Symprex/blueprint#202 and #215: `[RetryOn]`; #216 gives an `[IdempotencyKey]` operation the implied
  `db-concurrency-conflict` rerun.
- Symprex/blueprint#33: a deferral of Blueprint's own, not built.
- Symprex/blueprint#275 and #277: removed self queries and nested operations (the 2026-12-17 amendment).
