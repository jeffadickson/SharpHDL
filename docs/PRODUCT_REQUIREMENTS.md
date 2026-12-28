# SharpHDL product requirements

Status: Baseline proposal for version 0.15 and later. Owner: SharpHDL maintainers.
Last revised: 2026-12-28.

## 1. Vision and principles

SharpHDL is a .NET-native hardware construction, compilation, simulation, verification, and visualization environment. It shall let engineers write statically typed hardware in C#, F#, and VB.NET, compile the supported subset to a canonical hardware intermediate representation, evaluate designs locally or in a browser, and generate portable synthesis-ready RTL and reports. FPGA and scientific/streaming applications are first-class use cases.

Principles: deterministic semantics; reject unsupported constructs instead of silently falling back; one documented meaning per supported operation across backends; measurement before performance claims; explicit cycle, reset, overflow and resource contracts; interoperability before proprietary lock-in; reproducible builds with freely available reference tools; approachable APIs without hiding hardware costs.

## 2. Acceptance conventions

Each requirement has a persistent identifier, priority (P0 critical, P1 high, P2 later), and verification criterion. A feature is **Done** only with tests, documented limits, a reproducible invocation, and an entry in the conformance matrix. **Partial** means an existing implementation does not yet satisfy the full criterion. Proposals below are not claims of existing functionality.

## 3. Language, typing, elaboration

- **LANG-001 P0:** Preserve structural graph API and existing CIL synthesis; both produce a common IR. Verify same circuit semantics on representative counter, FSM, RAM and streaming designs.
- **LANG-002 P0:** Provide a concise attributed hardware-module frontend with declared ports and clocked/combinational methods. Verify C# examples, diagnostic behavior, and generated HDL. Annotations alone do not imply that arbitrary CLR objects synthesize.
- **LANG-003 P0:** Define explicit bit-width, signedness, truncation, extension, comparison, shift and overflow rules; expose type-safe diagnostics. Differential tests include 1, 8, 32, 64, 65, and 257 bits.
- **LANG-004 P1:** Support typed aggregate ports (record/bundle, nested fields), packed and unpacked arrays, and constant-sized vectors with deterministic flattening and reversible metadata. Tests verify round trips and packed layout.
- **LANG-005 P1:** Support hardware-indexed vector access and dynamic slices with specified out-of-range semantics and synthesis-cost reports.
- **LANG-006 P1:** Expand synthesizable CIL types to signed and unsigned 64-bit, enums, arrays and value-type records within explicitly documented ownership/aliasing limits. Reject unsupported object, reference and dynamic cases with source locations.
- **LANG-007 P1:** Add first-class fixed-point, saturating, rounding and error/overflow operators, with exact reference models and full-width arithmetic. Test signed boundaries and ties-to-even.
- **LANG-008 P1:** Provide parameterized, reusable modules with deterministic elaboration, generic types and compile-time configuration.
- **LANG-009 P1:** Emit actionable compiler diagnostics with source method, IL offset, path, offending construct, and supported alternative.
- **LANG-010 P2:** Support reusable interface types with producer/consumer direction reversal and CDC-aware clocks.
- **LANG-011 P2:** Provide a documented compatibility and migration plan for existing public APIs; examples from previous versions must continue to build or receive explicit migration guidance.

## 4. Compiler IR and optimization

- **IR-001 P0:** Define a versioned, serializable typed hardware IR for modules, ports, operations, registers, clock domains, memories, processes, streams and schedule metadata. Validate schema/version on load.
- **IR-002 P0:** Specify combinational evaluation order, clock-edge commit, reset, initialization, X/Z behavior at boundaries, and deterministic scheduling. Check equivalent results from all supported execution backends.
- **IR-003 P0:** Implement IR validation for widths, multiple drivers, combinational cycles, clock-domain mismatches, invalid memory ports and unschedulable constructs, with negative test fixtures.
- **IR-004 P1:** Track provenance from source and CIL through IR operations to generated Verilog and simulator symbols; debugger round trip works on representative examples.
- **IR-005 P1:** Implement pass infrastructure with before/after dumps and golden tests: constant folding, dead-code elimination, bit-width reduction and common subexpression elimination.
- **IR-006 P1:** Generate a stable machine-readable netlist/resource report, including logic, registers, BRAM, DSP and any uncharacterized estimate fields.
- **IR-007 P2:** Provide gate-level lowering and diagrams for supported primitives; do not imply technology-mapped timing accuracy from a generic gate model.

## 5. Pipeline scheduling and science

- **SCHED-001 P0:** Preserve verified ready/valid elastic pipelines and II=1 for supported stateless streaming operations under an always-ready sink.
- **SCHED-002 P0:** Generate stage-by-stage schedule reports with latency, II, register payload count, clock boundaries, backpressure rules and source provenance.
- **SCHED-003 P1:** Implement operation latency models for multiplication, division, RAM, vendor DSP and other multicycle units, with explicit supported target profiles.
- **SCHED-004 P1:** Extend scheduling to bounded control flow, statically analyzable loops and RAM accesses without duplicating side effects. For rejected cases, produce precise reasons.
- **SCHED-005 P1:** Support resource sharing subject to initiation interval and latency constraints; report area-throughput tradeoffs.
- **SCHED-006 P1:** Support explicit target-clock objectives with pre-route estimates and post-route timing feedback, always distinguishing requested and achieved frequencies.
- **SCHED-007 P1:** Provide deterministic numerical reference models and RTL implementations for FIR, IIR (with feedback constraints), CIC, FFT building blocks, CORDIC, matrix/vector kernels and calibrated fixed-point quantization.
- **SCHED-008 P2:** Support scheduling across multiple kernels, FIFOs and dataflow graphs with deadlock, rate-balance and capacity diagnostics.
- **SCHED-009 P2:** Add design-space exploration across pipeline stages, DSP usage, registers, BRAM and throughput; report Pareto candidates based on verified synthesis outputs.
- **SCHED-010 P0:** Lower finite resource schedules through an algorithm-neutral Core IR state-machine representation with guarded register transfers, explicit synchronous RAM latency, state transitions, ready/valid stalls and per-state resource arbitration. Acceptance requires independent Core simulation and generated-RTL replay for 2-, 4-, 8- and 16-tap FIR schedules.
- **SCHED-011 P1:** Prove that schedule-to-Core lowering is algorithm-neutral beyond FIR by implementing at least one independently specified non-FIR memory/control kernel (for example a packet-table update), with a deterministic software oracle, real Core IR execution, generated Verilog replay under seeded stalls/reset and explicit resource-capacity/latency assertions. Require evidence of no duplicate/lost transactions and preserve the boundary between an explicit schedule and *automatic* CIL scheduling. Track under existing issue #6; no new issue required.

## 6. Memories, buses, targets

