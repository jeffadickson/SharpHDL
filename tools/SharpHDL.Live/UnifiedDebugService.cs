using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SharpHDL;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;

namespace SharpHDL.Live;

public sealed record UnifiedStepRequest(
    bool Valid = false,
    long Data = 0,
    bool Ready = true,
    int Steps = 1,
    bool? Run = null,
    bool? TxReady = null);

public sealed record UnifiedWatchRequest(string Name);

public sealed record UnifiedBreakpointRequest(
    string? Name,
    string Kind,
    string? SignalName,
    long Value = 0);

public sealed record UnifiedMemoryWriteRequest(
    string? Name,
    int Address,
    JsonElement Value);

public sealed record UnifiedTargetRequest(
    string Target,
    string? Backend = null);

public sealed record DebugOperationResult(
    bool Success,
    int StatusCode,
    object? Payload,
    string? Error)
{
    public static DebugOperationResult Ok(object payload) => new(true, 200, payload, null);
    public static DebugOperationResult BadRequest(string error) => new(false, 400, null, error);
    public static DebugOperationResult Conflict(string error) => new(false, 409, null, error);
}

/// <summary>
/// Thread-safe unified debugging backend shared by HTTP/browser UI, VS Code DAP adapter, and CLI/tests.
/// Hosts structural pipeline, CIL Portable PDB pipeline, TinyRisc16 CPU+RAM+UART, and Tang20K RV32I SoC targets.
/// </summary>
public sealed class UnifiedDebugService
{
    private static readonly ushort[] BuiltinTinyRiscHelloRom =
    [
        0x8502, 0x8248, 0xA200, 0x9200, 0xA280, 0x8265, 0xA280, 0x826C,
        0xA280, 0xA280, 0x826F, 0xA280, 0x822C, 0xA280, 0x8220, 0xA280,
        0x8277, 0xA280, 0x826F, 0xA280, 0x8272, 0xA280, 0x826C, 0xA280,
        0x8264, 0xA280, 0x8221, 0xA280, 0x820D, 0xA280, 0x820A, 0xA280,
        0xF000
    ];

    private sealed record TinyRiscCheckpoint(
        SimulatorSnapshot Simulator,
        long Cycle,
        List<byte> UartBytes);

    private readonly object gate = new();
    private string currentTarget = "pipeline";
    private string currentBackend = "interpreted";

    private PipelineDataflowSession? pipelineSession;

    // TinyRisc16 state
    private Module? tinyModule;
    private Simulator? tinySim;
    private Dictionary<string, Signal>? tinyPorts;
    private long tinyCycle;
    private List<byte> tinyUartBytes = new();
    private readonly Stack<TinyRiscCheckpoint> tinyRewind = new();
    private readonly List<string> tinyWatches = new() { "pc", "instruction", "leds", "r1", "tx_data" };
    private readonly List<(int Id, string Kind, string? SignalName, long Value)> tinyBreakpoints = new();
    private readonly Dictionary<string, string> tinyLastBpVals = new(StringComparer.Ordinal);
    private int nextTinyBpId = 1;
    private bool tinyRunPin = true;
    private bool tinyTxReady = true;

    // RV32 SoC (Core RTL / GateLevel) state
    private RtlDesign? rv32Design;
    private RtlDebugSession? rv32Session;

    public UnifiedDebugService(string initialTarget = "pipeline", string initialBackend = "interpreted")
    {
        var initRes = SelectTarget(initialTarget, initialBackend);
        if (!initRes.Success)
            SelectTarget("pipeline", "interpreted");
    }

    /// <summary>Hardware-input stream kernel for the live CIL pipeline demonstration.</summary>
    /// <remarks>Coverage probes would add helper calls and change the instructions
    /// being compiled into hardware, so the kernel body remains uninstrumented.</remarks>
    /// <param name="input">The channel read by the hardware process.</param>
    /// <param name="output">The channel receiving transformed payloads.</param>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public static void CilPipelineKernel(HwStream<ushort> input, HwStream<ushort> output)
    {
        while (true)
        {
            ushort x = input.Read();
            ushort biased = (ushort)(x + 3);
            ushort scaled = (ushort)(biased * 5);
            output.Write(scaled);
        }
    }

