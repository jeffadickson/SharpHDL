# Counted CIL and command evidence, 2026-12-14

Base c750a47, command commit e46fc6c and scheduler commit 41161dd. Windows SDK 10.0.405, Node
24.20.0. Raw reports in the SharpHDL-follow-521b-1214 artifact directory.
SCHED-AUTO-001 and RAIL-MCP-001 remain partial.
StrictDoc JSON export of tracked sdoc files and tests/check-requirements-export.fsx
validated 70 mappings, including 35 partial, 26 verified bounded, eight
historical and one draft.

## Counted reduction

The test methods are actual optimized CIL. Use dotnet test on
tests/SharpHDL.UnitTests with -c Release, --filter
'FullyQualifiedName~LoopPipelineTests|FullyQualifiedName~DynamicLoopTests',
--settings tests/SharpHDL.UnitTests/coverage.runsettings and
--collect:'XPlat Code Coverage'. Seed 121415 varies enabled edges.
The independent CLR oracle executes on arrays that persist across calls.
The initial eight tests passed before adding read forwarding and timeout checks.
The added test exposed a duplicate reservation for one physical read. Moving
the second logical source location out of physical reservation validation
fixed the rejection. Final run passed nine, failed zero, skipped zero.
Coverlet measured 1174/24919 lines and 1162/16861 branches across included
production assemblies. The CilCompiler entry in CountedLoopPipeline.cs
measured 100% lines and 88.42% branches. This is a focused test selection.

Run dotnet fsi with --reference for each SharpHDL*.dll in the Release unit
test binary directory and --exec tests/emit-counted.fsx followed by an
existing output directory. Replay Feedback.v and Dot.v with tests/counted-loop.sv,
Icarus -g2012 -s tb then vvp, or Verilator --binary --timing --top-module tb.
Both simulators passed 12 phase resets and five transactions. Holding the
generated Dot index at zero instead of advancing it failed the dot II assertion
at time 166 in Icarus. This was one deliberate RTL mutation.

| Kernel | SHA256 | II | Depth | Generic cells | Routed MHz |
|---|---|---:|---:|---:|---:|
| Dot | fe1309c0e1f423bc3396dedf126b8e9471eccf2733463e1f7c7d5f55160450bb | 1 | 3 | 1403 | 77.70 |
| Feedback | 6a6c6859bb292bc5181a40de045eebf844276d7685d3c2b558be3c0f29369292 | 2 | 4 | 3007 | 62.40 |

WSL Yosys read_verilog, synth -top h_Dot or h_Feedback, check -assert,
stat. Separate OSS CAD Suite synth_ice40 -top with JSON output to nextpnr-ice40
--hx8k --package ct256 --freq 12 --seed 121415. Automatic pin assignment.
These are single-seed post-route estimates. No physical board qualification.
The modulo validator checks fixed placements. Arbitrary CFGs, operator
profile exploration and a proof of global optimality are outside this evidence.

## Command integration

* dotnet test tests/SharpHDL.CommandTests -c Release --collect:'XPlat Code Coverage'
  passed 22, failed 0, skipped 0. Coverlet across included assemblies measured
  2723/24285 lines and 1259/17026 branches. This includes real stdio discovery,
  malformed inputs and pre-cancellation checks.
* With SHARPHDL_MCP_DLL pointing to the Release server, node
  --experimental-test-coverage --test "vscode/sharphdl/*.test.js" passed
  20, failed 0, skipped 0. Lines 51.34%, branches 73.91%. The real stdio
  server used a controlled editor host. Separately the real DAP adapter
  used a loopback HTTP fixture. Installed VS Code with isolated user and
  extension directories passed test/extensionHost.test.js for activation,
  VCD webview, breakpoint, rewind and pause. VS Code logged an agent host
  shutdown warning and exited 0. Provider discovery inside VS Code and
  visual presentation were not manually checked.
* ToolCli workload sharphdl.demo.core with an existing checkout, new evidence
  path, empty output directory and timeoutMilliseconds 900000 exited 0.
  CoreHlsElastic.v and CoreHlsElasticNative.v were 4384 and 2132 bytes.
  Other workload modes were not individually run. No new full AFL++ or
  Stryker campaign, full solution run, CI or Native AOT qualification.
