# Amaranth-Style Multi-Clock RTL, SharpRV32 Tang 20K SoC, Dafny Proofs, and VeloFormal

SharpHDL provides a zero-dependency, Amaranth-inspired multi-clock RTL layer in `SharpHDL.Core.Rtl`, paired with a Roslyn source generator & compile-time diagnostic analyzer (`SharpHDL.Generators`), behavioral C# expression-to-RTL pipelining (`SharpHDL.HLS.CilToRtlBridge`), Yosys RTLIL / IEEE-1800-safe Verilog / VeloFormal `.vfc` emitters (`SharpHDL.RTL`), a 64-bit Expression-tree JIT multi-clock simulator (`SharpHDL.Simulation`), and railway-verified Tang 20K (Gowin GW2A-18C), iCE40, Verilator, and VeloFormal runners exposed through both a unified CLI (`tools/SharpHDL.Cli`) and MCP (`tools/SharpHDL.Mcp`).

## Architecture and Modules

| Layer | Files | Responsibility |
|---|---|---|
| `SharpHDL.Core` (`SharpHDL.Core.Rtl`) | `Shape.cs`, `Value.cs`, `ClockDomain.cs`, `RtlModule.cs`, `Wiring.cs`, `MemoryAndCdc.cs`, `Fifo.cs`, `Stream.cs`, `ArbiterAndReset.cs`, `SoC.cs`, `Peripherals.cs`, `Wishbone.cs`, `Rv32iCore.cs`, `Axi4Master.cs`, `StreamDataflow.cs`, `MemoryTransforms.cs`, `DspKernels.cs`, `RtlBlackboxManifest.cs`, `SharedFloatUnit.cs`, `Attributes.cs`, `Platform.cs`, `Fragment.cs`, `GateNetlist.cs`, `HardwareGraphSerializer.cs`, `FixedPointAndVectors.cs`, `DualPortMemory.cs`, `MatrixMultiplyKernel.cs`, `RtlToCoreGraphBridge.cs` | `Shape`/`StructLayout`, DAG-preserving `Value`/`RtlSignal`, explicit `ClockDomain`s, latch-free `If`/`Switch`/`Fsm`, `Component`/`Signature`/`Wiring.Connect`, `RtlMemory`, `ReshapedMemory` (`Cyclic`/`Block`), `StencilLineBuffer2D`, `TrueDualPortMemory` (`ReadBeforeWrite`/`WriteFirst`/`NoChange`, per-byte `we`), `FFSynchronizer`, `ResetSynchronizer`, `RoundRobinArbiter`, `SyncFifo`, `AsyncFifo`, `StreamSkidBuffer`, `StreamSplit`/`StreamMerge`/`StreamOfBlocks`, `Axi4BurstMaster`/`Axi4BurstSplitterRtl`/`Axi4SlaveMemory` (4 KiB split, write coalescing, snoop-coherent prefetch), `RateDrivenFir`, `InPlaceRadix2Fft`, `MatrixMultiplyKernel`/`MatrixMultiplyReference`, `SharedIeee754Unit`/`SharedFloatArbiter`, `FixedPointFormat`/`FixedPointValue`/`RtlVector`, `RtlBlackboxManifest`/`BlackboxReferenceComponent`, `CsrRegisterBank` (`RW`/`RO`/`W1C`/`W1S`/`WO`), `UartTx`, `UartRx`, `SpiMaster`, `Ws2812Driver`, `GowinRpll`, `WishboneDecoder`, `Rv32iCore` (`SharpRV32`) + `Rv32iAsm`, `Tang20KProofSoc`, `Tang20KRv32Soc`, `[RtlStruct]`/`[RtlSignature]`/`[RtlCsrBank]`/`[RtlUnion]` attributes, canonical schema v1 `HardwareGraphSerializer` + SHA-256, `RtlToCoreGraphBridge`, board platforms, and structural AIG `GateNetlist` lowering (`PAR-005`, analytical pre-route `GateMetrics`) |
| `SharpHDL.HLS` | `CilToRtlBridge.cs`, `HlsExpressionOptimizer.cs`, `ModuloLoopScheduler.cs`, `CrossStateResourceBinder.cs`, `HlsRomFolder.cs`, `RateDrivenFirPlanner.cs`, `HlsElasticCompiler.cs` | Associative expression balancing (`O(N) -> O(log N)`) and loop-carried recurrence reassociation (`CilToRtlBridge` + `HlsElasticCompiler`), cyclic modulo loop scheduling (`II` vs. depth, induction-indexed local register array independence, speculative-exit safety, `HLS_II_RES`/`HLS_II_REC`/`HLS_II_EXIT` diagnostics, `LowerReductionLoopToRtl`), cross-state DSP multiplier binding & pre-registration budgeting, synthesis-time SHA-256 ROM folding, and rate-driven FIR symmetry/MAC planning |
| `SharpHDL.Generators` | `RtlSourceGenerator.cs`, `RtlStaticAnalyzer.cs` | Roslyn `IIncrementalGenerator` (`netstandard2.0` analyzer) generating typed `[RtlStruct]`, `[RtlSignature]`, `[RtlCsrBank]`, and `[RtlUnion]` wrappers with reversible `FieldDescriptors`/`VariantDescriptors` metadata (`SHDL001`–`SHDL004`) plus compile-time static checks (`SHDL101`–`SHDL105`: CDC domain mixing, silent width truncation, multi-domain drivers, `UnsafeCrossUnchecked`, out-of-range widths) |
| `SharpHDL.RTL` | `RtlilEmitter.cs`, `MultiDomainVerilogEmitter.cs`, `CoreVerilogEmitter.cs`, `VerilogNameSanitizer.cs`, `C99ModelEmitter.cs`, `VeloFormalContractEmitter.cs`, `GateNetlistEmitter.cs` | Hierarchical Yosys RTLIL (`$sdff`/`$adff`/`$dff`, `$mem_v2`, `$assert`/`$assume`/`$cover`, blackbox `Instance`, submodules), IEEE 1364/1800 keyword-sanitized multi-clock Verilog (`<name>_r` + signed wire declarations), Core IR `CoreVerilogEmitter`, portable C99 `_init`/`_eval`/`_step` reference model emitter, VeloFormal `.vfc` v1.0 formal contracts, and AIG structural Verilog + hierarchical & gate-cone Graphviz DOT/pure-C# SVG exporters (`PAR-005`, `PAR-012`, `VIZ-005`) |
| `SharpHDL` + `SharpHDL.Simulation` | `AsyncRtlSimulator.cs`, `CompiledRtlKernel.cs`, `FourStateRtlKernel.cs`, `PortableSimulatorSnapshot.cs`, `RtlDebugSession.cs`, `DataflowDeadlockAnalyzer.cs`, `GateLevelSimulator.cs`, `GateEquivalenceChecker.cs`, `PipelineDataflowExporter.cs`, `SimulatorDebugExtensions.cs` | Deterministic multi-clock `async Task` simulator, branchless 64-bit Expression-tree DAG JIT (`compiled: true`), IEEE 1364 4-state `0/1/X/Z` kernel (64-bit + arbitrary-width fallback + explicit `FourStateWidthPolicy`), `PortableSimulatorSnapshot` (SHA-256 design identity + `0/1/X/Z` planes + RAM images), unified `RtlDebugSession`, `PipelineDataflowSession` (Portable PDB spans, stall/token trace, SVG), cycle-accurate & 64-way AIG `GateLevelSimulator`, and zero-dependency CDCL SAT `GateEquivalenceChecker` (`VER-005`) |
| `SharpHDL.Tooling`, `SharpHDL.Cli`, `SharpHDL.Live`, `SharpHDL.Mcp`, `vscode/sharphdl` | `ToolchainDiscovery.cs`, `GowinBitstreamRunner.cs`, `Ice40BitstreamRunner.cs`, `VeloFormalRunner.cs`, `VerilatorRunner.cs`, `UnifiedDebugService.cs`, `tools/SharpHDL.Cli/Program.cs`, `tools/SharpHDL.Mcp/Program.cs`, `vscode/sharphdl/extension.js`, `docs/pipeline/index.html` | Deterministic `ToolchainDiscovery` (explicit/env/PATH), railway FPGA/formal/container runners, `UnifiedDebugService` + VS Code DAP adapter + offline 5-tab browser workbench (`docs/pipeline/index.html`), 10 stdio MCP tools (`tools/SharpHDL.Mcp`), and `SharpHDL.Cli` (`list`/`elaborate`/`simulate`/`diagram`/`inspect`/`debug-tui`/`build-tang20k`/`flash`) |
| `tests/dafny`, `tests/SharpHDL.ExternalHdlTests` | `AsyncFifo.dfy`, `RoundRobinArbiter.dfy`, `StreamSkidBuffer.dfy`, `WishboneInterconnect.dfy`, `ElasticPipeline.dfy`, `UartFraming.dfy`, `PipelineRetiming.dfy`, `Axi4BurstMaster.dfy`, `StreamDataflow.dfy`, `SchedulingInvariants.dfy`, `GateNetlistAig.dfy`, `FourStateLogic.dfy`, `check-async-fifo.sh`, `check-stdlib.sh`, `ExternalHdlToolchainTests.cs`, `ContainerHdlVerificationTests.cs` | Machine-verified Dafny 4.11.0 proofs (**271 verified, 0 errors, 0 `assume`s** across 12 hardware specs) + compiled C# oracle cross-checks across interpreted, 64-bit JIT, and 4-state kernels, plus isolated `SharpHDL.ExternalHdlTests` (`ExternalHdl`, `Docker`, `ExternalOptional`) |

