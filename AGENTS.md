# blueprint — agent instructions

**This is the canonical agent-instruction file for this repository.** Claude Code reads it through the `@AGENTS.md` import in `CLAUDE.md`. Copilot code review and the Copilot coding agent read it directly. `.github/copilot-instructions.md` only points here. Put repository-wide agent guidance here, not in either of those.

It loads in every session, so each rule is one line here, and the detail is in `/docs` (start at [`docs/README.md`](docs/README.md)). Before non-trivial work, read [`docs/ai-agent-playbook.md`](docs/ai-agent-playbook.md) and [`docs/implementation-checklists.md`](docs/implementation-checklists.md).

## Commands

- Fresh clone: `dotnet tool restore`, then `dotnet husky install`. These install the pre-commit hook, which formats staged `.cs` files and re-stages them.
- `dotnet build .\Blueprint.sln` is the lint. Analysers and StyleCop run in the build, with warnings as errors repo-wide.
- Run `dotnet format .\Blueprint.sln --no-restore` after changing C# or MSBuild files.
- Tests: `dotnet test` on `src\Blueprint.SourceGenerator.Tests` (generators, snapshots, runtime model, `Emit`), `src\Blueprint.SourceGenerator.Tests.Integration` (generated pipelines executed), and `src\Blueprint.EndToEnd.Tests` (sample gateway and inner app on real Kestrel; the default seam for cross-service behaviour).
- `[PostgresFact]` tests need Docker running, or `BLUEPRINT_TEST_POSTGRES` set to a connection string. Without either they fail rather than skip.
- What each suite covers, single-test filters and how to inspect generated files: [`docs/ai-agent-playbook.md#test-suites`](docs/ai-agent-playbook.md#test-suites).

`.symprex/config.json` holds the same commands plus scopes and the commit gate, for the human-invoked Symprex stages (`/symprex:plan`, `/symprex:execute`, `/symprex:complete`). `.symprex/STATE.md` is gitignored scratch for one session, not a record.

## Skills: two sets, and which wins on .NET

- **`.claude/skills/`** is the vendored `symprex-practices` pack from [Symprex/ai-engineering](https://github.com/Symprex/ai-engineering), synced by `.github/workflows/sync-agent-skills.yml`. Do not edit it here: the next sync overwrites local edits. The same rules arrive path-scoped as `.claude/rules/*.md` and `.github/instructions/*.instructions.md`.
- **`.agents/skills/`** is this repository's own set, including the `dotnet-*` library. It is the authority on .NET here, which is why the `symprex-dotnet` pack is not vendored.

## Pull requests and releases

- Every change starts from an issue raised with a form in [`.github/ISSUE_TEMPLATE/`](.github/ISSUE_TEMPLATE/). The PR body follows [`.github/pull_request_template.md`](.github/pull_request_template.md) and keeps a literal `Closes #<n>` line.
- PR titles and commit messages are Conventional Commits (`type(scope): description`, with `!` for breaking). The **PR title** check enforces this.
- Only the hand-started **Publish** workflow releases. Never push a `v*` tag. Read [`docs/releasing.md`](docs/releasing.md) or the `releasing-blueprint` skill before titling a PR or publishing.

## How to work

- **TDD for all implementation.** Write the failing proof first and watch it fail for the right reason. Use `test-driven-development` before editing, `diagnosing-bugs` on an unexpected failure, and `verifying-work` before claiming success.
- **Pipeline or module features owe three proofs, planned up front:** a full generator snapshot of the pipeline, a compile-time diagnostic test for invalid configuration the generator can detect, and an integration test that runs the generated pipeline on valid and invalid paths. If a layer does not apply, record why before coding. A substring assertion on generated source supplements these and never replaces them.
- **Same change, not later:** update the relevant `/docs` file when architecture, generator flow, diagnostics, observability, tooling or principles change. Update the `using-blueprint` or `extending-blueprint` skill when consumption or extension changes. Update `src\Blueprint.SourceGenerator.Sample` when the consumer contract or generated output changes.
- **ADRs** go in `docs/adr/` as `YYYY-MM-DD-<the-decision-as-a-sentence>.md`, dated the day the ADR is first committed, never numbered, and linked by their title. Add each one to the index in [`docs/adr/README.md`](docs/adr/README.md). The company-wide rules are in the `domain-context` skill.
- **Scratch files** go in `.scratch\` at the repo root (gitignored, disposable), never beside source.
- **Migration orchestration** keeps going through up to 5 related slices per invocation. Each slice gets verify, a `visual-explainer` review handoff, a commit and a `migration\progress.json` refresh. `progress.json` is the only live tracker. Full loop: [`docs/ai-agent-playbook.md`](docs/ai-agent-playbook.md).

## Architecture

Detail: [`docs/architecture.md`](docs/architecture.md).

- `Blueprint.Runtime.Model`: the contract layer (operation interfaces, descriptors, links, the `BlueprintApp` registry).
- `Blueprint.SourceGenerator`: the compile-time layer. It emits descriptors, app registrations, executor pipelines and executors.
- `Blueprint.Runtime`: execution and ASP.NET Core integration. It consumes generated metadata and does not rediscover the API at runtime.
- `Blueprint.SourceGenerator.Sample` (+ `.Contract`): the reference consumers. They reference the generator as an analyzer.
- `src\Blueprint.SourceGenerator\Emit`: the code-emission library. Use its builders, not string concatenation. Its builder surface (`ICodeWriter`, `ClassBuilder`, the other builders and their extensions) is public for companion generators and guarded by `CompanionModulePublicSurfaceTests`, so never make it `internal`.

## Key conventions

- **Blueprint is standalone: never name a consumer.** Code, tests, docs, ADRs, skills, comments and commit messages never name a product that consumes Blueprint, its apps, its epics or its repository paths and commits. Describe the need generically ("an app that finds or creates a record keyed on an outside id", "a legacy Blueprint app"), and use neutral sample names in tests.
- **Settings go on the package's entry point.** A new setting goes on its package's registration entry point, as an options callback: `services.AddBlueprintMarten(marten => marten.TreatUniqueViolationAsConcurrencyConflict(...))`, or a `ConfigureX(Action<XOptions>)` on `AddBlueprintApi`'s builder. Do not add a loose `services.X(...)` extension beside it; if the entry point takes no options yet, add the `Action<...Options>` overload. Write the consumer's registration snippet before the API and check it reads like the package's others. Pass separate values as separate arguments, never one string the code must split or join (such as `"schema.constraint"`).
- Package versions live in `Directory.Packages.props`. A `PackageReference` never carries `Version=`; a `VersionOverride` needs a comment saying why.
- Apps are `partial` classes marked `[BlueprintAppScan]` (`FromAssemblyOf = typeof(...)` for operations in another assembly). Operations implement `ICommand` or `IQuery` and expose a generated `static ApiOperationDescriptor Configure()`.
- Prefer compile-time validation over runtime repair. If the build can prove a string or declarative contract wrong, report a diagnostic. `LinkGenerationModule` and the BP/BPLG diagnostics are the pattern.
- A change to discovery or registration shape touches the descriptor, app-registration and pipeline generators together. A change to link, URL or marker-attribute generation touches both the module layer and the descriptor generator.
- Module naming and layout (`*Module` in its own folder under `Modules\`, `ContributeTo<Thing>` seams, no `AddContribution(...)` bookkeeping, read-only planning contexts): [`docs/ai-agent-playbook.md`](docs/ai-agent-playbook.md#while-you-change-code).
- Generator tests run the generator twice and assert that the second run is fully cached. A test can fail on cacheability even when the generated text looks right.
- Snapshots: review the `.received.*` diff before promoting it to `.verified.*`. Never overwrite a baseline unread.
- Style comes from `src\.editorconfig` and `src\Stylecop.json`: `using` outside namespaces, `_` private fields, `this.`, an `Async` suffix, nullable on.
- XML docs on non-test C# (and reusable test infrastructure) explain rationale, invariants and usage, and the build enforces them. Comments explain what the code cannot show. Never restate the next line.
- Prefer `static` lambdas when nothing is captured. Keep module-specific tests in module-specific files.
- Observability is part of a feature: keep tracing and structured logging, and keep moving toward OpenTelemetry/OTLP.
