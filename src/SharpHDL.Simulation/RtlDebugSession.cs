using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>Selectable execution backend for <see cref="RtlDebugSession"/> (<c>ENV-017</c>).</summary>
public enum RtlDebugBackend
{
    Interpreted,
    Compiled64,
    FourState64,
    FourStateArbitrary,
    GateLevelAig
}

/// <summary>Hardware condition breakpoint kind supported by <see cref="RtlDebugSession"/>.</summary>
public enum RtlBreakpointKind
{
    CycleAtOrAfter,
    SignalEquals,
    SignalChanged,
    SignalNonZero
}

/// <summary>Registered hardware condition breakpoint.</summary>
public sealed record RtlBreakpoint(
    int Id,
    string Name,
    RtlBreakpointKind Kind,
    string? SignalName,
    BigInteger TargetValue);

/// <summary>Live observed state for a single RTL signal including optional C# source origin.</summary>
public sealed record RtlSignalSnapshot(
    string Key,
    string Name,
    int Width,
    bool Signed,
    string ValueDecimal,
    string ValueHex,
    string? FourState,
    string? SourceFile,
    int? SourceLine);

/// <summary>Hierarchical module/instance tree node exported by <see cref="RtlDebugSession.GetHierarchyTree"/>.</summary>
public sealed record RtlHierarchyNode(
    string InstanceName,
    string ModuleName,
    IReadOnlyList<string> Signals,
    IReadOnlyList<string> Memories,
    IReadOnlyList<RtlHierarchyNode> Children);

