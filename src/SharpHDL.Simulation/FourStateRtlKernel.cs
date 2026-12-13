using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>
/// Policy controlling behavior when <c>fourState: true</c> encounters signals or memory words wider than 64 bits.
/// </summary>
public enum FourStateWidthPolicy
{
    /// <summary>Explicitly reject designs containing &gt;64-bit signals or memory words.</summary>
    RejectOver64,
    /// <summary>Fall back to arbitrary-width <see cref="FourStateBigWord"/> 4-state execution.</summary>
    ArbitraryWidthFallback
}

/// <summary>
/// Dual/quad-rail 4-state (<c>0/1/X/Z</c>) bit-vector up to 64 bits matching IEEE 1364 / IEEE 1800.
/// <list type="bullet">
///   <item><c>UnknownMask[i] == 1</c> =&gt; bit <c>i</c> is <c>X</c></item>
///   <item><c>HighZMask[i] == 1</c> (and <c>UnknownMask[i] == 0</c>) =&gt; bit <c>i</c> is <c>Z</c></item>
///   <item>Otherwise bit <c>i</c> is known <c>0</c> or <c>1</c> per <see cref="Value"/></item>
/// </list>
/// Canonical invariant: <c>Value &amp; (UnknownMask | HighZMask) == 0</c> and <c>UnknownMask &amp; HighZMask == 0</c>.
/// </summary>
public readonly record struct FourStateWord
{
    public ulong Value { get; }
    public ulong UnknownMask { get; }
    public ulong HighZMask { get; }

    public bool HasUnknown => UnknownMask != 0;
    public bool HasHighZ => HighZMask != 0;
    public bool HasUnknownOrHighZ => (UnknownMask | HighZMask) != 0;

    public FourStateWord(ulong value, ulong unknownMask, int width = 64, ulong highZMask = 0UL)
    {
        if (width is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(width), "FourStateWord width must be in 1..64.");
        ulong mask = MaskOf(width);
        ulong x = unknownMask & mask;
        ulong z = (highZMask & mask) & ~x;
        Value = (value & mask) & ~(x | z);
        UnknownMask = x;
        HighZMask = z;
    }

    public static FourStateWord Known(ulong value, int width) => new(value, 0UL, width, 0UL);
    public static FourStateWord AllUnknown(int width) => new(0UL, MaskOf(width), width, 0UL);
    public static FourStateWord HighZ(int width) => new(0UL, 0UL, width, MaskOf(width));

    public static FourStateWord Parse(string bits)
    {
        if (string.IsNullOrWhiteSpace(bits))
            throw new ArgumentException("4-state bit literal cannot be empty.", nameof(bits));

        var cleaned = bits.Replace("_", "", StringComparison.Ordinal).Trim();
        if (cleaned.Length is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(bits), "FourStateWord literal width must be in 1..64.");

        ulong v = 0, x = 0, z = 0;
        int w = cleaned.Length;
        for (int i = 0; i < w; i++)
        {
            int bitPos = w - 1 - i;
            ulong b = 1UL << bitPos;
            switch (char.ToLowerInvariant(cleaned[i]))
            {
                case '0': break;
                case '1': v |= b; break;
                case 'x': x |= b; break;
                case 'z': z |= b; break;
                default:
                    throw new FormatException($"Invalid 4-state logic character '{cleaned[i]}' in '{bits}'.");
            }
        }
        return new FourStateWord(v, x, w, z);
    }

    public string FormatBinary(int width)
    {
        var chars = new char[width];
        for (int i = 0; i < width; i++)
        {
            bool isX = ((UnknownMask >> i) & 1UL) != 0;
            bool isZ = ((HighZMask >> i) & 1UL) != 0;
            bool is1 = ((Value >> i) & 1UL) != 0;
            chars[width - 1 - i] = isX ? 'x' : (isZ ? 'z' : (is1 ? '1' : '0'));
        }
        return new string(chars);
    }

    public string FormatVerilog(int width) => $"{width}'b{FormatBinary(width)}";

    internal static ulong MaskOf(int width) => width >= 64 ? ulong.MaxValue : (1UL << width) - 1UL;
}

