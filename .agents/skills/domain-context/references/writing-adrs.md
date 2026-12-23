# Writing an ADR

This is the one convention for Architectural Decision Records (ADRs) in every Symprex repository. Start each one from [adr-template.md](adr-template.md).

An ADR records one decision that is hard to reverse, would surprise a future reader, and came from a real trade-off. It has to make sense to someone who has never seen the issues, PRs, specs or conversations behind it.

## Name and place

- **Directory:** the repository's ADR directory, `docs.adr` in `.symprex/config.json`.
- **File name:** `YYYY-MM-DD-<the-decision-as-a-sentence>.md`, dated the day the ADR is first committed. Example: `2026-12-09-integrations-are-one-document-with-embedded-connections.md`.
- **No number.** Numbers collide when ADRs are written in parallel, and a date with the decision does not. Older numbered ADRs keep their names until someone renames them; a new ADR never takes a number.
- **Link to another ADR by its title**, not by a number or a date.

## Rules

- **Lead with the decision.** The title and the first line say what was decided, before any context.
- **One decision per ADR.** A design that builds on the decision, such as the first modules of a new service, gets its own ADR or design document, linked from this one. An ADR that needs several "and"s in its title is several ADRs.
- **Keep what is true apart from what will be.** Context describes things as they stood on the decision date, in the present tense, and stays that way: when the code or the product changes later, the Context is not moved into the past tense (see [When a decision changes](#when-a-decision-changes)). The decision, and anything that does not exist yet, is written as what we will do ("the portal will hold no data"), never as present fact.
- **No people in the body.** Record what was decided and why, not who said so: no names, and no review history ("agreed with … in the review of …"). Who took part, such as deciders and reviewers, may be listed in `## References`.
- **No ids in the body.** No issue, PR, epic or spec numbers. Where another document's id matters, such as a spec's D11 or an epic's "piece 2", write out what it says.
- **Links go in References.** Issue, PR, epic, spec and external links appear only in the closing `## References` section, and the ADR must read fully without them. Links to other ADRs and to the glossary are part of the same record and may appear anywhere, including the status line.
- **Decisions, not tracking.** Rollout status, follow-ups and piece maps belong on the issue.
- **Say where the decision stops.** An open question that bounds it, such as one that must be settled before a step the ADR describes, goes in `### Not decided here`, as a plain question with its options. Smaller open questions go on the issue. Once a question is settled, remove it and write the answer into the decision.
- **Explain every term** on first use, or link it to the repository's glossary (`docs.glossary`). A label the ADR defines for itself, such as R1, carries a short name wherever it is used: "R1, our records hold the request".
- **Record the alternatives.** Each real alternative and the specific reason it lost. Without them, a future reader cannot tell whether their "obvious" idea was already considered and rejected, or simply never occurred to anyone.
- **Tables and mermaid diagrams are fine** where they say it more clearly than prose.

## When a decision changes

Rewrite the decision and add one dated line to the status saying what changed ("Amended 2027-01-15: …"). If a new decision replaces it, mark it "Superseded by", followed by a link to the new ADR by its title and the date, and link back from the new ADR.

Never rewrite the Context. It records why the decision made sense on the day it was taken, and that does not change when the world around it does. A change to the facts goes in the dated status line, or into a new ADR that supersedes this one.
