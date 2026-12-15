# Overlapping guarded updates, 2026-12-14

SCHED-AUTO-001 remains partial. Starting from 1ac0cca, reuse the existing
modulo validator and typed Core operations. A guard is an explicit dependency
of the sum. A register chain carries the matching decision to retirement.
Pure expressions may execute on a skipped path. No conditional read,
additional RAM port, arbitrary branch target or speculative write is admitted.

On Linux WSL SDK 10.0.402 run from a disposable checkout including the
root Makefile and AGENTS.md

```sh
dotnet test tests/SharpHDL.UnitTests -c Release -m:3 --filter 'FullyQualifiedName~PredicatedLoopTests|FullyQualifiedName~LoopPipelineTests|FullyQualifiedName~DynamicLoopTests' --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --logger trx
```

Four positive cases failed on the baseline. After implementation 22 passed,
zero failed or skipped, Coverlet 1138/25113 lines and 1162/17072 branches
across loaded assemblies. Seed 261214, stalled CLR comparisons with repeated
transactions, invalid index and zero trips. Read-only filter II 1, guarded
write II 2. The four-stage Update kernel has depth 8.

Use the FSI reference procedure in [control verification](control-6dbf7cb.md)
with tests/emit-predicated.fsx and copy tests/predicated.sv alongside Update.v.

```sh
iverilog -g2012 -s tb -o predicated.vvp Update.v predicated.sv && vvp predicated.vvp
verilator --binary --timing -j 2 --top-module tb Update.v predicated.sv && ./obj_dir/Vtb
yosys -p 'read_verilog Update.v; prep -top h_Update; select -assert-count 4 t:$mul; synth -top h_Update; check -assert; stat'
```

Icarus and Verilator passed every-edge memory checks over 23 reset cuts
and four complete transactions. A disposable zero-store RTL mutant failed
at edge 10, word 1. An initial check for zero multipliers was inappropriate
for this pipelined design. Yosys confirmed four slices and 2545 generic
cells after synthesis. No FPGA timing claim. Update.v SHA256
a5889b1af7bc6f68b35b36a64eef0d27e7e5c02a7be435418eb9b9c247635942.