    public object ListTargets()
    {
        return new
        {
            targets = new[]
            {
                new { id = "pipeline", name = "Structural Elastic Pipeline", backends = new[] { "interpreted" } },
                new { id = "cil-pipeline", name = "CIL Portable PDB Pipeline", backends = new[] { "interpreted" } },
                new { id = "tinyrisc", name = "TinyRisc16 CPU + RAM + UART", backends = new[] { "interpreted" } },
                new { id = "rv32", name = "Tang 20K RV32I Wishbone SoC", backends = new[] { "interpreted", "compiled", "fourstate", "gate" } }
            },
            currentTarget,
            currentBackend
        };
    }

    public DebugOperationResult SelectTarget(string target, string? backend = null)
    {
        if (string.IsNullOrWhiteSpace(target))
            return DebugOperationResult.BadRequest("Target name is required.");

        string normTarget = target.Trim().ToLowerInvariant();
        string normBackend = string.IsNullOrWhiteSpace(backend) ? "interpreted" : backend.Trim().ToLowerInvariant();

        lock (gate)
        {
            switch (normTarget)
            {
                case "pipeline":
                {
                    var m = new Module("BrowserPipeline");
                    var input = HwStream<ushort>.Input(m, "input");
                    var output = HwStream<ushort>.Output(m, "output");
                    var expr = ((input.Data + Expr.Const(16, 3)).Named("bias") * Expr.Const(16, 5)).Named("gain");
                    var handle = StructuralPipeline.Attach(m, "pipeline", input, output, expr, new PipelineOptions { LogicLevelsPerStage = 1 });
                    pipelineSession = new PipelineDataflowSession(
                        m, handle, input.Valid, input.Ready, input.Data, output.Valid, output.Ready, output.Data,
                        frontend: "structural");
                    currentTarget = "pipeline";
                    currentBackend = "interpreted";
                    return DebugOperationResult.Ok(BuildStateLocked());
                }

                case "cil-pipeline":
                {
                    var m = new Module("CilBrowserPipeline");
                    var input = HwStream<ushort>.Input(m, "input");
                    var output = HwStream<ushort>.Output(m, "output");
                    var method = typeof(UnifiedDebugService).GetMethod(nameof(CilPipelineKernel))!;
                    var handle = CilCompiler.AttachPipeline(m, "cil_pipeline", method, input, output,
                        new PipelineOptions { LogicLevelsPerStage = 1 });
                    pipelineSession = new PipelineDataflowSession(
                        m, handle, input.Valid, input.Ready, input.Data, output.Valid, output.Ready, output.Data,
                        frontend: "cil", methodName: $"{nameof(UnifiedDebugService)}.{nameof(CilPipelineKernel)}");
                    currentTarget = "cil-pipeline";
                    currentBackend = "interpreted";
                    return DebugOperationResult.Ok(BuildStateLocked());
                }

                case "tinyrisc":
                {
                    InitTinyRiscLocked();
                    currentTarget = "tinyrisc";
                    currentBackend = "interpreted";
                    return DebugOperationResult.Ok(BuildStateLocked());
                }

                case "rv32":
                {
                    var rtlBackend = normBackend switch
                    {
                        "interpreted" => RtlDebugBackend.Interpreted,
                        "compiled" or "compiled64" or "jit" => RtlDebugBackend.Compiled64,
                        "fourstate" or "fourstate64" => RtlDebugBackend.FourState64,
                        "fourstatearbitrary" => RtlDebugBackend.FourStateArbitrary,
                        "gate" or "gatelevel" or "gatelevelaig" => RtlDebugBackend.GateLevelAig,
                        _ => (RtlDebugBackend?)null
                    };
                    if (!rtlBackend.HasValue)
                        return DebugOperationResult.BadRequest($"Unsupported backend '{backend}' for target 'rv32'.");

                    rv32Design ??= new TangNano20KPlatform().Build(new Tang20KRv32Soc(), "Tang20KRv32Soc").Design;
                    try
                    {
                        rv32Session = new RtlDebugSession(rv32Design, rtlBackend.Value);
                    }
                    catch (Exception ex)
                    {
                        return DebugOperationResult.BadRequest($"Failed to start backend '{normBackend}' for rv32: {ex.Message}");
                    }
                    currentTarget = "rv32";
                    currentBackend = normBackend;
                    return DebugOperationResult.Ok(BuildStateLocked());
                }

                default:
                    return DebugOperationResult.BadRequest($"Unknown debug target '{target}'. Valid targets: pipeline, cil-pipeline, tinyrisc, rv32.");
            }
        }
    }

    public object GetState()
    {
        lock (gate) return BuildStateLocked();
    }

