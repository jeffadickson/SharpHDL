# SharpHDL handoff

## Full regression and workload replay — 2026-12-14

From 1dc84bb, 27b4945 fixes Core input and state declarations preceding
signed casts and slices. See [qualification and commands](docs/verification/qualification-1dc84bb.md).
The corrected build passed all 19 Windows stdio MCP routes with WSL
for AFL++, plus 51 generated RTL benches in Linux Icarus. Windows
passed 755 selected cases including VeloFormal. Linux passed 756 including
both Docker checks. Use NTFS scratch for Windows junction tests, isolated
build directories, and source tools/setup-z3-linux.sh in WSL.
Keep CI disabled and Native AOT deferred. Remaining work includes shared
subtraction and store contention, non-contiguous nested loops, and
memory-dependent guards. Physical FPGA operation remains unverified.

## Counted loop extensions and traversal verification — 2026-12-14

From b836b99, see [commands and results](docs/verification/overlap-b836b99.md).
2338884 gates a single RAM read by a pure index predicate. 57c7398 pipelines
two rectangular row-major loops. 3b090d1 adds optional per-opcode arithmetic
sharing. Use Release and the examples in docs/NEXT_HLS_MILESTONE.md.
The revised traversal killed 17/17 selected mutants on b836b99. The span
moved with option validation. Use LF for Stryker. CI stays off and Native
AOT stays deferred.

SCHED-AUTO-001 remains partial. Next qualify the full suite and 19 Windows
and MCP workloads again. Check shared subtraction and contention with stores
before broadening to non-contiguous loops or memory-dependent predicates.
The focused WSL run does not refresh Windows qualification.

## Guarded loop overlap and shared products — 2026-12-14

Started at 1ac0cca. Keep CI disabled and Native AOT deferred. Read
[verification and commands](docs/verification/predication-1ac0cca.md).
The counted scheduler accepts one skip after unconditional RAM reads.
ShareIterativeMultiplier now combines with LoopInitiationInterval for up
to two product sites. Grouping and the serial shifter remain separate.
ControlScheduleTests now checks the exact group budget after a boundary.
Normalize LF before Stryker. Keep build and coverage directories isolated.

Next rerun the bounded traversal mutation profile, expand guarded memory
handling without speculative faults, and investigate overlapping nested
iterations. The previous Windows MCP qualification predates these edits.

## Historical control flow and Windows qualification — 2026-12-14

Started clean at 6dbf7cb. Keep CI off and Native AOT deferred. See
[scheduled control](docs/verification/control-6dbf7cb.md) for block timing,
nested loops, shared multiplier and shifter, tests and RTL replay. See
[Windows MCP results](docs/verification/windows-mcp-6dbf7cb.md) for all
19 routes including three WSL campaigns. Workloads used the pre-compiler
archive. For unit runs include AGENTS.md and Makefile in disposable copies.
Do not rebuild a test output while a symbol or coverage run uses it.

Next investigate overlap across control-dependent paths with explicit
resource occupancy, memory hazards and precise exceptions. The new options
are serial and cannot combine with LoopInitiationInterval. Recheck the
LF offsets in stryker-control.json after compiler edits. Repeat the three
timed-out cases separately. Requirement statuses remain partial.

## Historical arithmetic scheduling and qualification — 2026-12-14

Started at clean 2fecac8. Leave CI disabled and Native AOT deferred.
Use [counted arithmetic](docs/verification/multicycle-2fecac8.md) with the
Release CIL frontend. All 19 [Linux workload routes](docs/verification/workloads-2fecac8.md)
passed retained evidence checks on the documented snapshots. See the separate
[managed fuzz](docs/verification/fuzz-2fecac8.md) and
[mutation results](docs/verification/mutation-2fecac8.md). StrictDoc export
and trace validation covered 70 rows, 35 partial, 26 verified bounded,
eight historical and one draft.

Next extend the straight-line reduction grammar to control-dependent loop
bodies and shared multi-cycle units. Preserve fault order and prevent
speculative stores. Exercise the same workloads through MCP and on Windows.
Update the LF-based Stryker ranges whenever CountedLoopPipeline.cs changes.

## Historical counted CIL overlap and command integration — 2026-12-14

Started clean at c750a47. Keep CI off and Native AOT deferred.
See [verification](docs/verification/overlap-c750a47.md),
[loop admission and timing](docs/NEXT_HLS_MILESTONE.md) and
[command coverage](docs/COMMAND_COVERAGE.md). Release counted reductions
support optional LoopInitiationInterval, runtime bounds, shared banks,
ordered fault retirement and stalls. The fixed placements do not cover
arbitrary loop bodies or programmable multi-cycle operator profiles.
Next extend dependency extraction beyond this grammar and test varied
resource capacities. Keep the default sequential path compatible.

