# SCHED-AUTO-001 extensions from b836b99

Linux WSL, .NET SDK 10.0.402, Release. For each item use an isolated
checkout with Makefile and AGENTS.md and run

```sh
dotnet test tests/SharpHDL.UnitTests -c Release -m:3 --filter 'FullyQualifiedName~PredicatedLoopTests|FullyQualifiedName~LoopPipelineTests|FullyQualifiedName~DynamicLoopTests|FullyQualifiedName~ControlScheduleTests' --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --logger trx
```

## Before-load guards

35 passed, zero failures or skips. Coverlet across included assemblies
1358/25146 lines and 1411/17118 branches. OddRead skips index 4 in a
four-word RAM, faults at index 5, and sustains II 1 with stalls. RecurringGuard
is rejected. Uses the existing Core expression lowering for the pure
index predicate before issue. Only a single bank and one forward skip
are admitted for this path. No speculative read or new library required.

## Rectangular loops on 2338884

Same Release command and filter with Matrix added. 36 passed, zero failed or skipped.
Coverlet measured 1383/25171 lines and 1444/17156 branches across instrumented assemblies.
This covers two unsigned counters, zero dimensions, stalled execution, first fault
with a dimension product of 2^32 and rejection of an incompatible stride.
