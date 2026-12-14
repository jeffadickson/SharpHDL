# Follow-up from 521b20e

The 16 newly mapped requirements have implementation and verification
references. Their status remains partial. The standalone regression entry
is an executable check. Tests for the other mappings use xUnit. The trace
validator checks text references and cannot establish behavioral closure.
Fresh StrictDoc JSON from all 14 tracked specifications passed production
validation for 70/70 rows. Counts are 35 partial, 26 verified within
bounds, eight historical and one draft. HTML was not rebuilt this time.

## Compiler and generated RTL

Release SDK 10.0.405. Windows artifacts under SharpHDL-follow-521b-1214
in CODEX_ARTIFACT_ROOT. Linux artifacts under /tmp/shdl-521b-1214.
43aefec adds direct synchronous RAM capture and an optional enabled-edge
input to BuildScheduledSequential. The old RAM wait state remains the
default. Full-width bounds checks precede address resizing. a28c4af
spells out low-bit slices after Verilator rejected implicit truncation.
Use the existing Core state machine and register-write arbitration. A graph
library alone cannot replace the CIL stack semantics or RAM fault ordering.
No new runtime library was required.

The dynamic Update method was executed as CLR code and in Core. Icarus and
Verilator 5.020 independently ran tests/dynamic-loop.sv with periodic holds.
The two emitted modules matched all seven cases including final RAM,
out-of-range start, partial committed prefix, fault IL offset 13 and recovery.
For 0, 1, 2 and 3 iterations direct capture needed 10, 33, 56 and 79
enabled execution edges. Buffered loads needed 10, 34, 58 and 82. This
excludes the start edge. No frequency, overlapping pipeline or global II
optimality claim follows. The result is specific to this Release method.

    575f94e22535dac1a2698b77c1364c7a452e8b11a3a2ce337d06b442b59affbd  Direct.v
    5c15749239cb2d553f4861339eb8eda7254663e6e9d57b355611164b5ff37141  Buffered.v

Initial Windows run passed 85/85 with 1722/24637 lines and 1802/16579
branches. After changing the emitter the five emitter and loop tests passed
with 1239/24639 lines and 1114/16581 branches. All coverage scopes overlap.
The standalone Tests.csproj regression and whole solution were not rerun.
Final focused Release run at e1735c7 passed 105/105 with zero skips.
Coverlet recorded 2158/24639 lines and 2150/16581 branches. Both RTL
hashes matched after rebuilding with the separate invalid-store test.

## Real optional tools

