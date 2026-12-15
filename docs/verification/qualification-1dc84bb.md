# Regression and Windows MCP qualification from 1dc84bb

## SCHED-PARITY-001

The Windows OSS CAD Suite 20261028 bridge replay exposed a declaration
order error in the Core emitter. Icarus 14.0 (gd95f2401b) rejected a
reference to n_2 on line 13 preceding its declaration on line 38, followed
by signed cast errors. Linux Icarus 12.0 accepted this input. Declare input
aliases, including state, before traversing the topologically ordered
operators. Port names, node numbers, widths, reset semantics and clocks
are unchanged. Generated text order changes. No new dependencies.

The new Input_and_state_aliases_precede_their_first_use regression inspects
the first occurrence of each alias. On Linux all six CoreVerilogEmitterTests
passed. On Windows the same seven external tests excluding Docker went from
6 passed, 1 failed to 7 passed, 0 failed or skipped after the correction.
The bridge test now retains compilation diagnostics in the assertion.
It compares the two RTL emitters over 16 cycles. These are finite checks.

Use Windows SDK 10.0.405 in Release. Put both bin and lib of the existing
OSS CAD Suite on the process PATH (Yosys 0.70+255, Icarus 14.0), set
SHARPHDL_VELOFORMAL to the 0.1.0 executable with the digest in
[prior qualification](loop-followup-521b20e.md), and run from the repository
root with a fresh existing artifact directory supplied as $n.

```powershell
if (!(Test-Path -LiteralPath $n -PathType Container)) { throw 'Missing output root' }
dotnet test tests/SharpHDL.ExternalHdlTests -c Release -m:2 --filter 'FullyQualifiedName!~ContainerHdlVerificationTests' --artifacts-path "$n/extwin" --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --results-directory "$n/results/ext4" --logger trx
if ($LASTEXITCODE) { throw 'External tests failed' }
```

Initial Windows attempts lacked the OSS CAD libraries and VeloFormal
selection. Docker tests run under Linux. No board measurements or blanket
equivalence claims. SCHED-PARITY-001 remains partial.

## Full regression with the 27b4945 source changes

No CI runs or Native AOT builds. Windows SDK 10.0.405 and WSL Linux
SDK 10.0.402. The clean starting archive had SHA256
F5C137FC46122CA977AE66FF422A0416EBB4D25663494F6E7780D01A32856D43.
The corrected runs overlaid the three changed C# files. Raw Windows
results are under SharpHDL-five-1dc8-1214 in the artifact root.
WSL results are under /tmp/shdl-five1dc8-1214, separate from Windows.
Do not build into an active Coverlet output directory.

### Linux

| Project | Passed | Covered lines | Covered branches |
|---|---:|---:|---:|
| Unit | 639 | 19280/25187 | 10540/17186 |
| Command | 23 | 2731/24563 | 1268/17385 |
| Documentation | 4 | 88/2777 | 135/1408 |
| Benchmark | 8 | 446/14236 | 296/8191 |
| Verification | 74 | 474/18436 | 471/13704 |
| Integration | 1 | unavailable | unavailable |
| ExternalHdl excluding VeloFormal | 7 | 3605/23162 | 1342/16222 |

756 passed, zero failed or skipped among selected cases. The other external
case ran on Windows. The unit run measured 92.52% lines and 76.87% branches
for the CoreVerilogEmitter class. Coverage is per project across included
assemblies. The container project has no collector. Docker ran a 40-cycle
Icarus counter check. The first archive passed 638 unit tests but picked
up native Z3 4.8.12, failing one command and 70 verification cases. The
first external run lacked VeloFormal and nextpnr. Source the repository
setup script to select and hash-check the required 4.12.2 version and
append the OSS CAD Suite Linux 20261214 bin directory for Gowin tools.
The earlier system tools remain first on PATH, including Icarus 12 and
Yosys 0.33. From a fresh complete checkout with existing output directory
and OSS bin path supplied, reproduce the checks in Bash.

```bash
set -euo pipefail
test -d "$out" && test -d "$ossbin" && test -d tests || exit 2
export CODEX_ARTIFACT_ROOT="$out" DOTNET_PROCESSOR_COUNT=3
dotnet test tests/SharpHDL.UnitTests -c Release -m:3 --filter 'FullyQualifiedName~CoreVerilogEmitterTests' --logger trx --results-directory "$out/Focused"
dotnet test tests/SharpHDL.UnitTests -c Release --no-build --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --results-directory "$out/FinalUnit" --logger trx
export DOTNET_PROCESSOR_COUNT=2
source tools/setup-z3-linux.sh
export PATH="$PATH:$ossbin"

bad=0
for s in Command Documentation Benchmark Verification Integration ExternalHdl;do
  echo "$s $(date)"
  args=()
  if [[ $s == ExternalHdl ]];then args+=(--filter 'FullyQualifiedName!~VeloFormal');fi
  if [[ $s != Integration ]];then args+=(--collect:'XPlat Code Coverage');fi
  dotnet test "tests/SharpHDL.${s}Tests" -c Release -m:2 --artifacts-path "$out/other" "${args[@]}" --results-directory "$out/Final$s" --logger trx > "$out/Final$s.log" 2>&1 || bad=1
  tail -7 "$out/Final$s.log"
done
exit "$bad"
```

