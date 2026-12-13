using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>Rounding strategy when reducing fractional precision of a <see cref="FixedPointValue"/>.</summary>
public enum FixedPointRounding
{
    /// <summary>Floor / arithmetic truncation toward negative infinity.</summary>
    Truncate,
    /// <summary>Round half-way ties toward positive infinity (floor(x + 0.5)).</summary>
    RoundHalfUp,
    /// <summary>IEEE 754 convergent round-to-nearest-even.</summary>
    RoundHalfToEven
}

/// <summary>Overflow policy when converting a <see cref="FixedPointValue"/> into a target <see cref="FixedPointFormat"/>.</summary>
public enum FixedPointOverflow
{
    /// <summary>Modulo two's-complement / bit-width wrap.</summary>
    Wrap,
    /// <summary>Symmetric clamp to <c>[target.MinRaw, target.MaxRaw]</c>.</summary>
    Saturate
}

/// <summary>
/// Quantized binary fixed-point descriptor (<c>Q(I,F)</c> signed or <c>UQ(I,F)</c> unsigned,
/// total bit width <c>IntegerBits + FractionalBits</c>) (<c>PAR-017</c>).
/// </summary>
public readonly record struct FixedPointFormat
{
    public int IntegerBits { get; }
    public int FractionalBits { get; }
    public bool Signed { get; }

    public int TotalWidth => IntegerBits + FractionalBits;
    public Shape Shape => new(TotalWidth, Signed);
    public BigInteger MinRaw => Shape.MinValue;
    public BigInteger MaxRaw => Shape.MaxValue;
    public double ScaleFactor => Math.Pow(2.0, FractionalBits);

    public FixedPointFormat(int integerBits, int fractionalBits, bool signed = true)
    {
        if (signed && integerBits < 1)
            throw new ArgumentOutOfRangeException(nameof(integerBits), "Signed fixed-point format requires at least 1 integer/sign bit.");
        if (!signed && integerBits < 0)
            throw new ArgumentOutOfRangeException(nameof(integerBits), "IntegerBits cannot be negative.");
        if (fractionalBits < 0)
            throw new ArgumentOutOfRangeException(nameof(fractionalBits), "FractionalBits cannot be negative.");
        int total = integerBits + fractionalBits;
        if (total is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(fractionalBits), $"Total fixed-point bit width ({total}) must be in 1..1024.");

        IntegerBits = integerBits;
        FractionalBits = fractionalBits;
        Signed = signed;
    }

    public static FixedPointFormat Q(int integerBits, int fractionalBits) => new(integerBits, fractionalBits, signed: true);
    public static FixedPointFormat UQ(int integerBits, int fractionalBits) => new(integerBits, fractionalBits, signed: false);

    /// <summary>Quantize a host double into this format's clamped unsigned bit pattern in <c>[0, 2^TotalWidth)</c>.</summary>
    public BigInteger FromDouble(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Fixed-point constant must be finite.");
        double scaled = Math.Round(value * ScaleFactor, MidpointRounding.AwayFromZero);
        BigInteger raw = new BigInteger(scaled);
        if (raw < MinRaw) raw = MinRaw;
        if (raw > MaxRaw) raw = MaxRaw;
        return Shape.NormalizeBits(raw);
    }

    /// <summary>Decode an unsigned raw bit pattern into a host <see cref="double"/>.</summary>
    public double ToDouble(BigInteger rawBits) =>
        (double)Shape.Interpret(Shape.NormalizeBits(rawBits)) / ScaleFactor;

    /// <summary>
    /// Exact mathematical reference oracle matching <see cref="FixedPointValue.Rescale"/> bit-for-bit across
    /// all rounding and overflow combinations.
    /// </summary>
    public BigInteger ReferenceRescale(
        BigInteger rawBits,
        FixedPointFormat target,
        FixedPointRounding rounding = FixedPointRounding.Truncate,
        FixedPointOverflow overflow = FixedPointOverflow.Wrap)
    {
        BigInteger val = Shape.Interpret(Shape.NormalizeBits(rawBits));
        int shift = FractionalBits - target.FractionalBits;
        BigInteger rounded;
        if (shift <= 0)
        {
            rounded = shift == 0 ? val : (val << (-shift));
        }
        else
        {
            BigInteger q = val >> shift; // BigInteger >> rounds toward -infinity cleanly (arithmetic shift)
            BigInteger rem = val - (q << shift); // Non-negative remainder in [0, 2^shift)
            BigInteger half = BigInteger.One << (shift - 1);
            rounded = rounding switch
            {
                FixedPointRounding.Truncate => q,
                FixedPointRounding.RoundHalfUp => rem >= half ? q + 1 : q,
                FixedPointRounding.RoundHalfToEven => (rem > half || (rem == half && !(q & 1).IsZero)) ? q + 1 : q,
                _ => throw new ArgumentOutOfRangeException(nameof(rounding))
            };
        }

        if (overflow == FixedPointOverflow.Saturate)
        {
            if (rounded > target.MaxRaw) rounded = target.MaxRaw;
            else if (rounded < target.MinRaw) rounded = target.MinRaw;
        }

        return target.Shape.NormalizeBits(rounded);
    }

    public override string ToString() => Signed ? $"Q{IntegerBits}.{FractionalBits}" : $"UQ{IntegerBits}.{FractionalBits}";
}

