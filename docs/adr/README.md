# Architecture decision records

An ADR records one decision that is hard to reverse, would surprise a future reader, and came from a real trade-off.

## Writing an ADR

The convention and the template are company-wide, in the `domain-context` skill in Symprex/ai-engineering:
[`writing-adrs.md`](https://github.com/Symprex/ai-engineering/blob/main/plugins/symprex-practices/skills/domain-context/references/writing-adrs.md)
and
[`adr-template.md`](https://github.com/Symprex/ai-engineering/blob/main/plugins/symprex-practices/skills/domain-context/references/adr-template.md).
This repository vendors the skill under `.claude/skills/domain-context/`, so change them there, never here.

In short: name the file `YYYY-MM-DD-<the-decision-as-a-sentence>.md`, with no number, and link to another ADR by its
title. Add the new ADR to the index below.

## Index

| Date | Decision |
|---|---|
| [2025-07-18](2025-07-18-no-general-nested-execution.md) | No general nested operation execution |
| [2026-09-15](2026-09-15-project-conditional-validators-into-openapi.md) | Project conditional validators into OpenAPI |
| [2026-11-27](2026-11-27-rerunning-an-operation-after-a-refused-save.md) | Rerunning an operation after a refused save |
| [2026-12-01](2026-12-01-nested-executions-leave-their-commits-to-the-root.md) | Nested executions leave their commits to the root (superseded 2026-12-15) |
| [2026-12-01](2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md) | Replaying a repeated request from an idempotency store |
| [2026-12-15](2026-12-15-resource-events-carry-their-own-data.md) | Resource events carry their own data; self queries and nested execution are removed |
