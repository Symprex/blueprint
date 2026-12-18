# Performance and scale

- Status: In progress
- Priority: P0
- Classification: Cross-cutting engineering system
- Depends on: no hard dependency for the first scale-harness milestone; then evolves alongside `../foundation-module-system/plan.md`, `../operation-discovery-and-descriptors/plan.md`, and `../pipeline-composition-and-execution/plan.md`

## Why this module exists

The source-generated rewrite only succeeds if it scales at the size of a large consuming estate.

That means more than "the generators work on a small sample". It means:

- compile-time analysis stays incremental as operation and project counts grow
- IDE and build feedback stay localized when a single operation changes
- startup, endpoint mapping, and executor dispatch stay bounded at runtime
- regressions are caught by deterministic harnesses instead of anecdotal complaints after a large migration has already landed

Without an explicit scale plan, we risk building a compile-time-first architecture that is correct but too expensive to edit, build, and run in real Symprex solutions.

## Evidence

- `src\Blueprint.SourceGenerator.Tests\TestHelpers.cs` already treats cacheability as a first-class invariant: `Compile<T>()` compiles generated output, reruns the incremental generator, and asserts cached second-run outputs.
- `src\Blueprint.SourceGenerator.Tests\Generators\Pipelines\OperationExecutorPipelineGeneratorIntegrationTests.cs` currently disables cacheability assertions for the pipeline integration helper, showing that the existing harness is useful but not yet the full answer for larger or more complex scenarios.
- `src\Blueprint.Runtime.Model\BlueprintApp.cs` currently performs duplicate URL checks by scanning previously-registered descriptors and URLs during registration.
- `src\Blueprint.Runtime\Http\ApplicationBuilderExtensions.cs` maps endpoints by iterating the full registered operation and URL set at startup.

Those are all reasonable current shapes for a small rewrite, but they are also the kinds of places that need explicit measurement before we claim large-consumer-scale readiness.

## Migration goal

Create a performance and scale harness that protects:

1. incremental-generator cacheability and invalidation locality
2. build, IDE, and analyzer responsiveness for multi-project Blueprint solutions
3. runtime startup, dispatch, and result-path allocation behavior
4. regression visibility through machine-readable artifacts and stable benchmark scenarios

The goal is not to overfit to one machine or one CI runner. The goal is to make regressions visible, explainable, and reviewable.

## Scale tiers to target

Use explicit scale tiers so discussions about performance stop being vague.

### Tier 1 - Reference-app scale

- roughly 10-20 operations
- a few resource types and route groups
- human-readable and documentation-friendly

This tier is covered primarily by the reference app plan and ordinary integration tests.

### Tier 2 - Medium CI scale

- roughly 100-250 operations
- several projects to mimic a real contract/host split plus companion packages
- representative edits such as adding one operation, changing one handler, or changing one route template

This tier should be exercised in normal CI through deterministic tests and selected benchmark/smoke runs.

### Tier 3 - Large-consumer stress scale

- roughly 500+ operations across many projects
- grouped handlers, auth metadata, links, validation, and result metadata all present
- cold build, warm build, no-op rebuild, and single-edit rebuild scenarios

This tier should be exercised through scheduled or explicitly-invoked benchmark/stress workflows rather than every pull request.

#### Tier 3 readiness measurement plan

Before Phase 1 or any large-consumer-scale migration claims readiness, publish a reviewable Tier 3 package that includes:

- at least one synthetic multi-project scenario at roughly 500 operations and one larger stretch scenario
- cold-build, no-op-build, single-operation-edit, shared-contract-edit, and design-time-build telemetry captures
- runtime benchmark summaries for registration, lookup, executor dispatch, and HTTP endpoint mapping
- stress evidence for concurrent dispatch plus repeated startup/endpoint mapping on the same host surfaces
- the reviewed `build-telemetry` and `scale-invalidation` envelopes for the representative edit scenarios
- a short human-readable review summary that links back to the machine-readable artifacts and the prior approved baseline

The Tier 3 review should compare the fresh package against the latest approved scheduled/manual package and call out:

- widened invalidation scope
- materially slower cold, no-op, or single-edit captures
- materially higher generated-output volume or tracked-stage churn
- runtime regressions in registration, dispatch, or endpoint mapping
- any scenario that still lacks the auth, validation, link, or result-metadata surfaces expected at large-consumer scale

Do not turn Tier 3 into a vague aspiration. Treat it as a published readiness review with named scenarios, captured artifacts, and an explicit comparison point.

