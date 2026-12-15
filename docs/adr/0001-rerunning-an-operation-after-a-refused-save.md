# ADR 0001: Rerunning an operation after a refused save

- **Status:** Accepted (2026-11-27)
- **Date:** 2026-11-27
- **Issues:** Symprex/blueprint#200, part of #199. Builds on #197 / #198. Amended by #205, #220 and #270.

## Context

#198 turns a unit of work save that the store refuses because another request wrote first
(`ConcurrencyException`, `DocumentAlreadyExistsException`) into `ConcurrencyConflictException`, answered with the
operation's `[ConcurrencyConflictError]` 409. The save runs after the handler has returned, so a find-or-create handler
(Signature365's *Ensure organisation for a HubSpot company*) never sees the clash and cannot return the winner.
Today such handlers save part-way, in a session of their own, to catch it.

Rerunning the operation fixes that with no special code: the rerun's lookup finds the winner. But a rerun is only
safe if everything the refused attempt did is either thrown away or repeatable. This ADR sets out, from the code as
it is, what each kind of side effect does on a rerun, and what Blueprint enforces rather than documents.

The generated pipeline, for an operation that saves (no `[DoNotSaveChanges]`), runs in this order inside one
`ExecuteCoreAsync` call (`UnitOfWorkModule`, `RebusTransactionModule`, `MessageOutboxModule`, `AuditingModule`,
`BackgroundTaskFlushModule`):

1. tenant, population, user context, authorisation, validation;
2. `BeginUnitOfWorkAsync`;
3. `using var rebusTransactionScope = new RebusTransactionScope()` (when Rebus is registered, the operation has no
   `[NoRebusTransaction]` and the context is not nested), enlisted when a unit of work is registered;
4. the handler;
5. a resource event's self query, which saves first (`ResolveResourceEventSelfQueryAsync`);
6. `SaveUnitOfWorkAsync` — **the refusal is thrown here, or at step 5**;
7. `CommitMessageOutboxAsync`, `FlushBackgroundTasksAsync`;
8. `rebusTransactionScope.CompleteAsync()`;
9. after the pipeline returns, the audit sink, called by the completion observer `AddBlueprintApi` registers, applying when an `IAuditSink` is registered (since #241; before it, it was at step 7).

Steps 7 and 8 are success-guarded: a refused save throws past them.

## Decision

### The rerun

The policy is named, by a string: `[RetryOn("db-concurrency-conflict")]` (`RetryOnAttribute.DbConcurrencyConflict`). It was
`[RetryOnConflict(n)]` until it was renamed before its first release (decision Q2 of the "Our State First" plan), so
that a registry of named policies can add more names later without changing the attribute. #205 built that registry:
`"db-concurrency-conflict"` is one built-in policy among others, and the rest of this section describes it as the policy
the attribute was first made for (see *Named retry policies* below for the others).
An operation opts in with **`[RetryOn("db-concurrency-conflict", Times = n)]`** (`Times` defaults to 1, at most 5). When an attempt throws the refused
save's problem (an `ApiException` whose inner exception is `ConcurrencyConflictException`, from step 5 or 6), or
returns it as its result (a handler handing on a nested command's refused save, which the nested shell returned as an
`UnhandledExceptionResult`), Blueprint:

1. disposes the refused attempt's scope, which rolls back any transaction its unit of work still holds, then creates a
   **fresh DI scope** from the operation's `IServiceScopeFactory` and points the context's `ServiceProvider` at it;
2. runs the **whole** generated pipeline body again in it — tenant and user context included, since they are read
   from the scope — on the same `ApiOperationContext` and operation instance. The context's user authorisation context
   is put back to what the host gave it, so the rerun loads the user's again rather than keep the refused attempt's;
3. after the last rerun is refused too, lets the refusal through, so the answer is #198's 409.

**Every attempt runs in a scope of its own**, the first included, never in the host's (the HTTP request's, the Rebus
message's). Blueprint cannot dispose the host's scope, so a first attempt run in it would keep its unit of work open
until the host finished: a unit of work over a relational session, which opens its transaction in `BeginAsync` and
leaves the rollback to disposal, would hold the refused attempt's locks while the rerun ran and could block it. The
last attempt's scope stays the context's until the host is done with the result: registered with
`HttpResponse.RegisterForDisposeAsync` when there is an `HttpContext`, otherwise disposed, and the host's provider
restored, when the pipeline returns or, when completion observers are told of the operation (the audit sink's among
them), once the executor shell has told them, so they see the services the handler had (#241). A context whose provider
has no `IServiceScopeFactory` runs once, in the host's scope, and is not rerun.

Only a **root** execution is rerun. A nested execution (`context.IsNested`) lets the refusal through to its root,
whose scope and unit of work it shares: rerunning just the nested part would rerun it against a session the root
has already written to. A cancelled operation is not rerun.

### What each side effect does on a rerun

| Side effect | What happens to the refused attempt's | Why (code) | Blueprint |
| --- | --- | --- | --- |
| **Store writes** in the unit of work | Discarded | `MartenUnitOfWork.SaveChangesAsync` is one transaction; the refusal rolls it back. The rerun gets a fresh session from the fresh scope, with none of the refused attempt's tracked documents. | Enforced: fresh scope. |
| **Writes a handler saved part-way** (its own `SaveChangesAsync`, or a nested command's save on the shared session) | **Kept** — committed before the refusal | A nested command saves its root's session (`UnitOfWorkModule.IsSkippedWhenNested` is false for commands). | Documented. The rerun must tolerate them, as a find-or-create does by finding them. |
| **Outbox: Rebus sends and publishes** (`IBus`, inside the pipeline's `RebusTransactionScope`) | Discarded | The scope is `using`-declared inside the attempt and is completed only at step 8; a refusal disposes it uncompleted, and Rebus drops its outgoing messages. The ambient context is set inside the async attempt, so it does not leak to the rerun. | Enforced: the generator refuses `[RetryOn]` with `[NoRebusTransaction]`, where sends join the host's transaction and survive the refusal. |
| **A deferred or forwarded copy of the message being handled** (`bus.Advanced.TransportMessage.Defer` / `Forward`) | Discarded | `IncomingMessageAwareBus` sends the copy in the received message's transaction, past the pipeline's scope, and a rerun commits that transaction. In an attempt (`RetryAttempt.IsRunning`) it holds the copy back until the attempt's own Rebus transaction commits, so a failed attempt's copy is never sent. | Enforced: `RebusIncomingMessageIntegrationTests`. |
| **Outbox rows a drain writes into the session** (`AddBlueprintOutboxListener`) | Discarded | Written during the refused save, in its transaction. | Enforced by the store transaction. |
| **`IMessageOutbox`** (`MessageOutboxModule`) | Discarded | `CommitAsync` is success-guarded after the save; the contract says an uncommitted outbox discards on dispose. It is scoped, so the rerun gets an empty one. | Enforced: fresh scope. Documented: an `IMessageOutbox` must be scoped (as `IMessageOutbox`'s docs already say). |
| **Domain events** (`DomainEventDispatchingSessionListener`, `OutboxPublishingSessionListener`) | In-process handlers **ran**; their store writes and bus publishes are discarded as above | They run in `BeforeSaveChangesAsync`, inside the refused save. | Documented: an in-process domain event handler is part of the operation for this rule; its outside calls repeat (below). |
| **Background tasks** (`BackgroundTaskFlushModule`) | Discarded | `BackgroundTaskScheduler` buffers per scope and dispatches in `RunNowAsync`, success-guarded after the save. Blueprint registers it scoped. | Enforced: fresh scope. Documented: a custom scheduler must be scoped. |
| **Audit** (`AuditingModule`, resource event audit) | Not written | The operation's own `IAuditSink` record is written by a completion observer once the pipeline has returned, for the result the attempt's commit point marked (`AuditingModule`, after the save and the outbox commit, where it has them), or for a success; the retry wrapper clears the mark before each attempt. The `IResourceEventAuditSink` entry is a pipeline step at the commit point. A refusal reaches none of them; the attempt that commits is audited once. | Enforced by the pipeline order. |
| **Nested operations' Rebus sends** | Discarded | A nested execution opens no Rebus scope of its own (`RebusTransactionModule`, for every kind of operation since #204: a nested command used to open and complete one), so its sends join the attempt's, which the refusal disposes uncompleted. | Enforced: the attempt's Rebus scope (ADR 0002). |
| **What a nested operation used to commit when it returned**: the shared `IMessageOutbox`, the shared background tasks, its own audit record | Discarded | Since #204 a nested execution commits none of them: it leaves the outbox commit and the task flush to its root's own steps, which run after the root's save, and a refusal disposes them with the attempt; the retry wrapper clears what was left before each attempt. It writes no audit record at all: it is part of its root's execution, which is audited (#241). | Enforced: ADR 0002. A nested command's messages follow the root, not its part-way save. |
| **Direct outside calls** (HTTP, Chargebee, email, anything not through the above) | **Repeated** | Nothing Blueprint holds can take them back. | Documented, with the rule below. Not detectable at compile time in general. |

### The rule for outside calls

`[RetryOn("db-concurrency-conflict")]` is the author's statement that the handler is safe to run again. A handler that calls outside
directly is safe only if every such call is **idempotent across reruns**:

- it carries an idempotency key that is **the same on every rerun** of the operation, and
- the rerun sends **the same request**.

Chargebee is the case in hand: its `chargebee-idempotency-key` lasts 30 minutes, answers a repeat whose body differs
with a 422, replays a cached 5xx, and does not cover the estimate APIs. So a rerun that recomputes a body (a new
timestamp, a re-read price) gets a 422, and a key that changes per rerun gets a second charge. A key made from
something the rerun does not change — the operation's own identity (a Rebus message id, as Signature365's
`ChargebeeIdempotencyKeys.ForMessage` already does) plus the call's purpose — passes both.

Better still, and the direction this ADR sets: **move the outside call out of the handler** into a message the
handler sends through the outbox, handled by its own handler keyed by message id. Then the refused attempt's message is
discarded with it (table above) and the call happens once, after the save that made it right. That is what makes a
handler rerunnable without a rule to follow.

Signature365 now makes that the rule: an API handler makes no third-party writes, and sends them through the outbox
instead. Under that rule nothing an API handler does directly needs a key that survives a rerun, so its rerun is safe
apart from what the generator refuses: BPRT002 (no pipeline Rebus transaction, so sends escape), BPRT004 (a stream the
first attempt has read) and BPRT005 (a background task, whose context is in a scope the attempt does not have).
Blueprint does not yet give an HTTP operation a key that stays the same across reruns and is not from the caller.
That is a separate piece (see *Later*).

### What Blueprint enforces

Compile time (`BPRT` diagnostics in `RetryDiagnosticDescriptors`):

- `[RetryOn("db-concurrency-conflict")]` on an operation that does not save (`[DoNotSaveChanges]`) — there is no save to refuse.
- `[RetryOn]`, any policy, with `[NoRebusTransaction]` — sends would survive the refusal.
- `Times` outside 1–5.
- `[RetryOn]` naming no policy (null, empty or whitespace), or the same policy twice on one operation (BPRT006). A name no
  policy is registered under is not a compile-time matter: it fails at start-up (see *Named retry policies*).
- `[RetryOn]`, any policy, on a background task (BPRT005) — its context is restored into the task's own scope, which an
  attempt's scope would not have; the task runner retries it instead.
- `[RetryOn]`, any policy, on an operation with a `Stream` property, or one of a type derived from it — the first attempt reads it to its end, so a rerun
  would see an empty body. A JSON body is safe: the rerun reads nothing more and keeps what the first attempt bound to
  the same operation instance. A multipart body is safe: ASP.NET Core caches the form it read.

Run time:

- every attempt in a scope of its own, disposed before the next begins, so scoped buffers (unit of work,
  `IMessageOutbox`, background task scheduler, Rebus scope) cannot carry a refused attempt's effects into a later one,
  and a refused attempt's transaction is rolled back rather than held open;
- root executions only; never after cancellation, nor for a failure after a save that succeeded (see *Named retry
  policies*);
- during a request, `HttpContext.RequestServices` is the attempt's scope too, so what resolves from it (a handler, or a
  service through `IHttpContextAccessor`) gets the instances the pipeline commits;
- each rerun starts from the host's user authorisation context and context data, not the refused attempt's (the data is shared with nested executions, which keep state in it, such as a self query's depth);
- each rerun logged and recorded on the operation's activity (`blueprint.operation.retry`, tagged with the policy).

Everything else in the table is documented, in `docs/integration-packages.md` and the `using-blueprint` skill.

### Shape 2, a conflict handler (proposed, not built)

`IHandleRefusedSave<TOperation, TResult>`, called after the last refused attempt in a fresh scope and unit of work,
returning a replacement result or `null` for the 409. It uses the same plumbing: the generated pipeline body becomes
one attempt, and the runtime helper that reruns it takes the conflict handler as what to do once reruns are spent.
The proposal is on #200. Building it is a separate decision.

## Consequences

- A find-or-create handler drops its part-way save and its own catch, and gains `[RetryOn("db-concurrency-conflict")]`.
- The generated pipeline of an opted-in operation splits into an attempt method and a wrapper that reruns it. Other
  operations' output is unchanged.
- An opted-in operation costs one DI scope more than another, and a rerun a second run of the pipeline's front half
  (authorisation, user context), only on a refusal.
- Scoped services a host seeds into its own scope before running the pipeline are not in an attempt's scope, and what
  the pipeline sets in a scoped service (the tenant accessor, for one) is not in the host's afterwards. The HTTP host
  uses the request scope as it is, and the Rebus host keeps message state on the context and in
  `IncomingMessageContext`, an async local. The background task executor does seed its scope: it calls
  `IBackgroundTaskContextProvider.RestoreContext` on it to restore the tenant and user captured at scheduling. So the
  generator refuses `[RetryOn("db-concurrency-conflict")]` on a background task (BPRT005), and the task runner's own retry, which restores
  the context each time, covers it. A consumer host that seeds a scope must carry that state on the context instead.
- In a Rebus handler, Rebus's own redelivery still follows if the last rerun is refused.
- Only what the unit of work raises as a concurrency conflict is rerun. With Marten that is a version clash, or a
  document write refused as a duplicate, on its id or on any unique index (see *Unique-index violations*). A unique
  violation of SQL queued with `QueueSqlCommand` is one only on a constraint the application names (see *Unique
  violations of queued SQL*); any other, and a stream started under an id already taken, escape as a 500.
- A conflict the caller can force, such as a write checked against a client-supplied version or ETag, fails every
  attempt the same way, at the cost of up to `Times` + 1 pipeline runs with no backoff. Such an operation should not opt
  in.

## Alternatives considered

- **Rerun only the handler, in the same scope.** Cheaper, but the refused attempt's background tasks and
  `IMessageOutbox` messages are still buffered in the scope and would be committed by the rerun's success, and the
  Marten session still tracks the refused documents. Rejected: it makes the outbox unsafe, which is the one guarantee
  the retry must keep.
- **Rerun from the host** (the HTTP endpoint, the Rebus activator, re-dispatching with a new scope). Each host knows
  how to build its scope, but each would need its own retry, and a nested or in-process `ExecuteAsync` caller would
  get none. Rejected for now; the scope seeding consequence above is the cost of not doing this.
- **Rely on the client or Rebus to retry.** Rebus already redelivers a failed message, but an HTTP caller gets a 409
  it must understand, and every client of every find-or-create must. Rejected: the server knows the rerun is safe.
- **Refuse `[RetryOn("db-concurrency-conflict")]` on any handler that injects an HTTP client.** Catches the obvious case and misses the
  rest (a typed client, a domain service wrapping one, a domain event handler). Not done; may be revisited as a
  warning.

## Named retry policies

#205, part of #199. The attribute, the per-attempt scope and the side-effect table above are unchanged; what changed is
that the failure that reruns an operation is no longer fixed. Each decision below is numbered as in the plan.

### Decisions

- **D1 — A registry of named policies.** `[RetryOn("<name>")]` names a `RetryPolicy` (`Blueprint.Retry`): which failures
  rerun, how many times, how long to wait. A generated pipeline finds each policy it names in the `IRetryPolicyRegistry`
  once, when it is made (`PipelineHelpers.ResolveRetryPolicies`). The policy is immutable, so one instance serves every
  request. The built-in `db-concurrency-conflict` is held by the registry itself, so it is known whatever order a host
  registered in, and in a host that never called `AddBlueprintApi`.
- **D2 — Registering.** `blueprint.AddRetryPolicy(name, p => p.On<TException>(when?).Times(n)...)` in `AddBlueprintApi`;
  a satellite package without the builder registers a `RetryPolicyRegistration`. `ConfigureRetryPolicy(name, p => ...)`
  changes `Times` or the cooldowns of any registered policy, built-ins included, before or after its registration; never
  what it matches, so `db-concurrency-conflict` keeps the one match every operation naming it relies on.
- **D3 — What a policy matches.** The exception the attempt threw, or returned in an `UnhandledExceptionResult`, or one
  inside it: the `InnerException` chain and each of an `AggregateException`'s inner exceptions. A refused save reaches the
  pipeline as an `ApiException` around the store's exception, which has a driver's exception inside it. A predicate that
  throws is taken as not matching. A policy that matches nothing is refused at registration.
- **D4 — Times.** 1 to 5 wherever it is set (`Times(n)`, `ConfigureRetryPolicy`, `[RetryOn(Times = n)]`, BPRT003); once if
  a policy never says. An operation's own `Times` wins over the policy's. `Times = 0`, the default, means the policy's.
- **D5 — Several policies on one operation.** `[RetryOn]` allows multiple, each naming a different policy; the same name
  twice is BPRT006, since the second would never be reached. A failure goes to the first, in source order, whose policy
  matches it. Each policy counts its own reruns, and once they are spent the failure goes through rather than to a later
  policy.
- **D6 — Cooldowns.** `RetryWithCooldown(a, b, ...)`: `a` before the first rerun, `b` before the second, the last before
  any rerun beyond the list. The wait begins after the failed attempt's scope is disposed, so the rollback has happened and
  the transaction's locks are not held through it. It is on the host's `TimeProvider`, or the system clock. An operation
  cancelled while it waits, or once the wait is over but before the rerun begins, is answered with the failure it waited
  after, not rerun with a cancelled token. There is no budget across the waits: a caller waits for their sum as well as the
  attempts.
- **D7 — Jitter.** `WithJitter()` is full jitter: a delay uniform from zero to the cooldown, in whole milliseconds, drawn
  afresh for every rerun, so requests that failed together do not all return together. A cooldown of zero stays zero.
  `ConfigureRetryPolicy` can turn jitter on but cannot turn it off: its `WithJitter()` is a flag with no counterpart, and
  a policy that jitters keeps doing so when new cooldowns replace its own.
- **D8 — Cooldowns are validated at registration.** Each from zero to about 49.7 days, the longest a timer waits, and not
  `null`; the list is copied. A cooldown no timer can wait is refused where it is set, not by the timer after an
  operation's first failure.
- **D9 — An unknown name fails at start-up.** `RetryPolicyValidator` reads every operation's `[RetryOn]` in every app the
  host registered (one per `AddBlueprintApi` call; a declaration two apps share is reported once) and fails with every
  unregistered name and its operation in one message (the first ten named, then a count). It runs where the executor
  `AddBlueprintApi` registers is made, before any of its pipelines, because `MapBlueprintApi` and a Rebus handler make the
  executor before the host's hosted services start, and as a hosted service, for a host that never makes it. A pipeline made
  by an executor from elsewhere fails in its constructor with the same message for its own names, so an operation is never
  run without its reruns. The registry refuses a name registered twice, a built-in's name, and a `ConfigureRetryPolicy` for
  a policy no one registered; resolving it at start-up makes those start-up errors too.
- **D12 — `transient-db`.** `AddBlueprintMarten` registers `MartenRetryPolicies.TransientDb`: it reruns on a
  `NpgsqlException` that `IsTransient`, or a `PostgresException` with SQLSTATE `57P01`, `57P02`, `57P03` or `08P01`, twice,
  after 200 ms then 1 s, jittered. Marten 6.4.2 does not retry internally and wraps the driver's exception: `40001` arrives
  as `ConcurrentUpdateException` and `57P01` as `MartenCommandException`, each around the `PostgresException`, which D3's
  search finds. A failure that is itself an `OperationCanceledException` never matches, whatever it wraps. An app's own
  `transient-db` is refused by the registry in either registration order. Without Marten the name is unknown, and D9 applies.
- **D13 — BPRT001 narrows, BPRT002 to BPRT005 widen.** BPRT001 refuses only `db-concurrency-conflict` with
  `[DoNotSaveChanges]`, as that policy matches the pipeline's own save, which that operation does not make; a policy that
  reruns on what the handler throws needs no save. Every policy is refused with `[NoRebusTransaction]` (BPRT002), a
  `Stream` property (BPRT004) and on a background task (BPRT005), and `Times` outside 1 to 5 is BPRT003, because each is
  about what a rerun does, not why it happens. BPRT006 now means a null, empty or whitespace name, or one named twice.
- **D14 — An ambiguous commit.** Documented, not detected: a connection lost during `COMMIT` may have committed. The
  rerun then repeats a blind insert (a refused save) and a committed outbox row. `transient-db` suits operations that are
  safe to rerun after a commit that landed (a find-or-create); others need #203.
- **Never after a save that succeeded.** A failure that comes after a save of the attempt's unit of work succeeded is not
  rerun, whatever the policies match, thrown or returned. The generated attempt saves, then commits its `IMessageOutbox`,
  audits and flushes its background tasks: a `TimeoutException` from the outbox commit, which an app's
  `On<TimeoutException>()` matches, comes once the save has committed, and a rerun would write the attempt's documents and
  send its messages again. `PipelineHelpers.SaveUnitOfWorkAsync` records, on the attempt `ExecuteRetryingAsync` is running,
  that a save made with that attempt's own scope succeeded (the root's, a self query's, or a nested command's on the
  shared session), and keeps the mark; every attempt starts with none. A save's own failure is still rerun, however many
  saves succeeded before it, and only that exception, thrown or handed on: a refusal the handler catches does not free a
  later failure, which another policy matches, to rerun what was committed before it. So `db-concurrency-conflict`, whose refusal is the save's own failure, and a `transient-db` failure of the
  save are unaffected, and what was saved part-way stays the rerun's to tolerate, as the table above says. A save made in a
  scope of its own (an in-process task, another root operation) saves another unit of work and does not count. A handler's
  own `SaveChangesAsync` is not seen. Nor is anything rerun once the attempt has begun to publish: as `PipelineHelpers.CommitMessageOutboxAsync` begins
  its outbox commit (which may send before it fails), as the pipeline completes its Rebus transaction, as it writes an
  audit record (general or resource-event, though a failed write is swallowed), or as
  `FlushBackgroundTasksAsync` begins to dispatch its tasks (one by one, so a failure may follow a task already queued),
  each marking the attempt first. That holds though nothing was saved, as with `[DoNotSaveChanges]` or no unit of work,
  and for a save's own failure too, such as a nested command's that a resource expander runs after the root published: a
  rerun would publish the messages or queue the tasks again. A nested operation leaves its outbox and tasks to the root
  (ADR 0002), so the root's own save comes before any of them.
- **Telemetry.** Each rerun is logged (`OperationRetry`, event 35) and recorded on the activity as the
  `blueprint.operation.retry` event, before the wait begins, with the tags `blueprint.retry.policy`,
  `blueprint.operation.rerun`, `blueprint.retry.times` and `blueprint.retry.cooldown_ms`: #202's event and tags, with
  the cooldown added.

### D10a — Alignment with #33

#33 (`DeferOnException`) will take the same policy names. Wolverine's vocabulary is the model: its "retry" (rerun at once
or after a cooldown, in process) is this attribute, and its "schedule retry" (hand the message back to be delivered later)
is what `DeferOnException` will be. A policy name means the same failures in both, so an application registers
`"transient-db"` once and says, per operation, whether to rerun it now or defer it.

### Later

- **An assembly-level default**, for example `[assembly: RetryOn("transient-db", AppliesTo = Queries)]`, so that an
  application need not mark every query. Opt-in per operation stays until then: it is the author's statement that the
  operation is safe to rerun.
- **Reruns multiplying with Rebus redelivery.** An operation handling a message is rerun up to `Times` per delivery, and
  Rebus redelivers after the last rerun fails, so the totals multiply. Documented now; #33 to settle.
- **A cross-policy cap**, a limit on all reruns of one operation whichever policies cause them, as Wolverine's
  `[MaximumAttempts]`. Each policy counts its own for now.

## Unique-index violations

#220, part of #199. Recorded 2026-12-02.

### Context

#220 took it that a find-or-create keyed on a natural key held unique by an index, not on the document id (for example,
an external system's id for the record), lost its race with a 500: that Marten raised the
PostgreSQL `23505` as a `MartenCommandException`, which `MartenUnitOfWork` does not map. It asked whether every `23505`
should be a concurrency conflict, or only those of indexes or policies that opt in, so that a genuine duplicate from user
input did not silently become a rerun and a 409 instead of a validation error.

Pinned against a real PostgreSQL (`MartenUnitOfWorkConcurrencyConflictPostgresTests`), Marten 6.4.2 raises what a save
of `Store`, `Insert` or `Update` meets on any unique index as a `DocumentAlreadyExistsException` around the
`PostgresException` (`23505`, its `ConstraintName` the index's): in a lightweight or identity session, with optimistic
concurrency, per tenant on a conjoined index, and for two documents in one batch. #198 already maps that exception. Only
SQL queued with `QueueSqlCommand` reaches the save as a `MartenCommandException` around the `23505`. A stream started
under an id already taken is an `ExistingStreamIdCollisionException`, which is not mapped either.

Handlers that tell a race from a duplicate themselves do it in one of three ways, none of them by the exception's type:
insert a claim document under the key as its id and catch `DocumentAlreadyExistsException` in a session of their own;
match the `23505` and their own index's `ConstraintName`; or match any `23505` and then read the winner, rethrowing when
there is none.

### Decision

**Every unique violation of a document write stays a concurrency conflict, as it already was; nothing opts in.**
Blueprint's mapping is unchanged. A find-or-create keyed on a unique index is rerun by
`[RetryOn("db-concurrency-conflict")]` and answers with the winner (`RetryOnPostgresIntegrationTests`), and without the
attribute is answered with its 409, as one keyed on the id is.

A duplicate from user input is no different at the save: the row was not there when the handler read, or the handler
never looked. A handler that checks the key, as its validation should, gets that validation error on the rerun, whose
check now finds the row. One that does not check gets the 409, a fair answer to a duplicate. An operation that must
answer a duplicate with its own error checks for it, rather than relying on how a refused save is mapped.

A unique violation of queued SQL stays unmapped and escapes as before: that SQL is a consumer's own table, such as an
outbox's, where a clash is not a race a rerun gets past. (Amended by *Unique violations of queued SQL*: one on a
constraint the application names is a conflict.)

### Alternatives considered

- **Narrow `DocumentAlreadyExistsException` to id clashes, and let a unique index opt in by name** (the
  `ConstraintName` match above, as a list on the unit of work). Rejected: today's 409 for a unique index would become a 500
  for every operation that did not opt in, to guard against a duplicate the handler's own check already answers.
- **A separate named `[RetryOn]` policy for unique violations.** Rejected: an application can already register one
  (`AddRetryPolicy(name, p => p.On<PostgresException>(e => e.SqlState == "23505"))`, matched inside the save's failure by
  D3) for queued SQL if it needs it, and for documents it would duplicate `db-concurrency-conflict`.
- **Map every `23505`, queued SQL included.** Rejected for the reason above; it can be added, by constraint name, when a
  consumer needs it.

### Later

- **`ExistingStreamIdCollisionException`.** A stream started under an id another request started first is the event
  store's lost `Insert`, but is not mapped. A separate issue.

## Unique violations of queued SQL

#270. Recorded 2026-12-14. Amends *Unique-index violations*, which left these unmapped until a consumer needed one.

### Context

An application can keep an append-only event table of its own, with a primary key `(stream_id, version)` that is the
expected-version check: two writers appending at the same version race, and the database refuses the loser on that key.
It writes the table with `QueueSqlCommand`, not with Marten's event store, so that it keeps working when the data layer
moves off Marten to Symprex.DocumentStore, which is not an event store. The loser's save then fails with a PostgreSQL
`23505`, which escaped the unit of work as a 500 and was never rerun.

Pinned against a real PostgreSQL (`MartenUnitOfWorkConcurrencyConflictPostgresTests`), Marten 6.4.2 raises it from
`SaveChangesAsync` as a `MartenCommandException` around the `PostgresException`, whose `SqlState` is `23505`,
`ConstraintName` the constraint's name and `SchemaName` its table's schema, and rolls back the session's other queued
writes.

A unique violation of queued SQL is not always a race. A key the request itself supplies twice, or an outbox row written
twice by mistake, is a genuine duplicate that every rerun meets again.

### Decision

**A unique violation of SQL the save runs is a concurrency conflict only when its constraint is one the application
names.** The application names it where it registers the integration,
`services.AddBlueprintMarten(marten => marten.TreatUniqueViolationAsConcurrencyConflict("stream_events_pkey"))` (or
`AddBlueprintMartenWithTenancy`), on `BlueprintMartenOptions`,
and `MartenUnitOfWork` raises a `23505` on it as a
`ConcurrencyConflictException`, keeping the store's exception as the cause. So `[RetryOn("db-concurrency-conflict")]`
reruns the operation, whose rerun reads the winner's row and appends after it, and without the attribute the answer is
the operation's 409 (`RetryOnPostgresIntegrationTests`). Every other `23505` of queued SQL escapes as before, as a 500.

- `TreatUniqueViolationAsConcurrencyConflict(constraint)` matches the constraint in any schema;
  `TreatUniqueViolationAsConcurrencyConflict(schema, constraint)` only on a table in that schema. The schema and the
  constraint are compared each on its own, exactly as PostgreSQL reports them, with no case folding, and never joined:
  a `schema.constraint` string would be ambiguous, since PostgreSQL allows a dot in a quoted name, so `ledger.events.pkey`
  could be schema `ledger` with constraint `events.pkey` or schema `ledger.events` with constraint `pkey`.
- The `PostgresException` is recognised as Marten raises it, inside a `MartenCommandException`, or bare, as a command on
  the session's connection that the save runs raises it. In an `AggregateException` every failure must be a conflict, as
  before.
- Only `23505` (`unique_violation`). An exclusion constraint's `23P01` is not mapped.
- A document write's unique violation needs no name: it stays a conflict whatever its index (*Unique-index violations*).
- `ConcurrencyConflictException`'s public shape is unchanged.
- A command the handler runs on the session's connection itself, before the save, throws in the handler, not from the
  save, so it is not mapped: write through `QueueSqlCommand` to have the save raise it.

**On Symprex.DocumentStore** (Symprex/document-store#165) the same rule must hold. The store reports a unique violation of
queued SQL or a raw command in the save in a shape that still carries the `PostgresException` (SQLSTATE `23505`,
`ConstraintName`, `SchemaName`), as a `MartenCommandException` around it in the compatibility layer, as Marten does, and
leaves the decision to Blueprint's named constraints. If the store instead raises its own concurrency exception for
every `23505`, an outbox's duplicate would be rerun and answered with a 409; it must not, or it must take the same list of
names.

### Alternatives considered

- **Every `23505` of the save** (the issue's other option). Rejected: a duplicate a rerun meets again would be rerun
  `Times` over and answered with a 409 instead of a 500, hiding a bug in the application's own SQL behind a "try again".
- **The application registers its own `[RetryOn]` policy on `PostgresException`** (*Unique-index violations*). Kept
  possible, but it reruns without the 409 for an operation that does not opt in, and each operation must name the
  policy. A constraint is a race or not wherever it is written, so it is named once, at registration.
- **Name the table rather than the constraint.** Rejected: a table can carry more than one unique constraint, and only
  the expected-version key is a race.
- **A standalone `services.TreatUniqueViolationAsConcurrencyConflict(...)` extension.** Rejected in review: the
  integration's settings belong where it is registered, `AddBlueprintMarten`, as Blueprint's other settings are given
  to `AddBlueprintApi`'s builder, not on a loose extension a reader has to know to look for.
- **One `schema.constraint` string.** Rejected in review: PostgreSQL allows a dot in a quoted name, so the string is
  ambiguous (see above).

## Later

- **Carry a background task's restored context on the operation context**, as the Rebus host carries a message's,
  instead of writing it into scoped services. Then an attempt's scope needs nothing seeded, BPRT005 can go, and a task
  reads its context where a Wolverine-style handler reads its envelope's.
- ~~**Defer a nested execution's commits to its root** (#204).~~ Done: ADR 0002.
- **An attempt-stable operation key.** A key Blueprint gives every root execution, kept across reruns: the
  `Idempotency-Key` header when the caller sent one, the Rebus message id for a message, otherwise one made once per
  execution. Handlers derive outside-call keys from it.
- **Server-side idempotency keys** (#199, *Later*): a key → result record saved in the same unit of work. A concurrent
  duplicate clashes on that record, which is a refused save that this rerun then answers from the stored result.
- **Declared, side-effect-free handlers** (#199, *Later*): a handler returns its effects (a save, a message) instead of
  making them. A handler with no writes can always be rerun, so the rule above needs no author's statement; outside
  calls become messages by construction; and a save effect's `OnConflict` is shape 2 narrowed to one save, built on the
  same "once refused, in a fresh unit of work" hook.