All subsystem references preserve the acyclic layering enforced by `tests/check-project-layers.py`; `SharpHDL.Core` remains completely dependency-free.

## Executed Local Verification (2026-12-07 — Wave 1–3 Issue Implementation Pass)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0 (`+fcb2042d6d`), Icarus Verilog 12.0, Yosys 0.33, Docker 29.10.0, GCC 13.3.0, Node.js v22.23.5, Python 3.12.16. GitHub Actions remain disabled per repository instruction.

### Observed Evidence (2026-12-07)

- **Layering, Generated Docs & Clean Test Hygiene:**
  - `python3 tests/check-project-layers.py` -> `PASS: subsystem references obey allowed layering; no project dependency cycles`
  - `python3 tests/check-generated-docs.py` -> `PASS generated net names, actual Verilog excerpts, board hashes and workbook naming and WASM sections`
  - Zero `/tmp/veloformal`, `/tmp/oss-cad`, `VeloFormalBin`, `OssCadBin`, or silent early-return passes in `tests/SharpHDL.UnitTests/` (`FiveLeapsTests` runs all 7 leaps unconditionally).
- **Dafny Proofs & Compiled C# Oracle Cross-Checks (`271 verified, 0 errors, 0 assumes` across 12 specs):**
  - `bash tests/dafny/check-async-fifo.sh` -> **`59 verified, 0 errors`** (`AsyncFifo.dfy`), Yosys 0.33 iCE40 synthesis (`186` cells, `0` problems), Icarus Verilog 12.0 CDC simulation (`64/64 bytes`).
  - `bash tests/dafny/check-stdlib.sh` -> **`212 verified, 0 errors`** across 11 specs including **`FourStateLogic.dfy`** (IEEE 1364 `0/1/X/Z` wire resolution, `tri0`/`tri1`, tri-state buffers, controlling-value propagation) and **`GateNetlistAig.dfy`**, with C# oracle cross-checks across interpreted, 64-bit JIT, and 4-state kernels.
