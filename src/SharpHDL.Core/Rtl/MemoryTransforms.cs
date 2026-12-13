using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

public enum ArrayReshapeMode
{
    Cyclic,
    Block
}

/// <summary>
/// Array reshaping memory (<c>#pragma HLS ARRAY_RESHAPE</c>, <c>BANK04</c>):
/// packs <see cref="Factor"/> logical elements of <see cref="ElementShape"/> into a single
/// wider <see cref="RtlMemory"/> word, trading multiple BRAM blocks for parallel element reads
/// and lane-masked writes on one physical memory.
/// </summary>
public sealed class ReshapedMemory : Component
{
    public Shape ElementShape { get; }
    public int LogicalDepth { get; }
    public int Factor { get; }
    public ArrayReshapeMode Mode { get; }
    public int PhysicalDepth { get; }
    public int PackedWidth { get; }
    public string DomainName { get; }
    public IReadOnlyList<BigInteger> InitialPackedWords { get; }

    public RtlSignal WordAddr => Port("word_addr");
    public RtlSignal RdEn => Port("rd_en");
    public RtlSignal RdWord => Port("rd_word");
    public RtlSignal RdWordComb => Port("rd_word_comb");
    public RtlSignal WrLaneEn => Port("wr_lane_en");
    public RtlSignal WrWord => Port("wr_word");

