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

## Shared iterative counted products

Add FullyQualifiedName~ControlScheduleTests to the OR filter. Two positive
tests initially rejected. A concurrent build reused the old assembly and
was discarded. Isolated runs passed 33/33 with no skips before and after
restricting register assignments to the owning phase. Final coverage was
1347/25135 lines and 1391/17102 branches (all included assemblies).
One and two independent products achieved II 32 and 64 with no multiply
nodes. The planner validates every occupied phase and the lowerer reserves
a single physical resource. More than two sites are rejected to bound the
state expansion. No claim of optimal scheduling.

Rerun the emitter and commands above. Also run them with Serial.v, h_Serial,
-DSERIAL on both simulators and select -assert-none t:$mul in Yosys.
Icarus and Verilator passed both profiles. Update II 2 depth 8 passed
23 reset positions, Serial II 32 depth 35 passed 50. Yosys passed both
structural checks. Final generic cells were 2454 and 3590 respectively.
Removing multipliers increased generic cell count here. Device-specific
area and speed are unknown.

- Update.v SHA256 d686b4e916b5ae8674781ccf7228d50b8cc2c0d3d1bbb4272e5202a16ce340f2
- Serial.v SHA256 0188fdf3f2f286cac7ec8dc7a24579772c1a9f7590daffebebd66a3b28cb7f6a