- **MEM-001 P0:** Preserve synchronous RAM semantics including read/write collision ordering, reset retention, bounds handling, initialization and target-independent simulator behavior.
- **MEM-002 P1:** Implement 1R1W and true dual-port RAM, byte enables, configurable write-first/read-first/no-change semantics, and deterministic same-address collision handling; verify against target-specific primitives.
- **MEM-003 P1:** Provide vendor mappings for Xilinx and Intel families with explicit target/primitive compatibility and mapping tests; no mapping claim without evidence.
- **MEM-004 P1:** Support ROM/file initialization with provenance, checksum and portable build artifacts.
- **MEM-005 P1:** Provide external memory interfaces and reusable buffering/arbitration components; track latency and outstanding requests.
- **BUS-001 P0:** Preserve and test AXI4-Stream protocol including stalled transfers, backpressure, TLAST and exactly-once delivery.
- **BUS-002 P1:** Expand AXI4-Lite/register-bank composition, metadata and autogenerated conformance tests.
- **BUS-003 P1:** Support black-box Verilog/SystemVerilog modules, parameter passing, port widths and mixed-language integration; verify elaboration and testbench interoperability.
- **BUS-004 P2:** Add clock-domain crossing primitives with attributes, synchronizer constraints, asynchronous FIFOs and independent CDC checks.

## 7. Simulation and validation

- **SIM-001 P0:** Establish a backend-independent cycle-accurate reference contract (clock edge, reset, delta-cycle settling, memory read/write ordering and register atomicity).
- **SIM-002 P0:** Supply reproducible benchmark suites with design hashes, warm-up, timing methodology, throughput, correctness checks and environment metadata; compare only equal workloads.
- **SIM-003 P0:** Introduce a compiled .NET simulation backend for a documented IR subset with interpreted fallback *only when explicitly requested* and diagnostic reporting; verify equivalence and measure speedup.
- **SIM-004 P1:** Support deterministic waveform/event tracing and VCD output with selectable scopes and runtime cost measurement.
- **SIM-005 P1:** Support source-level breakpoints, signal-value conditions, watches, stepping, reset/restart and bounded trace buffers.
- **SIM-006 P1:** Define four-state values (0/1/X/Z) for supported simulation boundaries; specify unknown propagation and explicit two-state fast-mode behavior.
- **SIM-007 P1:** Implement snapshots/checkpoints including design compatibility hashes, memory contents and deterministic restore.
- **SIM-008 P1:** Differential-test against generated RTL using Verilator/Icarus and independent software reference models; preserve first failing cycle and minimized input trace.
- **SIM-009 P2:** Add incremental/event-driven execution to avoid recomputation when signals are stable, with correctness and performance counters.
- **SIM-010 P2:** Provide WebAssembly simulation for browser use, and benchmark JS/WASM/native parity.

## 8. Verification and contracts

- **VER-001 P0:** Add assertion/assumption/cover model with explicitly separated simulation and formal meanings, clear reset/clock scope and source metadata.
- **VER-002 P1:** Support design-by-contract syntax for preconditions, postconditions and invariants in the supported hardware subset; distinguish illegal inputs from implementation failures.
- **VER-003 P1:** Emit bindable SVA or equivalent properties and provide a formal invocation path using freely available solvers when applicable.
- **VER-004 P1:** Prove or bounded-check FIFO preservation, reset, no duplicate/lost tokens, memory semantics and CDC adapter invariants for representative fixtures.
- **VER-005 P1:** Support IR-to-RTL equivalence harnesses and produce counterexamples importable by the waveform viewer.
- **VER-006 P2:** Add property-based input generation, mutation/regression testing and coverage accounting.

## 9. Workbench, learning, integration

- **UI-001 P0:** Create a cohesive browser workbench with source/design explorer, runtime controls, signal watch, waveform viewer and compiler diagnostics.
- **UI-002 P1:** Add interactive schematic, hierarchy, and pipeline-stage visualizations with cross-probing to source and waveforms.
- **UI-003 P1:** Provide RAM inspectors and editors, binary/hex export, snapshots and reset controls.
- **UI-004 P1:** Provide an example gallery with counter, FSM, FIR, AXI pipeline, TinyRisc and mixed-language designs, and an executable verification command for each example.
- **UI-005 P1:** Support locally hosted/offline operation; never require cloud access for simulation or design editing.
- **UI-006 P2:** Provide accessible keyboard navigation, responsive layout and reusable UI components for desktop and mobile browsers.
- **DEV-001 P0:** Automated build/tests for supported OS/SDK versions and pinned toolchain matrix, with reproducible generated artifacts.
- **DEV-002 P0:** Record feature maturity as implemented/partial/planned, evidence and explicit limits in a living conformance matrix.
- **DEV-003 P1:** Provide versioned CLI commands for compile, elaborate, simulate, export, check, benchmark and report with stable structured output.
- **DEV-004 P1:** Document tutorials, engineering reference, target limitations, examples, architecture and migration practices.
- **DEV-005 P1:** Implement diagnostics and telemetry as locally inspectable artifacts by default, with opt-in external exporting.
- **DEV-006 P2:** Provide an extension interface for target technologies, peripheral models, code generators and third-party simulator plugins.

## 10. Milestones and acceptance gates

**0.15 — Simulation baseline and compiler foundations**
- Freeze the simulation semantics and benchmark methodology (SIM-001, SIM-002).
- Implement a measured first compiled-simulator subset (SIM-003), not just an API stub.
- Design the versioned IR and conformance matrix (IR-001, IR-002, DEV-002).
- Ship a first integrated browser waveform/control experience (UI-001, scoped subset).
- Gate: interpreter, compiled .NET and independent RTL agree cycle-for-cycle on counters, arithmetic, state machine, single-port RAM and a ready/valid pipeline; report throughput with environment details.

**0.16 — Source-to-signal developer experience**
- Attributed frontend proof of concept, diagnostics and source mapping.
- Browser breakpoints, watches, snapshots and source-linked waveforms.
- Gate: users can inspect and replay a failing example from C# source to waveform.

**0.17 — Target-aware high-level synthesis**
- Multicycle scheduling and explicit resource allocation; larger memory shapes.
- Gate: reference FIR and matrix kernel pass correctness, II/latency and area/timing reports with vendor-tool limitations disclosed.

**0.18 — Verification and interoperable subsystems**
- Contracts, formal harnesses, additional AXI integration and mixed-language tests.
- Gate: sample properties and imported counterexamples run in CI and viewer.

**1.0 readiness (not a version promise)**
- Defined supported language subset; stable IR versioning; reproducible toolchains; examples and published benchmark methodology; cross-backend conformance; documented known failures; users able to build and debug without hidden setup.

## 11. Non-goals and scope discipline

Not arbitrary C#/CLR synthesis; not automatic translation of GC, threads, reflection, IO or dynamically allocated objects; not guaranteed MHz from analytical timing estimates; not a replacement for FPGA implementation tools; not claims of signoff-level analog or transistor behavior; not universal support for every SystemVerilog construct; not hidden fallback to host execution when synthesis fails.

## 12. Implementation plan: first sprint

1. Add this specification and a machine-checkable conformance register.
2. Add deterministic simulator benchmark fixtures, seeded inputs, common trace/oracle, and JSON/Markdown result schema.
3. Verify current simulator against that oracle before attempting optimized execution.
4. Implement an IR-compiled combinational/edge executor for counters and arithmetic, add RAM and streams after parity.
5. Add CI gates; publish results with CPU/OS/runtime, workload hash and correctness evidence.

Track each workstream as an issue; do not mark a requirement implemented on the strength of documentation alone.

## 13. Integrated debugging architecture and developer tooling (expanded)

The primary engineering editor is VS Code (and compatible Debug Adapter Protocol clients). The browser workbench is a second client of the **same** simulator/debug service. Never build a second hardware execution model merely to support the browser. Standard .NET debugging of elaboration and host code remains independent of hardware-clock debugging.

