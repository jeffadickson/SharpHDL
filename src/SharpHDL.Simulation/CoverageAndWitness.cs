using System.Globalization;
using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>Per-signal bit-level toggle coverage summary.</summary>
public sealed record SignalToggleCoverage(
    string SignalName,
    int Width,
    int Toggled01Count,
    int Toggled10Count,
    double Percent);

/// <summary>Aggregate simulation coverage report covering bit toggles and formal <c>Cover</c> hits.</summary>
public sealed record SimulationCoverageReport(
    int TotalSignalBits,
    int Toggled01Bits,
    int Toggled10Bits,
    double ToggleCoveragePercent,
    IReadOnlyList<SignalToggleCoverage> Signals,
    IReadOnlyDictionary<string, int> CoverHits);

/// <summary>
/// Tracks bit-level <c>0-&gt;1</c> and <c>1-&gt;0</c> toggle coverage on all signals plus formal
/// <c>Cover(...)</c> hit counts during <see cref="AsyncRtlSimulator"/> execution.
/// </summary>
public sealed class SimulationCoverageTracker
{
    private sealed class SigTracker
    {
        public required RtlSignal Signal { get; init; }
        public BigInteger LastValue { get; set; }
        public BigInteger Toggled01 { get; set; }
        public BigInteger Toggled10 { get; set; }
        public bool Initialized { get; set; }
    }

    private readonly List<SigTracker> trackers = new();
    private readonly Dictionary<string, int> coverHits = new(StringComparer.Ordinal);

    internal SimulationCoverageTracker(RtlDesign design)
    {
        foreach (var sig in design.AllSignals)
            trackers.Add(new SigTracker { Signal = sig });
        int idx = 0;
        foreach (var check in design.AllFormalChecks)
        {
            if (check.Kind == FormalKind.Cover)
            {
                string key = string.IsNullOrWhiteSpace(check.Message) ? $"cover_{idx}" : check.Message;
                coverHits.TryAdd(key, 0);
            }
            idx++;
        }
    }

    internal void SampleSignals(Func<RtlSignal, BigInteger> reader)
    {
        foreach (var t in trackers)
        {
            var cur = reader(t.Signal) & t.Signal.Shape.Mask;
            if (!t.Initialized)
            {
                t.LastValue = cur;
                t.Initialized = true;
                continue;
            }
            if (cur != t.LastValue)
            {
                t.Toggled01 |= (~t.LastValue) & cur & t.Signal.Shape.Mask;
                t.Toggled10 |= t.LastValue & (~cur) & t.Signal.Shape.Mask;
                t.LastValue = cur;
            }
        }
    }

    internal void RecordCoverHit(string name)
    {
        coverHits[name] = coverHits.TryGetValue(name, out int c) ? c + 1 : 1;
    }

    public SimulationCoverageReport BuildReport()
    {
        int totalBits = 0, total01 = 0, total10 = 0;
        var details = new List<SignalToggleCoverage>(trackers.Count);
        foreach (var t in trackers)
        {
            int w = t.Signal.Width;
            int c01 = PopCount(t.Toggled01);
            int c10 = PopCount(t.Toggled10);
            totalBits += w;
            total01 += c01;
            total10 += c10;
            double pct = w == 0 ? 100.0 : (100.0 * (c01 + c10)) / (2.0 * w);
            details.Add(new SignalToggleCoverage(t.Signal.Name, w, c01, c10, Math.Round(pct, 2)));
        }
        double overall = totalBits == 0 ? 100.0 : (100.0 * (total01 + total10)) / (2.0 * totalBits);
        return new SimulationCoverageReport(
            totalBits,
            total01,
            total10,
            Math.Round(overall, 2),
            details,
            new Dictionary<string, int>(coverHits, StringComparer.Ordinal));
    }

    private static int PopCount(BigInteger v)
    {
        int count = 0;
        var cur = v;
        while (cur > 0)
        {
            cur &= cur - 1;
            count++;
        }
        return count;
    }
}

/// <summary>One timestamped sample parsed from a VeloFormal VCD witness or counterexample.</summary>
public sealed record WitnessSample(long Timestamp, IReadOnlyDictionary<string, FourStateWord> Values);

