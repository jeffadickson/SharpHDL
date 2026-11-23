# Amaranth-Style Multi-Clock RTL and Dafny-Verified AsyncFIFO

This slice adds a zero-dependency, Amaranth-inspired multi-clock RTL layer inside `SharpHDL.Core.Rtl`, paired with native Yosys RTLIL and multi-domain Verilog emitters in `SharpHDL.RTL`, an `async`/`await` multi-clock simulator in `SharpHDL.Simulation`, and a machine-verified Dafny 4.11.0 proof + hardware AST emitter for a Gray-coded `AsyncFifo`.

## Architecture and Modules

| Layer | Files | Responsibility |
|---|---|---|
| `SharpHDL.Core` (`SharpHDL.Core.Rtl`) | `Shape.cs`, `Value.cs`, `ClockDomain.cs`, `RtlModule.cs`, `Wiring.cs`, `MemoryAndCdc.cs`, `Fifo.cs`, `Stream.cs`, `Platform.cs`, `Fragment.cs` | `Shape`/`StructLayout`, `Value`/`RtlSignal` with C# `Range` slicing (`v[0..8]`), explicit `ClockDomain`s (`DomainRenamer`, `ResetInserter`, `EnableInserter`), latch-free `If`/`Switch`/`Fsm` lowering, `Component`/`Signature`/`Wiring.Connect`, multi-port `RtlMemory`, `FFSynchronizer`, `SyncFifo`, `AsyncFifo`, `StreamSignature`/`StreamSkidBuffer`/`StreamSyncFifo`/`StreamAsyncFifo`, and `BoardPlatform`/`GoBoardPlatform` |
| `SharpHDL.RTL` | `RtlilEmitter.cs`, `MultiDomainVerilogEmitter.cs` | Hierarchical Yosys RTLIL (`$sdff`/`$adff`/`$dff`, `$mem_v2`, `$assert`/`$assume`/`$cover`, blackbox `Instance`, submodules) and multi-clock synthesizable Verilog |
| `SharpHDL.Simulation` | `AsyncRtlSimulator.cs` | Deterministic single-threaded multi-clock `async Task` testbench simulator with delta-settled comb, immediate async reset, runtime `Assert` checking, and hierarchical VCD export |
| `tests/dafny` | `AsyncFifo.dfy`, `async-fifo/`, `check-async-fifo.sh` | Parametric Dafny 4.11.0 proof and `HwExpr` emitter for Gray-code bijection, unit Hamming distance, Cummings full/empty equivalence, and stale-pointer CDC queue refinement |

All subsystem references preserve the existing acyclic layering verified by `tests/check-project-layers.py`; `SharpHDL.Core` remains dependency-free (no Dafny runtime in production assemblies).

## Dafny-Verified AsyncFIFO Pipeline

`tests/dafny/AsyncFifo.dfy` combines two complementary verification roles for every power-of-two depth $N = 2^{W-1}$ ($W \ge 2$):

1. **Verified hardware AST emitter:** Dafny emits `HwExpr` trees (`EmitBinToGray`, `EmitEmptyExpr`, `EmitFullExpr`) and proves that their bit-vector evaluation equals Gray encoding, exact empty detection, and Cummings' top-two-bit-inverted Gray full condition. `tests/dafny/async-fifo/Program.cs` translates those compiled Dafny ASTs directly into `SharpHDL.Core.Rtl.FifoHwExpr` → `AsyncFifo` → RTLIL and Verilog.
2. **CDC refinement oracle:** Dafny proves that `WriteStep`, `ReadStep`, `AdvanceRSyncStep`, and `AdvanceWSyncStep` preserve `ValidFifo` (no overflow, no underflow, exact FIFO queue refinement) under arbitrary synchronizer lag. The .NET boundary check cross-checks `AsyncRtlSimulator` across asymmetric clock ratios against Dafny's compiled `AsyncFifoState`.

## Executed Local Verification (2026-11-23)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0, Z3 4.8.12, Yosys 0.33, Icarus Verilog 12.0.

```sh
python3 tests/check-project-layers.py
dotnet test tests/SharpHDL.UnitTests/SharpHDL.UnitTests.csproj -c Release --filter "FullyQualifiedName!~Z80"
bash tests/dafny/check-async-fifo.sh /path/to/dafny
```

Observed results:
- **Layering check:** `PASS: subsystem references obey allowed layering; no project dependency cycles`
- **Unit suite (non-Z80 fast regression):** **453 passed, 0 failed, 0 skipped** (including all **14 / 14** tests in `AmaranthRtlTests`)
- **Dafny verification:** `59 verified, 0 errors` (0 `assume`s)
- **.NET Dafny boundary harness:** emitted `DafnyVerifiedAsyncFifo` RTLIL (17,564 chars) and Verilog (4,156 chars) directly from Dafny's ASTs, exhaustively checked 1,360 `(w, r)` pointer pairs (depths 2, 4, 8, 16), and verified 3 multi-clock CDC simulation regimes (`10ns/34ns`, `34ns/10ns`, `10ns/10ns` phase-offset) against Dafny's compiled oracle
- **Yosys 0.33 (`read_rtlil`, `hierarchy -check`, `proc`, `check -assert`, `synth_ice40`, `stat`):** `Found and reported 0 problems.` Mapped `DafnyVerifiedAsyncFifo` (8-bit × 8-deep) to **186 iCE40 cells** (`88 SB_LUT4`, `64 SB_DFFE`, `30 SB_DFFSR`, `4 SB_CARRY`)
- **Icarus Verilog 12.0 (`iverilog -g2012 -Wall` + `vvp`):** 0 warnings; `PASS: Icarus Verilog multi-clock CDC AsyncFIFO verified 64/64 bytes.`

## Scope Boundaries

- Dafny proves the logical/RTL Gray-code equations, unit Hamming distance, and abstract CDC-lag queue refinement; it does **not** prove physical metastability MTBF, place-and-route timing closure, or silicon bring-up.
- `AsyncRtlSimulator` currently interprets the topologically sorted `Value` AST (two-state); JIT acceleration for multi-clock designs and `nextpnr` bitstream execution remain follow-on tasks.
- Legacy `src/SharpHDL/` (`Module`/`Expr`) and v1 `HardwareGraph` remain intact and unmodified for backward compatibility.