The Windows VeloFormal 0.1.0 executable SHA-256 was
5570fa3745c66a0a9a71aa078e61a74e3b7886bced5494e157031e3a9f61b657.
One ExternalOptional test passed in 107 seconds on the generated retimed MAC
using kind and depth 12. This checks the runner verdict and bundle existence.
The test does not exercise cover or X-check witnesses or audit proof internals.
On Linux the [OSS CAD Suite release](https://github.com/YosysHQ/oss-cad-suite-build/releases/tag/2026-12-14)
linux-x64 archive matched SHA-256
542d5abb7c537aca55e87cd46e0f58b4a2446012b95b46b379b1e5a6e6d34c1a.
The Gowin integration passed in 79 seconds with nextpnr-himbaechel
0.11.1-174-gf686b455, including synthesis, place and route, packing and
critical-path source attribution. 27 MHz was requested. No board was flashed.
The existing tests delete temporary bundles after assertions. TRX retained.

## Commands

79d32ad shares editor and DAP breakpoint operations and replaces a flaky
80 ms test wait with an event subscription. Node v24.20.0 passed 17/17,
47.41% lines and 73.52% branches. No VS Code extension host run.
abe7e45 registers provenance as the 38th MCP command. Two initial failures
identified a missing expected descriptor and coverage-injected IL calls in
Polynomial. That hardware method is now excluded from coverage. The host
builder is still measured. Windows passed 20/20 with 2677/24000 lines
and 1240/16766 branches. An unrelated output workspace yielded zero mappings.
File-pair replacement has no atomicity guarantee. DAP state remains local.

## Campaigns

Ran all three Linux SharpFuzz 2.2.0 / AFL++ 4.09c launchers with a 120
second budget each. No saved crashes or hangs. Corpus counts include seeds.

| Target | Seed | Executions | Corpus | Artifact directory under /tmp |
| --- | ---: | ---: | ---: | --- |
| Scheduled | 261026 | 649 | 79 | sharphdl-fuzz-TeXrXi |
| Documentation | 261026 | 155145 | 8 | sharphdl-doc-fuzz-Ptzgu9 |
| Z80 | 261027 | 624 | 14 | sharphdl-z80-fuzz-1pgHZs |

The Z80 launcher now checks both finding directories. Verified its shell
syntax and replayed the checks on real findings and one failing fixture.
The campaign preceded that launcher edit. Managed fuzzing does not measure
HDL toggles or exhaustively exercise the ISA.

Stryker.NET 5.2.0 ran on an isolated 521b20e archive with concurrency 2.
Windows tar reported timestamp restoration errors on exFAT. Git blob
hashes for ScheduledTable.cs, ScheduledTableTests.cs and stryker-table.json
matched the checkout. All 38 selected table mutants were killed. The
first regions run killed 37/39. The survivors removed diagnostics on lines
70 and 76 of ScheduledRegions.cs. Regression checks now require the
bounded interval and predecessor reasons. These campaigns exclude filtered
and noncompiling mutants and do not measure the entire repository.
With the e1735c7 diagnostic checks, replay killed 39/39 selected region
mutants with no timeouts or errors. The filter excluded 2956 candidates
and 130 were compile errors across the HLS project.

## Reproduction

Use separate fresh existing artifact roots per platform. Run from the
checkout root. The Windows build and test commands below omit log redirection.
Use the two external filters separately with the relevant binary directory
on the process PATH. The external tests did not collect coverage.

```powershell
$n = $env:CODEX_ARTIFACT_ROOT
$p = (Get-Location).Path
if (!(Test-Path -LiteralPath $n -PathType Container)) { throw 'Missing artifact root' }
if (!(Test-Path -LiteralPath tests -PathType Container)) { throw 'Run from SharpHDL' }
dotnet test tests/SharpHDL.UnitTests -c Release -m:2 -nr:false --artifacts-path "$n/build" --filter 'FullyQualifiedName~ScheduledRegionTests|FullyQualifiedName~CoreVerilogEmitterTests|FullyQualifiedName~DynamicLoopTests|FullyQualifiedName~ScheduledMultipleRamTests|FullyQualifiedName~ScheduledSourceMapTests|FullyQualifiedName~ScheduledShiftTests|FullyQualifiedName~ScheduledMachineValidationTests|FullyQualifiedName~CilDiagnosticTests|FullyQualifiedName~InstructionControlFlowTests|FullyQualifiedName~ScheduledTableTests|FullyQualifiedName~ScheduledArithmeticTests|FullyQualifiedName~ScheduledBankedMemoryTests|FullyQualifiedName~ScheduledResetTests|FullyQualifiedName~HardwareSourceProvenanceTests.Generated_pipeline' --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --results-directory "$n/overall" --logger trx
if ($LASTEXITCODE) { throw 'Unit tests failed' }
dotnet test tests/SharpHDL.CommandTests -c Release -m:2 -nr:false --artifacts-path "$n/command" --collect:'XPlat Code Coverage' --results-directory "$n/cmd3" --logger trx
if ($LASTEXITCODE) { throw 'Command tests failed' }
$b=Join-Path $n 'build/bin/SharpHDL.UnitTests/release'
if(!(Test-Path -LiteralPath $b -PathType Container)){throw 'missing binaries'}
$refs=Get-ChildItem -LiteralPath $b -Filter 'SharpHDL*.dll' | ForEach-Object {"--reference:$($_.FullName)"}
dotnet fsi $refs --exec tests/emit-dynamic-loop.fsx $n
if($LASTEXITCODE){exit $LASTEXITCODE}

node --experimental-test-coverage --test "vscode/sharphdl/*.test.js"
if ($LASTEXITCODE) { throw 'Editor tests failed' }
$v=Join-Path $p 'build/docs-venv/Scripts/python.exe'
if(!(Test-Path -LiteralPath $v -PathType Leaf)){throw 'venv missing'}
$specs=git ls-files '*.sdoc'
& $v -c 'from strictdoc.cli.main import main; main()' export @specs --formats json --no-parallelization --output-dir "$n/strict"
if($LASTEXITCODE){exit $LASTEXITCODE}
$dll=Join-Path $n 'command/bin/SharpHDL.DocBuilder/release/SharpHDL.DocBuilder.dll'
dotnet fsi "--reference:$dll" --exec tests/check-requirements-export.fsx $p "$n/strict/json/index.json"
if ($LASTEXITCODE) { throw 'Trace validation failed' }
dotnet test tests/SharpHDL.ExternalHdlTests -c Release -m:2 -nr:false --artifacts-path "$n/build" --filter 'FullyQualifiedName~VeloFormal_proves' --logger trx --results-directory "$n/vf"
```

On an isolated snapshot with the same SDK and Stryker 5.2.0, from
tests/SharpHDL.UnitTests run each of
`dotnet stryker --config-file stryker-table.json --concurrency 2 --output "$n/mut-table"`
and `dotnet stryker --config-file stryker-regions.json --concurrency 2 --output "$n/mut-regions"`.
Use fresh output paths for replays. The regions replay uses the updated
ScheduledRegionTests source with the same compiler blob 48351105ae746771a8425a88d2c3181e030c6a1a.

For Linux supply the generated files in the existing run directory and
use a subshell for OSS CAD Suite to avoid changing the simulator selection.

```bash
set -euo pipefail
out="$CODEX_ARTIFACT_ROOT"
test -d "$out" && test -d tests || exit 2
for t in scheduled documentation z80; do bash "tools/run-$t-fuzz.sh" 120; done
(
  test -d "$out/oss-cad-suite/bin"
  export PATH="$out/oss-cad-suite/bin:$PATH"
  dotnet test tests/SharpHDL.ExternalHdlTests -c Release -m:2 -nr:false --artifacts-path "$out/gowin-build" --filter 'FullyQualifiedName~GowinBitstreamRunner_and_Timing' --logger trx --results-directory "$out/gowin"
)
bench=$(realpath tests/dynamic-loop.sv)
cd "$out"
iverilog -g2012 -s tb -o dynamic.vvp Direct.v Buffered.v "$bench"
vvp dynamic.vvp
verilator --binary --timing -j 2 --top-module tb Direct.v Buffered.v "$bench"
./obj_dir/Vtb
```
