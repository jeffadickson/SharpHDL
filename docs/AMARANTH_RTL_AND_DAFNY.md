# Amaranth-Style Multi-Clock RTL, Dafny Proofs, VeloFormal, and Tang 20K / iCE40 Bitstreams

SharpHDL provides a zero-dependency, Amaranth-inspired multi-clock RTL layer in `SharpHDL.Core.Rtl`, paired with a Roslyn source generator (`SharpHDL.Generators`), Yosys RTLIL / Verilog / VeloFormal `.vfc` emitters (`SharpHDL.RTL`), a 64-bit Expression-tree JIT multi-clock simulator (`SharpHDL.Simulation`), and railway-verified Tang 20K (Gowin GW2A-18C), iCE40, and VeloFormal runners exposed through both .NET APIs and MCP (`SharpHDL.Tooling`, `SharpHDL.Mcp`).

## Architecture and Modules

| Layer | Files | Responsibility |
|---|---|---|
| `SharpHDL.Core` (`SharpHDL.Core.Rtl`) | `Shape.cs`, `Value.cs`, `ClockDomain.cs`, `RtlModule.cs`, `Wiring.cs`, `MemoryAndCdc.cs`, `Fifo.cs`, `Stream.cs`, `ArbiterAndReset.cs`, `SoC.cs`, `Attributes.cs`, `Platform.cs`, `Fragment.cs` | `Shape`/`StructLayout`, `Value`/`RtlSignal` with C# `Range` slicing (`v[0..8]`), explicit `ClockDomain`s (`DomainRenamer`, `ResetInserter`, `EnableInserter`), latch-free `If`/`Switch`/`Fsm`, `Component`/`Signature`/`Wiring.Connect`, multi-port `RtlMemory`, `FFSynchronizer`, `ResetSynchronizer`, `RoundRobinArbiter`, `SyncFifo`, `AsyncFifo`, `StreamSkidBuffer`, `CsrRegisterBank` (`RW`/`RO`/`W1C`/`W1S`/`WO` + CSV/SystemRDL/C-header emission), `UartTx`, `Tang20KProofSoc`, `[RtlStruct]`/`[RtlSignature]` attributes, and board platforms (`TangNano20KPlatform`, `TangPrimer20KPlatform`, `GoBoardPlatform`, `IceBreakerPlatform`) |
| `SharpHDL.Generators` | `RtlSourceGenerator.cs` | Roslyn `IIncrementalGenerator` (`netstandard2.0` analyzer) emitting strongly typed bit-packed `[RtlStruct]` views (`Shape`, `View`, `Pack`) and `[RtlSignature]` flippable `InterfaceObject` wrappers with implicit `Wiring.Connect` compatibility |
| `SharpHDL.RTL` | `RtlilEmitter.cs`, `MultiDomainVerilogEmitter.cs`, `VeloFormalContractEmitter.cs` | Hierarchical Yosys RTLIL (`$sdff`/`$adff`/`$dff`, `$mem_v2`, `$assert`/`$assume`/`$cover`, blackbox `Instance`, submodules), multi-clock Verilog (IEEE 1800 self-determined width-safe), and VeloFormal `.vfc` v1.0 formal contracts |
| `SharpHDL.Simulation` | `AsyncRtlSimulator.cs`, `CompiledRtlKernel.cs` | Deterministic single-threaded multi-clock `async Task` simulator with derived clock propagation, immediate async reset, runtime `Assert` checking, hierarchical VCD export, and opt-in unboxed 64-bit Expression-tree DAG JIT (`compiled: true`) |
| `SharpHDL.Tooling` & `SharpHDL.Mcp` | `GowinBitstreamRunner.cs`, `Ice40BitstreamRunner.cs`, `VeloFormalRunner.cs`, `Program.cs` | Railway commands for Gowin Tang 20K (`yosys synth_gowin` → `nextpnr-himbaechel` → `gowin_pack`, `sharphdl_rtl_gowin_build`), iCE40 (`sharphdl_rtl_ice40_build`), and full VeloFormal (`contract`, `regcheck`, `equiv`, `autocheck`, `prove`, `bmc`, `cdc`, `cover`, `--report`, `sharphdl_formal_veloformal`) |
| `tests/dafny` | `AsyncFifo.dfy`, `StreamSkidBuffer.dfy`, `RoundRobinArbiter.dfy`, `async-fifo/`, `stdlib-check/`, `check-async-fifo.sh`, `check-stdlib.sh` | Machine-verified Dafny 4.11.0 proofs, verified `AsyncFifo` hardware AST emitter, and compiled C# oracle boundary checkers for `AsyncFifo`, `RoundRobinArbiter`, and `StreamSkidBuffer` |

