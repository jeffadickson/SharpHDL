using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.RegularExpressions;

namespace SharpHDL.Core.Rtl;

public enum UnaryOp
{
    Not,
    Negate,
    Bool,
    All,
    Any,
    XorReduce
}

public enum BinaryOp
{
    Add,
    Sub,
    Mul,
    And,
    Or,
    Xor,
    Shl,
    Shr,
    Eq,
    Ne,
    Lt,
    Le,
    Gt,
    Ge
}

/// <summary>
/// Base class for all Amaranth-style RTL expressions and signals.
/// Arithmetic and slicing follow Amaranth rules: <c>v[start..stop]</c> is LSB-first exclusive-end,
/// and <see cref="Cat"/> places its first argument in the least-significant bits.
/// </summary>
public abstract class Value
{
    public abstract Shape Shape { get; }
    public int Width => Shape.Width;
    public bool Signed => Shape.Signed;

    /// <summary>Exclusive-end bit slice <c>[start..stop)</c>, matching Amaranth's <c>v[start:stop]</c>.</summary>
    public Value this[Range range]
    {
        get
        {
            var (offset, length) = range.GetOffsetAndLength(Width);
            return Slice(offset, offset + length);
        }
    }

    /// <summary>Single-bit extract at index <paramref name="index"/> (0 = LSB).</summary>
    public Value this[int index]
    {
        get
        {
            if (index < 0 || index >= Width)
                throw new ArgumentOutOfRangeException(nameof(index), $"Bit index {index} out of range for width {Width}.");
            return Slice(index, index + 1);
        }
    }

    /// <summary>Explicit slice <c>[start..stop)</c> (0-indexed, LSB-first, exclusive stop).</summary>
    public Value Slice(int start, int stop)
    {
        if (start < 0 || stop <= start || stop > Width)
            throw new ArgumentOutOfRangeException(nameof(start), $"Invalid slice [{start}..{stop}) for width {Width}.");
        if (start == 0 && stop == Width && !Signed)
            return this;
        return new SliceValue(this, start, stop);
    }

    public Value Bit(int index) => this[index];
    public Value AsUnsigned() => !Signed ? this : new CastValue(this, Shape.Unsigned(Width));
    public Value AsSigned() => Signed ? this : new CastValue(this, Shape.SignedOf(Width));

    /// <summary>Explicitly zero-extend, sign-extend, or truncate to <paramref name="targetShape"/>.</summary>
    public Value Resize(Shape targetShape) =>
        Shape == targetShape ? this : new ResizeValue(this, targetShape);

    public Value Bool() => new UnaryValue(UnaryOp.Bool, this, Shape.Bit);
    public Value All() => new UnaryValue(UnaryOp.All, this, Shape.Bit);
    public Value Any() => new UnaryValue(UnaryOp.Any, this, Shape.Bit);
    public Value XorReduce() => new UnaryValue(UnaryOp.XorReduce, this, Shape.Bit);

    public Value Eq(Value other) => Compare(BinaryOp.Eq, this, other);
    public Value Ne(Value other) => Compare(BinaryOp.Ne, this, other);
    public Value Lt(Value other) => Compare(BinaryOp.Lt, this, other);
    public Value Le(Value other) => Compare(BinaryOp.Le, this, other);
    public Value Gt(Value other) => Compare(BinaryOp.Gt, this, other);
    public Value Ge(Value other) => Compare(BinaryOp.Ge, this, other);

    public Value Eq(long literal) => Eq(Const.From(literal));
    public Value Ne(long literal) => Ne(Const.From(literal));
    public Value Lt(long literal) => Lt(Const.From(literal));
    public Value Le(long literal) => Le(Const.From(literal));
    public Value Gt(long literal) => Gt(Const.From(literal));
    public Value Ge(long literal) => Ge(Const.From(literal));

    /// <summary>
    /// LSB-first concatenation (matching Amaranth's <c>Cat(a, b, ...)</c>):
    /// <c>parts[0]</c> occupies bits <c>[0..parts[0].Width)</c>.
    /// </summary>
    public static Value Cat(params Value[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Length == 0)
            throw new ArgumentException("Cat requires at least one value.", nameof(parts));
        if (parts.Length == 1)
            return parts[0].AsUnsigned();
        return new ConcatValue(parts);
    }

