using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>Static schedule and scratchpad sizing report for <see cref="MatrixMultiplyKernel"/>.</summary>
public sealed record MatrixScheduleReport(
    int RowsA,
    int InnerDim,
    int ColsB,
    int ElementWidth,
    int AccumulatorWidth,
    bool Signed,
    int CyclesPerOutputElement,
    int TotalComputeCycles,
    int MemoryDepthA,
    int MemoryDepthB,
    int MemoryDepthC);

/// <summary>Cycle-independent golden reference for <see cref="MatrixMultiplyKernel"/>.</summary>
public static class MatrixMultiplyReference
{
    public static BigInteger[] Multiply(
        IReadOnlyList<long> flatA,
        IReadOnlyList<long> flatB,
        int rowsA,
        int innerDim,
        int colsB,
        int elementWidth = 8,
        int accumulatorWidth = 24,
        bool signed = true)
    {
        ArgumentNullException.ThrowIfNull(flatA);
        ArgumentNullException.ThrowIfNull(flatB);
        if (rowsA is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(rowsA));
        if (innerDim is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(innerDim));
        if (colsB is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(colsB));
        if (elementWidth is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(elementWidth));
        if (accumulatorWidth < elementWidth || accumulatorWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(accumulatorWidth));
        if (flatA.Count != rowsA * innerDim)
            throw new ArgumentException($"Expected {rowsA * innerDim} elements in flatA, got {flatA.Count}.", nameof(flatA));
        if (flatB.Count != innerDim * colsB)
            throw new ArgumentException($"Expected {innerDim * colsB} elements in flatB, got {flatB.Count}.", nameof(flatB));

        var elemShape = signed ? Shape.SignedOf(elementWidth) : Shape.Unsigned(elementWidth);
        var accShape = signed ? Shape.SignedOf(accumulatorWidth) : Shape.Unsigned(accumulatorWidth);
        var result = new BigInteger[rowsA * colsB];

        for (int i = 0; i < rowsA; i++)
        {
            for (int j = 0; j < colsB; j++)
            {
                BigInteger sum = BigInteger.Zero;
                for (int k = 0; k < innerDim; k++)
                {
                    BigInteger aVal = elemShape.Interpret(elemShape.NormalizeBits(flatA[(i * innerDim) + k]));
                    BigInteger bVal = elemShape.Interpret(elemShape.NormalizeBits(flatB[(k * colsB) + j]));
                    sum += aVal * bVal;
                }
                result[(i * colsB) + j] = accShape.NormalizeBits(sum);
            }
        }

        return result;
    }
}

/// <summary>
/// Parameterized scientific dense matrix multiplication RTL accelerator
/// (<c>C[rowsA x colsB] = A[rowsA x innerDim] * B[innerDim x colsB]</c>) backed by three
/// scratchpad <see cref="RtlMemory"/> blocks and a sequential MAC FSM.
/// </summary>
public sealed class MatrixMultiplyKernel : Component
{
    public int RowsA { get; }
    public int InnerDim { get; }
    public int ColsB { get; }
    public int ElementWidth { get; }
    public int AccumulatorWidth { get; }
    public bool Signed { get; }
    public string DomainName { get; }
    public MatrixScheduleReport ScheduleReport { get; }

    public RtlSignal Start => Port("start");
    public RtlSignal LoadAEn => Port("load_a_en");
    public RtlSignal LoadAAddr => Port("load_a_addr");
    public RtlSignal LoadAData => Port("load_a_data");
    public RtlSignal LoadBEn => Port("load_b_en");
    public RtlSignal LoadBAddr => Port("load_b_addr");
    public RtlSignal LoadBData => Port("load_b_data");
    public RtlSignal ReadCAddr => Port("read_c_addr");
    public RtlSignal ReadCData => Port("read_c_data");
    public RtlSignal Busy => Port("busy");
    public RtlSignal Done => Port("done");

