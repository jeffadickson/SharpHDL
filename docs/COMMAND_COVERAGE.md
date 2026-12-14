# Application command coverage

Inventory updated on 2026-12-14 from baseline 9a32187. A typed boundary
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
| VS Code buildDesign, runDesign | Shared editor dispatcher, typed outcomes | Cross-process registry / MCP open |
| VS Code selectAndBuildDesign, selectAndRunDesign | Interactive adapters to editor dispatcher | UI adapters |
| VS Code verilatorLint | Task adapter | Typed command / MCP open |
| VS Code verifyTinyRisc, setupTools | Make task adapters | Typed command / MCP open |
| VS Code refreshVerification, refreshProjects | Explorer refresh callbacks | Typed command / MCP open |
| VS Code openVerificationFile | Delegates to vscode.open | Typed command / MCP open |
| VS Code jumpToMapped, showMappedSignals, openWaveforms | Interactive project adapters | Typed command / MCP open |
| VS Code generateProvenance | Make task adapter | Typed command / MCP open |
| VS Code addHardwareBreakpoint, clearHardwareBreakpoints | Shared dispatchBreakpoint handler with DAP custom requests | Editor session only. MCP debug break and clear target the server session |
| DAP initialize, launch, configurationDone, threads, stackTrace, scopes, variables, next, stepIn, stepOut, stepBack, continue, pause, setBreakpoints, disconnect | Protocol adapter to the unified debug service | Shared registration / MCP coverage open |
| Z80Demo, CoreHlsDemo, CilCoreDemo, AxiFirRtlDemo | Specialized console entry points | Typed command / MCP open |
| MultiplierBench, SimulatorBench, SimulatorBenchmarks, ScheduledBench, NativeTinyRisc | Benchmark entry points | Typed command / MCP open |
| DocumentationFuzz, ScheduledFuzz, Z80Fuzz | Campaign entry points | Typed command / MCP open |

The first shared command is `sharphdl.tool.run`. It accepts a typed request
containing executable, distinct arguments, working directory, new evidence
directory and timeout in milliseconds. It returns the existing execution
manifest and a typed boundary outcome with the established CLI exit mapping.
Cancellation propagates to the existing process runner. Execution can change
files through the selected executable and has no general undo operation.
Callers select trusted local executables, as with the existing CLI.

The MCP server registers 38 commands including eight design and nineteen debug operations. Their authoritative names and
handlers are composed in tools/SharpHDL.Mcp/Program.cs from DesignCommands.All and DebugCommands.Registrations plus provenance and ten existing tools. The typed live
service and unified CLI advances do not by themselves close RAIL-MCP-001.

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
