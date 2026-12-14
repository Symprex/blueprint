# blueprint — agent instructions

**This file is the canonical agent-instruction file for this repository.** Claude Code reads it through the `@AGENTS.md` import in `CLAUDE.md`, and Copilot's code review and coding agent read it directly. `.github/copilot-instructions.md` is only a pointer here, for Copilot surfaces that read nothing else. Put repository-wide agent guidance in this file, not in either of those.

`/docs` holds the detailed truth (start at [`docs/README.md`](docs/README.md)). This file holds the commands, the conventions and pointers into `/docs`.

## Build and test commands

- `dotnet tool restore`, then `dotnet husky install`: once per fresh clone. They install the pre-commit hook, which runs `dotnet format Blueprint.sln --no-restore --include ${staged}` on staged `.cs` files and re-stages them.
- `dotnet build .\Blueprint.sln`: repo-wide validation. There is no separate lint command. Analysers and StyleCop run during the build, and `Directory.Build.props` sets warnings-as-errors repo-wide.
- `dotnet format .\Blueprint.sln --no-restore`: after changing C# or MSBuild files, before validation or commit.
- `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj`: the main unit and snapshot tests for the generators and runtime model, including the code-emission suite under `Emit\` (`Blueprint.SourceGenerator.Tests.Emit`).
- `dotnet test .\src\Blueprint.SourceGenerator.Tests.Integration\Blueprint.SourceGenerator.Tests.Integration.csproj`: integration tests for generated pipelines and sample-style consumption.
- `dotnet test .\src\Blueprint.EndToEnd.Tests\Blueprint.EndToEnd.Tests.csproj`: the cross-service suite. The sample inner app and the sample gateway each run through their real `Startup` on real Kestrel at an ephemeral loopback port, trusting one in-process test JWT issuer. It is the default seam for behaviour that crosses the gateway-to-inner hop. New scenarios join the `SampleSystemCollection` fixture; a further app is started through `MultiAppHost.StartAsync<TStartup>` and pointed at its upstream by configuration.
- Tests that need a real PostgreSQL are `[PostgresFact]` (`src\Blueprint.Marten.Tests\Postgres\`). With Docker running they need no setup: the first one in a test process starts a throwaway `postgres:17` container with Testcontainers, which every later one in that process shares and Testcontainers removes when the process exits. Each test works in a schema of its own that it drops. When Docker is not running they fail, saying so, rather than skip. `BLUEPRINT_TEST_POSTGRES` points them at an existing database by connection string instead, and then no container starts. CI runs on Linux, where they start their container the same way, so these tests run on every PR.
- Single-test examples:
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~AppDataModelSourceGeneratorTests.When_not_partial_then_reports_diagnostic"`
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~Blueprint.SourceGenerator.Tests.Emit"`
  - `dotnet format .\Blueprint.sln --no-restore --include src\Blueprint.SourceGenerator\Generators\App\AppDataModelSourceGenerator.cs`

The same commands, with scopes and the commit gate, are in `.symprex/config.json`. A Symprex workflow stage reads them from there rather than inferring them. The stages are human-invoked: `/symprex:plan`, `/symprex:execute`, `/symprex:complete`. `.symprex/STATE.md` is the session's own scratch file, gitignored and ephemeral. It is not a record of anything, and `/symprex:plan` refuses to run until it is gitignored. Durable session state stays in `migration\progress.json`, the migration plans, and `.scratch\` for disposable files.

## Two sets of skills, and which one wins on .NET

