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
