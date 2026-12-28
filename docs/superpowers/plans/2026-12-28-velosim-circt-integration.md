# SharpHDL–VeloSim–CIRCT Integration Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make VeloSim the preferred optional compiled simulation backend for SharpHDL's admitted hardware profiles, and add CIRCT as an independent compiler-interchange and simulation reference, without replacing either project's canonical IR.

**Architecture:** SharpHDL remains the design/HLS semantic authority. Lower its existing validated Core graph directly to VeloSim's versioned structural IR, reuse VeloSim's parser and C++/Rust/C# model exporter, and qualify against independent RTL and software oracles. A separate optional Core-to-CIRCT HW/Comb/Seq exporter enables structural interchange and Arcilator comparisons; VeloFormal continues to provide formal verification.

**Tech stack:** Existing SharpHDL .NET/CIL/Core graph, VeloSim .NET 11/C# 15, C++/Rust/C# generated models, VeloFormal, pinned Icarus/Verilator and optional CIRCT tools.

**Spec:** [DESIGN.md](../../DESIGN.md) (2026-12-28 engineering review); [PRODUCT_REQUIREMENTS.md](../../PRODUCT_REQUIREMENTS.md), IR-001–005, SIM-001–008, VER-004–006; [FEATURE_PARITY.md](../../FEATURE_PARITY.md). The additional VeloSim integration scope and acceptance rules below are proposed, not yet approved or implemented.

## Baseline and evidence (2026-12-28)