    public object Reset()
    {
        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
            {
                pipelineSession!.Reset();
            }
            else if (currentTarget == "tinyrisc")
            {
                ResetTinyRiscLocked();
            }
            else if (currentTarget == "rv32")
            {
                rv32Session!.Reset();
            }
            return BuildStateLocked();
        }
    }

    public DebugOperationResult Step(UnifiedStepRequest cmd)
    {
        if (cmd.Steps < 1 || cmd.Steps > 10000)
            return DebugOperationResult.BadRequest("Steps must be in 1..10000.");

        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
            {
                if (cmd.Data < 0 || cmd.Data > 65535)
                    return DebugOperationResult.BadRequest("Data must fit in 16 bits.");

                PipelineStepOutcome? last = null;
                for (int i = 0; i < cmd.Steps; i++)
                    last = pipelineSession!.Step(cmd.Valid, cmd.Data, cmd.Ready);

                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    transfer = last is null ? null : new
                    {
                        last.InputAccepted,
                        last.OutputAccepted,
                        last.InputStalled,
                        last.OutputStalled,
                        last.Cycle
                    }
                });
            }

            if (currentTarget == "tinyrisc")
            {
                if (cmd.Run.HasValue) tinyRunPin = cmd.Run.Value;
                if (cmd.TxReady.HasValue) tinyTxReady = cmd.TxReady.Value;
                tinySim!.Set(tinyPorts!["run"], tinyRunPin ? 1 : 0);
                tinySim.Set(tinyPorts["tx_ready"], tinyTxReady ? 1 : 0);
                int? hitBp = null;
                for (int i = 0; i < cmd.Steps; i++)
                {
                    hitBp = StepTinyRiscOneCycleLocked();
                    if (hitBp.HasValue) break;
                }
                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    hitBreakpointId = hitBp
                });
            }

            if (currentTarget == "rv32")
            {
                var stepRes = rv32Session!.Step(cmd.Steps);
                if (!stepRes.Success)
                    return DebugOperationResult.BadRequest(string.Join("; ", stepRes.Diagnostics));
                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    hitBreakpointId = stepRes.HitBreakpointId,
                    stopReason = stepRes.StopReason
                });
            }

            return DebugOperationResult.BadRequest($"Unsupported target '{currentTarget}'.");
        }
    }

    public DebugOperationResult StepBack()
    {
        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
            {
                if (!pipelineSession!.StepBack())
                    return DebugOperationResult.Conflict("No checkpoint available for rewind.");
                return DebugOperationResult.Ok(new { state = BuildStateLocked() });
            }

            if (currentTarget == "tinyrisc")
            {
                if (tinyRewind.Count == 0)
                    return DebugOperationResult.Conflict("No checkpoint available for rewind.");
                var cp = tinyRewind.Pop();
                tinySim!.RestoreSnapshot(cp.Simulator);
                tinyCycle = cp.Cycle;
                tinyUartBytes = new List<byte>(cp.UartBytes);
                return DebugOperationResult.Ok(new { state = BuildStateLocked() });
            }

            if (currentTarget == "rv32")
            {
                var res = rv32Session!.StepBack();
                if (!res.Success)
                    return DebugOperationResult.Conflict(string.Join("; ", res.Diagnostics));
                return DebugOperationResult.Ok(new { state = BuildStateLocked() });
            }

            return DebugOperationResult.BadRequest($"Unsupported target '{currentTarget}'.");
        }
    }

    public DebugOperationResult Run(int maxCycles = 5000)
    {
        if (maxCycles < 1 || maxCycles > 100_000)
            return DebugOperationResult.BadRequest("maxCycles must be in 1..100000.");

        lock (gate)
        {
            if (currentTarget == "tinyrisc")
            {
                tinySim!.Set(tinyPorts!["run"], 1);
                tinySim.Set(tinyPorts["tx_ready"], 1);
                tinyRunPin = true;
                tinyTxReady = true;

                int? hitBp = null;
                string stopReason = "maxCycles";
                for (int i = 0; i < maxCycles; i++)
                {
                    if (tinySim.Read(tinyPorts["halted"]) != 0)
                    {
                        stopReason = "halted";
                        break;
                    }
                    hitBp = StepTinyRiscOneCycleLocked();
                    if (hitBp.HasValue)
                    {
                        stopReason = "breakpoint";
                        break;
                    }
                    if (tinySim.Read(tinyPorts["halted"]) != 0)
                    {
                        stopReason = "halted";
                        break;
                    }
                }
                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    hitBreakpointId = hitBp,
                    stopReason
                });
            }

            if (currentTarget == "rv32")
            {
                var res = rv32Session!.RunUntilBreakpoint(maxCycles);
                if (!res.Success)
                    return DebugOperationResult.BadRequest(string.Join("; ", res.Diagnostics));
                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    hitBreakpointId = res.HitBreakpointId,
                    stopReason = res.StopReason
                });
            }

            if (currentTarget is "pipeline" or "cil-pipeline")
            {
                for (int i = 0; i < Math.Min(maxCycles, 64); i++)
                    pipelineSession!.Step(valid: true, data: i + 1, ready: true);
                return DebugOperationResult.Ok(new
                {
                    state = BuildStateLocked(),
                    stopReason = "completed"
                });
            }

            return DebugOperationResult.BadRequest($"Unsupported target '{currentTarget}'.");
        }
    }

    public DebugOperationResult AddWatch(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return DebugOperationResult.BadRequest("Watch name cannot be empty.");

        lock (gate)
        {
            if (currentTarget == "rv32")
            {
                var (ok, err) = rv32Session!.AddWatch(name);
                return ok ? DebugOperationResult.Ok(BuildStateLocked()) : DebugOperationResult.BadRequest(err!);
            }

            if (currentTarget == "tinyrisc")
            {
                if (!tinySim!.ReadAllPorts().ContainsKey(name) && !tinySim.ReadAllRegisters().ContainsKey(name))
                    return DebugOperationResult.BadRequest($"Unknown TinyRisc signal or register '{name}'.");
                if (!tinyWatches.Contains(name, StringComparer.Ordinal))
                    tinyWatches.Add(name);
                return DebugOperationResult.Ok(BuildStateLocked());
            }

            return DebugOperationResult.Ok(BuildStateLocked());
        }
    }

    public DebugOperationResult RemoveWatch(string name)
    {
        lock (gate)
        {
            if (currentTarget == "rv32") rv32Session!.RemoveWatch(name);
            else if (currentTarget == "tinyrisc") tinyWatches.Remove(name);
            return DebugOperationResult.Ok(BuildStateLocked());
        }
    }

    public DebugOperationResult AddBreakpoint(UnifiedBreakpointRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Kind))
            return DebugOperationResult.BadRequest("Breakpoint kind is required.");

        lock (gate)
        {
            if (currentTarget == "rv32")
            {
                if (!Enum.TryParse<RtlBreakpointKind>(req.Kind, ignoreCase: true, out var kind))
                    return DebugOperationResult.BadRequest($"Unknown breakpoint kind '{req.Kind}'.");
                try
                {
                    rv32Session!.AddBreakpoint(req.Name ?? "bp", kind, req.SignalName, req.Value);
                    return DebugOperationResult.Ok(BuildStateLocked());
                }
                catch (ArgumentException ex)
                {
                    return DebugOperationResult.BadRequest(ex.Message);
                }
            }

            if (currentTarget == "tinyrisc")
            {
                tinyBreakpoints.Add((nextTinyBpId++, req.Kind.ToLowerInvariant(), req.SignalName, req.Value));
                return DebugOperationResult.Ok(BuildStateLocked());
            }

            return DebugOperationResult.Ok(BuildStateLocked());
        }
    }

    public DebugOperationResult ClearBreakpoints()
    {
        lock (gate)
        {
            if (currentTarget == "rv32") rv32Session!.ClearBreakpoints();
            else if (currentTarget == "tinyrisc")
            {
                tinyBreakpoints.Clear();
                tinyLastBpVals.Clear();
            }
            return DebugOperationResult.Ok(BuildStateLocked());
        }
    }

    public DebugOperationResult ReadMemory(string? memName, int offset, int count)
    {
        if (offset < 0 || count < 1 || count > 256)
            return DebugOperationResult.BadRequest("Offset must be >= 0 and count in 1..256.");

        lock (gate)
        {
            if (currentTarget == "tinyrisc")
            {
                string targetMem = string.IsNullOrWhiteSpace(memName) ? "scratch" : memName;
                try
                {
                    int depth = tinySim!.GetMemoryDepth(targetMem);
                    int width = tinySim.GetMemoryWidth(targetMem);
                    if (offset >= depth)
                        return DebugOperationResult.BadRequest($"Offset {offset} >= memory depth {depth}.");
                    int n = Math.Min(count, depth - offset);
                    var wordsHex = new string[n];
                    for (int i = 0; i < n; i++)
                        wordsHex[i] = FormatUnsignedHex(tinySim.ReadMemoryWord(targetMem, offset + i), width);
                    return DebugOperationResult.Ok(new
                    {
                        memory = targetMem,
                        depth,
                        width,
                        offset,
                        wordsHex
                    });
                }
                catch (ArgumentException ex)
                {
                    return DebugOperationResult.BadRequest(ex.Message);
                }
            }

            if (currentTarget == "rv32")
            {
                var mems = rv32Session!.ListMemories();
                if (mems.Count == 0)
                    return DebugOperationResult.BadRequest("Selected target has no memories.");
                string targetMem = string.IsNullOrWhiteSpace(memName) ? mems[0].Name : memName;
                var res = rv32Session.ReadMemory(targetMem, offset, count);
                if (!res.Success)
                    return DebugOperationResult.BadRequest(res.Error!);
                var meta = mems.First(m => m.Name == targetMem);
                return DebugOperationResult.Ok(new
                {
                    memory = targetMem,
                    depth = meta.Depth,
                    width = meta.Width,
                    offset,
                    wordsHex = res.WordsHex
                });
            }

            return DebugOperationResult.Ok(new
            {
                memory = "",
                depth = 0,
                width = 0,
                offset = 0,
                wordsHex = Array.Empty<string>()
            });
        }
    }

    public DebugOperationResult WriteMemory(UnifiedMemoryWriteRequest req)
    {
        if (req is null)
            return DebugOperationResult.BadRequest("Memory write payload required.");

        if (!TryParseBigInt(req.Value, out var parsedVal))
            return DebugOperationResult.BadRequest("Invalid memory word value; provide decimal integer or '0x...' hex string.");

        lock (gate)
        {
            if (currentTarget == "tinyrisc")
            {
                string targetMem = string.IsNullOrWhiteSpace(req.Name) ? "scratch" : req.Name;
                try
                {
                    tinySim!.WriteMemoryWord(targetMem, req.Address, parsedVal);
                    return DebugOperationResult.Ok(BuildStateLocked());
                }
                catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
                {
                    return DebugOperationResult.BadRequest(ex.Message);
                }
            }

            if (currentTarget == "rv32")
            {
                var mems = rv32Session!.ListMemories();
                if (mems.Count == 0)
                    return DebugOperationResult.BadRequest("Selected target has no memories.");
                string targetMem = string.IsNullOrWhiteSpace(req.Name) ? mems[0].Name : req.Name;
                var (ok, err) = rv32Session.WriteMemory(targetMem, req.Address, parsedVal);
                return ok ? DebugOperationResult.Ok(BuildStateLocked()) : DebugOperationResult.BadRequest(err!);
            }

            return DebugOperationResult.BadRequest($"Target '{currentTarget}' has no editable RAM.");
        }
    }

    public string ExportVcd()
    {
        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
                return pipelineSession!.ExportVcd();
            if (currentTarget == "rv32")
                return rv32Session!.ExportVcd();
            if (currentTarget == "tinyrisc")
                return ExportTinyRiscVcdLocked();
            return string.Empty;
        }
    }

    public string ExportSnapshotJson()
    {
        lock (gate)
        {
            if (currentTarget == "rv32")
                return rv32Session!.ExportSnapshotJson();
            if (currentTarget is "pipeline" or "cil-pipeline")
                return pipelineSession!.ExportTraceJson();
            return JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                target = "tinyrisc",
                cycle = tinyCycle,
                uartBytes = tinyUartBytes.Select(b => (int)b).ToArray(),
                scratchRam = Enumerable.Range(0, tinySim!.GetMemoryDepth("scratch"))
                    .Select(i => tinySim.ReadMemoryWord("scratch", i).ToString(CultureInfo.InvariantCulture))
                    .ToArray(),
                ports = tinySim.ReadAllPorts().ToDictionary(kv => kv.Key, kv => kv.Value.ToString(CultureInfo.InvariantCulture))
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    public DebugOperationResult ImportSnapshotJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return DebugOperationResult.BadRequest("Snapshot JSON must not be empty.");

        lock (gate)
        {
            if (currentTarget == "rv32")
            {
                var res = rv32Session!.ImportSnapshotJson(json);
                return res.Success
                    ? DebugOperationResult.Ok(BuildStateLocked())
                    : DebugOperationResult.BadRequest(string.Join("; ", res.Diagnostics));
            }
            return DebugOperationResult.BadRequest("Portable RTL snapshot import is supported on the 'rv32' Core RTL target.");
        }
    }

    public string ExportSchematicSvg()
    {
        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
                return pipelineSession!.ExportDataflowSvg();
            if (currentTarget == "rv32")
                return GateNetlistEmitter.EmitHierarchySvg(rv32Design!);
            return BuildTinyRiscSvgLocked();
        }
    }

    public object GetHierarchy()
    {
        lock (gate)
        {
            if (currentTarget == "rv32")
                return rv32Session!.GetHierarchyTree();
            if (currentTarget == "tinyrisc")
            {
                return new
                {
                    instanceName = "HelloWorld",
                    moduleName = "TinyRisc16",
                    signals = tinySim!.ReadAllPorts().Keys.OrderBy(x => x).ToArray(),
                    memories = tinySim.ListMemoryNames(),
                    children = new[]
                    {
                        new { instanceName = "rom", moduleName = "InstructionRom33x16", signals = new[] { "pc", "instruction" }, memories = Array.Empty<string>(), children = Array.Empty<object>() },
                        new { instanceName = "ram", moduleName = "ScratchRam256x16", signals = new[] { "r0", "r1", "r2" }, memories = new[] { "scratch" }, children = Array.Empty<object>() },
                        new { instanceName = "uart", moduleName = "MmioUart0xFF02", signals = new[] { "tx_valid", "tx_data", "tx_ready" }, memories = Array.Empty<string>(), children = Array.Empty<object>() }
                    }
                };
            }
            return new
            {
                instanceName = currentTarget,
                moduleName = pipelineSession!.Frontend,
                signals = new[] { "input_valid", "input_ready", "input_data", "output_valid", "output_ready", "output_data" },
                memories = Array.Empty<string>(),
                children = Array.Empty<object>()
            };
        }
    }

    public string ExportPipelineTraceJson()
    {
        lock (gate)
        {
            if (currentTarget is "pipeline" or "cil-pipeline")
                return pipelineSession!.ExportTraceJson();
            return ExportSnapshotJson();
        }
    }

    private object BuildStateLocked()
    {
        if (currentTarget is "pipeline" or "cil-pipeline")
        {
            var s = pipelineSession!.CurrentPreEdgeSample();
            var h = pipelineSession.Handle;
            return new
            {
                target = currentTarget,
                backend = currentBackend,
                cycle = pipelineSession.Cycle,
                timePs = pipelineSession.Cycle * 10_000,
                graph = h.DataflowGraph,
                inputReady = s.InputReady,
                outputValid = s.OutputValid,
                inputAccepted = s.InputAccepted,
                outputAccepted = s.OutputAccepted,
                inputStalled = s.InputStalled,
                outputStalled = s.OutputStalled,
                stageOccupied = s.StageOccupied,
                outputData = pipelineSession.CurrentOutputData(),
                pendingTokens = pipelineSession.PendingTokens,
                stageTokenIds = pipelineSession.CurrentStageTokens,
                canStepBack = pipelineSession.CanStepBack,
                rewindDepth = pipelineSession.RewindDepth,
                halted = false,
                fault = false,
                uartBytes = Array.Empty<int>(),
                uartText = "",
                memories = Array.Empty<object>(),
                registers = new Dictionary<string, string>
                {
                    ["output_data"] = pipelineSession.CurrentOutputData()
                },
                watches = new Dictionary<string, string>
                {
                    ["input_ready"] = s.InputReady ? "1" : "0",
                    ["output_valid"] = s.OutputValid ? "1" : "0",
                    ["output_data"] = pipelineSession.CurrentOutputData()
                },
                breakpoints = Array.Empty<object>()
            };
        }

        if (currentTarget == "tinyrisc")
        {
            var ports = tinySim!.ReadAllPorts();
            var regs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in new[] { "pc", "ir", "phase", "halted", "fault", "retired", "last_pc", "leds", "tx_valid", "tx_data", "rx_ready", "r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7" })
            {
                if (ports.TryGetValue(name, out var v))
                {
                    regs[name] = v.ToString(CultureInfo.InvariantCulture);
                    if (name == "ir") regs["instruction"] = regs[name];
                }
            }
            var watches = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var w in tinyWatches)
            {
                string key = w == "instruction" ? "ir" : w;
                if (ports.TryGetValue(key, out var pv)) watches[w] = pv.ToString(CultureInfo.InvariantCulture);
            }

            string text = Encoding.ASCII.GetString(tinyUartBytes.ToArray());
            return new
            {
                target = "tinyrisc",
                backend = "interpreted",
                cycle = tinyCycle,
                timePs = tinyCycle * 10_000,
                pc = ports.GetValueOrDefault("pc", BigInteger.Zero).ToString(CultureInfo.InvariantCulture),
                instruction = ports.GetValueOrDefault("ir", BigInteger.Zero).ToString(CultureInfo.InvariantCulture),
                halted = ports.GetValueOrDefault("halted", BigInteger.Zero) != 0,
                fault = ports.GetValueOrDefault("fault", BigInteger.Zero) != 0,
                canStepBack = tinyRewind.Count > 0,
                rewindDepth = tinyRewind.Count,
                uartBytes = tinyUartBytes.Select(b => (int)b).ToArray(),
                uartText = text,
                memories = new[] { new { name = "scratch", depth = 256, width = 16 } },
                registers = regs,
                watches,
                breakpoints = tinyBreakpoints.Select(b => new { id = b.Id, kind = b.Kind, signalName = b.SignalName, value = b.Value }).ToArray()
            };
        }

        var rvSigs = rv32Session!.GetAllSignals();
        var rvRegs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in rvSigs.Take(64))
            rvRegs[s.Key] = s.ValueHex;

        return new
        {
            target = "rv32",
            backend = currentBackend,
            cycle = rv32Session.Cycle,
            timePs = rv32Session.TimePs,
            halted = false,
            fault = false,
            canStepBack = rv32Session.CanStepBack,
            rewindDepth = rv32Session.RewindDepth,
            uartBytes = Array.Empty<int>(),
            uartText = "",
            memories = rv32Session.ListMemories().Select(m => new { name = m.Name, depth = m.Depth, width = m.Width }).ToArray(),
            registers = rvRegs,
            watches = rv32Session.GetWatches(),
            breakpoints = rv32Session.Breakpoints,
            signals = rvSigs.Take(128).ToArray()
        };
    }

    private void InitTinyRiscLocked()
    {
        ushort[] rom = BuiltinTinyRiscHelloRom;
        tinyModule = TinyRisc.Build(rom, "HelloWorld");
        tinySim = tinyModule.Simulate();
        tinyPorts = tinyModule.Ports.ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
        ResetTinyRiscLocked();
    }

    private void ResetTinyRiscLocked()
    {
        tinySim!.Tick(true);
        tinyRunPin = true;
        tinyTxReady = true;
        tinySim.Set(tinyPorts!["run"], 1);
        tinySim.Set(tinyPorts["step"], 0);
        tinySim.Set(tinyPorts["switches"], 42);
        tinySim.Set(tinyPorts["rx_valid"], 0);
        tinySim.Set(tinyPorts["rx_data"], 0);
        tinySim.Set(tinyPorts["tx_ready"], 1);
        tinyCycle = 0;
        tinyUartBytes.Clear();
        tinyRewind.Clear();
        tinyLastBpVals.Clear();
    }

    private int? StepTinyRiscOneCycleLocked()
    {
        if (tinyRewind.Count == 256)
        {
            var kept = tinyRewind.Reverse().Skip(1).ToArray();
            tinyRewind.Clear();
            foreach (var c in kept) tinyRewind.Push(c);
        }
        tinyRewind.Push(new TinyRiscCheckpoint(tinySim!.CaptureSnapshot(), tinyCycle, new List<byte>(tinyUartBytes)));

        bool acceptedTx = tinyTxReady && tinySim.Read(tinyPorts!["tx_valid"]) != 0;
        byte txOctet = (byte)(int)tinySim.Read(tinyPorts!["tx_data"]);

        tinySim.Tick();
        tinyCycle++;

        if (acceptedTx)
            tinyUartBytes.Add(txOctet);

        var ports = tinySim.ReadAllPorts();
        foreach (var bp in tinyBreakpoints)
        {
            bool matched = false;
            if (bp.Kind == "cycle" && tinyCycle >= bp.Value) matched = true;
            else if (bp.Kind == "register" && bp.SignalName is not null && ports.TryGetValue(bp.SignalName, out var rv))
                matched = (long)rv == bp.Value;
            else if (bp.Kind == "signalnonzero" && bp.SignalName is not null && ports.TryGetValue(bp.SignalName, out var nz))
                matched = nz != 0;

            if (matched) return bp.Id;
        }
        return null;
    }

    private string ExportTinyRiscVcdLocked()
    {
        var sb = new StringBuilder();
        var p = tinySim!.ReadAllPorts();
        sb.AppendLine("$version SharpHDL TinyRisc16 Live SnapshotTrace $end");
        sb.AppendLine("$timescale 1ns $end");
        sb.AppendLine("$scope module TinyRisc16 $end");
        sb.AppendLine("$var wire 1 ! clk $end");
        sb.AppendLine("$var wire 16 \" pc $end");
        sb.AppendLine("$var wire 16 # instruction $end");
        sb.AppendLine("$var wire 1 $ tx_valid $end");
        sb.AppendLine("$var wire 8 % tx_data $end");
        sb.AppendLine("$var wire 1 & halted $end");
        sb.AppendLine("$upscope $end");
        sb.AppendLine("$enddefinitions $end");
        sb.AppendLine($"#{tinyCycle * 10}");
        sb.AppendLine("1!");
        sb.AppendLine($"b{ToBin(p["pc"], 16)} \"");
        sb.AppendLine($"b{ToBin(p["ir"], 16)} #");
        sb.AppendLine($"{(p["tx_valid"] != 0 ? "1" : "0")}$");
        sb.AppendLine($"b{ToBin(p["tx_data"], 8)} %");
        sb.AppendLine($"{(p["halted"] != 0 ? "1" : "0")}&");
        return sb.ToString();
    }

    private string BuildTinyRiscSvgLocked()
    {
        var p = tinySim!.ReadAllPorts();
        string uart = Encoding.ASCII.GetString(tinyUartBytes.ToArray()).Replace("\r", "\\r").Replace("\n", "\\n");
        return $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="760" height="260" viewBox="0 0 760 260" style="background:#0d1422;font-family:system-ui,sans-serif">
              <rect x="20" y="30" width="160" height="170" rx="10" fill="#17253b" stroke="#4f6e99"/>
              <text x="100" y="56" fill="#ecf2ff" font-size="13" font-weight="600" text-anchor="middle">ROM (33x16)</text>
              <text x="100" y="90" fill="#5bd7b0" font-size="12" text-anchor="middle">PC = {FormatUnsignedHex(p["pc"], 16)}</text>
              <text x="100" y="116" fill="#9fc0eb" font-size="12" text-anchor="middle">IR = {FormatUnsignedHex(p["ir"], 16)}</text>
              <rect x="230" y="30" width="240" height="170" rx="10" fill="#14323a" stroke="#4dd5a3"/>
              <text x="350" y="56" fill="#ecf2ff" font-size="13" font-weight="600" text-anchor="middle">TinyRisc16 Core</text>
              <text x="350" y="90" fill="#ecf2ff" font-size="12" text-anchor="middle">Cycle: {tinyCycle} · Halted: {(p["halted"] != 0)}</text>
              <text x="350" y="114" fill="#9fc0eb" font-size="11" text-anchor="middle">R1={FormatUnsignedHex(p["r1"], 16)}  R2={FormatUnsignedHex(p["r2"], 16)}  R3={FormatUnsignedHex(p["r3"], 16)}</text>
              <text x="350" y="138" fill="#9fc0eb" font-size="11" text-anchor="middle">LEDs = {FormatUnsignedHex(p["leds"], 16)}  Fault = {p["fault"]}</text>
              <rect x="520" y="25" width="215" height="80" rx="10" fill="#1b2a42" stroke="#58749e"/>
              <text x="627" y="52" fill="#ecf2ff" font-size="12" font-weight="600" text-anchor="middle">Scratch RAM (256x16)</text>
              <text x="627" y="76" fill="#9fc0eb" font-size="11" text-anchor="middle">ram[0] = {FormatUnsignedHex(tinySim.ReadMemoryWord("scratch", 0), 16)}</text>
              <rect x="520" y="125" width="215" height="85" rx="10" fill="#23203d" stroke="#8574c7"/>
              <text x="627" y="150" fill="#ecf2ff" font-size="12" font-weight="600" text-anchor="middle">UART TX (0xFF02)</text>
              <text x="627" y="174" fill="#fbbf63" font-size="11" text-anchor="middle">{tinyUartBytes.Count}B: {System.Net.WebUtility.HtmlEncode(uart)}</text>
              <line x1="180" y1="105" x2="230" y2="105" stroke="#6ea8fe" stroke-width="2"/>
              <line x1="470" y1="70" x2="520" y2="70" stroke="#6ea8fe" stroke-width="2"/>
              <line x1="470" y1="160" x2="520" y2="160" stroke="#fbbf63" stroke-width="2"/>
            </svg>
            """;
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

    private static bool TryParseBigInt(JsonElement elem, out BigInteger value)
    {
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out long l))
        {
            value = l;
            return true;
        }
        if (elem.ValueKind == JsonValueKind.String)
        {
            string? s = elem.GetString()?.Trim();
            if (string.IsNullOrEmpty(s)) { value = BigInteger.Zero; return false; }
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return BigInteger.TryParse("0" + s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
            return BigInteger.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        value = BigInteger.Zero;
        return false;
    }
}