/// <summary>
/// Arbitrary-width 4-state (<c>0/1/X/Z</c>) bit-vector using <see cref="BigInteger"/> bit-planes.
/// </summary>
public readonly record struct FourStateBigWord
{
    public BigInteger Value { get; }
    public BigInteger UnknownMask { get; }
    public BigInteger HighZMask { get; }
    public int Width { get; }

    public bool HasUnknown => !UnknownMask.IsZero;
    public bool HasHighZ => !HighZMask.IsZero;
    public bool HasUnknownOrHighZ => !(UnknownMask | HighZMask).IsZero;

    public FourStateBigWord(BigInteger value, BigInteger unknownMask, int width, BigInteger? highZMask = null)
    {
        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width));
        BigInteger mask = MaskOf(width);
        BigInteger x = unknownMask & mask;
        BigInteger z = ((highZMask ?? BigInteger.Zero) & mask) & ~x;
        Value = (value & mask) & ~(x | z);
        UnknownMask = x;
        HighZMask = z;
        Width = width;
    }

    public static FourStateBigWord Known(BigInteger value, int width) => new(value, BigInteger.Zero, width, BigInteger.Zero);
    public static FourStateBigWord AllUnknown(int width) => new(BigInteger.Zero, MaskOf(width), width, BigInteger.Zero);
    public static FourStateBigWord HighZ(int width) => new(BigInteger.Zero, BigInteger.Zero, width, MaskOf(width));

    public static FourStateBigWord FromWord(FourStateWord w, int width) =>
        new(w.Value, w.UnknownMask, width, w.HighZMask);

    public FourStateWord ToWord64()
    {
        if (Width > 64)
            throw new InvalidOperationException($"Cannot narrow {Width}-bit FourStateBigWord to 64-bit FourStateWord without explicit slice.");
        ulong mask = FourStateWord.MaskOf(Width);
        return new FourStateWord((ulong)(Value & mask), (ulong)(UnknownMask & mask), Width, (ulong)(HighZMask & mask));
    }

    public static FourStateBigWord Parse(string bits)
    {
        if (string.IsNullOrWhiteSpace(bits))
            throw new ArgumentException("4-state bit literal cannot be empty.", nameof(bits));
        var cleaned = bits.Replace("_", "", StringComparison.Ordinal).Trim();
        int w = cleaned.Length;
        BigInteger v = BigInteger.Zero, x = BigInteger.Zero, z = BigInteger.Zero;
        for (int i = 0; i < w; i++)
        {
            int bitPos = w - 1 - i;
            BigInteger b = BigInteger.One << bitPos;
            switch (char.ToLowerInvariant(cleaned[i]))
            {
                case '0': break;
                case '1': v |= b; break;
                case 'x': x |= b; break;
                case 'z': z |= b; break;
                default:
                    throw new FormatException($"Invalid 4-state logic character '{cleaned[i]}' in '{bits}'.");
            }
        }
        return new FourStateBigWord(v, x, w, z);
    }

    public string FormatBinary()
    {
        var chars = new char[Width];
        for (int i = 0; i < Width; i++)
        {
            bool isX = !((UnknownMask >> i) & 1).IsZero;
            bool isZ = !((HighZMask >> i) & 1).IsZero;
            bool is1 = !((Value >> i) & 1).IsZero;
            chars[Width - 1 - i] = isX ? 'x' : (isZ ? 'z' : (is1 ? '1' : '0'));
        }
        return new string(chars);
    }

    public string FormatVerilog() => $"{Width}'b{FormatBinary()}";

    internal static BigInteger MaskOf(int width) => (BigInteger.One << width) - 1;
}

/// <summary>
/// IEEE 1364 / IEEE 1800 4-state (<c>0/1/X/Z</c>) combinational operators and wire resolution functions (up to 64 bits).
/// </summary>
public static class FourStateOps
{
    public static FourStateWord Not(FourStateWord a, int width) =>
        new(~a.Value, a.UnknownMask | a.HighZMask, width);

    public static FourStateWord And(FourStateWord a, FourStateWord b, int width)
    {
        ulong m = FourStateWord.MaskOf(width);
        ulong aEffX = a.UnknownMask | a.HighZMask;
        ulong bEffX = b.UnknownMask | b.HighZMask;
        ulong val = a.Value & b.Value;
        ulong aNotKnown0 = a.Value | aEffX;
        ulong bNotKnown0 = b.Value | bEffX;
        ulong x = (aNotKnown0 & bNotKnown0) & ~val;
        return new FourStateWord(val, x & m, width);
    }

    public static FourStateWord Or(FourStateWord a, FourStateWord b, int width)
    {
        ulong m = FourStateWord.MaskOf(width);
        ulong val = a.Value | b.Value;
        ulong x = (a.UnknownMask | a.HighZMask | b.UnknownMask | b.HighZMask) & ~val;
        return new FourStateWord(val, x & m, width);
    }

    public static FourStateWord Xor(FourStateWord a, FourStateWord b, int width) =>
        new(a.Value ^ b.Value, a.UnknownMask | a.HighZMask | b.UnknownMask | b.HighZMask, width);

    public static FourStateWord Mux(FourStateWord cond, FourStateWord whenTrue, FourStateWord whenFalse, int width)
    {
        if (cond.Value != 0)
            return new FourStateWord(whenTrue.Value, whenTrue.UnknownMask, width, whenTrue.HighZMask);
        if (!cond.HasUnknownOrHighZ)
            return new FourStateWord(whenFalse.Value, whenFalse.UnknownMask, width, whenFalse.HighZMask);

        ulong tEffX = whenTrue.UnknownMask | whenTrue.HighZMask;
        ulong fEffX = whenFalse.UnknownMask | whenFalse.HighZMask;
        ulong x = tEffX | fEffX | (whenTrue.Value ^ whenFalse.Value);
        ulong v = whenTrue.Value & whenFalse.Value;
        return new FourStateWord(v, x, width);
    }

    /// <summary>IEEE 1364 <c>wire</c> resolution function across two 4-state drivers.</summary>
    public static FourStateWord ResolveWire(FourStateWord a, FourStateWord b, int width)
    {
        ulong m = FourStateWord.MaskOf(width);
        ulong a1 = a.Value & m;
        ulong b1 = b.Value & m;
        ulong aZ = a.HighZMask & m;
        ulong bZ = b.HighZMask & m;
        ulong a0 = (~a.Value & ~a.UnknownMask & ~a.HighZMask) & m;
        ulong b0 = (~b.Value & ~b.UnknownMask & ~b.HighZMask) & m;

        ulong res1 = (a1 & (b1 | bZ)) | (b1 & aZ);
        ulong res0 = (a0 & (b0 | bZ)) | (b0 & aZ);
        ulong resZ = aZ & bZ;
        ulong resX = (~(res1 | res0 | resZ)) & m;
        return new FourStateWord(res1, resX, width, resZ);
    }

    public static FourStateWord ResolveMany(ReadOnlySpan<FourStateWord> drivers, int width)
    {
        var acc = FourStateWord.HighZ(width);
        for (int i = 0; i < drivers.Length; i++)
            acc = ResolveWire(acc, drivers[i], width);
        return acc;
    }

