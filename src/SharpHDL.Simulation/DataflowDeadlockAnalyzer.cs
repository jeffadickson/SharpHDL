using System.Collections.ObjectModel;
using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>Descriptor for one ready/valid stream or FIFO channel observed for dataflow stalls and deadlock.</summary>
public sealed record MonitoredStreamChannel(
    string Name,
    RtlSignal Valid,
    RtlSignal Ready,
    RtlSignal? Level = null,
    int Capacity = 1,
    string ProducerActor = "",
    string ConsumerActor = "");

public sealed record ChannelStallSummary(
    string ChannelName,
    string ProducerActor,
    string ConsumerActor,
    int Capacity,
    int ObservedLevel,
    bool IsFull,
    bool IsEmpty,
    bool ProducerWaiting,
    bool ConsumerWaiting,
    int StalledCycles,
    string Diagnosis);

public sealed record DataflowDeadlockReport(
    bool DeadlockDetected,
    int StalledCycles,
    long TimePs,
    IReadOnlyList<ChannelStallSummary> SuspectShallowChannels,
    IReadOnlyList<ChannelStallSummary> AllChannels,
    string Summary);

/// <summary>
/// Runtime dataflow deadlock attribution monitor (<c>SCHED-008</c>):
/// observes ready/valid handshakes and FIFO fill levels across a multi-actor stream graph,
/// detects sustained zero-transfer stalls, and identifies full/too-shallow channels
/// backpressuring upstream forks while parallel/downstream consumers remain starved.
/// </summary>
public sealed class DataflowDeadlockAnalyzer
{
    private readonly MonitoredStreamChannel[] channels;
    private readonly int stallWindow;
    private readonly int[] channelStalled;
    private readonly long[] channelTransfers;
    private readonly bool[] lastProducerWaiting;
    private readonly bool[] lastConsumerWaiting;
    private readonly bool[] lastFull;
    private readonly bool[] lastEmpty;
    private readonly int[] lastLevel;
    private int globalStallCycles;
    private long lastObservedTimePs;

    public DataflowDeadlockAnalyzer(IReadOnlyList<MonitoredStreamChannel> channels, int stallWindow = 16)
    {
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Count == 0)
            throw new ArgumentException("At least one monitored channel is required.", nameof(channels));
        if (stallWindow < 1)
            throw new ArgumentOutOfRangeException(nameof(stallWindow), "stallWindow must be >= 1.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in channels)
        {
            ArgumentNullException.ThrowIfNull(ch);
            if (string.IsNullOrWhiteSpace(ch.Name) || !seen.Add(ch.Name))
                throw new ArgumentException($"Unique non-empty channel name required ('{ch.Name}').");
            ArgumentNullException.ThrowIfNull(ch.Valid);
            ArgumentNullException.ThrowIfNull(ch.Ready);
            if (ch.Capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(channels), $"Channel '{ch.Name}' capacity must be >= 1.");
        }

        this.channels = channels.ToArray();
        this.stallWindow = stallWindow;
        int n = this.channels.Length;
        channelStalled = new int[n];
        channelTransfers = new long[n];
        lastProducerWaiting = new bool[n];
        lastConsumerWaiting = new bool[n];
        lastFull = new bool[n];
        lastEmpty = new bool[n];
        lastLevel = new int[n];
    }

    public int GlobalStallCycles => globalStallCycles;

    public bool ObserveCycle(SimContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ObserveCycle(ctx.Get, ctx.TimePs);
    }

    public bool ObserveCycle(AsyncRtlSimulator sim)
    {
        ArgumentNullException.ThrowIfNull(sim);
        return ObserveCycle(sim.Get, sim.TimePs);
    }

    /// <summary>
    /// Sample all monitored channels at the current cycle pre-edge point.
    /// Returns <c>true</c> once <see cref="stallWindow"/> consecutive stalled cycles with
    /// simultaneous producer backpressure and consumer starvation are observed.
    /// </summary>
    public bool ObserveCycle(Func<RtlSignal, BigInteger> readSignal, long timePs)
    {
        ArgumentNullException.ThrowIfNull(readSignal);
        lastObservedTimePs = timePs;

        bool anyTransfer = false;
        bool anyWaiting = false;

        for (int i = 0; i < channels.Length; i++)
        {
            var ch = channels[i];
            bool v = readSignal(ch.Valid) != 0;
            bool r = readSignal(ch.Ready) != 0;
            int lvl = ch.Level is not null ? (int)readSignal(ch.Level) : (v ? ch.Capacity : 0);

            bool full = !r || (ch.Level is not null && lvl >= ch.Capacity);
            bool empty = !v || (ch.Level is not null && lvl == 0);
            bool prodWait = v && !r;
            bool consWait = !v && r;

            lastLevel[i] = lvl;
            lastFull[i] = full;
            lastEmpty[i] = empty;
            lastProducerWaiting[i] = prodWait;
            lastConsumerWaiting[i] = consWait;

            if (v && r)
            {
                anyTransfer = true;
                channelTransfers[i]++;
                channelStalled[i] = 0;
            }
            else if (prodWait || consWait)
            {
                anyWaiting = true;
                channelStalled[i]++;
            }
            else
            {
                channelStalled[i] = 0;
            }
        }

        if (anyTransfer)
            globalStallCycles = 0;
        else if (anyWaiting)
            globalStallCycles++;

        return IsDeadlocked();
    }