87 MCP registrations include the editor bridge and workload launchers.
Next exercise provider discovery inside VS Code, verify each workload
with real inputs and check Linux editor transport separately.

## Historical dynamic CIL and tool qualification — 2026-12-14

See [follow-up evidence](docs/verification/loop-followup-521b20e.md).
Keep CI disabled and Native AOT deferred. Both ExternalOptional tests now
have passing local runs with explicit tool paths. Reuse the existing Windows
VeloFormal release and isolated Linux OSS CAD Suite. No hardware programming.
The existing StrictDoc JSON validates against 70/70 mappings, with 35
partial entries. Rebuild the HTML site before distributing the new trace.

Use SequentialOptions.DirectRamLoads and Stallable with BuildScheduledSequential
for opt-in direct capture and an advance input. The dynamic update loop takes
23 enabled execution edges per additional iteration versus 24 with buffering.
The next step is to schedule overlapping iterations with fault ordering and
independent occupancy checks. General II optimization remains open.
There are 38 MCP registrations. Editor and DAP breakpoint commands act on
editor state. See docs/COMMAND_COVERAGE.md for outstanding surfaces.

## Historical integrated follow-up — 2026-12-14

Started from clean 9a32187 on maintenance/integrated-qualification-2026-12-13.
See [qualification and replay instructions](docs/verification/handoff-2026-12-14.md).
Keep GitHub Actions disabled and Native AOT deferred. Use .NET 10 and
platform-specific artifact roots. No authorization to push carries forward.

* SCHED-AUTO-001 is partial. CilCompiler.BuildScheduledRamLoop schedules
  statically addressed byte reductions with optional stores and stalls.
  Core, Icarus and Verilator replay and iCE40 place and route cover two
  kernels. Next integrate dynamic CIL addresses, faults, operator profiles,
  source mapping and requested versus achieved initiation intervals.
* CLI and live debugger registrations now share handlers with MCP.
  Windows passed 20/20 command tests including discovery of 37 tools.
  See docs/COMMAND_COVERAGE.md for separate editor, DAP and campaign gaps.
* The complete StrictDoc, API and Sphinx build passed. 54/70 requirements
  have mappings. The remaining 16 and all partial statuses remain open.
* Dedicated external HDL coverage is enabled. Six Linux HDL and Docker
  tests passed. Re-run the two ExternalOptional cases with veloformal and
  nextpnr-himbaechel available. iCE40 evidence does not qualify Gowin.
* The excluded Windows Z80Tests class passed 26/26 in a separate run.
  Preserve the filter and separate coverage scope for future comparisons.

## Historical integrated checkout review — 2026-12-13

Integrated commit 33adb9a merges remote 207d903 with local 76338c6. The local
SCHED-AUTO-001 / SCHED-012 requirement is preserved as future. Standalone modulo
scheduling, cross-state resource binding, and scalar-expression pipelines are
implemented foundations. Integration through a normal compiler entry point
with automatic alias/hazard discovery and the specified memory/resource/stall
acceptance evidence remains open.

The current source includes multi-clock RTL, canonical IR serialization and an
RTL-to-Core bridge, X/Z simulation and width policies, a gate-level backend,
Roslyn generators/analyzer, a unified debug service and CLI, and ten MCP
registrations. See docs/COMMAND_COVERAGE.md for the reviewed surface inventory
and docs/verification/integrated-qualification-2026-12-13.json for this run's
actual results and exclusions.

Use .NET 10 and separate Windows/Linux artifact directories. Ordinary builds,
tests and documentation jobs use OS-managed memory and paging. Historical
memory-cap instructions below are superseded. Mutation testing retains runaway
monitoring. Keep GitHub Actions disabled. Historical push authorizations below
do not apply to a new task.

Fresh qualification: Windows managed 556/556; Linux native-enabled unit scope
570/570; command tests 19/19 and documentation tests 4/4 on both platforms;
external HDL tests 5/5 on Linux. Final startup regressions passed 7/7 on each
platform after the broad runs. The unit filter excludes `Z80Tests`; Windows
also excludes `Tier=ExternalHdl`. See the evidence JSON for exact scopes,
coverage, retained initial failures, tool versions, artifacts and commands.

The full documentation campaign timed out during StrictDoc HTML export; API
compilation and Sphinx were not reached. Real JSON export and the production
trace validator passed separately. Do not report a qualified complete site.
Reuse the installed documentation venv, not the default global Python.

