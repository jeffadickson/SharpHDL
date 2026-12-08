using System.Globalization;
using System.Numerics;
using System.Text;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>Thrown when a hardware <c>Assert</c> fails during simulation.</summary>
public sealed class RtlAssertionException : Exception
{
    public long TimePs { get; }
    public string Domain { get; }

    public RtlAssertionException(string domain, long timePs, string? message)
        : base($"RTL assertion failed in domain '{domain}' at {timePs} ps" +
               (string.IsNullOrWhiteSpace(message) ? "." : $": {message}"))
    {
        Domain = domain;
        TimePs = timePs;
    }
}

/// <summary>
/// Testbench execution context passed to <see cref="AsyncRtlSimulator.AddTestbench"/>.
/// Modeled after Amaranth's <c>SimulatorContext</c> using native C# <c>async</c>/<c>await</c>.
/// </summary>
public sealed class SimContext
{
    private readonly AsyncRtlSimulator sim;

    internal SimContext(AsyncRtlSimulator sim) => this.sim = sim;

    /// <summary>Current simulation timestamp in picoseconds.</summary>
    public long TimePs => sim.TimePs;

    /// <summary>Read the current unsigned bit pattern of <paramref name="signal"/>.</summary>
    public BigInteger Get(RtlSignal signal) => sim.Get(signal);

    /// <summary>Read the current value interpreted according to <paramref name="signal"/>'s signedness.</summary>
    public BigInteger GetSigned(RtlSignal signal) => sim.GetSigned(signal);

    /// <summary>Read an arbitrary RTL expression evaluated against the current simulation state.</summary>
    public BigInteger Eval(Value expr) => sim.Eval(expr);

    /// <summary>Drive a top-level input signal and settle combinational logic immediately.</summary>
    public void Set(RtlSignal signal, BigInteger value) => sim.Set(signal, value);

    public void Set(RtlSignal signal, bool value) => sim.Set(signal, value ? 1 : 0);

    /// <summary>Read 4-state word (&lt;=64 bits) of <paramref name="signal"/>.</summary>
    public FourStateWord GetFourState(RtlSignal signal) => sim.GetFourState(signal);

    /// <summary>Read arbitrary-width 4-state word of <paramref name="signal"/>.</summary>
    public FourStateBigWord GetFourStateBig(RtlSignal signal) => sim.GetFourStateBig(signal);

    public bool HasUnknown(RtlSignal signal) => sim.HasUnknown(signal);
    public bool HasHighZ(RtlSignal signal) => sim.HasHighZ(signal);

    public void SetFourState(RtlSignal signal, FourStateWord word) => sim.SetFourState(signal, word);
    public void SetFourStateBig(RtlSignal signal, FourStateBigWord word) => sim.SetFourStateBig(signal, word);
    public void SetUnknown(RtlSignal signal, ulong unknownMask, ulong knownValue = 0UL) => sim.SetUnknown(signal, unknownMask, knownValue);
    public void SetHighZ(RtlSignal signal, ulong highZMask = ulong.MaxValue) => sim.SetHighZ(signal, highZMask);

    /// <summary>Assert or deassert a clock domain's reset signal (immediately triggers async reset if configured).</summary>
    public void SetReset(string domain, bool active) => sim.SetReset(domain, active);

    /// <summary>Await the next active clock edge of <paramref name="domain"/>.</summary>
    public Task Tick(string domain = "sync") => sim.WaitForTick(domain);

    /// <summary>Await <paramref name="count"/> consecutive active clock edges of <paramref name="domain"/>.</summary>
    public async Task Tick(string domain, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        for (int i = 0; i < count; i++)
            await sim.WaitForTick(domain);
    }

    /// <summary>Advance simulation time by <paramref name="picoseconds"/>.</summary>
    public Task DelayPs(long picoseconds) => sim.WaitForDelayPs(picoseconds);
}

/// <summary>
/// Deterministic, single-threaded, multi-clock <c>async</c>/<c>await</c> RTL simulator with VCD export,
/// modeled after Amaranth's <c>Simulator</c>.
/// </summary>
public sealed class AsyncRtlSimulator
{
    private sealed class ClockSchedule
    {
        public required ClockDomain Domain { get; init; }
        public required long HalfPeriodPs { get; init; }
        public long NextEdgePs { get; set; }
        public bool CurrentLevel { get; set; }
    }

    private readonly RtlDesign design;
    private readonly Dictionary<RtlSignal, BigInteger> state = new();
    private readonly Dictionary<LoweredMemory, BigInteger[]> memoryImages = new();
    private readonly List<object> topoCombSteps = new(); // RtlSignal or (LoweredMemory, LoweredMemoryReadPort)
    private readonly HashSet<RtlSignal> drivenSignals = new();
    private readonly Dictionary<string, ClockSchedule> clocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource>> tickWaiters = new(StringComparer.Ordinal);
    private readonly List<(long WakeTimePs, TaskCompletionSource Tcs)> delayWaiters = new();
    private readonly List<Func<SimContext, Task>> testbenches = new();

    private readonly CompiledRtlKernel? compiledKernel;
    private readonly ulong[]? stateU64;
    private readonly ulong[][]? memU64;
    private readonly Dictionary<string, ulong[]>? pendingU64;

    private readonly FourStateRtlKernel? fourStateKernel;
    private readonly FourStateWord[]? state4;
    private readonly FourStateWord[][]? mem4;
    private readonly Dictionary<string, FourStateWord[]>? pending4;

    private readonly ArbitraryFourStateRtlKernel? fourStateBigKernel;
    private readonly FourStateBigWord[]? state4Big;
    private readonly FourStateBigWord[][]? mem4Big;
    private readonly Dictionary<string, FourStateBigWord[]>? pending4Big;

    private SimulationCoverageTracker? coverageTracker;

    private bool recordVcd;
    private readonly Dictionary<RtlSignal, string> vcdIds = new();
    private readonly Dictionary<RtlSignal, string> vcdLastStrings = new();
    private readonly StringBuilder vcdBody = new();
    private long lastVcdTimestamp = -1;

    /// <summary>Current simulation timestamp in picoseconds.</summary>
    public long TimePs { get; private set; }

    /// <summary>True when executing via the compiled 64-bit .NET Expression-tree DAG JIT kernel.</summary>
    public bool IsCompiled => compiledKernel is not null;

    /// <summary>True when executing in 4-state (<c>0/1/X/Z</c>) propagation mode.</summary>
    public bool IsFourState => fourStateKernel is not null || fourStateBigKernel is not null;

    /// <summary>When true, failing hardware <c>Assert</c> checks throw <see cref="RtlAssertionException"/>.</summary>
    public bool CheckAssertions { get; set; } = true;

