# Application command coverage

Inventory updated on 2026-12-14 from baseline c750a47. A typed boundary
is implemented separately from a shared registration or MCP adapter. Rows
marked open require implementation. This inventory describes source coverage;
executed qualification has its own scope in the verification records.

| Surface and operations | Current boundary | Shared registry / MCP |
| --- | --- | --- |
| ToolCli run, list | ToolCommandRegistry and HdlToolRunner manifest | Implemented with stdio MCP |
| DocBuilder build | Shared typed registration and BuildCampaign terminal result | Implemented with stdio MCP |
| EquivalenceCli qualify | Shared typed registration and BuildCampaign terminal result | Implemented with stdio MCP |
| iCE40 build, Gowin build, VeloFormal, Verilator | Typed runner registrations | Implemented with stdio MCP |
| Certifying build, timing attribution, formal counterexample | Typed runner registrations | Implemented with stdio MCP |
| Unified CLI list, elaborate, simulate, diagram, inspect, debug-tui | DesignCommands with per-invocation writers | Registered, scripted debugging requires Script |
| Unified CLI build-tang20k | Calls the shared Gowin runner | Gowin build registered with MCP |
| Unified CLI flash | DesignCommands hardware adapter | Registered, hardware execution unverified |
| Provenance generation | ProvenanceCommand, console and stdio | sharphdl_provenance_generate |
| Live targets/target, state, reset, step/stepBack/run, watches, breakpoints, memory, VCD, snapshot, schematic, hierarchy, pipeline-trace | DebugCommands and UnifiedDebugService | Registered, one session per server |
| VS Code buildDesign, runDesign | Shared editor dispatcher, typed outcomes | Editor bridge |
| VS Code selectAndBuildDesign, selectAndRunDesign | Interactive adapters to editor dispatcher | UI adapters |
| VS Code verilatorLint | Task adapter | Editor bridge |
| VS Code verifyTinyRisc, setupTools | Make task adapters | Editor bridge |
| VS Code refreshVerification, refreshProjects | Explorer refresh callbacks | Editor bridge |
| VS Code openVerificationFile | Delegates to vscode.open | Editor bridge |
| VS Code jumpToMapped, showMappedSignals, openWaveforms | Interactive project adapters | Editor bridge |
| VS Code generateProvenance | Make task adapter | Editor bridge |
| VS Code addHardwareBreakpoint, clearHardwareBreakpoints | Shared dispatchBreakpoint handler with DAP custom requests | Editor bridge, separate from server debug session |
| DAP initialize, launch, configurationDone, threads, stackTrace, scopes, variables, evaluate, next, stepIn, stepOut, stepBack, continue, pause, setBreakpoints, disconnect | Protocol adapter to the unified debug service | DAP bridge |
| Z80Demo, CoreHlsDemo, CilCoreDemo, AxiFirRtlDemo | Specialized console entry points | WorkloadCommands |
| MultiplierBench, SimulatorBench, SimulatorBenchmarks, ScheduledBench, NativeTinyRisc | Benchmark entry points | WorkloadCommands |
| DocumentationFuzz, ScheduledFuzz, Z80Fuzz | Campaign entry points | WorkloadCommands |

The first shared command is `sharphdl.tool.run`. It accepts a typed request
containing executable, distinct arguments, working directory, new evidence
directory and timeout in milliseconds. It returns the existing execution
manifest and a typed boundary outcome with the established CLI exit mapping.
Cancellation propagates to the existing process runner. Execution can change
files through the selected executable and has no general undo operation.
Callers select trusted local executables, as with the existing CLI.

