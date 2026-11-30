using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Marker interface for compile-time phantom clock domain tags (inspired by RHDL's <c>Signal&lt;T, D&gt;</c>
/// and Spade's domain types). Mixing values from distinct <typeparamref name="TDomain"/> tags is rejected
/// by the C# compiler before elaboration.
/// </summary>
public interface IClockDomainTag
{
    /// <summary>Default RTL clock domain name associated with this phantom tag.</summary>
    static abstract string DefaultName { get; }
}

/// <summary>Default synchronous clock domain tag (<c>"sync"</c>).</summary>
public readonly struct SyncDomain : IClockDomainTag { public static string DefaultName => "sync"; }

/// <summary>Combinational / domain-neutral tag (<c>"comb"</c>).</summary>
public readonly struct CombDomain : IClockDomainTag { public static string DefaultName => "comb"; }

/// <summary>Primary system clock domain tag (<c>"sys"</c>).</summary>
public readonly struct SysDomain : IClockDomainTag { public static string DefaultName => "sys"; }

/// <summary>Fast clock domain tag (<c>"fast"</c>).</summary>
public readonly struct FastDomain : IClockDomainTag { public static string DefaultName => "fast"; }

/// <summary>Slow clock domain tag (<c>"slow"</c>).</summary>
public readonly struct SlowDomain : IClockDomainTag { public static string DefaultName => "slow"; }

/// <summary>USB clock domain tag (<c>"usb"</c>).</summary>
public readonly struct UsbDomain : IClockDomainTag { public static string DefaultName => "usb"; }

/// <summary>Write-side CDC clock domain tag (<c>"write"</c>).</summary>
public readonly struct WriteDomain : IClockDomainTag { public static string DefaultName => "write"; }

/// <summary>Read-side CDC clock domain tag (<c>"read"</c>).</summary>
public readonly struct ReadDomain : IClockDomainTag { public static string DefaultName => "read"; }

/// <summary>
/// Compile-time domain-tagged RTL expression. All arithmetic, bitwise, comparison, and mux operators
/// require matching <typeparamref name="TDomain"/> tags, turning accidental CDC crossings into C# type errors.
/// </summary>
public readonly struct DomainValue<TDomain> where TDomain : struct, IClockDomainTag
{
    public Value Raw { get; }
    public Shape Shape => Raw.Shape;
    public int Width => Raw.Width;
    public bool Signed => Raw.Signed;

    public DomainValue(Value raw) => Raw = raw ?? throw new ArgumentNullException(nameof(raw));

    public static DomainValue<TDomain> Const(BigInteger value, Shape shape) => new(new Const(value, shape));
    public static DomainValue<TDomain> Const(long literal) => new(Rtl.Const.From(literal));
    public static DomainValue<TDomain> Bit(bool literal) => new(Rtl.Const.Bit(literal));

    public static implicit operator DomainValue<TDomain>(int literal) => new(Rtl.Const.From(literal));
    public static implicit operator DomainValue<TDomain>(uint literal) => new(Rtl.Const.From(literal));
    public static implicit operator DomainValue<TDomain>(long literal) => new(Rtl.Const.From(literal));
    public static implicit operator DomainValue<TDomain>(bool literal) => new(Rtl.Const.Bit(literal));

    public DomainValue<TDomain> Resize(Shape shape) => new(Raw.Resize(shape));
    public DomainValue<TDomain> Resize(int width, bool signed = false) =>
        new(Raw.Resize(signed ? Shape.SignedOf(width) : Shape.Unsigned(width)));
    public DomainValue<TDomain> Slice(int start, int stop) => new(Raw.Slice(start, stop));
    public DomainValue<TDomain> this[Range range] => new(Raw[range]);
    public DomainValue<TDomain> this[int index] => new(Raw[index]);

    public DomainValue<TDomain> Eq(DomainValue<TDomain> other) => new(Raw.Eq(other.Raw));
    public DomainValue<TDomain> Ne(DomainValue<TDomain> other) => new(Raw.Ne(other.Raw));
    public DomainValue<TDomain> Lt(DomainValue<TDomain> other) => new(Raw.Lt(other.Raw));
    public DomainValue<TDomain> Le(DomainValue<TDomain> other) => new(Raw.Le(other.Raw));
    public DomainValue<TDomain> Gt(DomainValue<TDomain> other) => new(Raw.Gt(other.Raw));
    public DomainValue<TDomain> Ge(DomainValue<TDomain> other) => new(Raw.Ge(other.Raw));

    public static DomainValue<TDomain> Mux(
        DomainValue<TDomain> cond,
        DomainValue<TDomain> whenTrue,
        DomainValue<TDomain> whenFalse) =>
        new(Value.Mux(cond.Raw, whenTrue.Raw, whenFalse.Raw));

    public static DomainValue<TDomain> operator ~(DomainValue<TDomain> v) => new(~v.Raw);
    public static DomainValue<TDomain> operator +(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw + b.Raw);
    public static DomainValue<TDomain> operator -(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw - b.Raw);
    public static DomainValue<TDomain> operator *(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw * b.Raw);
    public static DomainValue<TDomain> operator &(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw & b.Raw);
    public static DomainValue<TDomain> operator |(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw | b.Raw);
    public static DomainValue<TDomain> operator ^(DomainValue<TDomain> a, DomainValue<TDomain> b) => new(a.Raw ^ b.Raw);
    public static DomainValue<TDomain> operator <<(DomainValue<TDomain> a, int shift) => new(a.Raw << shift);
    public static DomainValue<TDomain> operator >>(DomainValue<TDomain> a, int shift) => new(a.Raw >> shift);
}

/// <summary>
/// Compile-time domain-tagged <see cref="RtlSignal"/>. Cannot be assigned or combined with signals
/// from another <typeparamref name="TDomain"/> without going through an explicit CDC synchronizer.
/// </summary>
public readonly struct DomainSignal<TDomain> where TDomain : struct, IClockDomainTag
{
    public RtlSignal Raw { get; }
    public string Name => Raw.Name;
    public Shape Shape => Raw.Shape;
    public int Width => Raw.Width;
    public bool Signed => Raw.Signed;

    public DomainSignal(RtlSignal signal) => Raw = signal ?? throw new ArgumentNullException(nameof(signal));

    public static DomainSignal<TDomain> Bit(
        string? name = null,
        bool init = false,
        bool resetLess = false,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        new(new RtlSignal(Shape.Bit, name, init ? 1 : 0, resetLess, callerFile, callerLine));

    public static DomainSignal<TDomain> Unsigned(
        int width,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        new(new RtlSignal(Shape.Unsigned(width), name, init, resetLess, callerFile, callerLine));

    public static DomainSignal<TDomain> SignedOf(
        int width,
        string? name = null,
        BigInteger? init = null,
        bool resetLess = false,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        new(new RtlSignal(Shape.SignedOf(width), name, init, resetLess, callerFile, callerLine));

    public DomainValue<TDomain> AsValue() => new(Raw);
    public static implicit operator DomainValue<TDomain>(DomainSignal<TDomain> sig) => new(sig.Raw);

    public DomainValue<TDomain> Resize(Shape shape) => new(Raw.Resize(shape));
    public DomainValue<TDomain> Resize(int width, bool signed = false) =>
        new(Raw.Resize(signed ? Shape.SignedOf(width) : Shape.Unsigned(width)));

    public static DomainValue<TDomain> operator ~(DomainSignal<TDomain> v) => new(~v.Raw);
    public static DomainValue<TDomain> operator +(DomainSignal<TDomain> a, DomainValue<TDomain> b) => new(a.Raw + b.Raw);
    public static DomainValue<TDomain> operator -(DomainSignal<TDomain> a, DomainValue<TDomain> b) => new(a.Raw - b.Raw);
    public static DomainValue<TDomain> operator &(DomainSignal<TDomain> a, DomainValue<TDomain> b) => new(a.Raw & b.Raw);
    public static DomainValue<TDomain> operator |(DomainSignal<TDomain> a, DomainValue<TDomain> b) => new(a.Raw | b.Raw);
    public static DomainValue<TDomain> operator ^(DomainSignal<TDomain> a, DomainValue<TDomain> b) => new(a.Raw ^ b.Raw);

    /// <summary>
    /// Explicitly cross a 1-bit or Gray-coded signal from <typeparamref name="TDomain"/> into
    /// <typeparamref name="TTarget"/> through a synthesized multi-flop <see cref="FFSynchronizer"/>.
    /// </summary>
    public DomainSignal<TTarget> CrossViaSynchronizer<TTarget>(
        RtlModule module,
        string? targetDomainName = null,
        int stages = 2,
        string? instanceName = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TTarget : struct, IClockDomainTag
    {
        ArgumentNullException.ThrowIfNull(module);
        string dstDom = targetDomainName ?? TTarget.DefaultName;
        var synced = new RtlSignal(Raw.Shape, $"{Raw.Name}_to_{dstDom}", Raw.InitBits, callerFile: callerFile, callerLine: callerLine);
        var ff = new FFSynchronizer(Raw, synced, dstDom, stages);
        if (string.IsNullOrWhiteSpace(instanceName))
            module.Submodules.Add(ff);
        else
            module.Submodules[instanceName] = ff;
        return new DomainSignal<TTarget>(synced);
    }

    /// <summary>
    /// Explicit unsafe escape hatch for verified CDC boundaries (e.g., quasi-static configuration registers).
    /// </summary>
    public DomainSignal<TTarget> UnsafeCrossUnchecked<TTarget>() where TTarget : struct, IClockDomainTag =>
        new(Raw);
}

/// <summary>
/// Compile-time domain-checked assignment scope returned by <see cref="RtlModule.TypedDomain{TDomain}"/>.
/// Guarantees that targets and right-hand-side expressions belong to <typeparamref name="TDomain"/>.
/// </summary>
public sealed class DomainScope<TDomain> where TDomain : struct, IClockDomainTag
{
    private readonly RtlModule module;
    public string DomainName { get; }

    internal DomainScope(RtlModule module, string domainName)
    {
        this.module = module;
        DomainName = domainName;
    }

    public void Next(
        DomainSignal<TDomain> target,
        DomainValue<TDomain> source,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        module.Domain(DomainName).Next(target.Raw, source.Raw, callerFile, callerLine);

    public void Drive(
        DomainSignal<TDomain> target,
        DomainValue<TDomain> source,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        module.Comb.Drive(target.Raw, source.Raw, callerFile, callerLine);

    public void Assert(
        DomainValue<TDomain> condition,
        string? message = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        module.Domain(DomainName).Assert(condition.Raw, message, callerFile, callerLine);

    public void Assume(
        DomainValue<TDomain> condition,
        string? message = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        module.Domain(DomainName).Assume(condition.Raw, message, callerFile, callerLine);

    public void Cover(
        DomainValue<TDomain> condition,
        string? message = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        module.Domain(DomainName).Cover(condition.Raw, message, callerFile, callerLine);

    public IfChain If(DomainValue<TDomain> condition, Action body) =>
        module.If(condition.Raw, body);
}