    public static FourStateWord ResolveTri0(ReadOnlySpan<FourStateWord> drivers, int width)
    {
        var w = ResolveMany(drivers, width);
        return new FourStateWord(w.Value, w.UnknownMask, width, 0UL);
    }

    public static FourStateWord ResolveTri1(ReadOnlySpan<FourStateWord> drivers, int width)
    {
        var w = ResolveMany(drivers, width);
        return new FourStateWord(w.Value | w.HighZMask, w.UnknownMask, width, 0UL);
    }

    public static FourStateWord TriStateBuffer(FourStateWord enable, FourStateWord data, int width)
    {
        if (enable.HasUnknownOrHighZ) return FourStateWord.AllUnknown(width);
        if (enable.Value == 0) return FourStateWord.HighZ(width);
        return new FourStateWord(data.Value, data.UnknownMask, width, data.HighZMask);
    }

    public static FourStateWord Slice(FourStateWord src, int start, int width) =>
        new(src.Value >> start, src.UnknownMask >> start, width, src.HighZMask >> start);

    public static FourStateWord Resize(FourStateWord src, int srcWidth, bool srcSigned, int dstWidth)
    {
        if (dstWidth <= srcWidth)
            return new FourStateWord(src.Value, src.UnknownMask, dstWidth, src.HighZMask);
        if (!srcSigned)
            return new FourStateWord(src.Value, src.UnknownMask, dstWidth, src.HighZMask);

        ulong signBitX = (src.UnknownMask >> (srcWidth - 1)) & 1UL;
        ulong signBitZ = (src.HighZMask >> (srcWidth - 1)) & 1UL;
        ulong signBitV = (src.Value >> (srcWidth - 1)) & 1UL;
        ulong extMask = FourStateWord.MaskOf(dstWidth) & ~FourStateWord.MaskOf(srcWidth);
        ulong dstV = src.Value | (signBitV != 0 && signBitX == 0 && signBitZ == 0 ? extMask : 0UL);
        ulong dstX = src.UnknownMask | (signBitX != 0 ? extMask : 0UL);
        ulong dstZ = src.HighZMask | (signBitZ != 0 ? extMask : 0UL);
        return new FourStateWord(dstV, dstX, dstWidth, dstZ);
    }

    public static FourStateWord ReduceAny(FourStateWord a)
    {
        if (a.Value != 0) return FourStateWord.Known(1UL, 1);
        if (a.HasUnknownOrHighZ) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known(0UL, 1);
    }

    public static FourStateWord ReduceAll(FourStateWord a, int srcWidth)
    {
        ulong m = FourStateWord.MaskOf(srcWidth);
        ulong effX = a.UnknownMask | a.HighZMask;
        ulong knownZero = (~a.Value & ~effX) & m;
        if (knownZero != 0) return FourStateWord.Known(0UL, 1);
        if ((effX & m) != 0) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known(1UL, 1);
    }

    public static FourStateWord ReduceXor(FourStateWord a)
    {
        if (a.HasUnknownOrHighZ) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known((ulong)(BitOperations.PopCount(a.Value) & 1), 1);
    }

    public static FourStateWord Binary(BinaryOp op, FourStateWord l, Shape lShape, FourStateWord r, Shape rShape, int resultWidth)
    {
        switch (op)
        {
            case BinaryOp.And: return And(l, r, resultWidth);
            case BinaryOp.Or: return Or(l, r, resultWidth);
            case BinaryOp.Xor: return Xor(l, r, resultWidth);
        }

        if (op is BinaryOp.Eq or BinaryOp.Ne)
        {
            ulong lEffX = l.UnknownMask | l.HighZMask;
            ulong rEffX = r.UnknownMask | r.HighZMask;
            ulong knownBoth = ~(lEffX | rEffX) & FourStateWord.MaskOf(Math.Max(lShape.Width, rShape.Width));
            if (((l.Value ^ r.Value) & knownBoth) != 0)
                return FourStateWord.Known(op == BinaryOp.Ne ? 1UL : 0UL, 1);
            if (l.HasUnknownOrHighZ || r.HasUnknownOrHighZ)
                return FourStateWord.AllUnknown(1);
            bool eq = lShape.Signed || rShape.Signed
                ? SignExtend(l.Value, lShape.Width) == SignExtend(r.Value, rShape.Width)
                : l.Value == r.Value;
            return FourStateWord.Known((op == BinaryOp.Eq ? eq : !eq) ? 1UL : 0UL, 1);
        }

        if (l.HasUnknownOrHighZ || r.HasUnknownOrHighZ)
            return FourStateWord.AllUnknown(resultWidth);

        bool signed = lShape.Signed || rShape.Signed;
        ulong res = op switch
        {
            BinaryOp.Add => l.Value + r.Value,
            BinaryOp.Sub => l.Value - r.Value,
            BinaryOp.Mul => signed
                ? unchecked((ulong)(SignExtend(l.Value, lShape.Width) * SignExtend(r.Value, rShape.Width)))
                : l.Value * r.Value,
            BinaryOp.Shl => r.Value < 64 ? l.Value << (int)r.Value : 0UL,
            BinaryOp.Shr => lShape.Signed
                ? unchecked((ulong)(SignExtend(l.Value, lShape.Width) >> (int)Math.Min(r.Value, (ulong)(lShape.Width - 1))))
                : (r.Value < (ulong)lShape.Width ? l.Value >> (int)r.Value : 0UL),
            BinaryOp.Lt => (signed ? SignExtend(l.Value, lShape.Width) < SignExtend(r.Value, rShape.Width) : l.Value < r.Value) ? 1UL : 0UL,
            BinaryOp.Le => (signed ? SignExtend(l.Value, lShape.Width) <= SignExtend(r.Value, rShape.Width) : l.Value <= r.Value) ? 1UL : 0UL,
            BinaryOp.Gt => (signed ? SignExtend(l.Value, lShape.Width) > SignExtend(r.Value, rShape.Width) : l.Value > r.Value) ? 1UL : 0UL,
            BinaryOp.Ge => (signed ? SignExtend(l.Value, lShape.Width) >= SignExtend(r.Value, rShape.Width) : l.Value >= r.Value) ? 1UL : 0UL,
            _ => throw new NotSupportedException($"Unsupported binary op {op}")
        };
        return FourStateWord.Known(res, resultWidth);
    }

