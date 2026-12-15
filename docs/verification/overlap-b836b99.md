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

## Shared single-cycle arithmetic on 57c7398

Same command after adding SharedMath. 37 passed, zero failed or skipped.
Across instrumented assemblies, 1533/25187 lines (6.08%) and 1575/17186
branches (9.16%). The CilCompiler class entry for CountedLoopPipeline.cs
reports 98.23% lines and 87.81% branches. Matrix stall seed 121421.
SharedMath checks one multiply and one named add lane, cycle counts,
stalls, bounds faults and incompatible options. The subtract binding lacks a
dedicated differential example. With both sharing options, the graph passed
lengths 0, 6, 7 and 2 under stalls, II 64 and depth 69. Existing guarded resource binding handles multiplexing and
checks per-state capacity separately from the modulo validator. No new
dependency or claim of optimal placement.

### Generated hardware

From the Release test build above, use Bash with a fresh existing output
directory supplied as the first argument. Keep the test DLLs separate
from any active coverage instrumentation.

```bash
set -euo pipefail
out=${1:?output directory}
test -d "$out"
bin=tests/SharpHDL.UnitTests/bin/Release/net10.0
test -d "$bin"
refs=()
for dll in "$bin"/SharpHDL*.dll "$bin"/QuikGraph.dll; do refs+=("--reference:$dll"); done
dotnet fsi "${refs[@]}" --exec tests/check-shared-serial.fsx
dotnet fsi "${refs[@]}" --exec tests/emit-overlap.fsx "$out"
cp tests/overlap.sv "$out"
cd "$out"
for name in SharedMath OddRead Matrix;do
  def=-DSHARED; check=''
  case $name in
    SharedMath) check='select -assert-count 1 t:$mul;' ;;
    Matrix) def=-DMATRIX ;;
    OddRead) def=-DODD ;;
  esac
  sha256sum "$name.v"
  iverilog -g2012 -s tb "$def" -o "$name.vvp" "$name.v" overlap.sv
  vvp "$name.vvp"
  yosys -p "read_verilog $name.v; prep -top h_$name; $check synth -top h_$name; check -assert" > "$name.y.log"
  tail -4 "$name.y.log"
  verilator --binary --timing -j 2 --Mdir "obj_$name" --top-module tb "$def" "$name.v" overlap.sv > "$name.v.log" 2>&1 || { head -16 "$name.v.log"; exit 1; }
  "./obj_$name/Vtb"
done
```

The testbench exercises 36 transactions per design, varying stalls on
repeated lengths for one-dimensional inputs. The original nested stimulus
used the input port as an inner counter. Verilator 5.020 generated a C++
sequence of 8, 9, 1 without redriving zero. This failed immediately after
the first fault sweep in SharedMath. Explicit vector decoding restores
the zero drive. Both Icarus 12.0 and Verilator 5.020 passed 108/108 each.
Yosys 0.33 passed synth and check -assert on all three, including one
pre-synthesis $mul in SharedMath. SharedMath, OddRead and Matrix achieved
II/depth of 3/7, 1/4 and 1/5 respectively. No target timing claim.

Compiler input SHA256 for CountedLoopPipeline.cs
7d809ddb8eb4bcbdf7948ba9e79e92196d20bc0644d7475a6c98afa2e6850cff.
