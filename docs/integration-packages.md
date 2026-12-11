# Integration Packages Reference

This document covers Blueprint's integration packages for Marten, Rebus, Hangfire, HTTP client, and testing infrastructure. It serves as the reference for migrating Signature 365 services from their bespoke middleware to Blueprint's standardised abstractions.

---

## Blueprint.Marten

**NuGet:** `Blueprint.Marten` | **Source:** `src/Blueprint.Marten`

### What It Provides

| Abstraction | Class | Purpose |
|---|---|---|
| `IUnitOfWork` | `MartenUnitOfWork` | Wraps `IDocumentSession.SaveChangesAsync` for generated pipeline integration |
| `IDomainEvent` | marker interface | Tags domain events raised by aggregates |
| `IHaveDomainEvents` | interface | Aggregate root exposes `IReadOnlyList<IDomainEvent> DomainEvents` |
| `IDomainEventHandler<T>` | interface | In-process handler run before commit |
| `IDomainEventPublisher` | interface | Publishes events to message bus (Rebus) after commit |
| `DomainEventDispatchingSessionListener` | Marten listener | During `SaveChangesAsync`, dispatches each domain event to its in-process handlers, publishes it via `IDomainEventPublisher` when one is registered, then clears it |
| `OutboxPublishingSessionListener` | Marten listener | Publish-only alternative, for events that should reach the bus but no in-process handler; not registered by `AddBlueprintMarten()` |
| `MartenScopeAccessor` | `AsyncLocal<IDocumentSession>` | Ambient scoping for singleton listeners |

### Registration

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddUnitOfWork<MartenUnitOfWork>();
});

// Marten configuration (separate from Blueprint)
services.AddMarten(options =>
{
    options.Connection(connectionString);
    options.AddBlueprintSessionListeners();
});
```

`AddBlueprintMarten()` adds the same listener through `ConfigureMarten`, which only a store configured by
`AddMarten()` applies. A consumer that builds `StoreOptions` itself (registering them as a singleton, or
subclassing them) must call `options.AddBlueprintSessionListeners()` on them. It is idempotent, so doing both
does not dispatch or publish an event twice.

### S365 Migration Mapping

| S365 Pattern | Blueprint Equivalent |
|---|---|
| `SaveMartenChangesMiddleware` | `UnitOfWorkModule` → `IUnitOfWork.SaveChangesAsync()` |
| `StartRebusTransactionMiddleware` | `RebusTransactionModule` → a generated `RebusTransactionScope` (`IMessageOutbox`, committed by `MessageOutboxModule`, is a separate seam legacy did not have) |
| `UseMartenAsOutboxMiddleware` | Consumer-supplied: an `IRebusTransactionEnlistment` plus a drain listener added with `options.AddBlueprintOutboxListener(...)` (see [Transactional outbox](#transactional-outbox)) |
| Marten `IDocumentSession` injection | Same — injected via DI, scoped per request |

### Multi-Tenancy Gap

Blueprint.Marten does **not** provide built-in multi-tenant document session isolation. S365 services that need per-tenant Marten stores should configure Marten's built-in tenancy (`options.Policies.ForAllDocumentTypes(x => x.TenancyStyle = TenancyStyle.Conjoined)`) and set the tenant ID on the session before the pipeline runs.

**Recommended approach:** Use ASP.NET Core middleware to extract the tenant claim and set it on a scoped `ICurrentTenantAccessor`, then configure Marten to read from that accessor. A host serving its operations as MCP tools gives that middleware to `MapBlueprintMcp` too ([Blueprint.Mcp](#blueprintmcp)), or a tool call's operation is given no tenant.

---

## Blueprint.Rebus

**NuGet:** `Blueprint.Rebus` | **Source:** `src/Blueprint.Rebus`

### What It Provides

| Abstraction | Class | Purpose |
|---|---|---|
| `IContainerAdapter` | `BlueprintApiActivator` | Routes Rebus messages through Blueprint pipeline |
| Subscription registry | `BlueprintRebusConfiguration` | Declares `Subscribe<T>()` for startup |
| Feature tag | `RebusMessageFeature` | Marks operations as Rebus-sourced in descriptors |
| Start-up convention | `IOperationDescriptorConvention` registered by `AddBlueprintRebusConsumer` | Marks every subscribed message anonymous and unexposed as the app is made, as legacy's `RebusScannerConvention` did (since v1.0.6) |
| Opt-out | `[NoRebusTransaction]` | Skips transaction scope for specific handlers |
| Inbox | `RebusInbox`, `RebusInboxOptions`, `[NoRebusInbox]` | Drops a redelivered message when the app registers an `IMessageInbox` ([Rebus inbox](#rebus-inbox)) |

### Registration

```csharp
services.AddBlueprintRebus(rebus =>
{
    rebus.Subscribe<TemplateCreatedEvent>();
    rebus.Subscribe<UserDeletedEvent>();
});

// Rebus configuration (separate from Blueprint)
services.AddRebus((configure, sp) =>
{
    return configure
        .Transport(t => t.UseAzureServiceBus(connectionString, "queue-name"))
        .Options(o => o.UseBlueprintApiActivator(sp));  // Routes to Blueprint pipeline
});
```

### S365 Migration Mapping

| S365 Pattern | Blueprint Equivalent |
|---|---|
| `BlueprintApiActivator` | Same class — `BlueprintApiActivator` |
| `config.RebusConsumer(c => c.Subscribe<T>())` | `services.AddBlueprintRebus(r => r.Subscribe<T>())` |
| `StartRebusTransaction` middleware | `RebusTransactionScope` (automatic unless `[NoRebusTransaction]`) |
| `IHandleMessages<T>` operation discovery | `BlueprintApiActivator.GetHandlers<T>()` caches and routes |
| `RebusHandleMessageOperationExecutorBuilderScanner` giving a subscribed message the handlers of its base types | `AddBlueprintRebusConsumer` also registers a scanned `IHandleMessages<TBase>` as the handler of every subscribed message type assignable to `TBase` (a derived class, or an implementer of the interface), in the scanner's order; a type that is not subscribed gets its own handlers only |
| Per-message DI scope | Fresh scope created per message automatically |
| `bus.Advanced.TransportMessage.Defer`/`Forward` and an injected `IMessageContext` in a subscribed message's handler | Work in an operation's handler too (since v1.0.7): the `IBus` that `AddBlueprintRebus` registers defers and forwards the message being handled in its own transaction, past the pipeline's `RebusTransactionScope`, and `IMessageContext` is that message's context. In a plain handler whose message's transaction has an outbox enlisted in it, the copy is sent in a transaction of its own once that transaction commits, past the outbox, so deferring needs no database. `Reply` is not covered ([consumer-migration-guide.md](consumer-migration-guide.md#14-messaging)) |
| `SaveMartenChangesMiddleware` around a subscribed message's `IHandleMessages<T>` | A plain (non-operation) handler's scoped `IUnitOfWork`, when registered, is saved when Rebus commits the message's transaction — after every handler has returned, before the messages they sent go out, and never for a delivery that failed or was moved to the error queue |
| `BackgroundTaskRunnerMiddleware` around a subscribed message's `IHandleMessages<T>` | The tasks a plain handler enqueued through its scope's `IBackgroundTaskScheduler` are released (`RunNowAsync`) in the same commit callback, straight after that save and only once it has returned, with or without a unit of work — as legacy's runner followed its save (`AccessTokenRenewalFailedEventExecutorPipeline.cs:74-82` at Signature365 `8b40ecc961`) and matched every operation |

### Transaction Scope

Rebus messages are automatically wrapped in a `RebusTransactionScope`. The flow is:

1. Message received → new DI scope
2. `RebusTransactionScope` started (unless `[NoRebusTransaction]`)
3. Pipeline executes: validate → auth → handler → save (UoW) → complete the scope
4. The Rebus transaction commits, sending the messages published during the handler and the save

The save commits before the messages are sent, so the two are not atomic: if sending fails after the save, the
data stays and the messages are not sent (a received message is redelivered; nothing retries an HTTP request).
Atomic delivery needs a transactional outbox, which Blueprint leaves to the consumer.

### Transactional outbox

Blueprint provides the two seams an outbox needs, and nothing else:

- **`IRebusTransactionEnlistment`** (`Blueprint.Rebus`), registered in DI, is called with the Rebus transaction a unit
  of work will be saved inside, before any handler runs in it: by a generated pipeline that saves a unit of work — any
  operation without `[DoNotSaveChanges]`, queries included since v1.0.3, but not a query run nested (a self query) —
  once it has resolved the tenant and authorised and validated the operation, straight before the handler (as legacy's
  `UseMartenAsOutboxMiddleware` did), and by `BlueprintApiActivator` for a plain
  `IHandleMessages<T>`, whose unit of work it saves from the transaction's first commit callback. Neither enlists when
  no `IUnitOfWork` is registered.
- **`options.AddBlueprintOutboxListener(listener)`** (`Blueprint.Marten`) adds the consumer's drain listener, which
  writes the messages sent so far in the transaction into the session during `SaveChangesAsync`, after
  `DomainEventDispatchingSessionListener`, whose published domain events it must see. Adding it to
  `options.Listeners` directly, before `AddBlueprintMarten()`'s `ConfigureMarten` callback runs, puts it first and it
  drains nothing.

The save does not close the transaction to new messages. A generated pipeline commits `IMessageOutbox`, records the
`IResourceEventAuditSink` entry and hands a legacy event to the `IResourceEventAuditRepository`, and flushes background
tasks after the save and before it completes the Rebus scope (the operation's own `IAuditSink` record is written after
it completes, outside it); a plain handler's background
tasks are released straight after its save, in the same commit callback; and a received message's later commit
callbacks run after both. A message sent from any of those joins the transaction after the drain has
run, so it is not in the saved session. The outbox must refuse it, or send it without the outbox; queued into the saved
session, it would never be written. Legacy had no such window, because it completed its scope before it saved, and
flushed and audited after it had completed the scope — still ambient, as its `using var` lasted to the end of the
method (`AzureAdOauthReturnCommandExecutorPipeline.cs:117`, `:133-149` at Signature365 `8b40ecc961`). A send there
joined nothing:

- if it was the scope's first, the transport's `GetOrAdd` factory registered its commit callback on the completed
  context, which Rebus 8.6 refuses (`TransactionContext.ThrowCompletedException`, wrapped in a
  `RebusApplicationException`);
- otherwise the queue already existed and had been sent, so the message was silently dropped.

Legacy's transport sent that way (`Common/Rebus/Outbox/OutboxClientTransportDecorator.cs:39-43`, and Rebus's own
`AbstractRebusTransport.Send` without an outbox connection). `RebusCommitAmbientContextTests` pins both.

That is exactly where a direct port of legacy's `UseMartenSessionAsOutbox` goes wrong: its transport queued each
message's outbox row on the session from a commit callback, which now runs after the save, so the rows were silently
lost. The mistake is now loud. Once a transaction with an enlistment has run its commit callbacks,
`RebusTransactionEnlistment` calls `IUnitOfWorkSaveGuard.ThrowIfChangedSinceSave()` on the scope's unit of work, and
`MartenUnitOfWork` throws when anything (SQL from `QueueSqlCommand`, a stored document, an event) was queued on the
session since its save. A generated pipeline then fails the operation. For a received message, the transport has
already acknowledged it, so Rebus logs the failure and does not redeliver.

When another request wrote first, Marten fails the save with a `ConcurrencyException` (optimistic
concurrency, or an event stream's expected version), a `DocumentAlreadyExistsException` (an `Insert` that lost a race),
or an `AggregateException` of only those. `MartenUnitOfWork` raises any of them as a concurrency conflict, a
`Blueprint.Persistence.ConcurrencyConflictException`, with Marten's as its inner
exception. A generated pipeline answers it with a 409: the factory the operation names with `[ConcurrencyConflictError]`, or
`ConcurrencyConflictErrors.Default` (`concurrency-conflict`). Any other failure of the save escapes unchanged.
`MartenUnitOfWorkConcurrencyConflictPostgresTests` pins which exceptions Marten raises.

A command whose resource event has a self query (a legacy `ResourceEvent` with no data, or a
`DeferredResourceEventResult<T>`) saves before the self query runs, so the query reads what the command wrote. That save
is the operation's own and fails it as the save after the handler does: a concurrency conflict is the 409, a failure
`[RetryOn]` names is rerun, and anything else fails the operation. Only the self query itself is best effort: when it
is unregistered, fails or finds nothing, the failure is logged (`ResourceEventSelfQueryFailed`) and the event goes out
without data. Before #231 that save sat inside the self query's best-effort catch, so any failure of it but a
concurrency conflict was logged as the self query's and the operation carried on.

`MartenUnitOfWork` makes its own scope `MartenScopeAccessor.Current` for the save, so the listeners also run for a
plain handler's save, where no generated pipeline has set it.

A limit nothing reaches today and nothing detects: a message sent from a commit callback can be silently lost. Rebus
8.6's transport sends a transaction's messages from one commit callback of its own, registered only with the
transaction's first send (`AbstractRebusTransport.Send`, inside its `GetOrAdd("outgoing-messages")` factory). So a send
made after that callback has run, on either kind of transaction, is never sent. A first send made from a commit callback
registers the callback too late for the `RebusTransactionScope` a generated pipeline opens, which runs only the callbacks
it held when it started completing, though a received message's transaction runs it. A send from a callback that runs
before the transport's gets through: one registered before the transaction's first send, or a received message's first,
where a plain handler's unit of work is saved. All of it is pinned by `RebusCommitAmbientContextTests`. An enlistment
must not send from a commit callback it registers, or must send outside the transaction.

Two Marten 6.4.2 facts the drain depends on, pinned against a real PostgreSQL by `MartenSaveListenerPostgresTests`:

- SQL a listener queues with `QueueSqlCommand` during `BeforeSaveChangesAsync` is executed in the same batch and
  transaction as the session's documents: they commit together and roll back together.
- Marten runs **no** listener for a session with nothing to save. So for an operation that sends a message but writes
  nothing, a drain would never run. `MartenUnitOfWork` closes that gap for a drain added with
  `AddBlueprintOutboxListener`: when the session has nothing to save, it queues `DO $$BEGIN END$$` first, so that the
  listeners run and what the drain writes is saved. It costs one round trip for such a save, and none where no such
  drain is added. A drain attached any other way, such as only to a session's own listeners as legacy's
  `UseMartenSessionAsOutbox` attached its listener, gets no such guarantee.
- A drain that is not an `IOutboxDrainListener` is run that way on **every** save with nothing to save, so an operation
  that writes nothing and sends nothing then needs the database: a plain handler is retried and dead-lettered while
  PostgreSQL is down, where legacy's empty save touched no database (its Rebus commit queued the outbox rows on the
  session, so the session had work exactly when a message had been sent). A drain that implements
  `IOutboxDrainListener.HasPendingMessages(session)` — the ambient Rebus transaction has messages it has not drained yet —
  is run that way only when it says so, which is legacy's behaviour. It is asked only for a session with nothing else to
  save, before the save, and must not change the session; answering `true` when unsure costs a round trip, answering
  `false` wrongly loses messages.

Marten also creates a document type's storage before it runs the listeners, so a drain that stores a document type the
session did not already hold needs that type's schema in place beforehand, as it is once a deployed app has applied
its schema. SQL queued with `QueueSqlCommand` is unaffected.

#### Rerunning an operation whose save is refused

A find-or-create loses its race after its handler has returned, so it cannot answer with the winner itself. Mark it
`[RetryOn("db-concurrency-conflict")]` (or `[RetryOn("db-concurrency-conflict", Times = n)]`, 1 to 5) and the generated pipeline reruns the whole operation when its
save is refused. Every attempt, the first included, runs in a DI scope of its own, disposed before the next begins, so a refused attempt's transaction is rolled back rather than left open and the rerun gets a fresh session whose lookup finds the winner. After the last rerun
the answer is the concurrency-conflict 409 described earlier in this section. Only a root execution is rerun (a nested one lets the refusal through to its root, which
also reruns when its handler returns a nested command's refused save as its result), and never a cancelled one. Each
rerun loads the user's authorisation context again, unless the host supplied one. The save a resource event's self query
makes first counts as the operation's: its refusal, or a transient failure `transient-db` matches, is rerun too (see above). The decision and its reasoning are
[ADR 0001](adr/0001-rerunning-an-operation-after-a-refused-save.md).

Only the races `MartenUnitOfWork` raises as a concurrency conflict are rerun: a document's or a stream's version, or a
document write that another request's write clashes with, on its id or on any unique index. Marten 6.4.2 raises a
document's unique violation (PostgreSQL `23505`) as a `DocumentAlreadyExistsException`, whichever index it is on, so a
find-or-create keyed on a natural key held unique by an index (`Schema.For<T>().UniqueIndex(...)`) is rerun like one
keyed on the id, and its rerun's lookup finds the winner ([ADR 0001](adr/0001-rerunning-an-operation-after-a-refused-save.md),
*Unique-index violations*). So is a duplicate the handler never looked for: a handler that checks the key first gets its
own validation error on the rerun, and one that does not gets the 409. A unique violation of SQL queued with
`QueueSqlCommand` is not a document write: Marten raises it as a `MartenCommandException`, which escapes the save
unchanged, as a 500, and is not rerun. Nor is a stream started under an id another request started first
(`ExistingStreamIdCollisionException`).

Don't use it where the caller can force the conflict, such as a write checked against a version or ETag the client
sent: every attempt then fails the same way, costing up to `Times` + 1 full pipeline runs, with no backoff between them.

A rerun is safe when what the refused attempt did is thrown away or repeatable:

| The refused attempt's | On a rerun |
| --- | --- |
| Store writes in the unit of work | Rolled back with the refused save |
| Rebus sends and publishes in the pipeline's transaction | Dropped: the transaction is disposed uncompleted |
| A deferred or forwarded copy of the message being handled | Dropped: held back until the attempt's own transaction commits |
| Outbox rows a drain writes during the save | Rolled back with the refused save |
| `IMessageOutbox` messages, background tasks | Never committed: left in the refused attempt's scope (both must be scoped) |
| Audit | Not written: the audit sink is called only for a success, after the pipeline has returned |
| In-process domain event handlers | Ran during the refused save; their writes and sends are thrown away as above |
| Writes saved part-way (the handler's own save, a nested command's) | **Kept**: the rerun must tolerate them |
| What a nested operation buffers: `IMessageOutbox` messages, background tasks, Rebus sends | Never committed: a nested execution leaves them to its root, which commits them once, after its own save ([ADR 0002](adr/0002-nested-executions-leave-their-commits-to-the-root.md)). It writes no audit record at all |
| Direct outside calls (HTTP, a payment provider, email) | **Repeated** |

So the attribute is the author's statement that the handler can run again. A handler that calls outside directly is
safe only if every call carries an idempotency key that is the same on every rerun (made from the operation's identity,
such as a Rebus message id, and the call's purpose; never per attempt) and sends the same request: Chargebee, for one,
answers a repeated key with a changed body with a 422. Better, send the call as a message through the outbox to a
handler of its own, where the refused attempt's message is thrown away with it.

A nested operation commits nothing it shares with its root: its `IMessageOutbox` messages, background tasks and Rebus
sends go once, after the root's save. It is not audited: it is part of the root's execution, which is. A root that fails drops them, even
where the nested command's own part-way save stays. A query root commits the outbox only when a nested command left it
messages. One case is left: an outbox drain (`AddBlueprintOutboxListener`) also runs on a nested command's part-way
save, and writes the messages sent so far in the root's transaction into that save, which stays.

The generator refuses `[RetryOn("db-concurrency-conflict")]` on an operation with `[DoNotSaveChanges]` (BPRT001), whose pipeline makes
no save of its own after the handler to refuse. It refuses any `[RetryOn]`, whatever its policy, with `[NoRebusTransaction]`, whose sends would survive
a failed attempt (BPRT002), with a count outside 1 to 5 (BPRT003), on an operation with a `Stream` property (or one of a derived type, such as a `MemoryStream`),
which the first attempt reads to its end (BPRT004), and on a background task, whose context the task executor restores into the task's own scope; the task runner's retry covers it (BPRT005). It also refuses a name that is null, empty or whitespace, and the same name twice on one operation (BPRT006). A JSON or multipart body is safe to rerun.

#### Named retry policies

`[RetryOn("<policy>")]` names the policy that decides which failures rerun the operation. Blueprint has
`db-concurrency-conflict` built in (`RetryOnAttribute.DbConcurrencyConflict`, the refused save above) and
`AddBlueprintMarten` registers `transient-db` (`MartenRetryPolicies.TransientDb`). An application registers its own in
`AddBlueprintApi`:

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint => blueprint
    .AddRetryPolicy("flaky-upstream", p => p
        .On<HttpRequestException>(e => e.StatusCode is HttpStatusCode.BadGateway)
        .Times(2)
        .RetryWithCooldown(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1))
        .WithJitter())
    .ConfigureRetryPolicy("db-concurrency-conflict", p => p.Times(2)));
```

