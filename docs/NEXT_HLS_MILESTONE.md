# SharpHDL next implementation milestone: stateful Core HLS

## Goal
Extend the existing CIL → Core IR → elastic RTL flow beyond stateless single-input expression graphs, without bypassing Core IR or regressing the legacy RTL backend.

## Scheduled branches and nested loops (2026-12-14)

Use `new SequentialOptions { ControlFlowBlockSize = 6, ShareIterativeMultiplier = true, Stallable = true }`
with `BuildScheduledSequential` and the Release `ControlScheduleTests.Nested`
kernel. Each enabled edge can combine up to six pure CIL operations. Branches
select the next group at runtime. RAM and exception boundaries stay serial.
One shift/add unit serves all unchecked products, charging 32 enabled
edges per call. Set `ShareIterativeShifter = true` for a single serial
shifter for shl, shr and shr.un. Each takes 1 + (count & 31) enabled edges.
Size MaxCycles for the worst path. See
[control verification](verification/control-6dbf7cb.md) for emitted RTL.
Block grouping and the serial shifter cannot combine with a counted reduction
objective. The iterative multiplier also supports the counted profile below.

## Opt-in counted reductions (2026-12-14)

Pass `new SequentialOptions { LoopInitiationInterval = 1, Stallable = true }`
to `CilCompiler.BuildScheduledSequential` with an optimized static method like
`LoopPipelineTests.Dot`. Supply physical memory depths, initial data and
parameter aliases as in that test. The compiler accepts one or two uint arrays,
optional uint start and uint count. It checks the complete instruction
sequence for a zero-initialized uint accumulator, unsigned unit-step loop,
one read at start+i (or i), optional second read at i, and optional write of
the reduced value plus 0..8 to the first address. Supported binary operations
are unchecked add, subtract, multiply, and bitwise AND, OR and XOR.
Other shapes, including unoptimized debug control flow, can be rejected.
Leave the objective unset for the existing sequential scheduler.

In the expanded loop body, the compiler schedules a graph of up to 16 binary
operations over the accumulator, induction variable, integer constants,
loop-local temporaries and RAM words. The first array read precedes the second.
Fan-out uses register taps at the consuming cycles. A temporary must be
assigned in the current iteration. A single conditional branch after all
reads may skip the update and optional store, targeting the induction
increment. See PredicatedLoopTests.Update. The comparison and data are
aligned per iteration. A false predicate still consumes its time slot.
For one RAM, a guard before the load can use the index, constants and
unchecked add/subtract or bitwise operations. It gates the physical read
and bounds check. See PredicatedLoopTests.OddRead. Accumulator-dependent
and multiply-dependent early guards are rejected.

For `PredicatedLoopTests.Matrix`, two uint loops over rows and columns
use data[row*columns+col] in a single bank. The scheduler validates both
backedges and increments and issues contiguous elements across row boundaries.
The input dimensions are captured at start. IsRectangular identifies this
profile. Pass the number of elements to ExecutionEdges, including the first
faulting access if present. Non-contiguous strides, row-dependent bounds,
multiple exits, deeper nests and general
branch predicates are outside this admission rule.

Set `ShareLoopArithmetic = true` with a loop objective and default multiply
latency for one body lane each for add, subtract and multiply as needed.
This reuses the scheduled machine's guarded arithmetic resources. The
scheduler reserves in instruction order and increases II on modulo conflicts.
For example, PredicatedLoopTests.SharedMath has three adds and two products
and issues every third enabled edge. This trades throughput for fewer body
operators. Issue predicates, addressing, store increments and control logic
remain separate. Iterative products retain their own 32-cycle reservation
when both options are enabled. No global optimum is guaranteed.

For one shared shift/add unit set `ShareIterativeMultiplier = true` with
the II target and leave LoopMultiplyLatency at 1. Up to two multiply sites
reserve 32 consecutive phases each. A skipped path still reserves capacity.
The reported II includes port conflicts, recurrences and all occupied phases.
Each result is the low 32 bits. See [verification](verification/predication-1ac0cca.md).

For dedicated units set `LoopMultiplyLatency` to 1..8 with the II target. Each multiply has
its own fully pipelined unit. Stage k handles bits floor(32k/L) through
floor(32(k+1)/L)-1 of the right operand for latency L. The aligned partial
products accumulate modulo 2^32. Other operations take one enabled edge.
For example, `LoopPipelineTests.Hash` has a loop-carried XOR followed by
a multiply. With three multiplier stages the recurrence requires II 4.
The two products in `Polynomial` are independent of the prior sum, allowing
II 1 with that same profile. Registering products changes cycle latency and
does not establish a particular physical clock frequency.

The schedule uses one clock, dedicated arithmetic and single-port synchronous
RAM. The smallest legal II for the selected stages is searched from the port
bound. The goal is an upper target. Inspect LoopSchedule.Diagnostic when it
is missed. Identical reads from one physical bank can share a word. A runtime
base can cause a later coefficient read to observe an earlier write, so those
shared-bank iterations serialize. ExecutionEdges counts enabled edges after
acceptance, excluding faults and timeout. advance freezes the whole pipeline.
An invalid access stops issue, allows preceding writes to retire and returns
zero with fault_il. Timeout aborts uncommitted effects. Reset discards tokens
and retains committed RAM. See [verification](verification/overlap-c750a47.md).

## Unified automatic scheduling follow-up (2026-12-03)