    public MatrixMultiplyKernel(
        int rowsA,
        int innerDim,
        int colsB,
        int elementWidth = 8,
        int accumulatorWidth = 24,
        bool signed = true,
        string domain = "sync")
        : base(BuildSignature(rowsA, innerDim, colsB, elementWidth, accumulatorWidth, signed))
    {
        if (rowsA is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(rowsA));
        if (innerDim is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(innerDim));
        if (colsB is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(colsB));
        if (elementWidth is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(elementWidth));
        if (accumulatorWidth < elementWidth || accumulatorWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(accumulatorWidth));
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("MatrixMultiplyKernel requires a clocked domain.", nameof(domain));

        RowsA = rowsA;
        InnerDim = innerDim;
        ColsB = colsB;
        ElementWidth = elementWidth;
        AccumulatorWidth = accumulatorWidth;
        Signed = signed;
        DomainName = domain;

        ScheduleReport = new MatrixScheduleReport(
            RowsA: rowsA,
            InnerDim: innerDim,
            ColsB: colsB,
            ElementWidth: elementWidth,
            AccumulatorWidth: accumulatorWidth,
            Signed: signed,
            CyclesPerOutputElement: innerDim,
            TotalComputeCycles: rowsA * colsB * innerDim,
            MemoryDepthA: rowsA * innerDim,
            MemoryDepthB: innerDim * colsB,
            MemoryDepthC: rowsA * colsB);
    }

    private static int AddrWidth(int depth) =>
        depth <= 1 ? 1 : (int)((BigInteger)(depth - 1)).GetBitLength();