    private bool IsDeadlocked() =>
        globalStallCycles >= stallWindow &&
        lastProducerWaiting.Any(x => x) &&
        lastConsumerWaiting.Any(x => x);

    public DataflowDeadlockReport BuildReport()
    {
        bool deadlocked = IsDeadlocked();
        var starvedChannels = Enumerable.Range(0, channels.Length)
            .Where(i => lastConsumerWaiting[i])
            .Select(i => channels[i])
            .ToArray();

        var allSummaries = new List<ChannelStallSummary>(channels.Length);
        var suspects = new List<ChannelStallSummary>();

        for (int i = 0; i < channels.Length; i++)
        {
            var ch = channels[i];
            bool fullBlocked = lastProducerWaiting[i] && lastFull[i];
            string diag;
            if (fullBlocked && starvedChannels.Length > 0)
            {
                var starvedNames = string.Join(", ", starvedChannels.Select(s => $"'{s.Name}'"));
                diag = $"FULL (level={lastLevel[i]}/{ch.Capacity}) backpressuring '{ch.ProducerActor}' while consumer(s) wait on empty {starvedNames}; increase '{ch.Name}' FIFO depth.";
            }
            else if (lastConsumerWaiting[i])
            {
                diag = $"EMPTY (level={lastLevel[i]}/{ch.Capacity}); consumer '{ch.ConsumerActor}' starved for {channelStalled[i]} cycles.";
            }
            else if (fullBlocked)
            {
                diag = $"FULL (level={lastLevel[i]}/{ch.Capacity}); producer '{ch.ProducerActor}' stalled for {channelStalled[i]} cycles.";
            }
            else
            {
                diag = $"Active/idle (level={lastLevel[i]}/{ch.Capacity}, transfers={channelTransfers[i]}).";
            }

            var summary = new ChannelStallSummary(
                ch.Name,
                ch.ProducerActor,
                ch.ConsumerActor,
                ch.Capacity,
                lastLevel[i],
                lastFull[i],
                lastEmpty[i],
                lastProducerWaiting[i],
                lastConsumerWaiting[i],
                channelStalled[i],
                diag);

            allSummaries.Add(summary);
            if (deadlocked && fullBlocked)
                suspects.Add(summary);
        }

        string overall = deadlocked
            ? $"Dataflow deadlock detected at {lastObservedTimePs} ps after {globalStallCycles} zero-transfer cycles; " +
              $"too-shallow full channel(s): {string.Join(", ", suspects.Select(s => s.ChannelName))}."
            : $"No dataflow deadlock detected (globalStallCycles={globalStallCycles}/{stallWindow}).";

        return new DataflowDeadlockReport(
            deadlocked,
            globalStallCycles,
            lastObservedTimePs,
            new ReadOnlyCollection<ChannelStallSummary>(suspects),
            new ReadOnlyCollection<ChannelStallSummary>(allSummaries),
            overall);
    }

    /// <summary>
    /// Run a simulation for up to <paramref name="maxCycles"/> rising edges of <paramref name="domain"/>
    /// (with an optional stop predicate) and return the resulting <see cref="DataflowDeadlockReport"/>.
    /// </summary>
    public DataflowDeadlockReport RunMonitor(
        AsyncRtlSimulator sim,
        string domain,
        int maxCycles,
        Func<SimContext, bool>? isDone = null)
    {
        ArgumentNullException.ThrowIfNull(sim);
        if (maxCycles < 1) throw new ArgumentOutOfRangeException(nameof(maxCycles));

        sim.AddTestbench(async ctx =>
        {
            for (int c = 0; c < maxCycles; c++)
            {
                if (isDone is not null && isDone(ctx)) break;
                if (ObserveCycle(ctx)) break;
                await ctx.Tick(domain);
            }
        });

        sim.Run();
        return BuildReport();
    }
}
