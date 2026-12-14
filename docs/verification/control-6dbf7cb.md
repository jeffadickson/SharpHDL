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