- SharpHDL main [3dafd21](https://github.com/jeffadickson/SharpHDL/commit/3dafd21f10d2ecbd752b57c3035bc057691c7f20); implementation baseline 207d903, maintenance [b4033fe](https://github.com/jeffadickson/SharpHDL/commit/b4033fe20e54da62a76e7c16758188bc41c0a3c2) not merged in prior review.
- VeloSim inspected [98a25c2](https://github.com/jeffadickson/VeloSim/tree/98a25c2b3e6651a1881efdfac943ba46bbe6e0c2). [Target parity matrix](https://github.com/jeffadickson/VeloSim/blob/98a25c2b3e6651a1881efdfac943ba46bbe6e0c2/docs/target-parity-matrix.md) reports three target languages, four-state operations, checkpoints, SIMD, fault injection and an RV32I benchmark. These are repository-reported results, not independently verified during planning. README contains older scoped milestones; do not treat them as the current feature ceiling. [Slang frontend](https://github.com/jeffadickson/VeloSim/blob/98a25c2b3e6651a1881efdfac943ba46bbe6e0c2/docs/slang_frontend.md) already bypasses UHDM.
- Actual reusable boundaries: SharpHDL `Module.ExportCoreGraph()` -> `CoreGraphExport`; `CoreSimulationCompatibility.cs` uses `HardwareGraphMachine`. VeloSim `RtlDesign.Parse` validates `velosim.rtl.v1`; `RtlExternalSdk.ExportAsync` accepts an IR file, top name, output dir, explicit state mode, target and limits. See [RtlDesign.cs](https://github.com/jeffadickson/VeloSim/blob/98a25c2b3e6651a1881efdfac943ba46bbe6e0c2/src/VeloSim.Core/RtlDesign.cs) and [RtlExternalSdk.cs](https://github.com/jeffadickson/VeloSim/blob/98a25c2b3e6651a1881efdfac943ba46bbe6e0c2/src/VeloSim.Core/RtlExternalSdk.cs).
- RHDL merged CIRCT [0fc3d6f](https://github.com/skryl/rhdl/commit/0fc3d6f8f55bc38dca942dc2d8e0f0afc60c1646); verified-design / execution-plan separation in [draft #266](https://github.com/skryl/rhdl/pull/266) is inspiration only, not a dependency.
- Current performance reports are not an apples-to-apples Arcilator comparison. No tests were run in creating this plan.

## Global constraints / integration specification

- Keep SharpHDL Core and VeloSim RTL IR separate, versioned and validated. Do not put MLIR in the mandatory design path or create a third general IR. Use a small common **stimulus/trace envelope**, not a universal IR.
- Existing user APIs, CIL/HLS scheduler, Verilog emitter and FPGA path stay functional. Existing reference simulator remains the oracle and default until qualification gates are passed and release decision approved.
- First release: flat, acyclic, single positive-edge clock (or combinational-only), unsigned 1–64 bit words; explicit known state after reset; fixed-width constants, input/read, add/sub, bitwise logic, equality, mux, static selections/concat. No silent lossy cast or fallback. Unknown initialization, signed/wide unsupported operations, multiple drivers, clocks and memories outside this admission profile must be rejected with actionable diagnostics. Expand profiles explicitly.
- Every edge: drive inputs and reset, settle, sample prior state, simultaneously commit nonblocking register/memory effects, settle again, then capture outputs. For streams compare accepted transactions, stalls and ordered retirements separately. Four-state mode must compare only against references with matching X/Z policy. Never call coercing unknowns a valid match.
- Use an opt-in tool boundary, initially process-based and pinned by full revision; no mandatory source-reference dependency, no network dependency for already prepared toolchain, no copied VeloSim emitter or runtime. C# first for integration/portability, then C++ and Rust as explicit targets. Respect VeloSim target parity policy and fail closed for unavailable features.
- Keep tool versions, source, artifact, profile, seed, options and canonical design hash in every evidence manifest; separate compile latency, host overhead, simulation throughput, trace overhead and peak RSS; missing tools are blocked/failed required gates, not pass.
- Do not enable GitHub Actions, merge maintenance or change existing issue statuses without explicit execution approval. Use local Windows/Linux qualification and preserve raw logs. Reuse SharpHDL issues #24, #8, #10, #16, #26 and VeloSim #1 rather than creating duplicates. Do not close any epic on a bounded demo.

## Review Focus

1. Register swap under one edge proves read-before-commit; reset during a stall cannot retire a spurious transaction (Tasks 2, 4).
2. Overflow, truncation, shift/select widths and identifiers cannot be silently normalized (Task 2).
3. Unknown startup / X/Z inputs cannot be silently accepted in the known-state profile (Tasks 2, 4, 6).
4. Changed manifest, options, target or tool revision must not reuse stale executable; failed tool must not publish successful completion (Task 3).
5. Test-suite summaries must expose absent tools, first mismatch and optional unsupported workloads (Tasks 1, 5, 6).

## Task sequence and file ownership

Files below marked Create are proposed new files. Tests live in the existing SharpHDL unit/integration projects; any new command should be registered in the existing command registry after confirming the active branch layout. No speculative VeloSim runtime changes are required for Tasks 1–3.

### Task 1 — Pin revisions and reproduce independent baselines (SharpHDL #10, #24; VeloSim #1)

**Files:** Create `docs/verification/velosim-circt-baseline.md`, `tests/fixtures/interop/toolchain.json`.
**Interfaces:** toolchain.json: schema=sharpHDL.interop.toolchain.v1, full source revisions, exact executable paths/versions or fingerprints, OS/architecture, compiler flags; never commit machine-specific credentials. Baseline report consumes independently executed logs.
- [ ] Record exact working revisions and verify maintenance branch difference; keep separate baseline labels until merged.
- [ ] Run `dotnet test tests/SharpHDL.UnitTests/SharpHDL.UnitTests.csproj -c Release` in SharpHDL and `make test JOBS=4` in VeloSim. Explicitly identify skipped/unavailable external tools and compare unchanged-base failures; run relevant mandatory real HDL tests with provisioned executables.
- [ ] Reproduce counter/FIFO using each existing project's own testbench, retain vectors, traces, reports. If either baseline cannot be qualified, report blocked and do not advance acceptance claims.
- [ ] Add baseline manifest and markdown report with exact pass/fail/skip counts, environment and hashes; commit evidence separately. Baseline failure is a defect to fix or a declared blocker, not permission to waive the gate.

### Task 2 — Direct Core graph → VeloSim IR (SharpHDL #24)

**Files:** Create `src/SharpHDL/VeloSim/CoreVeloSimExporter.cs`, `tests/SharpHDL.UnitTests/CoreVeloSimExporterTests.cs`, `tests/fixtures/interop/README.md`.
**Interfaces (proposed):** `CoreVeloSimExporter.Export(CoreGraphExport core, string top) -> VeloSimExportResult`; result has `string RtlJson`, `string SourceMapJson`, `string DesignSha256`; failures use explicit diagnostic code, offending stable node ID and reason; no partial output. Emit exactly velosim.rtl.v1, plus a separate map of Core ID to RTL symbol and width. Source map and JSON must be deterministic.
- [ ] Add failing tests: 8-bit add 255+1 wraps to 0; 8-bit register swap (1,2) -> (2,1); reset -> declared values; colliding names rejected or mapped deterministically without ambiguity; duplicate input/invalid width/unsupported signed/wide/clock/memory/unknown-initialization inputs rejected, and no artifact emitted on rejection.
- [ ] Run `dotnet test tests/SharpHDL.UnitTests -c Release --filter FullyQualifiedName~CoreVeloSimExporterTests`; record expected red result before implementation.
- [ ] Implement exporter using the existing CoreGraphExport port/state fields and VeloSim RtlDesign schema; distinguish bitwise vs logical operations; preserve explicit intermediate truncation; lower simultaneous state changes to nonblocking assignments, use reset gating; no implicit initialization beyond the declared profile. Use a declared symbol mapping rather than names generated from nondeterministic object identity.
- [ ] Run the same unit command and load actual emitted JSON with the pinned VeloSim parser via Task 3 (do not create a second validator that can disagree). Require deterministic bytes across repeated exports; commit exporter and test fixtures.

### Task 3 — Execute exported model with existing VeloSim SDK (SharpHDL #24/#10)

**Files:** Create `src/SharpHDL/VeloSim/VeloSimBackend.cs`, `tests/SharpHDL.IntegrationTests/VeloSimBackendTests.cs`, `tools/SharpHDL.InteropRunner/` (new project, Program.cs and project file).
**Interfaces:** `VeloSimBackend.BuildAsync(VeloSimExportResult export, VeloSimBuildOptions options, CancellationToken cancellationToken) -> Task<VeloSimArtifact>`; options include pinned tool path, source revision, target (csharp/cpp/rust), state mode and limit profile. Artifact contains design/options/artifact SHA256, target and tool version; `RunAsync(VeloSimArtifact artifact, StimulusTrace stimulus, CancellationToken cancellationToken) -> Task<SimulationTrace>`. Versioned trace: design hash, state mode, ordered signal map, indexed input drives/edge or settle markers, sampled output values (hex for known; fixed-width 01XZ string for four-state support), reset and events. Use one JSONL record per stimulus/observation; reject bad widths, ordering or hash.
- [ ] Add failing tests for successful real parser/export/build with counter, malformed IR, missing executable, timeout/cancellation, changed target/hash, duplicate output directory, corrupt artifact; assert no final success manifest on failure and preserve diagnosis.
- [ ] Use `rtl-export` and the existing VeloSim SDK path; target C# first, generate minimal host applying recorded stimuli and returning observations. Run from verified VeloSim checkout as required by SDK; do not invoke shell-concatenated commands. Publish manifest last; use fresh temp output directories and validate every consumed hash. Add cache only after uncached path works; key on schema, canonical design, pinned toolchain, target/state mode/options/host ABI and host source.
- [ ] Run `dotnet test tests/SharpHDL.IntegrationTests -c Release --filter FullyQualifiedName~VeloSimBackendTests` with required tools. A real build and replay of counter, combinational add and swap must match Core and an independent software oracle. Commit integration runner and evidence; missing tools do not pass.

### Task 4 — HLS, memory and multi-target qualification (SharpHDL #24/#26/#8; VeloSim #1)

**Files:** Create `tests/SharpHDL.IntegrationTests/VeloSimHlsConformanceTests.cs`, `docs/verification/velosim-profile-matrix.md`; extend Task 2 exporter/Task 3 runner. Continue Task 2's explicit narrow-profile approach.
**Interfaces:** add named admission profiles S0 (Task 2), S1 (synchronous RAM/FIFO), S2 (elastic and bounded scheduled HLS); report real backend and unsupported operations. No claiming all Core.Rtl or all HLS support.
- [ ] Add failing cases: 8x4 RAM initialized [17,33,65,129], same-address read/write observes old value; reset inhibits write; FIFO full/empty simultaneous request follows design-specific contract; 2-, 4-, 8-, 16-tap FIR; ready/valid stall and reset during in-flight scheduled transaction; one known reference memory-aware kernel from qualified branch if merged/available. Assert bitwise outputs plus accepted transaction order and expected latency/II, not just final digest.
- [ ] Extend mapping only for these explicit semantics. When source branch lacks a fixture, mark not available; do not silently switch main/maintenance branch. Run C# first, then C++ and Rust with identical admission and trace schema. For each backend compare against Core, Icarus and a software queue/FIR/matrix oracle on at least 1,000 directed/seeded edges per eligible fixture. Cover random and adversarial stalls/addresses/reset. Unknown input tests for VeloSim four-state vs Icarus separately; reject them in S0–S2 known-state mode.
- [ ] Run `dotnet test tests/SharpHDL.IntegrationTests -c Release --filter FullyQualifiedName~VeloSimHlsConformanceTests`; retain seed, every mismatch, selected tests and actual engine. Add negative mutation (swap FIFO pointer or corrupt one output); ensure checker detects it. Commit report with supported/rejected cells for each profile and target.
- [ ] After this gate, expose opt-in backend selection and debug symbols through existing command registry. Default stays unchanged until explicit release approval.

### Task 5 — Repeatable performance and assurance campaign (SharpHDL #10/#8/#16; VeloSim #1)

**Files:** Create `tests/SharpHDL.Benchmarks/InteropBenchmark.cs`, `docs/verification/interop-benchmark.md`; use Task 3 trace/manifest.
- [ ] Test comparator detects one altered sample/unknown bit and refuses throughput comparisons when workload, binary-input state policy or observation scope differs; corrupted hash and absent tool must be visible.
- [ ] Compare SharpHDL reference, current compiled .NET mode, VeloSim via generated Verilog + slang, VeloSim direct IR (C#/C++/Rust), Verilator. Add Arcilator only after Task 6, Icarus as four-state functional reference. Counter, FIFO, FIR, FFT, scheduled RAM kernel, SharpRV32 and Z80 where admitted. For CPUs use same program, cycle count, reset, I/O and memory checks; no comparing unrelated cores.
- [ ] For each supported pairing, 5 repetitions after warmup; fixed seed; 2,000,000 cycles or documented workload completion; single-thread scalar baseline then matched multi-lane campaigns separately; report wall time for lowering/compiling/loading/execution, peak RSS, cycles/sec, correctness hash, trace on/off and CPU/tool details. Report median and spread; do not hide compile or interop costs. No unsupported cell scored as zero.
- [ ] Reuse VeloSim checkpoints, fault injection, mutation/fuzz and SIMD on supported generated-model targets rather than reimplement them; use a directed reset/SEU and deterministic mismatch/replay in a controlled fixture. Link VeloFormal formal proof and counterexample replay where supported; do not classify replay as proof. Report finite campaigns separately from formal result.
- [ ] Run `dotnet run --project tests/SharpHDL.Benchmarks/SharpHDL.Benchmarks.csproj -c Release` with the new benchmark mode specified by command registry; rerun on at least Windows and Linux for supported backends; capture raw data. Commit results. Proposed release decision criteria: exact conformance first, then measurable improvement (goal >=2x end-to-end on at least two nontrivial representative workloads relative to current SharpHDL simulator, or documented debugging/qualification value justifying integration). No promised performance number.

### Task 6 — Optional CIRCT export and Arcilator reference (SharpHDL #24/#8/#16)

**Files:** Create `src/SharpHDL/Circt/CoreCirctExporter.cs`, `tests/SharpHDL.IntegrationTests/CirctBackendTests.cs`, `docs/verification/circt-admission.md`.
**Interfaces:** `CoreCirctExporter.Export(CoreGraphExport core, string top) -> CirctExportResult` (MLIR text, Core-ID-to-symbol map, canonical design hash). Pinned tool wrapper verifies output and reports unsupported op/state-mode and actual tool version. Keep dependencies optional; no RHDL Ruby dependency or VeloSim LLVM rewrite.
- [ ] Add failing tests for 8-bit wraparound combinational adder, single-clock 8-bit counter and atomic register swap. Require width/reset mapping, explicit rejection for X/Z-dependent behavior and unsupported clocks/memory; deliberately corrupt MLIR and assert verifier rejects it.
- [ ] Implement bounded HW/Comb/Seq export with explicit reset/initialization, generated identifier mapping, no undocumented semantic conversion. Pin actual CIRCT binaries and flags after confirming installed tool help; record verifier success and retained diagnostic. Invoke Arcilator on admitted binary-input fixtures and use an independent trace host. Do not require optional MLIR toolchain for ordinary SharpHDL builds.
- [ ] Run `dotnet test tests/SharpHDL.IntegrationTests -c Release --filter FullyQualifiedName~CirctBackendTests` with pinned tools; require verified MLIR and exact traces against Core, direct VeloSim, generated-Verilog Icarus/Verilator and software oracle. On unsupported cases record explicit rejection; tool absence is BLOCKED.
- [ ] Add hierarchy then synchronous RAM only when reset/collision semantics are demonstrably equivalent; benchmark Task 5. Evaluate importing MLIR, caching verified bitcode, pass-based provenance separately after measured results. Commit bounded backend and evidence.

### Task 7 — Release decision / consolidation

**Files:** Modify `docs/DESIGN.md`, `docs/FEATURE_PARITY.md`, `docs/PRODUCT_REQUIREMENTS.md` only based on executed evidence; VeloSim target matrix / requirements when any VeloSim changes land.
- [ ] Review each requirement against exact source/tool revisions and execution manifests; update existing issues #24/#10/#8/#16/#26 and VeloSim #1 without duplicates. Qualification must be on intended merged revision before promoting claims.
- [ ] Record support matrix, actual backend selection, diagnostics, known limits and performance. Make direct VeloSim integration the preferred optional simulation path only after approval and all required gates. CIRCT remains optional until correctness and measurable value justify greater scope.
- [ ] Do not merge maintenance, enable CI, add production dependencies or retire existing simulator merely because this plan was written. Commit release decision/evidence, not aspirational completion.

## Rough engineering schedule (one engineer; sequential estimates, subject to baseline/tool availability)

Week 1: Task 1 (1–2 days), Task 2 (3–5 days).
Week 2: Task 3 (3–5 days). **First milestone: Core-to-VeloSim counter and register swap running without generated Verilog.**
Weeks 3–4: Task 4 (5–8 days), Task 5 initial benchmark (3–5 days).
Week 5: Task 6 minimum bounded pilot (4–7 days); expand hierarchy/RAM separately if needed.
Week 6: complete assurance, benchmark comparisons, release review (2–4 days).
Total approximately 4–6 engineering weeks for bounded integration; full HLS/CDC/MLIR import/general RTL parity and hardware board qualification are not part of this estimate.

## Deliberate future decisions

If direct IR adapter cannot preserve semantics or only saves negligible compile time, use existing Verilog/slang path temporarily and fix profile gaps instead of forcing the adapter. Do not invest in VeloSim LLVM native-code generation unless measured workloads show a compiler bottleneck and a separate prototype beats existing C++/Rust/C# generation on equal semantics. GPU, browser WASM, analog co-simulation, full VHDL/SystemVerilog import and physical timing are follow-on projects, not acceptance for this integration.

**Review status:** Proposed 2026-12-28. No code implementation, execution or issue closure occurred in this planning pass.
