# Amaranth-Style Multi-Clock RTL, Dafny Proofs, VeloFormal, and iCE40 Bitstreams

SharpHDL provides a zero-dependency, Amaranth-inspired multi-clock RTL layer in `SharpHDL.Core.Rtl`, paired with a Roslyn source generator (`SharpHDL.Generators`), Yosys RTLIL / Verilog / VeloFormal `.vfc` emitters (`SharpHDL.RTL`), a 64-bit Expression-tree JIT multi-clock simulator (`SharpHDL.Simulation`), and railway-verified iCE40 bitstream & VeloFormal runners exposed through both .NET APIs and MCP (`SharpHDL.Tooling`, `SharpHDL.Mcp`).

## Architecture and Modules

| Layer | Files | Responsibility |
|---|---|---|
| `SharpHDL.Core` (`SharpHDL.Core.Rtl`) | `Shape.cs`, `Value.cs`, `ClockDomain.cs`, `RtlModule.cs`, `Wiring.cs`, `MemoryAndCdc.cs`, `Fifo.cs`, `Stream.cs`, `ArbiterAndReset.cs`, `Attributes.cs`, `Platform.cs`, `Fragment.cs` | `Shape`/`StructLayout`, `Value`/`RtlSignal` with C# `Range` slicing (`v[0..8]`), explicit `ClockDomain`s (`DomainRenamer`, `ResetInserter`, `EnableInserter`), latch-free `If`/`Switch`/`Fsm` lowering, `Component`/`Signature`/`Wiring.Connect`, multi-port `RtlMemory`, `FFSynchronizer`, `ResetSynchronizer`, `RoundRobinArbiter`, `SyncFifo`, `AsyncFifo`, `StreamSkidBuffer`/`StreamSyncFifo`/`StreamAsyncFifo`, `[RtlStruct]`/`[RtlSignature]` attributes, `GoBoardPlatform` (HX1K VQ100, 25 MHz) & `IceBreakerPlatform` (UP5K SG48, 12 MHz) |
| `SharpHDL.Generators` | `RtlSourceGenerator.cs` | Roslyn `IIncrementalGenerator` (`netstandard2.0` analyzer) emitting strongly typed bit-packed `[RtlStruct]` views (`Shape`, `View`, `Pack`) and `[RtlSignature]` flippable `InterfaceObject` wrappers with implicit `Wiring.Connect` compatibility |
| `SharpHDL.RTL` | `RtlilEmitter.cs`, `MultiDomainVerilogEmitter.cs`, `VeloFormalContractEmitter.cs` | Hierarchical Yosys RTLIL (`$sdff`/`$adff`/`$dff`, `$mem_v2`, `$assert`/`$assume`/`$cover`, blackbox `Instance`, submodules), multi-clock Verilog, and VeloFormal `.vfc` v1.0 formal contracts |
| `SharpHDL.Simulation` | `AsyncRtlSimulator.cs`, `CompiledRtlKernel.cs` | Deterministic single-threaded multi-clock `async Task` simulator with derived clock propagation, immediate async reset, runtime `Assert` checking, hierarchical VCD export, and opt-in unboxed 64-bit Expression-tree DAG JIT (`compiled: true`) |
| `SharpHDL.Tooling` & `SharpHDL.Mcp` | `Ice40BitstreamRunner.cs`, `VeloFormalRunner.cs`, `Program.cs` | Railway commands for `yosys synth_ice40` → `nextpnr-ice40` → `icepack` (`sharphdl_rtl_ice40_build`) and `veloformal` (`sharphdl_formal_veloformal`) with preflight validation, cancellation, and retained evidence |
| `tests/dafny` | `AsyncFifo.dfy`, `StreamSkidBuffer.dfy`, `RoundRobinArbiter.dfy`, `async-fifo/`, `check-async-fifo.sh` | Machine-verified Dafny 4.11.0 proofs and verified `AsyncFifo` hardware AST emitter |

All subsystem references preserve the existing acyclic layering enforced by `tests/check-project-layers.py`; `SharpHDL.Core` remains completely dependency-free (no Dafny or Roslyn runtime in production assemblies).