    /// <summary>Replicate <paramref name="value"/> <paramref name="count"/> times (unsigned).</summary>
    public static Value Repl(Value value, int count)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "Replication count must be >= 1.");
        return count == 1 ? value.AsUnsigned() : new ReplicateValue(value, count);
    }

    /// <summary>Multiplexer: selects <paramref name="whenTrue"/> when <paramref name="condition"/> is non-zero.</summary>
    public static Value Mux(Value condition, Value whenTrue, Value whenFalse)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(whenTrue);
        ArgumentNullException.ThrowIfNull(whenFalse);
        var cond = condition.Width == 1 ? condition.AsUnsigned() : condition.Bool();
        var promoted = Shape.Promote(whenTrue.Shape, whenFalse.Shape);
        return new MuxValue(cond, whenTrue.Resize(promoted), whenFalse.Resize(promoted), promoted);
    }

    public static Value Mux(Value condition, long whenTrue, long whenFalse) =>
        Mux(condition, Const.From(whenTrue), Const.From(whenFalse));

    public static implicit operator Value(int literal) => Const.From(literal);
    public static implicit operator Value(uint literal) => Const.From(literal);
    public static implicit operator Value(long literal) => Const.From(literal);
    public static implicit operator Value(bool literal) => Const.Bit(literal);

    public static Value operator ~(Value value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new UnaryValue(UnaryOp.Not, value, value.Shape);
    }

    public static Value operator -(Value value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new UnaryValue(UnaryOp.Negate, value, Shape.SignedOf(value.Width + 1));
    }

    public static Value operator +(Value left, Value right)
    {
        var common = Shape.Promote(left.Shape, right.Shape);
        var resultShape = new Shape(common.Width + 1, common.Signed);
        return new BinaryValue(BinaryOp.Add, left.Resize(resultShape), right.Resize(resultShape), resultShape);
    }

    public static Value operator -(Value left, Value right)
    {
        var common = Shape.Promote(left.Shape, right.Shape);
        var resultShape = Shape.SignedOf(common.Width + 1);
        return new BinaryValue(BinaryOp.Sub, left.Resize(resultShape), right.Resize(resultShape), resultShape);
    }

    public static Value operator *(Value left, Value right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var resultShape = new Shape(left.Width + right.Width, left.Signed || right.Signed);
        return new BinaryValue(BinaryOp.Mul, left, right, resultShape);
    }

    public static Value operator &(Value left, Value right) => Bitwise(BinaryOp.And, left, right);
    public static Value operator |(Value left, Value right) => Bitwise(BinaryOp.Or, left, right);
    public static Value operator ^(Value left, Value right) => Bitwise(BinaryOp.Xor, left, right);

    public static Value operator <<(Value value, int shift)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (shift < 0) throw new ArgumentOutOfRangeException(nameof(shift));
        if (shift == 0) return value;
        var resultShape = new Shape(value.Width + shift, value.Signed);
        return new BinaryValue(BinaryOp.Shl, value, Const.From(shift), resultShape);
    }

    public static Value operator >>(Value value, int shift)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (shift < 0) throw new ArgumentOutOfRangeException(nameof(shift));
        if (shift == 0) return value;
        int resultWidth = Math.Max(1, value.Width - shift);
        var resultShape = new Shape(resultWidth, value.Signed);
        return new BinaryValue(BinaryOp.Shr, value, Const.From(shift), resultShape);
    }

    public Value ShiftLeft(Value amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (amount.Signed) throw new ArgumentException("Shift amount must be unsigned.", nameof(amount));
        int maxShift = amount.Width <= 10 ? (1 << amount.Width) - 1 : 4096 - Width;
        int resultWidth = Math.Min(4096, Width + maxShift);
        return new BinaryValue(BinaryOp.Shl, this, amount, new Shape(resultWidth, Signed));
    }

    public Value ShiftRight(Value amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (amount.Signed) throw new ArgumentException("Shift amount must be unsigned.", nameof(amount));
        return new BinaryValue(BinaryOp.Shr, this, amount, Shape);
    }

    private static Value Bitwise(BinaryOp op, Value left, Value right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var promoted = Shape.Promote(left.Shape, right.Shape);
        return new BinaryValue(op, left.Resize(promoted), right.Resize(promoted), promoted);
    }

    private static Value Compare(BinaryOp op, Value left, Value right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var promoted = Shape.Promote(left.Shape, right.Shape);
        return new BinaryValue(op, left.Resize(promoted), right.Resize(promoted), Shape.Bit);
    }
}

