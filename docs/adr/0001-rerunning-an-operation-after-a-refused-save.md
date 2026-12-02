# ADR 0001: Rerunning an operation after a refused save

- **Status:** Accepted (2026-11-27)
- **Date:** 2026-11-27
- **Issues:** Symprex/blueprint#200, part of #199. Builds on #197 / #198.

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
7. `CommitMessageOutboxAsync`, the audit sink, `FlushBackgroundTasksAsync`;
8. `rebusTransactionScope.CompleteAsync()`.

Steps 7 and 8 are success-guarded: a refused save throws past them.

## Decision

### The rerun

The policy is named, by a string: `[RetryOn("db-concurrency-conflict")]` (`RetryOnAttribute.DbConcurrencyConflict`). It was
`[RetryOnConflict(n)]` until it was renamed before its first release (decision Q2 of the "Our State First" plan), so
that a registry of named policies can add more names later without changing the attribute. Until there is one,
`"db-concurrency-conflict"` is the only name and the generator refuses any other (BPP008). Named policies themselves (a
registry, a `"transient-db"` policy, backoff, an unknown name failing at startup) are a separate piece under #199.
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
`HttpResponse.RegisterForDisposeAsync` when there is an `HttpContext`, otherwise disposed when the pipeline returns and
the host's provider restored. A context whose provider has no `IServiceScopeFactory` runs once, in the host's scope,
and is not rerun.

Only a **root** execution is rerun. A nested execution (`context.IsNested`) lets the refusal through to its root,
whose scope and unit of work it shares: rerunning just the nested part would rerun it against a session the root
has already written to. A cancelled operation is not rerun.

### What each side effect does on a rerun