## Harnesses to build

### 1. Deterministic compile-time scale tests

Add test fixtures that generate synthetic Blueprint apps and operation sets at controlled sizes.

The compile-time harness should assert:

- generation succeeds and diagnostics match expectations
- second runs are fully cached when the inputs are unchanged
- combined multi-generator runs stay localized when descriptor, app, and pipeline generators all participate in the same compilation
- one-operation edits only invalidate the expected descriptors, registrations, and pipelines
- shared-contract edits invalidate the expected downstream surfaces and no more
- generated file count and generated code volume grow in a predictable, approximately linear way rather than exploding combinatorially
- tracked stages such as `InitialExtraction`, `Configuration`, `CombineWithCompilation`, and `FindHandlers` remain explainable under scale
- analyzer diagnostics and analyzer-execution cost remain bounded once migration analyzers and other compile-time checks exist

This is the most important IDE/compiler protection because it tests locality, not just elapsed time.

### 2. Build, IDE, and analyzer telemetry harness

The repository needs a large-solution harness that can answer:

- how much work does a cold build do?
- what changes on a no-op rebuild?
- what changes when one operation or one shared contract changes?
- which generator/analyzer stages dominate the build?
- what changes between a normal build and a design-time build?
- how much memory does the compiler/generator/analyzer process consume at higher tiers?

Planned outputs:

- binary logs (`.binlog`)
- machine-readable summaries of generator/analyzer timings
- design-time-build summaries
- generated-file counts and aggregate generated LOC
- invalidation summaries by operation/project
- peak working-set or equivalent memory telemetry for larger scenarios

The preferred proxy for IDE health is not "time one Visual Studio click". It is localized invalidation plus design-time/build-time telemetry from the same underlying compile graph.

### 3. Runtime benchmark harness

Add dedicated runtime benchmarks for the paths that should stay cheap:

- endpoint mapping/startup for Blueprint HTTP hosts
- generated executor dispatch
- shared executor shell overhead
- happy-path semantic result normalization/execution
- validation and authorisation once those modules land
- representative error and exception translation paths

The primary measurements are:

- allocations on the happy path
- steady-state latency/throughput
- startup/registration cost as operation count grows

### 4. Stress and soak tests

Add non-microbenchmark stress tests for:

- concurrent executor dispatch
- repeated host startup and endpoint mapping
- large manifest/OpenAPI generation once those modules exist
- high-volume parameter-binding and link-generation scenarios where string/template handling could become unexpectedly expensive

These do not replace BenchmarkDotNet-style measurements; they complement them by proving the runtime remains stable under sustained or concurrent use.

### 5. Shared synthetic fixture generation

Do not hand-author hundreds of stress operations.

Plan for a deterministic fixture generator that can emit:

- contract-only operation/resource sets
- multi-project app layouts
- controlled mixes of auth, validation, links, and result shapes
- targeted mutation scenarios for invalidation testing

That generator should feed both the compile-time and runtime harnesses so they measure the same architectural shapes.

Treat this fixture generator as an explicit first-milestone deliverable, not a later convenience.

Minimum expectations:

- deterministic inputs for operation count, feature mix, and project topology
- a repeatable mutation model for "single operation changed", "shared contract changed", and similar invalidation scenarios
- outputs that can feed both compile-time tests and runtime benchmark surfaces without hand-maintained large samples

## First milestone definition

The first performance milestone should be concrete enough that future implementation work can start without reopening planning.

Minimum deliverables:

- a deterministic synthetic fixture generator
- medium-scale compile-time cacheability and invalidation-locality tests
- a documented way to capture design-time-build and normal-build telemetry
- a first benchmark or measurement surface for the known runtime registration hotspots

Do not block the first milestone on a complete benchmark suite, CI history, or every future runtime path being measurable on day one.

## Known hotspots to redesign before Tier 3

Not every scale issue should wait for a benchmark to tell us it exists.

The current runtime model already has a few obvious algorithmic hotspots that should be redesigned before we treat Tier 3 as credible:

- `src\Blueprint.Runtime.Model\BlueprintApp.cs` does duplicate-URL checks by scanning previously-registered descriptors and URLs during `Register(...)`
- `src\Blueprint.Runtime.Model\BlueprintApp.cs` uses linear descriptor searches in `TryFindOperation(...)`

The performance plan should therefore treat these as both benchmark targets and expected design cleanups, not just as measurements to observe passively.

## Reference app versus scale fixtures

Do not overload the human-facing example with scale-fixture responsibilities.