## Dafny Proof-Carrying Hardware Library

1. **`tests/dafny/AsyncFifo.dfy` (`59 verified, 0 errors`, 0 `assume`s):**
   - Verified hardware AST emitter (`EmitBinToGray`, `EmitEmptyExpr`, `EmitFullExpr`) proving bit-vector equivalence to Gray encoding, exact empty detection, and Cummings' top-two-bit-inverted Gray full condition for every power-of-two depth $N = 2^{W-1}$ ($W \ge 2$). `tests/dafny/async-fifo/Program.cs` lowers the compiled Dafny ASTs directly into `SharpHDL.Core.Rtl.FifoHwExpr` → `AsyncFifo` → RTLIL and Verilog.
   - CDC refinement oracle proving `WriteStep`, `ReadStep`, `AdvanceRSyncStep`, and `AdvanceWSyncStep` preserve `ValidFifo` under arbitrary synchronizer lag.
2. **`tests/dafny/StreamSkidBuffer.dfy` + `tests/dafny/RoundRobinArbiter.dfy` (`22 verified, 0 errors`, 0 `assume`s):**
   - `StreamSkidBuffer.dfy` proves FIFO queue refinement (`ValidSkid`), registered-ready backpressure stability (stalled valid outputs never drop or mutate payload), and zero-loss elastic buffering.
   - `RoundRobinArbiter.dfy` proves request validity (`grant => req`), one-hot mutual exclusion, work conservation (`|req| <=> grant_valid`), and starvation-free round-robin rotation.

## VeloFormal Integration (`.vfc` v1.0)

`VeloFormalContractEmitter` emits VeloFormal Contract DSL (`.vfc` v1.0) specs directly from `RtlDesign.AllFormalChecks` (`EmitFromDesign`) as well as standard-library contracts for `RoundRobinArbiter`, `SyncFifo`, `StreamSkidBuffer`, and `AsyncFifo` Gray-code pointers. `VeloFormalRunner` executes `veloformal` (`contract`, `prove`, `bmc`, `cdc`, `autocheck`, `cover`) with railway boundary validation and retained `stdout.bin`/`stderr.bin`/`manifest.json` evidence.

## Executed Local Verification (2026-11-23)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0, Z3 4.8.12, Yosys 0.33, nextpnr-ice40 0.6, fpga-icestorm (`icepack`), Icarus Verilog 12.0, VeloFormal 0.1.0.

```sh
python3 tests/check-project-layers.py
VELOFORMAL_BIN=/path/to/veloformal dotnet test tests/SharpHDL.UnitTests/SharpHDL.UnitTests.csproj -c Release --filter "FullyQualifiedName!~Z80"
dotnet test tests/SharpHDL.CommandTests/SharpHDL.CommandTests.csproj -c Release --filter "FullyQualifiedName!~Qualification_tool_retains_real_solver_results_and_completion"
bash tests/dafny/check-async-fifo.sh /path/to/dafny
/path/to/dafny verify --solver-path /usr/bin/z3 --verification-time-limit 10 tests/dafny/StreamSkidBuffer.dfy tests/dafny/RoundRobinArbiter.dfy
```

### Observed Evidence

- **Layering check:** `PASS: subsystem references obey allowed layering; no project dependency cycles`
- **Unit & documentation suites:** **461 passed, 0 failed** in non-Z80 `SharpHDL.UnitTests` (including all 14 `AmaranthRtlTests` and all 8 `AmaranthAdvancedTests`) and **4 passed, 0 failed** in `SharpHDL.DocumentationTests`
- **Dafny proofs:** **81 verified, 0 errors** (`AsyncFifo.dfy`: 59; `StreamSkidBuffer.dfy` + `RoundRobinArbiter.dfy`: 22)
- **Dafny → SharpHDL → Yosys + Icarus Verilog (`check-async-fifo.sh`):**
  - Emitted `DafnyVerifiedAsyncFifo` RTLIL (17,564 chars) and Verilog (4,156 chars) directly from Dafny ASTs; exhaustively checked 1,360 `(w, r)` pairs across depths 2, 4, 8, 16 and 3 multi-clock regimes against Dafny's compiled oracle
  - Yosys 0.33 (`synth_ice40`): `Found and reported 0 problems.` Mapped to **186 iCE40 cells** (`88 SB_LUT4`, `64 SB_DFFE`, `30 SB_DFFSR`, `4 SB_CARRY`)
  - Icarus Verilog 12.0 (`-g2012 -Wall`): 0 warnings; `PASS: Icarus Verilog multi-clock CDC AsyncFIFO verified 64/64 bytes.`
