# AI agent playbook

This document adapts harness-engineering ideas into repository-specific rules for future AI sessions.

The goal is not just to have agents write code, but to have them improve the environment that tells future agents whether the code is correct.

## Core idea

The best AI workflow in this repo is:

1. read the relevant docs
2. find the deterministic harness
3. make the change
4. use tool feedback to correct it
5. improve the harness or guidance if the failure mode was avoidable

Do not rely on memory, tribal knowledge, or "someone will catch this in review".

## Non-negotiables for future AI sessions

### 1. Prefer deterministic feedback over intuition

Use the strongest available feedback loop:

- build diagnostics
- generator diagnostics
- snapshot diffs
- incremental-cacheability checks
- formatters and repository hooks
- structured runtime metadata

If the repo already has a deterministic check, use it before making assumptions.

### 2. When a mistake repeats, strengthen the system

If a tool failure or human review points out a repeated problem, the best fix is usually not "remember harder next time".

Prefer one of these instead:

- add or improve a diagnostic
- add or tighten a test
- improve a helper API
- update `/docs`
- add inspection tooling or metadata
- add a repo-local validation or inspection tool when that creates a clearer deterministic feedback loop

The repository should become more self-correcting over time.

### 3. Keep knowledge in version control

If guidance matters for future work, it belongs in the repository.

For this repo that means:

- `/docs` is the detailed source of truth
- `README.md` and `AGENTS.md` should point into `/docs`; `AGENTS.md` is the one agent-instruction file, and `.github/copilot-instructions.md` only points to it
- architecture, diagnostics, observability expectations, and implementation checklists should not live only in chat history
- for migration-plan work, durable sequencing or review decisions belong in `migration\plan.md` and the relevant `migration\...\plan.md` file, not only in session-local state such as chat, SQL todos, or the session `plan.md`
- for migration orchestration, `migration\progress.json` is the single source of truth for live migration state and must stay aligned with the current next-ready slice, active workstream, last completed slice, and open review gate; the markdown plans are reference material for ordering, rationale, and acceptance criteria, not competing live trackers
- Blueprint-specific usage and extension knowledge should also live in repo-local skills: keep `using-blueprint` as the canonical consumer-installable Blueprint skill, keep `extending-blueprint` as the repo-local overlay, and update the relevant skill in the same change when Blueprint behavior or workflow changes
- The sample app is part of the contract too: when Blueprint behavior changes in a consumer-visible way, keep `src\Blueprint.SourceGenerator.Sample` and any directly relevant sample-style fixture current in the same change instead of treating sample drift as a later cleanup task
- if an AI session needs repo-local disposable files, use `.scratch\` at the repository root so temporary experiments, copied output, and scratch notes stay out of tracked source trees
- `.scratch\` is disposable-only: review HTML still belongs in the launcher-provided review-artifact directory, and session-local plans still belong in the session workspace `plan.md`

### 4. Prefer machine-actionable outputs

When adding feedback, prefer formats that a human or AI can act on quickly:

- stable diagnostic IDs
- precise source locations
- structured manifests or registries
- generated outputs that can be diffed
- SARIF and JSON reports for larger refactors or migrations
- telemetry and metadata that explain the active surface

Vague prose is weaker than a concrete diagnostic, a failing snapshot, or a generated manifest.

### 5. Update docs when the contract changes

If a change affects:

- architecture
- generator flow
- diagnostics
- observability expectations
- developer tooling
- implementation checklists

then the relevant `/docs` file should be updated in the same change.

## Test suites

`AGENTS.md` lists the commands. This is what each suite needs and covers.

- `Blueprint.SourceGenerator.Tests`: the main unit and snapshot tests for the generators and the runtime model, including the code-emission suite under `Emit\` (`Blueprint.SourceGenerator.Tests.Emit`). `TestHelpers.cs` compiles in-memory source, runs the incremental generator twice and asserts that the second run is fully cached.
- `Blueprint.SourceGenerator.Tests.Integration`: integration tests for generated pipelines and sample-style consumption.
- `Blueprint.EndToEnd.Tests`: the cross-service suite. The sample inner app and the sample gateway each run through their real `Startup` on real Kestrel at an ephemeral loopback port, trusting one in-process test JWT issuer. It is the default seam for behaviour that crosses the gateway-to-inner hop. New scenarios join the `SampleSystemCollection` fixture; a further app is started through `MultiAppHost.StartAsync<TStartup>` and pointed at its upstream by configuration.
- PostgreSQL tests are `[PostgresFact]` (`src\Blueprint.Marten.Tests\Postgres\`). With Docker running they need no setup: the first one in a test process starts a throwaway `postgres:17` container with Testcontainers, which every later one in that process shares and Testcontainers removes when the process exits. Each test works in a schema of its own that it drops. When Docker is not running they fail, saying so, rather than skip. `BLUEPRINT_TEST_POSTGRES` points them at an existing database by connection string instead, and then no container starts. CI runs on Linux, where they start their container the same way, so these tests run on every PR.
- Single tests and single files:
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~AppDataModelSourceGeneratorTests.When_not_partial_then_reports_diagnostic"`
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~Blueprint.SourceGenerator.Tests.Emit"`
  - `dotnet format .\Blueprint.sln --no-restore --include src\Blueprint.SourceGenerator\Generators\App\AppDataModelSourceGenerator.cs`