The reference app should stay curated and readable. Large-scale performance harnesses should be driven by synthetic fixtures that deliberately stress project and operation counts.

The two surfaces should share patterns and contracts, but not the same size target.

## CI and execution model

Split the performance story into two lanes.

### Pull-request lane

Must stay deterministic and review-friendly:

- ordinary unit, snapshot, and integration tests
- medium-scale cacheability and invalidation-locality tests
- compile-time smoke checks for synthetic scale fixtures
- selected runtime smoke or allocation checks where the signal is stable

Hard gates belong here when they are deterministic:

- cacheability failures
- unexpectedly broad invalidation
- output-shape explosions
- clearly-regressed allocation contracts on known zero-allocation paths

### Scheduled or manually-invoked lane

Use this lane for noisier but valuable measurements:

- larger synthetic solutions
- cold/warm/no-op build timing runs
- runtime latency and throughput benchmarks
- startup and endpoint-mapping measurements
- benchmark artifact publishing and historical comparisons

Do not gate everyday pull requests on fragile wall-clock budgets from shared runners.

## Artifact model

Every scale or benchmark run should prefer machine-readable outputs over prose-only summaries.

Planned artifacts:

- `.binlog` build traces
- benchmark JSON/CSV/markdown summaries
- generated manifest or fixture metadata describing operation/project counts
- invalidation reports showing which outputs changed between runs
- short human-readable summaries that link back to the machine-readable artifacts

These artifacts should be suitable for both CI review and AI-agent consumption.

## Observability and debuggability

This module should make performance regressions explainable, not just detectable.

Prefer outputs that can answer:

- which stage got slower?
- which edit invalidated too much?
- how many operations/resources/projects were in the scenario?
- was the regression compile-time, startup-time, or request-time?
- did the reference app stay fast while the synthetic fixture regressed, or vice versa?

If a new module materially changes compile-time or runtime cost, it should also update the relevant scale harness and artifact contract.

## Explicit decisions

- Treat compile-time, IDE/build, and runtime scale as architectural requirements, not polish.
- Use deterministic scale invariants in ordinary CI and keep noisy wall-clock comparisons in scheduled/manual lanes.
- Make cacheability and invalidation locality first-class regression gates.
- Prefer synthetic generated fixtures for large-scale stress work over bloating the human-facing reference app.
- Expect every major module to declare how it participates in the scale harness once implemented.
- Treat known O(n²) or obviously linear-scan registry hot paths as redesign candidates before claiming large-consumer-scale readiness.

## Current migration status

