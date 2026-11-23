using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Minimal pure hardware expression AST matching the verified <c>AsyncFifoSpec.HwExpr</c>
/// datatype in <c>tests/dafny/AsyncFifo.dfy</c>. Allows a verified external generator (such as Dafny)
/// to emit the exact Gray-code and Cummings full/empty logic directly into <see cref="AsyncFifo"/>.
/// </summary>
public abstract record FifoHwExpr
{
    public sealed record Var(string Name) : FifoHwExpr;
    public sealed record Lit(BigInteger Value) : FifoHwExpr;
    public sealed record Xor(FifoHwExpr Left, FifoHwExpr Right) : FifoHwExpr;
    public sealed record Shr1(FifoHwExpr Source) : FifoHwExpr;
    public sealed record Eq(FifoHwExpr Left, FifoHwExpr Right) : FifoHwExpr;

    /// <summary>Lower this pure AST directly to a <see cref="SharpHDL.Core.Rtl.Value"/> with explicit pointer width.</summary>
    public Value Lower(IReadOnlyDictionary<string, Value> env, int pointerWidth) => this switch
    {
        Var v => env.TryGetValue(v.Name, out var found)
            ? found
            : throw new KeyNotFoundException($"Unbound FIFO hardware variable '{v.Name}'."),
        Lit l => Const.Unsigned(l.Value, pointerWidth),
        Xor x => (x.Left.Lower(env, pointerWidth).AsUnsigned() ^ x.Right.Lower(env, pointerWidth).AsUnsigned())
                    .Resize(Shape.Unsigned(pointerWidth)),
        Shr1 s => (s.Source.Lower(env, pointerWidth).AsUnsigned() >> 1).Resize(Shape.Unsigned(pointerWidth)),
        Eq eq => eq.Left.Lower(env, pointerWidth).AsUnsigned()
                    .Eq(eq.Right.Lower(env, pointerWidth).AsUnsigned()),
        _ => throw new NotSupportedException($"Unsupported FIFO expression node {GetType().Name}.")
    };
}

/// <summary>
/// Pluggable combinational equation set for <see cref="AsyncFifo"/> (defaults to Cummings Gray-code equations;
/// can also be supplied directly by Dafny's verified <c>EmitBinToGray</c>/<c>EmitEmptyExpr</c>/<c>EmitFullExpr</c>).
/// </summary>
public sealed record AsyncFifoEquations(
    FifoHwExpr WriteBinToGray,
    FifoHwExpr ReadBinToGray,
    FifoHwExpr EmptyExpr,
    FifoHwExpr FullExpr)
{
    public static AsyncFifoEquations Default(int pointerWidth)
    {
        if (pointerWidth < 2)
            throw new ArgumentOutOfRangeException(nameof(pointerWidth), "Pointer width must be >= 2.");
        BigInteger topTwoMask = (BigInteger.One << (pointerWidth - 1)) | (BigInteger.One << (pointerWidth - 2));
        return new AsyncFifoEquations(
            WriteBinToGray: new FifoHwExpr.Xor(new FifoHwExpr.Var("w_bin"), new FifoHwExpr.Shr1(new FifoHwExpr.Var("w_bin"))),
            ReadBinToGray: new FifoHwExpr.Xor(new FifoHwExpr.Var("r_bin"), new FifoHwExpr.Shr1(new FifoHwExpr.Var("r_bin"))),
            EmptyExpr: new FifoHwExpr.Eq(new FifoHwExpr.Var("r_gray"), new FifoHwExpr.Var("w_gray_sync")),
            FullExpr: new FifoHwExpr.Eq(
                new FifoHwExpr.Var("w_gray"),
                new FifoHwExpr.Xor(new FifoHwExpr.Var("r_gray_sync"), new FifoHwExpr.Lit(topTwoMask))));
    }
}

/// <summary>
/// First-word-fall-through (FWFT) synchronous FIFO modeled after Amaranth's <c>lib.fifo.SyncFIFO</c>.
/// Requires a power-of-two depth >= 2.
/// </summary>
public sealed class SyncFifo : Component
{
    public int DataWidth { get; }
    public int Depth { get; }
    public string DomainName { get; }

    public RtlSignal WData => Port("w_data");
    public RtlSignal WEn => Port("w_en");
    public RtlSignal WRdy => Port("w_rdy");
    public RtlSignal RData => Port("r_data");
    public RtlSignal REn => Port("r_en");
    public RtlSignal RRdy => Port("r_rdy");
    public RtlSignal Level => Port("level");

