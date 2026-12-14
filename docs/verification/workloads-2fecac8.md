# Linux workload qualification, 2026-12-14

RAIL-MCP-001. SDK 10.0.402 on Ubuntu 24.04.5 WSL. Used the registry
from 2fecac8, the three final fuzz launchers and the scheduled benchmark
correction described below. These independent runs predate the compiler
commit 1b5aeb8. They qualify the ToolCli routes, without asserting IDE,
hardware or Windows parity. No Native AOT. Output under /tmp/shdl-2fec-1214.

The CLI inventory and 19 retained results passed tests/qualify-workloads.fsx.
The original run used Bash batches with identical request fields to the
FSI runner below. Opposing batches exited 1 on encountering already claimed
directories. Neither replaced another operation's evidence. The final check
consumed one successful result per unique ID. Retries are described explicitly.

| ID after sharphdl. | Observed result |
|---|---|
| demo.z80 | 3504 independent vectors, 267 program edges, 5600 nodes, Icarus replay |
| demo.core | Two emitted Verilog designs |
| demo.cil | Both CIL emitters produced HDL |
| demo.axi | Structural FIR replay |
| demo.axi_suite | 36 generated replay benches |
| demo.axi_table | Three sizes with 421, 418 and 414 completions |
| demo.axi_scheduled | 2, 4, 8 and 16 taps |
| demo.axi_ram | RAM FIR replay |
| demo.axi_atomic | Atomic coefficient update replay |
| demo.native_tinyrisc | Native Core HelloWorld Verilog emitted |
| bench.multiplier | Multiplier variants and direct DSP48E2 emission |
| bench.simulator | Interpreter and compiled final register matched |
| bench.conformance | Four RTL benches and managed oracles |
| bench.tinyrisc | 3 trials of 200000 edges matched, trace f15dd42a4544d121 |
| bench.scheduled | Two successful BenchmarkDotNet cases, means 14.69 and 24.88 ms |
| bench.observation | Repeated/snapshot means 31.58/44.66 and 131.81/96.01 ms |
| fuzz.documentation | 373588 executions |
| fuzz.scheduled | 602 executions |
| fuzz.z80 | 484 executions |

Icarus -g2012 and vvp ran 51 generated benches in their output directories
using each *_tb.sv or *_tb.v with its matching design .v. All printed PASS.
Generated vector replay checks agreement with the producing model, not
independent verification of every design. The two benchmark sizes are
address widths 1 and 8. Timings include substantial host contention and high
variance, so no speedup conclusion is justified.

The original scheduled job timed out building after 120 seconds but exited
zero with zero measurements. The retry used a 10-minute worker build timeout
and enforced two successful measurements with statistics. The final negative
path reports an error and exits 1 instead of throwing. The controlled
observation job already required four successes. Linux dotnet test
tests/SharpHDL.BenchmarkTests -c Release --collect:'XPlat Code Coverage' passed
8/8 without skips. Coverlet measured 446/14194 lines and 296/8151 branches
across included assemblies. The separate process tests and FSI scripts
are outside those metrics. See [fuzz evidence](fuzz-2fecac8.md).

## Reproduction

Use an isolated native Linux source snapshot with the tracked HelloWorld
ROM and the required Linux dependencies. Select existing absolute source
and empty evidence directories. Run in Bash with SRC and RUN set.

```bash
set -euo pipefail
test -d "$SRC" && test -d "$RUN" || exit 2
cd "$SRC"
test -d tools/SharpHDL.ToolCli && test -d tests || exit 2
source tools/setup-z3-linux.sh
dotnet build tools/SharpHDL.ToolCli -c Release -m:2
cli="$SRC/tools/SharpHDL.ToolCli/bin/Release/net10.0/SharpHDL.ToolCli.dll"
test -f "$cli"
export DOTNET_PROCESSOR_COUNT=2 SHARPHDL_AFL_TIMEOUT_MS=90000
dotnet fsi --exec tests/run-workloads.fsx "$cli" "$RUN"
dotnet fsi --exec tests/qualify-workloads.fsx "$RUN"
```

To retry once in a fresh replay subdirectory append one or more full IDs to
the first FSI invocation. Inspect all failures before retrying. The original
Z80 run used the default 10000 ms input timeout. The FSI runner was exercised
with a real simulator retry and an unknown ID. The verifier rejected
incomplete evidence and the zero-measurement benchmark before final replay.
