# Copilot instructions for `blueprint`

## Build and test commands

- `dotnet tool restore`  
  Restores local repository tools such as Husky.NET. Run this in a fresh clone before relying on the pre-commit hook.

- `dotnet husky install`  
  Installs the repository's Git hooks for the current clone. Run this once after restoring tools so staged `.cs` files are auto-formatted on commit.

- `dotnet build .\Blueprint.sln`  
  Use this for repo-wide validation. There is no separate lint command; compiler analyzers and StyleCop rules run during build, and `Directory.Build.props` enables warnings-as-errors across the repo.

- `dotnet format .\Blueprint.sln --no-restore`  
  Run this after changing C# or MSBuild files so code style is normalized before validation or commit.

- `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj`  
  Runs the main unit and snapshot tests for the generators plus runtime-model tests, including the vendored code-emission suite under `Emit\` (`Blueprint.SourceGenerator.Tests.Emit`).

- `dotnet test .\src\Blueprint.SourceGenerator.Tests.Integration\Blueprint.SourceGenerator.Tests.Integration.csproj`  
  Runs the integration tests for generated pipelines and sample-style consumption.

- `dotnet test .\src\Blueprint.EndToEnd.Tests\Blueprint.EndToEnd.Tests.csproj`  
  Runs the cross-service suite: the sample inner app and the sample gateway, each through its real `Startup` on real Kestrel at an ephemeral loopback port, trusting one in-process test JWT issuer. It is the default seam for behaviour that crosses the gateway-to-inner hop. New scenarios join the `SampleSystemCollection` fixture; a further app is started through `MultiAppHost.StartAsync<TStartup>` and pointed at its upstream by configuration.

- Tests that need a real PostgreSQL are `[PostgresFact]` (`src\Blueprint.Marten.Tests\Postgres\`). With Docker running they need no setup: the first one in a test process starts a throwaway `postgres:17` container with Testcontainers, which every later one in that process shares and Testcontainers removes when the process exits. Each test works in a schema of its own that it drops. When Docker is not running they fail, saying so, rather than skip. `BLUEPRINT_TEST_POSTGRES` points them at an existing database by connection string instead, and then no container starts. CI runs on Linux, where they start their container the same way, so these tests run on every PR.

- Single-test examples:
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~AppDataModelSourceGeneratorTests.When_not_partial_then_reports_diagnostic"`
  - `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~Blueprint.SourceGenerator.Tests.Emit"`
  - `dotnet format .\Blueprint.sln --no-restore --include src\Blueprint.SourceGenerator\Generators\App\AppDataModelSourceGenerator.cs`

## Agent skills in this repository

Two sets, and the distinction matters when deciding which to trust:

- **`.claude/skills/`** is the vendored `symprex-practices` pack from
  [Symprex/ai-engineering](https://github.com/Symprex/ai-engineering), kept level by
  `.github/workflows/sync-agent-skills.yml`. These are organisation-wide conduct standards. Do not
  edit them here; a local edit is overwritten by the next sync. The same rules also arrive
  path-scoped as `.claude/rules/*.md` and `.github/instructions/*.instructions.md`.
- **`.agents/skills/`** is this repository's own set, including the full `dotnet-*` reference
  library. It is untouched and remains the authority on .NET here — those files are substantially
  more detailed than any organisation-wide pack, and the `symprex-dotnet` pack is deliberately not
  vendored into this repository for that reason.

Repository conventions — scopes, commands, the gate — are in `.symprex/config.json`.

## Pull requests and releases

- Every change starts from an issue raised with an issue form in `.github/ISSUE_TEMPLATE/` (Bug, Enhancement, Tech work, Operational); blank issues are off.
- A PR body follows `.github/pull_request_template.md` and keeps a literal `Closes #<n>` line under `# Issues`.
- PR titles are Conventional Commits, `type(scope): description`, with `!` for a breaking change. The **PR title** check enforces it and labels the PR for the release notes.
- Only the **Publish** workflow (`publish.yml`, started by hand on `main`) releases a version. Never push a `v*` tag by hand.
- Types, the major/minor/patch rules and the publish steps: `docs/releasing.md`. The `releasing-blueprint` skill is the short form.

## Docs source of truth

- `/docs/README.md` is the entry point for detailed repository guidance. Treat `/docs` as the detailed source of truth for architecture, principles, observability, and AI workflow.

- If a change affects architecture, generator flow, diagnostics, observability, developer tooling, or project principles, update the relevant `/docs` file in the same change.
- If a change affects how Blueprint is consumed by downstream repos or extended in this repo, update the relevant Blueprint skill in the same change: `using-blueprint` for consumer/install guidance and `extending-blueprint` for repo-internal contributor guidance.
- If a change affects Blueprint's consumer contract, generated registration/output shape, or sample-visible workflow, keep `src\Blueprint.SourceGenerator.Sample` up to date in the same change instead of leaving the reference app behind.

## Repo-local scratch workspace

- If an AI session genuinely needs repo-local temporary or scratch files, create them under `.scratch\` at the repository root, not beside source files and not at the repo root.
- `.scratch\` is gitignored and is only for disposable work files; delete scratch files when the task is done unless the user explicitly asks to keep them.
- Do not use `.scratch\` for durable review artifacts or planning state. Visual review HTML still belongs in the launcher-provided allow-listed review artifact directory, and session-local planning still belongs in the session workspace `plan.md`.

- Start with these docs for non-trivial work:
  - `docs/guiding-principles.md`
  - `docs/architecture.md`
  - `docs/compile-time-validation.md`
  - `docs/observability-and-dev-experience.md`
  - `docs/ai-agent-playbook.md`
  - `docs/implementation-checklists.md`

## Migration review handoff

- For migration-plan work, finish each completed slice with a self-review and then a `visual-explainer` HTML review document before commit or phase handoff.
- That review document should highlight the architectural delta, interesting code snippets, representative generated outputs or artifacts, validation evidence, review findings, open concerns, and concrete questions for the human reviewer.
- Write visual review handoffs and similar human-review HTML artifacts into the launcher-provided allow-listed review artifact directory (currently `$HOME\.agent\diagrams`) unless the user explicitly asks for a different location.
- Treat human feedback from that visual review as input for another AI review/fix round before committing.
- Migration orchestration sessions must not end at slice selection, plan creation, or todo creation alone. Once the next ready slice is identified, continue in the same session into failing proof and the first implementation step, and then keep working through up to 5 related slices per invocation: verify, create the visual review handoff, commit, refresh `migration\progress.json`, and repeat until an explicit blocker or human review gate stops the work.
- Keep `migration\progress.json` aligned with the durable rationale and acceptance criteria in `migration\plan.md` and the active workstream plan whenever the current ready slice, last completed slice, or open review gate changes. `migration\progress.json` is the only live tracker for that state.
- If the plans do not explicitly name the next slice, do not stop just to ask for permission. Pick the narrowest dependency-safe follow-on autonomously, persist it into `migration\progress.json`, record the rationale in the durable migration plans, and continue unless a real blocker or explicit review gate exists.

## TDD and verification expectations

- Everything in this repository follows TDD for implementation work: write the failing proof first, watch it fail for the right reason, then make the minimum production change.
- Push toward these skills when relevant. All three are now vendored organisation-wide from
  Symprex/ai-engineering under `.claude/skills/`, and two were renamed in the move:
  - `test-driven-development` before feature, bugfix, refactor, or behavior-change edits
  - `diagnosing-bugs` (was `systematic-debugging`) before fixing any unexpected test/build/runtime failure
  - `verifying-work` (was `verification-before-completion`) before claiming success, moving on, or preparing to commit
- Treat sample-app alignment as part of verification work, not as optional cleanup: when a change affects consumer-visible contracts, generated registration/output, or sample-visible workflow, confirm the sample app still reflects the current contract and update it before claiming success or commit readiness.
- For new planning helpers, registries, and orchestration seams, aim test coverage at happy paths, failure/diagnostic paths, and determinism edge cases.
- For pipeline or module feature work, the minimum proof set is stricter than a line-presence assertion:
  - a full generator snapshot that captures the complete pipeline shape
  - compile-time source/diagnostic tests for invalid declarative or string-backed contracts when the generator can know they are wrong
  - `Blueprint.SourceGenerator.Tests.Integration` coverage that executes the generated pipeline for both valid and invalid paths and proves short-circuiting or handler execution
- Simple generated-source substring assertions may supplement that matrix, but they do not replace snapshots, diagnostics, or runtime execution proofs.

## High-level architecture

- `Blueprint.Runtime.Model` is the contract layer. It defines CQRS operation interfaces, descriptors, links, and the `BlueprintApp` registry.

- `Blueprint.SourceGenerator` is the compile-time layer. It emits API resource helper partials, operation descriptors, app registrations, executor pipelines, and generated executors. Detailed flow lives in `docs/architecture.md`.

- `Blueprint.Runtime` is the execution and ASP.NET Core integration layer. It consumes generated metadata and generated pipelines rather than rediscovering the API surface at runtime.

- `Blueprint.SourceGenerator.Sample` and `Blueprint.SourceGenerator.Sample.Contract` are the reference consumers. They reference `Blueprint.SourceGenerator` as an analyzer (`OutputItemType="Analyzer"` and `ReferenceOutputAssembly="false"`), so they are the fastest way to see how generated code is consumed in a real app.

- `src\Blueprint.SourceGenerator\Emit` (namespace `Blueprint.SourceGenerator.Emit`) is the vendored code-emission library used by generator code. The builder surface that companion generator packages use (`ICodeWriter`, `ClassBuilder` and the other builders and their extension methods) is `public` and covered by `CompanionModulePublicSurfaceTests`, so do not make it `internal`; only the implementation helpers (`SourceWriter` and the former `Internals` helper classes) are `internal`. Prefer its builders over ad-hoc string concatenation when changing generator output.

## Key conventions

- Package versions live in the root `Directory.Packages.props`. A `PackageReference` never carries `Version=`; an exception is a `VersionOverride` with a comment saying why.

- Blueprint apps are `partial` classes marked with `[BlueprintAppScan]`. When operations live in another assembly, the app uses `[BlueprintAppScan(FromAssemblyOf = typeof(...))]` to bring them into the generated registration set.

- Operations are declared in the contract/model layer and implement `ICommand` or `IQuery`, both of which extend `IOperation`. The repo expects operations to expose `static ApiOperationDescriptor Configure()`, usually through generated partial code rather than manual implementations.

- Generator changes often span more than one emitter. If you change operation discovery or generated registration shape, check the descriptor generator, app registration generator, and pipeline/executor generator together so runtime registration and execution stay aligned.
- Concrete generator modules must end with the `Module` suffix and live in dedicated subfolders under `src\Blueprint.SourceGenerator\Modules` (for example `Modules\LinkGeneration\LinkGenerationModule.cs`).
- Module-specific helper files should live beside the owning module inside that same folder rather than back at the `Modules` root.
- Contributor capability methods should be named for the seam they populate (`ContributeToDescriptor`, `ContributeToPipeline`, and similar `ContributeTo<Thing>` names), not a generic `Contribute`.
- For pipeline planning, stage participation should be inferred by helper APIs such as render-step and variable registration; do not introduce or reintroduce explicit `AddContribution(...)` bookkeeping in module call sites.
- Planning context classes may expose a small read-only metadata surface when it keeps module code clearer, but they must not expose mutable plan/execution state or record-style grab-bags that bypass the approved helper surface.

- Generator tests are not just string snapshots. `src\Blueprint.SourceGenerator.Tests\TestHelpers.cs` compiles in-memory source, runs the incremental generator twice, and asserts the second run is fully cached. A change can fail tests by breaking incremental cacheability even when the generated text still looks correct.

- Snapshot baselines live under `src\Blueprint.SourceGenerator.Tests\Generators\*\Snapshots\*.verified.txt`. When intentional generator output changes occur, review the corresponding `.received.*` file and then promote it to `.verified.*`; do not update snapshots without reviewing the generated diff.

- Follow a TDD mindset for all changes. Start by identifying the relevant existing test, snapshot, or validation path; add or update that safety net first when behaviour changes; then implement and finish by rerunning the targeted tests before broader validation.
- XML documentation for non-test C# code must explain rationale, invariants, and expected usage rather than just restating signatures. Build enforcement applies across non-test projects and reusable test infrastructure such as `TestHelpers`, fixture generators, and `TestBase`, while actual `*Test.cs` and `*Tests.cs` files stay exempt.
- For pipeline contributor slices, build the test matrix up front and keep it explicit:
  - snapshot test for the full generated pipeline
  - compile-time invalid-configuration test when symbol-backed validation is possible
  - runtime integration test that executes the generated pipeline for success and failure
- If one of those layers truly does not apply, record why in the session plan and the relevant migration plan before coding.
- When code needs comments, use them to explain the invariant, constraint, fallback boundary, or trade-off that is not obvious from the code alone. Do not add comments that simply restate what the next line already says.
- Prefer `static` lambdas in LINQ and similar delegate-heavy code whenever the lambda does not need to capture local state.
- Keep module-specific tests in module-specific test files. Do not keep growing shared catch-all test files with cases that only exercise one module.

- A new setting goes on its package's registration entry point, as an options callback: `services.AddBlueprintMarten(marten => marten.TreatUniqueViolationAsConcurrencyConflict(...))`, or a `ConfigureX(Action<XOptions>)` on `AddBlueprintApi`'s builder. Do not add a loose `services.X(...)` extension beside it; if the entry point takes no options yet, add the `Action<...Options>` overload. Write the consumer's registration snippet before the API and check it reads like the package's others. Pass separate values as separate arguments, never one string the code must split or join (such as `"schema.constraint"`).

- Prefer compile-time validation over runtime repair. `LinkGenerationModule` and the BP/BPLG diagnostics are the pattern to follow. When a string literal or declarative contract can be proven at build time, surface it as a diagnostic.

- This repo uses Husky.NET to run `dotnet format Blueprint.sln --no-restore --include ${staged}` on staged `.cs` files during `pre-commit` once hooks are installed, then re-stages the formatted files before the commit continues.

- Repo-wide style comes from `src\.editorconfig` and `src\Stylecop.json`: C# uses 4 spaces, `using` directives stay outside namespaces, private fields use an underscore prefix, `this.` qualification is preferred, async methods must end with `Async`, nullable is enabled, and preview C# features are allowed.

- Keep a keen eye on observability and inspection surfaces. Generated pipelines already emit activity and structured logging hooks; future runtime work should continue moving toward full OpenTelemetry and OTLP-friendly observability, plus developer- and AI-friendly diagnostics or tooling for large API surfaces.

- If you change link, URL, or marker-attribute generation, update both the module layer (`IBlueprintSourceGeneratorModule` / `LinkGenerationModule`) and the descriptor generator so analysis-time metadata and emitted descriptor code stay in sync.

- To inspect generated files in the sample consumers, reuse the commented `EmitCompilerGeneratedFiles` and `CompilerGeneratedFilesOutputPath` settings already present in the sample `.csproj` files instead of inventing a separate workflow.

- Use conventional commit messages for repository commits (for example `docs: ...`, `feat: ...`, `fix: ...`, `chore: ...`).