    internal static long SignExtend(ulong raw, int width)
    {
        if (width >= 64) return unchecked((long)raw);
        int shift = 64 - width;
        return (unchecked((long)raw) << shift) >> shift;
    }
}

/// <summary>
/// Arbitrary-width IEEE 1364 / IEEE 1800 4-state (<c>0/1/X/Z</c>) operators and wire resolution functions.
/// </summary>
public static class FourStateBigOps
{
    public static FourStateBigWord Not(FourStateBigWord a, int width) =>
        new(~a.Value, a.UnknownMask | a.HighZMask, width);

    public static FourStateBigWord And(FourStateBigWord a, FourStateBigWord b, int width)
    {
        BigInteger m = FourStateBigWord.MaskOf(width);
        BigInteger aEffX = a.UnknownMask | a.HighZMask;
        BigInteger bEffX = b.UnknownMask | b.HighZMask;
        BigInteger val = a.Value & b.Value;
        BigInteger aNotKnown0 = a.Value | aEffX;
        BigInteger bNotKnown0 = b.Value | bEffX;
        BigInteger x = (aNotKnown0 & bNotKnown0) & ~val;
        return new FourStateBigWord(val, x & m, width);
    }

    public static FourStateBigWord Or(FourStateBigWord a, FourStateBigWord b, int width)
    {
        BigInteger m = FourStateBigWord.MaskOf(width);
        BigInteger val = a.Value | b.Value;
        BigInteger x = (a.UnknownMask | a.HighZMask | b.UnknownMask | b.HighZMask) & ~val;
        return new FourStateBigWord(val, x & m, width);
    }

    public static FourStateBigWord Xor(FourStateBigWord a, FourStateBigWord b, int width) =>
        new(a.Value ^ b.Value, a.UnknownMask | a.HighZMask | b.UnknownMask | b.HighZMask, width);

    public static FourStateBigWord Mux(FourStateBigWord cond, FourStateBigWord whenTrue, FourStateBigWord whenFalse, int width)
    {
        if (!cond.Value.IsZero)
            return new FourStateBigWord(whenTrue.Value, whenTrue.UnknownMask, width, whenTrue.HighZMask);
        if (!cond.HasUnknownOrHighZ)
            return new FourStateBigWord(whenFalse.Value, whenFalse.UnknownMask, width, whenFalse.HighZMask);

        BigInteger tEffX = whenTrue.UnknownMask | whenTrue.HighZMask;
        BigInteger fEffX = whenFalse.UnknownMask | whenFalse.HighZMask;
        BigInteger x = tEffX | fEffX | (whenTrue.Value ^ whenFalse.Value);
        BigInteger v = whenTrue.Value & whenFalse.Value;
        return new FourStateBigWord(v, x, width);
    }

    public static FourStateBigWord ResolveWire(FourStateBigWord a, FourStateBigWord b, int width)
    {
        BigInteger m = FourStateBigWord.MaskOf(width);
        BigInteger a1 = a.Value & m;
        BigInteger b1 = b.Value & m;
        BigInteger aZ = a.HighZMask & m;
        BigInteger bZ = b.HighZMask & m;
        BigInteger a0 = (~a.Value & ~a.UnknownMask & ~a.HighZMask) & m;
        BigInteger b0 = (~b.Value & ~b.UnknownMask & ~b.HighZMask) & m;

        BigInteger res1 = (a1 & (b1 | bZ)) | (b1 & aZ);
        BigInteger res0 = (a0 & (b0 | bZ)) | (b0 & aZ);
        BigInteger resZ = aZ & bZ;
        BigInteger resX = (~(res1 | res0 | resZ)) & m;
        return new FourStateBigWord(res1, resX, width, resZ);
    }

    public static FourStateBigWord ResolveMany(ReadOnlySpan<FourStateBigWord> drivers, int width)
    {
        var acc = FourStateBigWord.HighZ(width);
        for (int i = 0; i < drivers.Length; i++)
            acc = ResolveWire(acc, drivers[i], width);
        return acc;
    }

    public static FourStateBigWord ResolveTri0(ReadOnlySpan<FourStateBigWord> drivers, int width)
    {
        var w = ResolveMany(drivers, width);
        return new FourStateBigWord(w.Value, w.UnknownMask, width, BigInteger.Zero);
    }

    public static FourStateBigWord ResolveTri1(ReadOnlySpan<FourStateBigWord> drivers, int width)
    {
        var w = ResolveMany(drivers, width);
        return new FourStateBigWord(w.Value | w.HighZMask, w.UnknownMask, width, BigInteger.Zero);
    }

