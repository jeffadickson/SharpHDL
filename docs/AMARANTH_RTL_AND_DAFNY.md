# Amaranth-Style Multi-Clock RTL, SharpRV32 Tang 20K SoC, Dafny Proofs, and VeloFormal

SharpHDL provides a zero-dependency, Amaranth-inspired multi-clock RTL layer in `SharpHDL.Core.Rtl`, paired with a Roslyn source generator & compile-time diagnostic analyzer (`SharpHDL.Generators`), behavioral C# expression-to-RTL pipelining (`SharpHDL.HLS.CilToRtlBridge`), Yosys RTLIL / IEEE-1800-safe Verilog / VeloFormal `.vfc` emitters (`SharpHDL.RTL`), a 64-bit Expression-tree JIT multi-clock simulator (`SharpHDL.Simulation`), and railway-verified Tang 20K (Gowin GW2A-18C), iCE40, Verilator, and VeloFormal runners exposed through both a unified CLI (`tools/SharpHDL.Cli`) and MCP (`tools/SharpHDL.Mcp`).

## Architecture and Modules

| Layer | Files | Responsibility |
|---|---|---|
| `SharpHDL.Core` (`SharpHDL.Core.Rtl`) | `Shape.cs`, `Value.cs`, `ClockDomain.cs`, `RtlModule.cs`, `Wiring.cs`, `MemoryAndCdc.cs`, `Fifo.cs`, `Stream.cs`, `ArbiterAndReset.cs`, `SoC.cs`, `Peripherals.cs`, `Wishbone.cs`, `Rv32iCore.cs`, `Attributes.cs`, `Platform.cs`, `Fragment.cs` | `Shape`/`StructLayout`, `Value`/`RtlSignal`, explicit `ClockDomain`s, latch-free `If`/`Switch`/`Fsm`, `Component`/`Signature`/`Wiring.Connect`, `RtlMemory`, `FFSynchronizer`, `ResetSynchronizer`, `RoundRobinArbiter`, `SyncFifo`, `AsyncFifo`, `StreamSkidBuffer`, `CsrRegisterBank` (`RW`/`RO`/`W1C`/`W1S`/`WO` + CSV/SystemRDL/C-header emission), `UartTx`, `UartRx`, `SpiMaster`, `Ws2812Driver`, `GowinRpll`, `WishboneDecoder`, `Rv32iCore` (`SharpRV32`) + `Rv32iAsm`, `Tang20KProofSoc`, `Tang20KRv32Soc`, `[RtlStruct]`/`[RtlSignature]`/`[RtlCsrBank]` attributes, and board platforms (`TangNano20KPlatform`, `TangPrimer20KPlatform`, `GoBoardPlatform`, `IceBreakerPlatform`) |
| `SharpHDL.HLS` | `CilToRtlBridge.cs` | Compiles pure C# lambda expressions into matched combinational gold references, balanced latency-$L$ pipelined RTL components, and elastic `StreamSkidBuffer`-wrapped stream accelerators proved equivalent by `veloformal equiv` |
| `SharpHDL.Generators` | `RtlSourceGenerator.cs` | Roslyn `IIncrementalGenerator` (`netstandard2.0` analyzer) generating typed `[RtlStruct]`, `[RtlSignature]`, and `[RtlCsrBank]` wrappers with compile-time diagnostics (`SHDL001`–`SHDL004`) |
| `SharpHDL.RTL` | `RtlilEmitter.cs`, `MultiDomainVerilogEmitter.cs`, `VeloFormalContractEmitter.cs` | Hierarchical Yosys RTLIL (`$sdff`/`$adff`/`$dff`, `$mem_v2`, `$assert`/`$assume`/`$cover`, blackbox `Instance`, submodules), IEEE-1800 width-safe multi-clock Verilog, and VeloFormal `.vfc` v1.0 formal contracts |
| `SharpHDL.Simulation` | `AsyncRtlSimulator.cs`, `CompiledRtlKernel.cs` | Deterministic multi-clock `async Task` simulator with derived clock propagation, immediate async reset, runtime `Assert` checking, VCD export, and opt-in 64-bit Expression-tree DAG JIT (`compiled: true`) |
| `SharpHDL.Tooling`, `SharpHDL.Cli`, `SharpHDL.Mcp` | `GowinBitstreamRunner.cs`, `Ice40BitstreamRunner.cs`, `VeloFormalRunner.cs`, `VerilatorRunner.cs`, `tools/SharpHDL.Cli/Program.cs`, `tools/SharpHDL.Mcp/Program.cs` | Unified railway commands & 7 stdio MCP tools (`sharphdl_tool_run`, `sharphdl_documentation_build`, `sharphdl_equivalence_qualify`, `sharphdl_rtl_ice40_build`, `sharphdl_rtl_gowin_build`, `sharphdl_formal_veloformal`, `sharphdl_sim_verilator`) plus `sharphdl build-tang20k` / `flash` CLI |
| `tests/dafny` | `AsyncFifo.dfy`, `RoundRobinArbiter.dfy`, `StreamSkidBuffer.dfy`, `WishboneInterconnect.dfy`, `ElasticPipeline.dfy`, `UartFraming.dfy`, `async-fifo/`, `stdlib-check/`, `check-async-fifo.sh`, `check-stdlib.sh` | Machine-verified Dafny 4.11.0 proofs (**112 verified, 0 errors**) and compiled C# oracle boundary checkers |

All subsystem references preserve the acyclic layering enforced by `tests/check-project-layers.py`; `SharpHDL.Core` remains completely dependency-free.

## Executed Local Verification (2026-11-30)

Environment: Ubuntu 24.04 x86-64, .NET SDK 10.0.115, Dafny 4.11.0, Z3 4.8.12, Yosys 0.33 & OSS CAD Suite `2026-11-28` (`yosys 0.71`, `nextpnr-himbaechel 0.11.1`, `gowin_pack`, `Verilator 5.055`), `nextpnr-ice40 0.6`, `icepack`, Icarus Verilog 12.0, VeloFormal 0.1.0.

### Observed Evidence

- **Layering check:** `PASS: subsystem references obey allowed layering; no project dependency cycles`
- **Dafny proofs & compiled C# oracle cross-checks:** **112 verified, 0 errors** (0 `assume`s) across 6 hardware specs:
  - `AsyncFifo.dfy` (`59 verified`): verified AST emitter + Yosys (186 iCE40 cells, 0 problems) + Icarus Verilog 12.0 (64/64 bytes, 0 warnings)
  - `RoundRobinArbiter.dfy`, `StreamSkidBuffer.dfy`, `WishboneInterconnect.dfy`, `ElasticPipeline.dfy`, `UartFraming.dfy` (`53 verified`): compiled C# Dafny oracles match SharpHDL RTL bit-for-bit across interpreter and 64-bit JIT (`check-stdlib.sh`)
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