- **What it matches.** Each `On<TException>(when?)` adds an exception type, with an optional predicate; the policy matches
  when any does. The exception is looked for in the failure itself, its `InnerException` chain and each of an
  `AggregateException`'s inner exceptions, so a refused save (an `ApiException` around the store's exception) and a driver's
  exception inside the store's own are found. A predicate that throws is taken as not matching. A policy that matches
  nothing is refused when it is registered. What a built-in policy matches cannot be changed.
- **How often.** `Times(n)`, 1 to 5, once if never set; an operation's own `Times` wins over the policy's. `ConfigureRetryPolicy`
  changes `Times` or the cooldowns of any registered policy, built-in ones included, before or after its registration.
- **Several policies on one operation.** `[RetryOn]` allows more than one, each naming a different policy. A failure goes
  to the first, in the order the attributes are written, whose policy matches it, and each policy counts its own reruns;
  once its reruns are spent the failure goes through, not to a later policy.
- **Cooldowns.** `RetryWithCooldown(a, b, ...)` waits `a` before the first rerun, `b` before the second, and the last
  before any rerun beyond the list. The wait begins after the failed attempt's scope is disposed, so its transaction is rolled
  back and not held open, and runs on the host's `TimeProvider`, or the system clock. An operation cancelled while it waits, or
  once the wait is over but before the rerun begins, is not rerun: it is answered with the failure it waited after. There is
  no budget across the waits, so a caller waits for their sum as well as the attempts. Cooldowns are validated when they are
  registered (zero to about 49.7 days, no `null`).
- **Jitter.** `WithJitter()` waits a random part of each cooldown (full jitter: uniform from zero to the cooldown, in whole
  milliseconds, afresh for every rerun), so requests that failed together do not all return together. `ConfigureRetryPolicy`
  can turn it on but not off.
- **Never after a save that succeeded.** A failure that comes after a save of the attempt's unit of work succeeded goes
  through, whatever the policies match: the save has committed, and a rerun would write the attempt's documents and send its
  messages again. The pipeline saves before it commits its `IMessageOutbox`, audits and flushes its background tasks, so a
  `TimeoutException` from the outbox commit is not rerun by an `On<TimeoutException>()` policy. The save may be the root's,
  a self query's or a nested command's on the shared session. A save's own failure, and only that exception, is still
  rerun after an earlier save succeeded (a refusal the handler catches frees no later failure to rerun), so a refused save (`db-concurrency-conflict`) and a transient failure of the save (`transient-db`) rerun as
  before, and what was saved part-way stays the rerun's to tolerate (the table above). A handler's own `SaveChangesAsync`, and
  a save in a scope of its own, are not counted. Nor is anything rerun once the attempt has begun to
  publish (its `IMessageOutbox` commit, its Rebus transaction's completion or its background-task flush), though nothing
  was saved (`[DoNotSaveChanges]`, or no unit of work), a save's own failure included: its messages would be published, or
  its tasks queued, again.
- **An unknown name fails at startup.** Every operation's `[RetryOn]`, in every app registered (each `AddBlueprintApi` call
  registers one), is checked when the executor is made, before any of its pipelines, so `MapBlueprintApi` and a Rebus
  handler, which make it before the host's hosted services start, report every name; and by a hosted service as the host
  starts, for a host that never makes the executor. Either fails with every unregistered name and its operation in one
  error, each once however many apps have its operation. A pipeline made by an executor from elsewhere fails when it is
  made, so an operation is never run without its reruns. A name registered twice, or a built-in name, or a
  `ConfigureRetryPolicy` for a policy no one registered, fails too.
- **Telemetry.** Each rerun is logged (`OperationRetry`, event 35) and recorded on the operation's activity as the
  `blueprint.operation.retry` event, with the tags `blueprint.retry.policy`, `blueprint.operation.rerun`,
  `blueprint.retry.times` and `blueprint.retry.cooldown_ms`, before the wait begins.

The policy decides which failures rerun, never whether the operation is safe to run again: marking the operation is that
statement, and the table above applies to every policy.

##### `transient-db`

`AddBlueprintMarten` registers `transient-db`, which reruns an operation whose database call failed in a way a rerun can get
past, a `NpgsqlException` (anywhere inside the failure) that says it is transient (`NpgsqlException.IsTransient`), or a
`PostgresException` with SQLSTATE `57P01` (administrator shutdown), `57P02` (crash shutdown), `57P03` (cannot connect now) or
`08P01` (protocol violation). It reruns twice, after 200 ms and then 1 s, with jitter. Marten 6.4.2 does not retry
internally, and surfaces `40001` (serialisation failure) as `ConcurrentUpdateException` and `57P01` as `MartenCommandException`,
each wrapping the `PostgresException`; the policy finds it inside. A failure that is itself an `OperationCanceledException`
is never matched, whatever it wraps. An application's own policy cannot take the name `transient-db` once `AddBlueprintMarten`
is called, in whichever order the two are registered: the registry refuses it when it is made.

An ambiguous commit is documented, not detected: a connection lost during `COMMIT` may have committed. The rerun then repeats
what the first attempt did, so a blind insert is refused as a duplicate and an outbox row already committed is written again.
`transient-db` suits an operation that is safe to rerun after a commit that landed, such as a find-or-create; others need
the work tracked in #203.

A rerun multiplies with Rebus's own redelivery: an operation that handles a message and fails after its last rerun is
redelivered by Rebus, and each delivery reruns again.

### Idempotency keys

A client that sends a request twice (a double submit, or a retry after a network error or a 5xx) can have the second send
answered with the first's result, its change committed once. An operation opts in; the store keeps one record per
request, committed in the same unit of work save as the operation's change. The decision and its reasoning are
[ADR 0003](adr/0003-replaying-a-repeated-request-from-an-idempotency-store.md).

#### Opting in

```csharp
using Blueprint.Idempotency;

[HttpPost]
[MustBeAuthenticated]
public partial class StartTemplateExportCommand : ICommand<ExportJobApiResource>
{
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }
}
```