The server exposes 87 registrations. The existing 38 are joined by 14 editor
commands, 16 DAP requests and 19 fixed workloads. Selection dialogs remain UI
adapters over explicit operations. The extension uses the
[VS Code MCP provider](https://code.visualstudio.com/api/extension-guides/ai/mcp)
and Node net paired with .NET named pipes. This reuses the installed runtime
and avoids another server dependency. It needs a local trusted host and a
configured sharphdl.mcpAssembly. Reload after changing it. Pipe access is
local and does not provide application-level authentication. DAP requests
share one extension-owned adapter distinct from manual debug sessions.
Continue acknowledges dispatch, not eventual completion. Cancelling a pipe
cannot undo edits, processes or debug steps already completed.

ToolCli workloads lists stable IDs. ToolCli workload sharphdl.demo.core
takes a single JSON argument containing workspace, evidenceDirectory (fresh)
and outputDirectory (existing). Use absolute paths and a trusted checkout.
MCP uses sharphdl_demo_core and wraps the same object in request.
Use the same convention for bench and fuzz names. Managed workloads run the
existing Release projects. AFL++ launchers require Linux and seconds in
1..3600. A Windows caller can explicitly request `useWsl: true` to run the
three Linux fuzzers with the default WSL distribution. The adapter needs
bash, tar, dotnet 10 and AFL++ there. It copies trusted source to a fresh
/tmp directory and prints the path. Keep space for source and findings.
Existing scripts retain their own corpus and output policies.
Use isolated workspaces for concurrent runs. Success describes the child
process exit. Check retained reports for measurements and campaign findings.
There is no general undo. See [editor evidence](verification/overlap-c750a47.md)
and [Linux qualification of the 19 workload routes](verification/workloads-2fecac8.md).
The scheduled benchmark filter now requires both measured cases. Failed
worker builds and empty reports are errors. Use the evidence checker in
tests/qualify-workloads.fsx to check a retained batch.
For stdio MCP use [WorkloadReplay](verification/windows-mcp-6dbf7cb.md).

## Reuse decision

Retain the BCL Process backend and HdlToolRunner for bounded logs, cancellation
and retained manifests. Moving boundary validation into SharpHDL.Tooling permits
reuse without adding another process library. CliWrap would require adapting
those existing contracts and is unnecessary for this slice.

Use the official ModelContextProtocol C# SDK for stdio transport, discovery,
JSON schemas and protocol cancellation. Keep the SDK in the MCP adapter so
core tooling and the CLI retain their current dependency boundary. The SDK
2.4.0 package declares Apache-2.0 and introduces hosting and JSON dependencies in the adapter.
Its version is pinned in the project file and exercised through a real client.
Writing a JSON-RPC server would duplicate protocol behavior and increase the
maintenance burden. HTTP hosting and remote authentication are outside this
local stdio slice.
[Official SDK](https://github.com/modelcontextprotocol/csharp-sdk)
[Pinned package metadata](https://www.nuget.org/packages/ModelContextProtocol/2.4.0)

## Implementation and acceptance

1. Commit this inventory and maintain the partial RAIL-MCP-001 requirement.
2. Add typed tool request/result and a registry in SharpHDL.Tooling. Route the
   existing CLI through it while preserving its syntax, failure exits and logs.
   Exercise malformed input, missing tools, subprocess failure and cancellation.
3. Add the stdio SDK adapter. Generate discovery from the registry entry and
   call the same handler. Exercise discovery, schema, malformed input, tool
   failure and cancellation over the real stdio protocol. Retain measured
   coverage and scope limitations with local commits.

The Dafny exit-code experiment remains applicable to the campaign boundary.
This slice reuses the runner's existing semantics and tests its integration.

The implemented adapter is documented with reproducible launch parameters.
[MCP tool server](../tools/SharpHDL.Mcp/README.md)

## Campaign registration continuation

DocumentationCommand and EquivalenceCommand expose RegisteredCommand values
containing a descriptor and a typed invocation delegate. Their console
adapters call those delegates through the existing Ctrl+C/JSON/exit adapter.
MCP generates tool metadata and invokes the same registrations through a
generic protocol adapter. Campaign ownership, cancellation and atomic completion
publication remain in BuildCampaign.

The implementations remain in their existing managed tool assemblies, which
MCP references directly. This preserves their dependency ownership and the
existing DocumentationCatalog assembly identity. The MCP deployment now includes
the documentation and qualification dependencies, including Z3. Core tooling
continues to depend on the BCL. No new package was needed for this extension.
The qualification CLI installs its own Trace listener to retain stdout case
progress and the terminal JSON result. Programmatic execution uses Trace
without installing a console listener, keeping protocol stdout clean.