    public static FourStateBigWord TriStateBuffer(FourStateBigWord enable, FourStateBigWord data, int width)
    {
        if (enable.HasUnknownOrHighZ) return FourStateBigWord.AllUnknown(width);
        if (enable.Value.IsZero) return FourStateBigWord.HighZ(width);
        return new FourStateBigWord(data.Value, data.UnknownMask, width, data.HighZMask);
    }

    public static FourStateBigWord Slice(FourStateBigWord src, int start, int width) =>
        new(src.Value >> start, src.UnknownMask >> start, width, src.HighZMask >> start);

    public static FourStateBigWord Resize(FourStateBigWord src, int srcWidth, bool srcSigned, int dstWidth)
    {
        if (dstWidth <= srcWidth || !srcSigned)
            return new FourStateBigWord(src.Value, src.UnknownMask, dstWidth, src.HighZMask);

        bool signBitX = !((src.UnknownMask >> (srcWidth - 1)) & 1).IsZero;
        bool signBitZ = !((src.HighZMask >> (srcWidth - 1)) & 1).IsZero;
        bool signBitV = !((src.Value >> (srcWidth - 1)) & 1).IsZero;
        BigInteger extMask = FourStateBigWord.MaskOf(dstWidth) & ~FourStateBigWord.MaskOf(srcWidth);
        BigInteger dstV = src.Value | (signBitV && !signBitX && !signBitZ ? extMask : BigInteger.Zero);
        BigInteger dstX = src.UnknownMask | (signBitX ? extMask : BigInteger.Zero);
        BigInteger dstZ = src.HighZMask | (signBitZ ? extMask : BigInteger.Zero);
        return new FourStateBigWord(dstV, dstX, dstWidth, dstZ);
    }

    public static FourStateBigWord ReduceAny(FourStateBigWord a)
    {
        if (!a.Value.IsZero) return FourStateBigWord.Known(BigInteger.One, 1);
        if (a.HasUnknownOrHighZ) return FourStateBigWord.AllUnknown(1);
        return FourStateBigWord.Known(BigInteger.Zero, 1);
    }

    public static FourStateBigWord ReduceAll(FourStateBigWord a, int srcWidth)
    {
        BigInteger m = FourStateBigWord.MaskOf(srcWidth);
        BigInteger effX = a.UnknownMask | a.HighZMask;
        BigInteger knownZero = (~a.Value & ~effX) & m;
        if (!knownZero.IsZero) return FourStateBigWord.Known(BigInteger.Zero, 1);
        if (!(effX & m).IsZero) return FourStateBigWord.AllUnknown(1);
        return FourStateBigWord.Known(BigInteger.One, 1);
    }

    public static FourStateBigWord ReduceXor(FourStateBigWord a)
    {
        if (a.HasUnknownOrHighZ) return FourStateBigWord.AllUnknown(1);
        BigInteger v = a.Value;
        bool odd = false;
        while (!v.IsZero)
        {
            odd = !odd;
            v &= v - 1;
        }
        return FourStateBigWord.Known(odd ? BigInteger.One : BigInteger.Zero, 1);
    }

    public static FourStateBigWord Add(FourStateBigWord l, Shape lShape, FourStateBigWord r, Shape rShape, int resultWidth) =>
        Binary(BinaryOp.Add, l, lShape, r, rShape, resultWidth);

    public static FourStateBigWord Sub(FourStateBigWord l, Shape lShape, FourStateBigWord r, Shape rShape, int resultWidth) =>
        Binary(BinaryOp.Sub, l, lShape, r, rShape, resultWidth);

    public static FourStateBigWord Binary(BinaryOp op, FourStateBigWord l, Shape lShape, FourStateBigWord r, Shape rShape, int resultWidth)
    {
        switch (op)
        {
            case BinaryOp.And: return And(l, r, resultWidth);
            case BinaryOp.Or: return Or(l, r, resultWidth);
            case BinaryOp.Xor: return Xor(l, r, resultWidth);
        }

        if (op is BinaryOp.Eq or BinaryOp.Ne)
        {
            BigInteger lEffX = l.UnknownMask | l.HighZMask;
            BigInteger rEffX = r.UnknownMask | r.HighZMask;
            BigInteger knownBoth = ~(lEffX | rEffX) & FourStateBigWord.MaskOf(Math.Max(lShape.Width, rShape.Width));
            if (!((l.Value ^ r.Value) & knownBoth).IsZero)
                return FourStateBigWord.Known(op == BinaryOp.Ne ? BigInteger.One : BigInteger.Zero, 1);
            if (l.HasUnknownOrHighZ || r.HasUnknownOrHighZ)
                return FourStateBigWord.AllUnknown(1);
            BigInteger lv = lShape.Interpret(l.Value);
            BigInteger rv = rShape.Interpret(r.Value);
            bool eq = lv == rv;
            return FourStateBigWord.Known((op == BinaryOp.Eq ? eq : !eq) ? BigInteger.One : BigInteger.Zero, 1);
        }

        if (l.HasUnknownOrHighZ || r.HasUnknownOrHighZ)
            return FourStateBigWord.AllUnknown(resultWidth);

        bool signed = lShape.Signed || rShape.Signed;
        BigInteger lVal = signed ? lShape.Interpret(l.Value) : l.Value;
        BigInteger rVal = signed ? rShape.Interpret(r.Value) : r.Value;

        BigInteger res = op switch
        {
            BinaryOp.Add => l.Value + r.Value,
            BinaryOp.Sub => l.Value - r.Value,
            BinaryOp.Mul => lVal * rVal,
            BinaryOp.Shl => r.Value <= 4096 ? l.Value << (int)r.Value : BigInteger.Zero,
            BinaryOp.Shr => lShape.Signed
                ? lShape.Interpret(l.Value) >> (int)BigInteger.Min(r.Value, lShape.Width)
                : (r.Value <= 4096 ? l.Value >> (int)r.Value : BigInteger.Zero),
            BinaryOp.Lt => (lVal < rVal) ? BigInteger.One : BigInteger.Zero,
            BinaryOp.Le => (lVal <= rVal) ? BigInteger.One : BigInteger.Zero,
            BinaryOp.Gt => (lVal > rVal) ? BigInteger.One : BigInteger.Zero,
            BinaryOp.Ge => (lVal >= rVal) ? BigInteger.One : BigInteger.Zero,
            _ => throw new NotSupportedException($"Unsupported binary op {op}")
        };
        return FourStateBigWord.Known(res, resultWidth);
    }
}