All subsystem references preserve the existing acyclic layering enforced by `tests/check-project-layers.py`; `SharpHDL.Core` remains completely dependency-free (no Dafny or Roslyn runtime in production assemblies).

## Dafny Proof-Carrying Hardware Library (`89 verified, 0 errors`)

1. **`tests/dafny/AsyncFifo.dfy` (`59 verified, 0 errors`, 0 `assume`s):**
   - Verified hardware AST emitter (`EmitBinToGray`, `EmitEmptyExpr`, `EmitFullExpr`) lowered directly into `SharpHDL.Core.Rtl.FifoHwExpr` → `AsyncFifo` → RTLIL and Verilog.
   - Compiled CDC refinement oracle cross-checked against `AsyncRtlSimulator` across 1,360 `(w, r)` pairs and 3 asymmetric clock ratios (`check-async-fifo.sh`).
2. **`tests/dafny/RoundRobinArbiter.dfy` + `tests/dafny/StreamSkidBuffer.dfy` (`30 verified, 0 errors`, 0 `assume`s):**
   - Proves mutual exclusion (one-hot), request validity, work conservation, bounded starvation-freedom ($\le N - 1$ cycles), `ArbitrateMask` hardware equivalence, lossless elastic FIFO queue refinement, II=1 throughput, and backpressure stability.
   - `tests/dafny/check-stdlib.sh` compiles both specs to C# (`StdlibOracles.cs`) and exhaustively cross-checks SharpHDL's actual `RoundRobinArbiter` and `StreamSkidBuffer` RTL step-by-step in both interpreted and 64-bit JIT modes.

## VeloFormal Integration (`contract`, `regcheck`, `equiv`, `autocheck`, `--report`)

- **`contract`:** `VeloFormalContractEmitter` emits `.vfc` v1.0 contracts from `RtlDesign.AllFormalChecks` or standard-library templates, plus optional `--report <path.html>` interactive HTML sign-off dashboards with embedded SVG waveforms.
- **`regcheck`:** `CsrRegisterBank` emits matching RTL, VeloFormal `regcheck` CSV, SystemRDL 2.0 `.rdl`, and C headers from one C# definition, formally proving reset values, `RW`/`RO`/`W1C`/`W1S`/`WO` policies, bitmasks, and cross-register non-aliasing.
- **`equiv`:** Formal sequential/pipelined equivalence checking (`--latency-gold` / `--latency-gate` / `--skip-cycles`), which also caught and verified the fix for an IEEE 1800 self-determined concatenation truncation bug in `MultiDomainVerilogEmitter`.
- **`autocheck`:** Push-button formal RTL bug hunting on peripherals such as `UartTx`.

## Executed Local Verification (2026-11-28)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0, Z3 4.8.12, Yosys 0.33 & OSS CAD Suite Yosys 0.71, `nextpnr-himbaechel 0.11.1`, `gowin_pack` (Apycula), `nextpnr-ice40 0.6`, `icepack`, Icarus Verilog 12.0, VeloFormal 0.1.0.

```sh
python3 tests/check-project-layers.py
VELOFORMAL_BIN=/path/to/veloformal GOWIN_TOOLCHAIN_BIN=/path/to/oss-cad-suite/bin \
  dotnet test tests/SharpHDL.UnitTests/SharpHDL.UnitTests.csproj -c Release --filter "FullyQualifiedName!~Z80"
dotnet test tests/SharpHDL.CommandTests/SharpHDL.CommandTests.csproj -c Release --filter "FullyQualifiedName!~Qualification_tool_retains_real_solver_results_and_completion"
dotnet test tests/SharpHDL.DocumentationTests/SharpHDL.DocumentationTests.csproj -c Release
bash tests/dafny/check-async-fifo.sh /path/to/dafny
bash tests/dafny/check-stdlib.sh /path/to/dafny
```

### Observed Evidence