- To inspect generated files in the sample consumers, use the commented `EmitCompilerGeneratedFiles` and `CompilerGeneratedFilesOutputPath` settings already in the sample `.csproj` files.

## Repo-specific working loop

### Before you change code

- Start in `docs/README.md`.
- Read the most relevant detailed docs for the change.
- Identify the build, snapshot, and generator harness you expect to exercise.
- For migration orchestrator sessions, finding the next slice is only the beginning of the loop. In the same launcher invocation, move from slice selection to a failing proof and then to the first production change, and then keep going through up to 5 related slices one-by-one when the updated `migration\progress.json` state unlocks them and no blocker or review gate stops you.
- For migration orchestrator sessions, lack of an explicitly human-approved next slice is not a reason to pause. Choose the narrowest dependency-safe follow-on autonomously, write that choice into `migration\progress.json` first, record the rationale in the durable plans, and keep going unless a real blocker or explicit review gate exists.
- For any feature, bugfix, refactor, or behavior change, use the repo-local `test-driven-development` skill mindset first: write the failing proof before production edits and watch it fail for the right reason.
- Do not use reflection in tests to assert that a contract exists or to invoke private/internal helpers. If the right behavior is not testable through a supported seam, improve that seam first.
- For pipeline contributor or module slices, write the test matrix down before coding. The default minimum is:
  - a full generator snapshot of the affected pipeline shape
  - compile-time invalid-configuration or diagnostic coverage for any symbol-backed declarative contract the generator can validate
  - runtime integration coverage in `Blueprint.SourceGenerator.Tests.Integration` that executes the generated pipeline for both success and failure paths
- A generated-source substring assertion is only a supporting check. It is not the primary proof for pipeline behavior.

### While you change code

- Favor compile-time enforcement over runtime repair.
- Keep runtime behavior simple and inspectable.
- Reuse the existing generator and `Emit` builder patterns before inventing ad-hoc output logic.
- Treat XML documentation as part of the contract for non-test C# code: explain rationale, invariants, and expected usage rather than paraphrasing signatures. Actual `*Test.cs` / `*Tests.cs` files stay exempt, but reusable test infrastructure such as `TestHelpers`, fixture generators, and `TestBase` should still carry useful XML docs.
- For new planning helpers, registries, or orchestration seams, cover the happy path, the failure/diagnostic path, and the determinism edge cases that keep generation stable.
- For pipeline behavior changes, keep the three proof layers aligned:
  - snapshots prove the complete emitted shape
  - diagnostics prove invalid source contracts fail early
  - integration tests prove generated pipelines actually execute correctly at runtime
- Keep contributor naming and layout explicit: concrete module types end with `Module`, live in dedicated subfolders under `src\Blueprint.SourceGenerator\Modules`, module-specific helper files live beside the owning module in that folder, and seam methods should be named `ContributeTo<Thing>` instead of a generic `Contribute`.
- For pipeline planning, prefer helper APIs that imply stage participation when contributors register render steps or variables; do not rely on manual `AddContribution(...)` bookkeeping when the type design can enforce the contract directly.
- Planning context classes may expose a small read-only metadata surface when it keeps module code clearer, but do not leave mutable plan/execution objects or record-style grab-bags available for modules to bypass the helper surface.