| Side effect | What happens to the refused attempt's | Why (code) | Blueprint |
| --- | --- | --- | --- |
| **Store writes** in the unit of work | Discarded | `MartenUnitOfWork.SaveChangesAsync` is one transaction; the refusal rolls it back. The rerun gets a fresh session from the fresh scope, with none of the refused attempt's tracked documents. | Enforced: fresh scope. |
| **Writes a handler saved part-way** (its own `SaveChangesAsync`, or a nested command's save on the shared session) | **Kept** — committed before the refusal | A nested command saves its root's session (`UnitOfWorkModule.IsSkippedWhenNested` is false for commands). | Documented. The rerun must tolerate them, as a find-or-create does by finding them. |
| **Outbox: Rebus sends and publishes** (`IBus`, inside the pipeline's `RebusTransactionScope`) | Discarded | The scope is `using`-declared inside the attempt and is completed only at step 8; a refusal disposes it uncompleted, and Rebus drops its outgoing messages. The ambient context is set inside the async attempt, so it does not leak to the rerun. | Enforced: the generator refuses `[RetryOn("db-concurrency-conflict")]` with `[NoRebusTransaction]`, where sends join the host's transaction and survive the refusal. |
| **A deferred or forwarded copy of the message being handled** (`bus.Advanced.TransportMessage.Defer` / `Forward`) | Discarded | `IncomingMessageAwareBus` sends the copy in the received message's transaction, past the pipeline's scope, and a rerun commits that transaction. In an attempt (`RetryAttempt.IsRunning`) it holds the copy back until the attempt's own Rebus transaction commits, so a refused attempt's copy is never sent. | Enforced: `RebusIncomingMessageIntegrationTests`. |
| **Outbox rows a drain writes into the session** (`AddBlueprintOutboxListener`) | Discarded | Written during the refused save, in its transaction. | Enforced by the store transaction. |
| **`IMessageOutbox`** (`MessageOutboxModule`) | Discarded | `CommitAsync` is success-guarded after the save; the contract says an uncommitted outbox discards on dispose. It is scoped, so the rerun gets an empty one. | Enforced: fresh scope. Documented: an `IMessageOutbox` must be scoped (as `IMessageOutbox`'s docs already say). |
| **Domain events** (`DomainEventDispatchingSessionListener`, `OutboxPublishingSessionListener`) | In-process handlers **ran**; their store writes and bus publishes are discarded as above | They run in `BeforeSaveChangesAsync`, inside the refused save. | Documented: an in-process domain event handler is part of the operation for this rule; its outside calls repeat (below). |
| **Background tasks** (`BackgroundTaskFlushModule`) | Discarded | `BackgroundTaskScheduler` buffers per scope and dispatches in `RunNowAsync`, success-guarded after the save. Blueprint registers it scoped. | Enforced: fresh scope. Documented: a custom scheduler must be scoped. |
| **Audit** (`AuditingModule`, resource event audit) | Not written | The audit sink runs success-guarded after the save. A refusal is not audited; the attempt that succeeds is audited once. | Enforced by the pipeline order. |
| **Nested operations' Rebus sends** | Discarded | A nested execution opens no Rebus scope of its own (`RebusTransactionModule` skips it when nested), so its sends join the attempt's, which the refusal disposes uncompleted. | Enforced: the attempt's Rebus scope. |
| **What a nested operation commits when it returns**: the shared `IMessageOutbox`, the shared background tasks, its own audit record | **Committed** — before the root's save | `MessageOutboxModule`, `BackgroundTaskFlushModule` and `AuditingModule` have no nested guard: each nested pipeline commits the outbox and flushes the scheduler it shares with its root, taking whatever the root had buffered so far, and audits itself. A refusal of the root's later save cannot take them back, and the rerun commits them again. | Documented: a handler that executes a nested operation is not safe to rerun while it buffers outbox messages or background tasks, unless they are idempotent. Deferring a nested execution's commits to its root is #204 (see *Later*). |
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
apart from what the generator refuses: BPP004 (no pipeline Rebus transaction, so sends escape), BPP006 (a stream the
first attempt has read) and BPP007 (a background task, whose context is in a scope the attempt does not have).
Blueprint does not yet give an HTTP operation a key that stays the same across reruns and is not from the caller.
That is a separate piece (see *Later*).

### What Blueprint enforces

Compile time (`BPP` diagnostics in `PersistenceDiagnosticDescriptors`):

- `[RetryOn("db-concurrency-conflict")]` on an operation that does not save (`[DoNotSaveChanges]`) — there is no save to refuse.
- `[RetryOn("db-concurrency-conflict")]` with `[NoRebusTransaction]` — sends would survive the refusal.
- `Times` outside 1–5.
- `[RetryOn]` naming a policy other than `"db-concurrency-conflict"` (BPP008).
- `[RetryOn("db-concurrency-conflict")]` on a background task (BPP007) — its context is restored into the task's own scope, which an
  attempt's scope would not have; the task runner retries it instead.
- `[RetryOn("db-concurrency-conflict")]` on an operation with a `Stream` property, or one of a type derived from it — the first attempt reads it to its end, so a rerun
  would see an empty body. A JSON body is safe: the rerun reads nothing more and keeps what the first attempt bound to
  the same operation instance. A multipart body is safe: ASP.NET Core caches the form it read.

Run time:

- every attempt in a scope of its own, disposed before the next begins, so scoped buffers (unit of work,
  `IMessageOutbox`, background task scheduler, Rebus scope) cannot carry a refused attempt's effects into a later one,
  and a refused attempt's transaction is rolled back rather than held open;
- root executions only; never after cancellation;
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
  generator refuses `[RetryOn("db-concurrency-conflict")]` on a background task (BPP007), and the task runner's own retry, which restores
  the context each time, covers it. A consumer host that seeds a scope must carry that state on the context instead.
- In a Rebus handler, Rebus's own redelivery still follows if the last rerun is refused.
- Only what the unit of work raises as a concurrency conflict is rerun. With Marten that is a version clash or a lost
  `Insert`, not a unique-index violation (PostgreSQL `23505`), which escapes as a 500. A find-or-create keyed on a unique
  index must insert by id, or catch the violation itself.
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

## Later

- **Carry a background task's restored context on the operation context**, as the Rebus host carries a message's,
  instead of writing it into scoped services. Then an attempt's scope needs nothing seeded, BPP007 can go, and a task
  reads its context where a Wolverine-style handler reads its envelope's.
- **Defer a nested execution's commits to its root** (#204). A nested operation would leave the shared outbox commit and
  background task flush, and its audit record, to its root's success, so a refused root save, rerun or not, takes
  them back with it.
- **An attempt-stable operation key.** A key Blueprint gives every root execution, kept across reruns: the
  `Idempotency-Key` header when the caller sent one, the Rebus message id for a message, otherwise one made once per
  execution. Handlers derive outside-call keys from it.
- **Server-side idempotency keys** (#199, *Later*): a key → result record saved in the same unit of work. A concurrent
  duplicate clashes on that record, which is a refused save that this rerun then answers from the stored result.
- **Declared, side-effect-free handlers** (#199, *Later*): a handler returns its effects (a save, a message) instead of
  making them. A handler with no writes can always be rerun, so the rule above needs no author's statement; outside
  calls become messages by construction; and a save effect's `OnConflict` is shape 2 narrowed to one save, built on the
  same "once refused, in a fresh unit of work" hook.
