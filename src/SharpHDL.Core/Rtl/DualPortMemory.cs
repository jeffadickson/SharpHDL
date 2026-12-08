using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>Read/write collision policy on synchronous <see cref="TrueDualPortMemory"/> ports (<c>PAR-019</c>).</summary>
public enum MemoryCollisionPolicy
{
    /// <summary>Synchronous read returns pre-write memory contents when write happens in the same cycle.</summary>
    ReadBeforeWrite,
    /// <summary>Simultaneous write data bypasses cleanly onto the synchronous read output on the same active edge.</summary>
    WriteFirst,
    /// <summary>Read output register holds its prior value when that lane's write enable is asserted.</summary>
    NoChange
}

/// <summary>
/// Parameterized true dual-port synchronous memory (<c>PAR-019</c>) decomposed into
/// independent 8-bit <see cref="RtlMemory"/> byte lanes supporting:
/// <list type="bullet">
///   <item>Per-byte write enables (<c>a_we</c>, <c>b_we</c>)</item>
///   <item>Configurable collision policy (<see cref="MemoryCollisionPolicy"/>)</item>
///   <item>Independent clock domains per port (<c>portADomain</c> / <c>portBDomain</c>)</item>
///   <item>Same-domain byte-write collision flagging (<c>write_collision</c>)</item>
/// </list>
/// </summary>
public sealed class TrueDualPortMemory : Component
{
    public int DataWidth { get; }
    public int ByteCount { get; }
    public int Depth { get; }
    public int AddrWidth { get; }
    public MemoryCollisionPolicy CollisionPolicy { get; }
    public string PortADomain { get; }
    public string PortBDomain { get; }
    public IReadOnlyList<BigInteger> InitialWords { get; }

    public RtlSignal AEn => Port("a_en");
    public RtlSignal AWe => Port("a_we");
    public RtlSignal AAddr => Port("a_addr");
    public RtlSignal AWData => Port("a_wdata");
    public RtlSignal ARData => Port("a_rdata");

    public RtlSignal BEn => Port("b_en");
    public RtlSignal BWe => Port("b_we");
    public RtlSignal BAddr => Port("b_addr");
    public RtlSignal BWData => Port("b_wdata");
    public RtlSignal BRData => Port("b_rdata");

    public RtlSignal WriteCollision => Port("write_collision");

    public TrueDualPortMemory(
        int dataWidth,
        int depth,
        MemoryCollisionPolicy collisionPolicy = MemoryCollisionPolicy.ReadBeforeWrite,
        string portADomain = "sync",
        string portBDomain = "sync",
        IEnumerable<BigInteger>? initial = null,
        string? prefix = null)
        : base(BuildSignature(dataWidth, depth), prefix)
    {
        if (dataWidth is < 8 or > 512 || (dataWidth % 8) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "TrueDualPortMemory dataWidth must be a multiple of 8 in 8..512.");
        if (depth is < 2 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "TrueDualPortMemory depth must be in 2..65536.");
        if (string.IsNullOrWhiteSpace(portADomain) || portADomain == "comb")
            throw new ArgumentException("Port A domain must be a clocked domain.", nameof(portADomain));
        if (string.IsNullOrWhiteSpace(portBDomain) || portBDomain == "comb")
            throw new ArgumentException("Port B domain must be a clocked domain.", nameof(portBDomain));

        DataWidth = dataWidth;
        ByteCount = dataWidth / 8;
        Depth = depth;
        AddrWidth = Math.Max(1, Shape.Range(depth).Width);
        CollisionPolicy = collisionPolicy;
        PortADomain = portADomain;
        PortBDomain = portBDomain;

        var shape = Shape.Unsigned(dataWidth);
        var initArr = new BigInteger[depth];
        if (initial is not null)
        {
            int idx = 0;
            foreach (var raw in initial)
            {
                if (idx >= depth)
                    throw new ArgumentException("Initial elements exceed memory depth.", nameof(initial));
                initArr[idx++] = shape.NormalizeBits(raw);
            }
        }
        InitialWords = new ReadOnlyCollection<BigInteger>(initArr);
    }

