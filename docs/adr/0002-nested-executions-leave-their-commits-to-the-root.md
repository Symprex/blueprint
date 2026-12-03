# ADR 0002: Nested executions leave their commits to the root

- **Status:** Accepted (2026-12-01)
- **Date:** 2026-12-01
- **Issues:** Symprex/blueprint#204, part of #199. Builds on ADR 0001 (#200).

## Context

A handler can execute another operation nested (`ApiOperationContext.CreateNested`). The nested execution runs its own
generated pipeline in its root's DI scope, so it shares the root's unit of work, `IMessageOutbox`, background task
scheduler and Rebus transaction. Until now, a nested **command** ran the success-guarded end of its pipeline as it
returned, before its root saved. It:

- committed the shared `IMessageOutbox`, the root's buffered messages included (`MessageOutboxModule`);
- flushed the shared background task scheduler (`BackgroundTaskFlushModule`);
- wrote its own audit record, and its resource event's (`AuditingModule`, `ResourceEventAuditModule`);
- opened a Rebus transaction scope of its own, nested in the root's, and completed it (`RebusTransactionModule` skipped
  the scope only for a nested query, through `UnitOfWorkModule.IsSkippedWhenNested`).

ADR 0001 found the first three in review and said the fourth was safe. It was not: the nested scope's sends went out,
or were written by an enlisted outbox, when the nested command returned.

So when the root's own save was then refused (#198's 409), or its handler threw after the nested call, all of these had
already escaped while the root's store writes rolled back. Under `[RetryOn("db-concurrency-conflict")]` the rerun did them again.

The agreed direction makes this matter more: API handlers make no third-party writes, and every outside write goes
through the outbox to a Rebus handler. The outbox is the only path out, so a message that escapes a failed root is a
real-money effect sent for state that never committed.

## Decision

**A nested execution commits nothing it shares with its root.** The root commits it once, after its own save, and only
when it succeeds. A root that fails, or whose save is refused, drops it; a rerun starts with none of it.

| What a nested execution used to commit | Now |
| --- | --- |
| The shared `IMessageOutbox` | Left to the root (`PipelineHelpers.CommitMessageOutboxAsync(context)` marks the root and returns). A root that commits an outbox of its own (a command, a background task) commits the shared one as it always did, the nested messages with it. A root that commits none of its own (a query) commits it only when a nested execution left it the commit (`CommitDeferredMessageOutboxAsync`). |
| The shared background task scheduler | Not flushed when nested (`PipelineHelpers.FlushBackgroundTasksAsync(context)` marks the root and returns). Every root flushes it. |
| Its audit record, and its resource event's | Queued on the root context and written (`WriteDeferredNestedAuditsAsync`) ahead of the root's own audit record, which the completion observer writes after the pipeline, in the order the nested executions ran. Written even when the root is `[DoNotAudit]`, which leaves out only the root's own record. A resource event is still stamped and given its href at once, since the nested caller uses the result; what is queued is a copy as that stamp left it (`ResourceEvent.CopyForDeferredAudit`), because a nested command that hands the event on as its own stamps the same instance again. |
| A Rebus transaction scope of its own | None, for every kind of operation: `this._hasRebus && !context.IsNested`. Its sends join the root's transaction, are written by the root's enlisted outbox during the root's save, and go out when the root completes it. |

The retry wrapper (ADR 0001) clears what a refused attempt's nested executions left the root before each attempt.

### Nested executions after the root's own steps

The root's outbox commit, nested audit write and task flush are success-guarded, and the generator renders every success-guarded step
together, where the first falls: before resource expansion and the resource event audit. A query an `IResourceExpander`
executes nested runs after them. So every pipeline ends PostExecution with one more step, not success-guarded
(`DeferredNestedEffectsModule`, `CompleteDeferredNestedEffectsAsync`): for a root whose result is successful, it commits,
writes and flushes what nested executions left after the root's own steps had run, and does nothing when nothing was
left. That is the point at which such a nested execution used to commit, audit and flush for itself, so its effects
relative to the root's Rebus completion are unchanged. A `[DoNotPublishMessages]` root's step commits no outbox.

### A nested command's part-way save

A nested command still saves the shared unit of work when it returns, and that save stays when the root fails (ADR 0001).
Its messages do **not** follow that save: they follow the root. The root's outcome is the operation's outcome, and its
nested Rebus sends already followed it once they joined its transaction. So a nested save can leave data whose message is
never sent, which is the same anomaly as the save itself: the root failed part-way, and a rerun (or the caller's retry)
must tolerate the saved data, as a find-or-create does by finding it.

One case is left. A drain that writes the Rebus transaction's messages into the session during a save
(`AddBlueprintOutboxListener`) runs on the nested command's save too, which is now inside the root's transaction. It
writes the messages sent so far, the root's included, and that save stays. A handler that executes a nested command
after it sends is exposed to it. The fix is to stop nested commands saving part-way, which is a separate decision
(*Later*).

### The nested audit record

Deferred, not dropped. A nested operation is still a distinct operation the caller ran, and legacy audited it. What
changes is when: an audit written before the root's save recorded an operation whose effects a refusal then rolled back,
and recorded it again on the rerun.

## Consequences

- Every generated pipeline gains two lines, `await WriteDeferredNestedAuditsAsync(context)` and the last step's
  `await CompleteDeferredNestedEffectsAsync(context, handlerResult)`, and passes the context to the flush. Every query
  pipeline gains a `CommitDeferredMessageOutboxAsync` step. Command and background task pipelines call the outbox helper
  with the context. A nested command's pipeline no longer opens a Rebus scope.
- A nested execution's effects now happen after its root's save rather than before it, in the root's order: outbox
  commit, audits (the root's, then the nested ones), background task flush, Rebus completion.
- The effects are kept as state on the root context, not in new scoped services: the step towards handlers that return
  their effects (ADR 0001, *Later*) rather than seed them into the scope.
- A `[DoNotPublishMessages]` root keeps its meaning: its handler commits the outbox itself, nested messages included.

## Alternatives considered

- **Effects carried on the context for all three.** The outbox and scheduler are already shared, scoped buffers that the
  root's own steps commit; recording them again on the context would duplicate them. Only the audit record, which has no
  buffer, and the "a nested execution left this query a commit" flag live on the context.
- **Drop nested messages under a query root.** Simpler, but silently loses messages a handler sends that way today.
- **Let a nested command's messages follow its part-way save.** Keeps data and message together, but they escape a
  refused root save and repeat on every rerun, which is the defect.
- **Keep nested audits immediate.** Records operations whose effects then roll back, twice under a rerun.
- **Run the deferred effects from the executor shell after the pipeline returns.** Covers every root without generated
  code, but runs after the Rebus scope completes and, for a rerun, after the attempt's scope is disposed.

## Later

- **Stop nested commands saving part-way.** A nested command would leave its save to its root as a query already does.
  That removes the part-way-save anomaly in ADR 0001 and the drain case above, but changes what a handler that reads its
  nested command's writes back sees.
