# Resource events carry their own data; self queries and nested execution are removed

- **Status:** Accepted (2026-12-15)
- **Date:** 2026-12-15
- **Supersedes:** [Nested executions leave their commits to the root](2026-12-01-nested-executions-leave-their-commits-to-the-root.md). Amends [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md) and [Replaying a repeated request from an idempotency store](2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
- **Released in:** 4.0.0

## Context

`ApiOperationContext.CreateNested` ran another operation's whole generated pipeline inside the scope of the operation that
asked for it, sharing its unit of work, `IMessageOutbox`, background task scheduler and Rebus transaction. Blueprint
itself used it for one thing only: a resource event's **self query**. A handler returned an event with a query instead of
data, and after the command saved, Blueprint ran that query nested to fill the event's data.

Nesting was costly out of all proportion to that use. [Nested executions leave their commits to the root](2026-12-01-nested-executions-leave-their-commits-to-the-root.md) had to defer a nested execution's commits to its root, so
every pipeline carried a deferral step and every query pipeline an outbox step. Each of the unit of work, Rebus,
property ownership, idempotency, `[RetryOn]`, audit and the completion observers had an `IsNested` branch. A nested query
also ran the full query pipeline, authorisers included, in the middle of a command.

Signature365, the one large consumer, calls no nested operation of its own. It has moved every event that used a self
query onto a loader its handler calls and gives to `.New(resource)` or a mapper. Its only remaining use of a query in an
event was a deleted event, which has no data and took only its href from the query.

## Decision

**Self queries are removed, and so is nested execution.** An event carries the data its handler gave it, and Blueprint no
longer loads an event's data after the save.

- **Event data comes from the consumer.** A handler gives `.New(resource)` to a `For<T>()` definition, uses the mapper
  overload `For<TResource, TDomain>(Func<TDomain, TResource>)`, or builds a `ResourceEventResult<T>`. A handler that needs
  a loader's result calls the code behind the query, as the query's own handler does. That runs before the pipeline's
  save, which the self query did not, so map the entity the handler holds rather than loading what it has just added.
- **A deleted event with no data takes its href from a URL.** `ResourceDeleted<T>.ForHref(string?)`, or `New(href)` on a
  deleted definition, is given the URL the generator built on the GET query:
  `GetXQuery.Http.BuildUrl(query)`. An `http://` or `https://` URL is kept, any other is joined to the request's base URI,
  and `null` gives no href and logs a warning. A given URL is held apart from `Href`, so a gateway still replaces an inner
  service's `Href` with its own.
- **`CreateNested`, `Parent`, `IsNested` and `Root` are gone** from `ApiOperationContext`, with no `[Obsolete]` release
  first. `CanExecuteAsync`'s target context is a plain, unparented context.
- **[Nested executions leave their commits to the root](2026-12-01-nested-executions-leave-their-commits-to-the-root.md)'s deferral is gone with them:** the deferred outbox commit and task flush, `CompleteDeferredNestedEffectsAsync`
  and the query outbox step. A query pipeline commits no outbox.
- **Every `IsNested` branch goes, keeping the root behaviour.** Unit of work, Rebus, property ownership and idempotency
  render as a root's always do, and `[RetryOn]`, the completion observers and both audit paths have no nested case.
- **BPP012 stays.** A legacy `ResourceEvent`, or a type derived from it such as `ResourceDeleted<T>`, is never written to
  an idempotency record, so `[IdempotencyKey]` on a command returning one is still refused. Only its reason is reworded.
- **A handler that needs another operation's work** calls the code behind it. `ExecuteWithNewScopeAsync` is not a
  like-for-like replacement: it runs the operation in a scope of its own as no caller (no user, no `HttpContext`), so an
  operation that needs a user is refused, and it commits by itself.

## Consequences

- This is a breaking change, released as 4.0.0 with the changes already waiting for the next major. A consumer that
  names a removed type or member fails to compile, and `docs/consumer-migration-guide.md` has the 4.0 entry.
- Every generated pipeline is smaller. Query pipelines run no deferral step and commit no outbox.
- Blueprint no longer loads an event's data after the save. After it, as before, the pipeline stamps the event, gives it
  its href and audits it, then expands and links its data, so the response's data can differ from the audited data.
- A forward made by a resource authorization provider on the context `CanExecuteAsync` gives it now sends an idempotency
  key derived from the request's. It sent none before. It matters only for a remote check that stores the key: a command
  with a declared result in an inner app that has opted in to `UseIdempotencyKeys()`, or any operation with a stored
  `[IdempotencyKey]` property of its own. Make the check a query with no such property, or forward without the context,
  on a client not registered with `.ForwardIdempotencyKey()`. The migration guide has the detail.
- [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md) and [Replaying a repeated request from an idempotency store](2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md) no longer describe nested executions or self queries as live behaviour. Their reasoning for the
  cases they cover stands.

## Alternatives considered

- **An in-scope self-query read in place of the nested run.** It would keep a second generated pipeline path alive for a
  feature consumers are moving off.
- **A resolver delegate on the event definition, run after the save.** It keeps a best-effort Blueprint step after the
  save. Consumers call the loader themselves first.
- **Marking the nested API obsolete for a minor release.** Nothing outside tests calls it, and the one consumer use of
  `Parent`, a test harness, breaks under warnings as errors either way.
- **Keeping any `Href` already set on a deleted event.** A gateway would then send the inner service's href to its
  callers, and Blueprint overwrites a set `Href` on purpose.
- **A data-less deleted event whose href is built from the command.** The command's properties do not always fill the
  resource's self link.

## Later

- Generating a GET endpoint and its event data from one loader, and perhaps list endpoints, as a separate design once
  consumers have loaders to generalise from.