One property marked `[IdempotencyKey]` (in `Blueprint.Idempotency`), of the `IdempotencyKey?` value type (see
[The `IdempotencyKey` type](#the-idempotencykey-type)); any other type, a `string` included, is refused with BPP011.
Blueprint owns the header: the attribute
alone binds the property from `Idempotency-Key`, the header of the IETF draft draft-ietf-httpapi-idempotency-key-header,
so no `[FromHeader]` is needed. A `[FromHeader("Idempotency-Key")]` beside it is accepted but redundant; any other
binding (`[FromHeader]` of another name, `[FromQuery]`, `[FromBody]`, `[FromCookie]`, `[FromRoute]`,
`[FromAuthContext]`) is refused with BPP011. A key sent as the draft's quoted Structured Field String (`"abc"`, with
`\"` and `\\` escapes) is unquoted, so it is the same key as `abc` sent bare. A browser client needs `Idempotency-Key`
in the app's CORS `Access-Control-Allow-Headers`. The key brings the
`db-concurrency-conflict` rerun with it (see [Rerunning an operation whose save is refused](#rerunning-an-operation-whose-save-is-refused)),
which is how a concurrent duplicate ends up replaying the winner, so no `[RetryOn]` is needed; one the operation declares
anyway keeps its `Times`, and policies it names for anything else run first. The sample app's `StartTemplateExportCommand`
is a worked example.

#### The `IdempotencyKey` type

`IdempotencyKey` (in `Blueprint.Idempotency`) is a `readonly struct` that is only ever a valid key: it is made by
`IdempotencyKey.Parse` and `TryParse` (it implements `IParsable<IdempotencyKey>`), which check that the value, once a
quoted key is unquoted, is 1 to 255 characters of visible ASCII and space (`%x20-7E`, a Structured Field String's
characters) and not only spaces. `Value` is the unquoted value, and keys compare ordinally, as the store compares them.

- **Binding.** The `Idempotency-Key` header is read by the key's own check, so a header that is not a key is the
  `idempotency_key_invalid` 400, with a detail saying why, not a binding failure. An empty header is no key (`null`).
  The 400 is answered when the request is bound, before authorisation, as any other header that cannot be bound is.
- **JSON.** Written as a plain string, its value; a string read from JSON is that value, not unquoted, and one that is
  not a key fails the read with a `JsonException`.
  A source-generated serializer context picks the converter up from the type.
- **Clients.** A typed client and an `[Expose]` gateway send it as the header, bare, or quoted when its value itself
  starts and ends with a quote or starts or ends with a space, which HTTP drops from a header value
  (`IdempotencyKey.ToHeaderValue()`), so the host reads back the same key. A gateway's copy of
  the property keeps the type, so the gateway refuses a header that is not a key before it forwards anything.
- **OpenAPI.** Its header is a string with `minLength: 1`, `maxLength: 512` and the pattern `^[ -~]*[!-~][ -~]*$`
  (`IdempotencyKey.Pattern`) under every schema naming, Legacy included. The 512 bounds the header (`IdempotencyKey.MaxHeaderLength`): a key of 255 may be sent quoted, every character escaped; the key read from it is still at most 255.
- **Declare it nullable.** A non-nullable `IdempotencyKey` key, forwarded or not, is refused with BPP011: a request without a key would leave
  it `default(IdempotencyKey)`, which has no `Value`.
- **No lengths of its own.** A key's `[StringLength]`, `[MaxLength]` or `[MinLength]`, forwarded or not, is refused with
  BPP011: its lengths are the type's, 1 to 255.

A key declared as a `string`, as 3.4.0 allowed, is refused with BPP011. To upgrade, declare the property
`IdempotencyKey?`, remove any length attribute from it, and set it in process with `IdempotencyKey.Parse` (or
`TryParse`); a key sent over HTTP needs no change, unless it has a character outside visible ASCII and space, which is
now refused.

#### The key is optional unless you force it

Opting an operation in does **not** make clients send a key, as a public API cannot make its older
clients upgrade. A request **with** a key gets the store: a repeat is replayed, and a changed request is a 422. A request
**without** one runs as it would without the store: nothing is looked up or recorded, and a rerun simply
runs it again. An empty key counts as none, as a property that defaults to `""` cannot tell an absent header from an
empty one.

Force the key where you control the clients too:

| Scope | How |
| --- | --- |
| One operation | `[IdempotencyKey(Required = true)]`, for example a billing operation |
| Every operation of an app | `RequireIdempotencyKeys()` in `AddBlueprintApi`, for example an internal app whose clients you control: `services.AddBlueprintApi<InternalApp, InternalAppExecutor>(b => b.RequireIdempotencyKeys())`. Only the app that call registers is forced: another `AddBlueprintApi` in the same host keeps its keys optional |

Either sets `ApiOperationDescriptor.IdempotencyKeyForced`, which the pipeline and the OpenAPI document both read. A forced
key's missing or empty value is a 400, and its header is `required`. An `[Expose]` gateway, and a `Forwarded` key, follow the
same rules: the gateway copies the inner operation's `Required`, and an app's `RequireIdempotencyKeys()` forces its gateways
and forwards too. A gateway or forward stores nothing, but checks the key itself before it forwards anything: a missing
forced key, or one `IdempotencyKey` refuses (only whitespace, over 255 characters, or a character outside visible ASCII and space), is a 400 there, without a round trip.

#### Opting a whole app in

An app whose commands declare no key property can take the key for all of them at once (#242):

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(b => b.UseIdempotencyKeys());
```

Every **eligible** command of that app then reads the key from the request, with no change to the command: the context's
`ApiOperationContext.IdempotencyKey` (an `IdempotencyKey?`, set with `IdempotencyKey.Parse`) when an in-process caller or
a test set it, else the `Idempotency-Key` header, quoted or bare, read through the same check as a declared key's, so a
header that is not a key is the `idempotency_key_invalid` 400. The lookup, replay, 422, record, scope and retention are a
declared key's. Another `AddBlueprintApi` in
the same host is left as it is.

| | |
| --- | --- |
| **Eligible** | An `ICommand<T>` that a declared key would be accepted on (a non-generic `ICommand`'s result is known only at run time, so it is not covered): none of BPP009's refusals, not `[AllowAnonymous]`, a result BPP012 accepts and BPP013 does not warn of (a redirect or another `HttpResult` is never recorded), no `[IdempotencyKey]` of its own, not an `[Expose]` gateway or a declared forward, and no `IFormFile` property, whose bytes the request hash does not cover. `ApiOperationDescriptor.AppWideIdempotencyKeyEligible` says which, and `AppWideIdempotencyKey` which an app covers |
| **Ineligible** | **Skipped, not refused**: it builds and runs as before, with no key read. A command returning a self-queried resource event (a legacy `ResourceEvent<T>`, a `DeferredResourceEventResult<T>`) is ineligible until it returns a `ResourceEventResult<T>` with its data |
| **Rerun** | The `db-concurrency-conflict` rerun that replays a concurrent duplicate applies only to a request that sent a key to an opted-in app. Any other request runs with the command's own `[RetryOn]` policies, as before |
| **A declared key** | Wins: a command with its own `[IdempotencyKey]` keeps its property, `Required` and `RetainForHours` |
| **Forcing** | `RequireIdempotencyKeys()` forces the app-wide key too: a request without one is a 400 |
| **Forwards** | `BlueprintHttpClient.ForwardAsync(context, …)`, which every `[Expose]` gateway calls, sends the caller's key on as the upstream `Idempotency-Key`, unless `CallOptions.ModifyRequest` set one, which is sent as it is. A key the inner operation's own key property carries (an `[Expose]` or `Forwarded = true` copy of the caller's) is sent in its place, derived the same way (#253), so callers an upstream credential authenticates as one service identity never share a record. The key is sent derived, one per forward: the SHA-256 hex of the operation forwarding, the operation forwarded to, the caller's id (the user context's, else the name identifier or `sub` claim of the context's principal, which the host copies the request's user into, with the claim's issuer), the caller's key and the forward's ordinal among its context's forwards to that operation, so a second forward to the same operation is not taken for a repeat of the first, no forward's key is one a caller or another hop could send, and a retry forwarding in the same order sends the same keys. A key the inner app would refuse (one `IdempotencyKey.TryParse` refuses: only whitespace, over 255 characters, or a character outside visible ASCII and space) is sent on as it came, for it to refuse with a 400. A caller with no identity forwards no key, neither its own nor one the inner operation's key property carries (an `[Expose]` or `Forwarded = true` copy of the caller's); only one `CallOptions.ModifyRequest` sets is sent. Such callers are told apart by nothing but their keys, and a declared key refuses a request with no caller id; an inner operation with `Required = true` answers a caller-less forward with its 400. A forward that does not pass its context sets the header with `CallOptions.ModifyRequest`, or its client is registered with `ForwardIdempotencyKey()` |
| **Typed clients** | Opt in per client registration, `services.AddBlueprintClient<IApi, Api>(…).ForwardIdempotencyKey()` (#251): every call the client makes without a key, such as a typed client's, while a Blueprint operation serves an HTTP request, sends that request's key on, derived exactly as a forward's. A key the call already has wins (`ModifyRequest`, the operation's own key property, a forward's), and a forward that passes its context decides its own, so one from a nested execution stays without a key. Nothing is sent outside an HTTP request (background work, message handlers), for a caller with no identity, or when the request sent no key. The host finds the serving operation for the client by setting each request's root `ApiOperationContext` in its features, so a call from an operation executed in-process derives its key from the root's |
| **OpenAPI** | A covered command documents the header (optional unless forced, 1 to 512 characters matching `IdempotencyKey.Pattern`, under every naming, Legacy included) and the 400 and 422, as a declared key does |
| **Store** | Required as for a declared key: the host does not start without one, and the error lists the covered commands |

A command Blueprint.Rebus delivers is marked anonymous, and an anonymous operation never takes the app-wide key, so a
delivery runs as before, even where `RequireIdempotencyKeys()` forces keys; the Rebus inbox (#239) deduplicates
deliveries by message id on its own.

#### Registration

| Where | Call |
| --- | --- |
| An app using `AddMarten()` | `services.AddMartenIdempotencyStore()`, next to `AddBlueprintMarten()` (or `AddBlueprintMartenWithTenancy()`): the records are inserted into the operation's own `IDocumentSession`, so they live in the app's database and commit with its change |
| An app that builds its own `StoreOptions` | `options.AddBlueprintIdempotencyRecords()` on them as well: the `ConfigureMarten` callback `AddMartenIdempotencyStore()` registers is only applied to a store `AddMarten()` builds, and until the document is configured the store refuses to find or add a record |
| Tests | `services.AddInMemoryIdempotencyStore()` (Blueprint.Testing), after the app's own `IUnitOfWork` is registered: it wraps that unit of work so its save writes the scope's records |

The document is conjoined (one set of records per tenant) and its schema migrates with the app's.

#### Failing hard

- An opted-in operation, or a command an app's `UseIdempotencyKeys()` covers, and no `IIdempotencyStore` registered:
  **the host does not start**, and the error lists the operations (`IdempotencyStoreStartupCheck`; test hosts
  included). The first call throws too, for a host that skips hosted services. Running the handler without idempotency
  is never a fallback.
- A key of **only whitespace**, **over 255 characters**, or with a **character outside visible ASCII and space**, is a **400**, forced or not. A **missing** or empty key is a
  400 only where the key is forced.

The OpenAPI document says so:
- the `Idempotency-Key` header is `required` only where the key is forced, and is then never `nullable`; it has
  `minLength: 1`, `maxLength: 512` (a quoted key's header) and `IdempotencyKey.Pattern` either way, under every schema naming, Legacy included, an app-wide key's too, although
  Legacy writes no other parameter constraints;
- the 400 is listed for every operation with a key, forced or not, as a key that is sent can always be invalid;
- the 400 and the 422 below are listed as problem responses, as the `PipelineHelpers.IdempotencyKeyInvalid` and `PipelineHelpers.IdempotencyKeyReused` factories, so under Legacy naming they carry those factories' examples as well. Their problem types are the codes
  `idempotency_key_invalid` and `idempotency_key_reused`, so the Legacy examples are keyed `IdempotencyKeyInvalid` and
  `IdempotencyKeyReused`. Where the operation already has a response at that status, its Legacy description is the
  titles joined when the status has only problem factories, and otherwise the status's own (a 422's
  "Validation failure"): a response's description is never null.

#### What the pipeline does

After authorisation and validation, before the unit of work begins, the generated pipeline looks the key up:

| Finds | Answer |
| --- | --- |
| No live record | Runs the handler. A result with a status below 400 is added to the store before the save, so the record and the change commit together. Any other result records nothing, so a retry runs the handler again |
| A record with the same request hash | A **replay**: the result is rebuilt from the record, its links are regenerated against the current request's base URI, its status code is restored (and, for a 200, the headers the result set), and `Idempotent-Replayed: true` is added. The handler does not run and no unit of work begins |
| A record with a different request hash | **422**: the key was used for a different request |
| An expired record | Treated as absent |

The request hash is SHA-256 of the bound operation serialised with the app's JSON context, without the key property,
properties bound from the caller's auth context, and system properties such as a `CancellationToken`.

A **concurrent duplicate** finds no record, runs, and clashes on the insert: a refused save, which the key's rerun repeats in a
fresh scope, where the lookup finds the winner's record and replays it. That guarantee holds under READ COMMITTED (Marten's
and PostgreSQL's default); under REPEATABLE READ or SERIALIZABLE the second writer is refused with SQLSTATE 40001
instead. A nested execution ignores the key: its root owns the save.

#### Resource events

An operation that answers with a resource event whose data its handler gave is replayed too (#213):
`ResourceEventResult<T>` and `KeyOnlyResourceEventResult`. A replay answers only with what was stored; it never loads
the resource again.

| | |
| --- | --- |
| **What is recorded** | `IdempotencyRecord.ResourceEvent`: the event's kind, id, change type and resource id, the metadata and changed values the handler gave it, and its correlation id. A `ResourceEventResult<T>`'s data is `IdempotencyRecord.Content`, as the handler gave it; a `KeyOnlyResourceEventResult` has none. **Never its `SecureData`**, which no part of the record holds |
| **When** | As for any result, before the pipeline's save, so the record and the change commit together |
| **The replay** | Rebuilds the event the handler answered with, from the record. Its links, `href` and, for a created event, the 201's `Location` are made again for the current request |
| **Status** | 201 (created), 200 (updated) or 204 (deleted) |

**A self-queried resource event is refused (BPP012):** a `DeferredResourceEventResult<T>`, or a legacy `ResourceEvent`,
`ResourceEvent<T>`, `ResourceCreated<T>`, `ResourceUpdated<T>` or `ResourceDeleted<T>`. Its data is loaded by the self
query after the save, so it cannot be in the record that save writes, and a replay would have to load the resource again.
That is not idempotent: a later change would answer the repeat with something the first request never returned. A query
runs no self query, but such an event is never recorded either, so it is refused there too. Return a
`ResourceEventResult<T>` with its data instead.

A replay of a resource event does not repeat what the first answer did after its save: its audit, outbox commit and
background tasks. A replay answers without the event's `SecureData`, which the first answer's envelope carried.

BPP012 also refuses a non-generic `ResourceEventResult` or `ResourceEvent`, whose data a replay cannot read back as one
type, and an event whose resource has `Expandable<T>` properties, which a replay would answer unexpanded.

**Only the pipeline's save is held to the key.** The record commits with the save the pipeline makes after the handler.
A save made before it, by a nested command or by the handler itself, has already committed by then. A duplicate that
clashes on the record, or a root that then fails, leaves that earlier change in place, and a duplicate sent at the same
time makes it twice. Give an opted-in operation one save, the pipeline's, and move outside writes into outbox messages
(ADR 0003).

On a replay a Blueprint pipeline logs the key at Information level (`IdempotentReplay`), so a key that is sensitive in your
system is logged.

#### The flow end to end

A request through an `[Expose]` gateway to the operation that holds the store, by a declared key or its app's
`UseIdempotencyKeys()`. The gateway stores nothing: it sends the `Idempotency-Key` header on, whether or not either
operation has a key property, and passes the answer back. A replay, the 400 and the 422 for a reused key come back as
they were: the 422 keeps its `idempotency_key_reused` problem type through the gateway (#235). A client calling the
operation directly skips the gateway's two steps.

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant G as Gateway ([Expose])
    participant P as Operation pipeline
    participant S as Idempotency store
    participant H as Handler
    participant DB as Database (one unit of work)

    C->>G: POST with Idempotency-Key header
    G->>P: Forward, Idempotency-Key header sent on derived from the caller (from its own key property, or the caller's request)
    P->>P: Authorise and validate
    alt Key of only whitespace, over 255 characters or not visible ASCII and space, or missing where forced
        P-->>G: 400 idempotency_key_invalid
    else No key, and the key is not forced
        P->>H: Run the handler, with nothing looked up or recorded
        H-->>P: Result
        P-->>G: Answer
    else Key present
        P->>S: Find a record for operation, caller and key (tenant-scoped)
        alt Record found with the same request hash
            S-->>P: Stored status, headers and content, or resource event
            P->>P: Rebuild the result and regenerate its links (and a 201's Location)
            P-->>G: First answer, Idempotent-Replayed true
        else Record found for a different request
            P-->>G: 422 idempotency_key_reused
        else No record, or only an expired one
            P->>DB: Begin the unit of work
            P->>H: Run the handler
            H-->>P: Result
            opt Status below 400
                P->>S: Add the record, without SecureData (Insert into the same session)
            end
            P->>DB: Save the change and the record together
            alt Save commits
                DB-->>P: Committed
                P-->>G: Answer
            else Insert refused (a concurrent request with the key won)
                DB-->>P: Concurrency conflict, rolled back
                Note over P: The key's db-concurrency-conflict rerun, in a fresh scope (an app-wide key: only when one was sent)
                P->>S: Find the winner's record
                S-->>P: Winner's record
                P-->>G: Winner's answer, Idempotent-Replayed true
            end
        end
    end
    G-->>C: Answer passed back as it was
```

#### Scope

A key is scoped to the **operation, the caller (`IUserAuthorisationContext.Id`) and the tenant**, so one caller never
gets another's result. The operation is its type's full name, not its descriptor name, so two apps sharing a store, or a
gateway and the operation it exposes, never answer each other's keys; moving or renaming the type starts its keys
afresh. An `[AllowAnonymous]` operation is refused at compile time (BPP010), and a request that reaches the
pipeline with no caller id is refused when it runs, as the scope could not keep one client from replaying another's.

#### What a replay does not repeat

A replay returns before the steps after the save, so it does **not** run the outbox commit, the audit, the background
task flush or resource expansion again: those happened for the first request. For the same reason an `[IdempotencyKey]`
result with expandable properties is refused (BPP012), as is a self-queried resource event, which a replay could only
answer by loading the resource again ([Resource events](#resource-events)).

#### Compile errors

| ID | Refuses |
| --- | --- |
| [BPP009](diagnostic-reference.md) | `[IdempotencyKey]` on an operation its rerun cannot run: `[DoNotSaveChanges]`, `[NoRebusTransaction]`, a `Stream` property or a background task |
| [BPP010](diagnostic-reference.md) | `[IdempotencyKey]` on an `[AllowAnonymous]` operation |
| [BPP011](diagnostic-reference.md) | More than one `[IdempotencyKey]` property, one that is not an `IdempotencyKey?` (a `string` included), one with a length attribute of its own, one bound from anything but the `Idempotency-Key` header, or a `RetainForHours` outside 1 to 87600 |
| [BPP012](diagnostic-reference.md) | A result that cannot be stored and replayed: a file, stream, proxy or plain-text result, a resource event with no declared resource type (non-generic `ResourceEventResult` or `ResourceEvent`), a self-queried resource event (`DeferredResourceEventResult<T>`, a legacy `ResourceEvent`), content with `Expandable<T>` properties, content that is an abstract class or an interface, or a `Results<>` union of more than one content type |
| [BPP013](diagnostic-reference.md) | A warning, not a refusal: a `RedirectResult` or another `HttpResult` (not plain text or proxied) is never recorded, so a repeat with the same key runs again |

The `[RetryOn]` refusals (BPRT001 to BPRT006) apply as well to any `[RetryOn]` the operation declares.

#### Retention and clean-up

A record answers a repeat for **24 hours** by default. Set it for one operation with `[IdempotencyKey(RetainForHours = n)]`
(1 to 87600, ten years), or for all of them with `services.Configure<IdempotencyOptions>(o => o.Retention = ...)`. After
that the key is free and a retry does the work again.

`AddMartenIdempotencyStore()` also registers a hosted service that deletes expired records in every tenant of the default
database, configured with `ExpiredIdempotencyRecordCleanupOptions`:

| Option | Default | |
| --- | --- | --- |
| `Interval` | 1 hour | How often expired records are deleted |
| `Enabled` | `true` | Turn it off where another job removes them; an expired record is never replayed whether or not it is deleted |
| `BatchSize` | 10000 | Records one delete statement removes; a pass repeats until one deletes fewer |

It runs on the **default database only**: a database-per-tenant store's tenant databases are not cleaned, so remove their
expired records another way.

It resolves `IDocumentStore` in a scope of its own for each pass and for its start check, so an app may register the store
as a singleton or as a scoped decorator over one, with scope validation on.

#### Other things to know

- **An `[Expose]` gateway** carries the key property, copied as `[IdempotencyKey(Forwarded = true)]`, and forwards the `Idempotency-Key` header, but is not itself opted in
  and needs no store: the store belongs where the work commits. Its OpenAPI document describes the header as the inner
  operation forces it (the copy keeps `Required`), or as its own app does with `RequireIdempotencyKeys()`, and lists the
  400 and 422, which the gateway passes back from the inner operation.
- **A hand-written forward** that binds the key itself and sends it on marks it `[IdempotencyKey(Forwarded = true)]`,
  which binds it from the `Idempotency-Key` header as a stored key is. The key is then only forwarded: no store, no rerun, none of BPP009 to
  BPP012, no lookup or record, and the startup check does not ask for a store. The OpenAPI document describes it as an
  `[Expose]` gateway's: the 400 and 422 listed, and the header required where it is forced, with
  `[IdempotencyKey(Forwarded = true, Required = true)]` or the app's `RequireIdempotencyKeys()`. The forward must send
  the header on, or a downstream operation that forces its key answers every request with the 400. A forward that passes
  its context sends the key derived from the caller, as an `[Expose]` gateway's does (#253).
- **A strict serializer policy or an AOT app** must register each opted-in operation in its serializer context
  (`[JsonSerializable(typeof(StartTemplateExportCommand))]`), because the request hash falls back to reflection for an
  operation the context does not know.
- A replay is not byte-identical to the first answer: links are made again for the current request.
- **What runs after the save is not redone.** The record commits with the change. If something after the save fails, a
  repeat of the key is answered from the record and does not run it again: an `IMessageOutbox` that commits outside the
  database transaction, or the background task flush. Keep such work in the database transaction.
- **The store must write to the session the unit of work saves.** `AddMartenIdempotencyStore()` adds the record to the
  scope's `IDocumentSession`. An app whose `IUnitOfWork` saves a different session saves no record, and every repeat
  runs again. `AddInMemoryIdempotencyStore()` refuses a record when the scope's `IUnitOfWork` is not the one it wraps; the
  Marten store cannot tell.

### Rebus inbox

Rebus delivers at least once, so a message can arrive again after it was handled. An app opts in by registering a
message inbox, `IMessageInbox` (`AddMartenMessageInbox()`). With an `IUnitOfWork` too, and an outbox enlisted in its Rebus
transactions (an `IRebusTransactionEnlistment`), it drops such a redelivery: it is acknowledged without running its
handler. The inbox is its own store, independent of the idempotency store: an entry says only that a message was handled,
and registering `AddMartenIdempotencyStore()` does not turn the inbox on. Reasoning:
[ADR 0004](adr/0004-dropping-a-redelivered-rebus-message-with-an-inbox.md).

```mermaid
flowchart TB
    Q[("Rebus input queue")] -->|"delivery, rbs2-msg-id"| ACT["BlueprintApiActivator"]
    ACT --> OP["Generated pipeline (operation message)"]
    ACT --> PH["Plain IHandleMessages#lt;T#gt;"]
    OP --> LOOK{"RebusInbox: looked up before the handler"}
    PH --> LOOK
    LOOK -->|"live entry"| DROP["Acknowledged and dropped: no handler, nothing saved or sent"]
    LOOK -->|"no entry"| HANDLER["Handler runs"]
    HANDLER -->|"succeeded"| MARK["RebusInbox marks the message handled"]

    subgraph TX ["One database transaction: the unit of work save"]
        CHANGE["Handler's change"]
        ENTRY["MessageInboxEntry: queue + message id, expiry"]
        OUTBOX["Outbox rows: what the handler sent"]
    end

    HANDLER --> CHANGE
    HANDLER -->|"sends"| OUTBOX
    MARK --> ENTRY
    TX -->|"committed"| ACK["Acknowledged"]

    LOOK <-->|"HasHandledAsync / MarkHandled"| INBOX[["IMessageInbox (opt in per app)"]]
    INBOX --- MARTEN["MartenMessageInbox: AddMartenMessageInbox()"]
    INBOX --- MEMORY["InMemoryMessageInbox: AddInMemoryMessageInbox(), tests"]
    MARTEN --> DB[("App database: conjoined entries table")]
    CLEAN["ExpiredMessageInboxEntryCleanupService, hourly"] -->|"deletes expired entries"| DB
```

**The outbox is required.** Without one, a handler's sends, and what is published during the save, go to the transport
after the save has committed the inbox record; a send that then failed would leave the retry dropped and the message
lost. So in a transaction with no enlistment the inbox is off, and a redelivery runs the handler again, as before.

#### How it works

1. Before the handler runs, the message id is looked up in the inbox.
2. A live entry: the delivery is acknowledged and dropped. Nothing is saved, sent, audited or flushed.
3. No record: once the handler has succeeded, and straight before the save that commits its change, a record is added to
   the handler's own unit of work and commits with that change. A handler or save that fails commits no record, so
   Rebus's retry runs the handler again. Not before the handler, so a save the handler or a nested command makes on its
   own never commits it.
4. A delivery whose handler defers or forwards the message it is handling (through the `IBus` `AddBlueprintRebus`
   registers) is not recorded: that copy is sent after the save, outside any outbox, so a redelivery runs the handler
   again rather than be dropped with the copy lost. The deferred copy is recorded when it is handled.
5. Nor is a delivery recorded whose scope holds background tasks not yet dispatched (`IBackgroundTaskBuffer`, which
   `BackgroundTaskScheduler` implements): they are dispatched after the save, so a failed dispatch is retried rather than
   dropped. A scheduler that cannot say is taken to hold some. The same goes for an `IMessageOutbox`, which the pipeline
   commits after the save: not recorded while it may hold messages (`IMessageOutboxBuffer`).

Two deliveries of one message at once both run; the second's save clashes with the first's record and is refused.
`[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]` reruns it (so does the rerun an `[IdempotencyKey]` property implies),
or Rebus retries it, and the rerun is dropped.

An entry (`MessageInboxEntry`) is its id, when the handler succeeded and when it expires; nothing else. Its id is
`MessageInboxEntry.CreateId(queue, messageKey)`:

| Id part | Value |
| --- | --- |
| queue | the receiving queue's address, so one id published to several queues is handled once by each |
| message key | the `rbs2-msg-id` header, which redelivery, deferral, forwarding and an outbox all keep, with its `%` and `#` escaped; a deferred copy adds `#defer-` and its `rbs2-defer-count`, so it is handled when it comes back, and no message id can be mistaken for a deferred copy's |

It covers both kinds of handler:

- **An operation delivered as a message:** the generated pipeline checks once the tenant is resolved and the operation
  authorised and validated, straight after the outbox is enlisted, in each `[RetryOn]` attempt's own scope. Not a nested
  execution (its root's record covers it), nor an operation a handler executes.
  The record is added in a step of its own once the handler's result succeeded.
- **A resource event's self query** saves before it loads, and the record, added before the self query, is in that save;
  a dropped redelivery runs neither the handler nor the self query.
- **Plain `IHandleMessages<T>`:** `BlueprintApiActivator` checks once per delivery, before any handler runs, and adds the
  record in the commit callback that saves the unit of work, which runs only when every handler succeeded. A dropped
  delivery's callback saves and releases nothing.

#### Registration and options

```csharp
services.AddMartenMessageInbox();                                   // turns the inbox on
services.Configure<RebusInboxOptions>(o => o.Retention = TimeSpan.FromDays(14)); // default 7 days
```

| App | Register |
| --- | --- |
| An app using `AddMarten()` | `services.AddMartenMessageInbox()`, next to `AddBlueprintMarten()` (or `AddBlueprintMartenWithTenancy()`): entries are inserted into the handler's own `IDocumentSession` and commit with its change; each belongs to the session's tenant |
| An app that builds its own `StoreOptions` | `options.AddBlueprintMessageInboxEntries()` on them as well; until the document is configured the inbox refuses to look up or mark an entry |
| Tests | `services.AddInMemoryMessageInbox()` (Blueprint.Testing), after the app's own `IUnitOfWork`; `InMemoryMessageInboxEntries.Committed` shows what was written |

`AddBlueprintRebus` reads the input queue address from the transport. An app that passes a `BlueprintApiActivator` to
`Configure.With` itself sets `activator.InputQueueAddress`, or every queue's entries share the queue `unknown`.

`AddMartenMessageInbox()` also registers `ExpiredMessageInboxEntryCleanupService`, which deletes expired entries in every
tenant hourly; configure it, or turn it off, with `ExpiredMessageInboxEntryCleanupOptions` (`Interval`, `BatchSize`,
`Enabled`). An expired entry never drops a delivery whether or not it has been deleted. A non-positive retention fails
the delivery.

#### Opting out

`[NoRebusInbox]` on an operation, a plain handler or a message type runs a redelivery again. A delivery is out when its
message type or any handler resolved for it has the attribute: the handlers share one transaction and one record. Use it
only for a handler that is safe, and meant, to run again.

Also out: an operation with `[DoNotSaveChanges]` (no save writes the record), and every message of an app with no message inbox registered.

An operation with `[NoRebusTransaction]` is not in the inbox: it opens no Rebus transaction of its own for an outbox to be
enlisted in.

#### What it cannot cover

The inbox records a delivery only when it commits. An outside call made before a crash or a failed save was made, but
nothing records it, so the retry makes it again; so does the loser of two concurrent deliveries. Outside steps still
send a key derived from the message id, the same on every attempt, or look up before they create.

Nor can it see work queued after the record is added, straight before the save: a background task or outbox message
queued by an app's own session listener during the save, by a resource event's self-query handler, or by a resource
expander comes after the inbox's checks, so a failed dispatch of it would leave the retry dropped. Nothing in Blueprint
queues work in those places; an app whose code does should write that work through its outbox in the save's transaction,
or mark the message `[NoRebusInbox]`.

Replaying a message from the error queue that had **not** committed runs it; one that had is dropped. Send it with a new
id to run it again.

### Multi-Tenancy Gap

Blueprint.Rebus does **not** extract tenant context from message headers. S365 services that propagate tenant ID via Rebus headers should implement a custom `IBackgroundTaskContextProvider` or extract headers in a pipeline contribution.

For a plain `IHandleMessages<T>` handler, Blueprint resolves no tenant at all. `BlueprintApiActivator` calls the
`IRebusTransactionEnlistment`s, and resolves the handlers and their scoped dependencies, in a scope where no tenant has
been set, so a tenant-scoped service resolved there (Signature365's Marten session, for example) gets its untenanted
fallback. An enlistment must therefore not depend on a tenant. Legacy Blueprint ran a received message the same way:
its message pipelines set the tenant only for an authenticated identity (for example
`FieldDefinitionDeletedEventExecutorPipeline.cs:51-56` at Signature365 `8b40ecc961`), and its activator built the
operation's context with no identity (`Symprex.Signature365.BlueprintRebus/BlueprintApiActivator.cs:90-100`). So the
session that its `UseMartenAsOutboxMiddleware` and the handler shared was the untenanted `IdentitySession()`
(`Symprex.Signature365.Common/Data/Marten/MartenRegistry.cs:87-96`).

---

## Blueprint.Tasks.Hangfire

**NuGet:** `Blueprint.Tasks.Hangfire` | **Source:** `src/Blueprint.Tasks.Hangfire`

### What It Provides

| Abstraction | Class | Purpose |
|---|---|---|
| `IBackgroundTaskScheduleProvider` | `HangfireBackgroundTaskScheduleProvider` | Enqueue/schedule/continuation |
| `IRecurringTaskProvider` | `HangfireRecurringTaskProvider` | Cron-based recurring tasks |
| Job entry point | `HangfireTaskExecutor` | Executes tasks through `TaskExecutor` pipeline |
| DI activation | `ServiceProviderJobActivator` | Per-job DI scopes |
| Retry config | `TaskAutomaticRetryJobFilter` | Per-task retry attributes |
| Dashboard | `HangfireBackgroundTaskWrapper` | Friendly display names |

### Registration

```csharp
services.AddBlueprintApi<MyApp, MyAppExecutor>(blueprint =>
{
    blueprint.AddBackgroundTaskScheduler<HangfireBackgroundTaskScheduleProvider>();
});

// Hangfire configuration (separate from Blueprint)
services.AddHangfire(config => config
    .UseSqlServerStorage(connectionString)
    .UseServiceProviderActivator());

services.AddHangfireServer();
```

### S365 Migration Mapping

| S365 Pattern | Blueprint Equivalent |
|---|---|
| `BackgroundJob.Enqueue(...)` | Pipeline auto-flushes via `IBackgroundTaskScheduleProvider` |
| Recurring jobs | `IRecurringTaskProvider.AddOrUpdateAsync(taskType, cron)` |
| Per-task retry | `[AutomaticRetry(N)]` attribute on task type |
| Queue routing | `[Queue("name")]` attribute on task type |

### Trace Context

Blueprint.Tasks.Hangfire propagates `traceparent`/`tracestate` headers into background execution, enabling distributed tracing across HTTP → background task boundaries.

### Multi-Tenancy Gap

Background tasks do **not** automatically restore tenant context. Services should implement `IBackgroundTaskContextProvider` to extract tenant ID from task headers and restore the ambient tenant.

---

## Blueprint.HttpClient

**NuGet:** `Blueprint.HttpClient` | **Source:** `src/Blueprint.HttpClient`

### What It Provides

| Abstraction | Class | Purpose |
|---|---|---|
| Typed HTTP client | `BlueprintHttpClient<TApp>` | Calls Blueprint APIs using operation types. Generated extension methods on it are emitted only for an app carrying `[BlueprintHttpClientExtensions]` |
| Concrete transport | `BlueprintHttpClient` | The non-generic transport every Blueprint HTTP call goes through: sends a call with the HTTP method and URL its caller resolved, maps failures, and hands a success response to the reader its caller chose. `BlueprintHttpClient<TApp>` and generated typed clients both call it |
| Generated typed client | `[BlueprintClient]` + `[BlueprintClientInclude]` | A hand-written `partial` class completed by the source generator into `I{Class}` plus its implementation (see [Typed Clients](#typed-clients)) |
| Upstream credentials | `IUpstreamCredential`, `BearerTokenCredential` | Authenticates every request a typed client sends |
| DI registration | `AddBlueprintHttpClient<TApp>()` | Registers typed `HttpClient` |
| Fault handling | `BlueprintApiException` | An `ApiException` carrying the failed call's problem (see below) |

### Registration

```csharp
// In the gateway service
services.AddBlueprintHttpClient<TargetServiceApp>(client =>
{
    client.BaseAddress = new Uri("https://target-service.internal/api/");
});
```

### Usage

```csharp
public class MyHandler
{
    private readonly BlueprintHttpClient<TargetServiceApp> _client;

    public async Task<TemplateResource> HandleAsync(GetTemplateQuery query, CancellationToken ct)
    {
        return await _client.SendAsync<TemplateResource>(query, ct);
    }
}
```

### How It Works

1. Resolves `ApiOperationDescriptor` for the operation type
2. Extracts HTTP method (Query→GET, Command→POST) and URL pattern
3. Substitutes `{PropertyName}` tokens in URL from operation properties
4. For GET: remaining properties → query string
5. For every other method (POST/PUT/PATCH/DELETE): operation serialized as JSON body, as legacy Blueprint's client sent it
6. `[FromHeader]` and `[FromCookie]` properties → request headers and cookies (see below)
7. Response: 2xx → deserialize, a 422 validation problem → `ValidationException`, other → `BlueprintApiException`. A 422 is a validation problem when it has an `errors` member, which every validation problem a host writes has, or names no `type`. A 422 problem of its own, such as an operation's `ApiExceptionFactory` with status 422, is a `BlueprintApiException` carrying its `type`, `title`, `detail` and extensions (#235)

#### Header and cookie properties

Every client — a typed client, `BlueprintHttpClient<TApp>` and a gateway's forward, `[Expose<TInner>]` included — sends an
operation's `[FromHeader("X-Name")]` property as the `X-Name` header and its `[FromCookie("name")]` property as the `name`
cookie, under the bound name verbatim (Symprex/blueprint#120). The generator implements `IHttpRequestHeadersBuilder` (in
`Blueprint.Runtime.Model`) on the operation, and the transport calls it for every send.

- **Written as the host parses it**, with the invariant culture, whatever the sending machine's: a `bool` as `true`/`false`,
  an enum as its name, a `DateTime` or `DateTimeOffset` in the round-trip (`O`) format, a number with `.` as its decimal
  separator. The host parses a `DateTime` with `DateTimeStyles.None`, so a UTC value arrives as the same instant in the
  host's local time. A cookie's value is escaped as a URI component, which the host unescapes.
- **Null or empty is not sent**, so the host leaves the property as it was. Nor is a property whose getter the operation
  cannot read, such as one private to a base class; the host still binds it. A collection property is not sent: the host
  binds one header or cookie value.
- **A value with a line break or a NUL is refused** with an `ArgumentException` naming the header, rather than sent, as
  it could end the header and start another. A cookie's value is escaped, so it cannot.
- **A content header has nowhere to go on a request without a body.** A property bound from a header .NET keeps on the
  content, such as `Content-Language`, is added to the body's headers. A GET, or another request with no body, has none,
  so the value is dropped and the host leaves the property as it was. Bind such a value from a request header, such as
  an `X-` one, if a bodyless operation must receive it.
- **All cookies go in one `Cookie` header**, after any cookies the request already carries.
- **The caller's own value wins.** The properties are added after `CallOptions.ModifyRequest`, an `OnConfigure` hook's
  options and every `WithRequestModifier` modifier have run, and a header, or a cookie of the same name, that one of them
  already set is left as it set it. A hook that adds the operation's header itself therefore still sends it once, its own
  value; to send nothing, leave the property null. `CreateRequest` (for `SendRawAsync`) adds them as it builds the
  request, so a caller that changes one there uses `Headers.Remove` first.
- **They stay in the JSON body** of a non-GET too, as the whole operation always has been sent; a Blueprint host reads the
  property from its header or cookie only.
- **An operation from a contract assembly built before this** does not implement the interface, so is sent as it was,
  without them; rebuild the contract with the current generator.

A hook that only existed to send such a property, such as a per-request hook that set
`Idempotency-Key` on particular operations, can be deleted.

Steps 3 and 4 are generated onto each routed operation as a public nested class, `Op.Http` (`BuildUrl`, and
`AppendQueryString` for a GET), unless the operation already uses the name `Http`. A class deriving from an operation
inherits `Http`, so inside it qualify an alias or namespace of that name (`global::System.Net.Http.HttpMethod`) or alias
it under another name.

For a `Results<T1, T2>` response type the client reads the member the host wrote, trying them in order: a
`StatusCodeResult` (e.g. `StatusCodeResult.Accepted`) when the status is its own and there is no body, a
`PlainTextResult` when the body is not JSON, and any other non-`OperationResult` type when it is JSON. `OkResult<T>`,
`CreatedResult<T>` and `AcceptedResult<T>` members are read back from their content at their own status (200, 201, 202),
wrapped in the result. A response that no member claims, a 204 included, throws `InvalidOperationException`: a default
union would hold no member at all.

An `OkResult<T>`, `CreatedResult<T>` or `AcceptedResult<T>` declared alone is read the same way, from its content, at any
2xx with a body: the host writes it as its content, never as the wrapper, so an `[Expose]` gateway or a
`BlueprintClientStub` answering `new AcceptedResult<T>(content)` gives back the result with that content and status.

A 204 for any other declared result is read by that result's reader, which is chosen once per result type. A result the
host writes with no body (`StatusCodeResult`, `HttpResult`, `OperationResult`, `object`, `HttpNoContentResult`,
`NoResultOperationResult`, `HttpAcceptedResult`, `KeyOnlyResourceEventResult`) is the singleton, or status-only result,
of the status; a 204 for any other result (a DTO, a `string`, an `OkResult<T>` read alone) is a contract mismatch and
throws `InvalidOperationException`, as legacy's client did, rather than returning the default. A JSON `null` for a
type that can hold one fails as a `response_empty` problem rather than returning `null`. The generated typed clients
below use these same readers, chosen at compile time.

`BlueprintApiException` is an `ApiException` with the problem the failure describes, as legacy S365's client threw,
so a caller matches it by `Type`/`Title`/`HttpStatus` and a pipeline that lets it escape answers with the same problem:

| Failure | Title / Type / HttpStatus / Detail |
|---|---|
| Problem details response, 4xx | carried through, with `Extensions` (all but `instance`, which legacy never carried) |
| Problem details response, 5xx | carried through, but `Detail` is "The remote server returned an internal error response"; the original is the `InnerException`'s message. `Extensions` are carried without `instance` or the `stackTrace` a host exposing exception details writes, so a gateway does not pass a development upstream's trace on |
| 404 whose body is not JSON | "The remote server responded Not Found" / `not_found` / 404 / "Response from {path} was 404" (the path, never the host) |
| Other body that is not JSON | "The remote server did not produce a valid JSON response" / `invalid_json` / the response status / the parser's message |
| Server unreachable, or the connection fails while the body is read | "The remote server did not respond" / `service_unavailable` / 500 / same as title; the `HttpRequestException`, or the `HttpIOException` of a body the send did not buffer (either names the host), is the `InnerException` |
| Timed out | "Timed out waiting for service response" / `service_timeout` / 408 / the cancellation's message |

`StatusCode` and `ResponseBody` still carry the raw response.

An `HttpClient` that answers at the headers (`HttpCompletionOption.ResponseHeadersRead`, or a handler that streams)
leaves the body to the reader, and `HttpClient.Timeout` does not cover that read: a body that stalls is bounded only by
the call's `CancellationToken`, so pass one with a deadline.

### Typed Clients

A typed client is a hand-written `partial` class that the source generator completes into an `I{Class}` interface (one method per included operation) and the class's implementation of it over a `BlueprintHttpClient`. It has the shape Signature 365's `ServiceApiSourceGenerator` clients have, so S365 gateways move over without changing their call sites. A call looks up no app or descriptor at run time: the HTTP method is a constant, the URL comes from the request builders generated onto the operation itself (`Op.Http`), and the response reader is chosen at compile time. The one run-time type check is on a body: an operation whose run-time type is derived from the declared one is written as that run-time type, because the declared type's metadata would drop the derived type's own members.

#### Attributes

| Attribute | Placement | Purpose |
|---|---|---|
| `[BlueprintClient]` | A `partial`, top-level, non-generic, non-static class, `public` or `internal` | Marks the class for completion. Optional `SerializerContext` property, see below |
| `[BlueprintClientInclude(typeof(Op))]` | The same class; repeatable | Adds one operation to the client. `Op` must be a concrete, non-generic class implementing `IOperation` that declares a result (`IReturn<T>`). An `[UnexposedOperation]` may be included: it is hidden from the published contract but still routed, so another service can call it |

Both attributes are `[Conditional("CODE_ANALYSIS")]`, so they leave no trace in the compiled assembly. An operation from a referenced contract assembly is included the same way as one in the same project, provided that assembly was built with Blueprint's source generator (it carries the request builders as metadata).

#### Generated signature and naming

Each include becomes exactly this method, on the interface and the class:

```csharp
Task<R> {Name}Async(Op operation, CallOptions? options = null, CancellationToken cancellationToken = default);
```

- `{Name}` is the operation's type name with one trailing `Command` or `Query` removed: `GetTemplateQuery` becomes `GetTemplateAsync`, `SignupTenantCommand` becomes `SignupTenantAsync`, and a type with neither suffix keeps its whole name (`HealthCheck` becomes `HealthCheckAsync`).
- `R` is the result the operation declares, exactly as written, not a wrapper. The HTTP method is the operation's own: its `[HttpGet]`, `[HttpPost]`… attribute, otherwise POST for an `ICommand` and GET for anything else. A GET carries the operation's other properties in the query string; every other method sends the operation as its JSON body.
- `CallOptions.ModifyRequest` is the per-call hook; it runs on the built request.
- `[FromHeader]` and `[FromCookie]` properties are sent as headers and cookies (see How It Works), after the hooks, which win.
- The interface also declares `I{Class} WithCredential(IUpstreamCredential credential)` and a copy of each public method the class declares.

#### Result types

The reader for `R` is the one `BlueprintHttpClient<TApp>` chooses at run time, so the two clients read every response identically. In order of precedence: a nested `StatusCodeResult` by its singleton; `Results<T1, T2>` by its members' readers (see How It Works); the bodiless reader for `StatusCodeResult`, `HttpResult`, `OperationResult` and `object`; `PlainTextResult`; a resource event; `ResourceEventResult<T>`; `OkResult<T>`, `CreatedResult<T>` and `AcceptedResult<T>` by their content; and JSON for anything else, `string` included. An include with no reader (for instance a `StatusCodeResult` subclass with no public static `Instance`) is reported as BPCL008 and left out.

#### Credentials

`IUpstreamCredential` is a context-free strategy: `ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)` is given the request alone, never the operation or the caller being served. `BearerTokenCredential(string token)` sets `Authorization: Bearer {token}`. `WithCredential` returns a new client that applies the credential to every request; it replaces any credential already set, and the original client is unchanged, so a shared client can be given a per-call credential cheaply:

```csharp
var result = await api
    .WithCredential(new BearerTokenCredential(jwt))
    .GetTemplateAsync(new GetTemplateQuery { Id = id }, cancellationToken: ct);
```

The credential is applied last, so it wins over an `Authorization` header the caller or a modifier set.

#### Extension points

The generated half leaves four hooks to the hand-written half. The worked examples are `RegionalOperationsApi` and `SampleContractApi` in `src/Blueprint.HttpClient.Tests`.

1. **Public methods are copied onto the interface.** Every public, non-generic instance method the class declares is repeated on `I{Class}`, so it is callable through the interface. A generic one is BPCL006; one named like a generated operation method or `WithCredential` is BPCL009.
2. **Readonly fields become constructor parameters.** A `readonly` instance field with no initialiser, whatever its accessibility, is taken by the generated public constructor, after `client`, as a parameter named after the field without its underscore and in camel case (`_endpoints` becomes `endpoints`), and is carried by every clone. A null is refused for a non-nullable reference type. A field named `_client`, `_credential` or `_requestModifier`, or one whose parameter would be `client`, `source`, `credential`, `requestModifier` or `modify`, is BPCL009.
3. **`partial void OnConfigure(Op operation, ref CallOptions? options)`** is declared once per included operation. Implement it to read the operation and shape the options for that call; assigning `options` replaces them. A call of an operation whose hook is not implemented is removed by the compiler. A replacement should chain the options' existing `ModifyRequest`, or the caller's modifier is lost.
4. **`protected I{Class} WithRequestModifier(Action<HttpRequestMessage> modify)`** returns a clone that also runs `modify` on every request. It is `private` when the class is `sealed`. It is not on the interface; expose it by writing a public method that calls it. Modifiers accumulate in the order added.

```csharp
[BlueprintClient]
[BlueprintClientInclude(typeof(FindTemplateCopiesQuery))]
[BlueprintClientInclude(typeof(SignupTenantCommand))]
internal partial class RegionalOperationsApi
{
    private readonly RegionEndpoints _endpoints;   // constructor parameter: endpoints

    // Copied onto IRegionalOperationsApi; built on the protected WithRequestModifier.
    public IRegionalOperationsApi ForRegion(string region)
    {
        var regionalBase = this._endpoints.Regions[region];

        return this.WithRequestModifier(message =>
        {
            var uri = message.RequestUri!;

            // A request is relative to the base address until a modifier resolves it, so one an earlier ForRegion ran on is
            // already absolute, and an absolute URI ignores the base it is resolved against: swap its host instead.
            message.RequestUri = uri.IsAbsoluteUri
                ? new UriBuilder(uri) { Scheme = regionalBase.Scheme, Host = regionalBase.Host, Port = regionalBase.Port }.Uri
                : new Uri(regionalBase, uri);
        });
    }

    // Per-operation hook: reads the operation, chains the caller's modifier. IdempotencyKey is bound from the Idempotency-Key
    // header, so the client already sends it; a hook that adds it too still sends it once, and is only kept here as the test of that.
    partial void OnConfigure(SignupTenantCommand operation, ref CallOptions? options)
    {
        var caller = options?.ModifyRequest;
        var key = operation.IdempotencyKey;

        options = new CallOptions
        {
            ModifyRequest = request =>
            {
                caller?.Invoke(request);
                request.Headers.Add("Idempotency-Key", key);
            },
        };
    }
}
```

**Request URIs are relative when the first modifier runs, but not necessarily the next.** The URL the operation builds is relative to the `HttpClient`'s base address (a leading `/` is stripped), and `HttpClient` only makes it absolute on send. A modifier that rewrites the host, as `ForRegion` does, must combine a relative `RequestUri` against a base itself (`new Uri(regionalBase, message.RequestUri!)`); but a modifier that runs after another that did so is given an absolute one, which ignores the base it is combined with, so it must check `IsAbsoluteUri` and change the host of the URI it was given, as `ForRegion` does, or `ForRegion("eu").ForRegion("us")` would still send to the EU host.

#### Request-shaping order

For each call, in this order:

1. `OnConfigure` runs and may replace the call's options.
2. The request is built: the HTTP method, the relative URL (with a GET's query string) and, for any other method, the JSON body.
3. The call's `CallOptions.ModifyRequest` (the caller's, or the one `OnConfigure` installed).
4. Each `WithRequestModifier` modifier, in the order added.
5. The operation's `[FromHeader]` and `[FromCookie]` properties, except a header or cookie a step above already set.
6. The credential from `WithCredential`.
7. The request is sent.

#### Construction and registration

A client is constructed over a `BlueprintHttpClient`, which wraps a configured `HttpClient` (its base address is what the operations' URLs are relative to) and takes optional `JsonSerializerOptions`, defaulting to Blueprint's camelCase options (one read-only instance shared by every transport given none). Options passed in are locked when a typed client is first made over them, as their first serializer call would lock them. Readonly-field parameters follow:

```csharp
var transport = new BlueprintHttpClient(httpClient, jsonOptions);
IRegionalOperationsApi api = new RegionalOperationsApi(transport, endpoints);
```

A client is cheap, immutable and thread-safe, because `WithCredential` and `WithRequestModifier` make clones that share the transport and fields. Register it with `services.AddBlueprintClient<IItemsApi, ItemsApi>((sp, client) => client.BaseAddress = ...)`, which returns the named client's `IHttpClientBuilder` (so handlers such as retry still apply), makes the client transient, and resolves each readonly field the class declares from the container through the generated `Create` (a field declared nullable is left null where the container has none).

The named client is `typeof(TImplementation).Name`, and each client is registered once:

- **An interface already registered stands.** Where `TInterface` is in the container before `AddBlueprintClient` runs (a test double, a hand-written factory), no second registration is added, and resolving `TInterface` gives the earlier one. The named client is still given the callback, so a gateway's generated forward, which takes the named client by name through `BlueprintClientTransport.Create<TClient>` and not through `TInterface`, has its base address and handlers.
- **A second call for the same client throws.** Its callback would be applied to the same named client as well, so a setting both make would be the last one's and a header both append, such as the caller's forwarded bearer token, would be sent twice. Register each client in one place.

#### Registering a client for the caller

A gateway whose handlers call upstream on the caller's behalf registers the client with `services.AddCallerBlueprintClient<IItemsApi, ItemsApi>((sp, client) => client.BaseAddress = ...)` instead. It is `AddBlueprintClient` in every respect above (named client, returned builder, an interface registered beforehand stands, one registration per client, counting either method), and each resolve of `IItemsApi` gives a client already carrying the caller's credential:

- **The caller's `Authorization` header, per call.** Read from `IHttpContextAccessor` (registered if nothing has) once, when the client is resolved, and given to the client as a `CallerAuthorizationCredential` through the generated `IBlueprintClient<TSelf>.WithCredential`. Nothing is set on the named `HttpClient`'s default headers, so concurrent callers never see each other's token. This replaces copying the token onto the named client in `configureClient` (`HttpClientTokenForwarding.ForwardAuthorizationHeader`).
- **Nothing outside a caller.** A client resolved outside a request, or for a caller that sent no `Authorization` header, sends none of its own (a default header the app configured is left as it is).
- **Last, and kept by clones.** The credential is step 5 of the order above, so it replaces an `Authorization` header a call's options, a request modifier or the named client's defaults set, and a clone made through `WithRequestModifier` (a `ForRegion`, say) keeps it. `WithCredential` on the resolved client replaces it.
- **Only the credential.** Any other header of the caller's is the app's to forward. `User-Agent` in particular describes the software sending a request, which upstream is the gateway; a gateway that wants the caller's sent on for tracing sets it in `configureClient` or a request modifier.

`IBlueprintClient<TSelf>.WithCredential(TSelf client, IUpstreamCredential credential)` is a static member the generator implements on every client, so code that knows a client only by its type can give it a credential without a delegate or reflection. It is `virtual`, not `abstract`, so a client compiled by an earlier generator still loads; such a client throws `NotSupportedException` from it until it is rebuilt.

#### Serializer context

`[BlueprintClient(SerializerContext = typeof(MyContext))]` optionally names a `JsonSerializerContext` for the client to read and write with. The generated constructor calls `client.WithSerializerContext(MyContext.Default)`, which derives read-only options with the context first in the resolver chain. The derived options are cached per read-only options and context (options still open to change are derived afresh for each client, so a change is never missed), so converters on the transport's options (NodaTime, for example) still apply. Each included operation's request and result type infos, and its reader, are resolved once per options instance into a plan that every client over those options shares, clones included: making a client is one lookup, and a call looks up no metadata, except for a derived operation's body or a type the plan could not resolve. A GET request type needs no context entry, as it has no body. A type reachable from one the context names (through its public properties and fields, collection and array elements, and generic arguments) is covered, as the System.Text.Json source generator gives the context metadata for it too; a request or result type the context does not cover is warning BPCL007. Without a context, the metadata comes from the JSON options' own resolver, resolved into the plan the same way; a transport given no options shares one read-only default instance, so its clients share one plan.

#### Diagnostics

Problems are reported at the include (BPCL002 to BPCL005, BPCL007, BPCL008), at the member (BPCL006, BPCL009) or at the class (BPCL001). For an error, the offending include or member is left out so the rest of the client is still generated. BPCL007 is a warning: the call is still generated, and only the request or result type the serializer context does not cover falls back to the JSON options' metadata. See the [BPCL table in the diagnostic reference](diagnostic-reference.md#typed-http-clients-bpcl) for each ID.

### Forwarding

A gateway handler that sends an inner operation on, unchanged, calls `ForwardAsync` on the transport:

```csharp
public async Task<Results<OkResult<GatewayTemplateResource>, NotFoundResult<GatewayTemplateResource>>> Handle(
    GetGatewayTemplateQuery query, BlueprintHttpClient upstream, CancellationToken ct)
{
    var inner = await upstream.ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(
        new GetTemplateQuery { Id = query.Id }, cancellationToken: ct);

    return inner.IsT2
        ? new NotFoundResult<GatewayTemplateResource>(new GatewayTemplateResource { Id = query.Id, Name = string.Empty })
        : new OkResult<GatewayTemplateResource>(Map(inner.AsT1.Content));
}
```

- **No app, no lookup.** Every operation the source generator gives a nested `Http` class also implements `IHttpRequestBuilder<TSelf>` (in `Blueprint.Runtime.Model`), explicitly, over those builders. `ForwardAsync<TInner, TResult>` is constrained on it, so it sends the inner operation with the same method and URL a typed client of it sends. An operation without the `Http` class (one with its own member named `Http`) cannot be forwarded: the call does not compile.
- **Header and cookie properties go on as headers and cookies.** A `[FromHeader]` property of the inner operation, or an `[IdempotencyKey]` one, which is bound from the `Idempotency-Key` header without saying so, such as the key an `[Expose<TInner>]` gateway binds from its own caller's header, reaches the inner service as that header (see How It Works).
- **A fresh instance of the exact type.** A forward sends only `TInner`. An instance of a derived type, such as the gateway's own operation, is refused with an `ArgumentException`, because it would be written with every property of its own.
- **`TResult` is the type read back**: the inner operation's result, or a `Results<…>` of it, read exactly as a typed client reads it. It is not reshaped; map it in the handler.
- **An upstream 404 becomes the declared `NotFoundResult<T>`** when `TResult` is a `Results<…>` with one, and the upstream wrote it as that result (its content as JSON). Every other failure, a thrown not-found's problem document included (the content type tells them apart: a forward sends `Accept: application/problem+json`, so even a host with `NegotiateErrorContentType` on writes its problems as `application/problem+json`; it replaces any `Accept` the caller sets through `CallOptions.ModifyRequest`), escapes as the `BlueprintApiException` the transport raises (or `ValidationException` for a 422 validation problem), so the gateway answers the upstream problem unchanged: a 422 problem of its own, such as `idempotency_key_reused`, keeps its `type` and `title` through the gateway (#235). A typed client's own calls do not do this: there, a 404 always fails.
- **Inner `$links` are never forwarded.** `ApiResource.Links` is get-only and marked `JsonObjectCreationHandling.Replace`, so deserialising a forwarded resource, even with options that populate read-only members, drops the inner service's `$links`, which name the inner host. The gateway generates its own links from its own route attributes.

#### Streaming a forward

Declare `ProxyResult` as `TResult` to pass the upstream response through unbuffered. Use it for an inner operation that returns a `FileStreamResult`, or anything large:

```csharp
[ProducesContentType("application/octet-stream")]
public partial class DownloadGatewayTemplateQuery : IQuery<ProxyResult> { /* ... */ }

public Task<ProxyResult> Handle(DownloadGatewayTemplateQuery query, ApiOperationContext context, BlueprintHttpClient upstream, CancellationToken ct)
    => upstream.ForwardAsync<DownloadTemplateQuery, ProxyResult>(context, new DownloadTemplateQuery { Id = query.Id }, cancellationToken: ct);
```

- **Answered at the headers.** The transport sends with `HttpCompletionOption.ResponseHeadersRead` and returns the response unread. The gateway sends its own headers at once and copies the body as it arrives.
- **`ProxyResult` owns the response.** It disposes the response once the body is written, or when the caller goes away. It is also disposed with the request, registered as soon as the handler returns, so a failing save after the handler, or a result writer that answers in its place or throws on it, does not leave the upstream connection open. The copy is cancelled by `RequestAborted`.
- **Hop-by-hop headers are dropped:** `Connection`, `Keep-Alive`, `Transfer-Encoding`, `Upgrade`, `Proxy-*`, `TE`, `Trailer`, and any header the upstream `Connection` header names, among the response or the content headers. Every other header is copied.
- **A failure is not streamed.** An upstream response that is not a success is read and mapped exactly as for any forward, so the gateway answers with the upstream problem.
- **OpenAPI.** `[ProducesContentType(...)]` on the operation documents the success response of a `FileStreamResult` or `ProxyResult`, or a type derived from either, with those media types, each as a binary string. Without the attribute, a `FileStreamResult` is documented as `application/octet-stream` and a `ProxyResult` with no content. A value that is not a `type/subtype` media type fails the build with BPOA003.
- **Hand-written requests.** `CreateRequest` builds the request a call would send without sending it. `SendRawAsync` sends a request at its headers, failures mapped first, and returns a response the caller owns, ready for `new ProxyResult(response)`.

#### Credentials and error translation

Pass the gateway operation's `ApiOperationContext` (a handler parameter) to forward as that operation declares:

```csharp
[TranslateError("not_found", nameof(TemplateMissing))]
public partial class RenameGatewayTemplateCommand : ICommand<GatewayTemplateResource>
{
    public static readonly ApiExceptionFactory TemplateMissing = new("Gateway template missing", "gateway_template_missing", HttpStatusCode.NotFound);
    // ...
}

public async Task<GatewayTemplateResource> Handle(RenameGatewayTemplateCommand command, ApiOperationContext context, CancellationToken ct)
{
    var updated = await upstream.ForwardAsync<UpdateTemplateCommand, ResourceEventResult<TemplateApiResource>>(
        context,
        new UpdateTemplateCommand { Id = command.Id, Name = command.Name, HtmlSource = command.HtmlSource, PlainTextSource = command.PlainTextSource },
        cancellationToken: ct);
    // ...
}
```

- **The caller's credential by default (D7).** The forward is authenticated, last, with the `Authorization` header of the request the gateway is serving (`CallerAuthorizationCredential`), captured per call. Nothing is set on the shared `HttpClient`, so this replaces `HttpClientTokenForwarding.ForwardAuthorizationHeader` for forwards. A caller with no `Authorization` header gets none forwarded.
- **`[UpstreamCredential<TStrategy>]` replaces it per operation.** `TStrategy` is an `IUpstreamCredentialStrategy` registered in the gateway's services; for each forward it is given the context, the inner operation being forwarded and the attribute, and returns the `IUpstreamCredential` to apply. A strategy that takes arguments, such as which property holds a tenant id, declares its own attribute deriving from `UpstreamCredentialAttribute<TStrategy>` with them as properties. An unregistered strategy fails the forward with an `InvalidOperationException` before anything is sent. Because the attribute names the strategy type, an operation that uses one is declared in the gateway's own assembly, not a contract assembly. A strategy that authenticates as the gateway's own service identity means the upstream no longer checks the caller, so give that operation its own `[Resource(noun, verb)]` and register an `IResourceAuthorizationProvider` in the gateway: the sample's `GetServiceTemplateQuery` refuses a caller without `template:read` before it forwards.
- **Only the context-taking overload applies this policy.** `ForwardAsync<TInner, TResult>(inner, …)`, without the context, adds no per-call credential (only what the `HttpClient` itself is configured to send) and translates nothing.
- **`[TranslateError(fromType, to)]` answers an upstream problem as a local one (D8).** On the gateway operation or on its `BlueprintApp`, it maps a `BlueprintApiException` whose problem `type` is `fromType` to the static `ApiExceptionFactory` member named `to` on the attributed class. The operation's translation of a type wins over the app's. The translated problem keeps the upstream detail and has the upstream failure as its inner exception; its upstream extensions are not carried. Untranslated failures escape unchanged.
- **Read a strategy's arguments from the inner operation.** A property a gateway binding sets, such as a tenant id bound from a claim, exists only on the inner operation, so a strategy reads an argument like `TenantIdProperty` from the `inner` it is given, never from the gateway operation.
- **Read once, checked at build time.** A forward reads these attributes the first time its operation forwards and caches them. The source generator reports a second credential attribute (BPGW015), a credential type that is not an `IUpstreamCredentialStrategy` (BPGW016) and a `TranslateError` target that is not a static `ApiExceptionFactory` (BPGW017) on any operation or app, so they fail the build rather than the first forward.

### Exposing an Operation

A gateway operation that only forwards an inner operation is declared with `[Expose<TInner>]` (in `Blueprint.Model.Attributes`), and needs no properties or handler:

```csharp
[Expose<GetTemplateQuery>]
[MustBeAuthenticated]
[SelfLink(typeof(TemplateApiResource), "/templates/{Id}")]
public partial class GetGatewayTemplateQuery : IQuery<Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>;
```

- **Properties.** The source generator gives the class each public settable property of `TInner` that is not obsolete, with its type, attributes (validation and binding included; one naming a type the gateway's assembly cannot access is BPGW018), an `<inheritdoc>` of its documentation, and the default `TInner`'s initialiser gives it, a required property's included. Every generator reads them from one shared property model, so the operation binds, validates, documents and links them as `TInner` does. A property the class declares itself wins over the inner one.
- **Errors.** The operation's OpenAPI responses document `TInner`'s `ApiExceptionFactory` members as though the class declared them, alongside its own (D14). A factory whose problem `type` one of the class's own `[TranslateError]`s answers is left out, since the gateway never returns it; the translation target, a member of the class, is documented instead. A factory can be a static field or a static auto-property. Each of its title and type comes, where it is a constant, from the factory's initialiser in the same compilation, or from the `[BlueprintApiExceptionStatus]` index the generator writes into `TInner`'s assembly; otherwise it is read from the public member at run time, or, where the gateway cannot read it, the response is documented without an example. An assembly built by an earlier Blueprint generator indexes the status alone. A factory whose type is known only at run time cannot be matched to a translation, so it keeps its own status, and a gateway that declares `[TranslateError]`s is warned (BPGW030). An app-level `[TranslateError]` is not yet taken into account.
- **Docs.** A class with no documentation comment of its own carries an `<inheritdoc cref="TInner"/>`, and one with no `[Description]` carries `TInner`'s (D15). Roslyn reads no documentation for a project reference, so the OpenAPI document resolves each generated `<inheritdoc cref>` at run time against the documentation file beside `TInner`'s assembly: every contract project that an exposing gateway references needs `GenerateDocumentationFile`. Where Roslyn does have `TInner`'s documentation (a package reference), its summary and remarks are also compiled into the descriptor.
- **JSON bodies.** The System.Text.Json source generator cannot see the generated properties, so the app's serializer context has no metadata for them. That does not affect binding: Blueprint reads the body through its own generated population, which includes them. A primitive property needs no metadata. Any other type is read with the app's JSON options, which fall back to reflection for a type the context does not cover, so a trimmed or AOT app lists those property types in its context.
- **HTTP method.** An operation that declares no `[HttpGet]`, `[HttpPost]`, `[HttpPut]`, `[HttpPatch]`, `[HttpDelete]` or `[HttpMethod(…)]` of its own is published with `TInner`'s, in its route, OpenAPI document, links and typed clients, so an exposed delete is a `DELETE` with no attribute of its own (#190). One it declares wins, and need not match: the forward always sends `TInner` with `TInner`'s method, so the gateway may publish another for its own callers (a `POST` for a client that cannot send `DELETE`, say) and no diagnostic is reported. An inner operation with more than one method, or none the generator can read, leaves the gateway on the convention: `POST` for a command, `GET` otherwise.
- **Defaults.** Each operation instance reads every default from a `TInner` created for it alone, so no two operations share a mutable default such as a list, and a per-construction one such as `Guid.NewGuid()` differs for each.
- **Resource events.** A legacy `ResourceEvent<T>` the inner operation answers with carries the gateway's own `href`: the `self` link the gateway registers for `T`, filled from the event's data. A deletion carries no data, and the inner service's href is on its own host, so the link is filled from the gateway operation's values instead, as a hand-written gateway handler fills it from the self query it builds from them (#188). For `DELETE /partners/{PartnerId}/users/{Id}` beside a gateway self link `/partners/{PartnerId}/users/{Id}`, that is the gateway's URL for the deleted user, which clients evict their cache by. The gateway needs a `self` link for `T` whose placeholders the operation's properties fill: with none registered, the event keeps the inner service's href.
- **Handler.** The generated handler creates a fresh `TInner` from those properties and forwards it with `ForwardAsync`, passing the operation's context, so it authenticates and translates errors exactly as a hand-written forward does (see [Credentials and error translation](#credentials-and-error-translation)), reading the response as the class's declared result. It forwards through the one `[BlueprintClient]` that includes `TInner`, using the named client and JSON options `AddBlueprintClient` registered for it and the client's `SerializerContext` (`BlueprintClientTransport.Create<TClient>`), so register that client with its base address. A client in a referenced assembly is found by the `[BlueprintClientIncluded]` its generated half carries for each include. A property bound from a header is not sent upstream yet: no request builder writes headers.
- **What the class declares.** Its operation interface (the inner operation's, for its result), route, HTTP method (unless it takes `TInner`'s, above) and authorisation. Authorisation must be one of `[AllowAnonymous]`, `[MustBeAuthenticated]`, `[Resource]` or `[FromResource]`; the inner operation's is never copied.
- **Response types.** The gateway reads the upstream response with the JSON options it writes its own with. A type its serializer context covers needs a constructor the source-generated metadata can call: a public one, not a private `[JsonConstructor]`.
- **Minimal mode is for first-party apps.** A property added to `TInner` becomes settable at the gateway with no change to its source. A public API sets `<BlueprintGatewayAllowExpose>false</BlueprintGatewayAllowExpose>`, which makes every `[Expose<TInner>]` error BPGW001.

#### Binding inner properties

A property the gateway must fill itself, rather than take from its caller, is bound. A bound or hidden property is not in the gateway operation's shape at all: it is not emitted, so it is in neither the OpenAPI document nor the request builders, and no caller can set it.

```csharp
// Every exposed operation in this assembly whose inner operation has a TenantId takes it from the caller's claim.
[assembly: GatewayBind("TenantId", FromClaim = "tenant_id")]

[Expose<AddTenantNoteCommand>]
[Bind(nameof(AddTenantNoteCommand.TenantId), FromClaim = "account_id")]   // overrides the assembly's binding here
[Bind(nameof(AddTenantNoteCommand.Source), Value = "partner-portal")]     // a fixed value
[Hide(nameof(AddTenantNoteCommand.InternalNote))]                          // not exposed, left unset
[MustBeAuthenticated]
[RootLink("/partner-notes")]
[HttpPost]
public partial class AddGatewayPartnerNoteCommand : ICommand<TenantNoteApiResource>
{
    // After the copy and the bindings, before sending. Later parameters are injected as a handler's are.
    internal ValueTask OnMapAsync(AddTenantNoteCommand inner, IS365RoleCatalogue roles)
    {
        if (!roles.MayAddNotes(inner.TenantId))
        {
            throw new ForbiddenException("Partners may not add notes to this tenant.");
        }

        return ValueTask.CompletedTask;
    }
}
```

- **Tiers.** An operation's `[Bind]` or `[Hide]` overrides the assembly's `[GatewayBind]` for the same property.
- **Sources.** `[Bind]` sets exactly one of `FromClaim`, `FromRoute` (a placeholder every one of the gateway's own routes carries, read from the property the route fills), `FromProperty` (a property the gateway class declares, with a public getter) or `Value`. `[GatewayBind]` takes `FromClaim`.
- **Claims.** A claim converts to the property's type by the rules route binding uses: a string, a scalar, an enum, an `IParsable<T>`, a static `TryParse` or a `[TypeConverter]`. A caller without the claim, or whose claim does not convert, is refused with 403 before anything is sent upstream.
- **The hook.** `void OnMap(TInner inner)`, not `async`, or `ValueTask`/`Task OnMapAsync(TInner inner, …)`, an `internal` or `public` method, instance or `static`, and not `[Conditional]`, which the compiler can leave uncalled. A hook that reads nothing of the gateway operation can be `static`, as CA1822 asks, and the forward calls it on the operation type, so it needs no suppression. An exception it throws stops the forward, so it is the guard too.
- **Inner routes.** A placeholder of the inner operation's first route, the URL the forward sends, that the gateway's route lacks has to be copied, bound or hidden (BPGW010): the inner request builder needs a value for it. A copied property satisfies it: one the gateway contributes, or declares with the inner property's type, is read from wherever the gateway's route leaves it, such as the query string, and set on `new TInner { … }`. So `GET /gateway/templates/find?id=…` can forward to `GET /templates/{Id}`. For a caller who leaves the value out to get 422 from the gateway, the gateway's property needs `[Required]`: a contributed property takes it from the inner property, but a declared one has only its own annotations, so give it `[Required]` too. Without it the forward has no URL to send. A property the gateway declares with another type is its own and is not copied, so it does not satisfy the placeholder: hide the inner property and assign it from the declaration in `OnMap`, as in `[Hide(nameof(TInner.TenantId))]` beside `public ApiId TenantId` with `inner.TenantId = this.TenantId.Value` (#187). A defaulted placeholder (`{Kind=all}`) whose property can be `null` needs none of this, as the request builder sends its default; nor does an optional one (`{Year?}`) whose property can be `null` in the run of optional segments that ends the route, as the request builder leaves it out. An optional placeholder followed by anything else, such as `{Source?}` in `/notes/{Source?}/details`, still needs a value like any other. But where the route ends in optional segments, one the forward leaves null, being neither carried nor bound or bound to `null`, cannot come before one it can fill (BPGW029): without `Year`, `/reports/{Year?}/{Month?}` would carry `Month` in its place. Hide the earlier one when the inner operation's initialiser or `OnMap` sets it.
- **Hide.** A property the inner operation requires, by `required` or `[Required]`, can be hidden only for the operation's `OnMap` or `OnMapAsync` to fill, with no placeholder binding: the hook has to assign `inner.X` unconditionally in its own body, not under an `if`, a loop, a `try`, a lambda or a helper, nor after an early `return` or `goto` (BPGW035), and without a hook the hide is refused (BPGW009). The forward starts a `required` member at `default`, and after the hook throws rather than send it still null where null is never the value meant: a non-nullable reference type, or one marked `[Required]`, that has a public getter. A `[SetsRequiredMembers]` constructor keeps its own value until the hook runs. A `required` nullable or value-type property, such as `int? HardDeletionDays`, is sent as the hook left it.

  ```csharp
  [Expose<GetTenantTemplateQuery>]
  [Hide(nameof(GetTenantTemplateQuery.TenantId))]   // required string TenantId on the inner operation
  public partial class GetGatewayWorkspaceTemplateQuery : IQuery<TemplateApiResource>
  {
      public string Workspace { get; set; } = string.Empty;

      internal void OnMap(GetTenantTemplateQuery inner) =>
          inner.TenantId = Workspaces.GetValueOrDefault(this.Workspace) ?? throw new NotFoundException("No such workspace.");
  }
  ```
- **Rules.** A contributed property's validation rule that names a bound or hidden property, such as `[RequiredIf(nameof(Enabled), true)]` with `Enabled` bound, is left to the inner operation, which applies it with the bound value in place.
- **Declared properties.** A property the gateway class declares itself cannot be bound or hidden from anything but that declaration (BPGW021): callers would see it while the forward ignored it. Remove it, or forward it with `[Bind("X", FromProperty = "X")]`. A declaration of another type than the inner property is the exception for `[Hide]`: the forward never copies it, so it is the gateway's own input rather than one callers would read as forwarded, and `OnMap` converts it into the hidden inner property, which BPGW035 holds the hook to assigning when the inner operation requires it. No binding can do that, since none converts between the two types (BPGW011).

The `BPGW` diagnostics are listed in [diagnostic-reference.md](diagnostic-reference.md#gateway-operations-bpgw).

### S365 Gateway Migration

S365 gateways wrap inter-service calls. With Blueprint.HttpClient:

```csharp
// Before (S365 gateway)
public class GetTemplateHandler : IQueryHandler<GetTemplateQuery, TemplateResource>
{
    private readonly ITemplateServiceClient _client;
    public async Task<TemplateResource> HandleAsync(GetTemplateQuery q, CancellationToken ct)
        => await _client.GetTemplateAsync(q.Id, ct);
}

// After (Blueprint gateway)
public class GetTemplateHandler : IQueryHandler<GetTemplateQuery, TemplateResource>
{
    private readonly BlueprintHttpClient<TemplateServiceApp> _client;
    public async Task<TemplateResource> HandleAsync(GetTemplateQuery q, CancellationToken ct)
        => await _client.SendAsync<TemplateResource>(q, ct);
}
```

### Gaps for S365

- **No automatic Authorization header injection** — On a typed client use `WithCredential(new BearerTokenCredential(jwt))`; otherwise configure bearer token forwarding via `HttpClient` delegating handlers
- **No distributed tracing** — Add `HttpClientHandler` for W3C trace context propagation
- **No retry/circuit breaker** — Use Polly via `IHttpClientBuilder.AddPolicyHandler()`
- **No tenant header** — Add delegating handler for `X-Tenant-Id` header

**Recommended:** Configure these via standard `IHttpClientBuilder` extensions:

```csharp
services.AddBlueprintHttpClient<TargetServiceApp>(client =>
{
    client.BaseAddress = new Uri(config["Services:Template:BaseUrl"]!);
})
.AddHttpMessageHandler<BearerTokenHandler>()
.AddHttpMessageHandler<TenantIdHandler>()
.AddTransientHttpErrorPolicy(p => p.WaitAndRetryAsync(3, i => TimeSpan.FromMilliseconds(200 * i)));
```

---

## Blueprint.Mcp

**NuGet:** `Blueprint.Mcp` | **Source:** `src/Blueprint.Mcp`

Serves a Blueprint app's operations as Model Context Protocol tools, over the official C# MCP SDK
(`ModelContextProtocol.AspNetCore`) and its Streamable HTTP transport (D22). It is a package of its own so that only an
app that serves MCP takes the SDK.

### What It Provides

| Abstraction | Member | Purpose |
|---|---|---|
| DI registration | `AddBlueprintMcp()` | Registers the app's MCP server, stateless, giving each MCP endpoint its own app's tools |
| Endpoint mapping | `MapBlueprintMcp<TApp>(path)` | Serves one tool per operation `TApp` exposes over HTTP at `path` |
| Operation middleware | `MapBlueprintMcp<TApp>(path, operation => …)` | Runs the host's middleware on each operation's request, as on an HTTP request |

### Registration

```csharp
public void ConfigureServices(IServiceCollection services)
{
    services.AddBlueprintApi<GatewayBlueprintApp, GatewayBlueprintAppExecutor>(_ => { });
    services.AddBlueprintMcp();
}

public void Configure(IApplicationBuilder app)
{
    app.UseRouting();
    app.UseAuthentication();

    app.UseEndpoints(endpoints =>
    {
        endpoints.MapBlueprintApi<GatewayBlueprintApp, GatewayBlueprintAppExecutor>("gateway/");

        // After MapBlueprintApi: the tools are made from the API's input schemas.
        endpoints.MapBlueprintMcp<GatewayBlueprintApp>("gateway/mcp");
    });
}
```

`Blueprint.SourceGenerator.Sample.Gateway` maps it at `gateway/mcp`, and `Blueprint.EndToEnd.Tests/McpToolsTests.cs`
calls it there with the SDK's own MCP client.

### How It Works

- **Tools.** One per operation with a URL, named by its OpenAPI `operationId`, with the operation's flattened input
  schema (`IOperationInputSchemaProvider`, D21) as its `inputSchema` and its summary and description as its
  description. A GET-only operation is annotated `readOnlyHint`. An operation whose schema cannot be made fails
  `MapBlueprintMcp`, as it fails the OpenAPI document, unless `RenderOpenApiDocumentOnFirstRequest` defers both.
- **Calls run through the pipeline.** A call makes the HTTP request the URL and method its `operationId` names answer
  (of an operation answering GET and POST, the method that reads its body): path arguments into the route, query and
  header arguments as an HTTP caller writes them, and body arguments as the JSON body. The request runs in process
  through the operation's own endpoint, so the ASP.NET Core authorisation the middleware would apply to that endpoint
  (its policies, `[Authorize]` data and requirements, or the fallback policy when it has none), binding, validation,
  authentication and authorisation are those of HTTP. It carries the MCP request's `Authorization` header, scheme, host
  and path base (so links point at the HTTP API), its connection's addresses, ports and client certificate, and is signed in from that header by the host's default
  authentication scheme, as the authentication middleware signs in an HTTP request. It is not given the MCP request's
  `HttpContext.User`, which the MCP endpoint may have signed in with a scheme of its own that the API does not use. It
  has its own service scope and execution context, as an HTTP request has, carrying only the MCP request's tracing
  activity and culture; `IHttpContextAccessor` gives its handler, its callbacks and its scope's disposals the
  operation's request, while middleware around the MCP endpoint still reads the MCP request from it; and its response's `OnStarting` and `OnCompleted`
  callbacks run, so what it registered for disposal is disposed. An API mapped in a route group is called with the
  group's prefix and conventions, a route value in the prefix (`tenants/{TenantId}`) taken from the URL the tools were
  called at, and a HEAD operation's result has its status and no body, as HTTP gives it.
- **The host's middleware runs only where it is given.** The host's HTTP pipeline runs on the MCP request, not on an
  operation's request, so middleware that sets up a request's scoped state (the tenant accessor of the
  [multi-tenancy pattern](#multi-tenancy-gap), say) sets up the MCP request's scope, which the operation does not
  see. Give that middleware to the tools too, as the host gives it to its pipeline:

  ```csharp
  app.UseAuthentication();
  app.UseMiddleware<TenantMiddleware>();
  app.UseAuthorization();

  app.MapBlueprintMcp<GatewayBlueprintApp>("gateway/mcp", operation => operation.UseMiddleware<TenantMiddleware>());
  ```

  It runs on each operation's request where it would run between `UseAuthentication` and `UseAuthorization`: once
  routing has matched the request and the caller is signed in, with the operation's endpoint, user and services, and
  before the endpoint's authorisation, rate limiting and the operation itself, which run when it calls the next
  middleware. One that answers without calling it gives the call its response. Routing, authentication, authorisation,
  rate limiting and the endpoint already run, so give it only middleware that sets up or guards the request.
- **One mapping per tool set.** The tools run through the endpoints of the `MapBlueprintApi` call mapped last before
  `MapBlueprintMcp`, so an app mapped under two base paths, each with its own conventions, can have tools for each.
  `MapBlueprintMcp` refuses to map when that call was another app's, rather than serve its schemas and policies.
- **Route values are HTTP's.** They are read back from the path the arguments make, as routing reads them, so a segment holding two values (`{From}-{To}`) splits as it does over HTTP. An empty path argument is refused as missing, as no HTTP route matches an empty
  segment, except a catch-all's, which matches an empty remainder, and a defaulted parameter's, which is given its
  default. A slash within one reaches the operation escaped (`a%2Fb`), as routing gives it. Dot segments are removed
  from the path, as a server removes them, so a catch-all given `a/../b` is given `b`, and a value of `..` alone leaves
  a path the route does not match. The route's constraints
  (`{Id:int:min(1)}`) and host (`RequireHost`) are evaluated as routing evaluates them, and a value or host they refuse gets routing's 404.
  The host's own routing then matches the request, and the operation runs only when routing selects its endpoint: a
  call to `/items/{Name}` with `special` where `/items/special` is mapped too is refused, as HTTP sends that request
  to the literal route's operation. Routing is given the operation request's connection, and its signed-in user only
  where the host calls `UseAuthentication` before `UseRouting` (anonymous otherwise, as HTTP routing sees it), so a
  constraint or matcher policy that reads them decides as it does over HTTP.
- **Results are the HTTP response.** The body is the tool result's text, read in the charset its content type
  declares (UTF-8 when it declares none), and its structured content when it is a JSON object. The status is `_meta.httpStatus`, and a 4xx or 5xx is a tool error: an unauthenticated call gets the 401
  problem body an HTTP caller gets, a call that fails validation the same 422.
- **Stateless.** Every MCP request is answered within its own HTTP request, so a tool call always runs as the caller
  that request authenticated. A stateful session would answer later calls as whoever opened it.

### Limits

- Listing tools needs no authentication, as reading the OpenAPI document needs none. Add `.RequireAuthorization()` to
  the builder `MapBlueprintMcp` returns to require it.
- An operation whose endpoint requires rate limiting (`RequireRateLimiting`) is refused as a tool: the rate-limiting
  middleware, which a tool call does not go through, offers no way to apply a named policy outside it. The host's
  global limiter (`RateLimiterOptions.GlobalLimiter`) is applied to the operation's request, once the caller is
  authorised and unless its endpoint disables rate limiting, so a quota it keeps per path or per user is spent by a
  tool call as by the HTTP request. The MCP endpoint must then be exempt from it, with `.DisableRateLimiting()` on the
  builder `MapBlueprintMcp` returns: otherwise a call would ask for a permit while its MCP request holds one, and
  wait on itself where both share a concurrency partition, so it is refused. It is applied wherever one is
  configured, so configure one only in a host that calls `UseRateLimiter`.
- A caller signed in by anything but the `Authorization` header, such as a cookie, is anonymous to the operation: the
  operation's request is signed in from that header alone.
- Only the `Authorization` header is carried from the MCP request; any other header an operation reads must be a tool
  argument.
- There are no output schemas yet: `IOperationInputSchemaProvider` gives inputs only.
- A body that is not text (a file or stream result), text with a content encoding (`gzip`, `br`), or text longer than 1 MiB, is described in the result rather than
  returned. Its bytes are counted, not kept, so a large download does not fill the server's memory.
- Blueprint owns the app's MCP server: tools registered with the SDK's own `WithTools` are not served at a
  `MapBlueprintMcp` endpoint.

---

## Blueprint.Testing

**NuGet:** `Blueprint.Testing` | **Source:** `src/Blueprint.Testing`

### What It Provides

| Abstraction | Class | Purpose |
|---|---|---|
| In-memory executor | `BlueprintTestHost<TApp, TExec>` | Runs operations without HTTP |
| Fluent builder | `BlueprintTestHostBuilder<TApp, TExec>` | Configure test host |
| Per-test config | `BlueprintTestContext` | Auth, tenant, custom setup |
| Auth lifecycle | `TestAuthenticationManager` | Scoped identity management |
| Full HTTP stack | `BlueprintHttpTestHost<TApp, TExec>` | TestServer + routing + serialization |
| HTTP builder | `BlueprintHttpTestHostBuilder<TApp, TExec>` | Configure HTTP test host |
| Background task double | `BackgroundTaskCollector` | Captures enqueued tasks |
| Recurring task double | `NullRecurringTaskProvider` | No-op recurring tasks |
| Result assertions | `ResultAssertionExtensions` | `ShouldBeOk<T>()`, `ShouldBeValidationFailed()`, etc. |
| Upstream double (package `Blueprint.Testing.HttpClient`) | `BlueprintClientStub<TClient>` (`services.StubBlueprintClient<TClient>()`) | Answers and records a `[BlueprintClient]`'s calls by operation type |

### S365 Test Pattern Migration

```csharp
// Before (S365)
var factory = new WebApiFixtureFactory<Startup>();
var fixture = factory.CreateFixture();
fixture.AuthenticateAsTenantAdministrator("tenant-1");
var result = await fixture.CommandAsync(new CreateTemplateCommand { Name = "Test" });
Assert.IsNotNull(result);

// After (Blueprint)
var host = new BlueprintTestHostBuilder<MyApp, MyAppExecutor>()
    .ConfigureServices(s => s.AddSingleton<IUnitOfWork, InMemoryUnitOfWork>())
    .Build();

var result = await host.ExecuteAsync(
    new CreateTemplateCommand { Name = "Test" },
    context => context
        .WithTenant("tenant-1")
        .WithUser("admin", roles: ["TenantAdmin"]));

result.ShouldBeCreated<TemplateResource>();
```

### Auth Testing

```csharp
// Test with specific scope pairs
var result = await host.ExecuteAsync(query, ctx => ctx
    .WithUser("user-1")
    .WithScopePairs("Template.Read", "Template.Write")
    .WithTenant("tenant-123"));

// Test without auth (should return 401)
var result = await host.ExecuteAsync(query);
result.ShouldBeUnauthorized();

// Skip auth entirely for handler-focused tests
var result = await host.ExecuteAsync(query, ctx => ctx.SkipAuthorisation());
```

### Background Task Testing

```csharp
var host = new BlueprintTestHostBuilder<MyApp, MyAppExecutor>().Build();

var result = await host.ExecuteAsync(new ProcessTemplateCommand { Id = "1" });
result.ShouldBeOk();

// Assert background tasks were enqueued
var collector = host.Services.GetRequiredService<BackgroundTaskCollector>();
collector.EnqueuedTasks.Should().ContainSingle()
    .Which.Should().BeOfType<SendNotificationTask>();
```

### HTTP Stack Testing

```csharp
var httpHost = new BlueprintHttpTestHostBuilder<MyApp, MyAppExecutor>()
    .ConfigureAuthentication(auth => auth.AddScheme<TestAuthHandler>("Test", null))
    .Build();

var client = httpHost.CreateClient();
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
var response = await client.GetAsync("/api/templates/1");
response.StatusCode.Should().Be(HttpStatusCode.OK);
```

### Stubbing a Blueprint client

An `[Expose<TInner>]` gateway's generated forward sends through the named `HttpClient` of the `[BlueprintClient]` that includes `TInner`. It never resolves the client's interface, so substituting that interface intercepts nothing. `StubBlueprintClient<TClient>()`, from the `Blueprint.Testing.HttpClient` package, replaces that named client's upstream with a stub keyed by **operation type**. It ships separately so that `Blueprint.Testing` does not take on `Blueprint.HttpClient`'s `Microsoft.Extensions.*` package dependencies; on Marten 6 they fail restore with NU1608. It intercepts a generated forward and a typed-client call alike, and no test restates a route.

```csharp
var upstream = services.StubBlueprintClient<CountriesApi>();
upstream.Respond<GetCountryQuery>(q => new CountryApiResource { IsoCode = q.IsoCode });

// … exercise the gateway …

upstream.Received<GetCountryQuery>().Should().ContainSingle(q => q.IsoCode == "GB");
upstream.Requests.Single().RequestAuthorization.Should().Be(new AuthenticationHeaderValue("Bearer", callerToken));
```

- **Where it sits.** It is the named client's primary handler, applied after the app's own configuration in whichever order the two are registered. Requests are still built by each operation's generated request builder, and responses are still read by the client's own readers, so routes, query strings, bodies and reading stay covered. The app's delegating handlers still run, and nothing reaches the network.
- **How a request is matched.** `BlueprintHttpClient` tags every request with the operation it was built from (`BlueprintRequestOptions.Operation`). The stub dispatches on that operation's exact type.
- **What it answers with.** A response is written as a Blueprint host writes the same result:

  | The responder returns or throws | The client sees |
  |---|---|
  | A value | 200 JSON, written with the client's JSON options and serializer context, asynchronously, so an `IAsyncEnumerable<T>` is streamed as an array |
  | `null` | 204 |
  | `NoResultOperationResult` | An empty 200, as the host writes it |
  | `OkResult`, `CreatedResult`, `AcceptedResult`, `ConflictResult` | Its content, with its status |
  | `NotFoundResult<T>` | A JSON 404, read as a declared `NotFoundResult<T>` member |
  | `StatusCodeResult`, `NotModifiedResult<T>` | Its status |
  | `PlainTextResult` | Its text, with its status and its own content type; at 204, 205 or 304, its status alone |
  | `ResourceEvent<T>` (`ResourceCreated<T>` and the rest) | The event as a 200 JSON body, whatever its change type, read back as the declared event |
  | `ResourceEventResult<T>` | The host's event envelope at 201 (created, with the content's self link as `Location`) or 200 (updated); a deleted one is an empty 204. The envelope carries no `href`, which the host fills from its own app's links |
  | `KeyOnlyResourceEventResult` | Its change type's status alone: 201, 200 or 204 |
  | `throw new ApiException(…)` | Its problem document, named as the host names it (an extension the client's serializer context does not register is still written), raised as `BlueprintApiException` (or translated by `[TranslateError]`). A 422 is one only when it names a `type` and has no `errors` extension, as an `ApiExceptionFactory` with status 422 does; one with no `type` (`new ApiException("Locked", 422)`) or an `errors` extension is read as a 422 validation problem and raised as `ValidationException` |
  | `throw new ValidationException(…)` or `ValidationFailedResult` | A 422 whose keys the host's own naming produces (`form` for a form-level error), raised as `ValidationException` |

- **A missing response fails loudly.** An operation with no `Respond<TOp>` fails the call with an `InvalidOperationException` naming the client and the operation. A request the client did not build from an operation is refused in the same way.
- **What is recorded.** `Requests` holds each request's operation, method, URI, headers (content headers such as `Content-Type` included) and body. `Authorization` is the header the upstream received. `RequestAuthorization` is the one the request set itself, through a forward's credential or `CallOptions.ModifyRequest`. Assert on `RequestAuthorization` to prove a forward applied its credential: an app that also copies the caller's token onto the client's default headers sends the same token either way.
- **The idempotency key recorded is the key sent.** `Received<TOp>()` and `Requests[i].Operation` hold the operation with its `[IdempotencyKey]` property set to the key in the request's `Idempotency-Key` header, which is what the upstream receives and stores. A forward (an `[Expose<TInner>]` gateway, or `ForwardAsync(context, …)` with an `[IdempotencyKey(Forwarded = true)]` property) and a client registered with `.ForwardIdempotencyKey()` send the caller's key derived (see [Idempotency keys](#idempotency-keys)), so an assertion of the caller's raw key fails rather than passing without testing what was sent. When the key sent differs from the one the operation was built with, the stub records a shallow copy and leaves the caller's instance as it was; otherwise it records the instance itself. The header is bound as the host binds it, so an empty one, bare or quoted, is no key; a header the host would refuse with a 400 leaves the property as built. Read `Headers["Idempotency-Key"]` for the raw value.
- **Base address.** A named client given no base address, for example because the test leaves out the app's `AddBlueprintClient` registration, gets `BlueprintClientStub<TClient>.DefaultBaseAddress`.
- **Thread safety.** Calling `StubBlueprintClient` again for the same client returns the same stub. Responses and records may be added and read from any thread.

### S365 Pattern Mapping

| S365 Testing Pattern | Blueprint Equivalent |
|---|---|
| `WebApiFixtureFactory<T>` | `BlueprintTestHostBuilder<TApp, TExec>` |
| `ApiFixture` | `BlueprintTestHost<TApp, TExec>` |
| `fixture.CommandAsync(op)` | `host.ExecuteAsync(op)` |
| `fixture.QueryAsync(op)` | `host.ExecuteAsync(op)` |
| `fixture.AuthenticateAsTenantAdmin()` | `ctx.WithTenant("t").WithUser("u", roles: ["Admin"])` |
| `FakeBus` | `BackgroundTaskCollector` |
| `BackgroundTaskCollector` | Same name, same purpose |
| JWT token generation | `TestAuthenticationManager` + `WithUser()` |
| Marten test session | Configure via `ConfigureServices` with test `IDocumentStore` |

---

## Package Readiness Summary

| Package | Core Ready | S365 Patterns | Multi-Tenancy | Gaps |
|---|---|---|---|---|
| **Blueprint.Marten** | ✅ | ✅ UoW, outbox, events | ❌ Built-in | Tenant session isolation |
| **Blueprint.Rebus** | ✅ | ✅ Activator, subscriptions | ❌ Built-in | Tenant from headers |
| **Blueprint.Tasks.Hangfire** | ✅ | ✅ Schedule, recurring, retry | ❌ Built-in | Tenant context restore |
| **Blueprint.HttpClient** | ✅ | ✅ Typed service clients, reflection-free registration, credentials, compile-time call plans | ❌ Built-in | Tenant/tracing headers (delegating handlers) |
| **Blueprint.Mcp** | ✅ | ✅ One tool per op, same auth as HTTP | ✅ Through the op's own pipeline | Output schemas, file results |
| **Blueprint.Testing** | ✅ | ✅ Full test infrastructure | ✅ `WithTenant()` | Audit/event assertions |

### Cross-Cutting: Multi-Tenancy

Multi-tenancy is the primary gap across all integration packages. The recommended approach for S365:

1. **HTTP requests:** ASP.NET Core middleware extracts `sig365_tenant_id` claim → sets `ICurrentTenantAccessor`
2. **Rebus messages:** Custom `IBackgroundTaskContextProvider` restores tenant from message headers
3. **Hangfire tasks:** Custom `IBackgroundTaskContextProvider` restores tenant from job parameters
4. **HTTP client:** Delegating handler forwards `X-Tenant-Id` header to downstream services
5. **Marten:** Configure conjoined tenancy, session reads tenant from `ICurrentTenantAccessor`

This pattern keeps tenant resolution in the application layer (S365-specific) while using Blueprint's pipeline abstractions for everything else.
