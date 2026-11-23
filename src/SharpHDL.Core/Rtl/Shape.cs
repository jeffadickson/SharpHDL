using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Bit width and signedness of an RTL value, modeled after Amaranth's <c>Shape</c>.
/// </summary>
public readonly record struct Shape
{
    /// <summary>Bit width (1..4096).</summary>
    public int Width { get; }

    /// <summary>True for two's-complement signed values; false for unsigned bit vectors.</summary>
    public bool Signed { get; }

    public Shape(int width, bool signed = false)
    {
        if (width is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(width), "RTL shape width must be in 1..4096.");
        Width = width;
        Signed = signed;
    }

    public static Shape Bit => new(1, false);
    public static Shape Unsigned(int width) => new(width, false);
    public static Shape SignedOf(int width) => new(width, true);

    /// <summary>
    /// Minimal shape capable of representing every integer in <c>[minInclusive, maxExclusive)</c>,
    /// matching Amaranth's <c>range(min, max)</c> shape cast.
    /// </summary>
    public static Shape Range(BigInteger minInclusive, BigInteger maxExclusive)
    {
        if (maxExclusive <= minInclusive)
            throw new ArgumentException("Range must be non-empty (maxExclusive > minInclusive).");
        var maxInclusive = maxExclusive - 1;
        if (minInclusive >= 0)
        {
            int width = maxInclusive == 0 ? 1 : (int)maxInclusive.GetBitLength();
            return Unsigned(width);
        }

        // Two's complement signed range [-2^(w-1), 2^(w-1)-1].
        var negBits = (BigInteger.Abs(minInclusive) - 1).GetBitLength() + 1;
        var posBits = maxInclusive < 0 ? 1 : maxInclusive.GetBitLength() + 1;
        int signedWidth = (int)Math.Max(negBits, posBits);
        return SignedOf(Math.Max(1, signedWidth));
    }

    /// <summary>Minimal unsigned shape for integers <c>[0, count)</c>.</summary>
    public static Shape Range(BigInteger count) => Range(BigInteger.Zero, count);

    /// <summary>Bitmask <c>(1 &lt;&lt; Width) - 1</c>.</summary>
    public BigInteger Mask => (BigInteger.One << Width) - 1;

    /// <summary>Minimum representable integer for this shape.</summary>
    public BigInteger MinValue => Signed ? -(BigInteger.One << (Width - 1)) : BigInteger.Zero;

    /// <summary>Maximum representable integer for this shape.</summary>
    public BigInteger MaxValue => Signed ? (BigInteger.One << (Width - 1)) - 1 : Mask;

    /// <summary>Normalize an arbitrary integer to this shape's unsigned bit pattern <c>[0, 2^Width)</c>.</summary>
    public BigInteger NormalizeBits(BigInteger value) => value & Mask;

    /// <summary>Interpret a normalized bit pattern according to this shape's signedness.</summary>
    public BigInteger Interpret(BigInteger rawBits)
    {
        var masked = rawBits & Mask;
        if (!Signed) return masked;
        var signBit = BigInteger.One << (Width - 1);
        return (masked & signBit) != 0 ? masked - (BigInteger.One << Width) : masked;
    }

    /// <summary>Compute the promoted common shape for bitwise/mux operands, following Amaranth rules.</summary>
    public static Shape Promote(Shape left, Shape right)
    {
        if (left.Signed == right.Signed)
            return new Shape(Math.Max(left.Width, right.Width), left.Signed);
        int signedWidth = left.Signed ? left.Width : right.Width;
        int unsignedWidth = left.Signed ? right.Width : left.Width;
        return SignedOf(Math.Max(signedWidth, unsignedWidth + 1));
    }

    public override string ToString() => Signed ? $"signed({Width})" : $"unsigned({Width})";
}

/// <summary>Field descriptor inside a packed <see cref="StructLayout"/> (LSB-first).</summary>
public sealed record StructField(string Name, Shape Shape, int Offset);

/// <summary>
/// Packed bit-level struct layout (LSB-first), modeled after Amaranth's <c>lib.data.StructLayout</c>.
/// </summary>
public sealed class StructLayout
{
    private readonly Dictionary<string, StructField> fieldsByName;

    public IReadOnlyList<StructField> Fields { get; }
    public Shape Shape { get; }

    public StructLayout(IEnumerable<(string Name, Shape Shape)> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var list = new List<StructField>();
        var map = new Dictionary<string, StructField>(StringComparer.Ordinal);
        int offset = 0;
        foreach (var (name, shape) in fields)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Struct field name must not be empty.");
            if (map.ContainsKey(name))
                throw new ArgumentException($"Duplicate struct field '{name}'.");
            var field = new StructField(name, shape, offset);
            list.Add(field);
            map.Add(name, field);
            offset += shape.Width;
        }

        if (list.Count == 0)
            throw new ArgumentException("StructLayout must contain at least one field.");
        Fields = new ReadOnlyCollection<StructField>(list);
        fieldsByName = map;
        Shape = Shape.Unsigned(offset);
    }

    public StructField this[string name] => fieldsByName.TryGetValue(name, out var field)
        ? field
        : throw new KeyNotFoundException($"StructLayout has no field '{name}'.");

    /// <summary>Wrap an existing RTL value (such as an <see cref="RtlSignal"/>) as a typed field view.</summary>
    public StructView View(Value target) => new(this, target);

    /// <summary>Pack field values into a single unsigned RTL value (unspecified fields default to 0).</summary>
    public Value Pack(IReadOnlyDictionary<string, Value> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var parts = new Value[Fields.Count];
        for (int i = 0; i < Fields.Count; i++)
        {
            var f = Fields[i];
            if (values.TryGetValue(f.Name, out var v))
                parts[i] = v.Resize(f.Shape).AsUnsigned();
            else
                parts[i] = Const.Of(0, f.Shape).AsUnsigned();
        }
        return Value.Cat(parts);
    }
}

/// <summary>
/// Typed view over a packed <see cref="Value"/>, exposing named slice accessors with field signedness.
/// </summary>
public sealed class StructView
{
    public StructLayout Layout { get; }
    public Value Target { get; }

    public StructView(StructLayout layout, Value target)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Target = target ?? throw new ArgumentNullException(nameof(target));
        if (target.Width != layout.Shape.Width)
            throw new ArgumentException(
                $"Target width {target.Width} does not match StructLayout width {layout.Shape.Width}.");
    }

    /// <summary>Read a field slice with its declared <see cref="Shape"/> (signed or unsigned).</summary>
    public Value this[string fieldName]
    {
        get
        {
            var f = Layout[fieldName];
            var slice = Target.Slice(f.Offset, f.Offset + f.Shape.Width);
            return f.Shape.Signed ? slice.AsSigned() : slice;
        }
    }
}