    public ReshapedMemory(
        Shape elementShape,
        int logicalDepth,
        int factor,
        ArrayReshapeMode mode = ArrayReshapeMode.Cyclic,
        IEnumerable<BigInteger>? initial = null,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(elementShape, logicalDepth, factor), prefix)
    {
        if (logicalDepth is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(logicalDepth));
        if (factor is < 2 or > 32)
            throw new ArgumentOutOfRangeException(nameof(factor), "Reshape factor must be in 2..32.");
        if ((long)elementShape.Width * factor > 4096)
            throw new ArgumentOutOfRangeException(nameof(factor), "Packed word width exceeds 4096 bits.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("ReshapedMemory requires a clocked domain.", nameof(domain));

        ElementShape = elementShape;
        LogicalDepth = logicalDepth;
        Factor = factor;
        Mode = mode;
        PhysicalDepth = (logicalDepth + factor - 1) / factor;
        PackedWidth = elementShape.Width * factor;
        DomainName = domain;

        var packed = PackInitialWords(elementShape, logicalDepth, factor, mode, initial);
        InitialPackedWords = new ReadOnlyCollection<BigInteger>(packed);
    }

    public int WordIndex(int logicalIndex)
    {
        if (logicalIndex < 0 || logicalIndex >= LogicalDepth)
            throw new ArgumentOutOfRangeException(nameof(logicalIndex));
        return Mode == ArrayReshapeMode.Cyclic
            ? logicalIndex / Factor
            : logicalIndex % PhysicalDepth;
    }

    public int LaneIndex(int logicalIndex)
    {
        if (logicalIndex < 0 || logicalIndex >= LogicalDepth)
            throw new ArgumentOutOfRangeException(nameof(logicalIndex));
        return Mode == ArrayReshapeMode.Cyclic
            ? logicalIndex % Factor
            : logicalIndex / PhysicalDepth;
    }

    public static BigInteger[] PackInitialWords(
        Shape elementShape,
        int logicalDepth,
        int factor,
        ArrayReshapeMode mode,
        IEnumerable<BigInteger>? initial)
    {
        int physDepth = (logicalDepth + factor - 1) / factor;
        var words = new BigInteger[physDepth];
        if (initial is null) return words;

        int elemW = elementShape.Width;
        int k = 0;
        foreach (var raw in initial)
        {
            if (k >= logicalDepth)
                throw new ArgumentException("Initial elements exceed LogicalDepth.", nameof(initial));
            var bits = elementShape.NormalizeBits(raw);
            int wIdx = mode == ArrayReshapeMode.Cyclic ? k / factor : k % physDepth;
            int lane = mode == ArrayReshapeMode.Cyclic ? k % factor : k / physDepth;
            words[wIdx] |= bits << (lane * elemW);
            k++;
        }
        return words;
    }

    private static Signature BuildSignature(Shape elementShape, int logicalDepth, int factor)
    {
        int physDepth = (logicalDepth + factor - 1) / factor;
        int addrW = physDepth <= 1 ? 1 : (int)((BigInteger)(physDepth - 1)).GetBitLength();
        int packedW = elementShape.Width * factor;
        return new Signature([
            Signature.In("word_addr", Shape.Unsigned(addrW)),
            Signature.In("rd_en", Shape.Bit),
            Signature.Out("rd_word", Shape.Unsigned(packedW)),
            Signature.Out("rd_word_comb", Shape.Unsigned(packedW)),
            Signature.In("wr_lane_en", Shape.Unsigned(factor)),
            Signature.In("wr_word", Shape.Unsigned(packedW))
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);
        int elemW = ElementShape.Width;

        var mem = new RtlMemory(Shape.Unsigned(PackedWidth), PhysicalDepth, "reshaped_mem", InitialPackedWords);
        var rp = mem.AddReadPort("comb");
        var wp = mem.AddWritePort(DomainName);
        m.AddMemory(mem);

        var rdWordReg = RtlSignal.Unsigned(PackedWidth, "rd_word_reg");

        m.Comb.Drive(rp.Addr, WordAddr);
        m.Comb.Drive(RdWordComb, rp.Data);
        m.Comb.Drive(RdWord, rdWordReg);
        m.If(RdEn, () => dom.Next(rdWordReg, rp.Data));

        var mergedLanes = new Value[Factor];
        for (int lane = 0; lane < Factor; lane++)
        {
            int lo = lane * elemW;
            int hi = lo + elemW;
            mergedLanes[lane] = Value.Mux(WrLaneEn[lane], WrWord[lo..hi], rp.Data[lo..hi]);
        }

        m.Comb.Drive(wp.Addr, WordAddr);
        m.Comb.Drive(wp.Data, Value.Cat(mergedLanes));
        m.Comb.Drive(wp.En, WrLaneEn.Any());

        return m;
    }
}

/// <summary>Cycle-independent 2D sliding-window reference oracle for <see cref="StencilLineBuffer2D"/>.</summary>
public static class StencilReference
{
    public static List<(int Row, int Col, BigInteger PackedWindow)> ComputeWindows(
        BigInteger[,] image,
        int windowRows,
        int windowCols,
        Shape elementShape)
    {
        ArgumentNullException.ThrowIfNull(image);
        int h = image.GetLength(0);
        int w = image.GetLength(1);
        if (windowRows < 1 || windowCols < 1 || h < windowRows || w < windowCols)
            throw new ArgumentOutOfRangeException(nameof(windowRows));

        int elemW = elementShape.Width;
        var results = new List<(int, int, BigInteger)>();
        for (int wy = 0; wy <= h - windowRows; wy++)
        {
            for (int wx = 0; wx <= w - windowCols; wx++)
            {
                BigInteger packed = BigInteger.Zero;
                int bitOffset = 0;
                for (int r = 0; r < windowRows; r++)
                {
                    for (int c = 0; c < windowCols; c++)
                    {
                        var val = elementShape.NormalizeBits(image[wy + r, wx + c]);
                        packed |= val << bitOffset;
                        bitOffset += elemW;
                    }
                }
                results.Add((wy, wx, packed));
            }
        }
        return results;
    }
}

/// <summary>
/// Streaming 2D stencil line-buffer generator (<c>#pragma HLS ARRAY_STENCIL</c>):
/// buffers <c>WindowRows - 1</c> prior image rows in <see cref="RtlMemory"/> line buffers
/// and emits one packed <c>WindowRows x WindowCols</c> register window per accepted pixel at <c>II = 1</c>
/// with full downstream backpressure preservation.
/// </summary>
public sealed class StencilLineBuffer2D : Component
{
    public int ImageWidth { get; }
    public int ImageHeight { get; }
    public int WindowRows { get; }
    public int WindowCols { get; }
    public Shape ElementShape { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");
    public RtlSignal OutRow => Port("out_row");
    public RtlSignal OutCol => Port("out_col");

    public StencilLineBuffer2D(
        int imageWidth,
        int imageHeight,
        int windowRows = 3,
        int windowCols = 3,
        Shape? elementShape = null,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(imageWidth, imageHeight, windowRows, windowCols, elementShape ?? Shape.Unsigned(8)), prefix)
    {
        var shape = elementShape ?? Shape.Unsigned(8);
        if (windowRows is < 1 or > 7 || windowCols is < 1 or > 7)
            throw new ArgumentOutOfRangeException(nameof(windowRows), "Stencil window dimensions must be in 1..7.");
        if (imageWidth < windowCols || imageWidth > 4096)
            throw new ArgumentOutOfRangeException(nameof(imageWidth));
        if (imageHeight < windowRows || imageHeight > 4096)
            throw new ArgumentOutOfRangeException(nameof(imageHeight));
        if ((long)windowRows * windowCols * shape.Width > 4096)
            throw new ArgumentOutOfRangeException(nameof(windowRows), "Packed stencil window exceeds 4096 bits.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("StencilLineBuffer2D requires a clocked domain.", nameof(domain));

        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        WindowRows = windowRows;
        WindowCols = windowCols;
        ElementShape = shape;
        DomainName = domain;
    }

    private static Signature BuildSignature(int w, int h, int wr, int wc, Shape elemShape)
    {
        int outW = wr * wc * elemShape.Width;
        return new Signature([
            Signature.In("in", StreamSignature.Of(elemShape)),
            Signature.Out("out", StreamSignature.Unsigned(outW)),
            Signature.Out("out_row", Shape.Range(h)),
            Signature.Out("out_col", Shape.Range(w))
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        int colW = Shape.Range(ImageWidth).Width;
        int rowW = Shape.Range(ImageHeight).Width;
        var colShape = Shape.Unsigned(colW);
        var rowShape = Shape.Unsigned(rowW);

        var col = RtlSignal.Unsigned(colW, "stencil_col");
        var row = RtlSignal.Unsigned(rowW, "stencil_row");
        var outValidReg = RtlSignal.Bit("stencil_out_valid");
        var outRowReg = RtlSignal.Unsigned(rowW, "stencil_out_row");
        var outColReg = RtlSignal.Unsigned(colW, "stencil_out_col");

        var inValid = Input.Signal("valid");
        var inPayload = Input.Signal("payload");
        var inReady = Input.Signal("ready");
        var outValid = Output.Signal("valid");
        var outPayload = Output.Signal("payload");
        var outReady = Output.Signal("ready");

        var readyExpr = ~outValidReg | outReady;
        var inAccept = inValid & readyExpr;
        m.Comb.Drive(inReady, readyExpr);
        m.Comb.Drive(outValid, outValidReg);
        m.Comb.Drive(OutRow, outRowReg);
        m.Comb.Drive(OutCol, outColReg);

        // Allocate WindowRows - 1 line buffers (lb[0] holds row-1, lb[k] holds row-1-k).
        int numLb = WindowRows - 1;
        var lbReadData = new RtlSignal[numLb];
        for (int k = 0; k < numLb; k++)
        {
            var mem = new RtlMemory(ElementShape, ImageWidth, $"linebuf_{k}");
            var rp = mem.AddReadPort("comb");
            var wp = mem.AddWritePort(DomainName);
            m.AddMemory(mem);

            m.Comb.Drive(rp.Addr, col);
            m.Comb.Drive(wp.Addr, col);
            m.Comb.Drive(wp.En, inAccept);
            Value wData = k == 0 ? inPayload : lbReadData[k - 1];
            m.Comb.Drive(wp.Data, wData);
            lbReadData[k] = rp.Data;
        }

        // Sliding register window win[r, c]: r=0 is top/oldest row, r=WindowRows-1 is bottom/newest row.
        var win = new RtlSignal[WindowRows, WindowCols];
        var packedParts = new Value[WindowRows * WindowCols];
        int pIdx = 0;
        for (int r = 0; r < WindowRows; r++)
        {
            for (int c = 0; c < WindowCols; c++)
            {
                win[r, c] = new RtlSignal(ElementShape, $"win_r{r}_c{c}");
                packedParts[pIdx++] = win[r, c].AsUnsigned();
            }
        }
        m.Comb.Drive(outPayload, Value.Cat(packedParts));

        var windowReady = row.Ge(WindowRows - 1) & col.Ge(WindowCols - 1);

        m.If(inAccept, () =>
        {
            for (int r = 0; r < WindowRows; r++)
            {
                for (int c = 0; c < WindowCols - 1; c++)
                    dom.Next(win[r, c], win[r, c + 1]);

                Value incomingCol = r == WindowRows - 1
                    ? inPayload
                    : lbReadData[WindowRows - 2 - r];
                dom.Next(win[r, WindowCols - 1], incomingCol);
            }

            m.If(col.Eq(ImageWidth - 1), () =>
            {
                dom.Next(col, 0);
                m.If(row.Eq(ImageHeight - 1), () => dom.Next(row, 0))
                 .Else(() => dom.Next(row, (row + 1).Resize(rowShape)));
            }).Else(() =>
            {
                dom.Next(col, (col + 1).Resize(colShape));
            });

            dom.Next(outValidReg, windowReady);
            m.If(windowReady, () =>
            {
                dom.Next(outRowReg, (row - (WindowRows - 1)).Resize(rowShape));
                dom.Next(outColReg, (col - (WindowCols - 1)).Resize(colShape));
            });
        }).Elif(outValidReg & outReady, () =>
        {
            dom.Next(outValidReg, 0);
        });

        return m;
    }
}