/// <summary>Constant integer literal with explicit <see cref="Shape"/>.</summary>
public sealed class Const : Value
{
    public override Shape Shape { get; }

    /// <summary>Normalized unsigned bit pattern in <c>[0, 2^Width)</c>.</summary>
    public BigInteger RawBits { get; }

    /// <summary>Signed or unsigned value matching <see cref="Shape"/>.</summary>
    public BigInteger IntValue => Shape.Interpret(RawBits);

    public Const(BigInteger value, Shape shape)
    {
        Shape = shape;
        RawBits = shape.NormalizeBits(value);
    }

    public static Const Of(BigInteger value, Shape shape) => new(value, shape);
    public static Const Unsigned(BigInteger value, int width) => new(value, Shape.Unsigned(width));
    public static Const SignedOf(BigInteger value, int width) => new(value, Shape.SignedOf(width));
    public static Const Bit(bool value) => new(value ? 1 : 0, Shape.Bit);

    /// <summary>Create a constant with minimal width (unsigned if >= 0, signed if &lt; 0), matching Amaranth's <c>Const(v)</c>.</summary>
    public static Const From(BigInteger value)
    {
        if (value >= 0)
        {
            int width = value == 0 ? 1 : (int)value.GetBitLength();
            return new Const(value, Shape.Unsigned(width));
        }

        int signedWidth = (int)(BigInteger.Abs(value) - 1).GetBitLength() + 1;
        return new Const(value, Shape.SignedOf(Math.Max(1, signedWidth)));
    }

    public override string ToString() => $"Const({IntValue}, {Shape})";
}

/// <summary>
/// Named hardware signal (wire or register depending on whether driven in <c>Comb</c> or a clocked domain),
/// modeled after Amaranth's <c>Signal</c>.
/// </summary>
public sealed class RtlSignal : Value
{
    private static int nextId;
    private static readonly Regex ValidName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public int Id { get; }
    public string Name { get; }
    public override Shape Shape { get; }

    /// <summary>Initial / reset value (also the combinational default value when unassigned).</summary>
    public BigInteger InitBits { get; }

    /// <summary>If true, synchronous flip-flops for this signal omit reset logic (Amaranth <c>reset_less=True</c>).</summary>
    public bool ResetLess { get; }

    /// <summary>C# source file and line where this signal was declared.</summary>
    public SourceOrigin? Origin { get; }

    /// <summary>C# source file and line where this signal was last driven (set during module construction).</summary>
    public SourceOrigin? DriverOrigin { get; internal set; }

    /// <summary>Best available source origin (driver location if known, otherwise declaration location).</summary>
    public SourceOrigin? BestOrigin => DriverOrigin ?? Origin;

    public RtlSignal(
        Shape shape,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        Id = Interlocked.Increment(ref nextId);
        Shape = shape;
        if (name is not null && !ValidName.IsMatch(name))
            throw new ArgumentException($"Invalid RTL signal identifier '{name}'.", nameof(name));
        Name = name ?? $"sig_{Id}";
        var initVal = init ?? BigInteger.Zero;
        if (initVal < shape.MinValue || initVal > shape.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(init),
                $"Initial value {initVal} does not fit in {shape} ({shape.MinValue}..{shape.MaxValue}).");
        InitBits = shape.NormalizeBits(initVal);
        ResetLess = resetLess;
        Origin = !string.IsNullOrEmpty(callerFile) && callerLine > 0
            ? new SourceOrigin(callerFile, callerLine)
            : null;
    }

