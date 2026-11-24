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

    private bool recordVcd;
    private readonly Dictionary<RtlSignal, string> vcdIds = new();
    private readonly Dictionary<RtlSignal, BigInteger> vcdLastValues = new();
    private readonly StringBuilder vcdBody = new();
    private long lastVcdTimestamp = -1;

    /// <summary>Current simulation timestamp in picoseconds.</summary>
    public long TimePs { get; private set; }

    /// <summary>True when executing via the compiled 64-bit .NET Expression-tree DAG JIT kernel.</summary>
    public bool IsCompiled => compiledKernel is not null;

    /// <summary>When true, failing hardware <c>Assert</c> checks throw <see cref="RtlAssertionException"/>.</summary>
    public bool CheckAssertions { get; set; } = true;

    public AsyncRtlSimulator(RtlDesign design, bool compiled = false)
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

        if (compiled)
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

    /// <summary>Register an asynchronous testbench coroutine.</summary>
    public void AddTestbench(Func<SimContext, Task> testbench)
    {
        ArgumentNullException.ThrowIfNull(testbench);
        testbenches.Add(testbench);
    }

    public BigInteger Get(RtlSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (compiledKernel is not null && compiledKernel.SignalSlots.TryGetValue(signal, out int slot))
            return stateU64![slot];
        return state.TryGetValue(signal, out var v) ? v : signal.InitBits;
    }

    public BigInteger GetSigned(RtlSignal signal) => signal.Shape.Interpret(Get(signal));

    public BigInteger Eval(Value expr) => EvaluateValue(expr);

    public void Set(RtlSignal signal, BigInteger value)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (drivenSignals.Contains(signal))
            throw new InvalidOperationException($"Cannot externally drive signal '{signal.Name}' because it is driven by hardware.");
        var norm = signal.Shape.NormalizeBits(value);
        if (compiledKernel is not null && compiledKernel.SignalSlots.TryGetValue(signal, out int slot))
            stateU64![slot] = (ulong)norm;
        else
            state[signal] = norm;
        SettleCombinational(checkAssertions: false);
        if (recordVcd) RecordVcdSnapshot(TimePs, forceAll: false);
    }

    public void Set(RtlSignal signal, bool value) => Set(signal, value ? 1 : 0);

    public void SetReset(string domain, bool active)
    {
        if (!design.Domains.TryGetValue(domain, out var dom))
            throw new ArgumentException($"Unknown clock domain '{domain}'.", nameof(domain));
        if (dom.Rst is null)
            throw new InvalidOperationException($"Clock domain '{domain}' is reset-less.");

        var prev = Get(dom.Rst);
        BigInteger next = active ? 1 : 0;
        if (compiledKernel is not null)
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
            if (compiledKernel is not null)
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

            // Check synchronous formal assertions on active domains (when not in reset).
            if (CheckAssertions && design.AllFormalChecks.Count > 0)
            {
                foreach (var check in design.AllFormalChecks)
                {
                    if (check.Kind != FormalKind.Assert || !activeDomainNames.Contains(check.Domain)) continue;
                    var dom = design.Domains[check.Domain];
                    bool inReset = dom.Rst is not null && Get(dom.Rst) != 0;
                    if (!inReset && EvaluateValue(check.Condition).IsZero)
                        throw new RtlAssertionException(check.Domain, TimePs, check.Message);
                }
            }

            if (compiledKernel is not null)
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

        void CollectDeps(Value v, HashSet<RtlSignal> deps)
        {
            switch (v)
            {
                case RtlSignal s: deps.Add(s); break;
                case SliceValue sl: CollectDeps(sl.Source, deps); break;
                case CastValue c: CollectDeps(c.Source, deps); break;
                case ResizeValue r: CollectDeps(r.Source, deps); break;
                case ConcatValue cat: foreach (var p in cat.Parts) CollectDeps(p, deps); break;
                case ReplicateValue rep: CollectDeps(rep.Source, deps); break;
                case UnaryValue u: CollectDeps(u.Operand, deps); break;
                case BinaryValue b: CollectDeps(b.Left, deps); CollectDeps(b.Right, deps); break;
                case MuxValue m: CollectDeps(m.Condition, deps); CollectDeps(m.WhenTrue, deps); CollectDeps(m.WhenFalse, deps); break;
            }
        }

        void Visit(RtlSignal sig)
        {
            if (!visited.Add(sig)) return;
            if (design.AllCombDrivers.TryGetValue(sig, out var expr))
            {
                var deps = new HashSet<RtlSignal>();
                CollectDeps(expr, deps);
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
            if (compiledKernel is not null)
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
            if (compiledKernel is not null)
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
            var cur = Get(sig);
            if (!forceAll && vcdLastValues.TryGetValue(sig, out var prev) && prev == cur)
                continue;
            vcdLastValues[sig] = cur;
            changes ??= new StringBuilder();
            if (sig.Width == 1)
                changes.Append(cur.IsZero ? '0' : '1').AppendLine(id);
            else
                changes.Append('b').Append(ToBinaryString(cur, sig.Width)).Append(' ').AppendLine(id);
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