    public AsyncRtlSimulator(
        RtlDesign design,
        bool compiled = false,
        bool fourState = false,
        bool initResetLessAsX = true,
        FourStateWidthPolicy widthPolicy = FourStateWidthPolicy.RejectOver64)
    {
        this.design = design ?? throw new ArgumentNullException(nameof(design));

        foreach (var sig in design.AllSignals)
            state[sig] = sig.InitBits;

        foreach (var dom in design.Domains.Values)
        {
            state[dom.Clk] = 0;
            if (dom.Rst is not null) state[dom.Rst] = 0;
        }

        foreach (var mem in design.AllMemories)
            memoryImages[mem] = mem.Init.ToArray();

        foreach (var sig in design.AllCombDrivers.Keys) drivenSignals.Add(sig);
        foreach (var dict in design.AllSyncDrivers.Values)
            foreach (var sig in dict.Keys) drivenSignals.Add(sig);
        foreach (var mem in design.AllMemories)
            foreach (var rp in mem.ReadPorts) drivenSignals.Add(rp.Data);

        BuildCombinationalSchedule();

        if (fourState)
        {
            var syncRegs = new HashSet<RtlSignal>(design.AllSyncDrivers.Values.SelectMany(d => d.Keys));
            fourStateKernel = FourStateRtlKernel.TryBuild(design, topoCombSteps);
            if (fourStateKernel is not null)
            {
                state4 = new FourStateWord[fourStateKernel.SignalSlots.Count];
                foreach (var (sig, slot) in fourStateKernel.SignalSlots)
                {
                    if (initResetLessAsX && sig.ResetLess && syncRegs.Contains(sig))
                        state4[slot] = FourStateWord.AllUnknown(sig.Width);
                    else
                        state4[slot] = FourStateWord.Known(state.TryGetValue(sig, out var v) ? (ulong)v : (ulong)sig.InitBits, sig.Width);
                }

                mem4 = new FourStateWord[design.AllMemories.Count][];
                for (int i = 0; i < design.AllMemories.Count; i++)
                {
                    var m = design.AllMemories[i];
                    mem4[i] = m.Init.Select(v => FourStateWord.Known((ulong)v, m.ElementShape.Width)).ToArray();
                }

                pending4 = new Dictionary<string, FourStateWord[]>(StringComparer.Ordinal);
                foreach (var (domName, plan) in fourStateKernel.Domains)
                    pending4[domName] = new FourStateWord[plan.Registers.Length];
            }
            else if (widthPolicy == FourStateWidthPolicy.ArbitraryWidthFallback)
            {
                fourStateBigKernel = ArbitraryFourStateRtlKernel.Build(design, topoCombSteps);
                state4Big = new FourStateBigWord[fourStateBigKernel.SignalSlots.Count];
                foreach (var (sig, slot) in fourStateBigKernel.SignalSlots)
                {
                    if (initResetLessAsX && sig.ResetLess && syncRegs.Contains(sig))
                        state4Big[slot] = FourStateBigWord.AllUnknown(sig.Width);
                    else
                        state4Big[slot] = FourStateBigWord.Known(state.TryGetValue(sig, out var v) ? v : sig.InitBits, sig.Width);
                }

                mem4Big = new FourStateBigWord[design.AllMemories.Count][];
                for (int i = 0; i < design.AllMemories.Count; i++)
                {
                    var m = design.AllMemories[i];
                    mem4Big[i] = m.Init.Select(v => FourStateBigWord.Known(v, m.ElementShape.Width)).ToArray();
                }

                pending4Big = new Dictionary<string, FourStateBigWord[]>(StringComparer.Ordinal);
                foreach (var (domName, plan) in fourStateBigKernel.Domains)
                    pending4Big[domName] = new FourStateBigWord[plan.Registers.Length];
            }
            else
            {
                throw new NotSupportedException(
                    "Four-state fast kernel requires all signals and memory words to be <= 64 bits. Pass widthPolicy: FourStateWidthPolicy.ArbitraryWidthFallback for >64-bit designs.");
            }
        }
        else if (compiled)
        {
            compiledKernel = CompiledRtlKernel.TryCompile(design, topoCombSteps);
            if (compiledKernel is not null)
            {
                stateU64 = new ulong[compiledKernel.SignalSlots.Count];
                foreach (var (sig, slot) in compiledKernel.SignalSlots)
                    stateU64[slot] = state.TryGetValue(sig, out var v) ? (ulong)v : (ulong)sig.InitBits;

                memU64 = new ulong[design.AllMemories.Count][];
                for (int i = 0; i < design.AllMemories.Count; i++)
                {
                    var m = design.AllMemories[i];
                    memU64[i] = m.Init.Select(v => (ulong)v).ToArray();
                }

                pendingU64 = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
                foreach (var (domName, plan) in compiledKernel.Domains)
                    pendingU64[domName] = new ulong[plan.Registers.Length];
            }
        }

        SettleCombinational(checkAssertions: false);
    }

    /// <summary>Attach a periodic clock to <paramref name="domain"/> with period in picoseconds.</summary>
    public void AddClock(string domain, long periodPs, long phasePs = 0)
    {
        if (periodPs < 2 || periodPs % 2 != 0)
            throw new ArgumentOutOfRangeException(nameof(periodPs), "Clock period must be an even integer >= 2 ps.");
        if (phasePs < 0)
            throw new ArgumentOutOfRangeException(nameof(phasePs));
        if (!design.Domains.TryGetValue(domain, out var dom))
            throw new ArgumentException($"Design does not contain clock domain '{domain}'.", nameof(domain));
        if (clocks.ContainsKey(domain))
            throw new InvalidOperationException($"Clock already attached to domain '{domain}'.");

        long half = periodPs / 2;
        clocks[domain] = new ClockSchedule
        {
            Domain = dom,
            HalfPeriodPs = half,
            NextEdgePs = phasePs + half,
            CurrentLevel = false
        };
    }

    /// <summary>Attach a periodic clock specified in Hertz (rounded to an even picosecond period).</summary>
    public void AddClockHz(string domain, double frequencyHz)
    {
        if (frequencyHz <= 0 || double.IsNaN(frequencyHz) || double.IsInfinity(frequencyHz))
            throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        long halfPs = Math.Max(1, (long)Math.Round(1e12 / (2.0 * frequencyHz)));
        AddClock(domain, halfPs * 2);
    }

    /// <summary>Enable VCD waveform capture from the start of simulation.</summary>
    public void EnableVcd()
    {
        if (recordVcd) return;
        recordVcd = true;
        int idx = 0;
        foreach (var sig in design.AllSignals)
            vcdIds[sig] = EncodeVcdId(idx++);
        RecordVcdSnapshot(0, forceAll: true);
    }

    /// <summary>Enable native bit-level toggle and formal Cover() coverage tracking.</summary>
    public void EnableCoverage()
    {
        if (coverageTracker is not null) return;
        coverageTracker = new SimulationCoverageTracker(design);
        coverageTracker.SampleSignals(Get);
    }

    /// <summary>Return the current coverage report (null if <see cref="EnableCoverage"/> was not called).</summary>
    public SimulationCoverageReport? GetCoverageReport() => coverageTracker?.BuildReport();

    /// <summary>Register an asynchronous testbench coroutine.</summary>
    public void AddTestbench(Func<SimContext, Task> testbench)
    {
        ArgumentNullException.ThrowIfNull(testbench);
        testbenches.Add(testbench);
    }

    public BigInteger Get(RtlSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (fourStateBigKernel is not null && fourStateBigKernel.SignalSlots.TryGetValue(signal, out int s4b))
            return state4Big![s4b].Value;
        if (fourStateKernel is not null && fourStateKernel.SignalSlots.TryGetValue(signal, out int s4))
            return state4![s4].Value;
        if (compiledKernel is not null && compiledKernel.SignalSlots.TryGetValue(signal, out int slot))
            return stateU64![slot];
        return state.TryGetValue(signal, out var v) ? v : signal.InitBits;
    }

    public FourStateWord GetFourState(RtlSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (fourStateKernel is not null && fourStateKernel.SignalSlots.TryGetValue(signal, out int s4))
            return state4![s4];
        if (fourStateBigKernel is not null && fourStateBigKernel.SignalSlots.TryGetValue(signal, out int s4b))
        {
            if (signal.Width > 64)
                throw new InvalidOperationException($"Signal '{signal.Name}' is {signal.Width} bits wide (>64). Use GetFourStateBig instead.");
            return state4Big![s4b].ToWord64();
        }
        return FourStateWord.Known((ulong)Get(signal), Math.Min(64, signal.Width));
    }

    public FourStateBigWord GetFourStateBig(RtlSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (fourStateBigKernel is not null && fourStateBigKernel.SignalSlots.TryGetValue(signal, out int s4b))
            return state4Big![s4b];
        if (fourStateKernel is not null && fourStateKernel.SignalSlots.TryGetValue(signal, out int s4))
            return FourStateBigWord.FromWord(state4![s4], signal.Width);
        return FourStateBigWord.Known(Get(signal), signal.Width);
    }

    public ulong GetUnknownMask(RtlSignal signal) => GetFourState(signal).UnknownMask;
    public bool HasUnknown(RtlSignal signal) => GetFourStateBig(signal).HasUnknown;
    public ulong GetHighZMask(RtlSignal signal) => GetFourState(signal).HighZMask;
    public bool HasHighZ(RtlSignal signal) => GetFourStateBig(signal).HasHighZ;
    public string FormatFourState(RtlSignal signal) => GetFourStateBig(signal).FormatVerilog();

    public BigInteger GetSigned(RtlSignal signal) => signal.Shape.Interpret(Get(signal));

    public BigInteger Eval(Value expr) => EvaluateValue(expr);