- **TinyRisc16 Hello World (`bash tests/run-tinyrisc.sh`):**
  - **PASS:** assembler checks (`3` golden encodings, `10` rejections), JIT vs interpreter (`99` clock edges, `15` UART bytes, `12` RTL benches / `4851` checks / `290` retired instructions / `853` traced edges), serial 8N1 UART `"Hello, world!\r\n"`, native Core IR (`428` nodes, `1` RAM, `33` ROM words), and live Yosys 0.33 `check -assert`.
- **Browser Workbench & VS Code DAP:**
  - `node --test vscode/sharphdl/*.test.js` -> **`16 / 16` pass, `0` fail**.
  - `node tests/check-workbench-html.js` -> **PASS** (`docs/pipeline/index.html` 5 tabs, inline script syntax, offline Pipeline + TinyRisc presets, 9 `UnifiedDebugService` `/api/*` endpoints).
- **Automated .NET Test Suites:**
  - **`SharpHDL.UnitTests` (non-Z80):** **`563 / 563` PASS** (`Failed: 0, Skipped: 0`).
  - **`SharpHDL.CommandTests` (non-Z3):** **`18 / 18` PASS** (`McpCommandTests.Qualification_tool_retains_real_solver_results_and_completion` excluded because native `libz3` is not installed on the loader path).
  - **`SharpHDL.ExternalHdlTests` (`Tier=ExternalHdl`):** **`5 / 5` PASS** (live `ToolchainDiscovery`, `MatrixMultiplyKernel`, attributed frontend modules, `RtlToCoreGraphBridge` Core vs MultiDomain Verilog parity, and `OnChipAssertionMonitor` Yosys `synth_gowin` + `check -assert` under `iverilog 12.0` + `yosys 0.33`).
  - **`SharpHDL.ExternalHdlTests` (`Tier=Docker`):** **`1 / 1` PASS** (live `Docker 29.10.0` daemon + `HdlToolRunner` railway failure manifest).

