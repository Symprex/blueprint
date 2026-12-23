# Architecture decision records

An ADR records one decision that is hard to reverse, would surprise a future reader, and came from a real trade-off.

## Writing an ADR

The convention and the template are company-wide, in the `domain-context` skill that this repository vendors from
Symprex/ai-engineering: [`writing-adrs.md`](../../.claude/skills/domain-context/references/writing-adrs.md) and
[`adr-template.md`](../../.claude/skills/domain-context/references/adr-template.md). The skill sync overwrites those
copies, so change the convention or the template in Symprex/ai-engineering, never here.

In short: name the file `YYYY-MM-DD-<the-decision-as-a-sentence>.md`, with no number, and link to another ADR by its
title. Add the new ADR to the index below.

## Index

| Decision | Date |
|---|---|
| [No general nested operation execution](2025-07-18-no-general-nested-execution.md) | 2025-07-18 |
| [Project conditional validators into OpenAPI](2026-09-15-project-conditional-validators-into-openapi.md) | 2026-09-15 |
| [Rerunning an operation after a refused save](2026-11-27-rerunning-an-operation-after-a-refused-save.md) | 2026-11-27 |
| [Nested executions leave their commits to the root](2026-12-01-nested-executions-leave-their-commits-to-the-root.md) (superseded 2026-12-15) | 2026-12-01 |
| [Replaying a repeated request from an idempotency store](2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md) | 2026-12-01 |
| [Resource events carry their own data; self queries and nested execution are removed](2026-12-15-resource-events-carry-their-own-data.md) | 2026-12-15 |
| [Resources held in properties are linked through a generated walk](2026-12-18-resources-held-in-properties-are-linked-through-a-generated-walk.md) | 2026-12-18 |
| [A resource reads `$links`, and writes only its own](2026-12-23-a-resource-reads-links-and-writes-only-its-own.md) | 2026-12-23 |