## RAIL-MCP-001

Use the [Windows stdio procedure](windows-mcp-6dbf7cb.md) with the
current repository adapter. Build server and client into separate output
roots. Use a disposable checkout including the tracked TinyRISC hex.
The six disjoint sessions ran fuzz.z80 first to create the discovery
inventory, then the other two fuzz targets separately, all benchmarks,
all AXI demos, and the other demos. WorkloadReplay uses fully qualified
IDs prefixed with sharphdl. The Windows client and server use stdio,
16 native Windows routes and three explicit WSL routes. The initial
archive passed 19/19. The corrected run used separate post/runs evidence.

* Corrected server SHA256 D2E810530430471B944FAC63F83BF494F5EDED52A838C0779AF79474C3E04C6B
* Client SHA256 BAB2C22F86138DB1F99174F53190C173A2D9BA11CB077C1962AD6F52E8823F6B
* AFL++ ran for 180 seconds per target. Documentation 240964 and scheduled
  1628 executions (seed 261026), Z80 878 (seed 261027). Zero saved crashes
  or hangs. Finite runs cannot establish absence of faults.
* Z80 checked 3504 independent vectors, 267 program edges and 5600 nodes.
  Linux Icarus replayed 56514 edges from the Windows output. All 46 AXI
  and scheduled replay benches passed, as did four conformance designs
  (accumulator 241, FSM 241, memory 321, pipeline 253 edges).
  In a scratch copy of each populated output directory, keep the vector
  files alongside the generated RTL. For each matching pair use
  `iverilog -g2012 -s tb -o sim.vvp NAME.v NAME_tb.sv` followed by
  `vvp sim.vvp` and check the PASS token. For conformance use top
  tb_conformance and NAME_tb.v. No target timing or speedup inferred.

The corrected Windows replay passed 19/19 without retries, including
four observation and two scheduled BenchmarkDotNet cases. TinyRISC matched
three 200000-edge trials, trace f15dd42a4544d121. Simulator final registers
matched. Concurrent work makes these runs unsuitable for performance
comparisons. See [per-operation digests](qualification-1dc84bb.json).
Run `dotnet fsi --exec tests/qualify-workloads.fsx "$n/post/runs"`
after confirming the evidence directory exists. The checker validates
both stream sizes and selected output content. SHA256 digests record
the retained files separately. StrictDoc export and trace checking passed
70 rows with 35 partial, 26 verified bounded, eight historical and one draft.
No new mutation campaign was run for this emitter fix.

## Windows results for 27b4945

| Project | Passed | Covered lines | Covered branches |
|---|---:|---:|---:|
| Unit | 639 | 19454/25187 | 10598/17186 |
| Command | 23 | 2734/24563 | 1276/17385 |
| Documentation, NTFS retry | 4 | 663/2777 | 213/1408 |
| Benchmark | 8 | 446/14236 | 296/8191 |
| Verification | 74 | 474/18436 | 471/13704 |
| ExternalHdl excluding Docker | 7 | 3992/23162 | 1517/16222 |

755 passed across the selected Windows runs, zero skipped. Two Docker
cases were unavailable natively, including the Testcontainers project.
Linux covered both. Windows covered VeloFormal retiming equivalence
(bundle and verdict only). Across platforms 757 distinct xUnit cases
passed, without a single-platform claim. Optional tool paths inside
tests can return early. The RV32I SoC test TRX confirms Tang Nano and
Primer 20K bitstreams of 4620184 bytes each, estimated Fmax 67.46 and
65.74 MHz respectively for 27 MHz constraints. No board flashed.
The earlier Windows archive failed 13 unit cases without HDL tools and
GCC. A subsequent pre-fix run passed 637/638 with nextpnr timing out on
Nano. The corrected build passed the full unit project at unchanged limits.

Add MSYS2 UCRT64 GCC 16.2.0 to the test process PATH alongside the OSS
tools described above. Use a fresh existing output root. The original
batch used exFAT for TEMP, causing the documentation junction fixture to
fail (3/4). Repeating that project with --no-build and the normal NTFS
temporary directory passed. Keep build outputs and TRX on the artifact
drive and leave TEMP on NTFS for the following commands.

```powershell
if (!(Test-Path -LiteralPath $n -PathType Container) -or
    !(Test-Path -LiteralPath $env:TEMP -PathType Container)) { throw 'Missing directories' }
$env:DOTNET_PROCESSOR_COUNT=2
foreach ($s in 'Unit','Command','Documentation','Benchmark','Verification') {
    dotnet test "tests/SharpHDL.${s}Tests" -c Release -m:2 --artifacts-path "$n/finalwin" --settings tests/SharpHDL.UnitTests/coverage.runsettings --collect:'XPlat Code Coverage' --results-directory "$n/finalresults/$s" --logger trx
    if ($LASTEXITCODE) { throw "Failed $s" }
}
```
