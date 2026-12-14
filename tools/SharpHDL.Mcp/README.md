# Local tool execution through MCP

The stdio server exposes 87 typed command registrations.

For the 14 editor and 16 DAP tools, configure `sharphdl.mcpAssembly` with
the absolute path of SharpHDL.Mcp.dll in a trusted workspace and select the
SharpHDL server from the extension's MCP provider. Standalone servers
without the editor connection report Unavailable for those tools.
Use `sharphdl_editor_refreshProjects` with `{"request":{}}` to check the bridge.
Pass DAP arguments in request.arguments. Project commands take workspaceUri
and projectId. See [the inventory](../../docs/COMMAND_COVERAGE.md) for
session boundaries and the 19 workload registrations.
Pass an existing SharpHDL checkout as `request.workspace` to
`sharphdl_provenance_generate`. This replaces the polynomial Verilog and
source map in generated/vscode. Check the returned mappings count. A
workspace outside the compiled source tree can yield zero source matches.
The eight `sharphdl_design_` suffixes are `list`, `elaborate`, `simulate`,
`diagram`, `inspect`, `debug_tui`, `build_tang20k` and `flash`. Pass CLI options
as camel-case string fields inside `request`, including `cycles` and `snapshotIn`.
The result has `exitCode`, `output` and `error`. Supply an explicit script to
`debug_tui`. File generation and physical programming have no automatic undo.

Each stdio server has an independent debugger. The `sharphdl_debug_` suffixes
are `targets`, `target`, `state`, `reset`, `step`, `stepBack`, `run`, `watch`,
`unwatch`, `break`, `clear`, `read`, `write`, `vcd`, `snapshot`, `restore`,
`schematic`, `hierarchy` and `trace`. Use `{"request":{}}` for state, or
`{"request":{"step":{"steps":1,"valid":true,"data":7,"ready":true}}}`
for a pipeline step. Read `success`, `statusCode`, `payload` and `error`.
Use stepBack where supported. Reset and target switches discard session state.

`sharphdl_tool_run` invokes `sharphdl.tool.run`, also used by ToolCli.
It executes the caller's trusted local program, can modify files, and has no
general undo operation. Run it with the same permissions as the local CLI.

Build from the SharpHDL root using an existing artifact directory.

```powershell
if (!(Test-Path -LiteralPath tools/SharpHDL.Mcp -PathType Container)) { throw 'Missing MCP project' }
if (!(Test-Path -LiteralPath $artifacts -PathType Container)) { throw 'Missing artifact root' }
dotnet build tools/SharpHDL.Mcp -c Release --artifacts-path $artifacts
if ($LASTEXITCODE) { throw 'MCP build failed' }
```

Configure an MCP client to launch `dotnet` with arguments
`["<artifacts>/bin/SharpHDL.Mcp/release/SharpHDL.Mcp.dll"]`.
Use the absolute path on the host. Logs go to stderr and stdout carries the
MCP protocol. The SDK handles initialization, discovery and cancellation.

`tools/list` advertises the tool runner with the following request shape.

```json
{
  "name": "sharphdl_tool_run",
  "arguments": {
    "request": {
      "executable": "yosys",
      "arguments": ["-V"],
      "workingDirectory": "/existing/workspace",
      "evidenceDirectory": "/existing/artifacts/new-run",
      "timeoutMilliseconds": 10000
    }
  }
}
```

The working directory and evidence parent must exist. The evidence directory
must be new. Executable names resolve through PATH and explicit absolute
executables retain the runner's missing-executable outcome. Relative paths
resolve against the server process working directory, as they do in ToolCli.

Results contain operation, typed status, exitCode, diagnostic and available
evidence and manifest. Failed operations set MCP `isError`. Schema errors
are handled by the SDK. A client can cancel the protocol request. Once the
runner finishes cancellation cleanup, its retained manifest records Cancelled.
The client can already have observed cancellation before the file is published.
Ordinary process trees are covered by the runner. Detached processes remain
outside its cleanup contract.

ToolCli retains its positional syntax and supports registry discovery with
`list`. This example uses the same handler.

