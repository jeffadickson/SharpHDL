namespace SharpHDL.Core.Rtl;

/// <summary>
/// Wishbone-Lite (32-bit address, 32-bit data, 4-bit byte-enable) bus signature factory.
/// Initiator direction: <c>adr</c>, <c>dat_w</c>, <c>sel</c>, <c>we</c>, <c>cyc</c>, <c>stb</c> (Out);
/// <c>dat_r</c>, <c>ack</c> (In).
/// </summary>
public static class WishboneSignature
{
    public static Signature Create(int addrWidth = 32, int dataWidth = 32) => new([
        Signature.Out("adr", Shape.Unsigned(addrWidth)),
        Signature.Out("dat_w", Shape.Unsigned(dataWidth)),
        Signature.Out("sel", Shape.Unsigned(dataWidth / 8)),
        Signature.Out("we", Shape.Bit),
        Signature.Out("cyc", Shape.Bit),
        Signature.Out("stb", Shape.Bit),
        Signature.In("dat_r", Shape.Unsigned(dataWidth)),
        Signature.In("ack", Shape.Bit)
    ]);
}

/// <summary>Disjoint address window mapped onto one subordinate slave port of a <see cref="WishboneDecoder"/>.</summary>
public sealed record WishboneAddressWindow(string Name, uint BaseAddress, uint Mask);

/// <summary>
/// Synthesizable Wishbone-Lite address decoder with compile-time disjointness validation
/// and built-in formal mutual-exclusion assertions (cross-checked against <c>tests/dafny/WishboneInterconnect.dfy</c>).
/// </summary>
public sealed class WishboneDecoder : Component
{
    public IReadOnlyList<WishboneAddressWindow> Windows { get; }
    public InterfaceObject Master => SubPort("master");
    public InterfaceObject Slave(int index) => SubPort($"slave_{index}");
    public RtlSignal SlaveSelectMask => Port("slave_sel");

    public WishboneDecoder(IReadOnlyList<WishboneAddressWindow> windows, string? prefix = null)
        : base(BuildSignature(windows), prefix)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.Count < 1)
            throw new ArgumentException("WishboneDecoder requires at least one slave window.", nameof(windows));

        // Prove pairwise disjointness at elaboration construction time:
        // Two (base, mask) windows overlap iff (baseA & maskA & maskB) == (baseB & maskA & maskB).
        for (int i = 0; i < windows.Count; i++)
        {
            var a = windows[i];
            if ((a.BaseAddress & ~a.Mask) != 0)
                throw new ArgumentException($"Window '{a.Name}' base 0x{a.BaseAddress:X8} has bits outside mask 0x{a.Mask:X8}.");
            for (int j = i + 1; j < windows.Count; j++)
            {
                var b = windows[j];
                uint commonMask = a.Mask & b.Mask;
                if ((a.BaseAddress & commonMask) == (b.BaseAddress & commonMask))
                    throw new ArgumentException($"Wishbone windows '{a.Name}' and '{b.Name}' overlap in address space.");
            }
        }

        Windows = windows.ToArray();
    }

    private static Signature BuildSignature(IReadOnlyList<WishboneAddressWindow> windows)
    {
        var members = new List<SignatureMember>
        {
            Signature.In("master", WishboneSignature.Create()),
            Signature.Out("slave_sel", Shape.Unsigned(Math.Max(1, windows.Count)))
        };
        for (int i = 0; i < windows.Count; i++)
            members.Add(Signature.Out($"slave_{i}", WishboneSignature.Create()));
        return new Signature(members);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();

        var mAdr = Master.Signal("adr");
        var mDatW = Master.Signal("dat_w");
        var mSel = Master.Signal("sel");
        var mWe = Master.Signal("we");
        var mCyc = Master.Signal("cyc");
        var mStb = Master.Signal("stb");
        var mDatR = Master.Signal("dat_r");
        var mAck = Master.Signal("ack");

        var busActive = mCyc & mStb;
        var selectBits = new Value[Windows.Count];

        Value muxDatR = new Const(0, Shape.Unsigned(32));
        Value muxAck = new Const(0, Shape.Bit);
        Value anyMatch = new Const(0, Shape.Bit);

        for (int i = 0; i < Windows.Count; i++)
        {
            var w = Windows[i];
            var slave = Slave(i);

            var maskedAdr = (mAdr & new Const(w.Mask, Shape.Unsigned(32))).Resize(Shape.Unsigned(32));
            var hit = busActive & maskedAdr.Eq(w.BaseAddress);
            selectBits[i] = hit;
            anyMatch = anyMatch | hit;

            m.Comb.Drive(slave.Signal("adr"), mAdr);
            m.Comb.Drive(slave.Signal("dat_w"), mDatW);
            m.Comb.Drive(slave.Signal("sel"), mSel);
            m.Comb.Drive(slave.Signal("we"), mWe);
            m.Comb.Drive(slave.Signal("cyc"), hit);
            m.Comb.Drive(slave.Signal("stb"), hit);

            muxDatR = Value.Mux(hit, slave.Signal("dat_r"), muxDatR);
            muxAck = Value.Mux(hit, slave.Signal("ack"), muxAck);
        }

        // Unmapped addresses complete immediately with 0 so the master can never hang on a bad address.
        m.Comb.Drive(mDatR, muxDatR);
        m.Comb.Drive(mAck, Value.Mux(anyMatch, muxAck, busActive));

        Value selBus = selectBits.Length == 1 ? selectBits[0] : Value.Cat(selectBits);
        m.Comb.Drive(SlaveSelectMask, selBus);

        // Formal mutual-exclusion invariant: at most one slave is ever selected simultaneously.
        m.Comb.Assert((SlaveSelectMask & (SlaveSelectMask - 1)).Resize(Shape.Unsigned(SlaveSelectMask.Width)).Eq(0),
            "wishbone slave select is one-hot");

        return m;
    }
}
