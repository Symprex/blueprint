# A resource reads `$links`, and writes only its own

- **Status:** Accepted (2026-12-23)
- **Date:** 2026-12-23
- **Released in:** 4.0.0

## Context

A gateway's link to an operation it forwards should show only where the inner service showed its own (Symprex/blueprint#196):
the inner service's link checks then need no copy in the gateway. The gateway has to know which rels the inner service
wrote on each resource, but `ApiResource.Links` was never read from JSON, because the inner hrefs must not reach the
gateway's callers.

The first version recorded the rels beside the read. `BlueprintHttpClient` was given its client type, a resolver replaced the
`$links` metadata, and a walk over the result attached the rels to each resource. Only a Blueprint client's reads recorded
anything, the walk had to repeat the host's own (and missed resources held in properties), and gateway code still could
not read a link.

Other places to keep the rels were considered (Symprex/blueprint#288): the response envelope and headers, which cannot
address a nested resource, and a wrapper type or an opt-in marker, which each needs its own lookup.

## Decision

`$links` is read into `Links` like any other data, and each resource keeps the links it was read with. A link is written only
when this process added it: `SerializedLinks`, which the serializer reads and writes as `$links`, leaves out every link
that is still the instance that was read. `AddLink` replaces a read link of the same rel. The gate asks whether the resource
was read with one of the inner operation's rels.

`SerializedLinks` is public, though it is not for code to use. A source-generated `JsonSerializerContext` leaves out a
property its assembly cannot access, with no error, and every consumer's context is in another assembly than `ApiResource`:
an internal property would have dropped `$links` from their responses.

## Consequences

- No inner href leaves a gateway, wherever the resource sits in the response, unless code adds that link itself.
- The HTTP client has no part in it, and a resource read any other way is gated too.
- An empty `$links` means every link was hidden. That holds only for inner services that link nested resources (4.0.0), so
  services upgrade together with their gateway.
- A resource does not say which service wrote it. Where two clients' services link one resource type, the gate can hide a link
  it should not, which BPGW040 warns of at build time.
- An idempotency record keeps the links each resource was read with, and leaves `$links` out for one read with none, so a
  replay judges its gated links as the first answer did. The hrefs kept are never answered with. The links the handler
  added are kept apart from them, as `$ownLinks`, and a replay answers with those again as they were.
- Anywhere else a resource is stored or queued, it is written with this process's own links, so a gateway that reads it back
  and answers with it judges its gated links on those: `"$links": {}` hides them. Accepted; build the response's resource
  anew, or opt out with `[IgnoreUpstreamLinks]`.
