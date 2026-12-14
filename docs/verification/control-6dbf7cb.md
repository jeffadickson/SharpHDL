# SCHED-AUTO-001 control scheduling, 2026-12-14

Starting at 6dbf7cb. In BuildScheduledSequential set SequentialOptions.ControlFlowBlockSize
to 2–16 for bounded stack forwarding. One retains default timing. StateOffsets
identifies the leader and GroupedOffsets preserves all grouped instructions.
Each group consumes one enabled edge of MaxCycles. Combinational depth can
increase. RAM, stores, traps, branches and arithmetic resources remain separate.
This does not overlap iterations or predict branches. Existing QuikGraph
edge analysis supplies predecessor counts without another graph dependency.

WSL Linux .NET 10.0.402, Release. From the repository root run

```sh
dotnet test tests/SharpHDL.UnitTests -c Release -m:3 --filter 'FullyQualifiedName~ControlScheduleTests|FullyQualifiedName~DynamicLoopTests|FullyQualifiedName~LoopPipelineTests|FullyQualifiedName~InstructionControlFlowTests' --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --logger trx
```

First run passed 32, failed 0, skipped 0. Coverlet across loaded assemblies
1122/24959 lines and 1185/16910 branches. Choose used seed 7741, 32 inputs,
all eight selector values, overflow wrapping, a stalled edge every four clocks
and fewer enabled edges than instruction timing in every case.

## Nested loops

ControlFlow.NaturalLoops lazily computes dominators on the existing canonical
graph. Backedges to the same dominating header form one loop. Body membership
counts give one-based header depths. Multi-entry cycles remain in LoopComponents.
The grouped state machine preserves inner and outer headers. No unrolling or
new memory parallelism is assumed. The same filter passed 34/34, zero skips
(1210/25000 lines, 1265/16950 branches), including 16 nested trip-count pairs,
break, continue, zero trips, shared latches, unreachable and irreducible cycles.

## Shared iterative multiply

The same filter passed 35/35 with no skips (1336/25037 lines, 1363/16970
branches). Seed 121414 covers 25 pairs including the high bit, all ones,
zero, two stack depths and exact additional latency of 62 enabled edges
for two products. Timeout during a product faults. IterativeMultiplySites
maps the shared state's return selector to the issuing IL offset.

Run dotnet fsi with --reference for each SharpHDL*.dll and QuikGraph.dll
in the Release test output and --exec tests/emit-nested.fsx with an existing
output directory. In that directory with tests/nested.sv copied alongside
Nested.v, replay with

```sh
iverilog -g2012 -s tb -o nested.vvp Nested.v nested.sv && vvp nested.vvp
verilator --binary --timing -j 2 --top-module tb Nested.v nested.sv && ./obj_dir/Vtb
yosys -p 'read_verilog Nested.v; prep -top h_Nested; select -assert-none t:$mul; synth -top h_Nested; check -assert; stat'
```

Icarus 12 caught a positional port error in the initial bench. Named ports
passed Icarus and Verilator 5.020 with eight interrupted transactions and
five complete runs. Yosys 0.33 passed, no multiply cells before synthesis,
3514 generic cells after. Two multiply sites, 32 control states. RTL SHA256
ad8b882a6dad1b4e19df9a61f618247cce00030db3709824dc2dbab038dd874d.
No FPGA timing or area qualification.

## Shared serial shifter

Add FullyQualifiedName~ScheduledShiftTests to the OR filter above. All
50 passed with no skips (1612/25079 lines, 1697/17000 branches). Mixed
exercises all three shifts followed by the iterative multiply, including
zero bypass and sign extension. IterativeShiftSites is in selector order.
The same F# emitter produces Mixed.v. Substitute Mixed for Nested and
mixed.sv for nested.sv in the replay commands with a fresh output folder.
Icarus and Verilator passed 64 consecutive transactions with stalls.
Yosys passed the same checks with 1638 generic cells. RTL SHA256
4dd4649975ab864e03ad12ffbef36ee1c1a377ac8446a6e740146e9e745b7595.

## Regression and mutation evidence

Windows SDK 10.0.405 passed 36/36 with the original filter above and
the shifter test included (1302/25086 lines, 1329/17006 branches). The
initial Linux full coverage attempt against the multiplier build passed
613/625, zero skips (18421/25037 lines, 10026/16970 branches). Discard
that run for qualification. Its build directory was reused while running,
eight source-map checks failed and the archive lacked two root markers.

On isolated Linux Release compiler sources through d3e25d1, dotnet test
tests/SharpHDL.UnitTests -c Release -m:3 --logger trx passed 625/626,
zero skips, including 26 Z80 cases. The sole failure was the checkout-root
assertion at HardwareSourceProvenanceTests.cs line 34. Restore the tracked
Makefile and AGENTS.md alongside src, examples, tests, tools, docs, global.json
and generated/tinyrisc/hello_world.hex. Repeating with --no-build and
--filter 'FullyQualifiedName!~Z80Tests' passed 600/600. The separate
HardwareSourceProvenanceTests and ScheduledSourceMapTests rerun passed
21/21. No single green full run or full-suite coverage on the final build.

Stryker.NET 5.2.0 ran against 9510487 compiler and test sources in an
isolated LF copy following [the instrumentation workaround](mutation-2fecac8.md)
with ScheduledSequentialCil.cs as the enabled file. From the unit project
run dotnet stryker --config-file stryker-control.json --configuration Release
--diag --output with a fresh directory. Original character spans were
14138..14300, 15197..15360 and 26335..26560. The checked-in profile
relocates these spans for the shifter additions and has not been rerun.
Of 12163 candidates, 11387 disabled, 706 filtered, 50 compile errors,
17 killed, zero survived, three timed out and zero test errors. The
timeouts affected the grouping predicate, length subtraction and removed
increment on original lines 348–350. Treat these as unresolved. No
shifter mutation coverage. Report SHA256
e2fea93e990e8c1fdb1d537bcc807ebe91ffcdc41fdb2638cd407fd5e90a0205.
