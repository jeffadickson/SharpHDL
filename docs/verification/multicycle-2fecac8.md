# Dependency-scheduled arithmetic, 2026-12-14

SCHED-AUTO-001 remains partial. Baseline 2fecac8 plus the accompanying
compiler, emitter and test changes. The compiler reuses ModuloScheduleValidator
and ScheduledMachineBuilder. Each arithmetic node has a dedicated unit.
There is no new dependency. General control-flow scheduling, shared iterative
arithmetic and multi-clock schedules are outside this subset.

On Windows SDK 10.0.405, dotnet test tests/SharpHDL.UnitTests -c Release
--filter 'FullyQualifiedName~LoopPipelineTests|FullyQualifiedName~DynamicLoopTests|FullyQualifiedName~CoreVerilogEmitterTests'
--settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage'
passed 22, failed 0, skipped 0. Coverlet recorded 1593/24994 lines and
1494/16975 branches across included assemblies. The CilCompiler entry in
CountedLoopPipeline.cs measured 97.84% line and 88.11% branch coverage.
Seed 121416 covers runtime lengths 0, 1, 17, 18 and 7, stalls and
32-bit wrapping data, with both a feed-forward expression and a recurrence
at multiplier latencies 1, 3 and 8. Arithmetic is compared to CLR execution.

Use [the emission instructions](overlap-c750a47.md) for tests/emit-counted.fsx.
Icarus passed the original counted-loop replay. For the new test, use
Hash.v, Polynomial.v and tests/multicycle-loop.sv with iverilog -g2012 -s tb
and vvp, then verilator --binary --timing -j 2 --top-module tb and obj_dir/Vtb.
The initial Verilator build rejected implicit width expansion. Explicit
zero-extension in the Core emitter fixed it. Both simulators passed the
final files with 21 reset positions and seven lengths. Yosys read_verilog,
synth -top h_Hash or h_Polynomial, check -assert and stat passed.

| Design | Multiply stages | II | Depth | Generic cells | Final Verilog SHA256 |
|---|---:|---:|---:|---:|---|
| Polynomial | 3 | 1 | 10 | 2161 | 72bc0c08de0dc63febbfdcc058837766437769236e04cdaf131c156873cebcd2 |
| Hash | 3 | 4 | 5 | 1720 | 94c951b6039ab977c9a21446447be108da63bb779b8b04368f3738b2d1af9c16 |

No place and route, board measurement or proof of global optimality.