Highest-value next tasks:
1. Integrate automatic memory-aware HLS scheduling through the normal compiler
   with independent alias, latency, stall and lowerer checks (SCHED-AUTO-001).
2. Complete shared typed-command/MCP coverage for the newer CLI/live/debug APIs.
3. Diagnose the full StrictDoc HTML export timeout and qualify the complete site.
4. Add coverage collection to the dedicated external-HDL project and qualify
   optional formal/container/board flows without enabling CI.
5. Run and reconcile the excluded historical Z80Tests class as a separate,
   retained full qualification campaign.

The remaining sections are historical handoffs. Their test counts and
implementation status describe their named revisions.

## Historical continuation verified (2026-10-27)

## Current continuation: work packages 4–6

Baseline: clean main at 5179ddf. WP-04 is committed as 04689d3 and WP-05 as
8fc8062. WP-04 adds a test-only Z80dotNet 1.1.0 continuous-program oracle with
qualified flag/interrupt limitations. WP-05 adds a bounded deterministic static
dependency/resource planner and a real two-bank/shared-multiplier example.
WP-06 adds strict bounded AXI-Lite/Stream monitors and shared independent queue/
byte-register campaigns reused by tests, HDL replay and SharpFuzz. See the
[current execution report](docs/WORK_PACKAGES_4_6.md) for fresh results and limits.

Final managed regressions pass 260/260 on Windows and Linux. Eleven designs pass
Icarus/Verilator and five pass generic Yosys checks; the new AXI checkers have
100% measured managed line/branch coverage. The original expensive Z80Tests
suite is excluded from this fresh gate; its earlier qualification below remains
historical. The shared replay helper accepts Core components so the Z80 demo
keeps its Core-only dependency boundary. Current source hashes and exact scopes
are retained in `docs/verification/work-packages-4-6-2026-10-27.json`.

Packages 7–10 remain backlog. In particular, the planner requires declared alias
dependencies and one-edge operations; protocol checks do not prove liveness;
the CPU reference does not qualify arbitrary IM0 injection, WZ/Q or pin timing.
Use `tools/run-workpackages-linux.sh wp456` to isolate current Linux test evidence.
Keep CI disabled; this continuation authorizes a normal final push only after
the package checks. Preserve unknown changes and keep Linux outputs native.

## Previous continuation: work packages 1–3

Baseline was clean main at 6b91749. Z80 indexed, ED/I/O and interrupt additions
are committed as 5ec0c1c, 42d96a0 and 7a4c975; qualification is 6b6863c.
The existing instruction-level core now includes base/CB/DD/FD/ED, IM0/1/2,
edge-pending NMI, EI/HALT behavior, RETN/RETI and 16-bit port transactions.
Windows/Linux full suites pass 233/233, with Icarus/Verilator and mapped iCE40
replay passing 56,514 edges. Six stalled-request assertions pass two-state
temporal induction with a failing negative control. See
[scope and exact evidence](docs/Z80_COMPLETION_2026-10-27.md).
T-state/pin timing, internal WZ/Q flag effects, exhaustive ISA/ZEXALL/CP-M and
physical FPGA timing remain unqualified; do not infer them from the results.

The [ten work packages](docs/WORK_PACKAGES_2026-10-27.md) include library rationales;
1–3 are completed within their stated scopes. WP-02 (`1aee8b3`) adds source-aware structured compiler
rejections using the existing BCL PDB reader. WP-03 adds deterministic instruction
graphs via QuikGraph 2.5.0 (MS-PL), isolated behind HLS result types (`5937579`). All
24 managed projects build. The integrated
Windows/Linux non-Z80 suites pass 226/226. Eight scheduled designs pass both HDL
simulators. Diagnostic mutations kill 22/26 and graph mutations 41/42 testable
mutants; survivors and bounded fuzz scope remain explicit in the
[completion report](docs/WORK_PACKAGES_COMPLETION_2026-10-27.md).
Never combine differing coverage scopes as if equivalent.
At that checkpoint packages 4–10 remained backlog; the newer continuation above
supersedes the status of packages 4–6 only.

Use .NET 10 (`global.json`), checked directories and separate native Linux outputs.
To avoid local paging-file exhaustion, serialize builds, use processor count 2,
disable MSBuild node reuse/shared compilation, and run mutation concurrency 1.
Run StrictDoc export with `--no-parallelization` on this Windows installation.
GitHub Actions remains disabled. This task authorizes a normal final push;
never enable/dispatch workflows or force-push.

## Historical initial Z80 test design

The following records the earlier 87dcd71 scope, superseded above.