- The first runtime-hotspot measurement slice is now active in `src\Blueprint.SourceGenerator.Benchmarks\BlueprintApp\BlueprintAppBenchmarks.cs`.
- `ShortRun` BenchmarkDotNet artifacts now exist for `BlueprintApp.Register(...)` and `BlueprintApp.TryFindOperation(...)` under `BenchmarkDotNet.Artifacts\results\Blueprint.SourceGenerator.Benchmarks.RuntimeModel.BlueprintApp*report.*`.
- The current `ShortRun` registration baseline shows `RegisterAllOperations` at about `2.9 us` / `5.27 KB` for 10 operations, about `203.6 us` / `226.95 KB` for 100 operations, and about `1.08 ms` / `1296.4 KB` for 250 operations.
- The current `ShortRun` lookup baseline shows registered/missing `TryFindOperation(...)` calls at about `136-141 ns` for 10 operations, about `829-963 ns` for 100 operations, and about `1.76-2.02 us` for 250 operations, each with about `128 B` allocated.
- This slice is intentionally measurement-only. It captures the current `BlueprintApp` cost curve before any runtime optimization work changes the hot paths.
- The first deterministic compile-time fixture slice is now active in `src\Blueprint.SourceGenerator.Benchmarks\Scale\SyntheticBlueprintFixtureGenerator.cs`, which remains shared with `Blueprint.SourceGenerator.Tests` as the common synthetic scenario seam.
- `src\Blueprint.SourceGenerator.Tests\Scale\SyntheticBlueprintFixtureGeneratorTests.cs` now proves repeated-output stability, expected app/operation file emission, and descriptor-generator compatibility through the existing `TestHelpers.Compile<OperationDescriptorSourceGenerator>(fixture.CombinedSource)` path, and `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --no-restore` passes after the helper lands.
- Next follow-on for the first milestone: add a multi-source compile harness and Tier 2 cacheability/invalidation-locality tests that apply single-operation and shared-contract mutations to the synthetic fixture surface, then revisit the measured `BlueprintApp` hot paths with that broader harness in place.
- Completed first Tier 2 multi-source harness slice: `SyntheticBlueprintFixtureGenerator` now emits partial query operations with inline handlers so the same synthetic fixture can drive descriptor, app-registration, and pipeline generation together; `TestHelpers` now exposes a tracked multi-generator harness for multi-source compile runs plus same-driver edit comparisons; and `SyntheticBlueprintFixtureScaleHarnessTests.cs` now proves a 100-operation fixture compiles cleanly through `OperationDescriptorSourceGenerator`, `AppDataModelSourceGenerator`, and `OperationExecutorPipelineSourceGenerator`.
- Completed first locality proof for that harness slice: mutating one synthetic operation's handler signature now leaves descriptor and app-registration outputs unchanged while changing only `SyntheticOperation050ExecutorPipeline.g.cs`, giving the workstream its first deterministic single-operation invalidation-locality assertion on the shared synthetic fixture surface.
- Completed shared-contract invalidation-locality follow-on: the synthetic fixture now emits a shared inherited `SyntheticOperationBase` validation contract with a deterministic source-file mutation seam, and `SyntheticBlueprintFixtureScaleHarnessTests.cs` now proves that adding `[MaxLength(5)]` to that shared inherited contract keeps descriptor and app-registration outputs stable while changing every generated executor pipeline file for the 100-operation fixture.
- Completed first `BlueprintApp` runtime-hotspot redesign: `BlueprintApp.Register(...)` now uses an indexed URL map for duplicate URL detection, `TryFindOperation(...)` now reuses the existing exact-type dictionary, the existing `BlueprintAppTests` behavior suite still passes, and the benchmark harness now reports registration at about `1.180 us` / `3 KB` for 10 operations, about `10.747 us` / `28 KB` for 100 operations, and about `29.750 us` / `63.39 KB` for 250 operations, while lookup stays around `5.6-7.5 ns` with zero allocations.
- Completed first Blueprint HTTP startup/endpoint-mapping measurement follow-on: `src\Blueprint.SourceGenerator.Benchmarks\BlueprintHttp\BlueprintEndpointMappingBenchmarks.cs` now benchmarks the current `MapBlueprintApi(...)` host surface directly, using the shared descriptor scenario factory plus a benchmark-only route-builder/app harness, and the fresh `ShortRun` artifact reports about `36.92 us` / `42.62 KB` for 10 operations, about `300.91 us` / `415.4 KB` for 100 operations, and about `739.42 us` / `1021.98 KB` for 250 operations.
- Completed first generated executor dispatch measurement follow-on and review closeout: `BlueprintAppExecutor` now exposes a shared `ExecuteAsync(ApiOperationContext)` dispatch shell in `src\Blueprint.Runtime\Exec\BlueprintAppDataModel.cs`, `src\Blueprint.SourceGenerator.Benchmarks\ExecutorDispatch\ExecutorDispatchBenchmarks.cs` now measures registered-pipeline lookup plus direct-pipeline versus executor-shell execution across the shared 10/100/250 synthetic descriptor counts, and the fresh `ShortRun` artifact (`BenchmarkDotNet.Artifacts\results\Blueprint.SourceGenerator.Benchmarks.RuntimeExec.ExecutorDispatchBenchmarks-report.*`) reports lookup at about `15.5 ns`, `15.9 ns`, and `24.1 ns`; direct pipeline execution at about `69.1 ns`, `55.6 ns`, and `91.4 ns` with `184 B` allocated; and full executor-shell dispatch at about `93.1 ns`, `97.5 ns`, and `137.8 ns` with the same `184 B` allocation profile.
- Human review approved that dispatch measurement slice. The next approved Phase 0 follow-on now shifts to `migration\generated-manifests-and-inspection-surfaces\plan.md` so the repository defines one manifest envelope, naming/layout contract, and contributor ownership seam before more workstreams emit their own artifacts.
- With the hosted schema endpoint now complete in the manifest workstream, the next approved cross-workstream follow-on returns here: emit a first machine-readable invalidation report for the Tier 2 synthetic fixture harness so performance artifacts start using the shared manifest conventions for scenario metadata and changed-output summaries.
- Completed first machine-readable invalidation-report artifact alignment slice: `SyntheticFixtureInvalidationReport` now emits a deterministic `scale-invalidation` envelope with a contributor-owned `synthetic-scale-harness` section for the single-operation and shared-contract Tier 2 mutation scenarios, and `SyntheticFixtureInvalidationReportTests` pin both scenario snapshots so locality evidence is reviewable as data instead of only imperative assertions.
- Completed first build/design-time telemetry contract slice: `SyntheticBuildTelemetryReport` now emits a deterministic `build-telemetry` envelope with a contributor-owned `synthetic-build-harness` section for cold-build and single-edit synthetic captures, and `SyntheticBuildTelemetryReportTests` snapshot the generated-output counts, tracked stage counts, mutation metadata, and capture metadata that later `.binlog` or design-time-build runners should publish into.
- Completed first real synthetic MSBuild telemetry capture runner: `migration\performance-and-scale\Capture-SyntheticBuildTelemetry.ps1` now materializes a temporary synthetic app, emits cold-build, no-op-build, and single-edit-build `.binlog` plus `timing-summary.json` outputs, copies emitted generated sources for review, and writes the reviewed `build-telemetry` envelope for each capture; `SyntheticBuildTelemetryRunnerTests.cs` now proves those artifacts end-to-end, including the deterministic single-operation mutation path. The generated project explicitly removes `artifacts\generated\**\*.cs` from `Compile` so repeat captures do not recompile stale generator output and distort the no-op path.
- Completed first design-time telemetry follow-on: the same repo-native runner now adds a `design-time-build` capture via `dotnet msbuild` with `DesignTimeBuild=true`, `SkipCompilerExecution=true`, and `ProvideCommandLineArgs=true`, and `SyntheticBuildTelemetryRunnerTests.cs` now proves the design-time artifact directory exists and marks `capture.isDesignTimeBuild = true` in the reviewed `build-telemetry` envelope. The current design-time summary intentionally records zero generated outputs because compiler execution is skipped, but it still gives Phase 0 a deterministic binlog plus manifest seam for comparing IDE-style builds against the normal cold/no-op graph.
- Completed first concurrent executor-dispatch stress harness: `src\Blueprint.SourceGenerator.Tests.Integration\Generators\Pipelines\ConcurrentExecutorDispatchIntegrationTests.cs` now adds a start-gated `ConcurrentExecutorDispatchStressHarness` that fans 64 operations through the generated `IntegrationTestBlueprintAppExecutor.ExecuteAsync(...)` shell, reports requested/completed/faulted counts plus returned payloads, and proves the handler count stays stable under repeated concurrent dispatch without inventing a separate performance-only runtime path.
- Completed first repeated host startup and endpoint-mapping stress harness: `src\Blueprint.SourceGenerator.Tests\Artifacts\ManifestInspectionEndpointStressTests.cs` now adds a reusable `RepeatedEndpointMappingStressHarness` that rebuilds 40 development endpoint route builders, maps `MapBlueprintApi(...)`, and proves stable 5-endpoint counts plus 40/40 hosted manifest JSON route hits on the same host surface that `BlueprintEndpointMappingBenchmarks` measures.
- Completed first PR-lane versus scheduled/manual benchmark split: `BenchmarkLaneGuidanceTests.cs` now proves the workstream's two-lane model is surfaced in `docs\implementation-checklists.md`, `docs\observability-and-dev-experience.md`, and `.agents\skills\extending-blueprint\SKILL.md`, so deterministic stress proofs stay in the pull-request lane while noisier wall-clock or higher-volume comparisons move to scheduled/manual guidance.
- Completed first high-volume link-generation stress harness: `SyntheticBlueprintFixtureScaleHarnessTests.cs` now drives a 100-operation synthetic fixture that stamps unique root links across every operation, proves generated descriptor output contains those links at scale, and locks in single-edit locality by requiring one root-link mutation to change only `SyntheticOperation050_Descriptor.g.cs`. The same slice also closes the incremental root cause behind stale link-only descriptor output: descriptor/app generators no longer suppress compilation edits behind a model-only combined-provider comparer, and `DescriptorPlan` equality now includes diagnostics plus metadata so link-only descriptor changes invalidate correctly.
- The breaking-changes/tooling workstream has now closed its sample-app migration report review gate with a preserved `SimpleBlueprintApp` dry-run package, so the next approved cross-workstream follow-on returns here.
- The reviewable performance-publication slice is now complete too: the scheduled/manual lane has a preserved package that copies the current BenchmarkDotNet markdown/HTML reports, captures fresh synthetic `build-telemetry` runner outputs for cold/no-op/single-edit/design-time builds, and links representative `scale-invalidation` plus `build-telemetry` snapshot evidence into one human-review bundle without introducing a new machine-readable contract.
- The explicit Tier 3 readiness measurement-plan slice is now complete too: this plan now states the required large-consumer-scale scenarios, scheduled/manual artifacts, comparison points, and review expectations so Phase 1 does not treat Tier 3 as a vague aspiration.
- Completed first runtime benchmark-harness unification slice: `SyntheticBlueprintFixtureGenerator` now lives in `src\Blueprint.SourceGenerator.Benchmarks\Scale\SyntheticBlueprintFixtureGenerator.cs` so both `Blueprint.SourceGenerator.Tests` and `Blueprint.SourceGenerator.Benchmarks` consume the same synthetic scenario definition, and `BlueprintAppBenchmarkScenarioFactory` now derives benchmark descriptor identities from the shared synthetic operation files instead of a benchmark-only naming scheme. `RuntimeBenchmarkScenarioFactoryTests.cs` locks that contract by requiring runtime benchmark descriptor names to match the synthetic fixture's operation identities.
- Completed first concurrent executor-dispatch shared-fixture follow-on: `ConcurrentExecutorDispatchStressHarness` now accepts an optional result-projection seam so the existing generated integration proof keeps its strict `OkResult` assertions while a second proof can drive `BenchmarkBlueprintAppExecutor` plus `BlueprintAppBenchmarkScenarioFactory` through the same repeated 64-dispatch stress path. That benchmark-backed stress proof now reuses the same shared synthetic descriptor identities as `ExecutorDispatchBenchmarks` instead of a separate runtime-only scenario.
- Completed shared synthetic-fixture endpoint-mapping follow-on: `src\Blueprint.SourceGenerator.Tests\Artifacts\ManifestInspectionEndpointStressTests.cs` now seeds a test-local `SharedSyntheticManifestInspectionBlueprintApp` from `BlueprintAppBenchmarkScenarioFactory.CreateDescriptors(10)`, so the repeated 40-iteration startup stress proof and `BlueprintEndpointMappingBenchmarks` share synthetic descriptor identities while the hosted manifest resources still resolve from the test assembly that owns them.
- Completed hosted-manifest route widening follow-on: `ManifestInspectionEndpointStressTests.cs` now requires the repeated shared-synthetic endpoint-mapping stress harness to record 40/40 hits for the hosted manifest JSON, markdown, schema, and diagnostics routes on one 40-iteration run, closing the remaining manifest-side startup stress gap without changing route names, manifest-resource ownership, or the diagnostics page contract. The focused proof `dotnet test .\src\Blueprint.SourceGenerator.Tests\Blueprint.SourceGenerator.Tests.csproj --filter "FullyQualifiedName~ManifestInspectionEndpointStressTests"` now passes after the harness records per-route hit counts instead of only the JSON route total.
- User-approved autonomous follow-on after that hosted-manifest-route stress widening slice: shift from new Workstream 3 feature work into the cross-workstream Phase 0 closeout audit in `migration\plan.md`. The next dependency-safe slice is to verify the Phase 0 exit-gate evidence, package the required review artifacts (manifest schema/example, synthetic fixture example, Tier 2 evidence, and hotspot benchmark baseline), and sync `migration\progress.json` for the formal Phase 0 exit review before any Phase 1 work begins.
- That cross-workstream Phase 0 closeout audit is now complete too: `migration\phase0-review\artifact-index.json` packages this workstream's Tier 2 invalidation/build-telemetry evidence and the reviewable `BlueprintApp` hotspot benchmark baselines together with the serialized `migration\phase0-review\synthetic-fixture-example.json` captured from `SyntheticBlueprintFixtureGenerator` output during the closeout audit, so Workstream 3 no longer blocks Phase 0 technically. The remaining blocker before Phase 1 is the explicit `Phase 0 exit` human review gate in `migration\plan.md`.
- Resume note after the Phase 0 closeout audit: do not reopen the completed Tier 2 multi-source harness slice. Once the explicit `Phase 0 exit` human review gate closes, the next implementation work moves to `migration\operation-discovery-and-descriptors\plan.md`.

## Sequencing

Start this work in Phase 0 and keep it evolving alongside implementation.

The first milestone is not a giant benchmark suite. It is a deterministic compile-time scale harness that proves the generator remains localized as modules are added.

Runtime and large-solution timing coverage should then deepen alongside pipeline, validation, auth, HTTP, and OpenAPI implementation so the benchmark surface grows with the architecture rather than lagging a whole phase behind it.