    public static RtlSignal Bit(
        string? name = null,
        bool init = false,
        bool resetLess = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        new(Shape.Bit, name, init ? 1 : 0, resetLess, callerFile, callerLine);

    public static RtlSignal Unsigned(
        int width,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        new(Shape.Unsigned(width), name, init, resetLess, callerFile, callerLine);

    public static RtlSignal SignedOf(
        int width,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        new(Shape.SignedOf(width), name, init, resetLess, callerFile, callerLine);

    public static RtlSignal Range(
        BigInteger count,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        new(Shape.Range(count), name, init, resetLess, callerFile, callerLine);

    public override string ToString() => $"{Name}:{Shape}";
}

public sealed class SliceValue : Value
{
    public Value Source { get; }
    public int Start { get; }
    public int Stop { get; }
    public override Shape Shape { get; }

    internal SliceValue(Value source, int start, int stop)
    {
        Source = source;
        Start = start;
        Stop = stop;
        Shape = Shape.Unsigned(stop - start);
    }
}

public sealed class CastValue : Value
{
    public Value Source { get; }
    public override Shape Shape { get; }

    internal CastValue(Value source, Shape shape)
    {
        Source = source;
        Shape = shape;
    }
}

public sealed class ResizeValue : Value
{
    public Value Source { get; }
    public override Shape Shape { get; }

    internal ResizeValue(Value source, Shape shape)
    {
        Source = source;
        Shape = shape;
    }
}

public sealed class ConcatValue : Value
{
    public IReadOnlyList<Value> Parts { get; }
    public override Shape Shape { get; }

    internal ConcatValue(Value[] parts)
    {
        var copy = new Value[parts.Length];
        int totalWidth = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            copy[i] = parts[i] ?? throw new ArgumentNullException(nameof(parts));
            totalWidth += copy[i].Width;
        }
        Parts = new ReadOnlyCollection<Value>(copy);
        Shape = Shape.Unsigned(totalWidth);
    }
}

public sealed class ReplicateValue : Value
{
    public Value Source { get; }
    public int Count { get; }
    public override Shape Shape { get; }

    internal ReplicateValue(Value source, int count)
    {
        Source = source;
        Count = count;
        Shape = Shape.Unsigned(source.Width * count);
    }
}

public sealed class UnaryValue : Value
{
    public UnaryOp Op { get; }
    public Value Operand { get; }
    public override Shape Shape { get; }

    internal UnaryValue(UnaryOp op, Value operand, Shape shape)
    {
        Op = op;
        Operand = operand;
        Shape = shape;
    }
}

public sealed class BinaryValue : Value
{
    public BinaryOp Op { get; }
    public Value Left { get; }
    public Value Right { get; }
    public override Shape Shape { get; }

    internal BinaryValue(BinaryOp op, Value left, Value right, Shape shape)
    {
        Op = op;
        Left = left;
        Right = right;
        Shape = shape;
    }
}

public sealed class MuxValue : Value
{
    public Value Condition { get; }
    public Value WhenTrue { get; }
    public Value WhenFalse { get; }
    public override Shape Shape { get; }

    internal MuxValue(Value condition, Value whenTrue, Value whenFalse, Shape shape)
    {
        Condition = condition;
        WhenTrue = whenTrue;
        WhenFalse = whenFalse;
        Shape = shape;
    }
}

/// <summary>Reference to a clock domain's clock signal (<c>ClockSignal("sync")</c> in Amaranth).</summary>
public sealed class ClockSignalValue : Value
{
    public string Domain { get; }
    public override Shape Shape => Shape.Bit;

    public ClockSignalValue(string domain = "sync")
    {
        if (string.IsNullOrWhiteSpace(domain)) throw new ArgumentException("Domain name required.", nameof(domain));
        Domain = domain;
    }
}

/// <summary>Reference to a clock domain's reset signal (<c>ResetSignal("sync")</c> in Amaranth).</summary>
public sealed class ResetSignalValue : Value
{
    public string Domain { get; }
    public override Shape Shape => Shape.Bit;

    public ResetSignalValue(string domain = "sync")
    {
        if (string.IsNullOrWhiteSpace(domain)) throw new ArgumentException("Domain name required.", nameof(domain));
        Domain = domain;
    }
}
