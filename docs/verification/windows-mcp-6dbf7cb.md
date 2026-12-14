# Windows stdio MCP workload qualification, 2026-12-14

RAIL-MCP-001 remains partial. Windows 10.0.26300, .NET SDK 10.0.405,
runtime 10.0.16. Workloads used a disposable archive of 6dbf7cb with
tools/run-wsl-fuzz.sh added. Server built with WorkloadCommands.cs changes
before compiler edits. This qualifies command execution separately from
[compiler verification](control-6dbf7cb.md). CI off, Native AOT deferred.

| Input | SHA256 |
|---|---|
| Source tar before WSL adapter | 6C6D48FE45974C55580157812FEB0925401D5222C736B1EADAB9682C01D1E71B |
| SharpHDL.Mcp.dll | ABC8453847C9CC3E91D744B2A2B636E28968B64EC0936EF421D1F7FECFA1C649 |
| WorkloadReplay.dll | 676FF403BA877228B8BEE8BA8FDFA93B0EA3BECC56AEF152E6EE93FA3B4C1A08 |

## Replay

Use the existing ModelContextProtocol 2.4.0 SDK for discovery and typed
stdio calls. This checks transport, schema and response handling at the
cost of a separate process. The client explicitly opts into WSL on Windows.
Use a trusted disposable checkout with generated/tinyrisc/hello_world.hex.
The native TinyRISC demo writes into that checkout. The example assumes
existing absolute checkout and fresh evidence directories and repository
root as working directory.

```powershell
if (!(Test-Path -LiteralPath $checkout -PathType Container) -or
    !(Test-Path -LiteralPath $evidence -PathType Container)) { throw 'Missing directory' }
$env:DOTNET_PROCESSOR_COUNT=2
dotnet build tools/SharpHDL.Mcp -c Release -m:2
if ($LASTEXITCODE) { throw 'MCP build failed' }
$server = Resolve-Path tools/SharpHDL.Mcp/bin/Release/net10.0/SharpHDL.Mcp.dll
dotnet run -c Release --project tests/WorkloadReplay -- $server $checkout $evidence
if ($LASTEXITCODE) { throw 'MCP calls failed' }
dotnet fsi --exec tests/qualify-workloads.fsx $evidence
if ($LASTEXITCODE) { throw 'Evidence failed' }
```

Actual build outputs used separate --artifacts-path directories mcp and
client. Ran dotnet WorkloadReplay.dll with server, checkout and evidence
paths followed by disjoint full IDs in four batches (fuzz, AXI, other
demos, benchmarks). Each used its own MCP session, fresh per-ID paths and
the same inventory. Each timeout was 3600000 ms. No controlled performance
comparison under concurrent load. Raw manifests, requests and logs retained
under SharpHDL-win-6dbf-1214/runs in the local artifact root.

Windows dotnet test tests/SharpHDL.CommandTests -c Release -m:2
--collect:'XPlat Code Coverage' passed 23, failed 0, skipped 0.
Coverlet measured 2734/24342 lines and 1276/17115 branches across loaded
assemblies. An altered stderr capture failed qualification. The WSL script
rejected unknown and scheduled 3601 with exit 2. WSL process cancellation
across OS boundaries and native Windows AFL++ are unqualified.

## Workload checks

- demo.cil and demo.core each emitted both designs. demo.native_tinyrisc
  produced HelloWorld.v. demo.z80 ran 3504 independent vectors, 267 program
  edges and 5600 Core nodes.
- demo.axi, demo.axi_atomic, demo.axi_ram, demo.axi_scheduled, demo.axi_suite
  and demo.axi_table produced RTL with corresponding replay benches.
  File presence alone does not establish functional HDL equivalence.
- bench.conformance checked compiled/reference results. bench.multiplier
  produced multiplier HDL. BenchmarkDotNet executed all four bench.observation
  and both bench.scheduled cases.
- Windows wsl.exe launched AFL++ 4.09c for 180 seconds per target.
  fuzz.documentation and fuzz.scheduled used seed 261026 and recorded
  201067 and 863 executions respectively. fuzz.z80 used seed 261027
  and recorded 674. Zero saved crashes, saved hangs or skipped timeout
  seeds in the retained summaries. These are finite campaigns.
- bench.simulator matched final register state. bench.tinyrisc matched
  three 200000-edge trials with trace f15dd42a4544d121.

Final FSI verification passed 19/19 with zero retries. The Windows server
and client used stdio throughout. Sixteen processes ran on Windows and three
used the Linux engine through WSL. StrictDoc JSON export and the trace checker
validated 70 rows (35 partial, 26 verified bounded, eight historical, one draft).