    private static Signature BuildSignature(int dataWidth, int depth)
    {
        if (dataWidth is < 8 or > 512 || (dataWidth % 8) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "TrueDualPortMemory dataWidth must be a multiple of 8 in 8..512.");
        if (depth is < 2 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "TrueDualPortMemory depth must be in 2..65536.");

        int bytes = dataWidth / 8;
        int addrW = Math.Max(1, Shape.Range(depth).Width);
        return new Signature([
            Signature.In("a_en", Shape.Bit),
            Signature.In("a_we", Shape.Unsigned(bytes)),
            Signature.In("a_addr", Shape.Unsigned(addrW)),
            Signature.In("a_wdata", Shape.Unsigned(dataWidth)),
            Signature.Out("a_rdata", Shape.Unsigned(dataWidth)),
            Signature.In("b_en", Shape.Bit),
            Signature.In("b_we", Shape.Unsigned(bytes)),
            Signature.In("b_addr", Shape.Unsigned(addrW)),
            Signature.In("b_wdata", Shape.Unsigned(dataWidth)),
            Signature.Out("b_rdata", Shape.Unsigned(dataWidth)),
            Signature.Out("write_collision", Shape.Bit)
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var domA = m.Domain(PortADomain);
        var domB = m.Domain(PortBDomain);
        bool sameDomain = string.Equals(PortADomain, PortBDomain, StringComparison.Ordinal);

        var aReadLanes = new Value[ByteCount];
        var bReadLanes = new Value[ByteCount];
        var byteShape = Shape.Unsigned(8);

        Value sameAddr = AAddr.Eq(BAddr);
        Value bothActive = sameDomain ? (AEn & BEn & sameAddr) : Const.Bit(false);

        for (int b = 0; b < ByteCount; b++)
        {
            int shift = b * 8;
            var laneInit = InitialWords.Select(w => (w >> shift) & 0xFF);
            var mem = new RtlMemory(byteShape, Depth, $"mem_byte_{b}", laneInit);

            var rpA = mem.AddReadPort(PortADomain, transparent: false);
            var wpA = mem.AddWritePort(PortADomain);
            var rpB = mem.AddReadPort(PortBDomain, transparent: false);
            var wpB = mem.AddWritePort(PortBDomain);
            m.AddMemory(mem);

            Value aLaneWe = AWe[b];
            Value bLaneWe = BWe[b];
            Value aLaneWData = AWData.Slice(shift, shift + 8);
            Value bLaneWData = BWData.Slice(shift, shift + 8);

            m.Comb.Drive(wpA.En, AEn & aLaneWe);
            m.Comb.Drive(wpA.Addr, AAddr);
            m.Comb.Drive(wpA.Data, aLaneWData);

            m.Comb.Drive(wpB.En, BEn & bLaneWe);
            m.Comb.Drive(wpB.Addr, BAddr);
            m.Comb.Drive(wpB.Data, bLaneWData);

            m.Comb.Drive(rpA.Addr, AAddr);
            m.Comb.Drive(rpB.Addr, BAddr);

            switch (CollisionPolicy)
            {
                case MemoryCollisionPolicy.ReadBeforeWrite:
                    m.Comb.Drive(rpA.En, AEn);
                    m.Comb.Drive(rpB.En, BEn);
                    aReadLanes[b] = rpA.Data;
                    bReadLanes[b] = rpB.Data;
                    break;

                case MemoryCollisionPolicy.NoChange:
                    m.Comb.Drive(rpA.En, AEn & ~aLaneWe);
                    m.Comb.Drive(rpB.En, BEn & ~bLaneWe);
                    aReadLanes[b] = rpA.Data;
                    bReadLanes[b] = rpB.Data;
                    break;

                case MemoryCollisionPolicy.WriteFirst:
                {
                    m.Comb.Drive(rpA.En, AEn);
                    m.Comb.Drive(rpB.En, BEn);

                    var aBypassEn = RtlSignal.Bit($"tdp_a_byp_en_{b}");
                    var aBypassData = RtlSignal.Unsigned(8, $"tdp_a_byp_d_{b}");
                    var bBypassEn = RtlSignal.Bit($"tdp_b_byp_en_{b}");
                    var bBypassData = RtlSignal.Unsigned(8, $"tdp_b_byp_d_{b}");

                    Value crossBtoA = sameDomain ? (BEn & bLaneWe & sameAddr) : Const.Bit(false);
                    Value crossAtoB = sameDomain ? (AEn & aLaneWe & sameAddr) : Const.Bit(false);

                    // Match sequential write-commit precedence (Port B wins if both write same byte on same domain).
                    domA.Next(aBypassEn, AEn & (aLaneWe | crossBtoA));
                    domA.Next(aBypassData, Value.Mux(crossBtoA, bLaneWData, aLaneWData));

                    domB.Next(bBypassEn, BEn & (bLaneWe | crossAtoB));
                    domB.Next(bBypassData, Value.Mux(BEn & bLaneWe, bLaneWData, aLaneWData));

                    aReadLanes[b] = Value.Mux(aBypassEn, aBypassData, rpA.Data);
                    bReadLanes[b] = Value.Mux(bBypassEn, bBypassData, rpB.Data);
                    break;
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(CollisionPolicy));
            }
        }

        m.Comb.Drive(ARData, Value.Cat(aReadLanes));
        m.Comb.Drive(BRData, Value.Cat(bReadLanes));
        m.Comb.Drive(WriteCollision, bothActive & (AWe & BWe).Any());
        return m;
    }
}