## Executed Local Verification (2026-12-04 — Gate-Level AIG Backend & Internal CDCL SAT Equivalence)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0 (`+fcb2042d6d`), Z3 4.8.12, Icarus Verilog 12.0, Yosys 0.33, GCC 13.3.0.

### Observed Evidence (2026-12-04)

- **Layering & Generated Docs Guards:**
  - `python3 tests/check-project-layers.py` -> `PASS: subsystem references obey allowed layering; no project dependency cycles`
  - `python3 tests/check-generated-docs.py` -> `PASS generated net names, actual Verilog excerpts, board hashes and workbook naming and WASM sections`
- **Dafny Proofs & Compiled C# Oracle Cross-Checks (`246 verified, 0 errors`, `0 assumes` across 11 specs):**
  - `bash tests/dafny/check-async-fifo.sh` -> **`59 verified, 0 errors`** (`AsyncFifo.dfy`), Yosys 0.33 iCE40 synthesis (`186` cells, `0` problems), and Icarus Verilog 12.0 multi-clock CDC simulation (`64/64 bytes`).
  - `bash tests/dafny/check-stdlib.sh` -> **`187 verified, 0 errors`** across 10 stdlib specs including **`GateNetlistAig.dfy`** (`39 verified, 0 errors` proving AIG literal involution, canonical strashing, ripple-carry add/sub correctness, Tseitin AND CNF equisatisfiability, and miter completeness), with compiled C# Dafny oracles matching SharpHDL RTL, lowered AIG netlists, `GateLevelSimulator`, and `GateEquivalenceChecker` bit-for-bit across exhaustive & randomized traces in both interpreted and 64-bit JIT modes.
- **Gate-Level AIG Backend, CDCL SAT Equivalence, Diagrams & Live Yosys Proofs (`GateLevelBackendTests` — 13 / 13 PASS):**
  - `GateLevelSimulator` and `EvaluateVectors64` match `AsyncRtlSimulator` (interpreted + 64-bit JIT) across all unary/binary/shift/compare/mux/slice/concat operators, 72-bit `BigInteger` wide arithmetic, sync/async/reset-less counters, `RoundRobinArbiter(4)`, `StreamSkidBuffer(8)`, bit-blasted `SyncFifo(8, 4)` (`MemoryBitsLowered == 32`), and `GateNetlist.LowerCoreGraph` + `Lookup` ROM (`HardwareGraphEvaluator` parity).
  - Zero-dependency `GateEquivalenceChecker` (AIG + Tseitin + 2-watched-literal / 1-UIP / VSIDS / Luby CDCL SAT solver) proves combinational identities (`StructuralHash`), unbalanced vs. balanced `4x16` and `8x4` adder trees (`InternalCdclSat`), `a * 6` strength reduction, rare injected defect counterexamples (replayed on `AsyncRtlSimulator`), bounded sequential `CilToRtlBridge` retimed pipeline equivalence + counterexamples, and typed railway failures (`BudgetExceeded`, `Cancelled`, `Unsupported`).
  - Live `iverilog -g2012 -Wall`, `yosys check -assert`, `yosys equiv_make / equiv_simple / equiv_induct / equiv_status -assert` (combinational ALU and async/reset-less counters), and `yosys sat -tempinduct -prove trigger 0 -set-init-zero -verify` (`StreamSkidBuffer(8)`) verify exact bit-level equivalence between `GateNetlistEmitter.EmitVerilog` and `MultiDomainVerilogEmitter.Emit`.
  - `GateMetrics.ToJson()` emits machine-readable pre-route analytical metrics (`isPreRouteAnalytical: true`, SHA-256 digest); `EmitHierarchyDot`/`EmitHierarchySvg` and `EmitGateConeDot`/`EmitGateConeSvg` produce valid Graphviz DOT and pure-C# XML SVG schematics.
- **Test Suites:**
  - **`SharpHDL.UnitTests` (non-Z80):** **528 / 528 PASS** (including all 13 `GateLevelBackendTests`).
  - **`SharpHDL.CommandTests`:** **18 / 18 non-Z3 PASS** (`19` total; `McpCommandTests.Qualification_tool_retains_real_solver_results_and_completion` fails in this environment because native `libz3` shared library is not installed on the dynamic loader path).