- **Live VeloFormal 0.1.0 unbounded proofs (on SharpHDL-emitted Verilog + `.vfc` contracts):**
  - `Arb4Contract` (`RoundRobinArbiter(4)`): **`PROVED`** unbounded (PDR) — all 5 invariants + 4 lane cover witnesses (`cycle 0`)
  - `Arb4Auto` (auto-emitted via `EmitFromDesign`): **`PROVED`** unbounded (PDR)
  - `SyncFifo8Contract` (`SyncFifo(8, 8)`): **`PROVED`** unbounded (k-induction `k=1`) + `cover_reaches_full` (`cycle 8`) & `cover_reaches_nonempty` (`cycle 1`)
  - `Skid8Contract` (`StreamSkidBuffer(8)`): **`PROVED`** unbounded (k-induction `k=1`) + `cover_output_valid` (`cycle 1`) & `cover_skid_backpressure` (`cycle 2`)
  - `AsyncFifo8GrayContract` (`AsyncFifo(8, 8)`, `--multiclock`): **`PROVED`** unbounded (PDR) — `w_gray == (w_bin ^ (w_bin >> 1))` and single-bit Hamming step `((w_gray ^ prev(w_gray)) & ((w_gray ^ prev(w_gray)) - 1)) == 0`, plus `cover_w_gray_msb_wrap` (`cycle 15`)
- **Live Lattice iCE40 bitstreams (`Ice40BitstreamRunner`):**
  - **Nandland Go Board (`hx1k-vq100`, 25 MHz target, `RoundRobinArbiter` + `SyncFifo`):** `Fmax = 162.42 MHz`, `87 LUTs`, `56 DFFs`, **`32,220 bytes`** `.bin` bitstream
  - **1BitSquared iCEBreaker (`up5k-sg48`, 12 MHz target, Blinky):** `Fmax = 105.80 MHz`, `20 LUTs`, `32 DFFs`, **`104,090 bytes`** `.bin` bitstream
- **Compiled 64-bit Expression-Tree DAG JIT (`AsyncRtlSimulator(design, compiled: true)`):**
  - Bit-exact trace/checksum parity with interpreter across `RoundRobinArbiter(4)`, `AsyncFifo(8, 8)`, and `ResetSynchronizer(2)`
  - 20,000-cycle `RoundRobinArbiter(4)` benchmark: **1327.65 ms (interpreted) → 131.06 ms (compiled JIT) = 10.13× speedup** (observed 6.62×–10.31× across runs)
- **MCP + Railway Command Suite (`SharpHDL.CommandTests`):** **13 / 13** non-Z3 tests passed, verifying live stdio MCP discovery and typed validation for all 5 tools (`sharphdl_tool_run`, `sharphdl_documentation_build`, `sharphdl_equivalence_qualify`, `sharphdl_rtl_ice40_build`, `sharphdl_formal_veloformal`).

## Scope Boundaries

- Dafny and VeloFormal prove RTL/logical invariants (Gray-code unit Hamming step, Cummings full/empty equivalence, FIFO queue refinement, arbiter fairness/exclusivity, skid-buffer backpressure stability); they do **not** prove physical metastability MTBF or post-silicon board bring-up.
- `CompiledRtlKernel` accelerates designs whose signals are `<= 64` bits wide and transparently falls back to the arbitrary-width `BigInteger` interpreter when wider signals are present.
- Legacy `src/SharpHDL/` (`Module`/`Expr`) and v1 `HardwareGraph` remain intact and unmodified for backward compatibility.