/// <summary>
/// Synthesizable RTL fixed-point value pairing an underlying bit-exact <see cref="Value"/>
/// with a <see cref="FixedPointFormat"/> descriptor (<c>PAR-017</c>).
/// </summary>
public sealed class FixedPointValue
{
    public Value Raw { get; }
    public FixedPointFormat Format { get; }

    public FixedPointValue(Value raw, FixedPointFormat format)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Shape != format.Shape)
            throw new ArgumentException($"FixedPointValue raw shape {raw.Shape} does not match format shape {format.Shape}.", nameof(raw));
        Raw = raw;
        Format = format;
    }

    public static FixedPointValue ConstDouble(double value, FixedPointFormat format) =>
        new(Const.Of(format.FromDouble(value), format.Shape), format);

    public static FixedPointValue FromRaw(Value raw, FixedPointFormat format) =>
        new(raw.Resize(format.Shape), format);

    public FixedPointValue Add(FixedPointValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int maxFrac = Math.Max(Format.FractionalBits, other.Format.FractionalBits);
        Value a = Format.FractionalBits < maxFrac ? (Raw << (maxFrac - Format.FractionalBits)) : Raw;
        Value b = other.Format.FractionalBits < maxFrac ? (other.Raw << (maxFrac - other.Format.FractionalBits)) : other.Raw;
        Value sum = a + b;
        return new(sum, new FixedPointFormat(sum.Width - maxFrac, maxFrac, sum.Signed));
    }

    public FixedPointValue Sub(FixedPointValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int maxFrac = Math.Max(Format.FractionalBits, other.Format.FractionalBits);
        Value a = Format.FractionalBits < maxFrac ? (Raw << (maxFrac - Format.FractionalBits)) : Raw;
        Value b = other.Format.FractionalBits < maxFrac ? (other.Raw << (maxFrac - other.Format.FractionalBits)) : other.Raw;
        Value diff = a - b;
        return new(diff, new FixedPointFormat(diff.Width - maxFrac, maxFrac, diff.Signed));
    }

    public FixedPointValue Mul(FixedPointValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Value prod = Raw * other.Raw;
        int frac = Format.FractionalBits + other.Format.FractionalBits;
        return new(prod, new FixedPointFormat(prod.Width - frac, frac, prod.Signed));
    }

    public FixedPointValue Rescale(
        FixedPointFormat target,
        FixedPointRounding rounding = FixedPointRounding.Truncate,
        FixedPointOverflow overflow = FixedPointOverflow.Wrap)
    {
        int shift = Format.FractionalBits - target.FractionalBits;
        Value rounded;
        if (shift <= 0)
        {
            rounded = shift == 0 ? Raw : (Raw << (-shift));
        }
        else
        {
            int extW = Math.Max(Format.TotalWidth, shift + 2);
            Value ext = Raw.Resize(new Shape(extW, Format.Signed));
            Value q = ext >> shift;
            switch (rounding)
            {
                case FixedPointRounding.Truncate:
                    rounded = q;
                    break;
                case FixedPointRounding.RoundHalfUp:
                {
                    Value guard = ext[shift - 1];
                    rounded = q + Value.Mux(guard, Const.Unsigned(1, 1), Const.Unsigned(0, 1));
                    break;
                }
                case FixedPointRounding.RoundHalfToEven:
                {
                    Value lsb = ext[shift];
                    Value guard = ext[shift - 1];
                    Value sticky = shift > 1 ? ext.Slice(0, shift - 1).Any() : Const.Bit(false);
                    Value roundUp = guard & (sticky | lsb);
                    rounded = q + Value.Mux(roundUp, Const.Unsigned(1, 1), Const.Unsigned(0, 1));
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(rounding));
            }
        }

        if (overflow == FixedPointOverflow.Wrap)
            return new(rounded.Resize(target.Shape), target);

        if (overflow != FixedPointOverflow.Saturate)
            throw new ArgumentOutOfRangeException(nameof(overflow));

        Value maxC = Const.Of(target.MaxRaw, target.Shape);
        Value minC = Const.Of(target.MinRaw, target.Shape);
        Value wrapped = rounded.Resize(target.Shape);
        Value clamped = Value.Mux(
            rounded.Gt(maxC),
            maxC,
            Value.Mux(rounded.Lt(minC), minC, wrapped));
        return new(clamped.Resize(target.Shape), target);
    }

    public static FixedPointValue operator +(FixedPointValue left, FixedPointValue right) => left.Add(right);
    public static FixedPointValue operator -(FixedPointValue left, FixedPointValue right) => left.Sub(right);
    public static FixedPointValue operator *(FixedPointValue left, FixedPointValue right) => left.Mul(right);
}