Implementation 87dcd71 adds examples/Z80: a synthesizable scheduled base/CB subset,
generated Verilog, 840 pinned independent vectors and a multi-instruction program.
Fresh full suites pass 223/223 on Windows and Linux. Both HDL simulators pass
11,548 replay edges; generic Yosys checks pass. Six focused ALU mutations are killed.
Coverage is 61.57% line / 49.01% branch across the recorded managed scope; the Z80
elaborator is fully covered but that does not establish ISA/toggle coverage.
[Report and limitations](docs/Z80_TEST_DESIGN_2026-10-27.md) and
[reproduction/interface](examples/Z80/README.md) describe that initial evidence;
the interface documentation now reflects the completed additions.
DD/FD/ED, interrupts, I/O, DI/EI, EX(SP),HL and SLL were absent at 87dcd71 and
have since been added. Physical timing remains outside scope.
No complete Z80/CP-M/FPGA compatibility claim. The earlier continuation below is
historical evidence, preserved for source-map/compiler work.

## Previous compiler continuation

Latest continuation began at f116697. Scheduled CIL supports 32-bit shl/shr/shr.un
with CLR-compatible count masking and explicit arithmetic/logical right shifts.
Matched sidecar/embedded Portable PDBs map actual scheduler encodings to source
spans; hidden/unmapped states stay null. No new production NuGet dependency.

Fresh results: 207/207 xUnit tests on Windows and isolated Linux; eight designs
pass Icarus and Verilator; both shift designs pass generic Yosys checks. Managed
coverage is 61.53% line / 48.86% branch. Focused mutation is 88.89% with five
survivors, six uncovered and two timeouts retained. Fixed-seed raw-CIL fuzzing:
4486 executions in 60 seconds, no saved crashes/hangs. Legacy regression,
StrictDoc and layering checks pass. No new physical or performance claim.

[Current report](docs/CONTINUATION_SHIFTS_AND_SYMBOLS.md) provides scope, limitations,
commits, commands and evidence links. [Previous report](docs/FOLLOWUP_2026-10-27.md)
contains historical arithmetic, memory and target-mapping evidence; do not treat
those historical numbers as fresh results. [Library decisions](docs/LIBRARY_FIT_2026-10-27.md)
remain applicable, including deferred candidates.

Prioritize source-aware diagnostics, checked/narrow CIL, remaining symbol-reader
qualification, iterative/cross-kernel scheduling and expanded memory/target checks.
Calls, checked arithmetic, division, packed ports, exception handlers, true multiport
RAM and multiclock Core remain unsupported or unqualified. State/source maps do
not describe every optimized wire. No formal or physical FPGA readiness claim.

GitHub Actions is explicitly disabled by the user: do not enable or dispatch it.
The current task authorizes local commits and a push after final tests. Preserve
unknown changes; never force-push. Keep native Linux outputs separate from Windows.

## Packages 7–10 continuation (2026-10-27)

Start from the current checkout and read docs/WORK_PACKAGES_7_10.md, the baseline
report docs/SIMULATOR_BASELINES_2026-10-27.md and the real StrictDoc specifications.
Do not restart old iteration quotas. Actions remains disabled; no automatic CI.
This task authorizes one normal push after the final verified documentation commit.

Implemented: retained cancellable HDL execution (BCL), bounded native Z3 QF_BV
checks with independent replay, typed-effect hazard regions and actual iterative
multipliers. WP-09 establishes eight JIT/AOT measurements and an isolated workload
library; no simulator algorithm optimization is claimed. WP-10 is an opt-in
managed Sphinx/compiler-XML/StrictDoc driver; output must be outside the repository.

Fresh gates: 35 managed projects compile on Windows with warning-sensitive
analyzers; 288 fast tests and 52 native Z3 tests pass on each OS; four documentation
tests pass per OS; four workload tests pass on Windows; the patched local Docker/
Icarus forty-cycle fixture passes on Linux. Twelve scheduled designs pass Icarus/
Verilator, six generic Yosys checks pass, and 44 native Z3/Yosys equivalence cases
retain counterexamples. Root regression assertions and focused coverage/mutation/
fuzz scopes are in the report. Full historical Z80 vector tests were not rerun.

Reproduce with checked directories using tools/run-workpackages-linux.sh,
tools/run-verification-linux.sh (matching pinned Z3 native assets),
tools/run-equivalence-linux.sh, tools/run-scheduled-rtl.sh and, after local jobs
finish, tools/run-simulator-baselines-linux.sh. Documentation commands and private
Python dependencies are in docs/ENGINEERING_BUILD.md. No FPGA timing, full-ISA,
sequential-proof, full API-comment or general Native AOT launcher claim is implied.

