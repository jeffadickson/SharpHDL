using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Fair round-robin arbiter modeled after Amaranth's <c>lib.coding</c>/arbiter patterns.
/// Guarantees one-hot mutual exclusion, work-conservation, and bounded wait (at most <c>Count</c> cycles)
/// for every persistent requester (proven in <c>tests/dafny/RoundRobinArbiter.dfy</c>).
/// </summary>
public sealed class RoundRobinArbiter : Component
{
    public int Count { get; }
    public string DomainName { get; }

    public RtlSignal Req => Port("req");
    public RtlSignal Grant => Port("grant");
    public RtlSignal GrantValid => Port("grant_valid");
    public RtlSignal GrantIndex => Port("grant_idx");

    public RoundRobinArbiter(int count, string domain = "sync", string? prefix = null)
        : base(BuildSignature(count), prefix)
    {
        if (count is < 2 or > 64)
            throw new ArgumentOutOfRangeException(nameof(count), "RoundRobinArbiter count must be in 2..64.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("RoundRobinArbiter requires a clocked domain.", nameof(domain));
        Count = count;
        DomainName = domain;
    }

    private static Signature BuildSignature(int count) => new([
        Signature.In("req", Shape.Unsigned(count)),
        Signature.Out("grant", Shape.Unsigned(count)),
        Signature.Out("grant_valid", Shape.Bit),
        Signature.Out("grant_idx", Shape.Range(count))
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);
        int idxWidth = Shape.Range(Count).Width;
        var ptr = RtlSignal.Unsigned(idxWidth, "rr_ptr");

        // Evaluate candidate priority order starting from ptr: offset = 0 .. Count - 1.
        // Fold from lowest priority (Count - 1) down to highest priority (0) so earliest requester wins.
        Value chosenGrant = Const.Unsigned(0, Count);
        Value chosenIdx = Const.Unsigned(0, idxWidth);
        Value chosenValid = Const.Bit(false);

        for (int p = 0; p < Count; p++)
        {
            Value grantForP = Const.Unsigned(0, Count);
            Value idxForP = Const.Unsigned(0, idxWidth);
            Value validForP = Const.Bit(false);

            for (int offset = Count - 1; offset >= 0; offset--)
            {
                int cand = (p + offset) % Count;
                var reqBit = Req[cand];
                grantForP = Value.Mux(reqBit, Const.Unsigned(BigInteger.One << cand, Count), grantForP);
                idxForP = Value.Mux(reqBit, Const.Unsigned(cand, idxWidth), idxForP);
                validForP = Value.Mux(reqBit, Const.Bit(true), validForP);
            }

            var isP = ptr.Eq(p);
            chosenGrant = Value.Mux(isP, grantForP, chosenGrant);
            chosenIdx = Value.Mux(isP, idxForP, chosenIdx);
            chosenValid = Value.Mux(isP, validForP, chosenValid);
        }

        m.Comb.Drive(Grant, chosenGrant);
        m.Comb.Drive(GrantIndex, chosenIdx);
        m.Comb.Drive(GrantValid, chosenValid);

        var nextPtr = Value.Mux(
            chosenIdx.Eq(Count - 1),
            Const.Unsigned(0, idxWidth),
            (chosenIdx + 1).Resize(Shape.Unsigned(idxWidth)));

        m.If(chosenValid, () => dom.Next(ptr, nextPtr));

        // Built-in formal invariants (emitted to RTLIL $assert and VeloFormal .vfc).
        // Validity: every granted bit must have been requested.
        m.Comb.Assert((Grant & ~Req).Eq(0), "grant implies request");
        // Work conservation: any active request produces a valid grant.
        m.Comb.Assert(Req.Any().Eq(GrantValid), "work conserving");

        return m;
    }
}

/// <summary>
/// Async-assert, sync-deassert reset synchronizer modeled after Amaranth's <c>lib.cdc.ResetSynchronizer</c>.
/// Asserts the output domain reset asynchronously on <see cref="AsyncReset"/> and releases it synchronously
/// after <see cref="Stages"/> active edges of <see cref="OutputDomain"/>.
/// </summary>
public sealed class ResetSynchronizer : IElaboratable
{
    public Value AsyncReset { get; }
    public RtlSignal SyncResetOut { get; }
    public string OutputDomain { get; }
    public int Stages { get; }

    public ResetSynchronizer(Value asyncReset, RtlSignal syncResetOut, string domain = "sync", int stages = 2)
    {
        AsyncReset = asyncReset ?? throw new ArgumentNullException(nameof(asyncReset));
        SyncResetOut = syncResetOut ?? throw new ArgumentNullException(nameof(syncResetOut));
        if (asyncReset.Width != 1 || syncResetOut.Width != 1)
            throw new ArgumentException("ResetSynchronizer requires 1-bit reset signals.");
        if (stages < 2)
            throw new ArgumentOutOfRangeException(nameof(stages), "ResetSynchronizer requires >= 2 stages.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("ResetSynchronizer requires a clocked domain.", nameof(domain));

        OutputDomain = domain;
        Stages = stages;
    }

    public RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        string localDomName = $"{OutputDomain}_rstsync";
        var localDom = new ClockDomain(localDomName, asyncReset: true, local: true);
        m.AddDomain(localDom);
        m.Comb.Drive(localDom.Clk, ClockDomain.ClockSignal(OutputDomain));
        m.Comb.Drive(localDom.Rst!, AsyncReset);

        var chain = new RtlSignal[Stages];
        for (int i = 0; i < Stages; i++)
            chain[i] = RtlSignal.Bit($"rst_stage_{i}", init: true);

        var dom = m.Domain(localDomName);
        dom.Next(chain[0], 0);
        for (int i = 1; i < Stages; i++)
            dom.Next(chain[i], chain[i - 1]);

        m.Comb.Drive(SyncResetOut, chain[^1]);
        return m;
    }
}