- **DBG-001 P0:** Define a versioned simulator-debug service API for launch/attach, run/pause, reset, single-edge/multi-edge step, snapshot, state inspection and trace subscription. Specify deterministic responses and feature capability negotiation. Verify operation from a CLI without a UI.
- **DBG-002 P0:** Add a Debug Adapter Protocol implementation supporting launch, disconnect, continue, pause, step, scopes, variables and breakpoint lifecycle, backed by simulator state (not .NET CLR variables). Test against DAP protocol fixtures and VS Code.
- **DBG-003 P0:** Preserve compiler source provenance (C#/F#/VB method, source span and CIL offset) through IR optimization, scheduling and RTL emission. Round-trip from source to stage/signal and generated HDL. Where multiple mapped nodes exist, show all.
- **DBG-004 P0:** Implement clock-cycle, signal value/edge/change, state-transition and assertion-failure breakpoints. Define whether a breakpoint observes pre-edge or post-edge values; test reset and multi-cycle stages.
- **DBG-005 P1:** Support hardware watches and hover values in binary, decimal, signed, hexadecimal and fixed-point formats; show X/Z when enabled and mark unavailable/optimized-away signals explicitly.
- **DBG-006 P1:** Add signal hierarchy exploration, watch groups, search/filter, and exportable watch configurations. Verify stable hierarchical identities between simulator/RTL.
- **DBG-007 P1:** Add trace cursors, value-change database, bounded buffering and streaming VCD/FST where supported; compare emitted traces to cycle oracles. Expose capture overhead and dropped-event conditions.
- **DBG-008 P1:** Provide RAM/ROM and peripheral inspectors: address, width, byte order, reads/writes, diff, binary/hex dumps, import, and safe paused-state editing. Preserve snapshots and determinism.
- **DBG-009 P1:** Add portable simulation snapshots with memory, peripheral and pipeline state, versioned format, IR/build hashes, optional compressed backing, and atomic import. Test resumed-cycle identity.
- **DBG-010 P1:** Add pipeline debugger that visualizes stage occupancy, accepted/stalled tokens, side-effect commits, bubble propagation, latency and II. Verify displays against instrumented traces.
- **DBG-011 P1:** Support custom VS Code extension contributions: SharpHDL launch configurations, run/debug tasks, waveform and schematic webviews, RTL links and diagnostics. Reuse existing C# language server/editor functionality; do not fork it.
- **DBG-012 P1:** Provide target-aware hardware/Verilog mapping for diagnostic symbols and support external simulator waveforms. Explicitly distinguish RTL simulation from post-placement timing simulation.
- **DBG-013 P2:** Add backwards stepping via deterministic trace replay/checkpoints, with documented performance and device-I/O limitations.
- **DBG-014 P2:** Provide multi-clock time-based stepping, domain-specific breakpoint scoping, and CDC signal annotation.
- **DBG-015 P2:** Add terminal/TUI debug client built on the shared debug service for headless and SSH environments.
- **DBG-016 P1:** Add a formal-counterexample importer mapping witness values to source-linked waveforms and step controls.
- **DBG-017 P1:** Capture a reproducible failure bundle: IR/hash, input stimuli, simulator version, seed, breakpoints, trace and environment; redact secrets and allow offline replay.

## 14. Feature completeness: simulation, visualization and system-level examples

This is a requirements inventory for an end-to-end hardware development environment. These requirements may overlap the core requirements; overlapping IDs establish more specific acceptance criteria without replacing the baseline.

- **ENV-001 P0:** Unified navigation among source, hierarchy, waveform, watch table, memory, schematic, synthesized RTL and console; persist layout/settings locally without network access.
- **ENV-002 P1:** High-performance scalable waveform navigation with time cursors, search, grouping, radix selection, zoom, triggers and VCD import/export; large traces must not lock the UI.
- **ENV-003 P1:** Interactive hierarchical schematics with auto-layout, pan/zoom, port/net highlighting, drill-down, live activity and SVG/PNG/DOT export. Ensure an accessible non-WebGL fallback.
- **ENV-004 P1:** Schematic generated both at pre-synthesis RTL/IR and generic gate-level; distinguish inferred logic from technology-mapped primitives.
- **ENV-005 P1:** Browser runners for generic combinational/clocked modules, a small CPU, TinyRisc, streaming science pipeline and a memory/peripheral system.
- **ENV-006 P1:** Provide reusable synthesizable library blocks: logic gates, encoder/decoder, multiplexers, counters, FSMs, registers, arithmetic units, RAM/ROM, FIFO, serial I/O, and CPU datapath helpers.
- **ENV-007 P1:** Provide circuit metrics: primitive/gate count, registers, nets, logical depth, inferred memories/DSPs, switching activity and resource mapping; qualify estimates until technology mapping.
- **ENV-008 P1:** Provide backend selection with runtime capabilities (reference interpreter, optimized native, external RTL, browser WASM), performance counters, setup costs and fallbacks reported explicitly.
- **ENV-009 P1:** Provide a CLI with discover/list, elaborate, simulate, synthesize, diagram, export, inspect, benchmark, verify and debug subcommands; produce structured output and stable exit codes.
- **ENV-010 P1:** Provide an embeddable example/system harness with CPU, ROM/RAM, MMIO, UART, keyboard/display emulation and binary loading; verify against an architectural software oracle.
- **ENV-011 P1:** Provide debug console commands for help, run/step/pause/reset, watch/breakpoint management, memory reads/writes and backend selection; commands should work in desktop and browser.
- **ENV-012 P1:** Provide portable system snapshots including memory contents and reset/start addresses, and optionally associate user-generated snapshots with a named example.
- **ENV-013 P2:** Add desktop packaging of the web workbench for offline use, without duplicating backend code.
- **ENV-014 P1:** Provide formal and simulation regression dashboards with passing/failing tests, runtime, design revisions and downloadable failure traces.
- **ENV-015 P2:** Support optimized gate-level simulation and optional acceleration where benchmarks justify it; never require a GPU to use the tool.
- **ENV-016 P1:** Provide an explicit supported hardware semantic profile for 2-state fast simulation and 4-state validation, including reset and initialization rules.
- **ENV-017 P1:** Offer source browsing for all generated code and per-component export, plus HDL/IR/netlist files downloadable independently.
- **ENV-018 P2:** Provide guided interactive educational labs using actual generated designs, shared simulation engine and waveform view, not a separate toy model.

## 15. Debugging acceptance scenario

A user opens a SharpHDL design in VS Code, compiles with the supported frontend and starts a hardware debugging session. They select a clock domain, set a signal-change breakpoint, inspect a fixed-point register, examine its source expression, and step a clock. A waveform pane and schematic show the same post-edge value; pipeline occupancy explains stalls. They export VCD and a reproducible trace bundle. The same example is loadable offline in the browser, with matching waveforms and memory state. If the design violates a formal assertion, its counterexample imports into the same debug timeline.

Gate: all observable state is derived from the canonical IR and simulator, cross-client values match, and no unsupported construct silently executes only as CLR code.

## 16. Testing infrastructure and quality gates

- **TEST-001 P0:** Introduce xUnit-based deterministic unit and parameterized tests for simulation, language type rules, reset/clock edges and dataflow semantics; preserve existing regression cases during migration.
- **TEST-002 P0:** Use NSubstitute only at external seams (debug observers, tool invokers, trace sinks and host peripherals) to verify callback ordering, error paths and event counts. Never substitute the DUT for correctness tests.
- **TEST-003 P1:** Run actual Icarus, Verilator and Yosys integrations in isolated Testcontainers environments with pinned tool images/digests. Compare generated output against independent reference models and keep real container artifacts.
- **TEST-004 P0:** Separate fast deterministic unit tests from Docker-dependent integration tests and long synthesis benchmarks; ensure CI requires and reports the correct tier, never silently skipping required evidence.
- **TEST-005 P1:** Publish per-commit trace checksums, RTL hash, simulator version, seed, first failing cycle and machine-readable test results.
- **TEST-006 P1:** Add mutation/property-based regression for widths, signedness, FIFO backpressure, collision behavior, reset and parameter configurations, with reproducible minimized counterexamples.
- **TEST-007 P1:** Add compiler IR-to-RTL equivalence testing with explicit assumptions and coverage; require independent tools where appropriate.

## 17. Competitive capability coverage and change management

- **PARITY-001 P0:** Maintain [feature parity matrix](FEATURE_PARITY.md), with stable PAR identifiers, source evidence, implementation/test maturity, owner issues and explicit acceptance goals. Review weekly and after significant releases.
- **PARITY-002 P1:** Close each parity gap with runnable examples and automated verification, not document-only equivalence claims. Focus on debugger, browser, gate simulation, visual diagrams, four-state semantics and system examples.
- **PARITY-003 P1:** Store reviewed upstream source commit and SharpHDL source commit, substantive changes and impacts in a dated review log. Keep design, requirements and tracked issues synchronized.

## 18. Visualization priorities (revised 2026-10-14)

- **VIZ-001 P0:** Produce stable machine-readable pipeline schedule graph (nodes, edges, stage, latency, initiation interval, resource estimates, source provenance) from each supported scheduler; guarantee equivalence to emitted RTL behavior through tests.
- **VIZ-002 P0:** Visualize stalls, FIFO occupancy, token advancement, bubbles and valid/ready state on the dataflow graph with clock-step synchronization.
- **VIZ-003 P1:** Display module hierarchy, interfaces, clock domains, memory blocks, AXI channels and source links without exploding designs into individual gate-level cells.
- **VIZ-004 P1:** Source-linked synthesis/performance explorer shall distinguish pre-route estimates from post-placement utilization and timing reports; identify expensive operations and implementation choices.
- **VIZ-005 P2:** Support optional scoped gate-cone schematic and SVG/DOT export for debugging/education. Do not require or prioritize a full-design interactive gate editor; preserve gate-level IR/equivalence requirements.

## 19. Pipeline browser inspector milestone gates

- **VIZ-006 P0:** Deliver an offline browser panel driven by versioned scheduler graph and real `PipelineSignalProbe` trace samples (no independent toy circuit model), with clock seek/step/playback and stage occupancy. Initial implementation is committed in `docs/pipeline`; runtime verification pending.
- **VIZ-007 P0:** Provide an interactive live debug session interface to the .NET simulator (run/pause/step/stimulus/watch) shared with the future VS Code adapter. This is *not* fulfilled by recorded replay.
- **VIZ-008 P1:** Map CIL operation and pipeline stage to real source file/line spans, handle optimized-away and duplicated expressions, and support source-side selection.
- **VIZ-009 P1:** Track deterministic token identities/values across accepted transfers and stage stalls using compiler/simulator instrumentation; do not guess IDs from stage occupancy alone.
- **VIZ-010 P0:** Add browser automation for replay, seek, malformed trace handling, offline behavior and cross-browser rendering, and commit verified CI output.

## 20. Source-aware VS Code hardware debugging acceptance gates

- **DBG-018 P0:** Read matching .NET Portable PDBs and map supported CIL IL offsets to original file/line/column information on IR/dataflow nodes. Missing symbols are reported as unavailable, never guessed. Initial code committed, tests not yet executed.
- **DBG-019 P0:** Provide a runnable VS Code Debug Adapter Protocol client that can launch/attach, step a real hardware clock, and read hardware-state variables from the shared live simulator. Initial inline adapter committed, requires execution verification.
- **DBG-020 P0:** Bind source-line breakpoints to explicitly defined synthesized stage/token events (including duplicated operations and stalls), with verified/unverified DAP status and positive/negative breakpoint integration tests. Not implemented.
- **DBG-021 P1:** Allow VS Code to select an arbitrary compiled C#/F# hardware module with matching debug symbols, not merely the fixed structural demo. Not implemented.

## 21. HLS Core IR parity review and acceptance evidence (2026-10-26)

- **Source revisions:** upstream RHDL `master` [`8dc7579`](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387) unchanged since October 19; SharpHDL `main` [`90346c3`](https://github.com/jeffadickson/SharpHDL/commit/90346c36a2ae831a08876189578373fd3c745d69) (October 20 UTC), one commit beyond the previous [`19cb109`](https://github.com/jeffadickson/SharpHDL/commit/19cb109f22728cfe35ba85501877b493c841969a) parity review.
- **SCHED-010 acceptance:** a reusable scheduled-machine builder now lowers guarded states, register and single-port RAM operations and resource uses into Core IR. The current specialized FIR compiler uses it for 2/4/8/16 taps. [October 21 xUnit workflow](https://github.com/jeffadickson/SharpHDL/actions/runs/39613566197) succeeded in all ten jobs, including real Icarus cycle replay, Linux/Windows xUnit and Core assembly-layer checks, providing acceptance evidence for **the stated FIR subset**. No local tests were executed as part of the October 26 review.
- **SCHED-011 added:** require an independent *non-FIR* kernel before claiming algorithm-neutral applicability has been verified. Existing **SCHED-003/005/006/008/009** continue to cover CIL schedule extraction, automatic shared/multiple operator binding, clock objectives, multi-kernel deadlock/arbitration and synthesis-derived exploration; these requirements are **not satisfied** by one hand-scheduled multiplier and single-port memory. Multiport vendor-memory mapping and post-route timing stay open. Ownership: [#6](https://github.com/jeffadickson/SharpHDL/issues/6), [#24](https://github.com/jeffadickson/SharpHDL/issues/24), [#26](https://github.com/jeffadickson/SharpHDL/issues/26).

Scheduled builder boundary validation is specified in
[SCHEDULED_VALIDATION.sdoc](SCHEDULED_VALIDATION.sdoc). Its SCHED-VAL-001/002/003
IDs cover expression ownership, freeze/recovery and transactional declarations.
SCHED-TABLE-001 specifies the new non-FIR table example; the wider SCHED-011
resource qualification gate remains open. See MODULAR_ARCHITECTURE.md for scope.


## 22. Parity and requirement-evidence update (2026-11-02)

**Reviewed revisions:** unchanged RHDL [`8dc7579`](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387); SharpHDL [`57f44947`](https://github.com/jeffadickson/SharpHDL/commit/57f44947e5034ce2c03e66f243ed623f32acc414), through 2026-10-29. No new RHDL features. This updates requirement **evidence/status**, without silently adding duplicated requirements or declaring full parity.

| Existing requirement(s) | 2026-11-02 evidence and status | Unmet acceptance / existing owner |
| --- | --- | --- |
| **SCHED-005, SCHED-010, SCHED-011** | **Partial, stronger non-FIR evidence.** [`8fc8062`](https://github.com/jeffadickson/SharpHDL/commit/8fc80620) introduces bounded dependency/capacity allocation and a two-bank shared-multiplier planned example. Local Icarus/Verilator replay of 84 edges across seven reset phases and generic Yosys check are reported in [WP-05](WORK_PACKAGES_4_6.md). | SCHED-011's non-FIR part is demonstrated within explicit schedules, but full independent latency/backpressure/resource qualification and broader automatic binding are not thereby Done; [#6](https://github.com/jeffadickson/SharpHDL/issues/6), [#24](https://github.com/jeffadickson/SharpHDL/issues/24). |
| **SCHED-003, SCHED-004, SCHED-006, SCHED-008/009** | **Partial/open.** [`da2689b`](https://github.com/jeffadickson/SharpHDL/commit/da2689ba) adds bounded iterative multiplication hazards; QuikGraph-based CIL CFG/diagnostics do not prove automatic arbitrary loop scheduling. | General HLS latency/II constraints, overlapping/multiple resources, clock-aware mapping, multi-kernel arbitration, timing-driven exploration: [#6](https://github.com/jeffadickson/SharpHDL/issues/6), [#26](https://github.com/jeffadickson/SharpHDL/issues/26). |
| **MEM-001, MEM-003, TEST-003/007** | **Scoped local qualification.** [`9a05e25`](https://github.com/jeffadickson/SharpHDL/commit/9a05e25a) and [completion report](FIVE_PACKAGE_COMPLETION_2026-10-28.md) record 5 Icarus + 5 Verilator RAM/collision designs, 527 replay edges per simulator, 5 generic Yosys checks and xc7 primitive mapping to two RAMB18E1 for a constrained fixture. | Multiport, byte enables, family coverage and real post-route timing remain open; [#7](https://github.com/jeffadickson/SharpHDL/issues/7), [#17](https://github.com/jeffadickson/SharpHDL/issues/17), [#26](https://github.com/jeffadickson/SharpHDL/issues/26). |
| **VER-003, VER-005, TEST-007** | **Partial, solver-backed subset.** [`f0b5aa5`](https://github.com/jeffadickson/SharpHDL/commit/f0b5aa51) provides bounded bit-vector checks; [`ea4ca49`](https://github.com/jeffadickson/SharpHDL/commit/ea4ca49e) adds one-edge Core RAM/output equivalence, SMT2 and independently replayed SAT defects; [proof artifacts](verification/five-memory-proofs/). Admitted profile is 1–2 RAMs, 1..8-bit words/depth, <=64 RAM state bits with further limits. | Prove 32-bit scheduled CIL state and larger/multi-edge systems; reject or explicitly report unsupported/Unknown; provide general RTL/sequential formal harness and waveform import; [#8](https://github.com/jeffadickson/SharpHDL/issues/8). |
| **TEST-001, TEST-004/005, PARITY-003** | **Local test evidence only for current source.** [Retained final manifest](verification/five-package-run.json) identifies 420 fast and 74 native plus 4 documentation tests per Windows/Linux OS; zero skips, with source SHA-256 and log digests. | No confirmed hosted general xUnit/HDL CI for 2026-10-29 head. Historical [2026-10-21 successful xUnit run](https://github.com/jeffadickson/SharpHDL/actions/runs/39613566197) tested `90346c3`, not current code. Enable/verify clean container CI, pin tool images, archive replay evidence and rerun excluded full Z80 campaigns; [#17](https://github.com/jeffadickson/SharpHDL/issues/17), [#22](https://github.com/jeffadickson/SharpHDL/issues/22). |

**Acceptance refinements (no new requirement IDs):** For MEM-003, reserve **mapped** for tool-selected primitive evidence and **placed/timed** for actual constrained target implementation with recorded part/clock/slack. For VER-005 and TEST-007, require proof admission manifest, logic/state bounds, explicitly independent counterexample replay, and status distinction among UNSAT/SAT/Unknown/rejection. For SCHED-005, require demonstrated automatically inferred resource policy from source semantics before calling a manually declared deterministic schedule an automatic HLS scheduler. For TEST-004, source-local passing reports must not substitute for successfully executed hosted required CI. These refinements are assigned to existing [#6](https://github.com/jeffadickson/SharpHDL/issues/6), [#7](https://github.com/jeffadickson/SharpHDL/issues/7), [#8](https://github.com/jeffadickson/SharpHDL/issues/8), [#17](https://github.com/jeffadickson/SharpHDL/issues/17), [#24](https://github.com/jeffadickson/SharpHDL/issues/24) and [#26](https://github.com/jeffadickson/SharpHDL/issues/26) with no duplicate issues opened. The 2026-11-02 comparison did **not** execute tests.

## 23. Command interfaces and railway requirement evidence (2026-11-16)

**Compared source:** RHDL [`8dc7579`](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387) unchanged on `master`; SharpHDL [`f0e2dda`](https://github.com/jeffadickson/SharpHDL/commit/f0e2dda353da1819fa919bd21b85556b1597f39e) (2026-11-14 UTC) adds scoped command/MCP and editor orchestration work beyond the November 2 baseline [`e56d7af`](https://github.com/jeffadickson/SharpHDL/commit/e56d7af00fcab217296ae8b87d12a612745b1914). There is no new upstream feature/requirement and no evidence supporting broad design-synthesis parity changes.

| Existing requirement | New recorded evidence / acceptance status | Acceptance still missing and issue owner |
| --- | --- | --- |
| **DEV-003 P1, ENV-009 P1** (versioned CLI and full project command surface) | **Partial, advanced.** [Tool registry](../src/SharpHDL.Tooling/ToolCommandRegistry.cs), [command inventory](COMMAND_COVERAGE.md) and [stdio MCP server](../tools/SharpHDL.Mcp/README.md) now share three typed command registrations: local tool run, documentation build and bounded equivalence qualification. [`97aa8f5`](https://github.com/jeffadickson/SharpHDL/commit/97aa8f58fe467889a127911baba82bba495273ba), [`4d606d1`](https://github.com/jeffadickson/SharpHDL/commit/4d606d1fbc05ea076af863bea6c61fc4f6d0068d), [`f0e2dda`](https://github.com/jeffadickson/SharpHDL/commit/f0e2dda353da1819fa919bd21b85556b1597f39e). | Unified elaborate/simulate/synthesize/diagram/debug/inspect/benchmark API and CLI, source discovery, stable versions, capability/error contracts and full conformance; [#15](https://github.com/jeffadickson/SharpHDL/issues/15), [#10](https://github.com/jeffadickson/SharpHDL/issues/10). |
| **DEV-001 P0, TEST-004/005** (clean OS/CI and reproducible evidence) | **Partial, local only.** [Railway manifest](verification/railway-run.json) records Windows/Linux scoped fast+native+documentation suites; [campaign command manifest](verification/campaign-command-slice.json) records 12 real command tests **per OS**, focused mutation and unit campaigns; [MCP manifest](verification/mcp-command-slice.json) records four real stdio protocol tests and 30 focused registry/runner unit tests on Windows. | No confirmed full source-head hosted CI since 2026-10-21, no complete tool-version/digest pinning, no exhaustive native packaging or full historical Z80 run; [#10](https://github.com/jeffadickson/SharpHDL/issues/10), [#17](https://github.com/jeffadickson/SharpHDL/issues/17), [#22](https://github.com/jeffadickson/SharpHDL/issues/22). |
| **DEV-005 P1, DBG-001/019** (inspectable diagnostics and editor commands) | **Partial, qualified subset.** Shared typed terminal result, evidence manifest, explicit missing/failed/cancelled outcomes; [editor lifecycle manifest](verification/railway-editor-lifecycle.json) records one Windows VS Code host contention, cancel and retry check. A [bounded Dafny model](../tests/dafny/CampaignExit.dfy) checks exit classification only. [`16a28a0`](https://github.com/jeffadickson/SharpHDL/commit/16a28a0f5f846afe2bc57db2bb0f898c70669555), [`310729b`](https://github.com/jeffadickson/SharpHDL/commit/310729b7ea0aecadfec1eb09666a73476bcc0e46). | No cross-editor-process lock, broad DAP/Live command registry, full debugger attach/cancellation acceptance or detached-process cleanup proof; [#11](https://github.com/jeffadickson/SharpHDL/issues/11), [#25](https://github.com/jeffadickson/SharpHDL/issues/25). |
| **TEST-007, VER-005** (independent verification/solver contract) | **Unchanged proof scope.** Campaign CLI and MCP can invoke the already-existing 44-case bounded Z3-only suite, with Yosys-independent RTL checks through the CLI. Invoking the suite via MCP is **not** an expanded formal proof engine or general arbitrary RTL qualification. | Multi-edge/sequential correctness, large states, full solver admission matrix, independent proof replay and real-target timing remain under [#8](https://github.com/jeffadickson/SharpHDL/issues/8), [#17](https://github.com/jeffadickson/SharpHDL/issues/17). |

**Acceptance clarifications; no new requirement IDs:** the existing [RAIL-MCP-001](RAILWAY_BOUNDARIES.md) StrictDoc/railway scope is now **partially implemented**, not open in its entirety. Local stdio tool execution, documentation build and bounded qualification are demonstrated. Unregistered Live, DAP, editor and specialized build/simulator commands remain incomplete; server-side authentication/remote MCP are not included. Do not call a command complete unless CLI and MCP preserve the same validator, cancellation, terminal status, side-effect disclosure and retained evidence. Do not interpret a targeted mutation score as full-tool coverage. For DEV-001, require a successful current-head CI run before updating hosted status. For DEV-003/ENV-009, list each implemented command explicitly and keep the overall requirement **Partial** until the general commands and packaging are qualified.

**Recorded test evidence is from local execution manifests, not tests independently executed on 2026-11-16.** No new SharpHDL physical target mapping/timing, algorithm-general HLS, multi-clock/four-state simulation or proof-completeness qualification occurred as part of the reviewed command commits.

## 24. Multi-clock RTL, formal and target qualification (2026-11-30)

Compared unchanged upstream [skryl/rhdl 8dc7579](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387) with SharpHDL [2d32be2](https://github.com/jeffadickson/SharpHDL/commit/2d32be2b495f91e4484dfdb8142d4a9b29952cba), five implementation commits after 4376765. See [parity review](FEATURE_PARITY.md#review--2026-11-30) and [architecture record](DESIGN.md#engineering-parity-and-multi-clock-rtl-architecture--2026-11-30). No new upstream requirement; refine existing acceptance criteria to reflect the new implementation boundaries.

| Requirement | Status and acceptance refinement | Owner |
|---|---|---|
| LANG-001/002/003/004/009/010, IR-001/002/003 | **Partial, advanced.** Multi-clock RTL DSL, typed CDC, generators and analyzer committed. Require positive/negative compilation for typed clock-domain crossings (including escape hatches), width/driver errors, aggregate layout round-trip, reset/same-time edge semantics, serialized schema and legacy/Core.Rtl interoperability with existing APIs. | #1, #4, #5, #7, #24 |
| SIM-001/003/006/007/008, ENV-016 | **Partial, advanced.** Async interpreter and 64-bit compiled path locally reported; dual-rail 0/1/X implementation committed, not distinct Z. Require 0/1/X/Z and explicit resolved-driver semantics, independent Icarus comparisons and snapshots; verify wide-value fallback only under an explicit policy, expose actual backend and fallback reason, cover concurrent clock/reset and memory events. No claim of complete four-state parity. | #1, #12, #20, #24 |
| SCHED-004/005/006, IR-004/006, DBG-003/012 | **Partial, advanced.** Pure-expression bridge and latency-aligned equivalence locally reported; timing attribution and witness validation committed. Require measured scheduled vs actual II/latency/resource constraints, source-linked timing hops validated against real target log/netlist, explicit missing mapping, reproducible before/after timing-driven optimization and independent equivalence after retiming. Do not promote hints to autonomous closure or pure-expression lowering to arbitrary CIL. | #6, #16, #26 |
| VER-001–006, TEST-007, DBG-016 | **Partial, advanced.** Local report describes scoped VeloFormal PDR/k-induction and Dafny models/oracles. Certification, on-chip monitor and witness replay committed at newer head. Require independently checked proof/admission manifest, exact RTL/spec/solver/latency hashes, explicit Unknown/timeout/unsupported, no success bundle on failed proof, defect-injection and witness replay, clock/reset scoped properties and monitor noninterference. CDC logical proofs do not establish physical MTBF. | #8, #16, #17 |
| MEM-002/003/005, SCHED-006, ENV-007/010 | **Partial, advanced.** Gowin/iCE40 routed and packed examples reported locally; SharpRV32 core plus Wishbone, UART, CSR, RAM boot fixture. Require versioned board constraints, device/clock/slack, bitstream and report hashes, independently replayable firmware, RV32I ISA conformance and explicit board-vs-sim outcome. General multiport/vendor memory and DSP qualification, privileged ISA/interrupts and OS boot remain outside demonstrated scope. | #7, #21, #26 |
| DEV-003, ENV-009/014 | **Partial, advanced.** Seven earlier and three latest documented MCP operations; board build/flash CLI, VeloFormal reporting. Require full supported command inventory, consistent typed CLI/MCP errors, portability, real execution/exit-status tests, no unsupported command advertised as qualified. | #10, #15 |
| DEV-001/002, TEST-003/004/005 | **Partial, high-priority qualification gap.** Latest-head external tests have hard-coded /tmp tool paths and conditional returns. Provision pinned .NET/OSS CAD Suite/VeloFormal/Dafny dependencies through supported setup; separate pure managed tests from required external tests. Missing prerequisites must produce explicit unavailable/incomplete (required CI nonzero), never count a silent return as executed proof or routed build. Publish per-revision machine-readable logs, commands, hashes, tool versions, pass/fail/skip counts and retained RTL/proof/timing/bitstream artifacts. | #10, #17, #22 |

**Evidence boundary:** [Nov 30 local engineering report at 3ca0ca5](https://github.com/jeffadickson/SharpHDL/blob/3ca0ca57117a513d5aa209c371648ff2c5447cb9/docs/AMARANTH_RTL_AND_DAFNY.md) records 470 non-Z80 unit, 15 non-Z3 command, 4 docs tests, Dafny 112 verified/0 errors across six models, real RV32I simulator runs, scoped VeloFormal proofs and reported Gowin/iCE40 implementations. No raw new run manifest identified in docs/verification; report predates 2d32be2. Do not count latest five-leaps additions or retiming model as executed based on committed tests. Last confirmed general hosted xUnit success remains [Oct 21](https://github.com/jeffadickson/SharpHDL/actions/runs/39613566197) at 90346c3. No tests executed by this review. All affected broad requirements remain Partial; no duplicate requirements/issues needed.

## 25. Backend interoperability and integrated qualification (2026-12-14)

Compared [SharpHDL main 207d903](https://github.com/jeffadickson/SharpHDL/commit/207d903e057a1b7670ecb7c5ab25d3ddb6b0541d) with unchanged [RHDL master 8dc7579](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387) and developing [CIRCT PR #258](https://github.com/skryl/rhdl/pull/258), head [06f4e5c](https://github.com/skryl/rhdl/commit/06f4e5c45db241dfcf4e2c972eb1abda45c7c044). [maintenance branch 9a32187](https://github.com/jeffadickson/SharpHDL/commit/9a321878fe06728f370c6f0fb40ee7c26e0611f6) contains separate qualification/future requirements; it is not merged. Refine acceptance under existing IDs; no duplicate requirement or issue ID created.

| Requirement | Updated status and acceptance boundary | Owner |
|---|---|---|
| IR-001/002/003/004/005, LANG-001/009 | Partial, advanced: canonical JSON, single-clock Core bridge and attributed RTL verified in reported scopes. Require normal production entry point migration, cross-clock/initialization/memory semantics and graph-wide validation. Review bounded CIRCT HW/Comb/Seq interchange feasibility (pin tools, reject unsupported operations, independent RTL/Core replay, stable source map); not a promise of full MLIR support. CDC tests must span methods, aliases, reconvergence, reset and synchronizer/FIFO paths; code-block diagnostic checks alone are insufficient. | #24, #8 |
| SIM-001/003/006/007/008, VER-001–006 | Partial, advanced: distinct X/Z, resolution, explicit width policy, snapshot/replay, AIG/CDCL and Dafny models with scoped evidence. Require backend/width policy diagnostics, independent multi-clock and memory ordering traces, bounded admission/Unknown handling, witness replay and broader temporal properties. Dec 13 native Z3 command success applies only to its branch. No full HDL simulator or physical CDC proof. | #8, #24, #27 |
| SCHED-003–006/010/011 | Partial, advanced: explicit scheduler/resource binding and independent kernel tests. Unified automatic memory-aware scheduling is future on the [maintenance branch](https://github.com/jeffadickson/SharpHDL/blob/9a321878fe06728f370c6f0fb40ee7c26e0611f6/docs/NEXT_HLS_MILESTONE.md) (SCHED-AUTO-001/SCHED-012); preserve that requirement when integrating the branch, do not allocate a competing ID. Normal compiler entry, alias/RAW/WAR/WAW legality, stalls/reset, oracle replay, actual resource/II/latency and routed timing remain acceptance gates. | #24, #26 |
| DEV-001/002/003/004, TEST-003/004/005 | Partial, advanced: tier split and structured local evidence; #17 closed for implemented scope. Require clean provisioned local release campaign with pinned tools and retained raw artifacts, full Z80 scope, coverage collector for external HDL, complete documentation export/API/Sphinx, optional-tool scope and CLI/MCP inventory. Do not enable/dispatch hosted Actions without separate authorization. Keep failures and exclusions explicit. | #10, #22, #27 |

The Dec 7 local report in main's FEATURE_PARITY records 563 non-Z80 unit cases, 18 non-Z3 command cases, 5 external-HDL and 1 Docker case, 271 Dafny obligations/0 errors/0 assumes across 12 specs, 16 Node tests and TinyRisc replay. These are reported local results, not tests run by this review. The separate [maintenance branch 9a32187](https://github.com/jeffadickson/SharpHDL/commit/9a321878fe06728f370c6f0fb40ee7c26e0611f6) [Dec 13 qualification manifest](https://github.com/jeffadickson/SharpHDL/blob/9a321878fe06728f370c6f0fb40ee7c26e0611f6/docs/verification/integrated-qualification-2026-12-13.json) records Windows managed 556/556 (excludes Z80Tests and ExternalHdl), Linux unit 570/570 (excludes Z80Tests), 19/19 command and 4/4 documentation tests per OS, Linux ExternalHdl 5/5, and final startup regressions 7/7 per OS after broad runs. Native Z3 4.12.2 is recorded; do not transfer branch results to main or claim the entire final tree was rerun. Initial failures and exclusions are retained; external-HDL coverage collector unavailable, optional Docker/formal/board PnR not rerun, full StrictDoc site timed out before API compilation/Sphinx. JSON export and production trace validation succeeded separately. GitHub Actions intentionally remain disabled; last general hosted xUnit success was [Oct 21](https://github.com/jeffadickson/SharpHDL/actions/runs/39613566197) on older source. No CI enablement or independent execution by this review.

## 26. Bounded automatic scheduling and release evidence (2026-12-21)

RHDL master [8dc7579](https://github.com/skryl/rhdl/commit/8dc75799ba4e02045237760c3cd95827f14db387), CIRCT [PR #258](https://github.com/skryl/rhdl/pull/258) head 06f4e5c and Metal [PR #259](https://github.com/skryl/rhdl/pull/259) head 88e247d remain unchanged and unmerged (checked 2026-12-21). SharpHDL main remains [64354e4](https://github.com/jeffadickson/SharpHDL/commit/64354e4c559209578b34d33d25658148a63cc51e), documentation-only since implementation 207d903. [maintenance head b4033fe](https://github.com/jeffadickson/SharpHDL/commit/b4033fe20e54da62a76e7c16758188bc41c0a3c2) advanced on Dec 14–15 ([33-commit comparison](https://github.com/jeffadickson/SharpHDL/compare/9a321878fe06728f370c6f0fb40ee7c26e0611f6...b4033fe20e54da62a76e7c16758188bc41c0a3c2)); it is not merged and no pull request was found. Maintain main/branch separation.

| Requirement | Updated status and remaining acceptance | Owner |
|---|---|---|
| SCHED-003–006/010/011, SCHED-012 (SCHED-AUTO-001) | [SCHED-AUTO-001 / SCHED-012](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/NEXT_HLS_MILESTONE.md) is now **implemented in bounded opt-in profiles, still Partial overall**: public BuildScheduledSequential supports bounded static/dynamic RAM reductions and indexed updates, bank-aware II search, single-port synchronous RAM hazards, ordered fault retirement and stalls/reset, grouped control-flow/nested loops, guarded reads, rectangular row-major reductions and shared/registered arithmetic. [focused scheduler and RTL evidence](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/verification/overlap-b836b99.md) reports 37 selected managed cases and 108/108 transactions each on Icarus and Verilator across SharedMath/OddRead/Matrix; Yosys synth/check and one pre-synthesis multiply for SharedMath; respective II/depth 3/7, 1/4, 1/5. Scoped traversal mutation: 17 killed, zero survived on b836b99; excluded mutants and arithmetic/memory changes outside campaign. No global scheduling optimum, arbitrary CIL control flow, deeper/irregular nests, automatic full memory/resource scheduling, dedicated subtract differential example, general migration or device DSP/timing closure demonstrated. Keep Partial; integrate branch and require normal compiler FIR plus non-FIR independent .NET/Core/RTL replay, resource and routed timing evidence; extend legality, predicate/alias/fault and reset/stall tests beyond bounded profiles. |
| IR-001–005, SIM-001/003, VER-001–006, SCHED-PARITY-001 | Partial; correct Core alias ordering and retain independent compiler acceptance/replay on Windows and Linux; general multi-clock/legacy migration, CIRCT adapter and CDC/temporal verification still open. |
| DEV-001–004, TEST-003–005, RAIL-MCP-001 | [command inventory](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/COMMAND_COVERAGE.md) documents 87 registrations (38 existing + 14 editor + 16 DAP + 19 workload). Shared CLI/stdio and editor/DAP adapters, explicit WSL fuzz route, workload evidence checks and external HDL coverage materially improve branch readiness. Registration is not execution qualification of all 87 operations; local trusted pipe/session boundary, unverified flash, packaging and Native AOT remain open. Keep Partial; require merged-revision pinned local release run, portable packaging, complete command/adapter qualification, optional-tool accounting, raw retained artifacts and full-site verification. Do not enable hosted Actions. |

The [cross-platform qualification](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/verification/qualification-1dc84bb.md) records tests on corrected source [27b4945](https://github.com/jeffadickson/SharpHDL/commit/27b49457f2b7cf53cb97effaf63d4544746ba04f) (archive plus three changed C# files): Linux 756 selected cases, Windows 755 selected cases, 757 distinct across platforms, including 639 unit, 23 command, 4 documentation, 8 benchmark and 74 verification per OS. Linux excludes VeloFormal external case; Windows excludes Docker and container integration; optional paths inside tests may return early. Initial failures (Z3 version, missing tools, alias declaration ordering, timeout, NTFS junction fixture) and corrections are retained. [19-workload JSON manifest](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/verification/qualification-1dc84bb.json) records 19/19 Windows stdio workloads (16 native, three explicit WSL fuzz routes); report records 51 Icarus replay benches (Z80, 46 AXI/scheduled, four conformance), 56,514 Z80 replay edges, three finite 180-second fuzz campaigns with zero saved crashes/hangs, and 70 requirement trace rows (35 partial, 26 bounded verified, eight historical, one draft). [handoff evidence](https://github.com/jeffadickson/SharpHDL/blob/b4033fe20e54da62a76e7c16758188bc41c0a3c2/docs/verification/handoff-2026-12-14.md) separately records 26/26 Windows Z80 tests and successful StrictDoc/Sphinx build on an earlier branch slice; not full-site regeneration at final head. Reported Tang Nano/Primer 20K estimates 67.46/65.74 MHz at 27 MHz target are scoped RV32I routes, not scheduled-kernel timing closure or board operation. No new mutation campaign for emitter fix, Native AOT or independent test execution by reviewer; GitHub Actions unchanged/disabled. Raw logs are referenced by the local report; not independently inspected.

Track in #10/#22/#24/#26; preserve the existing branch requirement IDs, do not mark them Done or create competing IDs. No change to default-branch acceptance status.

## 27. Verified IR interoperability and backend artifacts (2026-12-28)

RHDL [master 0fc3d6f](https://github.com/skryl/rhdl/commit/0fc3d6f8f55bc38dca942dc2d8e0f0afc60c1646) merged [PR #258](https://github.com/skryl/rhdl/pull/258) on 2026-12-27 (315 commits ahead of the former master 8dc7579). [Draft PR #266](https://github.com/skryl/rhdl/pull/266), head [7ef9fbb](https://github.com/skryl/rhdl/commit/7ef9fbb8cae82946e2954ef5abf9e86ffa67ab9d), is separate and unmerged; Metal #259 remains open. SharpHDL [main e551f39](https://github.com/jeffadickson/SharpHDL/commit/e551f39c24640decbaf57c4c3eec2281a6233069) and [maintenance b4033fe](https://github.com/jeffadickson/SharpHDL/commit/b4033fe20e54da62a76e7c16758188bc41c0a3c2) are identical to their Dec 21 refs (zero ahead/behind in both comparisons); no new SharpHDL implementation or qualification was identified.

The merged [CIRCT guide](https://github.com/skryl/rhdl/blob/0fc3d6f8f55bc38dca942dc2d8e0f0afc60c1646/docs/circt.md) now establishes verified hierarchical compilation and HDL interoperability on upstream master; the [draft #266 guide](https://github.com/skryl/rhdl/blob/7ef9fbb8cae82946e2954ef5abf9e86ffa67ab9d/docs/circt.md) adds a verified text/bytecode design boundary and independent backend plans. Refine acceptance under existing IDs; no new competing requirement or status promotion.

| Requirement | Status / acceptance refinement | Owner |
|---|---|---|
| IR-001–005, BUS-003 | Partial. Evaluate bounded optional CIRCT HW/Comb/Seq export with pinned toolchain, verifier acceptance and explicit unsupported/version diagnostics. Require combinational and single-clock sequential fixtures, then hierarchy and synchronous RAM with independent C#/Core/RTL trace agreement including reset, signed widths and read/write ordering. Import and fresh round trip are separate feasibility gates; preserve source-to-operation IDs, reject unsupported X/Z/CDC/memory semantics rather than silently lowering. Core remains authoritative unless a separate design decision changes that. | #24, #8, #16 |
| SIM-001/003/007/008, DEV-001/006 | Partial. Evaluate versioned backend artifacts keyed by canonical design hash, backend/tool versions and options; require reproducible identity, stale/corrupt artifact rejection, explicit capability diagnostics and deterministic tool-free replay where claimed. Benchmark cold build, warm load, throughput and memory on equal workloads only. No mandatory binary format or native CIRCT dependency for pure managed execution. | #24, #10 |
| SIM-010, DEV-002/004 | Partial/planned as previously tracked: browser-native WASM, portable desktop packaging and representative system replay require independently executed qualification; offline UI is not sufficient. Record main/draft/maintenance distinctions and tool capability limitations. | #14, #10, #22 |
| SCHED-012 / SCHED-AUTO-001, SCHED-PARITY-001, VER-001–006 | Unchanged from Dec 21. Integrate maintenance branch and qualify merged revision; retain resource/II/stall/fault, CDC, temporal formal and device timing acceptance. Do not promote branch-only work. | #24, #26, #8 |

**Evidence boundary:** RHDL merged-head [Test Suite](https://github.com/skryl/rhdl/actions/runs/52148106570) and [Pages deployment](https://github.com/skryl/rhdl/actions/runs/52148106572) completed successfully; job records confirm native CIRCT tests, packaged simulator verification and parallel suite, and build/deploy. Draft-head [CI](https://github.com/skryl/rhdl/actions/runs/52279596415) has successful rspec and compiler jobs. The PR describes 6,820 examples with zero failures/pending on earlier [91437755 full-suite job](https://github.com/skryl/rhdl/actions/runs/52244667951/job/161561866866), whose job conclusion is successful; the count is maintainer-reported, not independently parsed from raw logs. The draft also reports reproducibility of 12 simulators and three checkpoint sets, mixed-HDL/raised-Ruby Game Boy replay and SPARC64 compilation improvements; do not attribute these draft results to master or to SharpHDL. Optional ArcToGPU flag is absent in the pinned toolchain according to the PR; no GPU parity claim. No new push workflow runs for either SharpHDL baseline, no independent tests executed, and no SharpHDL Actions enabled.