/// <summary>
/// Dual/quad-rail 4-state (<c>0/1/X/Z</c>) unboxed execution kernel for <see cref="RtlDesign"/> (&lt;= 64-bit fast path).
/// </summary>
internal sealed class FourStateRtlKernel
{
    public sealed class DomainPlan
    {
        public required RtlSignal[] Registers { get; init; }
        public required int[] RegisterSlots { get; init; }
        public required Value[] NextExprs { get; init; }
        public required FourStateWord[] ResetValues { get; init; }
        public required bool[] ResetLess { get; init; }
    }

    public Dictionary<RtlSignal, int> SignalSlots { get; }
    public Dictionary<LoweredMemory, int> MemorySlots { get; }
    public IReadOnlyList<object> TopoCombSteps { get; }
    public Dictionary<string, DomainPlan> Domains { get; }
    private readonly RtlDesign design;

    private FourStateRtlKernel(
        RtlDesign design,
        Dictionary<RtlSignal, int> signalSlots,
        Dictionary<LoweredMemory, int> memSlots,
        IReadOnlyList<object> topoCombSteps,
        Dictionary<string, DomainPlan> domains)
    {
        this.design = design;
        SignalSlots = signalSlots;
        MemorySlots = memSlots;
        TopoCombSteps = topoCombSteps;
        Domains = domains;
    }

    public static FourStateRtlKernel? TryBuild(RtlDesign design, IReadOnlyList<object> topoCombSteps)
    {
        foreach (var sig in design.AllSignals)
            if (sig.Width > 64) return null;
        foreach (var mem in design.AllMemories)
            if (mem.ElementShape.Width > 64) return null;

        var signalSlots = new Dictionary<RtlSignal, int>(design.AllSignals.Count);
        int slot = 0;
        foreach (var sig in design.AllSignals)
            signalSlots[sig] = slot++;
        foreach (var dom in design.Domains.Values)
        {
            if (!signalSlots.ContainsKey(dom.Clk)) signalSlots[dom.Clk] = slot++;
            if (dom.Rst is not null && !signalSlots.ContainsKey(dom.Rst)) signalSlots[dom.Rst] = slot++;
        }

        var memSlots = new Dictionary<LoweredMemory, int>(design.AllMemories.Count);
        for (int i = 0; i < design.AllMemories.Count; i++)
            memSlots[design.AllMemories[i]] = i;

        var domainPlans = new Dictionary<string, DomainPlan>(StringComparer.Ordinal);
        foreach (var (domName, drivers) in design.AllSyncDrivers)
        {
            var regs = drivers.Keys.ToArray();
            domainPlans[domName] = new DomainPlan
            {
                Registers = regs,
                RegisterSlots = regs.Select(r => signalSlots[r]).ToArray(),
                NextExprs = regs.Select(r => drivers[r]).ToArray(),
                ResetValues = regs.Select(r => FourStateWord.Known((ulong)r.InitBits, r.Width)).ToArray(),
                ResetLess = regs.Select(r => r.ResetLess).ToArray()
            };
        }

        return new FourStateRtlKernel(design, signalSlots, memSlots, topoCombSteps, domainPlans);
    }

    public void SettleComb(FourStateWord[] state, FourStateWord[][] mems)
    {
        foreach (var step in TopoCombSteps)
        {
            if (step is RtlSignal sig)
            {
                var v = Eval(design.AllCombDrivers[sig], state);
                state[SignalSlots[sig]] = new FourStateWord(v.Value, v.UnknownMask, sig.Width, v.HighZMask);
            }
            else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
            {
                var (mem, rp) = memRead;
                var addrW = state[SignalSlots[rp.Addr]];
                if (addrW.HasUnknownOrHighZ)
                {
                    state[SignalSlots[rp.Data]] = FourStateWord.AllUnknown(mem.ElementShape.Width);
                }
                else
                {
                    int addr = (int)addrW.Value;
                    var img = mems[MemorySlots[mem]];
                    state[SignalSlots[rp.Data]] = (addr >= 0 && addr < img.Length)
                        ? img[addr]
                        : FourStateWord.Known(0UL, mem.ElementShape.Width);
                }
            }
        }
    }

    public void EvaluateDomainNext(string domainName, FourStateWord[] state, FourStateWord[] pending, bool inReset)
    {
        var plan = Domains[domainName];
        for (int i = 0; i < plan.Registers.Length; i++)
        {
            if (inReset && !plan.ResetLess[i])
                pending[i] = plan.ResetValues[i];
            else
            {
                var v = Eval(plan.NextExprs[i], state);
                pending[i] = new FourStateWord(v.Value, v.UnknownMask, plan.Registers[i].Width, v.HighZMask);
            }
        }
    }