Current policy: Native AOT is deferred. Use ordinary .NET 10/JIT for development.
The controlled benchmark script now defaults to four JIT cases; native comparison
requires an explicit --include-native-aot opt-in. Historical results remain valid
for their recorded scope. Continue compiler correctness and HDL verification first.

Previous continuation (2659a0b) added unchecked conv.i1/u1/i2/u2 on the scheduled 32-bit CIL
stack and an explicit HLS SignExtend value. At that revision narrow locals/ports and checked/wide/
floating/native conversions rejected. Read docs/CONTINUATION_JIT_NARROW_2026-10-27.md
and docs/JIT_AND_NARROW_CIL.sdoc for acceptance, actual results and limitations.
Fresh scope: 296 fast and 60 native Z3 tests per OS, five added HDL designs,
retained conversion witnesses, focused mutation and a finite fuzz campaign.
Native AOT stays deferred; preserve CI-off policy and existing history.

Active continuation: narrow storage/ports and checked conversions. See docs/CONTINUATION_STORAGE_CHECKED_2026-10-27.md and docs/NARROW_STORAGE_CHECKED.sdoc. Native AOT deferred; CI disabled.

Implementation now supports declared narrow scalar locals/ports and twelve checked 8/16/32-bit conversions. Overflow diagnostics park done/fault/conversion_overflow/fault_il and suppress later effects while retaining earlier RAM writes. Current evidence: 319 fast + 62 native tests per OS, 31 strengthened focused cases per OS, 12 HDL designs and finite fuzzing. Read the storage/checked report for exact coverage, mutation scope, native witnesses and outstanding requirements. CI off; Native AOT deferred.

Typed-stack/array-alias continuation (2026-10-28): first local commit 1776884 validates categories and variable indexes. Current work adds flow-sensitive null/bound local aliases for one immutable RAM and explicit one-bit tags. Native lengths require conv.i4/u4 before integer use. See docs/CONTINUATION_TYPED_ALIASES_2026-10-28.md and docs/TYPED_STACK_ALIASES.sdoc. Preserve conservative branch-refinement limitations, CI off, Native AOT deferred. Full evidence will be finalized after local gates.

Final typed/alias implementation: 373 fast + 62 native verifier regression tests per OS; two HDL designs (527 replay edges) through Icarus/Verilator/Yosys; 574 AFL++ executions, no saved crashes/hangs. Typed validator coverage 100% line / 97.97% branch. Mutation scopes and remaining seven test gaps are explicit in docs/verification/typed-alias-mutation.json; no combined full rerun score claimed. Preserve all raw local artifacts and the bounded/null-refinement limitations. See current continuation report for commands and library rationale.

Scheduled RAM continuation (2026-10-28): null guards refine directly tested
reference locals, with dependent facts invalidated on assignment. Up to eight
immutable uint[] parameters bind distinct physical RAMs; local aliases carry
origin tags through joins. `SequentialOptions.MemoryDepths` and `InitialMemories`
use original parameter indexes. Caller object identity across parameter bindings
is outside this hardware contract. See
[the refined RAM report](docs/CONTINUATION_REFINED_RAM_2026-10-28.md) and
[the runnable example](examples/ScheduledMultiRam.cs). CI remains off; Native AOT
is deferred. Earlier single-origin limitations describe historical revisions.

Final refined-RAM continuation: 396 fast + 62 native verifier + four documentation
parser tests pass on each OS. Guarded multi-RAM replay: 183 edges per Icarus and
Verilator, Yosys generic synthesis pass. Fuzz: 1,474 executions / 60 seconds, fixed
seed 261026, no saved crashes/hangs. Original seven mutations all killed. Separate
new helper campaign: 37 killed, nine timeout, 16 survived (reviewed/open in
 docs/verification/refined-ram-mutation.json). See the refined RAM report for exact
coverage, remaining test gaps, bounded static binding contract and reproduction.
Do not mistake source-reviewed redundant survivors for formal equivalence proof.

Five-package continuation: copied-local guards now use intersected equality
relations, and `SequentialOptions.RamAliases` explicitly binds parameters to a
canonical RAM (chains allowed, cycles/conflicting metadata rejected). The new
`MemoryTransitionEquivalence` API proves only its bounded one-edge RAM/output
profile, with original-Core-replayed witnesses. Reset/collision qualification
includes independent HDL replay, a three-step Yosys SAT reference/counterexample
and xc7 resource mapping. Device placement/routing/timing remain unverified.
See docs/FIVE_PACKAGE_COMPLETION_2026-10-28.md for exact gates, scopes and remaining
limits. CI remains disabled; Native AOT is deferred.