/// <summary>Parsed VCD witness trace from VeloFormal (<c>cover</c>, <c>bmc</c>, <c>xcheck</c>, or <c>equiv</c>).</summary>
public sealed record WitnessTrace(
    string? Timescale,
    IReadOnlyDictionary<string, int> SignalWidths,
    IReadOnlyList<WitnessSample> Samples);

/// <summary>
/// Parses VCD witnesses emitted by VeloFormal (<c>cover --vcd-dir</c>, <c>bmc</c>, <c>xcheck --vcd-dir</c>,
/// <c>equiv --vcd</c>) into typed 4-state samples for hybrid JIT replay and coverage seeding.
/// </summary>
public static class VcdWitnessParser
{
    public static WitnessTrace ParseFile(string vcdPath)
    {
        if (string.IsNullOrWhiteSpace(vcdPath) || !File.Exists(vcdPath))
            throw new FileNotFoundException("VCD witness file not found.", vcdPath);
        return Parse(File.ReadAllText(vcdPath));
    }

    public static WitnessTrace Parse(string vcdContent)
    {
        ArgumentNullException.ThrowIfNull(vcdContent);
        var idToNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var signalWidths = new Dictionary<string, int>(StringComparer.Ordinal);
        string? timescale = null;

        var lines = vcdContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        var scopeStack = new Stack<string>();
        bool inDefs = true;

        while (i < lines.Length && inDefs)
        {
            string line = lines[i++].Trim();
            if (line.StartsWith("$timescale", StringComparison.Ordinal))
            {
                string rest = line["$timescale".Length..].Replace("$end", "", StringComparison.Ordinal).Trim();
                if (string.IsNullOrEmpty(rest) && i < lines.Length)
                    rest = lines[i++].Replace("$end", "", StringComparison.Ordinal).Trim();
                timescale = rest;
            }
            else if (line.StartsWith("$scope", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3) scopeStack.Push(parts[2]);
            }
            else if (line.StartsWith("$upscope", StringComparison.Ordinal))
            {
                if (scopeStack.Count > 0) scopeStack.Pop();
            }
            else if (line.StartsWith("$var", StringComparison.Ordinal))
            {
                // $var wire <width> <id> <name> [bitrange] $end
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width))
                {
                    string id = parts[3];
                    string leafName = parts[4];
                    if (!idToNames.TryGetValue(id, out var list))
                    {
                        list = new List<string>();
                        idToNames[id] = list;
                    }
                    list.Add(leafName);
                    signalWidths[leafName] = width;
                }
            }
            else if (line.StartsWith("$enddefinitions", StringComparison.Ordinal))
            {
                inDefs = false;
            }
        }

        var samples = new List<WitnessSample>();
        var current = new Dictionary<string, FourStateWord>(StringComparer.Ordinal);
        long currentTime = -1;

        void Flush()
        {
            if (currentTime >= 0)
                samples.Add(new WitnessSample(currentTime, new Dictionary<string, FourStateWord>(current, StringComparer.Ordinal)));
        }

        while (i < lines.Length)
        {
            string line = lines[i++].Trim();
            if (line.Length == 0 || line.StartsWith("$", StringComparison.Ordinal))
                continue;

            if (line[0] == '#')
            {
                Flush();
                long.TryParse(line.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentTime);
                continue;
            }

            if (line[0] is 'b' or 'B')
            {
                int sp = line.IndexOf(' ');
                if (sp <= 1) continue;
                string bits = line[1..sp];
                string id = line[(sp + 1)..].Trim();
                if (!idToNames.TryGetValue(id, out var names)) continue;
                foreach (var name in names)
                {
                    int w = Math.Min(64, signalWidths.TryGetValue(name, out int sw) ? sw : bits.Length);
                    current[name] = ParseFourStateBits(bits, w);
                }
            }
            else if (line[0] is '0' or '1' or 'x' or 'X' or 'z' or 'Z')
            {
                string id = line[1..].Trim();
                if (!idToNames.TryGetValue(id, out var names)) continue;
                var word = ParseFourStateBits(line[..1], 1);
                foreach (var name in names)
                    current[name] = word;
            }
        }
        Flush();

        return new WitnessTrace(timescale, signalWidths, samples);
    }

    private static FourStateWord ParseFourStateBits(string bits, int width)
    {
        ulong val = 0, x = 0;
        int len = bits.Length;
        int count = Math.Min(len, Math.Min(width, 64));
        for (int i = 0; i < count; i++)
        {
            char c = bits[len - 1 - i];
            if (c == '1') val |= 1UL << i;
            else if (c is 'x' or 'X' or 'z' or 'Z') x |= 1UL << i;
        }
        // VCD left-extends 'x'/'z' if literal is shorter than width.
        if (len > 0 && len < width && bits[0] is 'x' or 'X' or 'z' or 'Z')
        {
            for (int i = len; i < Math.Min(width, 64); i++)
                x |= 1UL << i;
        }
        return new FourStateWord(val, x, width);
    }
}