    public FourStateWord Eval(Value value, FourStateWord[] state)
    {
        switch (value)
        {
            case Const c:
                return FourStateWord.Known((ulong)c.RawBits, c.Width);

            case RtlSignal s:
                return state[SignalSlots[s]];

            case CastValue cast:
            {
                var src = Eval(cast.Source, state);
                return new FourStateWord(src.Value, src.UnknownMask, cast.Width, src.HighZMask);
            }

            case ResizeValue r:
            {
                var src = Eval(r.Source, state);
                return FourStateOps.Resize(src, r.Source.Width, r.Source.Signed, r.Width);
            }

            case SliceValue sl:
            {
                var src = Eval(sl.Source, state);
                return FourStateOps.Slice(src, sl.Start, sl.Width);
            }

            case ConcatValue cat:
            {
                ulong accV = 0, accX = 0, accZ = 0;
                int offset = 0;
                foreach (var p in cat.Parts)
                {
                    var pw = Eval(p, state);
                    ulong m = FourStateWord.MaskOf(p.Width);
                    accV |= (pw.Value & m) << offset;
                    accX |= (pw.UnknownMask & m) << offset;
                    accZ |= (pw.HighZMask & m) << offset;
                    offset += p.Width;
                }
                return new FourStateWord(accV, accX, cat.Width, accZ);
            }

            case ReplicateValue rep:
            {
                var sw = Eval(rep.Source, state);
                ulong accV = 0, accX = 0, accZ = 0;
                int w = rep.Source.Width;
                ulong m = FourStateWord.MaskOf(w);
                for (int i = 0; i < rep.Count; i++)
                {
                    accV |= (sw.Value & m) << (i * w);
                    accX |= (sw.UnknownMask & m) << (i * w);
                    accZ |= (sw.HighZMask & m) << (i * w);
                }
                return new FourStateWord(accV, accX, rep.Width, accZ);
            }

            case UnaryValue u:
            {
                var op = Eval(u.Operand, state);
                return u.Op switch
                {
                    UnaryOp.Not => FourStateOps.Not(op, u.Width),
                    UnaryOp.Negate => op.HasUnknownOrHighZ
                        ? FourStateWord.AllUnknown(u.Width)
                        : FourStateWord.Known(unchecked((ulong)(-FourStateOps.SignExtend(op.Value, u.Operand.Width))), u.Width),
                    UnaryOp.Bool or UnaryOp.Any => FourStateOps.ReduceAny(op),
                    UnaryOp.All => FourStateOps.ReduceAll(op, u.Operand.Width),
                    UnaryOp.XorReduce => FourStateOps.ReduceXor(op),
                    _ => throw new NotSupportedException($"Unsupported unary op {u.Op}")
                };
            }

            case BinaryValue b:
            {
                var l = Eval(b.Left, state);
                var r = Eval(b.Right, state);
                return FourStateOps.Binary(b.Op, l, b.Left.Shape, r, b.Right.Shape, b.Width);
            }

            case MuxValue m:
            {
                var c = Eval(m.Condition, state);
                var t = Eval(m.WhenTrue, state);
                var f = Eval(m.WhenFalse, state);
                return FourStateOps.Mux(c, t, f, m.Width);
            }

            default:
                throw new NotSupportedException($"Unsupported RTL value {value.GetType().Name}");
        }
    }
}

/// <summary>
/// Arbitrary-width (&gt;64-bit capable) 4-state (<c>0/1/X/Z</c>) fallback kernel for <see cref="RtlDesign"/>.
/// </summary>
internal sealed class ArbitraryFourStateRtlKernel
{
    public sealed class DomainPlan
    {
        public required RtlSignal[] Registers { get; init; }
        public required int[] RegisterSlots { get; init; }
        public required Value[] NextExprs { get; init; }
        public required FourStateBigWord[] ResetValues { get; init; }
        public required bool[] ResetLess { get; init; }
    }

    public Dictionary<RtlSignal, int> SignalSlots { get; }
    public Dictionary<LoweredMemory, int> MemorySlots { get; }
    public IReadOnlyList<object> TopoCombSteps { get; }
    public Dictionary<string, DomainPlan> Domains { get; }
    private readonly RtlDesign design;

    private ArbitraryFourStateRtlKernel(
        RtlDesign design,
        Dictionary<RtlSignal, int> signalSlots,
        Dictionary<LoweredMemory, int> memSlots,
        IReadOnlyList<object> topoCombSteps,
        Dictionary<string, DomainPlan> domains)
    {
        this.design = design;
        SignalSlots = signalSlots;
        MemorySlots = memSlots;
        TopoCombSteps = topoCombSteps;
        Domains = domains;
    }

    public static ArbitraryFourStateRtlKernel Build(RtlDesign design, IReadOnlyList<object> topoCombSteps)
    {
        var signalSlots = new Dictionary<RtlSignal, int>(design.AllSignals.Count);
        int slot = 0;
        foreach (var sig in design.AllSignals)
            signalSlots[sig] = slot++;
        foreach (var dom in design.Domains.Values)
        {
            if (!signalSlots.ContainsKey(dom.Clk)) signalSlots[dom.Clk] = slot++;
            if (dom.Rst is not null && !signalSlots.ContainsKey(dom.Rst)) signalSlots[dom.Rst] = slot++;
        }

        var memSlots = new Dictionary<LoweredMemory, int>(design.AllMemories.Count);
        for (int i = 0; i < design.AllMemories.Count; i++)
            memSlots[design.AllMemories[i]] = i;

        var domainPlans = new Dictionary<string, DomainPlan>(StringComparer.Ordinal);
        foreach (var (domName, drivers) in design.AllSyncDrivers)
        {
            var regs = drivers.Keys.ToArray();
            domainPlans[domName] = new DomainPlan
            {
                Registers = regs,
                RegisterSlots = regs.Select(r => signalSlots[r]).ToArray(),
                NextExprs = regs.Select(r => drivers[r]).ToArray(),
                ResetValues = regs.Select(r => FourStateBigWord.Known(r.InitBits, r.Width)).ToArray(),
                ResetLess = regs.Select(r => r.ResetLess).ToArray()
            };
        }

        return new ArbitraryFourStateRtlKernel(design, signalSlots, memSlots, topoCombSteps, domainPlans);
    }