    public SyncFifo(int width, int depth, string domain = "sync", string? prefix = null)
        : base(BuildSignature(width, depth), prefix)
    {
        if (width is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (depth < 2 || (depth & (depth - 1)) != 0 || depth > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "SyncFifo depth must be a power of two in 2..65536.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("SyncFifo requires a clocked domain.", nameof(domain));

        DataWidth = width;
        Depth = depth;
        DomainName = domain;
    }

    private static Signature BuildSignature(int width, int depth) => new([
        Signature.In("w_data", Shape.Unsigned(width)),
        Signature.In("w_en", Shape.Bit),
        Signature.Out("w_rdy", Shape.Bit),
        Signature.Out("r_data", Shape.Unsigned(width)),
        Signature.In("r_en", Shape.Bit),
        Signature.Out("r_rdy", Shape.Bit),
        Signature.Out("level", Shape.Range(depth + 1))
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        int addrBits = (int)((BigInteger)(Depth - 1)).GetBitLength();
        int ptrBits = addrBits + 1;

        var wPtr = RtlSignal.Unsigned(ptrBits, "w_ptr");
        var rPtr = RtlSignal.Unsigned(ptrBits, "r_ptr");

        var mem = new RtlMemory(Shape.Unsigned(DataWidth), Depth, "fifo_mem");
        var wp = mem.AddWritePort(DomainName);
        var rp = mem.AddReadPort("comb");
        m.AddMemory(mem);

        var full = wPtr[addrBits].Ne(rPtr[addrBits]) & wPtr[0..addrBits].Eq(rPtr[0..addrBits]);
        var empty = wPtr.Eq(rPtr);
        var doWrite = WEn & ~full;
        var doRead = REn & ~empty;

        m.Comb.Drive(WRdy, ~full);
        m.Comb.Drive(RRdy, ~empty);
        m.Comb.Drive(Level, (wPtr - rPtr).Resize(Shape.Unsigned(ptrBits)));

        m.Comb.Drive(wp.Addr, wPtr[0..addrBits]);
        m.Comb.Drive(wp.Data, WData);
        m.Comb.Drive(wp.En, doWrite);

        m.Comb.Drive(rp.Addr, rPtr[0..addrBits]);
        m.Comb.Drive(RData, rp.Data);

        var dom = m.Domain(DomainName);
        m.If(doWrite, () => dom.Next(wPtr, wPtr + 1));
        m.If(doRead, () => dom.Next(rPtr, rPtr + 1));
        return m;
    }
}

/// <summary>
/// Multi-clock Gray-coded CDC FIFO modeled after Amaranth's <c>lib.fifo.AsyncFIFO</c>.
/// Uses Cummings Gray-code pointers, two <see cref="FFSynchronizer"/> stages across <c>wDomain</c> and <c>rDomain</c>,
/// and optional Dafny-verified <see cref="AsyncFifoEquations"/> for Gray/Full/Empty logic generation.
/// </summary>
public sealed class AsyncFifo : Component
{
    public int DataWidth { get; }
    public int Depth { get; }
    public int PointerWidth { get; }
    public string WriteDomain { get; }
    public string ReadDomain { get; }
    public int SyncStages { get; }
    public AsyncFifoEquations Equations { get; }

    public RtlSignal WData => Port("w_data");
    public RtlSignal WEn => Port("w_en");
    public RtlSignal WRdy => Port("w_rdy");
    public RtlSignal RData => Port("r_data");
    public RtlSignal REn => Port("r_en");
    public RtlSignal RRdy => Port("r_rdy");

    public AsyncFifo(
        int width,
        int depth,
        string wDomain = "write",
        string rDomain = "read",
        int syncStages = 2,
        AsyncFifoEquations? equations = null,
        string? prefix = null)
        : base(BuildSignature(width), prefix)
    {
        if (width is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (depth < 2 || (depth & (depth - 1)) != 0 || depth > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "AsyncFifo depth must be a power of two in 2..65536.");
        if (string.IsNullOrWhiteSpace(wDomain) || wDomain == "comb")
            throw new ArgumentException("AsyncFifo requires a clocked write domain.", nameof(wDomain));
        if (string.IsNullOrWhiteSpace(rDomain) || rDomain == "comb")
            throw new ArgumentException("AsyncFifo requires a clocked read domain.", nameof(rDomain));
        if (syncStages < 2)
            throw new ArgumentOutOfRangeException(nameof(syncStages), "CDC synchronizers require at least 2 stages.");

        DataWidth = width;
        Depth = depth;
        int addrBits = (int)((BigInteger)(depth - 1)).GetBitLength();
        PointerWidth = addrBits + 1;
        WriteDomain = wDomain;
        ReadDomain = rDomain;
        SyncStages = syncStages;
        Equations = equations ?? AsyncFifoEquations.Default(PointerWidth);
    }

    private static Signature BuildSignature(int width) => new([
        Signature.In("w_data", Shape.Unsigned(width)),
        Signature.In("w_en", Shape.Bit),
        Signature.Out("w_rdy", Shape.Bit),
        Signature.Out("r_data", Shape.Unsigned(width)),
        Signature.In("r_en", Shape.Bit),
        Signature.Out("r_rdy", Shape.Bit)
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        int addrBits = PointerWidth - 1;

        var wBin = RtlSignal.Unsigned(PointerWidth, "w_bin");
        var wGray = RtlSignal.Unsigned(PointerWidth, "w_gray");
        var rBin = RtlSignal.Unsigned(PointerWidth, "r_bin");
        var rGray = RtlSignal.Unsigned(PointerWidth, "r_gray");

        var wGraySync = RtlSignal.Unsigned(PointerWidth, "w_gray_sync");
        var rGraySync = RtlSignal.Unsigned(PointerWidth, "r_gray_sync");

        // Synchronize Gray-coded pointers across clock domains (only 1 bit changes per edge).
        m.Submodules["w2r_cdc"] = new FFSynchronizer(wGray, wGraySync, oDomain: ReadDomain, stages: SyncStages);
        m.Submodules["r2w_cdc"] = new FFSynchronizer(rGray, rGraySync, oDomain: WriteDomain, stages: SyncStages);

        var env = new Dictionary<string, Value>(StringComparer.Ordinal)
        {
            ["w_bin"] = wBin,
            ["r_bin"] = rBin,
            ["w_gray"] = wGray,
            ["r_gray"] = rGray,
            ["w_gray_sync"] = wGraySync,
            ["r_gray_sync"] = rGraySync
        };

        var full = Equations.FullExpr.Lower(env, PointerWidth).Bool();
        var empty = Equations.EmptyExpr.Lower(env, PointerWidth).Bool();

        var doWrite = WEn & ~full;
        var doRead = REn & ~empty;

        var wBinNext = Value.Mux(doWrite, (wBin + 1).Resize(Shape.Unsigned(PointerWidth)), wBin);
        var rBinNext = Value.Mux(doRead, (rBin + 1).Resize(Shape.Unsigned(PointerWidth)), rBin);

        // Register Gray-coded pointers in their respective source domains so no combinational glitches cross CDC.
        var wNextEnv = new Dictionary<string, Value>(env, StringComparer.Ordinal) { ["w_bin"] = wBinNext };
        var rNextEnv = new Dictionary<string, Value>(env, StringComparer.Ordinal) { ["r_bin"] = rBinNext };
        var wGrayNext = Equations.WriteBinToGray.Lower(wNextEnv, PointerWidth);
        var rGrayNext = Equations.ReadBinToGray.Lower(rNextEnv, PointerWidth);

        var mem = new RtlMemory(Shape.Unsigned(DataWidth), Depth, "async_fifo_mem");
        var wp = mem.AddWritePort(WriteDomain);
        var rp = mem.AddReadPort("comb");
        m.AddMemory(mem);

        m.Comb.Drive(WRdy, ~full);
        m.Comb.Drive(RRdy, ~empty);

        m.Comb.Drive(wp.Addr, wBin[0..addrBits]);
        m.Comb.Drive(wp.Data, WData);
        m.Comb.Drive(wp.En, doWrite);

        m.Comb.Drive(rp.Addr, rBin[0..addrBits]);
        m.Comb.Drive(RData, rp.Data);

        var wDom = m.Domain(WriteDomain);
        wDom.Next(wBin, wBinNext);
        wDom.Next(wGray, wGrayNext);

        var rDom = m.Domain(ReadDomain);
        rDom.Next(rBin, rBinNext);
        rDom.Next(rGray, rGrayNext);

        return m;
    }
}