    private static Signature BuildSignature(
        int rowsA,
        int innerDim,
        int colsB,
        int elementWidth,
        int accumulatorWidth,
        bool signed)
    {
        if (rowsA is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(rowsA));
        if (innerDim is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(innerDim));
        if (colsB is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(colsB));
        if (elementWidth is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(elementWidth));
        if (accumulatorWidth < elementWidth || accumulatorWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(accumulatorWidth));

        var elemShape = signed ? Shape.SignedOf(elementWidth) : Shape.Unsigned(elementWidth);
        var accShape = signed ? Shape.SignedOf(accumulatorWidth) : Shape.Unsigned(accumulatorWidth);

        return new Signature([
            Signature.In("start", Shape.Bit),
            Signature.In("load_a_en", Shape.Bit),
            Signature.In("load_a_addr", Shape.Unsigned(AddrWidth(rowsA * innerDim))),
            Signature.In("load_a_data", elemShape),
            Signature.In("load_b_en", Shape.Bit),
            Signature.In("load_b_addr", Shape.Unsigned(AddrWidth(innerDim * colsB))),
            Signature.In("load_b_data", elemShape),
            Signature.In("read_c_addr", Shape.Unsigned(AddrWidth(rowsA * colsB))),
            Signature.Out("read_c_data", accShape),
            Signature.Out("busy", Shape.Bit),
            Signature.Out("done", Shape.Bit)
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var elemShape = Signed ? Shape.SignedOf(ElementWidth) : Shape.Unsigned(ElementWidth);
        var accShape = Signed ? Shape.SignedOf(AccumulatorWidth) : Shape.Unsigned(AccumulatorWidth);

        int depthA = RowsA * InnerDim;
        int depthB = InnerDim * ColsB;
        int depthC = RowsA * ColsB;

        int addrWA = AddrWidth(depthA);
        int addrWB = AddrWidth(depthB);
        int addrWC = AddrWidth(depthC);

        int rowW = AddrWidth(RowsA);
        int colW = AddrWidth(ColsB);
        int kW = AddrWidth(InnerDim);

        var memA = new RtlMemory(elemShape, depthA, "mat_a");
        var memB = new RtlMemory(elemShape, depthB, "mat_b");
        var memC = new RtlMemory(accShape, depthC, "mat_c");
        m.AddMemory(memA);
        m.AddMemory(memB);
        m.AddMemory(memC);

        var wA = memA.AddWritePort(DomainName);
        var rA = memA.AddReadPort("comb");
        var wB = memB.AddWritePort(DomainName);
        var rB = memB.AddReadPort("comb");
        var wC = memC.AddWritePort(DomainName);
        var rC = memC.AddReadPort("comb");

        var state = RtlSignal.Unsigned(2, "mm_state", init: 0);
        var rowI = RtlSignal.Unsigned(rowW, "row_i", init: 0);
        var colJ = RtlSignal.Unsigned(colW, "col_j", init: 0);
        var kIdx = RtlSignal.Unsigned(kW, "k_idx", init: 0);
        var rowOffsetA = RtlSignal.Unsigned(addrWA, "row_off_a", init: 0);
        var rowOffsetC = RtlSignal.Unsigned(addrWC, "row_off_c", init: 0);
        var kOffsetB = RtlSignal.Unsigned(addrWB, "k_off_b", init: 0);
        var acc = new RtlSignal(accShape, "mm_acc", init: 0);

        // Scratchpad A/B loads are safe whenever FSM is not in Compute state (1).
        m.Comb.Drive(wA.En, LoadAEn & state.Ne(1));
        m.Comb.Drive(wA.Addr, LoadAAddr);
        m.Comb.Drive(wA.Data, LoadAData);

        m.Comb.Drive(wB.En, LoadBEn & state.Ne(1));
        m.Comb.Drive(wB.Addr, LoadBAddr);
        m.Comb.Drive(wB.Data, LoadBData);

        m.Comb.Drive(rA.Addr, (rowOffsetA + kIdx).Resize(Shape.Unsigned(addrWA)));
        m.Comb.Drive(rB.Addr, (kOffsetB + colJ).Resize(Shape.Unsigned(addrWB)));

        var prod = (rA.Data * rB.Data).Resize(accShape);
        var nextAcc = (acc + prod).Resize(accShape);

        var isLastK = kIdx.Eq(InnerDim - 1);
        var isLastCol = colJ.Eq(ColsB - 1);
        var isLastRow = rowI.Eq(RowsA - 1);

        m.Comb.Drive(wC.En, state.Eq(1) & isLastK);
        m.Comb.Drive(wC.Addr, (rowOffsetC + colJ).Resize(Shape.Unsigned(addrWC)));
        m.Comb.Drive(wC.Data, nextAcc);

        m.Comb.Drive(rC.Addr, ReadCAddr);
        m.Comb.Drive(ReadCData, rC.Data);
        m.Comb.Drive(Busy, state.Eq(1));
        m.Comb.Drive(Done, state.Eq(2));

        m.Switch(state, sw =>
        {
            sw.Case(0, () =>
            {
                m.If(Start, () =>
                {
                    dom.Next(state, 1);
                    dom.Next(rowI, 0);
                    dom.Next(colJ, 0);
                    dom.Next(kIdx, 0);
                    dom.Next(rowOffsetA, 0);
                    dom.Next(rowOffsetC, 0);
                    dom.Next(kOffsetB, 0);
                    dom.Next(acc, Const.Of(0, accShape));
                });
            });

            sw.Case(1, () =>
            {
                m.If(isLastK, () =>
                {
                    dom.Next(acc, Const.Of(0, accShape));
                    dom.Next(kIdx, 0);
                    dom.Next(kOffsetB, 0);

                    m.If(isLastCol, () =>
                    {
                        m.If(isLastRow, () =>
                        {
                            dom.Next(state, 2);
                        }).Else(() =>
                        {
                            dom.Next(colJ, 0);
                            dom.Next(rowI, (rowI + 1).Resize(Shape.Unsigned(rowW)));
                            dom.Next(rowOffsetA, (rowOffsetA + InnerDim).Resize(Shape.Unsigned(addrWA)));
                            dom.Next(rowOffsetC, (rowOffsetC + ColsB).Resize(Shape.Unsigned(addrWC)));
                        });
                    }).Else(() =>
                    {
                        dom.Next(colJ, (colJ + 1).Resize(Shape.Unsigned(colW)));
                    });
                }).Else(() =>
                {
                    dom.Next(acc, nextAcc);
                    dom.Next(kIdx, (kIdx + 1).Resize(Shape.Unsigned(kW)));
                    dom.Next(kOffsetB, (kOffsetB + ColsB).Resize(Shape.Unsigned(addrWB)));
                });
            });

            sw.Case(2, () =>
            {
                m.If(Start, () =>
                {
                    dom.Next(state, 1);
                    dom.Next(rowI, 0);
                    dom.Next(colJ, 0);
                    dom.Next(kIdx, 0);
                    dom.Next(rowOffsetA, 0);
                    dom.Next(rowOffsetC, 0);
                    dom.Next(kOffsetB, 0);
                    dom.Next(acc, Const.Of(0, accShape));
                });
            });
        });

        return m;
    }
}
