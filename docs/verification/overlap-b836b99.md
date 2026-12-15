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
