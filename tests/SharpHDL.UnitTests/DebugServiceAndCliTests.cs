using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SharpHDL;
using SharpHDL.Core.Rtl;
using SharpHDL.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace SharpHDL.UnitTests;

[Collection(ProcessIntegrationCollection.Name)]
public sealed class DebugServiceAndCliTests
{
    private readonly ITestOutputHelper output;

    public DebugServiceAndCliTests(ITestOutputHelper output) => this.output = output;

    private sealed class CounterRamRtl : Component
    {
        public RtlSignal En => Port("en");
        public RtlSignal WrEn => Port("wr_en");
        public RtlSignal Addr => Port("addr");
        public RtlSignal WData => Port("wdata");
        public RtlSignal Count => Port("count");
        public RtlSignal RData => Port("rdata");

        public CounterRamRtl()
            : base(new Signature([
                Signature.In("en", Shape.Bit),
                Signature.In("wr_en", Shape.Bit),
                Signature.In("addr", Shape.Unsigned(2)),
                Signature.In("wdata", Shape.Unsigned(8)),
                Signature.Out("count", Shape.Unsigned(8)),
                Signature.Out("rdata", Shape.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(8, "cnt_q", init: 0);
            var mem = new RtlMemory(Shape.Unsigned(8), 4, "dbg_ram", [0x11, 0x22, 0x33, 0x44]);
            var rp = mem.AddReadPort("comb");
            var wp = mem.AddWritePort("sync");
            m.AddMemory(mem);

            m.Comb.Drive(rp.Addr, Addr);
            m.Comb.Drive(RData, rp.Data);
            m.Comb.Drive(wp.En, WrEn);
            m.Comb.Drive(wp.Addr, Addr);
            m.Comb.Drive(wp.Data, WData);

            m.If(En, () => m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(8))));
            m.Comb.Drive(Count, cnt);
            return m;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("xUnit", "xUnit1013")]
    public static void CilDebugKernel(HwStream<ushort> input, HwStream<ushort> output)
    {
        while (true)
        {
            ushort v = input.Read();
            ushort shifted = (ushort)(v + 7);
            output.Write((ushort)(shifted * 2));
        }
    }

    [Theory]
    [InlineData(RtlDebugBackend.Interpreted)]
    [InlineData(RtlDebugBackend.Compiled64)]
    [InlineData(RtlDebugBackend.FourState64)]
    [InlineData(RtlDebugBackend.GateLevelAig)]
    public void RtlDebugSession_works_across_backends_with_rewind_watches_breakpoints_and_snapshots(RtlDebugBackend backend)
    {
        var comp = new CounterRamRtl();
        var design = RtlDesign.Elaborate(comp, name: "CounterRamDbg");
        var dbg = new RtlDebugSession(design, backend);

        // Reject hardware-driven output and unknown signals without mutating state
        Assert.False(dbg.SetInput("count", 1).Success);
        Assert.False(dbg.SetInput("nonexistent", 1).Success);

        Assert.True(dbg.SetInput("en", 1).Success);
        Assert.True(dbg.AddWatch("count").Success);
        var bp = dbg.AddBreakpoint("count_is_4", RtlBreakpointKind.SignalEquals, "count", 4);

        var s1 = dbg.Step(2);
        Assert.True(s1.Success);
        Assert.Equal(2, s1.Cycle);
        Assert.Equal("2", dbg.GetWatches()["count"]);

        // Rewind by 1 cycle
        Assert.True(dbg.CanStepBack);
        Assert.True(dbg.StepBack().Success);
        Assert.Equal(1, dbg.Cycle);
        Assert.Equal("1", dbg.GetWatches()["count"]);

        // Run until SignalEquals breakpoint triggers at count == 4
        var runRes = dbg.RunUntilBreakpoint(20);
        Assert.True(runRes.Success);
        Assert.Equal(bp.Id, runRes.HitBreakpointId);
        Assert.Equal(4, runRes.Cycle);

        // Export/import snapshot round-trip + bad JSON rejection
        string snapJson = dbg.ExportSnapshotJson();
        Assert.True(dbg.Step(2).Success);
        Assert.Equal(6, dbg.Cycle);
        Assert.True(dbg.ImportSnapshotJson(snapJson).Success);
        Assert.Equal("4", dbg.GetWatches()["count"]);
        Assert.False(dbg.ImportSnapshotJson("{bad").Success);

        var tree = dbg.GetHierarchyTree();
        Assert.Equal("CounterRamDbg", tree.ModuleName);

        if (backend != RtlDebugBackend.GateLevelAig)
        {
            Assert.True(dbg.WriteMemory("dbg_ram", 2, 0x99).Success);
            var memRead = dbg.ReadMemory("dbg_ram", 2, 1);
            Assert.True(memRead.Success);
            Assert.Equal("0x99", memRead.WordsHex[0]);
            Assert.Contains("$var", dbg.ExportVcd(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PipelineDataflowSession_supports_CIL_PortablePdb_spans_stalls_token_tracking_VCD_and_SVG()
    {
        var m = new Module("CilPdbSession");
        var input = HwStream<ushort>.Input(m, "input");
        var output = HwStream<ushort>.Output(m, "output");
        var method = typeof(DebugServiceAndCliTests).GetMethod(nameof(CilDebugKernel))!;
        var handle = CilCompiler.AttachPipeline(m, "cil_dbg", method, input, output);
        var sess = new PipelineDataflowSession(
            m, handle, input.Valid, input.Ready, input.Data, output.Valid, output.Ready, output.Data,
            frontend: "cil", methodName: nameof(CilDebugKernel));

        // Feed valid tokens, then stall output ready=false
        sess.Step(valid: true, data: 10, ready: true);
        sess.Step(valid: true, data: 20, ready: false);
        sess.Step(valid: true, data: 30, ready: true);
        Assert.Equal(3, sess.Cycle);
        Assert.True(sess.CanStepBack);

        // Verify Portable PDB source annotations exist on dataflow graph nodes
        Assert.Contains(handle.DataflowGraph.Nodes, n => !string.IsNullOrEmpty(n.SourceFile) && n.SourceLine.HasValue);

        string json = sess.ExportTraceJson();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("cil", doc.RootElement.GetProperty("Frontend").GetString());
        Assert.True(doc.RootElement.GetProperty("Samples").GetArrayLength() == 3);

        Assert.Contains("stage_valid_0", sess.ExportVcd(), StringComparison.Ordinal);
        var svgDoc = XDocument.Parse(sess.ExportDataflowSvg());
        Assert.Equal("svg", svgDoc.Root!.Name.LocalName);

        Assert.True(sess.StepBack());
        Assert.Equal(2, sess.Cycle);
    }

    [Fact]
    public async Task SharpHDL_Live_serves_pipeline_cil_tinyrisc_hello_world_and_rv32_over_localhost()
    {
        string root = FindRepoRoot();
        string liveDll = FindBinary("SharpHDL.Live.dll");
        int port = AllocateFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}";

        using var proc = new Process
        {
            // Keep ASP.NET configuration watchers out of an arbitrarily large source tree.
            // Static documentation still resolves from WorkingDirectory below.
            StartInfo = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { liveDll, "--urls", baseUrl, "--contentRoot", AppContext.BaseDirectory },
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        proc.Start();
        // Observe both pipes throughout the HTTP fixture to avoid blocking the
        // server on a full pipe and retain diagnostics when a request fails.
        Task<string> serverOutput = proc.StandardOutput.ReadToEndAsync();
        Task<string> serverError = proc.StandardError.ReadToEndAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
            await WaitForServerReadyAsync(http);

            // 1. Default structural pipeline + VCD + SVG schematic
            var stepResp = await PostJsonAsync(http, "/api/step", new { valid = true, data = 10, ready = true });
            Assert.True(stepResp.GetProperty("state").GetProperty("canStepBack").GetBoolean());
            string pipeSvg = await http.GetStringAsync("/api/schematic");
            Assert.Contains("<svg", pipeSvg, StringComparison.Ordinal);
            string pipeVcd = await http.GetStringAsync("/api/vcd");
            Assert.Contains("$enddefinitions", pipeVcd, StringComparison.Ordinal);

            // 2. CIL Portable PDB pipeline
            var cilState = await PostJsonAsync(http, "/api/target", new { target = "cil-pipeline" });
            var cilNodes = cilState.GetProperty("graph").GetProperty("nodes").EnumerateArray().ToArray();
            Assert.Contains(cilNodes, n => n.TryGetProperty("sourceFile", out var sf) && sf.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(sf.GetString()));

            // 3. TinyRisc16 Hello World + UART + RAM editor
            await PostJsonAsync(http, "/api/target", new { target = "tinyrisc" });
            var trRun = await PostJsonAsync(http, "/api/run?maxCycles=5000", new { });
            var trState = trRun.GetProperty("state");
            Assert.True(trState.GetProperty("halted").GetBoolean());
            Assert.False(trState.GetProperty("fault").GetBoolean());
            Assert.Equal("Hello, world!\r\n", trState.GetProperty("uartText").GetString());

            await PostJsonAsync(http, "/api/memory", new { name = "scratch", address = 3, value = "0xBEEF" });
            var memGet = JsonDocument.Parse(await http.GetStringAsync("/api/memory?name=scratch&offset=3&count=1")).RootElement;
            Assert.Equal("0xBEEF", memGet.GetProperty("wordsHex")[0].GetString());
            Assert.Contains("Hello, world!", await http.GetStringAsync("/api/schematic"), StringComparison.Ordinal);

            // 4. Tang 20K RV32I SoC with Compiled64 backend + snapshot round-trip + schematic
            var rvState = await PostJsonAsync(http, "/api/target", new { target = "rv32", backend = "compiled" });
            Assert.Equal("compiled", rvState.GetProperty("backend").GetString());
            await PostJsonAsync(http, "/api/step", new { steps = 8 });
            string rvSnap = await http.GetStringAsync("/api/snapshot");
            var restoreResp = await http.PostAsync("/api/snapshot", new StringContent(rvSnap, Encoding.UTF8, "application/json"));
            restoreResp.EnsureSuccessStatusCode();
            string rvSvg = await http.GetStringAsync("/api/schematic");
            Assert.Contains("<svg", rvSvg, StringComparison.Ordinal);
        }
        finally
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
            output.WriteLine(await serverOutput);
            output.WriteLine(await serverError);
        }
    }

    [Fact]
    public void SharpHDL_Cli_runs_all_new_verbs_and_enforces_railway_exit_codes()
    {
        string root = FindRepoRoot();
        string cliDll = FindBinary("SharpHDL.Cli.dll");
        string parent = Environment.GetEnvironmentVariable("CODEX_ARTIFACT_ROOT") ?? Path.GetTempPath();
        Assert.True(Directory.Exists(parent), "The integration artifact parent must exist.");
        string tmp = Path.Combine(parent, "sharphdl-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);

        try
        {
            var listRes = RunCli(cliDll, root, "list");
            Assert.Equal(0, listRes.ExitCode);
            Assert.Contains("debug-tui", listRes.Stdout, StringComparison.Ordinal);

            string elabDir = Path.Combine(tmp, "elab");
            var elabRes = RunCli(cliDll, root, $"elaborate --design tdp --out \"{elabDir}\"");
            Assert.Equal(0, elabRes.ExitCode);
            Assert.True(File.Exists(Path.Combine(elabDir, "TrueDualPortRam.v")));
            Assert.True(File.Exists(Path.Combine(elabDir, "TrueDualPortRam.il")));
            Assert.True(File.Exists(Path.Combine(elabDir, "metrics.json")));

            string vcdPath = Path.Combine(tmp, "tinyrisc.vcd");
            var simRes = RunCli(cliDll, root, $"simulate --design tinyrisc --vcd \"{vcdPath}\"");
            Assert.Equal(0, simRes.ExitCode);
            using var simJson = JsonDocument.Parse(simRes.Stdout);
            Assert.True(simJson.RootElement.GetProperty("halted").GetBoolean());
            Assert.Equal("Hello, world!\r\n", simJson.RootElement.GetProperty("uartText").GetString());
            Assert.True(File.Exists(vcdPath));

            string diagDir = Path.Combine(tmp, "diag");
            var diagRes = RunCli(cliDll, root, $"diagram --design fixedpoint --out \"{diagDir}\"");
            Assert.Equal(0, diagRes.ExitCode);
            Assert.True(File.Exists(Path.Combine(diagDir, "hierarchy.dot")));
            Assert.True(File.Exists(Path.Combine(diagDir, "hierarchy.svg")));
            Assert.True(File.Exists(Path.Combine(diagDir, "gate_cone.svg")));

            var inspRes = RunCli(cliDll, root, "inspect --design rv32");
            Assert.Equal(0, inspRes.ExitCode);
            Assert.Contains("Tang20KRv32Soc", inspRes.Stdout, StringComparison.Ordinal);

            var tuiRes = RunCli(cliDll, root, "debug-tui --design tinyrisc --script \"step 2;back;back;run 5000;uart;poke 7 0x1234;ram 7 1;quit\"");
            Assert.Equal(0, tuiRes.ExitCode);
            Assert.Contains("OK rewound cycle=1", tuiRes.Stdout, StringComparison.Ordinal);
            Assert.Contains("OK rewound cycle=0", tuiRes.Stdout, StringComparison.Ordinal);
            Assert.Contains("UART \"Hello, world!\\r\\n\"", tuiRes.Stdout, StringComparison.Ordinal);
            Assert.Contains("[7]=0x1234", tuiRes.Stdout, StringComparison.Ordinal);

            // Negative tests
            Assert.Equal(2, RunCli(cliDll, root, "not-a-verb").ExitCode);
            Assert.Equal(2, RunCli(cliDll, root, "elaborate --design invalid_design").ExitCode);
            Assert.Equal(1, RunCli(cliDll, root, $"simulate --design rv32 --snapshot-in \"{Path.Combine(tmp, "missing.json")}\"").ExitCode);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static string FindRepoRoot([CallerFilePath] string sourcePath = "")
    {
        // Test outputs may live on a different drive or native Linux filesystem.
        // The integration fixture needs this checkout's examples and web assets.
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "..", ".."));
        if (Directory.Exists(root) && File.Exists(Path.Combine(root, "AGENTS.md")))
            return root;
        throw new DirectoryNotFoundException($"Could not locate the compiled source checkout at {root}.");
    }

    private static string FindBinary(string dllName)
    {
        // Project references copy the tools from this build. Searching conventional
        // repository outputs could accidentally select an older assembly.
        string binary = Path.Combine(AppContext.BaseDirectory, dllName);
        if (File.Exists(binary)) return binary;
        throw new FileNotFoundException($"Missing integration tool from this test build: {binary}.");
    }

    private static int AllocateFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static async Task WaitForServerReadyAsync(HttpClient client)
    {
        var startup = Stopwatch.StartNew();
        while (startup.Elapsed < TimeSpan.FromMinutes(1))
        {
            try
            {
                using var r = await client.GetAsync("/api/state");
                if (r.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(125);
        }
        throw new TimeoutException("SharpHDL.Live server did not respond on localhost within the startup deadline.");
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient http, string path, object body)
    {
        string json = JsonSerializer.Serialize(body);
        using var resp = await http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        string text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"POST {path} failed ({resp.StatusCode}): {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string cliDll, string cwd, string args)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet", $"\"{cliDll}\" {args}")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        proc.Start();
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