### After tools or humans give feedback

- If something fails unexpectedly, use the `systematic-debugging` skill mindset before proposing fixes: investigate the root cause first, then change the smallest thing that proves the hypothesis.
- fix the immediate issue
- decide whether a stronger diagnostic, test, doc, or tool should exist
- add the improvement when it is reasonable and directly related
- If the feedback is "the agent stopped at planning" or "the next slice was rediscovered but not actioned", treat that as an orchestration bug. Tighten the launcher prompt, durable migration guidance, and `migration\progress.json` contract in the same change instead of relying on memory, and remove any stale prompt-owned slice summary that duplicates the JSON tracker.
- If the feedback is "the agent asked for approval just to choose the next slice", treat that as the same orchestration bug. Tighten the durable guidance so the orchestrator picks the next safe slice itself and only escalates when a real blocker or explicit review gate remains.

### Before you ask for commit-level human review

- Use the `verification-before-completion` skill mindset before any success claim: rerun the fresh verification command, read the output, and only then say the slice is passing or ready for review.
- Finish your own review pass first, including tests, formatting, generated-output review, and any review-agent follow-up that the slice needs.
- Include a sample-app check in that verification pass whenever the change affects consumer-visible contracts, generated registration/output, or sample-visible workflow. If `Blueprint.SourceGenerator.Sample` or a directly relevant sample-style fixture drifts, update it before commit.
- Generate a visual review handoff with the `visual-explainer` skill before commit for any migration-plan slice or phase gate.
- Treat any feedback from that visual review handoff as input for another AI review/fix round before committing.
- Write that visual review HTML to the launcher-provided allow-listed review artifact directory (currently `$HOME\.agent\diagrams`) so the artifact survives beyond the session workspace and is immediately accessible to the reviewer.
- If review closes a decision about ordering, next slice selection, or architecture direction, write that decision back into `migration\plan.md` before ending the session.
- If a slice is obviously complete and no review gate remains open, make a small, focused git commit before switching to unrelated work or ending the session.
- For migration orchestrator batches, finish each completed slice before advancing: verify it, generate the visual review handoff, commit it, refresh `migration\progress.json`, and only then take the next related slice.
- Treat that visual handoff as part of the artifact set, not as a presentation extra. It should show:
  - the architectural delta and why it matters
  - key code snippets and file touch points
  - representative generated outputs or artifacts such as pipelines, descriptors, manifests, reports, or fixture outputs
  - review findings already addressed plus any remaining risks or confidence gaps
  - explicit feedback prompts for the human reviewer that should be fed back into the next AI review round before commit
- Open the generated HTML locally and confirm it is readable before handing off to a human.
- When handing a review question to a human, do not present a raw question alone; give your recommendation first, include 2-3 concrete options when useful, and mention any material consulted-agent agreement or dissent.

## What "self-learning" means here

In this repo, self-learning does not mean inventing hidden heuristics.

It means:

- learning from build and test output
- learning from snapshot diffs
- learning from generated output
- learning from human review
- then writing the result back into code, diagnostics, tests, docs, or tooling, including repo-local tools that validate or explain the codebase better

Future agents should inherit a better repo, not just a patched one.

## Large-scale refactoring workflow

When a refactor is too large for ordinary local edits:

- choose the lightest safe layer from `docs\refactoring-workflow.md`
- prefer Roslyn analyzers/code fixes or a workspace-based codemod over regex/manual batch edits
- require a dry-run and a machine-readable report for large codemods
- update the refactoring workflow docs if the toolchain, commands, or artifact contract changes

## Good outputs for large API surfaces

As the API surface grows, future work should favor tooling and metadata that answer "what exists?" quickly:

- operation and route manifests
- descriptor summaries
- serializer-context coverage signals
- dev-only introspection endpoints or CLI tools
- telemetry that maps runtime activity back to generated artifacts

If a surface is too large to inspect manually, build a better surface for inspection.
