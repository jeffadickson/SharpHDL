# Mutation campaigns, 2026-12-14

SCHED-AUTO-001. Stryker.NET 5.2.0, concurrency 2, .NET SDK 10.0.405 on
Windows and 10.0.402 on Ubuntu WSL. The table and region tests and targets
are from 2fecac8. Linux used the workload snapshot with unrelated launcher
edits. The pipeline test and target are from 1b5aeb8. All selected mutants
below were killed, with zero survivors, timeouts or test errors. These
counts exclude ignored and noncompiling candidates.

| Target | Platform | Killed / selected | JSON report SHA256 |
|---|---|---:|---|
| ScheduledTable | Windows | 38/38 | a711f147c954b93bb6fd91d56941ac4c7be3ddd35b32c5466550c3897750bab6 |
| ScheduledTable | Linux | 38/38 | ec4a1599d2dd4c81c07ab7c7f47e90eac5a2ec453c3783752db341b65c786a5a |
| ScheduledRegions | Windows | 39/39 | 95648cc7a095278432bce2901e5bc2faceda448fa1b2546c74c024dbff4b3518 |
| ScheduledRegions | Linux | 39/39 | 0beb9a12129e49c3862910cad9556076e6dad93a4d7f1190298f07e069453409 |
| CountedLoopPipeline | Linux | 32/32 | 61cb02c08af9621b9c0a0d8733a4cc59a1a5883519b586c5d81b9b27cb36248f |

Use disposable source archives. From tests/SharpHDL.UnitTests run
dotnet stryker --config-file stryker-table.json --concurrency 2 and repeat
with stryker-regions.json. Supply fresh --output directories. Windows
project analysis initially failed. A direct dotnet build -m:2 -nr:false
followed by --diag retries succeeded despite SDK discovery warnings.
Linux table excluded 817 candidates and 12 compile errors across the project.
Regions excluded 2956 and 130 respectively.

For the new profile, use a separate LF-normalized Linux snapshot. The first
attempt failed before testing because Stryker instrumented the unrelated SVG
exporter even though the filter excluded it. Restrict instrumentation **only
in the disposable snapshot**. In src/SharpHDL prepend the line
`// Stryker disable all` to each other *.cs file and the linked
../SharpHDL.LegacyRtl/LegacyVerilogWriter.cs, removing a leading BOM before
prepending. Leave CountedLoopPipeline.cs unchanged. Its SHA256 must be
766dc64595aa76f81336695ee82f511ad26cec6e4fdc93ded0e82aa91550c7dd
for the recorded character ranges. From tests/SharpHDL.UnitTests run
dotnet stryker --config-file stryker-loop-pipeline.json --configuration Release
--diag with a fresh --output. The successful run used DOTNET_PROCESSOR_COUNT=2,
MSBUILDDISABLENODEREUSE=1 and DOTNET_CLI_USE_MSBUILD_SERVER=0. It excluded
11350 by comment, 626 by range and 15 compile errors. Recheck offsets after
source edits. These are focused checks of latency bounds, recurrence and
partial-product arithmetic, not a repository-wide mutation score.

Separately, forcing the generated Hash.v middle sum stage to zero in a
disposable copy failed the Icarus data assertion in tests/multicycle-loop.sv.