    public void Set(RtlSignal signal, BigInteger value)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (drivenSignals.Contains(signal))
            throw new InvalidOperationException($"Cannot externally drive signal '{signal.Name}' because it is driven by hardware.");
        var norm = signal.Shape.NormalizeBits(value);
        if (fourStateBigKernel is not null && fourStateBigKernel.SignalSlots.TryGetValue(signal, out int s4b))
            state4Big![s4b] = FourStateBigWord.Known(norm, signal.Width);
        else if (fourStateKernel is not null && fourStateKernel.SignalSlots.TryGetValue(signal, out int s4))
            state4![s4] = FourStateWord.Known((ulong)norm, signal.Width);
        else if (compiledKernel is not null && compiledKernel.SignalSlots.TryGetValue(signal, out int slot))
            stateU64![slot] = (ulong)norm;
        else
            state[signal] = norm;
        SettleCombinational(checkAssertions: false);
        coverageTracker?.SampleSignals(Get);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
    }

    public void Set(RtlSignal signal, bool value) => Set(signal, value ? 1 : 0);

    public void SetFourState(RtlSignal signal, FourStateWord word)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (fourStateKernel is null && fourStateBigKernel is null)
            throw new InvalidOperationException("SetFourState requires fourState: true in AsyncRtlSimulator.");
        if (drivenSignals.Contains(signal))
            throw new InvalidOperationException($"Cannot externally drive signal '{signal.Name}' because it is driven by hardware.");
        if (fourStateBigKernel is not null)
        {
            if (signal.Width > 64)
                throw new InvalidOperationException($"Signal '{signal.Name}' is {signal.Width} bits wide (>64). Use SetFourStateBig instead.");
            state4Big![fourStateBigKernel.SignalSlots[signal]] = new FourStateBigWord(word.Value, word.UnknownMask, signal.Width, word.HighZMask);
        }
        else
        {
            state4![fourStateKernel!.SignalSlots[signal]] = new FourStateWord(word.Value, word.UnknownMask, signal.Width, word.HighZMask);
        }
        SettleCombinational(checkAssertions: false);
        coverageTracker?.SampleSignals(Get);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
    }

    public void SetFourStateBig(RtlSignal signal, FourStateBigWord word)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (fourStateKernel is null && fourStateBigKernel is null)
            throw new InvalidOperationException("SetFourStateBig requires fourState: true in AsyncRtlSimulator.");
        if (drivenSignals.Contains(signal))
            throw new InvalidOperationException($"Cannot externally drive signal '{signal.Name}' because it is driven by hardware.");
        if (fourStateBigKernel is not null)
            state4Big![fourStateBigKernel.SignalSlots[signal]] = new FourStateBigWord(word.Value, word.UnknownMask, signal.Width, word.HighZMask);
        else
            state4![fourStateKernel!.SignalSlots[signal]] = new FourStateWord((ulong)word.Value, (ulong)word.UnknownMask, signal.Width, (ulong)word.HighZMask);
        SettleCombinational(checkAssertions: false);
        coverageTracker?.SampleSignals(Get);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
    }

    public void SetUnknown(RtlSignal signal, ulong unknownMask, ulong knownValue = 0UL) =>
        SetFourState(signal, new FourStateWord(knownValue, unknownMask, signal.Width));

    public void SetHighZ(RtlSignal signal, ulong highZMask = ulong.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (signal.Width <= 64)
            SetFourState(signal, new FourStateWord(0UL, 0UL, signal.Width, highZMask));
        else
            SetFourStateBig(signal, FourStateBigWord.HighZ(signal.Width));
    }

    public BigInteger ReadMemoryWord(LoweredMemory memory, int address) =>
        ReadMemoryWordFourState(memory, address).Value;

    public FourStateBigWord ReadMemoryWordFourState(LoweredMemory memory, int address)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if ((uint)address >= (uint)memory.Depth)
            throw new ArgumentOutOfRangeException(nameof(address), $"Address {address} is out of bounds [0, {memory.Depth}).");
        int w = memory.ElementShape.Width;
        if (fourStateBigKernel is not null && fourStateBigKernel.MemorySlots.TryGetValue(memory, out int m4b))
            return mem4Big![m4b][address];
        if (fourStateKernel is not null && fourStateKernel.MemorySlots.TryGetValue(memory, out int m4))
            return FourStateBigWord.FromWord(mem4![m4][address], w);
        if (compiledKernel is not null && compiledKernel.MemorySlots.TryGetValue(memory, out int m64))
            return FourStateBigWord.Known(memU64![m64][address], w);
        if (memoryImages.TryGetValue(memory, out var img))
            return FourStateBigWord.Known(img[address], w);
        throw new ArgumentException($"Memory '{memory.Name}' does not belong to this design.", nameof(memory));
    }

    public void WriteMemoryWord(LoweredMemory memory, int address, BigInteger value)
    {
        ArgumentNullException.ThrowIfNull(memory);
        WriteMemoryWordFourState(memory, address, FourStateBigWord.Known(memory.ElementShape.NormalizeBits(value), memory.ElementShape.Width));
    }

    public void WriteMemoryWordFourState(LoweredMemory memory, int address, FourStateBigWord word)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if ((uint)address >= (uint)memory.Depth)
            throw new ArgumentOutOfRangeException(nameof(address), $"Address {address} is out of bounds [0, {memory.Depth}).");
        int w = memory.ElementShape.Width;
        var norm = new FourStateBigWord(word.Value, word.UnknownMask, w, word.HighZMask);

        if (fourStateBigKernel is not null && fourStateBigKernel.MemorySlots.TryGetValue(memory, out int m4b))
            mem4Big![m4b][address] = norm;
        else if (fourStateKernel is not null && fourStateKernel.MemorySlots.TryGetValue(memory, out int m4))
            mem4![m4][address] = new FourStateWord((ulong)norm.Value, (ulong)norm.UnknownMask, w, (ulong)norm.HighZMask);
        else if (compiledKernel is not null && compiledKernel.MemorySlots.TryGetValue(memory, out int m64))
        {
            if (norm.HasUnknownOrHighZ)
                throw new InvalidOperationException("Cannot write 4-state X/Z memory word in 2-state compiled backend.");
            memU64![m64][address] = (ulong)norm.Value;
        }
        else if (memoryImages.TryGetValue(memory, out var img))
        {
            if (norm.HasUnknownOrHighZ)
                throw new InvalidOperationException("Cannot write 4-state X/Z memory word in 2-state interpreted backend.");
            img[address] = norm.Value;
        }
        else
            throw new ArgumentException($"Memory '{memory.Name}' does not belong to this design.", nameof(memory));

        SettleCombinational(checkAssertions: false);
        coverageTracker?.SampleSignals(Get);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
    }

    public PortableSimulatorSnapshot CapturePortableSnapshot()
    {
        string backend = fourStateBigKernel is not null ? "FourStateArbitrary"
                       : fourStateKernel is not null ? "FourState64"
                       : compiledKernel is not null ? "Compiled64"
                       : "Interpreted";

        var sigKeys = PortableSimulatorSnapshot.BuildUniqueSignalKeys(design);
        var memKeys = PortableSimulatorSnapshot.BuildUniqueMemoryKeys(design);

        var sigVals = new Dictionary<string, string>(sigKeys.Count, StringComparer.Ordinal);
        var sigUnk = new Dictionary<string, string>(StringComparer.Ordinal);
        var sigHz = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (sig, key) in sigKeys)
        {
            var w = GetFourStateBig(sig);
            sigVals[key] = PortableSimulatorSnapshot.FormatDecimal(w.Value);
            if (!w.UnknownMask.IsZero) sigUnk[key] = PortableSimulatorSnapshot.FormatDecimal(w.UnknownMask);
            if (!w.HighZMask.IsZero) sigHz[key] = PortableSimulatorSnapshot.FormatDecimal(w.HighZMask);
        }

        var memVals = new Dictionary<string, string[]>(memKeys.Count, StringComparer.Ordinal);
        var memUnk = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var memHz = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (mem, key) in memKeys)
        {
            var vals = new string[mem.Depth];
            var unks = new string[mem.Depth];
            var hzs = new string[mem.Depth];
            bool anyUnk = false, anyHz = false;
            for (int addr = 0; addr < mem.Depth; addr++)
            {
                var w = ReadMemoryWordFourState(mem, addr);
                vals[addr] = PortableSimulatorSnapshot.FormatDecimal(w.Value);
                if (!w.UnknownMask.IsZero)
                {
                    anyUnk = true;
                    unks[addr] = PortableSimulatorSnapshot.FormatDecimal(w.UnknownMask);
                }
                else unks[addr] = "0";
                if (!w.HighZMask.IsZero)
                {
                    anyHz = true;
                    hzs[addr] = PortableSimulatorSnapshot.FormatDecimal(w.HighZMask);
                }
                else hzs[addr] = "0";
            }
            memVals[key] = vals;
            if (anyUnk) memUnk[key] = unks;
            if (anyHz) memHz[key] = hzs;
        }

        return new PortableSimulatorSnapshot(
            PortableSimulatorSnapshot.CurrentSchemaVersion,
            design.Top.Name,
            PortableSimulatorSnapshot.ComputeDesignSha256(design),
            backend,
            TimePs,
            sigVals,
            sigUnk,
            sigHz,
            memVals,
            memUnk,
            memHz);
    }

    public SnapshotRestoreResult RestorePortableSnapshot(PortableSimulatorSnapshot snapshot)
    {
        if (snapshot is null)
            return SnapshotRestoreResult.Fail("Snapshot cannot be null.");
        if (snapshot.SchemaVersion != PortableSimulatorSnapshot.CurrentSchemaVersion)
            return SnapshotRestoreResult.Fail(
                $"Unsupported snapshot schemaVersion {snapshot.SchemaVersion}; expected {PortableSimulatorSnapshot.CurrentSchemaVersion}.");

        string expectedSha = PortableSimulatorSnapshot.ComputeDesignSha256(design);
        if (!string.Equals(snapshot.DesignSha256, expectedSha, StringComparison.OrdinalIgnoreCase))
            return SnapshotRestoreResult.Fail(
                $"Design SHA-256 mismatch: snapshot targets '{snapshot.DesignName}' ({snapshot.DesignSha256}), current simulator runs '{design.Top.Name}' ({expectedSha}).");

        if (snapshot.TimePs < 0)
            return SnapshotRestoreResult.Fail($"Snapshot timePs ({snapshot.TimePs}) must be non-negative.");

        var sigKeys = PortableSimulatorSnapshot.BuildUniqueSignalKeys(design);
        var memKeys = PortableSimulatorSnapshot.BuildUniqueMemoryKeys(design);

        var parsedSignals = new Dictionary<RtlSignal, FourStateBigWord>(sigKeys.Count);
        foreach (var (sig, key) in sigKeys)
        {
            if (!snapshot.SignalValues.TryGetValue(key, out var rawValStr)
                || !PortableSimulatorSnapshot.TryParseDecimal(rawValStr, out var vBig))
                return SnapshotRestoreResult.Fail($"Snapshot is missing or has invalid value for signal '{key}'.");

            BigInteger xBig = BigInteger.Zero;
            if (snapshot.SignalUnknownMasks.TryGetValue(key, out var rawXStr))
            {
                if (!PortableSimulatorSnapshot.TryParseDecimal(rawXStr, out xBig))
                    return SnapshotRestoreResult.Fail($"Snapshot has invalid unknown mask for signal '{key}'.");
            }

            BigInteger zBig = BigInteger.Zero;
            if (snapshot.SignalHighZMasks.TryGetValue(key, out var rawZStr))
            {
                if (!PortableSimulatorSnapshot.TryParseDecimal(rawZStr, out zBig))
                    return SnapshotRestoreResult.Fail($"Snapshot has invalid high-Z mask for signal '{key}'.");
            }

            var fw = new FourStateBigWord(vBig, xBig, sig.Width, zBig);
            if (!IsFourState && fw.HasUnknownOrHighZ)
                return SnapshotRestoreResult.Fail(
                    $"Cannot restore 4-state X/Z values on signal '{key}' into 2-state backend '{(compiledKernel is not null ? "Compiled64" : "Interpreted")}'.");
            parsedSignals[sig] = fw;
        }

        var parsedMemories = new Dictionary<LoweredMemory, FourStateBigWord[]>(memKeys.Count);
        foreach (var (mem, key) in memKeys)
        {
            if (!snapshot.Memories.TryGetValue(key, out var rawArr) || rawArr.Length != mem.Depth)
                return SnapshotRestoreResult.Fail($"Snapshot memory '{key}' must contain exactly {mem.Depth} words.");

            snapshot.MemoryUnknownMasks.TryGetValue(key, out var xArr);
            if (xArr is not null && xArr.Length != mem.Depth)
                return SnapshotRestoreResult.Fail($"Snapshot memory unknown mask '{key}' must contain exactly {mem.Depth} words.");

            snapshot.MemoryHighZMasks.TryGetValue(key, out var zArr);
            if (zArr is not null && zArr.Length != mem.Depth)
                return SnapshotRestoreResult.Fail($"Snapshot memory high-Z mask '{key}' must contain exactly {mem.Depth} words.");

            var words = new FourStateBigWord[mem.Depth];
            int w = mem.ElementShape.Width;
            for (int addr = 0; addr < mem.Depth; addr++)
            {
                if (!PortableSimulatorSnapshot.TryParseDecimal(rawArr[addr], out var vBig))
                    return SnapshotRestoreResult.Fail($"Invalid value in memory '{key}' at address {addr}.");
                BigInteger xBig = BigInteger.Zero;
                if (xArr is not null && !PortableSimulatorSnapshot.TryParseDecimal(xArr[addr], out xBig))
                    return SnapshotRestoreResult.Fail($"Invalid unknown mask in memory '{key}' at address {addr}.");
                BigInteger zBig = BigInteger.Zero;
                if (zArr is not null && !PortableSimulatorSnapshot.TryParseDecimal(zArr[addr], out zBig))
                    return SnapshotRestoreResult.Fail($"Invalid high-Z mask in memory '{key}' at address {addr}.");

                var fw = new FourStateBigWord(vBig, xBig, w, zBig);
                if (!IsFourState && fw.HasUnknownOrHighZ)
                    return SnapshotRestoreResult.Fail(
                        $"Cannot restore 4-state X/Z memory word at '{key}[{addr}]' into 2-state backend.");
                words[addr] = fw;
            }
            parsedMemories[mem] = words;
        }

        // All validations succeeded: commit restored state atomically.
        TimePs = snapshot.TimePs;
        foreach (var (sig, fw) in parsedSignals)
        {
            if (fourStateBigKernel is not null)
                state4Big![fourStateBigKernel.SignalSlots[sig]] = fw;
            else if (fourStateKernel is not null)
                state4![fourStateKernel.SignalSlots[sig]] = new FourStateWord((ulong)fw.Value, (ulong)fw.UnknownMask, sig.Width, (ulong)fw.HighZMask);
            else if (compiledKernel is not null)
                stateU64![compiledKernel.SignalSlots[sig]] = (ulong)fw.Value;
            else
                state[sig] = fw.Value;
        }

        foreach (var (mem, words) in parsedMemories)
        {
            if (fourStateBigKernel is not null)
            {
                int mIdx = fourStateBigKernel.MemorySlots[mem];
                for (int addr = 0; addr < words.Length; addr++) mem4Big![mIdx][addr] = words[addr];
            }
            else if (fourStateKernel is not null)
            {
                int mIdx = fourStateKernel.MemorySlots[mem];
                int w = mem.ElementShape.Width;
                for (int addr = 0; addr < words.Length; addr++)
                    mem4![mIdx][addr] = new FourStateWord((ulong)words[addr].Value, (ulong)words[addr].UnknownMask, w, (ulong)words[addr].HighZMask);
            }
            else if (compiledKernel is not null)
            {
                int mIdx = compiledKernel.MemorySlots[mem];
                for (int addr = 0; addr < words.Length; addr++) memU64![mIdx][addr] = (ulong)words[addr].Value;
            }
            else
            {
                var img = memoryImages[mem];
                for (int addr = 0; addr < words.Length; addr++) img[addr] = words[addr].Value;
            }
        }

        foreach (var sched in clocks.Values)
        {
            sched.CurrentLevel = !Get(sched.Domain.Clk).IsZero;
            if (sched.NextEdgePs <= TimePs)
            {
                long steps = ((TimePs - sched.NextEdgePs) / sched.HalfPeriodPs) + 1;
                sched.NextEdgePs += steps * sched.HalfPeriodPs;
            }
            else if (sched.NextEdgePs - sched.HalfPeriodPs > TimePs)
            {
                long steps = (sched.NextEdgePs - TimePs - 1) / sched.HalfPeriodPs;
                sched.NextEdgePs -= steps * sched.HalfPeriodPs;
            }
        }

        SettleCombinational(checkAssertions: false);
        coverageTracker?.SampleSignals(Get);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
        return SnapshotRestoreResult.Ok();
    }

    public void SetReset(string domain, bool active)
    {
        if (!design.Domains.TryGetValue(domain, out var dom))
            throw new ArgumentException($"Unknown clock domain '{domain}'.", nameof(domain));
        if (dom.Rst is null)
            throw new InvalidOperationException($"Clock domain '{domain}' is reset-less.");

        var prev = Get(dom.Rst);
        BigInteger next = active ? 1 : 0;
        if (fourStateBigKernel is not null)
        {
            state4Big![fourStateBigKernel.SignalSlots[dom.Rst]] = FourStateBigWord.Known(active ? BigInteger.One : BigInteger.Zero, 1);
            if (dom.AsyncReset && active && fourStateBigKernel.Domains.TryGetValue(domain, out var plan))
            {
                for (int i = 0; i < plan.Registers.Length; i++)
                    if (!plan.ResetLess[i])
                        state4Big[plan.RegisterSlots[i]] = plan.ResetValues[i];
            }
        }
        else if (fourStateKernel is not null)
        {
            state4![fourStateKernel.SignalSlots[dom.Rst]] = FourStateWord.Known(active ? 1UL : 0UL, 1);
            if (dom.AsyncReset && active && fourStateKernel.Domains.TryGetValue(domain, out var plan))
            {
                for (int i = 0; i < plan.Registers.Length; i++)
                    if (!plan.ResetLess[i])
                        state4[plan.RegisterSlots[i]] = plan.ResetValues[i];
            }
        }
        else if (compiledKernel is not null)
        {
            stateU64![compiledKernel.SignalSlots[dom.Rst]] = active ? 1UL : 0UL;
            if (dom.AsyncReset && active && compiledKernel.Domains.TryGetValue(domain, out var plan))
            {
                for (int i = 0; i < plan.Registers.Length; i++)
                    if (!plan.ResetLess[i])
                        stateU64[plan.RegisterSlots[i]] = plan.ResetBits[i];
            }
        }
        else
        {
            state[dom.Rst] = next;
            if (dom.AsyncReset && active && design.AllSyncDrivers.TryGetValue(domain, out var regs))
            {
                foreach (var reg in regs.Keys)
                    if (!reg.ResetLess)
                        state[reg] = reg.InitBits;
            }
        }

        if (prev != next || dom.AsyncReset)
        {
            SettleCombinational(checkAssertions: false);
            coverageTracker?.SampleSignals(Get);
            if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
        }
    }

    /// <summary>Run until all registered testbenches complete (or <paramref name="maxTimePs"/> is exceeded).</summary>
    public void Run(long maxTimePs = 100_000_000_000)
    {
        if (testbenches.Count == 0)
            throw new InvalidOperationException("Register at least one testbench before calling Run().");

        var ctx = new SimContext(this);
        var activeTasks = testbenches.Select(tb => tb(ctx)).ToList();

        CheckTasksFaulted(activeTasks);

        while (activeTasks.Any(t => !t.IsCompleted))
        {
            long nextTime = FindNextEventTime();
            if (nextTime == long.MaxValue)
                throw new InvalidOperationException(
                    "Simulation deadlocked: testbenches are waiting, but no clocks or timers are scheduled.");
            if (nextTime > maxTimePs)
                throw new TimeoutException(
                    $"Simulation exceeded maxTimePs ({maxTimePs} ps) with unfinished testbenches.");

            AdvanceTo(nextTime);
            CheckTasksFaulted(activeTasks);
        }
    }

    /// <summary>Run the simulation for a fixed duration in picoseconds (useful with no testbenches).</summary>
    public void RunUntil(long endTimePs)
    {
        while (true)
        {
            long nextTime = FindNextEventTime();
            if (nextTime == long.MaxValue || nextTime > endTimePs)
            {
                TimePs = endTimePs;
                break;
            }
            AdvanceTo(nextTime);
        }
    }

    /// <summary>Export captured multi-clock waveform trace in standard VCD format.</summary>
    public string ExportVcd()
    {
        if (!recordVcd)
            throw new InvalidOperationException("Call EnableVcd() before running the simulation to capture waveforms.");

        var sb = new StringBuilder();
        sb.AppendLine("$version SharpHDL AsyncRtlSimulator $end");
        sb.AppendLine("$timescale 1ps $end");

        var emittedIds = new HashSet<RtlSignal>();
        EmitVcdScopes(design.Top, emittedIds, sb, indent: "");
        sb.AppendLine("$enddefinitions $end");
        sb.Append(vcdBody);
        return sb.ToString();
    }

    public void WriteVcd(string path) => File.WriteAllText(path, ExportVcd());

    internal Task WaitForTick(string domain)
    {
        if (!clocks.ContainsKey(domain))
            throw new InvalidOperationException($"No clock is attached to domain '{domain}'. Call AddClock(\"{domain}\", ...) first.");
        var tcs = new TaskCompletionSource();
        if (!tickWaiters.TryGetValue(domain, out var list))
        {
            list = new List<TaskCompletionSource>();
            tickWaiters[domain] = list;
        }
        list.Add(tcs);
        return tcs.Task;
    }

    internal Task WaitForDelayPs(long picoseconds)
    {
        if (picoseconds < 0) throw new ArgumentOutOfRangeException(nameof(picoseconds));
        if (picoseconds == 0) return Task.CompletedTask;
        var tcs = new TaskCompletionSource();
        delayWaiters.Add((TimePs + picoseconds, tcs));
        return tcs.Task;
    }

    private long FindNextEventTime()
    {
        long next = long.MaxValue;
        foreach (var clk in clocks.Values)
            if (clk.NextEdgePs < next) next = clk.NextEdgePs;
        foreach (var (wake, _) in delayWaiters)
            if (wake < next) next = wake;
        return next;
    }

    private void AdvanceTo(long nextTime)
    {
        TimePs = nextTime;

        // Snapshot derived (non-scheduled) clock domain levels prior to toggling scheduled clocks.
        List<(ClockDomain Domain, bool PrevLevel)>? derivedBefore = null;
        if (design.Domains.Count > clocks.Count)
        {
            derivedBefore = new List<(ClockDomain, bool)>(design.Domains.Count - clocks.Count);
            foreach (var (dName, dom) in design.Domains)
            {
                if (!clocks.ContainsKey(dName))
                    derivedBefore.Add((dom, !Get(dom.Clk).IsZero));
            }
        }

        // 1. Toggle every clock due at this timestamp and detect active edges.
        var activeDomains = new List<ClockDomain>();
        foreach (var sched in clocks.Values)
        {
            if (sched.NextEdgePs != nextTime) continue;
            bool nextLevel = !sched.CurrentLevel;
            sched.CurrentLevel = nextLevel;
            sched.NextEdgePs = nextTime + sched.HalfPeriodPs;
            if (fourStateBigKernel is not null)
                state4Big![fourStateBigKernel.SignalSlots[sched.Domain.Clk]] = FourStateBigWord.Known(nextLevel ? BigInteger.One : BigInteger.Zero, 1);
            else if (fourStateKernel is not null)
                state4![fourStateKernel.SignalSlots[sched.Domain.Clk]] = FourStateWord.Known(nextLevel ? 1UL : 0UL, 1);
            else if (compiledKernel is not null)
                stateU64![compiledKernel.SignalSlots[sched.Domain.Clk]] = nextLevel ? 1UL : 0UL;
            else
                state[sched.Domain.Clk] = nextLevel ? 1 : 0;

            bool isActiveEdge = (sched.Domain.ClkEdge == ClockEdge.Pos && nextLevel)
                             || (sched.Domain.ClkEdge == ClockEdge.Neg && !nextLevel);
            if (isActiveEdge) activeDomains.Add(sched.Domain);
        }

        // Propagate clock transitions into combinationally driven local/derived domains (e.g. ResetSynchronizer).
        if (derivedBefore is not null)
        {
            SettleCombinational(checkAssertions: false);
            foreach (var (dom, prevLevel) in derivedBefore)
            {
                bool curLevel = !Get(dom.Clk).IsZero;
                if (curLevel == prevLevel) continue;
                bool isActiveEdge = (dom.ClkEdge == ClockEdge.Pos && curLevel)
                                 || (dom.ClkEdge == ClockEdge.Neg && !curLevel);
                if (isActiveEdge) activeDomains.Add(dom);
            }
        }

        // 2. Atomic multi-domain edge evaluation: sample pre-edge values across ALL simultaneously firing domains.
        if (activeDomains.Count > 0)
        {
            SettleCombinational(checkAssertions: true);

            var activeDomainNames = activeDomains.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

            // Check synchronous formal assertions and track formal cover hits on active domains (when not in reset).
            if (design.AllFormalChecks.Count > 0)
            {
                int fIdx = 0;
                foreach (var check in design.AllFormalChecks)
                {
                    int curIdx = fIdx++;
                    if (!activeDomainNames.Contains(check.Domain)) continue;
                    var dom = design.Domains[check.Domain];
                    bool inReset = dom.Rst is not null && Get(dom.Rst) != 0;
                    if (inReset) continue;

                    if (check.Kind == FormalKind.Assert && CheckAssertions)
                    {
                        if (EvaluateValue(check.Condition).IsZero)
                            throw new RtlAssertionException(check.Domain, TimePs, check.Message);
                    }
                    else if (check.Kind == FormalKind.Cover && coverageTracker is not null)
                    {
                        if (!EvaluateValue(check.Condition).IsZero)
                        {
                            string key = string.IsNullOrWhiteSpace(check.Message) ? $"cover_{curIdx}" : check.Message;
                            coverageTracker.RecordCoverHit(key);
                        }
                    }
                }
            }

            if (fourStateKernel is not null)
            {
                var s4 = state4!;
                var m4 = mem4!;
                var slots = fourStateKernel.SignalSlots;

                foreach (var dom in activeDomains)
                {
                    if (!fourStateKernel.Domains.ContainsKey(dom.Name)) continue;
                    bool inReset = dom.Rst is not null && s4[slots[dom.Rst]].Value != 0;
                    fourStateKernel.EvaluateDomainNext(dom.Name, s4, pending4![dom.Name], inReset);
                }

                if (design.AllMemories.Count > 0)
                {
                    var pendingWrites = new List<(int MemIdx, int Addr, FourStateWord Data)>();
                    var pendingReads = new List<(int MemIdx, int DataSlot, FourStateWord Addr, bool En, bool Transparent, int Width)>();
                    for (int mi = 0; mi < design.AllMemories.Count; mi++)
                    {
                        var mem = design.AllMemories[mi];
                        int w = mem.ElementShape.Width;
                        foreach (var wp in mem.WritePorts)
                        {
                            if (!activeDomainNames.Contains(wp.Domain)) continue;
                            var enW = s4[slots[wp.En]];
                            if (enW.Value != 0 && !enW.HasUnknownOrHighZ)
                            {
                                var addrW = s4[slots[wp.Addr]];
                                if (!addrW.HasUnknownOrHighZ && (int)addrW.Value >= 0 && (int)addrW.Value < mem.Depth)
                                    pendingWrites.Add((mi, (int)addrW.Value, new FourStateWord(s4[slots[wp.Data]].Value, s4[slots[wp.Data]].UnknownMask, w, s4[slots[wp.Data]].HighZMask)));
                            }
                        }
                        foreach (var rp in mem.ReadPorts)
                        {
                            if (!activeDomainNames.Contains(rp.Domain)) continue;
                            var enW = s4[slots[rp.En]];
                            pendingReads.Add((mi, slots[rp.Data], s4[slots[rp.Addr]], enW.Value != 0 && !enW.HasUnknownOrHighZ, rp.Transparent, w));
                        }
                    }

                    var nonTransp = new List<(int DataSlot, FourStateWord Val)>();
                    foreach (var (mi, dataSlot, addrW, en, transp, w) in pendingReads)
                    {
                        if (!en || transp) continue;
                        var img = m4[mi];
                        var v = addrW.HasUnknownOrHighZ ? FourStateWord.AllUnknown(w)
                              : ((int)addrW.Value >= 0 && (int)addrW.Value < img.Length ? img[(int)addrW.Value] : FourStateWord.Known(0UL, w));
                        nonTransp.Add((dataSlot, v));
                    }
                    foreach (var (mi, addr, data) in pendingWrites)
                        m4[mi][addr] = data;
                    foreach (var (dataSlot, val) in nonTransp)
                        s4[dataSlot] = val;
                    foreach (var (mi, dataSlot, addrW, en, transp, w) in pendingReads)
                    {
                        if (!en || !transp) continue;
                        var img = m4[mi];
                        s4[dataSlot] = addrW.HasUnknownOrHighZ ? FourStateWord.AllUnknown(w)
                                     : ((int)addrW.Value >= 0 && (int)addrW.Value < img.Length ? img[(int)addrW.Value] : FourStateWord.Known(0UL, w));
                    }
                }

                foreach (var dom in activeDomains)
                {
                    if (!fourStateKernel.Domains.TryGetValue(dom.Name, out var plan)) continue;
                    var pending = pending4![dom.Name];
                    for (int i = 0; i < plan.Registers.Length; i++)
                        s4[plan.RegisterSlots[i]] = pending[i];
                }
            }
            else if (fourStateBigKernel is not null)
            {
                var s4b = state4Big!;
                var m4b = mem4Big!;
                var slots = fourStateBigKernel.SignalSlots;

                foreach (var dom in activeDomains)
                {
                    if (!fourStateBigKernel.Domains.ContainsKey(dom.Name)) continue;
                    bool inReset = dom.Rst is not null && !s4b[slots[dom.Rst]].Value.IsZero;
                    fourStateBigKernel.EvaluateDomainNext(dom.Name, s4b, pending4Big![dom.Name], inReset);
                }

                if (design.AllMemories.Count > 0)
                {
                    var pendingWrites = new List<(int MemIdx, int Addr, FourStateBigWord Data)>();
                    var pendingReads = new List<(int MemIdx, int DataSlot, FourStateBigWord Addr, bool En, bool Transparent, int Width)>();
                    for (int mi = 0; mi < design.AllMemories.Count; mi++)
                    {
                        var mem = design.AllMemories[mi];
                        int w = mem.ElementShape.Width;
                        foreach (var wp in mem.WritePorts)
                        {
                            if (!activeDomainNames.Contains(wp.Domain)) continue;
                            var enW = s4b[slots[wp.En]];
                            if (!enW.Value.IsZero && !enW.HasUnknownOrHighZ)
                            {
                                var addrW = s4b[slots[wp.Addr]];
                                if (!addrW.HasUnknownOrHighZ && addrW.Value >= 0 && addrW.Value < mem.Depth)
                                    pendingWrites.Add((mi, (int)addrW.Value, new FourStateBigWord(s4b[slots[wp.Data]].Value, s4b[slots[wp.Data]].UnknownMask, w, s4b[slots[wp.Data]].HighZMask)));
                            }
                        }
                        foreach (var rp in mem.ReadPorts)
                        {
                            if (!activeDomainNames.Contains(rp.Domain)) continue;
                            var enW = s4b[slots[rp.En]];
                            pendingReads.Add((mi, slots[rp.Data], s4b[slots[rp.Addr]], !enW.Value.IsZero && !enW.HasUnknownOrHighZ, rp.Transparent, w));
                        }
                    }

                    var nonTransp = new List<(int DataSlot, FourStateBigWord Val)>();
                    foreach (var (mi, dataSlot, addrW, en, transp, w) in pendingReads)
                    {
                        if (!en || transp) continue;
                        var img = m4b[mi];
                        var v = addrW.HasUnknownOrHighZ ? FourStateBigWord.AllUnknown(w)
                              : (addrW.Value >= 0 && addrW.Value < img.Length ? img[(int)addrW.Value] : FourStateBigWord.Known(BigInteger.Zero, w));
                        nonTransp.Add((dataSlot, v));
                    }
                    foreach (var (mi, addr, data) in pendingWrites)
                        m4b[mi][addr] = data;
                    foreach (var (dataSlot, val) in nonTransp)
                        s4b[dataSlot] = val;
                    foreach (var (mi, dataSlot, addrW, en, transp, w) in pendingReads)
                    {
                        if (!en || !transp) continue;
                        var img = m4b[mi];
                        s4b[dataSlot] = addrW.HasUnknownOrHighZ ? FourStateBigWord.AllUnknown(w)
                                      : (addrW.Value >= 0 && addrW.Value < img.Length ? img[(int)addrW.Value] : FourStateBigWord.Known(BigInteger.Zero, w));
                    }
                }

                foreach (var dom in activeDomains)
                {
                    if (!fourStateBigKernel.Domains.TryGetValue(dom.Name, out var plan)) continue;
                    var pending = pending4Big![dom.Name];
                    for (int i = 0; i < plan.Registers.Length; i++)
                        s4b[plan.RegisterSlots[i]] = pending[i];
                }
            }
            else if (compiledKernel is not null)
            {
                var s64 = stateU64!;
                var m64 = memU64!;
                var slots = compiledKernel.SignalSlots;

                // Evaluate all next-state register cones from pre-edge state via fused JIT delegates.
                foreach (var dom in activeDomains)
                {
                    if (!compiledKernel.Domains.TryGetValue(dom.Name, out var plan)) continue;
                    var pending = pendingU64![dom.Name];
                    bool inReset = dom.Rst is not null && s64[slots[dom.Rst]] != 0;
                    plan.EvaluateNextState(s64, pending);
                    if (inReset)
                    {
                        for (int i = 0; i < plan.Registers.Length; i++)
                            if (!plan.ResetLess[i])
                                pending[i] = plan.ResetBits[i];
                    }
                }

                // Sample and commit memories in compiled ulong[][] images.
                if (design.AllMemories.Count > 0)
                {
                    var pendingWrites = new List<(int MemIdx, int Addr, ulong Data)>();
                    var pendingReads = new List<(int MemIdx, int DataSlot, int Addr, bool En, bool Transparent)>();
                    for (int mi = 0; mi < design.AllMemories.Count; mi++)
                    {
                        var mem = design.AllMemories[mi];
                        ulong mask = mem.ElementShape.Width >= 64 ? ulong.MaxValue : (1UL << mem.ElementShape.Width) - 1UL;
                        foreach (var wp in mem.WritePorts)
                        {
                            if (!activeDomainNames.Contains(wp.Domain)) continue;
                            if (s64[slots[wp.En]] != 0)
                            {
                                int addr = (int)s64[slots[wp.Addr]];
                                if (addr >= 0 && addr < mem.Depth)
                                    pendingWrites.Add((mi, addr, s64[slots[wp.Data]] & mask));
                            }
                        }
                        foreach (var rp in mem.ReadPorts)
                        {
                            if (!activeDomainNames.Contains(rp.Domain)) continue;
                            pendingReads.Add((mi, slots[rp.Data], (int)s64[slots[rp.Addr]], s64[slots[rp.En]] != 0, rp.Transparent));
                        }
                    }

                    var nonTransp = new List<(int DataSlot, ulong Val)>();
                    foreach (var (mi, dataSlot, addr, en, transp) in pendingReads)
                    {
                        if (!en || transp) continue;
                        var img = m64[mi];
                        nonTransp.Add((dataSlot, (addr >= 0 && addr < img.Length) ? img[addr] : 0UL));
                    }
                    foreach (var (mi, addr, data) in pendingWrites)
                        m64[mi][addr] = data;
                    foreach (var (dataSlot, val) in nonTransp)
                        s64[dataSlot] = val;
                    foreach (var (mi, dataSlot, addr, en, transp) in pendingReads)
                    {
                        if (!en || !transp) continue;
                        var img = m64[mi];
                        s64[dataSlot] = (addr >= 0 && addr < img.Length) ? img[addr] : 0UL;
                    }
                }

                // Commit all registers atomically.
                foreach (var dom in activeDomains)
                {
                    if (!compiledKernel.Domains.TryGetValue(dom.Name, out var plan)) continue;
                    var pending = pendingU64![dom.Name];
                    for (int i = 0; i < plan.Registers.Length; i++)
                        s64[plan.RegisterSlots[i]] = pending[i];
                }
            }
            else
            {
                // Sample next-state values for every register in firing domains.
                var pendingRegs = new Dictionary<RtlSignal, BigInteger>();
                foreach (var dom in activeDomains)
                {
                    if (!design.AllSyncDrivers.TryGetValue(dom.Name, out var regs)) continue;
                    bool inReset = dom.Rst is not null && state[dom.Rst] != 0;
                    foreach (var (reg, nextExpr) in regs)
                    {
                        if (inReset && !reg.ResetLess)
                            pendingRegs[reg] = reg.InitBits;
                        else
                            pendingRegs[reg] = reg.Shape.NormalizeBits(EvaluateValue(nextExpr));
                    }
                }

                // Sample memory writes & synchronous reads before committing.
                var pendingMemWrites = new List<(LoweredMemory Mem, int Addr, BigInteger Data)>();
                var pendingMemReads = new List<(LoweredMemory Mem, LoweredMemoryReadPort Port, int Addr, bool En)>();

                foreach (var mem in design.AllMemories)
                {
                    foreach (var wp in mem.WritePorts)
                    {
                        if (!activeDomainNames.Contains(wp.Domain)) continue;
                        if (state[wp.En] != 0)
                        {
                            int addr = (int)state[wp.Addr];
                            if (addr >= 0 && addr < mem.Depth)
                                pendingMemWrites.Add((mem, addr, mem.ElementShape.NormalizeBits(state[wp.Data])));
                        }
                    }
                    foreach (var rp in mem.ReadPorts)
                    {
                        if (!activeDomainNames.Contains(rp.Domain)) continue;
                        pendingMemReads.Add((mem, rp, (int)state[rp.Addr], state[rp.En] != 0));
                    }
                }

                // Capture non-transparent read values before memory writes commit.
                var sampledNonTransparentReads = new Dictionary<RtlSignal, BigInteger>();
                foreach (var (mem, rp, addr, en) in pendingMemReads)
                {
                    if (!en || rp.Transparent) continue;
                    var img = memoryImages[mem];
                    sampledNonTransparentReads[rp.Data] = (addr >= 0 && addr < img.Length) ? img[addr] : BigInteger.Zero;
                }

                // Commit memory writes.
                foreach (var (mem, addr, data) in pendingMemWrites)
                    memoryImages[mem][addr] = data;

                // Commit non-transparent and transparent synchronous reads.
                foreach (var (sig, val) in sampledNonTransparentReads)
                    state[sig] = val;
                foreach (var (mem, rp, addr, en) in pendingMemReads)
                {
                    if (!en || !rp.Transparent) continue;
                    var img = memoryImages[mem];
                    state[rp.Data] = (addr >= 0 && addr < img.Length) ? img[addr] : BigInteger.Zero;
                }

                // Commit registers atomically.
                foreach (var (reg, val) in pendingRegs)
                    state[reg] = val;
            }

            SettleCombinational(checkAssertions: true);
            coverageTracker?.SampleSignals(Get);
        }

        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);

        // 3. Resume testbenches waiting on delays or active clock ticks.
        var toResume = new List<TaskCompletionSource>();

        for (int i = delayWaiters.Count - 1; i >= 0; i--)
        {
            if (delayWaiters[i].WakeTimePs <= TimePs)
            {
                toResume.Add(delayWaiters[i].Tcs);
                delayWaiters.RemoveAt(i);
            }
        }

        foreach (var dom in activeDomains)
        {
            if (tickWaiters.TryGetValue(dom.Name, out var waiters) && waiters.Count > 0)
            {
                toResume.AddRange(waiters);
                waiters.Clear();
            }
        }

        foreach (var tcs in toResume)
            tcs.TrySetResult();
    }

    private void BuildCombinationalSchedule()
    {
        var combMemReads = design.AllMemories
            .SelectMany(m => m.ReadPorts.Where(rp => rp.Domain == "comb").Select(rp => (Mem: m, Port: rp)))
            .ToDictionary(x => x.Port.Data);

        var visited = new HashSet<RtlSignal>();

        void CollectDeps(Value v, HashSet<RtlSignal> deps, HashSet<Value> visitedValues)
        {
            if (!visitedValues.Add(v)) return;
            switch (v)
            {
                case RtlSignal s: deps.Add(s); break;
                case SliceValue sl: CollectDeps(sl.Source, deps, visitedValues); break;
                case CastValue c: CollectDeps(c.Source, deps, visitedValues); break;
                case ResizeValue r: CollectDeps(r.Source, deps, visitedValues); break;
                case ConcatValue cat: foreach (var p in cat.Parts) CollectDeps(p, deps, visitedValues); break;
                case ReplicateValue rep: CollectDeps(rep.Source, deps, visitedValues); break;
                case UnaryValue u: CollectDeps(u.Operand, deps, visitedValues); break;
                case BinaryValue b: CollectDeps(b.Left, deps, visitedValues); CollectDeps(b.Right, deps, visitedValues); break;
                case MuxValue m: CollectDeps(m.Condition, deps, visitedValues); CollectDeps(m.WhenTrue, deps, visitedValues); CollectDeps(m.WhenFalse, deps, visitedValues); break;
            }
        }

        void Visit(RtlSignal sig)
        {
            if (!visited.Add(sig)) return;
            if (design.AllCombDrivers.TryGetValue(sig, out var expr))
            {
                var deps = new HashSet<RtlSignal>();
                CollectDeps(expr, deps, new HashSet<Value>(ReferenceEqualityComparer.Instance));
                foreach (var d in deps) Visit(d);
                topoCombSteps.Add(sig);
            }
            else if (combMemReads.TryGetValue(sig, out var entry))
            {
                Visit(entry.Port.Addr);
                topoCombSteps.Add(entry);
            }
        }

        foreach (var sig in design.AllCombDrivers.Keys) Visit(sig);
        foreach (var sig in combMemReads.Keys) Visit(sig);
    }

    private void SettleCombinational(bool checkAssertions)
    {
        void RunCombPass()
        {
            if (fourStateBigKernel is not null)
            {
                fourStateBigKernel.SettleComb(state4Big!, mem4Big!);
            }
            else if (fourStateKernel is not null)
            {
                fourStateKernel.SettleComb(state4!, mem4!);
            }
            else if (compiledKernel is not null)
            {
                compiledKernel.SettleComb(stateU64!, memU64!);
            }
            else
            {
                foreach (var step in topoCombSteps)
                {
                    if (step is RtlSignal sig)
                    {
                        var expr = design.AllCombDrivers[sig];
                        state[sig] = sig.Shape.NormalizeBits(EvaluateValue(expr));
                    }
                    else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
                    {
                        var img = memoryImages[memRead.Item1];
                        int addr = (int)state[memRead.Item2.Addr];
                        state[memRead.Item2.Data] = (addr >= 0 && addr < img.Length) ? img[addr] : BigInteger.Zero;
                    }
                }
            }
        }

        RunCombPass();

        // Enforce asynchronous reset domains immediately (without waiting for a clock edge).
        bool asyncResetChanged = false;
        foreach (var (domName, dom) in design.Domains)
        {
            if (!dom.AsyncReset || dom.Rst is null) continue;
            if (Get(dom.Rst).IsZero) continue;
            if (fourStateBigKernel is not null)
            {
                if (fourStateBigKernel.Domains.TryGetValue(domName, out var plan))
                {
                    var s4 = state4Big!;
                    for (int i = 0; i < plan.Registers.Length; i++)
                    {
                        if (!plan.ResetLess[i] && s4[plan.RegisterSlots[i]] != plan.ResetValues[i])
                        {
                            s4[plan.RegisterSlots[i]] = plan.ResetValues[i];
                            asyncResetChanged = true;
                        }
                    }
                }
            }
            else if (fourStateKernel is not null)
            {
                if (fourStateKernel.Domains.TryGetValue(domName, out var plan))
                {
                    var s4 = state4!;
                    for (int i = 0; i < plan.Registers.Length; i++)
                    {
                        if (!plan.ResetLess[i] && s4[plan.RegisterSlots[i]] != plan.ResetValues[i])
                        {
                            s4[plan.RegisterSlots[i]] = plan.ResetValues[i];
                            asyncResetChanged = true;
                        }
                    }
                }
            }
            else if (compiledKernel is not null)
            {
                if (compiledKernel.Domains.TryGetValue(domName, out var plan))
                {
                    var s64 = stateU64!;
                    for (int i = 0; i < plan.Registers.Length; i++)
                    {
                        if (!plan.ResetLess[i] && s64[plan.RegisterSlots[i]] != plan.ResetBits[i])
                        {
                            s64[plan.RegisterSlots[i]] = plan.ResetBits[i];
                            asyncResetChanged = true;
                        }
                    }
                }
            }
            else if (design.AllSyncDrivers.TryGetValue(domName, out var regs))
            {
                foreach (var reg in regs.Keys)
                {
                    if (!reg.ResetLess && state[reg] != reg.InitBits)
                    {
                        state[reg] = reg.InitBits;
                        asyncResetChanged = true;
                    }
                }
            }
        }

        if (asyncResetChanged)
            RunCombPass();

        if (checkAssertions && CheckAssertions && design.AllFormalChecks.Count > 0)
        {
            foreach (var check in design.AllFormalChecks)
            {
                if (check.Kind == FormalKind.Assert && check.Domain == "comb")
                {
                    if (EvaluateValue(check.Condition).IsZero)
                        throw new RtlAssertionException("comb", TimePs, check.Message);
                }
            }
        }
    }

    private BigInteger EvaluateValue(Value value)
    {
        switch (value)
        {
            case Const c:
                return c.RawBits;

            case RtlSignal s:
                return Get(s);

            case CastValue cast:
                return cast.Shape.NormalizeBits(EvaluateValue(cast.Source));

            case ResizeValue resize:
            {
                var srcBits = EvaluateValue(resize.Source);
                var interpreted = resize.Source.Shape.Interpret(srcBits);
                return resize.Shape.NormalizeBits(interpreted);
            }

            case SliceValue sl:
            {
                var src = EvaluateValue(sl.Source);
                return (src >> sl.Start) & sl.Shape.Mask;
            }

            case ConcatValue cat:
            {
                BigInteger acc = BigInteger.Zero;
                int offset = 0;
                foreach (var part in cat.Parts)
                {
                    var bits = EvaluateValue(part) & part.Shape.Mask;
                    acc |= bits << offset;
                    offset += part.Width;
                }
                return acc;
            }

            case ReplicateValue rep:
            {
                var bits = EvaluateValue(rep.Source) & rep.Source.Shape.Mask;
                BigInteger acc = BigInteger.Zero;
                int w = rep.Source.Width;
                for (int i = 0; i < rep.Count; i++)
                    acc |= bits << (i * w);
                return acc;
            }

            case UnaryValue u:
            {
                var opBits = EvaluateValue(u.Operand) & u.Operand.Shape.Mask;
                return u.Op switch
                {
                    UnaryOp.Not => (~opBits) & u.Shape.Mask,
                    UnaryOp.Negate => u.Shape.NormalizeBits(-u.Operand.Shape.Interpret(opBits)),
                    UnaryOp.Bool => opBits.IsZero ? BigInteger.Zero : BigInteger.One,
                    UnaryOp.All => opBits == u.Operand.Shape.Mask ? BigInteger.One : BigInteger.Zero,
                    UnaryOp.Any => opBits.IsZero ? BigInteger.Zero : BigInteger.One,
                    UnaryOp.XorReduce => PopCountOdd(opBits) ? BigInteger.One : BigInteger.Zero,
                    _ => throw new NotSupportedException($"Unsupported unary op {u.Op}")
                };
            }

            case BinaryValue b:
            {
                var lRaw = EvaluateValue(b.Left) & b.Left.Shape.Mask;
                var rRaw = EvaluateValue(b.Right) & b.Right.Shape.Mask;
                var lVal = b.Left.Shape.Interpret(lRaw);
                var rVal = b.Right.Shape.Interpret(rRaw);
                BigInteger res = b.Op switch
                {
                    BinaryOp.Add => lVal + rVal,
                    BinaryOp.Sub => lVal - rVal,
                    BinaryOp.Mul => lVal * rVal,
                    BinaryOp.And => lRaw & rRaw,
                    BinaryOp.Or => lRaw | rRaw,
                    BinaryOp.Xor => lRaw ^ rRaw,
                    BinaryOp.Shl => rRaw > 4096 ? BigInteger.Zero : lVal << (int)rRaw,
                    BinaryOp.Shr => b.Left.Signed
                        ? (rRaw >= b.Left.Width ? (lVal < 0 ? -1 : 0) : lVal >> (int)rRaw)
                        : (rRaw >= b.Left.Width ? BigInteger.Zero : lRaw >> (int)rRaw),
                    BinaryOp.Eq => lVal == rVal ? 1 : 0,
                    BinaryOp.Ne => lVal != rVal ? 1 : 0,
                    BinaryOp.Lt => lVal < rVal ? 1 : 0,
                    BinaryOp.Le => lVal <= rVal ? 1 : 0,
                    BinaryOp.Gt => lVal > rVal ? 1 : 0,
                    BinaryOp.Ge => lVal >= rVal ? 1 : 0,
                    _ => throw new NotSupportedException($"Unsupported binary op {b.Op}")
                };
                return b.Shape.NormalizeBits(res);
            }

            case MuxValue m:
            {
                var cond = EvaluateValue(m.Condition);
                var chosen = !cond.IsZero ? EvaluateValue(m.WhenTrue) : EvaluateValue(m.WhenFalse);
                return m.Shape.NormalizeBits(chosen);
            }

            default:
                throw new NotSupportedException($"Unsupported RTL value {value.GetType().Name}");
        }
    }

    private static bool PopCountOdd(BigInteger value)
    {
        bool odd = false;
        while (value > 0)
        {
            odd = !odd;
            value &= value - 1;
        }
        return odd;
    }

    private void RecordVcdSnapshot(long timestamp, bool forceAll)
    {
        StringBuilder? changes = null;
        foreach (var (sig, id) in vcdIds)
        {
            string encoded;
            if (fourStateKernel is not null || fourStateBigKernel is not null)
            {
                var w = GetFourStateBig(sig);
                encoded = w.FormatBinary();
            }
            else
            {
                var cur = Get(sig);
                encoded = sig.Width == 1 ? (cur.IsZero ? "0" : "1") : ToBinaryString(cur, sig.Width);
            }

            if (!forceAll && vcdLastStrings.TryGetValue(sig, out var prev) && prev == encoded)
                continue;
            vcdLastStrings[sig] = encoded;
            changes ??= new StringBuilder();
            if (sig.Width == 1)
                changes.Append(encoded).AppendLine(id);
            else
                changes.Append('b').Append(encoded).Append(' ').AppendLine(id);
        }

        if (changes is not null)
        {
            if (timestamp != lastVcdTimestamp)
            {
                vcdBody.Append('#').AppendLine(timestamp.ToString(CultureInfo.InvariantCulture));
                lastVcdTimestamp = timestamp;
            }
            vcdBody.Append(changes);
        }
    }

    private void EmitVcdScopes(Fragment frag, HashSet<RtlSignal> emitted, StringBuilder sb, string indent)
    {
        sb.AppendLine($"{indent}$scope module {frag.Name} $end");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dom in frag.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            EmitVcdVar(dom.Clk, emitted, names, sb, indent + "  ");
            if (dom.Rst is not null) EmitVcdVar(dom.Rst, emitted, names, sb, indent + "  ");
        }
        foreach (var sig in frag.Signals)
            EmitVcdVar(sig, emitted, names, sb, indent + "  ");

        foreach (var (_, child) in frag.Subfragments)
            EmitVcdScopes(child, emitted, sb, indent + "  ");

        sb.AppendLine($"{indent}$upscope $end");
    }

    private void EmitVcdVar(RtlSignal sig, HashSet<RtlSignal> emitted, HashSet<string> usedNames, StringBuilder sb, string indent)
    {
        if (!emitted.Add(sig) || !vcdIds.TryGetValue(sig, out var id)) return;
        string name = sig.Name;
        int suffix = 1;
        while (!usedNames.Add(name)) name = $"{sig.Name}_{suffix++}";
        sb.AppendLine($"{indent}$var wire {sig.Width} {id} {name} $end");
    }

    private static string EncodeVcdId(int index)
    {
        var sb = new StringBuilder();
        int n = index;
        do
        {
            sb.Append((char)('!' + (n % 94)));
            n = (n / 94) - 1;
        } while (n >= 0);
        return sb.ToString();
    }

    private static string ToBinaryString(BigInteger value, int width)
    {
        var chars = new char[width];
        for (int i = 0; i < width; i++)
            chars[width - 1 - i] = ((value >> i) & 1) != 0 ? '1' : '0';
        return new string(chars);
    }

    private static void CheckTasksFaulted(List<Task> tasks)
    {
        foreach (var t in tasks)
        {
            if (t.IsFaulted)
                t.GetAwaiter().GetResult(); // Rethrows original exception cleanly.
        }
    }
}