[SCHED-AUTO-001](SCHEDULED_VALIDATION.sdoc) is the authoritative **partial**
requirement, linked to product SCHED-012 and the existing SCHED-003 through
SCHED-006 goals. It requires automatic dependency discovery, memory hazards,
resource/latency-aware loop scheduling and correct stalls/reset/fault handling
through one Core lowering path. Acceptance uses RAM-backed FIR and non-FIR
read/update kernels through the public compiler, independent .NET/Core/RTL
replay, and measured throughput, synthesis resources and routed target timing.
The prior gates below are foundations, not evidence that this requirement is
complete; the newer scalar-expression RTL bridge also does not close it.
The [static loop trial](verification/handoff-2026-12-14.md) covers byte
reductions and indexed updates using a shared region scheduler.
The [dynamic CIL trial](verification/loop-followup-521b20e.md) separately
exercises runtime addresses, stalls, partial commits and fault offsets.
Direct capture removes the load wait state. Both options default to false
to preserve existing state encodings and interface shape. Advance gates the
whole machine, including acceptance and timeout counting. Reset takes priority.

Before substantial implementation, record a reuse assessment and bounded trial
of suitable existing scheduling/compiler facilities, preserving the repository's
semantic boundaries. A bounded Dafny schedule-legality check is a candidate,
not an existing proof.
GitHub Actions remains disabled; references to CI in the historical gates below
do not authorize enabling or dispatching it.

## Architectural invariants
1. Core IR is the single semantic representation for synthesis and reference simulation.
2. The HLS scheduler owns latency, initiation interval, dependencies and ready/valid stalls; RTL emitters must not independently invent scheduling.
3. Existing `Module.Verilog()` remains compatible while native `SharpHDL.RTL` is qualified against it.
4. Every generated sequential component has explicit reset semantics and retains data and validity under backpressure.
5. C# public APIs and generated source receive XML documentation comments; emitted RTL documents state and handshake behavior.

## Incremental acceptance gates
### Gate A: synchronous memory
- Represent typed, width-constrained memory read/write operations and their address/data dependencies in Core IR.
- Define read-during-write semantics, one-cycle read latency, reset policy and address bounds.
- Lower a single-port synchronous RAM kernel to an elastic pipeline with backpressure; do not silently turn a synchronous read into combinational logic.
- Test directed RAW/WAR/WAW hazards, simultaneous stall/reset, randomized input/output stalls and memory contents against a cycle-independent software reference.
- Verify native and compatibility RTL using Verilator; report Yosys memory inference separately from FPGA primitive mapping.

### Gate B: multiplier resources
- Integrate explicit latency/II/resource constraints with the existing multiplier implementations.
- Model iterative multiplier as a non-II=1 resource; schedule arbitration and backpressure correctly.
- Provide a stallable registered DSP wrapper with transaction validity preserved across reset/stalls.
- Keep target Fmax/DSP/LUT claims conditional on actual device implementation evidence.

### Gate C: simulator parity
- Run identical timestamped stimuli against Core reference, compiled .NET simulator and both RTL backends.
- Compare accepted transaction order and payloads, reset epochs and memory state.
- Add reproducible seeds and minimized failing traces to CI artifacts.

### Gate D: usability and CI
- Provide a runnable C# streaming FIR or packet-processing example using RAM and multiplication.
- Generate source provenance and XML API documentation as part of CI.
- Require Linux .NET tests and Verilator RTL replay before declaring the milestone complete; Windows/macOS remain separately qualified.

## Non-goals
- Automatic timing closure or placement without vendor tools.
- Claiming a complete C# language frontend.
- Replacing the existing simulator or legacy RTL emitter before differential parity.

## Implementation order
Start with the memory semantic model and tests (Gate A), then its Core IR lowering, then scheduling and RTL; proceed to Gate B only after both RTL paths pass the same randomized memory tests.

## Library-fit follow-up tasks (2026-10-27 UTC)

These are evaluation tasks linked to [the description/rationale review](LIBRARY_FIT_2026-10-27.md), not authorization to add every dependency. GitHub Actions remains disabled.

- **Automatic resource scheduling:** evaluate QuikGraph for dependency/SCC/topological operations and Z3 for capacity/dependency constraints. Require deterministic tie-breaking, preserved IL diagnostics and independently replayed schedules. The current explicit-state allocator keeps BCL collections.
- **Offline CIL input/provenance:** compare System.Reflection.Metadata/PEReader with Mono.Cecil on the same assemblies, Portable PDBs and malformed inputs. Prefer the existing BCL facility unless a higher-level instruction model materially reduces risk; preserve the production decoder's semantics.
- **Reproducible external-tool qualification:** reuse the existing Testcontainers project with digest-pinned images and recorded HDL tool versions. Keep local fast tests independent of Docker and fail required qualification when a tool is absent.
- **Unified managed HDL runner:** evaluate CliWrap against System.Diagnostics.Process for cancellation, timeouts, bounded output and failure propagation. Current shell orchestration does not need a new runtime dependency.
- **Stable diagnostic/HDL goldens:** trial Verify.Xunit only after normalizing source paths and unstable IDs. Keep direct assertions for simple naming contracts and retain differential simulator checks for behavior.
- **Measured simulator allocation work:** retain BenchmarkDotNet baselines and profile before changing dictionaries/snapshots. Prefer BCL facilities for any measured hot path; pool storage only if immutable snapshot ownership and deterministic behavior can be preserved and tested.