## Executed Local Verification (2026-12-03)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0 (`+fcb2042d6d`), Z3 4.8.12, Icarus Verilog 12.0, Yosys 0.33, GCC 13.3.0.

### Observed Evidence (2026-12-03)

- **Layering & Generated Docs Guards:**
  - `python3 tests/check-project-layers.py` -> `PASS: subsystem references obey allowed layering; no project dependency cycles`
  - `python3 tests/check-generated-docs.py` -> `PASS generated net names, actual Verilog excerpts, board hashes and workbook naming and WASM sections`
- **Dafny Proofs & Compiled C# Oracle Cross-Checks (`207 verified, 0 errors`, `0 assumes` across 10 specs):**
  - `bash tests/dafny/check-async-fifo.sh` -> **`59 verified, 0 errors`** (`AsyncFifo.dfy`), Yosys 0.33 iCE40 synthesis (`186` cells, `0` problems), and Icarus Verilog 12.0 multi-clock CDC simulation (`64/64 bytes`).
  - `bash tests/dafny/check-stdlib.sh` -> **`148 verified, 0 errors`** across 9 stdlib specs (`RoundRobinArbiter.dfy`, `StreamSkidBuffer.dfy`, `WishboneInterconnect.dfy`, `ElasticPipeline.dfy`, `UartFraming.dfy`, `PipelineRetiming.dfy`, `Axi4BurstMaster.dfy`, `StreamDataflow.dfy`, `SchedulingInvariants.dfy`), with compiled C# Dafny oracles matching SharpHDL RTL bit-for-bit across exhaustive & randomized traces in both interpreted and 64-bit JIT modes (`Axi4BurstSplitterRtl`, `Axi4BurstMaster`, `StreamSplit`, `StreamOfBlocks`, `ModuloLoopScheduler`, `LowerReductionLoopToRtl`, plus arbiter/skid/wishbone/retiming).
- **Live RTL, Synthesis & Portable C99 Checks (Executed Inside xUnit Suites):**
  - `Axi4BurstMaster` + `Axi4SlaveMemory` and IEEE keyword-sanitized `MultiDomainVerilogEmitter` Verilog outputs compiled cleanly via `iverilog -g2012 -Wall` and passed `yosys` (`hierarchy -check; proc; check -assert`).
  - `C99ModelEmitter` emitted strict C99 (`_init`/`_eval`/`_step`) compiled via `gcc -std=c99 -Wall -Wextra -Werror` and matched `AsyncRtlSimulator` bit-for-bit across 200 randomized cycles for an 8-bit counter, `StreamSkidBuffer`, and `SyncFifo`, while returning typed errors on multi-clock or `>64`-bit designs.
- **Test Suites:**
  - **`SharpHDL.UnitTests` (non-Z80):** **515 / 515 PASS** (including all 38 new unit cases across `HlsSchedulingAndOptimizationTests`, `StreamAndAxi4DafnyTests`, and `MemoryDspAndEmittersTests`, executing `SharedIeee754Unit` bit-exact against `float` in both interpreter and 64-bit JIT).
  - **`SharpHDL.CommandTests`:** **18 / 18 non-Z3 PASS** (`19` total; 1 Z3-dependent qualification test fails in this environment because native `libz3` shared library is not installed on the dynamic loader path).

## Executed Local Verification (2026-11-30 Baseline — Tang 20K / iCE40 / VeloFormal / Verilator)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0, Z3 4.8.12, Yosys 0.33 & OSS CAD Suite `2026-11-28` (`yosys 0.71`, `nextpnr-himbaechel 0.11.1`, `gowin_pack`, `Verilator 5.055`), `nextpnr-ice40 0.6`, `icepack`, Icarus Verilog 12.0, VeloFormal 0.1.0.

### Observed Evidence (2026-11-30 Baseline)

- **Layering check:** `PASS: subsystem references obey allowed layering; no project dependency cycles`
- **Dafny proofs & compiled C# oracle cross-checks (at baseline):** **112 verified, 0 errors** (0 `assume`s) across 6 hardware specs (`AsyncFifo.dfy`, `RoundRobinArbiter.dfy`, `StreamSkidBuffer.dfy`, `WishboneInterconnect.dfy`, `ElasticPipeline.dfy`, `UartFraming.dfy`)
- **SharpRV32 (`Tang20KRv32Soc`) Live Boot & Verilator 5.055 C++ Execution:**
  - Boots real RV32I firmware (`DefaultBootFirmware`) computing `sum(1..10) = 55`, driving LEDs (`LEDS=55`), and transmitting 8N1 `"OK\n"` over UART TX in interpreter, 64-bit JIT, **and** compiled Verilator 5.055 C++ (`UART=OK`, `LEDS=55`)