- **Layering check:** `PASS: subsystem references obey allowed layering; no project dependency cycles`
- **Unit & documentation suites:** **465 passed, 0 failed** in non-Z80 `SharpHDL.UnitTests` (including all 14 `AmaranthRtlTests`, 8 `AmaranthAdvancedTests`, and 4 `Tang20KAndVeloFormalSuiteTests`) and **4 passed, 0 failed** in `SharpHDL.DocumentationTests`
- **Dafny proofs & boundary checkers:** **89 verified, 0 errors** (`AsyncFifo.dfy`: 59; `RoundRobinArbiter.dfy` + `StreamSkidBuffer.dfy`: 30)
  - `check-async-fifo.sh`: emitted `DafnyVerifiedAsyncFifo` RTLIL (17,564 chars) & Verilog (4,156 chars), checked 1,360 `(w, r)` pairs + 3 multi-clock regimes, synthesized in Yosys (186 iCE40 cells, 0 problems), and simulated 64/64 bytes in Icarus Verilog 12.0 (0 warnings)
  - `check-stdlib.sh`: `PASS: Dafny-compiled RoundRobinArbiter and StreamSkidBuffer oracles match SharpHDL RTL bit-for-bit across exhaustive and randomized traces (interpreted + 64-bit JIT).`
- **Live VeloFormal 0.1.0 proofs:**
  - `contract`: `Arb4Contract` (PDR), `Arb4Auto` (PDR), `SyncFifo8Contract` (k-induction `k=1`), `Skid8Contract` (k-induction `k=1`), `AsyncFifo8GrayContract` (PDR, `--multiclock`) — all **`PROVED`** unbounded with **`REACHED`** cover witnesses
  - `regcheck` (`Tang20KCsr`): **16 / 16 PASS** (`CTRL`, `VERSION`, `IRQ_STATUS`, `IRQ_ENABLE`, `TX_KICK`, `BAUD_DIV` reset, access policy `RW`/`RO`/`W1C`/`W1S`/`WO`, and `no_alias`)
  - `equiv` (`MacGold` vs 2-stage pipelined `MacPipe2`, `--latency-gold 2`): **`EQUIVALENT (proved via k-induction k=2)`**
  - `autocheck` (`Tang20KUartTx`): **PASS** (0 bugs)
  - `--report` HTML Sign-Off Dashboard: generated **16,238 bytes** with embedded SVG waveforms
- **Live Tang 20K (Gowin GW2A-18C) bitstreams (`GowinBitstreamRunner` on `Tang20KProofSoc` — CSR + Arbiter + FIFO + SkidBuffer + UART):**
  - **Sipeed Tang Nano 20K (`GW2AR-LV18QN88C8/I7`, 27 MHz target):** **`Fmax = 244.56 MHz`**, **`206 LUTs`**, **`88 DFFs`**, **`4,618,824 bytes`** `.fs` bitstream
  - **Sipeed Tang Primer 20K (`GW2A-LV18PG256C8/I7`, 27 MHz target):** **`Fmax = 243.01 MHz`**, **`206 LUTs`**, **`88 DFFs`**, **`4,618,824 bytes`** `.fs` bitstream
- **Live Lattice iCE40 bitstreams (`Ice40BitstreamRunner`):**
  - **Nandland Go Board (`hx1k-vq100`, 25 MHz target):** `Fmax = 162.42 MHz`, `87 LUTs`, `56 DFFs`, `32,220 bytes` `.bin`
  - **1BitSquared iCEBreaker (`up5k-sg48`, 12 MHz target):** `Fmax = 105.80 MHz`, `20 LUTs`, `32 DFFs`, `104,090 bytes` `.bin`
- **Compiled 64-bit DAG JIT (`AsyncRtlSimulator(design, compiled: true)`):** bit-exact parity across `RoundRobinArbiter`, `AsyncFifo`, `ResetSynchronizer`, `CsrRegisterBank`, `UartTx`, and `StreamSkidBuffer`, with **6.62×–10.31× speedup** on 20,000-cycle arbiter benchmarks.
- **MCP + Railway Command Suite (`SharpHDL.CommandTests`):** **14 / 14** non-Z3 tests passed, verifying live stdio MCP discovery and typed validation for all **6** tools (`sharphdl_tool_run`, `sharphdl_documentation_build`, `sharphdl_equivalence_qualify`, `sharphdl_rtl_ice40_build`, `sharphdl_rtl_gowin_build`, `sharphdl_formal_veloformal`).

## Scope Boundaries

- Dafny and VeloFormal prove RTL/logical invariants and pipelined equivalence; they do **not** prove physical metastability MTBF or post-silicon board bring-up.
- On-board programming (`openFPGALoader -b tangnano20k` / `-b tangprimer20k`) requires a physically attached Tang 20K board on the host computer.
- `CompiledRtlKernel` accelerates designs whose signals are `<= 64` bits wide and transparently falls back to the arbitrary-width `BigInteger` interpreter when wider signals are present.
- Legacy `src/SharpHDL/` (`Module`/`Expr`) and v1 `HardwareGraph` remain intact and unmodified for backward compatibility.