    public void SettleComb(FourStateBigWord[] state, FourStateBigWord[][] mems)
    {
        foreach (var step in TopoCombSteps)
        {
            if (step is RtlSignal sig)
            {
                var v = Eval(design.AllCombDrivers[sig], state);
                state[SignalSlots[sig]] = new FourStateBigWord(v.Value, v.UnknownMask, sig.Width, v.HighZMask);
            }
            else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
            {
                var (mem, rp) = memRead;
                var addrW = state[SignalSlots[rp.Addr]];
                if (addrW.HasUnknownOrHighZ)
                {
                    state[SignalSlots[rp.Data]] = FourStateBigWord.AllUnknown(mem.ElementShape.Width);
                }
                else
                {
                    var img = mems[MemorySlots[mem]];
                    state[SignalSlots[rp.Data]] = (addrW.Value >= 0 && addrW.Value < img.Length)
                        ? img[(int)addrW.Value]
                        : FourStateBigWord.Known(BigInteger.Zero, mem.ElementShape.Width);
                }
            }
        }
    }

    public void EvaluateDomainNext(string domainName, FourStateBigWord[] state, FourStateBigWord[] pending, bool inReset)
    {
        var plan = Domains[domainName];
        for (int i = 0; i < plan.Registers.Length; i++)
        {
            if (inReset && !plan.ResetLess[i])
                pending[i] = plan.ResetValues[i];
            else
            {
                var v = Eval(plan.NextExprs[i], state);
                pending[i] = new FourStateBigWord(v.Value, v.UnknownMask, plan.Registers[i].Width, v.HighZMask);
            }
        }
    }

    public FourStateBigWord Eval(Value value, FourStateBigWord[] state)
    {
        switch (value)
        {
            case Const c:
                return FourStateBigWord.Known(c.RawBits, c.Width);

            case RtlSignal s:
                return state[SignalSlots[s]];

            case CastValue cast:
            {
                var src = Eval(cast.Source, state);
                return new FourStateBigWord(src.Value, src.UnknownMask, cast.Width, src.HighZMask);
            }

            case ResizeValue r:
            {
                var src = Eval(r.Source, state);
                return FourStateBigOps.Resize(src, r.Source.Width, r.Source.Signed, r.Width);
            }

            case SliceValue sl:
            {
                var src = Eval(sl.Source, state);
                return FourStateBigOps.Slice(src, sl.Start, sl.Width);
            }

            case ConcatValue cat:
            {
                BigInteger accV = BigInteger.Zero, accX = BigInteger.Zero, accZ = BigInteger.Zero;
                int offset = 0;
                foreach (var p in cat.Parts)
                {
                    var pw = Eval(p, state);
                    BigInteger m = FourStateBigWord.MaskOf(p.Width);
                    accV |= (pw.Value & m) << offset;
                    accX |= (pw.UnknownMask & m) << offset;
                    accZ |= (pw.HighZMask & m) << offset;
                    offset += p.Width;
                }
                return new FourStateBigWord(accV, accX, cat.Width, accZ);
            }

            case ReplicateValue rep:
            {
                var sw = Eval(rep.Source, state);
                BigInteger accV = BigInteger.Zero, accX = BigInteger.Zero, accZ = BigInteger.Zero;
                int w = rep.Source.Width;
                BigInteger m = FourStateBigWord.MaskOf(w);
                for (int i = 0; i < rep.Count; i++)
                {
                    accV |= (sw.Value & m) << (i * w);
                    accX |= (sw.UnknownMask & m) << (i * w);
                    accZ |= (sw.HighZMask & m) << (i * w);
                }
                return new FourStateBigWord(accV, accX, rep.Width, accZ);
            }

            case UnaryValue u:
            {
                var op = Eval(u.Operand, state);
                return u.Op switch
                {
                    UnaryOp.Not => FourStateBigOps.Not(op, u.Width),
                    UnaryOp.Negate => op.HasUnknownOrHighZ
                        ? FourStateBigWord.AllUnknown(u.Width)
                        : FourStateBigWord.Known(-u.Operand.Shape.Interpret(op.Value), u.Width),
                    UnaryOp.Bool or UnaryOp.Any => FourStateBigOps.ReduceAny(op),
                    UnaryOp.All => FourStateBigOps.ReduceAll(op, u.Operand.Width),
                    UnaryOp.XorReduce => FourStateBigOps.ReduceXor(op),
                    _ => throw new NotSupportedException($"Unsupported unary op {u.Op}")
                };
            }

            case BinaryValue b:
            {
                var l = Eval(b.Left, state);
                var r = Eval(b.Right, state);
                return FourStateBigOps.Binary(b.Op, l, b.Left.Shape, r, b.Right.Shape, b.Width);
            }

            case MuxValue m:
            {
                var c = Eval(m.Condition, state);
                var t = Eval(m.WhenTrue, state);
                var f = Eval(m.WhenFalse, state);
                return FourStateBigOps.Mux(c, t, f, m.Width);
            }

            default:
                throw new NotSupportedException($"Unsupported RTL value {value.GetType().Name}");
        }
    }
}