- **Live Tang 20K (Gowin GW2A-18C) `.fs` Bitstreams (`GowinBitstreamRunner`):**
  - **`Tang20KRv32Soc` (RV32I CPU + Wishbone + SRAM + CSR + FIFO + UART TX/RX):**
    - **Tang Nano 20K (`GW2AR-LV18QN88C8/I7`, 27 MHz target):** **`Fmax = 62.40 MHz`**, **`3,235 LUTs`**, **`300 DFFs`**, **`4,618,824 bytes`** `.fs`
    - **Tang Primer 20K (`GW2A-LV18PG256C8/I7`, 27 MHz target):** **`Fmax = 78.92 MHz`**, **`3,235 LUTs`**, **`300 DFFs`**, **`4,618,824 bytes`** `.fs`
  - **`Tang20KProofSoc` (CSR + Arbiter + FIFO + SkidBuffer + UART):**
    - **Tang Nano 20K (`GW2AR-LV18QN88C8/I7`, 27 MHz target):** **`Fmax = 244.56 MHz`**, **`206 LUTs`**, **`88 DFFs`**, **`4,618,824 bytes`** `.fs`
    - **Tang Primer 20K (`GW2A-LV18PG256C8/I7`, 27 MHz target):** **`Fmax = 243.01 MHz`**, **`206 LUTs`**, **`88 DFFs`**, **`4,618,824 bytes`** `.fs`
- **Live VeloFormal 0.1.0 Formal Proofs:**
  - `contract`: **`PROVED`** unbounded on `SharpRv32Core` (`x0 == 0`, k-induction `k=1`), `Arb4Contract` (PDR), `Arb4Auto` (PDR), `SyncFifo8Contract` (k-induction), `Skid8Contract` (k-induction), `AsyncFifo8GrayContract` (PDR, `--multiclock`)
  - `regcheck`: **16 / 16 PASS** on both `Tang20KCsr` and `Rv32SocCsr`
  - `equiv`: **`EQUIVALENT (proved via k-induction k=3)`** on `CilToRtlBridge` C#-compiled 3-stage pipeline vs. golden reference (`--latency-gold 3`), and **`EQUIVALENT (k=2)`** on `MacGold` vs `MacPipe2`
  - `autocheck`: **PASS** on `UartTx`, `UartRx`, and `SpiMaster`
  - `--report`: generated **16,238-byte** interactive HTML Sign-Off Dashboard with embedded SVG waveforms
- **Live Lattice iCE40 Bitstreams:** Go Board `hx1k-vq100` (`162.42 MHz`, `87 LUTs`, `32,220 B`) and iCEBreaker `up5k-sg48` (`105.80 MHz`, `20 LUTs`, `104,090 B`)
- **Roslyn Generator & Diagnostics:** `[RtlStruct]`, `[RtlSignature]`, `[RtlCsrBank]` codegen + compile-time errors `SHDL001`–`SHDL004` verified via `CSharpGeneratorDriver`
- **Test Suites:** **470 / 470** non-Z80 `SharpHDL.UnitTests`, **15 / 15** non-Z3 `SharpHDL.CommandTests` (all 7 MCP tools), **4 / 4** `SharpHDL.DocumentationTests`

## Scope Boundaries

- Dafny and VeloFormal prove RTL/logical invariants, bus mutual exclusion, framing bounds, and pipelined equivalence; they do **not** prove physical metastability MTBF or post-silicon board bring-up.
- On-board programming (`sharphdl flash --board tangnano20k --bitstream <file.fs>`) requires a physically attached Tang 20K board on the host computer.
- `Rv32iCore` implements the core RV32I integer ISA (`LUI`, `AUIPC`, `JAL`, `JALR`, all 6 branches, `LB`/`LH`/`LW`/`LBU`/`LHU`, `SB`/`SH`/`SW`, all `OP-IMM`/`OP` ALU ops, `EBREAK`); privileged CSR instructions (`CSRRW`/`MRET`), interrupts, and `M`/`C` extensions are outside this core's scope.
- `CompiledRtlKernel` accelerates designs whose signals are `<= 64` bits wide and transparently falls back to the arbitrary-width `BigInteger` interpreter for wider signals.