```powershell
if (!(Test-Path -LiteralPath tools/SharpHDL.ToolCli -PathType Container)) { throw 'Missing tool CLI' }
dotnet run --project tools/SharpHDL.ToolCli -- list
```

The adapter pins ModelContextProtocol 2.4.0 and Microsoft.Extensions.Hosting
10.0.14. The SDK package declares Apache-2.0. Keeping it in this project
preserves the dependency boundary of the existing runner. HTTP hosting,
authentication and broader host qualification are open work.

Nine additional tools invoke the same typed registrations as the campaign CLIs and RTL/formal/simulation/certifying/timing runners.

| MCP tool | Request fields |
| --- | --- |
| `sharphdl_documentation_build` | `repository`, `outputDirectory`, `sphinxPython`, `strictDocPython` |
| `sharphdl_equivalence_qualify` | `evidenceDirectory`, optional `solverOnly` |
| `sharphdl_rtl_ice40_build` | `rtlilPath`, `pcfPath`, `topModule`, `device`, `package`, `frequencyMHz`, `evidenceDirectory`, optional `timeoutMilliseconds` |
| `sharphdl_rtl_gowin_build` | `rtlilPath`, `cstPath`, `topModule`, `device`, `family`, `frequencyMHz`, `evidenceDirectory`, optional `toolchainBinDirectory`, `timeoutMilliseconds` |
| `sharphdl_formal_veloformal` | `mode`, `rtlPath`, `evidenceDirectory`, optional `specPath`, `topModule`, `engine`, `depth`, `graySignal`, `executablePath`, `timeoutMilliseconds`, `multiClock`, `reportPath`, `gateRtlPath`, `gateTopModule`, `latencyGold`, `latencyGate`, `skipCycles`, `resetSignal`, `resetActiveLow`, `wrEnSignal`, `rdEnSignal`, `addrSignal`, `wDataSignal`, `rDataSignal`, `fsmSignal`, `checkOverflow`, `vcdDirectory`, `vcdPath`, `xTargetSignals`, `xSourceSignals` |
| `sharphdl_sim_verilator` | `mode` (`lint`/`sim`), `rtlPath`, `topModule`, `evidenceDirectory`, optional `testbenchCppPath`, `toolchainBinDirectory`, `timeoutMilliseconds` |
| `sharphdl_certify_equiv` | `goldRtlPath`, `gateRtlPath`, `latencyGold`, `evidenceDirectory`, optional `goldTopModule`, `gateTopModule`, `latencyGate`, `skipCycles`, `depth`, `engine`, `retimingWitnessJsonPath`, `veloFormalExecutablePath`, `timeoutMilliseconds` |
| `sharphdl_timing_attribute` | `pnrLogPath`, `evidenceDirectory`, optional `synthJsonPath`, `sourceMapPath` |
| `sharphdl_formal_counterexample` | `vcdPath`, `evidenceDirectory`, optional `sourceMapPath`, `maxFrames` |

Wrap these fields in the `request` argument, as for the runner. Campaign
results contain operation, status, stage, diagnostic and evidence locations.
Failures set `isError`. The campaign CLIs retain their positional arguments,
Ctrl+C handling and terminal JSON/exit contract. Case progress is sent through
Trace with a console listener installed only by the qualification CLI.
The qualification result describes the existing bounded case suite. It does
not accept arbitrary designs. Z3-only execution requires `solverOnly: true`.
Independent RTL checks additionally require Yosys.

The MCP deployment references the existing documentation and qualification
assemblies and therefore carries their dependencies, including Z3. It does
not start their console entry points. Native solver setup and the explicitly
selected Python environments follow the campaign CLI instructions.

Run `dotnet test tests/SharpHDL.CommandTests -c Release` for actual SDK
client/server integration, with the repository's artifact policies applied.
Ordinary verification uses OS-managed memory and paging. Mutation testing retains
runaway monitoring. The tests launch real processes and retain their evidence.
[Coverage inventory and reuse decision](../../docs/COMMAND_COVERAGE.md)