/// <summary>Railway outcome returned from stepping or running an <see cref="RtlDebugSession"/>.</summary>
public sealed record RtlDebugStepResult(
    bool Success,
    long Cycle,
    long TimePs,
    int? HitBreakpointId,
    string? StopReason,
    IReadOnlyList<string> Diagnostics)
{
    public static RtlDebugStepResult Fail(long cycle, long timePs, params string[] diagnostics) =>
        new(false, cycle, timePs, null, "error", Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Unified multi-backend hardware debugging session for <see cref="RtlDesign"/>
/// supporting Interpreted, Compiled64, 4-state (<c>0/1/X/Z</c>), and GateLevelAig backends
/// with step, bounded checkpoint rewind, watches, breakpoints, live RAM editing, VCD export,
/// and portable JSON snapshot round-tripping (<c>PAR-007</c>–<c>PAR-011</c>, <c>DBG-001</c>–<c>DBG-009</c>).
/// </summary>
public sealed class RtlDebugSession
{
    private readonly RtlDesign design;
    private readonly string clockDomain;
    private readonly long clockPeriodPs;
    private readonly int maxRewindDepth;

    private readonly AsyncRtlSimulator? asyncSim;
    private readonly GateLevelSimulator? gateSim;
    private readonly PortableSimulatorSnapshot initialSnapshot;

    private readonly Dictionary<RtlSignal, string> sigToKey;
    private readonly Dictionary<string, RtlSignal> keyToSig;
    private readonly Dictionary<string, RtlSignal> nameToFirstSig;
    private readonly Dictionary<LoweredMemory, string> memToKey;
    private readonly Dictionary<string, LoweredMemory> keyToMem;
    private readonly Dictionary<string, LoweredMemory> nameToFirstMem;
    private readonly HashSet<RtlSignal> drivenSignals = new();

    private readonly List<PortableSimulatorSnapshot> rewindHistory = new();
    private readonly List<long> rewindCycleHistory = new();
    private readonly List<RtlBreakpoint> breakpoints = new();
    private readonly Dictionary<int, BigInteger> lastBreakpointValues = new();
    private readonly List<string> watchKeys = new();
    private int nextBreakpointId = 1;

    public RtlDesign Design => design;
    public RtlDebugBackend Backend { get; }
    public long Cycle { get; private set; }
    public long TimePs => asyncSim is not null ? asyncSim.TimePs : Cycle * clockPeriodPs;
    public int RewindDepth => rewindHistory.Count;
    public bool CanStepBack => rewindHistory.Count > 0;
    public IReadOnlyList<RtlBreakpoint> Breakpoints => breakpoints.AsReadOnly();

    public RtlDebugSession(
        RtlDesign design,
        RtlDebugBackend backend = RtlDebugBackend.Interpreted,
        string clockDomain = "sync",
        long clockPeriodPs = 10_000,
        int maxRewindDepth = 128)
    {
        this.design = design ?? throw new ArgumentNullException(nameof(design));
        if (clockPeriodPs < 2 || clockPeriodPs % 2 != 0)
            throw new ArgumentOutOfRangeException(nameof(clockPeriodPs), "Clock period must be an even integer >= 2 ps.");
        if (maxRewindDepth < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRewindDepth));

        Backend = backend;
        this.clockDomain = clockDomain;
        this.clockPeriodPs = clockPeriodPs;
        this.maxRewindDepth = maxRewindDepth;

        sigToKey = PortableSimulatorSnapshot.BuildUniqueSignalKeys(design);
        keyToSig = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
        nameToFirstSig = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
        foreach (var (sig, key) in sigToKey)
        {
            keyToSig[key] = sig;
            nameToFirstSig.TryAdd(sig.Name, sig);
        }

        memToKey = PortableSimulatorSnapshot.BuildUniqueMemoryKeys(design);
        keyToMem = new Dictionary<string, LoweredMemory>(StringComparer.Ordinal);
        nameToFirstMem = new Dictionary<string, LoweredMemory>(StringComparer.Ordinal);
        foreach (var (mem, key) in memToKey)
        {
            keyToMem[key] = mem;
            nameToFirstMem.TryAdd(mem.Name, mem);
        }

        foreach (var s in design.AllCombDrivers.Keys) drivenSignals.Add(s);
        foreach (var dict in design.AllSyncDrivers.Values)
            foreach (var s in dict.Keys) drivenSignals.Add(s);
        foreach (var m in design.AllMemories)
            foreach (var rp in m.ReadPorts) drivenSignals.Add(rp.Data);

        if (backend == RtlDebugBackend.GateLevelAig)
        {
            var lowered = GateNetlist.Lower(design);
            if (!lowered.Success || lowered.Netlist is null)
                throw new InvalidOperationException(
                    "GateLevelAig lowering failed: " + string.Join("; ", lowered.Diagnostics));
            gateSim = new GateLevelSimulator(lowered.Netlist);
            initialSnapshot = gateSim.CapturePortableSnapshot();
        }
        else
        {
            asyncSim = new AsyncRtlSimulator(
                design,
                compiled: backend == RtlDebugBackend.Compiled64,
                fourState: backend is RtlDebugBackend.FourState64 or RtlDebugBackend.FourStateArbitrary,
                initResetLessAsX: true,
                widthPolicy: backend == RtlDebugBackend.FourStateArbitrary
                    ? FourStateWidthPolicy.ArbitraryWidthFallback
                    : FourStateWidthPolicy.RejectOver64);

            foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                if (!design.AllCombDrivers.ContainsKey(dom.Clk))
                    asyncSim.AddClock(dom.Name, clockPeriodPs);
            }
            asyncSim.EnableVcd();
            initialSnapshot = asyncSim.CapturePortableSnapshot();
        }
    }

    public void Reset()
    {
        rewindHistory.Clear();
        rewindCycleHistory.Clear();
        lastBreakpointValues.Clear();
        Cycle = 0;

        if (gateSim is not null)
            gateSim.Reset();
        else
            asyncSim!.RestorePortableSnapshot(initialSnapshot);
    }

    public (bool Success, string? Error) SetInput(string signalKeyOrName, BigInteger value)
    {
        if (string.IsNullOrWhiteSpace(signalKeyOrName))
            return (false, "Signal name cannot be empty.");

        if (gateSim is not null)
        {
            try
            {
                gateSim.SetInput(signalKeyOrName, value);
                return (true, null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return (false, ex.Message);
            }
        }

        if (!TryResolveSignal(signalKeyOrName, out var sig))
            return (false, $"Unknown signal '{signalKeyOrName}'.");
        if (drivenSignals.Contains(sig))
            return (false, $"Cannot externally drive hardware-driven signal '{signalKeyOrName}'.");

        try
        {
            asyncSim!.Set(sig, value);
            return (true, null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }

    public RtlDebugStepResult Step(int cycles = 1)
    {
        if (cycles < 1)
            return RtlDebugStepResult.Fail(Cycle, TimePs, "Step cycles must be >= 1.");

        int? hitBp = null;
        string? stopReason = "step";

        try
        {
            for (int c = 0; c < cycles; c++)
            {
                PushCheckpoint();
                AdvanceOneCycle();
                Cycle++;
                hitBp = EvaluateBreakpoints();
                if (hitBp.HasValue)
                {
                    stopReason = "breakpoint";
                    break;
                }
            }
            return new RtlDebugStepResult(true, Cycle, TimePs, hitBp, stopReason, Array.Empty<string>());
        }
        catch (Exception ex) when (ex is RtlAssertionException or InvalidOperationException)
        {
            return RtlDebugStepResult.Fail(Cycle, TimePs, ex.Message);
        }
    }

    public RtlDebugStepResult RunUntilBreakpoint(int maxCycles = 10_000)
    {
        if (maxCycles < 1)
            return RtlDebugStepResult.Fail(Cycle, TimePs, "maxCycles must be >= 1.");

        try
        {
            for (int c = 0; c < maxCycles; c++)
            {
                PushCheckpoint();
                AdvanceOneCycle();
                Cycle++;
                int? hitBp = EvaluateBreakpoints();
                if (hitBp.HasValue)
                    return new RtlDebugStepResult(true, Cycle, TimePs, hitBp, "breakpoint", Array.Empty<string>());
            }
            return new RtlDebugStepResult(true, Cycle, TimePs, null, $"maxCycles:{maxCycles}", Array.Empty<string>());
        }
        catch (Exception ex) when (ex is RtlAssertionException or InvalidOperationException)
        {
            return RtlDebugStepResult.Fail(Cycle, TimePs, ex.Message);
        }
    }

    public SnapshotRestoreResult StepBack()
    {
        if (rewindHistory.Count == 0)
            return SnapshotRestoreResult.Fail("No checkpoint available to step back.");

        var snap = rewindHistory[^1];
        long prevCycle = rewindCycleHistory[^1];
        var res = RestoreCheckpoint(snap);
        if (!res.Success) return res;

        rewindHistory.RemoveAt(rewindHistory.Count - 1);
        rewindCycleHistory.RemoveAt(rewindCycleHistory.Count - 1);
        Cycle = prevCycle;
        RefreshBreakpointBaselines();
        return SnapshotRestoreResult.Ok();
    }

    public (bool Success, string? Error) AddWatch(string signalKeyOrName)
    {
        if (!TryReadSignalDecimal(signalKeyOrName, out string resolvedKey, out _))
            return (false, $"Unknown signal or port '{signalKeyOrName}'.");
        if (!watchKeys.Contains(resolvedKey, StringComparer.Ordinal))
            watchKeys.Add(resolvedKey);
        return (true, null);
    }

    public bool RemoveWatch(string signalKeyOrName)
    {
        if (watchKeys.Remove(signalKeyOrName)) return true;
        if (TryResolveSignal(signalKeyOrName, out var sig) && sigToKey.TryGetValue(sig, out var key))
            return watchKeys.Remove(key);
        return false;
    }

    public IReadOnlyDictionary<string, string> GetWatches()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in watchKeys)
        {
            if (TryReadSignalDecimal(k, out _, out var dec))
                dict[k] = dec;
        }
        return dict;
    }

    public RtlBreakpoint AddBreakpoint(
        string name,
        RtlBreakpointKind kind,
        string? signalName = null,
        BigInteger? targetValue = null)
    {
        if (kind != RtlBreakpointKind.CycleAtOrAfter && string.IsNullOrWhiteSpace(signalName))
            throw new ArgumentException("Signal-based breakpoint requires SignalName.", nameof(signalName));
        if (kind != RtlBreakpointKind.CycleAtOrAfter && !TryReadSignalValue(signalName!, out var curVal))
            throw new ArgumentException($"Unknown signal '{signalName}'.", nameof(signalName));

        var bp = new RtlBreakpoint(
            nextBreakpointId++,
            string.IsNullOrWhiteSpace(name) ? $"bp_{nextBreakpointId}" : name,
            kind,
            signalName,
            targetValue ?? BigInteger.Zero);
        breakpoints.Add(bp);
        if (kind == RtlBreakpointKind.SignalChanged && TryReadSignalValue(signalName!, out var baseline))
            lastBreakpointValues[bp.Id] = baseline;
        return bp;
    }

    public bool RemoveBreakpoint(int id)
    {
        lastBreakpointValues.Remove(id);
        return breakpoints.RemoveAll(b => b.Id == id) > 0;
    }

    public void ClearBreakpoints()
    {
        breakpoints.Clear();
        lastBreakpointValues.Clear();
    }

    public IReadOnlyList<RtlSignalSnapshot> GetAllSignals()
    {
        if (gateSim is not null)
        {
            var list = new List<RtlSignalSnapshot>();
            foreach (var port in gateSim.Netlist.Outputs)
            {
                BigInteger val = gateSim.GetOutput(port.Name);
                list.Add(new RtlSignalSnapshot(
                    port.Name, port.Name, port.Shape.Width, port.Shape.Signed,
                    val.ToString(), FormatUnsignedHex(val, port.Shape.Width), null, null, null));
            }
            foreach (var (sigName, bits) in gateSim.Netlist.TrackedSignals.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                BigInteger val = gateSim.GetSignal(sigName);
                nameToFirstSig.TryGetValue(sigName, out var rtlSig);
                var orig = rtlSig?.BestOrigin;
                list.Add(new RtlSignalSnapshot(
                    sigName, sigName, bits.Count, rtlSig?.Signed ?? false,
                    val.ToString(), FormatUnsignedHex(val, bits.Count), null, orig?.FilePath, orig?.LineNumber));
            }
            return list;
        }

        var result = new List<RtlSignalSnapshot>(design.AllSignals.Count);
        foreach (var (sig, key) in sigToKey)
        {
            var fw = asyncSim!.GetFourStateBig(sig);
            var orig = sig.BestOrigin;
            string hex = FormatUnsignedHex(fw.Value, sig.Width);
            string? fourState = asyncSim.IsFourState ? fw.FormatVerilog() : null;
            result.Add(new RtlSignalSnapshot(
                key, sig.Name, sig.Width, sig.Signed,
                fw.Value.ToString(), hex, fourState, orig?.FilePath, orig?.LineNumber));
        }
        return result;
    }

    public IReadOnlyList<(string Name, int Depth, int Width)> ListMemories() =>
        design.AllMemories
            .Select(m => (memToKey[m], m.Depth, m.ElementShape.Width))
            .ToArray();

    public (bool Success, string[] WordsHex, string? Error) ReadMemory(string memName, int offset, int count)
    {
        if (gateSim is not null)
            return (false, Array.Empty<string>(), "GateLevelAig bit-blasts memories into DFFs; select Interpreted, Compiled64, or FourState for RAM inspection.");
        if (!TryResolveMemory(memName, out var mem))
            return (false, Array.Empty<string>(), $"Unknown memory '{memName}'.");
        if (offset < 0 || offset >= mem.Depth || count < 0)
            return (false, Array.Empty<string>(), $"Offset {offset} / count {count} out of range [0, {mem.Depth}).");

        int n = Math.Min(count, mem.Depth - offset);
        var words = new string[n];
        for (int i = 0; i < n; i++)
        {
            var v = asyncSim!.ReadMemoryWord(mem, offset + i);
            words[i] = FormatUnsignedHex(v, mem.ElementShape.Width);
        }
        return (true, words, null);
    }

    private static string FormatUnsignedHex(BigInteger value, int width)
    {
        int hexDigits = Math.Max(1, (width + 3) / 4);
        BigInteger masked = value & ((BigInteger.One << width) - 1);
        string hex = masked.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
        if (hex.Length > hexDigits && hex[0] == '0') hex = hex[^hexDigits..];
        return "0x" + hex.PadLeft(hexDigits, '0');
    }

    public (bool Success, string? Error) WriteMemory(string memName, int address, BigInteger value)
    {
        if (gateSim is not null)
            return (false, "GateLevelAig bit-blasts memories into DFFs; select Interpreted, Compiled64, or FourState to edit RAM.");
        if (!TryResolveMemory(memName, out var mem))
            return (false, $"Unknown memory '{memName}'.");
        if (address < 0 || address >= mem.Depth)
            return (false, $"Address {address} out of range [0, {mem.Depth}).");

        asyncSim!.WriteMemoryWord(mem, address, value);
        return (true, null);
    }

    public string ExportSnapshotJson() =>
        (gateSim is not null ? gateSim.CapturePortableSnapshot() : asyncSim!.CapturePortableSnapshot()).ToJson();

    public SnapshotRestoreResult ImportSnapshotJson(string json)
    {
        var parsed = PortableSimulatorSnapshot.FromJson(json);
        if (!parsed.Success || parsed.Snapshot is null)
            return SnapshotRestoreResult.Fail(parsed.Diagnostics.ToArray());

        var res = RestoreCheckpoint(parsed.Snapshot);
        if (res.Success)
        {
            rewindHistory.Clear();
            rewindCycleHistory.Clear();
            RefreshBreakpointBaselines();
        }
        return res;
    }

    public string ExportVcd() => asyncSim is not null ? asyncSim.ExportVcd() : string.Empty;

    public RtlHierarchyNode GetHierarchyTree()
    {
        RtlHierarchyNode Walk(string instName, Fragment frag)
        {
            var sigs = frag.Signals
                .Select(s => sigToKey.TryGetValue(s, out var k) ? k : s.Name)
                .ToArray();
            var mems = frag.Memories
                .Select(m => memToKey.TryGetValue(m, out var k) ? k : m.Name)
                .ToArray();
            var kids = frag.Subfragments
                .Select(ch => Walk(ch.InstanceName, ch.Child))
                .ToArray();
            return new RtlHierarchyNode(instName, frag.Name, sigs, mems, kids);
        }
        return Walk(design.Top.Name, design.Top);
    }

    private void AdvanceOneCycle()
    {
        if (gateSim is not null)
        {
            if (gateSim.Netlist.Domains.Any(d => d.Name == clockDomain))
                gateSim.StepDomain(clockDomain);
            else if (gateSim.Netlist.Domains.Count > 0)
                gateSim.StepAllDomains();
            return;
        }

        if (design.Domains.Count > 0)
            asyncSim!.RunUntil(asyncSim.TimePs + clockPeriodPs);
    }

    private void PushCheckpoint()
    {
        if (maxRewindDepth <= 0) return;
        var snap = gateSim is not null ? gateSim.CapturePortableSnapshot() : asyncSim!.CapturePortableSnapshot();
        if (rewindHistory.Count == maxRewindDepth)
        {
            rewindHistory.RemoveAt(0);
            rewindCycleHistory.RemoveAt(0);
        }
        rewindHistory.Add(snap);
        rewindCycleHistory.Add(Cycle);
    }

    private SnapshotRestoreResult RestoreCheckpoint(PortableSimulatorSnapshot snap) =>
        gateSim is not null ? gateSim.RestorePortableSnapshot(snap) : asyncSim!.RestorePortableSnapshot(snap);

    private int? EvaluateBreakpoints()
    {
        int? hit = null;
        foreach (var bp in breakpoints)
        {
            bool matched = false;
            switch (bp.Kind)
            {
                case RtlBreakpointKind.CycleAtOrAfter:
                    matched = Cycle >= (long)bp.TargetValue;
                    break;
                case RtlBreakpointKind.SignalEquals:
                    if (bp.SignalName is not null && TryReadSignalValue(bp.SignalName, out var eqVal))
                        matched = eqVal == bp.TargetValue;
                    break;
                case RtlBreakpointKind.SignalNonZero:
                    if (bp.SignalName is not null && TryReadSignalValue(bp.SignalName, out var nzVal))
                        matched = !nzVal.IsZero;
                    break;
                case RtlBreakpointKind.SignalChanged:
                    if (bp.SignalName is not null && TryReadSignalValue(bp.SignalName, out var cur))
                    {
                        matched = lastBreakpointValues.TryGetValue(bp.Id, out var prev) && prev != cur;
                        lastBreakpointValues[bp.Id] = cur;
                    }
                    break;
            }
            if (matched && !hit.HasValue)
                hit = bp.Id;
        }
        return hit;
    }

    private void RefreshBreakpointBaselines()
    {
        foreach (var bp in breakpoints)
        {
            if (bp.Kind == RtlBreakpointKind.SignalChanged && bp.SignalName is not null
                && TryReadSignalValue(bp.SignalName, out var val))
            {
                lastBreakpointValues[bp.Id] = val;
            }
        }
    }

    private bool TryResolveSignal(string keyOrName, out RtlSignal sig) =>
        keyToSig.TryGetValue(keyOrName, out sig!) || nameToFirstSig.TryGetValue(keyOrName, out sig!);

    private bool TryResolveMemory(string keyOrName, out LoweredMemory mem) =>
        keyToMem.TryGetValue(keyOrName, out mem!) || nameToFirstMem.TryGetValue(keyOrName, out mem!);

    private bool TryReadSignalValue(string keyOrName, out BigInteger value)
    {
        if (gateSim is not null)
        {
            if (gateSim.Netlist.Outputs.Any(o => o.Name == keyOrName))
            {
                value = gateSim.GetOutput(keyOrName);
                return true;
            }
            if (gateSim.Netlist.TrackedSignals.ContainsKey(keyOrName))
            {
                value = gateSim.GetSignal(keyOrName);
                return true;
            }
            value = BigInteger.Zero;
            return false;
        }

        if (TryResolveSignal(keyOrName, out var sig))
        {
            value = asyncSim!.Get(sig);
            return true;
        }
        value = BigInteger.Zero;
        return false;
    }

    private bool TryReadSignalDecimal(string keyOrName, out string resolvedKey, out string decimalValue)
    {
        if (TryResolveSignal(keyOrName, out var sig) && asyncSim is not null)
        {
            resolvedKey = sigToKey[sig];
            decimalValue = asyncSim.GetFourStateBig(sig).Value.ToString();
            return true;
        }
        if (TryReadSignalValue(keyOrName, out var val))
        {
            resolvedKey = keyOrName;
            decimalValue = val.ToString();
            return true;
        }
        resolvedKey = keyOrName;
        decimalValue = "0";
        return false;
    }
}