/// <summary>
/// Typed fixed-length hardware vector supporting flat bit-packing, unpacking,
/// balanced binary mux-tree indexing with explicit <see cref="Mux2Cost"/>, slicing,
/// lane mapping, and logarithmic-depth reductions (<c>PAR-017</c>).
/// </summary>
public sealed class RtlVector
{
    public IReadOnlyList<Value> Elements { get; }
    public Shape ElementShape { get; }
    public int Length => Elements.Count;

    /// <summary>Analytical 2:1 1-bit multiplexer count required to dynamically index this vector.</summary>
    public int Mux2Cost => Math.Max(0, Length - 1) * ElementShape.Width;

    public RtlVector(IEnumerable<Value> elements, Shape? expectedShape = null)
    {
        ArgumentNullException.ThrowIfNull(elements);
        var list = elements.ToArray();
        if (list.Length == 0)
            throw new ArgumentException("RtlVector must contain at least one element.", nameof(elements));

        var shape = expectedShape ?? list[0].Shape;
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] is null)
                throw new ArgumentNullException(nameof(elements), $"Element at index {i} cannot be null.");
            if (list[i].Shape != shape)
                throw new ArgumentException(
                    $"RtlVector element {i} has shape {list[i].Shape}, expected uniform shape {shape}.", nameof(elements));
        }

        ElementShape = shape;
        Elements = new ReadOnlyCollection<Value>(list);
    }

    public Value this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return Elements[index];
        }
    }

    public static RtlVector FromPacked(Value packed, Shape elementShape, int length)
    {
        ArgumentNullException.ThrowIfNull(packed);
        if (length < 1) throw new ArgumentOutOfRangeException(nameof(length));
        int expectedWidth = checked(elementShape.Width * length);
        if (packed.Width != expectedWidth)
            throw new ArgumentException(
                $"Packed value width ({packed.Width}) must equal elementWidth * length ({expectedWidth}).", nameof(packed));

        int w = elementShape.Width;
        var elems = new Value[length];
        for (int i = 0; i < length; i++)
        {
            Value slice = packed.Slice(i * w, (i + 1) * w);
            elems[i] = elementShape.Signed ? slice.AsSigned() : slice;
        }
        return new(elems, elementShape);
    }

    public Value Pack() => Value.Cat(Elements.ToArray());

    /// <summary>Dynamic read via balanced binary 2:1 multiplexer tree (clamping out-of-range indices to the final element).</summary>
    public Value Index(Value selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Signed)
            throw new ArgumentException("RtlVector dynamic selector must be unsigned.", nameof(selector));
        if (Length == 1)
            return Elements[0];

        int pow2 = 1;
        int levels = 0;
        while (pow2 < Length)
        {
            pow2 <<= 1;
            levels++;
        }

        var cur = new Value[pow2];
        for (int i = 0; i < pow2; i++)
            cur[i] = i < Length ? Elements[i] : Elements[^1];

        for (int level = 0; level < levels; level++)
        {
            int half = cur.Length >> 1;
            var next = new Value[half];
            if (level < selector.Width)
            {
                Value selBit = selector[level];
                for (int i = 0; i < half; i++)
                    next[i] = Value.Mux(selBit, cur[2 * i + 1], cur[2 * i]);
            }
            else
            {
                for (int i = 0; i < half; i++)
                    next[i] = cur[2 * i];
            }
            cur = next;
        }

        Value selected = cur[0].Resize(ElementShape);
        if (selector.Width > levels)
            selected = Value.Mux(selector.Ge(Length), Elements[^1], selected);

        return selected.Resize(ElementShape);
    }

    public RtlVector Slice(int start, int count)
    {
        if (start < 0 || count < 1 || start + count > Length)
            throw new ArgumentOutOfRangeException(nameof(start));
        return new(Elements.Skip(start).Take(count), ElementShape);
    }

    public RtlVector Map(Func<Value, Value> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        var mapped = new Value[Length];
        for (int i = 0; i < Length; i++)
            mapped[i] = transform(Elements[i]);
        return new(mapped, mapped[0].Shape);
    }

    public Value Reduce(Func<Value, Value, Value> combine)
    {
        ArgumentNullException.ThrowIfNull(combine);
        if (Length == 1) return Elements[0];
        var cur = Elements.ToArray();
        while (cur.Length > 1)
        {
            int nextLen = (cur.Length + 1) / 2;
            var next = new Value[nextLen];
            for (int i = 0; i < cur.Length / 2; i++)
                next[i] = combine(cur[2 * i], cur[2 * i + 1]);
            if ((cur.Length & 1) != 0)
                next[^1] = cur[^1];
            cur = next;
        }
        return cur[0];
    }
}