- **`.claude/skills/`**: the vendored `symprex-practices` pack from [Symprex/ai-engineering](https://github.com/Symprex/ai-engineering), kept level by `.github/workflows/sync-agent-skills.yml`. Organisation-wide conduct standards. Do not edit them here; a local edit is overwritten by the next sync. The same rules also arrive path-scoped as `.claude/rules/*.md` and `.github/instructions/*.instructions.md`.
- **`.agents/skills/`**: this repository's own set, including the full `dotnet-*` reference library. It is the authority on .NET here. Those files are substantially more detailed than any organisation-wide pack, which is why the `symprex-dotnet` pack is deliberately *not* vendored into this repository.

## Pull requests and releases

- Every change starts from an issue raised with a form in [`.github/ISSUE_TEMPLATE/`](.github/ISSUE_TEMPLATE/) (Bug, Enhancement, Tech work, Operational); blank issues are off.
- A PR body follows [`.github/pull_request_template.md`](.github/pull_request_template.md) and keeps a literal `Closes #<n>` line under `# Issues`.
- PR titles and commit messages are Conventional Commits, `type(scope): description`, with `!` for a breaking change. The **PR title** check enforces it and labels the PR for the release notes.
- Only the **Publish** workflow (`publish.yml`, started by hand on `main`) releases a version. Never push a `v*` tag by hand.
- Read [`docs/releasing.md`](docs/releasing.md) (or the `releasing-blueprint` skill, its short form) before titling a PR or publishing: types, the major/minor/patch rules and the publish steps.

## Docs source of truth

- For non-trivial work, start with `docs/guiding-principles.md`, `docs/architecture.md`, `docs/compile-time-validation.md`, `docs/observability-and-dev-experience.md`, `docs/ai-agent-playbook.md` and `docs/implementation-checklists.md`.
- If a change affects architecture, generator flow, diagnostics, observability, developer tooling or project principles, update the relevant `/docs` file in the same change.
- If a change affects how Blueprint is consumed by downstream repos or extended in this repo, update the relevant Blueprint skill in the same change: `using-blueprint` for consumer and install guidance, `extending-blueprint` for repo-internal contributor guidance.
- If a change affects Blueprint's consumer contract, generated registration or output shape, or sample-visible workflow, keep `src\Blueprint.SourceGenerator.Sample` up to date in the same change.

## Repo-local scratch workspace

- Repo-local temporary or scratch files go under `.scratch\` at the repository root, not beside source files and not at the repo root.
- `.scratch\` is gitignored and only for disposable work files. Delete them when the task is done unless the user asks to keep them.
- Not for durable review artifacts or planning state. Visual review HTML belongs in the launcher-provided allow-listed review artifact directory, and session-local planning in the session workspace `plan.md`.

## Migration review handoff

- For migration-plan work, finish each completed slice with a self-review and then a `visual-explainer` HTML review document before commit or phase handoff.
- That review document highlights the architectural delta, interesting code snippets, representative generated outputs or artifacts, validation evidence, review findings, open concerns, and concrete questions for the human reviewer.
- Write visual review handoffs and similar human-review HTML into the launcher-provided allow-listed review artifact directory (currently `$HOME\.agent\diagrams`) unless the user asks for a different location.
- Treat human feedback from that visual review as input for another AI review and fix round before committing.
- Migration orchestration sessions must not end at slice selection, plan creation or todo creation alone. Once the next ready slice is identified, continue in the same session into failing proof and the first implementation step, and then keep working through up to 5 related slices per invocation: verify, create the visual review handoff, commit, refresh `migration\progress.json`, and repeat until an explicit blocker or human review gate stops the work.
- Keep `migration\progress.json` aligned with the durable rationale and acceptance criteria in `migration\plan.md` and the active workstream plan whenever the current ready slice, last completed slice or open review gate changes. `migration\progress.json` is the only live tracker for that state.
- If the plans do not name the next slice, do not stop to ask for permission. Pick the narrowest dependency-safe follow-on, persist it into `migration\progress.json`, record the rationale in the durable migration plans, and continue unless a real blocker or explicit review gate exists.

## TDD and verification expectations

- All implementation work follows TDD: write the failing proof first, watch it fail for the right reason, then make the minimum production change. Start from the relevant existing test, snapshot or validation path, and finish by rerunning the targeted tests before broader validation.
- Use these skills (vendored under `.claude/skills/`; two were renamed in the move):
  - `test-driven-development` before feature, bugfix, refactor or behaviour-change edits
  - `diagnosing-bugs` (was `systematic-debugging`) before fixing any unexpected test, build or runtime failure
  - `verifying-work` (was `verification-before-completion`) before claiming success, moving on or preparing to commit
- Sample-app alignment is part of verification, not optional cleanup: when a change affects consumer-visible contracts, generated registration or output, or sample-visible workflow, confirm the sample app reflects the current contract before claiming success.
- For new planning helpers, registries and orchestration seams, cover happy paths, failure and diagnostic paths, and determinism edge cases.
- Pipeline or module feature work (including pipeline contributor slices) owes this test matrix, built up front and kept explicit:
  - a full generator snapshot that captures the complete pipeline shape
  - a compile-time source or diagnostic test for invalid declarative or string-backed configuration, when the generator can know it is wrong
  - `Blueprint.SourceGenerator.Tests.Integration` coverage that executes the generated pipeline for both valid and invalid paths and proves short-circuiting or handler execution
- If one of those layers truly does not apply, record why in the session plan and the relevant migration plan before coding. Generated-source substring assertions may supplement the matrix but never replace it.

## High-level architecture

- `Blueprint.Runtime.Model` is the contract layer: CQRS operation interfaces, descriptors, links and the `BlueprintApp` registry.
- `Blueprint.SourceGenerator` is the compile-time layer. It emits API resource helper partials, operation descriptors, app registrations, executor pipelines and generated executors. Detailed flow is in `docs/architecture.md`.
- `Blueprint.Runtime` is the execution and ASP.NET Core integration layer. It consumes generated metadata and pipelines rather than rediscovering the API surface at runtime.
- `Blueprint.SourceGenerator.Sample` and `Blueprint.SourceGenerator.Sample.Contract` are the reference consumers. They reference `Blueprint.SourceGenerator` as an analyzer (`OutputItemType="Analyzer"`, `ReferenceOutputAssembly="false"`), so they are the fastest way to see generated code consumed in a real app.
- `src\Blueprint.SourceGenerator\Emit` (namespace `Blueprint.SourceGenerator.Emit`) is the vendored code-emission library used by generator code. The builder surface that companion generator packages use (`ICodeWriter`, `ClassBuilder` and the other builders and their extension methods) is `public` and covered by `CompanionModulePublicSurfaceTests`, so do not make it `internal`; only the implementation helpers (`SourceWriter` and the former `Internals` helper classes) are `internal`. Prefer its builders over ad-hoc string concatenation when changing generator output.

## Key conventions

- Package versions live in the root `Directory.Packages.props`. A `PackageReference` never carries `Version=`; the exception is a `VersionOverride` with a comment saying why.
- Blueprint apps are `partial` classes marked `[BlueprintAppScan]`. When operations live in another assembly, the app uses `[BlueprintAppScan(FromAssemblyOf = typeof(...))]` to bring them into the generated registration set.
- Operations are declared in the contract/model layer and implement `ICommand` or `IQuery`, both of which extend `IOperation`. Operations expose `static ApiOperationDescriptor Configure()`, usually through generated partial code rather than by hand.
- A new setting goes on its package's registration entry point, as an options callback: `services.AddBlueprintMarten(marten => marten.TreatUniqueViolationAsConcurrencyConflict(...))`, or a `ConfigureX(Action<XOptions>)` on `AddBlueprintApi`'s builder. Do not add a loose `services.X(...)` extension beside it; if the entry point takes no options yet, add the `Action<...Options>` overload. Write the consumer's registration snippet before the API and check it reads like the package's others. Pass separate values as separate arguments, never one string the code must split or join (such as `"schema.constraint"`).

### Generators and modules

- Generator changes often span more than one emitter. If you change operation discovery or generated registration shape, check the descriptor generator, app registration generator and pipeline/executor generator together so runtime registration and execution stay aligned.
- If you change link, URL or marker-attribute generation, update both the module layer (`IBlueprintSourceGeneratorModule` / `LinkGenerationModule`) and the descriptor generator so analysis-time metadata and emitted descriptor code stay in sync.
- Concrete generator modules end with the `Module` suffix and live in dedicated subfolders under `src\Blueprint.SourceGenerator\Modules` (for example `Modules\LinkGeneration\LinkGenerationModule.cs`). Module-specific helper files live beside the owning module in that folder, not at the `Modules` root.
- Contributor capability methods are named for the seam they populate (`ContributeToDescriptor`, `ContributeToPipeline` and similar `ContributeTo<Thing>` names), not a generic `Contribute`.
- For pipeline planning, stage participation is inferred by helper APIs such as render-step and variable registration; do not introduce or reintroduce explicit `AddContribution(...)` bookkeeping in module call sites.
- Planning context classes may expose a small read-only metadata surface when it keeps module code clearer, but never mutable plan or execution state, or record-style grab-bags that bypass the approved helper surface.
- Prefer compile-time validation over runtime repair. `LinkGenerationModule` and the BP/BPLG diagnostics are the pattern. When a string literal or declarative contract can be proven at build time, surface it as a diagnostic.
- To inspect generated files in the sample consumers, use the commented `EmitCompilerGeneratedFiles` and `CompilerGeneratedFilesOutputPath` settings already in the sample `.csproj` files.

### Tests

- Generator tests are not just string snapshots. `src\Blueprint.SourceGenerator.Tests\TestHelpers.cs` compiles in-memory source, runs the incremental generator twice, and asserts the second run is fully cached. A change can fail tests by breaking incremental cacheability even when the generated text looks correct.
- Snapshot baselines live under `src\Blueprint.SourceGenerator.Tests\Generators\*\Snapshots\*.verified.txt`. For an intentional output change, review the `.received.*` file before promoting it to `.verified.*`; never update a snapshot without reading the generated diff.
- Keep module-specific tests in module-specific test files, not in shared catch-all test files.

### Code style

- Repo-wide style comes from `src\.editorconfig` and `src\Stylecop.json`: 4-space indents, `using` directives outside namespaces, underscore-prefixed private fields, `this.` qualification, `Async` suffix on async methods, nullable enabled, preview C# features allowed.
- XML documentation on non-test C# explains rationale, invariants and expected usage, not the signature. The build enforces it across non-test projects and reusable test infrastructure (`TestHelpers`, fixture generators, `TestBase`); `*Test.cs` and `*Tests.cs` files are exempt.
- Comments explain the invariant, constraint, fallback boundary or trade-off the code does not show. Do not restate the next line.
- Prefer `static` lambdas in LINQ and similar delegate-heavy code whenever the lambda captures no local state.
- Keep an eye on observability and inspection surfaces. Generated pipelines already emit activity and structured logging hooks; runtime work should keep moving toward full OpenTelemetry and OTLP-friendly observability, plus developer- and AI-friendly diagnostics and tooling for large API surfaces.
