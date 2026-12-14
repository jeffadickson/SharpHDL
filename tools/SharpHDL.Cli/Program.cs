using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SharpHDL;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;

namespace SharpHDL.Cli;

internal sealed class Program(TextWriter standard, TextWriter diagnostics)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly ushort[] TinyRiscHelloRom =
    [
        0x8502, 0x8248, 0xA200, 0x9200, 0xA280, 0x8265, 0xA280, 0x826C,
        0xA280, 0xA280, 0x826F, 0xA280, 0x822C, 0xA280, 0x8220, 0xA280,
        0x8277, 0xA280, 0x826F, 0xA280, 0x8272, 0xA280, 0x826C, 0xA280,
        0x8264, 0xA280, 0x8221, 0xA280, 0x820D, 0xA280, 0x820A, 0xA280,
        0xF000
    ];

    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0];
        var opts = ParseOptions(args.Skip(1).ToArray());

        if (cmd == "debug-tui" && !opts.ContainsKey("script"))
            return new Program(Console.Out, Console.Error).RunDebugTui(opts);
        if (!DesignCommands.All.TryGetValue(cmd, out var registration)) return UnknownCommand(cmd);
        var result = await registration.InvokeAsync(DesignRequest.From(opts), cts.Token);
        Console.Write(result.Output);
        Console.Error.Write(result.Error);
        return result.ExitCode;
    }

    internal async Task<int> Execute(string cmd, Dictionary<string, string> opts, CancellationToken token)
    {
        try
        {
            return cmd switch
            {
                "list" => RunList(),
                "elaborate" => await RunElaborate(opts, token),
                "simulate" => await RunSimulate(opts, token),
                "diagram" => await RunDiagram(opts, token),
                "inspect" => RunInspect(opts),
                "debug-tui" => RunDebugTui(opts),
                "build-tang20k" => await RunBuildTang20K(opts, token),
                "flash" => await RunFlash(opts, token),
                _ => InvalidInput(cmd)
            };
        }
        catch (OperationCanceledException)
        {
            diagnostics.WriteLine("Cancelled.");
            return 1;
        }
        catch (ArgumentException ex)
        {
            diagnostics.WriteLine($"InvalidInput: {ex.Message}");
            return 2;
        }
    }

    private int RunList()
    {
        var payload = new
        {
            commands = new[] { "list", "elaborate", "simulate", "diagram", "inspect", "debug-tui", "build-tang20k", "flash" },
            registeredTools = new[]
            {
                ToolCommandRegistry.Command.Descriptor,
                Ice40BitstreamRunner.Command.Descriptor,
                GowinBitstreamRunner.Command.Descriptor,
                VeloFormalRunner.Command.Descriptor,
                VerilatorRunner.Command.Descriptor
            }
        };
        standard.WriteLine(JsonSerializer.Serialize(payload, JsonOpts));
        return 0;
    }

    private async Task<int> RunElaborate(Dictionary<string, string> opts, CancellationToken token)
    {
        if (!opts.TryGetValue("design", out string? designKind) || string.IsNullOrWhiteSpace(designKind))
            return InvalidInput("Missing --design <tinyrisc|rv32|proof|tdp|fixedpoint>.");
        string outDir = opts.GetValueOrDefault("out", Path.Combine(Environment.CurrentDirectory, "sharphdl-out"));

        if (string.Equals(designKind, "tinyrisc", StringComparison.OrdinalIgnoreCase))
        {
            var m = TinyRisc.Build(TinyRiscHelloRom, "HelloWorld");
            string v = m.Verilog();
            Directory.CreateDirectory(outDir);
            string vPath = Path.Combine(outDir, "HelloWorld.v");
            await File.WriteAllTextAsync(vPath, v, token);
            var manifest = new
            {
                design = "tinyrisc",
                topModule = m.Name,
                ports = m.Ports.Select(p => new { name = p.Name, width = p.Width, isInput = p.IsInput }).ToArray(),
                memories = m.Simulate().ListMemoryNames(),
                files = new[] { vPath }
            };
            string manPath = Path.Combine(outDir, "manifest.json");
            await File.WriteAllTextAsync(manPath, JsonSerializer.Serialize(manifest, JsonOpts), token);
            standard.WriteLine(JsonSerializer.Serialize(manifest, JsonOpts));
            return 0;
        }

        var rtlDesign = BuildRtlDesign(designKind);
        string verilog = MultiDomainVerilogEmitter.Emit(rtlDesign);
        string rtlil = RtlilEmitter.Emit(rtlDesign);
        var gate = GateNetlist.Lower(rtlDesign);

        Directory.CreateDirectory(outDir);
        string rtlVPath = Path.Combine(outDir, $"{rtlDesign.Top.Name}.v");
        string rtlIlPath = Path.Combine(outDir, $"{rtlDesign.Top.Name}.il");
        await File.WriteAllTextAsync(rtlVPath, verilog, token);
        await File.WriteAllTextAsync(rtlIlPath, rtlil, token);

        var writtenFiles = new List<string> { rtlVPath, rtlIlPath };
        if (gate.Success && gate.Netlist is not null)
        {
            string metricsPath = Path.Combine(outDir, "metrics.json");
            await File.WriteAllTextAsync(metricsPath, gate.Netlist.Metrics.ToJson(), token);
            writtenFiles.Add(metricsPath);
        }

        var rtlManifest = new
        {
            design = designKind.ToLowerInvariant(),
            topModule = rtlDesign.Top.Name,
            signals = rtlDesign.AllSignals.Count,
            memories = rtlDesign.AllMemories.Count,
            domains = rtlDesign.Domains.Keys.ToArray(),
            gateLowered = gate.Success,
            files = writtenFiles.ToArray()
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "manifest.json"), JsonSerializer.Serialize(rtlManifest, JsonOpts), token);
        standard.WriteLine(JsonSerializer.Serialize(rtlManifest, JsonOpts));
        return 0;
    }

    private async Task<int> RunSimulate(Dictionary<string, string> opts, CancellationToken token)
    {
        if (!opts.TryGetValue("design", out string? designKind) || string.IsNullOrWhiteSpace(designKind))
            return InvalidInput("Missing --design <tinyrisc|rv32|pipeline>.");

        int cycles = 500;
        if (opts.TryGetValue("cycles", out string? cycStr) && (!int.TryParse(cycStr, out cycles) || cycles < 0))
            return InvalidInput($"Invalid --cycles value '{cycStr}'.");

        string backendName = opts.GetValueOrDefault("backend", "interpreted");
        opts.TryGetValue("vcd", out string? vcdPath);
        opts.TryGetValue("snapshot-in", out string? snapInPath);
        opts.TryGetValue("snapshot-out", out string? snapOutPath);

        if (string.Equals(designKind, "tinyrisc", StringComparison.OrdinalIgnoreCase))
        {
            var m = TinyRisc.Build(TinyRiscHelloRom, "HelloWorld");
            var sim = m.Simulate();
            var ports = m.Ports.ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
            sim.Tick(true);
            sim.Set(ports["run"], 1);
            sim.Set(ports["step"], 0);
            sim.Set(ports["switches"], 42);
            sim.Set(ports["rx_valid"], 0);
            sim.Set(ports["rx_data"], 0);
            sim.Set(ports["tx_ready"], 1);

            var uart = new List<byte>();
            int maxCyc = opts.ContainsKey("cycles") ? cycles : 5000;
            int executed = 0;
            var vcdSamples = new List<(long Cycle, BigInteger Pc, BigInteger Instr, bool TxValid, BigInteger TxData, bool Halted)>();

            for (; executed < maxCyc; executed++)
            {
                token.ThrowIfCancellationRequested();
                bool txAccepted = sim.Read(ports["tx_valid"]) != 0;
                byte octet = (byte)(int)sim.Read(ports["tx_data"]);
                vcdSamples.Add((executed, sim.Read(ports["pc"]), sim.Read(ports["ir"]), txAccepted, octet, sim.Read(ports["halted"]) != 0));
                if (sim.Read(ports["halted"]) != 0) break;
                sim.Tick();
                if (txAccepted) uart.Add(octet);
            }

            if (vcdPath is not null)
            {
                var sb = new StringBuilder();
                sb.AppendLine("$version SharpHDL CLI TinyRisc $end\n$timescale 1ns $end");
                sb.AppendLine("$scope module TinyRisc16 $end\n$var wire 1 ! clk $end\n$var wire 16 \" pc $end\n$var wire 1 # tx_valid $end\n$var wire 8 $ tx_data $end\n$var wire 1 % halted $end\n$upscope $end\n$enddefinitions $end");
                foreach (var s in vcdSamples)
                {
                    sb.AppendLine($"#{s.Cycle * 10}\n1!\nb{ToBin(s.Pc, 16)} \"\n{(s.TxValid ? "1" : "0")}#\nb{ToBin(s.TxData, 8)} $\n{(s.Halted ? "1" : "0")}%\n#{s.Cycle * 10 + 5}\n0!");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(vcdPath))!);
                await File.WriteAllTextAsync(vcdPath, sb.ToString(), token);
            }

            bool faulted = sim.Read(ports["fault"]) != 0;
            var outObj = new
            {
                design = "tinyrisc",
                cycles = executed,
                pc = sim.Read(ports["pc"]).ToString(CultureInfo.InvariantCulture),
                instruction = sim.Read(ports["ir"]).ToString(CultureInfo.InvariantCulture),
                halted = sim.Read(ports["halted"]) != 0,
                fault = faulted,
                uartHex = string.Join(" ", uart.Select(b => b.ToString("X2"))),
                uartText = Encoding.ASCII.GetString(uart.ToArray()),
                ramSample = Enumerable.Range(0, 4).Select(i => FormatUnsignedHex(sim.ReadMemoryWord("scratch", i), 16)).ToArray()
            };
            standard.WriteLine(JsonSerializer.Serialize(outObj, JsonOpts));
            return faulted ? 1 : 0;
        }

        if (string.Equals(designKind, "pipeline", StringComparison.OrdinalIgnoreCase))
        {
            var m = new Module("CliPipeline");
            var input = HwStream<ushort>.Input(m, "input");
            var output = HwStream<ushort>.Output(m, "output");
            var handle = StructuralPipeline.Attach(m, "pipeline", input, output, (input.Data + Expr.Const(16, 3)) * Expr.Const(16, 5));
            var sess = new PipelineDataflowSession(m, handle, input.Valid, input.Ready, input.Data, output.Valid, output.Ready, output.Data);
            int n = opts.ContainsKey("cycles") ? cycles : 10;
            for (int i = 0; i < n; i++)
                sess.Step(valid: true, data: i + 1, ready: true);

            if (vcdPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(vcdPath))!);
                await File.WriteAllTextAsync(vcdPath, sess.ExportVcd(), token);
            }
            if (snapOutPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(snapOutPath))!);
                await File.WriteAllTextAsync(snapOutPath, sess.ExportTraceJson(), token);
            }
            standard.WriteLine(JsonSerializer.Serialize(new
            {
                design = "pipeline",
                cycles = sess.Cycle,
                outputData = sess.CurrentOutputData(),
                latency = handle.Latency
            }, JsonOpts));
            return 0;
        }

        if (string.Equals(designKind, "rv32", StringComparison.OrdinalIgnoreCase))
        {
            var rtlBackend = ParseRtlBackend(backendName);
            var pkg = new TangNano20KPlatform().Build(new Tang20KRv32Soc(), "Tang20KRv32Soc");
            var dbg = new RtlDebugSession(pkg.Design, rtlBackend);

            if (snapInPath is not null)
            {
                if (!File.Exists(snapInPath))
                {
                    diagnostics.WriteLine($"Snapshot file not found: {snapInPath}");
                    return 1;
                }
                var rest = dbg.ImportSnapshotJson(await File.ReadAllTextAsync(snapInPath, token));
                if (!rest.Success)
                {
                    diagnostics.WriteLine($"Snapshot import failed: {string.Join("; ", rest.Diagnostics)}");
                    return 1;
                }
            }

            int n = opts.ContainsKey("cycles") ? cycles : 20;
            if (n > 0)
            {
                var stepRes = dbg.Step(n);
                if (!stepRes.Success)
                {
                    diagnostics.WriteLine($"Simulation failed: {string.Join("; ", stepRes.Diagnostics)}");
                    return 1;
                }
            }

            if (vcdPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(vcdPath))!);
                await File.WriteAllTextAsync(vcdPath, dbg.ExportVcd(), token);
            }
            if (snapOutPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(snapOutPath))!);
                await File.WriteAllTextAsync(snapOutPath, dbg.ExportSnapshotJson(), token);
            }

            standard.WriteLine(JsonSerializer.Serialize(new
            {
                design = "rv32",
                backend = rtlBackend.ToString(),
                cycles = dbg.Cycle,
                timePs = dbg.TimePs,
                memories = dbg.ListMemories().Select(m => new { m.Name, m.Depth, m.Width }).ToArray()
            }, JsonOpts));
            return 0;
        }

        return InvalidInput($"Unknown simulation design '{designKind}'. Expected tinyrisc, rv32, or pipeline.");
    }

    private async Task<int> RunDiagram(Dictionary<string, string> opts, CancellationToken token)
    {
        if (!opts.TryGetValue("design", out string? designKind) || string.IsNullOrWhiteSpace(designKind))
            return InvalidInput("Missing --design <rv32|proof|tdp|fixedpoint>.");
        string outDir = opts.GetValueOrDefault("out", Path.Combine(Environment.CurrentDirectory, "sharphdl-diagrams"));

        var rtlDesign = BuildRtlDesign(designKind);
        string dot = GateNetlistEmitter.EmitHierarchyDot(rtlDesign);
        string svg = GateNetlistEmitter.EmitHierarchySvg(rtlDesign);

        Directory.CreateDirectory(outDir);
        string dotPath = Path.Combine(outDir, "hierarchy.dot");
        string svgPath = Path.Combine(outDir, "hierarchy.svg");
        await File.WriteAllTextAsync(dotPath, dot, token);
        await File.WriteAllTextAsync(svgPath, svg, token);

        var written = new List<string> { dotPath, svgPath };
        var gate = GateNetlist.Lower(rtlDesign);
        if (gate.Success && gate.Netlist is not null)
        {
            string metricsPath = Path.Combine(outDir, "metrics.json");
            await File.WriteAllTextAsync(metricsPath, gate.Netlist.Metrics.ToJson(), token);
            written.Add(metricsPath);
            if (gate.Netlist.Outputs.Count > 0)
            {
                string conePath = Path.Combine(outDir, "gate_cone.svg");
                await File.WriteAllTextAsync(conePath,
                    GateNetlistEmitter.EmitGateConeSvg(gate.Netlist, gate.Netlist.Outputs[0].Name, 0, 64), token);
                written.Add(conePath);
            }
        }

        standard.WriteLine(JsonSerializer.Serialize(new { design = designKind, topModule = rtlDesign.Top.Name, files = written.ToArray() }, JsonOpts));
        return 0;
    }

    private int RunInspect(Dictionary<string, string> opts)
    {
        if (!opts.TryGetValue("design", out string? designKind) || string.IsNullOrWhiteSpace(designKind))
            return InvalidInput("Missing --design <tinyrisc|rv32|proof|tdp|fixedpoint>.");

        if (string.Equals(designKind, "tinyrisc", StringComparison.OrdinalIgnoreCase))
        {
            var m = TinyRisc.Build(TinyRiscHelloRom, "HelloWorld");
            standard.WriteLine(JsonSerializer.Serialize(new
            {
                design = "tinyrisc",
                topModule = m.Name,
                ports = m.Ports.Select(p => new { p.Name, p.Width, p.IsInput }).ToArray(),
                memories = m.Simulate().ListMemoryNames()
            }, JsonOpts));
            return 0;
        }

        var d = BuildRtlDesign(designKind);
        var dbg = new RtlDebugSession(d);
        standard.WriteLine(JsonSerializer.Serialize(new
        {
            design = designKind.ToLowerInvariant(),
            topModule = d.Top.Name,
            domains = d.Domains.Keys.ToArray(),
            memories = dbg.ListMemories().Select(m => new { m.Name, m.Depth, m.Width }).ToArray(),
            hierarchy = dbg.GetHierarchyTree(),
            sampleSignals = dbg.GetAllSignals().Take(25).ToArray()
        }, JsonOpts));
        return 0;
    }

    private int RunDebugTui(Dictionary<string, string> opts)
    {
        string designKind = opts.GetValueOrDefault("design", "tinyrisc").ToLowerInvariant();
        if (designKind is not ("tinyrisc" or "rv32" or "pipeline"))
            return InvalidInput($"Unknown debug-tui design '{designKind}'. Expected tinyrisc, rv32, or pipeline.");

        IEnumerable<string> commandSource = opts.TryGetValue("script", out string? script)
            ? script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : ReadConsoleLines();

        if (designKind == "tinyrisc")
        {
            var m = TinyRisc.Build(TinyRiscHelloRom, "HelloWorld");
            var sim = m.Simulate();
            var ports = m.Ports.ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
            var uart = new List<byte>();
            var rewind = new Stack<(SimulatorSnapshot Snap, long Cyc, List<byte> Uart)>();
            long cyc = 0;

            void ResetTr()
            {
                sim.Tick(true);
                sim.Set(ports["run"], 1);
                sim.Set(ports["step"], 0);
                sim.Set(ports["switches"], 42);
                sim.Set(ports["rx_valid"], 0);
                sim.Set(ports["rx_data"], 0);
                sim.Set(ports["tx_ready"], 1);
                cyc = 0;
                uart.Clear();
                rewind.Clear();
            }

            void StepTr(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    rewind.Push((sim.CaptureSnapshot(), cyc, new List<byte>(uart)));
                    bool txAcc = sim.Read(ports["tx_valid"]) != 0;
                    byte ch = (byte)(int)sim.Read(ports["tx_data"]);
                    sim.Tick();
                    cyc++;
                    if (txAcc) uart.Add(ch);
                }
            }

            ResetTr();
            foreach (string rawLine in commandSource)
            {
                var tok = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length == 0) continue;
                string verb = tok[0].ToLowerInvariant();
                if (verb == "quit" || verb == "exit") break;
                switch (verb)
                {
                    case "reset": ResetTr(); standard.WriteLine("OK reset cycle=0"); break;
                    case "step":
                        int n = tok.Length > 1 && int.TryParse(tok[1], out int parsedN) ? parsedN : 1;
                        StepTr(n);
                        standard.WriteLine($"OK cycle={cyc} pc={sim.Read(ports["pc"])} halted={sim.Read(ports["halted"]) != 0}");
                        break;
                    case "back":
                        if (rewind.Count == 0) standard.WriteLine("ERR empty rewind stack");
                        else
                        {
                            var cp = rewind.Pop();
                            sim.RestoreSnapshot(cp.Snap); cyc = cp.Cyc; uart = cp.Uart;
                            standard.WriteLine($"OK rewound cycle={cyc}");
                        }
                        break;
                    case "run":
                        int limit = tok.Length > 1 && int.TryParse(tok[1], out int maxR) ? maxR : 5000;
                        for (int i = 0; i < limit && sim.Read(ports["halted"]) == 0; i++) StepTr(1);
                        standard.WriteLine($"OK cycle={cyc} halted={sim.Read(ports["halted"]) != 0} uartBytes={uart.Count}");
                        break;
                    case "regs":
                        standard.WriteLine($"pc={sim.Read(ports["pc"])} ir={FormatUnsignedHex(sim.Read(ports["ir"]), 16)} r1={sim.Read(ports["r1"])} r2={sim.Read(ports["r2"])} halted={sim.Read(ports["halted"])}");
                        break;
                    case "ram":
                        int off = tok.Length > 1 && int.TryParse(tok[1], out int o) ? o : 0;
                        int cnt = tok.Length > 2 && int.TryParse(tok[2], out int c) ? c : 8;
                        var words = Enumerable.Range(off, Math.Min(cnt, 256 - off)).Select(a => $"[{a}]={FormatUnsignedHex(sim.ReadMemoryWord("scratch", a), 16)}");
                        standard.WriteLine("RAM " + string.Join(" ", words));
                        break;
                    case "poke":
                        if (tok.Length >= 3 && int.TryParse(tok[1], out int pa) && TryParseHexOrDec(tok[2], out var pv))
                        {
                            sim.WriteMemoryWord("scratch", pa, pv);
                            standard.WriteLine($"OK poke[{pa}]={FormatUnsignedHex(pv, 16)}");
                        }
                        else standard.WriteLine("ERR usage: poke <addr> <val>");
                        break;
                    case "uart":
                        standard.WriteLine($"UART \"{Encoding.ASCII.GetString(uart.ToArray()).Replace("\r", "\\r").Replace("\n", "\\n")}\"");
                        break;
                    default:
                        standard.WriteLine($"ERR unknown TUI command '{verb}'");
                        break;
                }
            }
            return 0;
        }

        if (designKind == "rv32")
        {
            var dbg = new RtlDebugSession(new TangNano20KPlatform().Build(new Tang20KRv32Soc(), "Tang20KRv32Soc").Design);
            foreach (string rawLine in commandSource)
            {
                var tok = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length == 0) continue;
                string verb = tok[0].ToLowerInvariant();
                if (verb is "quit" or "exit") break;
                if (verb == "reset") { dbg.Reset(); standard.WriteLine("OK reset cycle=0"); }
                else if (verb == "step") { var r = dbg.Step(tok.Length > 1 && int.TryParse(tok[1], out int n) ? n : 1); standard.WriteLine($"OK cycle={r.Cycle}"); }
                else if (verb == "back") { var r = dbg.StepBack(); standard.WriteLine(r.Success ? $"OK rewound cycle={dbg.Cycle}" : $"ERR {r.Diagnostics[0]}"); }
                else if (verb == "ram") { var r = dbg.ReadMemory("soc_sram", 0, 4); standard.WriteLine(r.Success ? "RAM " + string.Join(" ", r.WordsHex) : $"ERR {r.Error}"); }
                else if (verb == "regs") { standard.WriteLine($"OK signals={dbg.GetAllSignals().Count} cycle={dbg.Cycle}"); }
                else standard.WriteLine($"ERR unknown TUI command '{verb}'");
            }
            return 0;
        }

        var pm = new Module("TuiPipeline");
        var pi = HwStream<ushort>.Input(pm, "input");
        var po = HwStream<ushort>.Output(pm, "output");
        var ps = new PipelineDataflowSession(pm, StructuralPipeline.Attach(pm, "pipe", pi, po, (pi.Data + Expr.Const(16, 3)) * Expr.Const(16, 5)), pi.Valid, pi.Ready, pi.Data, po.Valid, po.Ready, po.Data);
        foreach (string rawLine in commandSource)
        {
            var tok = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length == 0) continue;
            string verb = tok[0].ToLowerInvariant();
            if (verb is "quit" or "exit") break;
            if (verb == "reset") { ps.Reset(); standard.WriteLine("OK reset"); }
            else if (verb == "step") { var o = ps.Step(true, 10, true); standard.WriteLine($"OK cycle={ps.Cycle} out={ps.CurrentOutputData()} acc={o.InputAccepted}"); }
            else if (verb == "back") { standard.WriteLine(ps.StepBack() ? $"OK rewound cycle={ps.Cycle}" : "ERR empty"); }
        }
        return 0;
    }

    private static RtlDesign BuildRtlDesign(string kind) => kind.ToLowerInvariant() switch
    {
        "rv32" => new TangNano20KPlatform().Build(new Tang20KRv32Soc(), "Tang20KRv32Soc").Design,
        "proof" => new TangNano20KPlatform().Build(new Tang20KProofSoc(), "Tang20KProofSoc").Design,
        "tdp" => RtlDesign.Elaborate(new TrueDualPortMemory(32, 16, MemoryCollisionPolicy.WriteFirst), name: "TrueDualPortRam"),
        "fixedpoint" => RtlDesign.Elaborate(new FixedPointDemoComponent(), name: "FixedPointDemo"),
        _ => throw new ArgumentException($"Unknown RTL design '{kind}'. Valid options: tinyrisc, rv32, proof, tdp, fixedpoint.")
    };

    private static RtlDebugBackend ParseRtlBackend(string name) => name.ToLowerInvariant() switch
    {
        "interpreted" => RtlDebugBackend.Interpreted,
        "compiled" or "compiled64" or "jit" => RtlDebugBackend.Compiled64,
        "fourstate" or "fourstate64" => RtlDebugBackend.FourState64,
        "gate" or "gatelevel" => RtlDebugBackend.GateLevelAig,
        _ => throw new ArgumentException($"Unknown backend '{name}'. Valid options: interpreted, compiled, fourstate, gate.")
    };

    private static IEnumerable<string> ReadConsoleLines()
    {
        while (Console.ReadLine() is string line) yield return line;
    }

    private static bool TryParseHexOrDec(string raw, out BigInteger value)
    {
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return BigInteger.TryParse("0" + raw[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        return BigInteger.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string FormatUnsignedHex(BigInteger value, int width)
    {
        int hexDigits = Math.Max(1, (width + 3) / 4);
        BigInteger masked = value & ((BigInteger.One << width) - 1);
        string hex = masked.ToString("X", CultureInfo.InvariantCulture);
        if (hex.Length > hexDigits && hex[0] == '0') hex = hex[^hexDigits..];
        return "0x" + hex.PadLeft(hexDigits, '0');
    }

    private static string ToBin(BigInteger v, int w)
    {
        var cs = new char[w];
        for (int i = 0; i < w; i++) cs[w - 1 - i] = ((v >> i) & 1) != 0 ? '1' : '0';
        return new string(cs);
    }

    private async Task<int> RunBuildTang20K(Dictionary<string, string> opts, CancellationToken token)
    {
        string boardName = opts.GetValueOrDefault("board", "nano");
        string socKind = opts.GetValueOrDefault("soc", "rv32");
        string outDir = opts.GetValueOrDefault("out", Path.Combine(Environment.CurrentDirectory, "tang20k-out"));
        opts.TryGetValue("toolchain", out string? toolchainDir);

        BoardPlatform platform = boardName.ToLowerInvariant() switch
        {
            "nano" or "tangnano20k" => new TangNano20KPlatform(),
            "primer" or "tangprimer20k" => new TangPrimer20KPlatform(),
            _ => throw new ArgumentException($"Unknown Tang 20K board '{boardName}'. Use 'nano' or 'primer'.")
        };

        IElaboratable soc = socKind.ToLowerInvariant() switch
        {
            "rv32" => new Tang20KRv32Soc(),
            "proof" => new Tang20KProofSoc(),
            _ => throw new ArgumentException($"Unknown SoC '{socKind}'. Use 'rv32' or 'proof'.")
        };

        string topName = $"{platform.Name}{(socKind.Equals("rv32", StringComparison.OrdinalIgnoreCase) ? "Rv32Soc" : "ProofSoc")}";
        var pkg = platform.Build(soc, topName);

        Directory.CreateDirectory(outDir);
        string rtlilPath = Path.Combine(outDir, $"{topName}.il");
        string cstPath = Path.Combine(outDir, $"{topName}.cst");
        string verilogPath = Path.Combine(outDir, $"{topName}.v");
        await File.WriteAllTextAsync(rtlilPath, RtlilEmitter.Emit(pkg.Design), token);
        await File.WriteAllTextAsync(cstPath, pkg.Constraints, token);
        await File.WriteAllTextAsync(verilogPath, MultiDomainVerilogEmitter.Emit(pkg.Design), token);

        var csrBank = new CsrRegisterBank(socKind.Equals("rv32", StringComparison.OrdinalIgnoreCase)
            ? Tang20KRv32Soc.SocCsrMap
            : Tang20KProofSoc.StandardCsrMap);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.csv"), csrBank.EmitRegCheckCsv(), token);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.rdl"), csrBank.EmitSystemRdl(topName), token);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.h"), csrBank.EmitCHeader(topName), token);

        string evDir = Path.Combine(outDir, "build-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        var res = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
            rtlilPath, cstPath, topName, pkg.Device, pkg.Family!, pkg.ClockFrequencyMHz,
            evDir, ToolchainBinDirectory: toolchainDir), token);

        standard.WriteLine(JsonSerializer.Serialize(res, JsonOpts));
        return res.Campaign.Status == CampaignStatus.Success ? 0 : 1;
    }

    private async Task<int> RunFlash(Dictionary<string, string> opts, CancellationToken token)
    {
        if (!opts.TryGetValue("bitstream", out string? fsPath) || !File.Exists(fsPath))
        {
            diagnostics.WriteLine("Missing or nonexistent --bitstream <.fs> file.");
            return 2;
        }
        string board = opts.GetValueOrDefault("board", "tangnano20k");
        string? loader = BuildCampaign.ResolveExecutable("openFPGALoader");
        if (loader is null)
        {
            diagnostics.WriteLine("MissingDependency: openFPGALoader not found on PATH.");
            return 3;
        }

        string evDir = Path.Combine(Path.GetTempPath(), "sharphdl-flash-" + Guid.NewGuid().ToString("N"));
        var run = await HdlToolRunner.RunAsync(
            loader,
            ["-b", board, Path.GetFullPath(fsPath)],
            Environment.CurrentDirectory,
            evDir,
            TimeSpan.FromSeconds(60),
            token);
        standard.WriteLine(JsonSerializer.Serialize(run, JsonOpts));
        return run.Status == ToolRunStatus.Success ? 0 : 1;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                string key = args[i][2..];
                string val = (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ? args[++i]
                    : "true";
                map[key] = val;
            }
        }
        return map;
    }

    private int InvalidInput(string msg)
    {
        diagnostics.WriteLine($"InvalidInput: {msg}");
        return 2;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"InvalidInput: Unknown command '{cmd}'.");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("SharpHDL CLI — Amaranth-style C# RTL, Unified Debugger, VeloFormal, and Tang 20K builder");
        Console.WriteLine("Commands:");
        Console.WriteLine("  list                                                List CLI verbs & tool command descriptors");
        Console.WriteLine("  elaborate --design <name> --out <dir>               Emit Verilog, RTLIL, metrics, and manifest");
        Console.WriteLine("  simulate --design <tinyrisc|rv32|pipeline> [opts]   Simulate target (--backend, --cycles, --vcd, --snapshot-*)");
        Console.WriteLine("  diagram --design <rv32|proof|tdp|fixedpoint> --out  Emit DOT, hierarchy SVG, and gate cone SVG");
        Console.WriteLine("  inspect --design <tinyrisc|rv32|proof|tdp>          Print hierarchy, domains, memories, and source origins");
        Console.WriteLine("  debug-tui --design <tinyrisc|rv32|pipeline>         Interactive/scripted TUI (--script \"run;uart;ram;quit\")");
        Console.WriteLine("  build-tang20k --board nano|primer --soc rv32|proof  Emit RTLIL/CST/Verilog/CSRs and pack .fs bitstream");
        Console.WriteLine("  flash --board tangnano20k|tangprimer20k --bitstream Program a Tang 20K board via openFPGALoader");
    }

    private sealed class FixedPointDemoComponent : Component
    {
        public FixedPointDemoComponent()
            : base(new Signature([
                Signature.In("x", Shape.SignedOf(8)),
                Signature.Out("y", Shape.SignedOf(4))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var fp = FixedPointValue.FromRaw(Port("x"), FixedPointFormat.Q(4, 4));
            m.Comb.Drive(Port("y"), fp.Rescale(FixedPointFormat.Q(2, 2), FixedPointRounding.RoundHalfToEven, FixedPointOverflow.Saturate).Raw);
            return m;
        }
    }
}