/// <summary>
/// Formal-seeded hybrid verification bridge: replays VCD witnesses mined by <c>veloformal cover</c>
/// or <c>veloformal xcheck</c> directly through <see cref="AsyncRtlSimulator"/> (2-state or 4-state JIT)
/// to seed regression tests and collect native toggle/cover coverage.
/// </summary>
public static class WitnessReplayer
{
    public sealed record ReplayResult(
        int CyclesReplayed,
        int SignalsDriven,
        SimulationCoverageReport? Coverage);

    public static ReplayResult ReplayIntoSimulator(
        RtlDesign design,
        AsyncRtlSimulator sim,
        WitnessTrace trace,
        string clockDomain = "sync")
    {
        ArgumentNullException.ThrowIfNull(design);
        ArgumentNullException.ThrowIfNull(sim);
        ArgumentNullException.ThrowIfNull(trace);

        var domainSignals = new HashSet<RtlSignal>();
        foreach (var dom in design.Domains.Values)
        {
            domainSignals.Add(dom.Clk);
            if (dom.Rst is not null) domainSignals.Add(dom.Rst);
        }

        var inputPorts = design.Top.Ports
            .Where(p => p.Direction == PortDirection.In && !domainSignals.Contains(p.Signal))
            .ToDictionary(p => p.Signal.Name, p => p.Signal, StringComparer.Ordinal);

        var rstSignal = design.Domains.TryGetValue(clockDomain, out var targetDom) ? targetDom.Rst : null;
        var clkSignal = targetDom?.Clk;
        bool hasClockInVcd = clkSignal is not null && trace.SignalWidths.ContainsKey(clkSignal.Name);
        int drivenSignals = 0;
        int cycles = 0;

        // If the VCD includes the clock waveform (e.g. VeloFormal cover/bmc VCDs emit #0 clk=0, #5 clk=1, #10 clk=0, ...),
        // sample only on active clock edges so each hardware cycle ticks exactly once with the pre-edge inputs!
        var cycleSamples = new List<WitnessSample>();
        if (hasClockInVcd && targetDom is not null)
        {
            ulong? prevClk = null;
            foreach (var sample in trace.Samples)
            {
                if (!sample.Values.TryGetValue(clkSignal!.Name, out var clkWord)) continue;
                ulong curClk = clkWord.Value & 1UL;
                bool isActiveEdge = prevClk is ulong p &&
                    ((targetDom.ClkEdge == ClockEdge.Pos && p == 0 && curClk == 1) ||
                     (targetDom.ClkEdge == ClockEdge.Neg && p == 1 && curClk == 0));
                if (isActiveEdge)
                    cycleSamples.Add(sample);
                prevClk = curClk;
            }
        }
        if (cycleSamples.Count == 0)
            cycleSamples.AddRange(trace.Samples);

        sim.AddTestbench(async ctx =>
        {
            foreach (var sample in cycleSamples)
            {
                if (rstSignal is not null && sample.Values.TryGetValue(rstSignal.Name, out var rstVal))
                    ctx.SetReset(clockDomain, rstVal.Value != 0);

                foreach (var (name, sig) in inputPorts)
                {
                    if (!sample.Values.TryGetValue(name, out var word)) continue;
                    if (sim.IsFourState && word.HasUnknown)
                        sim.SetFourState(sig, word);
                    else
                        ctx.Set(sig, word.Value);
                    drivenSignals++;
                }

                await ctx.Tick(clockDomain);
                cycles++;
            }
        });

        sim.Run();
        return new ReplayResult(cycles, drivenSignals, sim.GetCoverageReport());
    }
}
