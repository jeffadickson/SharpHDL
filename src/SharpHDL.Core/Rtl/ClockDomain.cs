using System.Text.RegularExpressions;

namespace SharpHDL.Core.Rtl;

public enum ClockEdge
{
    Pos,
    Neg
}

/// <summary>
/// Explicit synchronous or asynchronous-reset clock domain, modeled after Amaranth's <c>ClockDomain</c>.
/// </summary>
public sealed class ClockDomain
{
    private static readonly Regex ValidDomain = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public string Name { get; }
    public ClockEdge ClkEdge { get; }
    public bool AsyncReset { get; }
    public bool Local { get; }
    public RtlSignal Clk { get; }
    public RtlSignal? Rst { get; }

    public ClockDomain(
        string name = "sync",
        ClockEdge clkEdge = ClockEdge.Pos,
        bool resetLess = false,
        bool asyncReset = false,
        bool local = false)
    {
        if (string.IsNullOrWhiteSpace(name) || !ValidDomain.IsMatch(name) || name == "comb")
            throw new ArgumentException($"Invalid clock domain name '{name}'.", nameof(name));
        Name = name;
        ClkEdge = clkEdge;
        AsyncReset = asyncReset;
        Local = local;
        Clk = RtlSignal.Bit($"{name}_clk");
        Rst = resetLess ? null : RtlSignal.Bit($"{name}_rst");
    }

    public static Value ClockSignal(string domain = "sync") => new ClockSignalValue(domain);
    public static Value ResetSignal(string domain = "sync") => new ResetSignalValue(domain);

    public override string ToString() =>
        $"ClockDomain({Name}, edge={ClkEdge}, asyncReset={AsyncReset}, resetLess={Rst is null})";
}

/// <summary>
/// Domain wrapper that renames clock domains inside an <see cref="IElaboratable"/>,
/// matching Amaranth's <c>DomainRenamer</c>.
/// </summary>
public sealed class DomainRenamer : IElaboratable
{
    public IReadOnlyDictionary<string, string> Map { get; }
    public IElaboratable Inner { get; }

    public DomainRenamer(string newSyncDomain, IElaboratable inner)
        : this(new Dictionary<string, string>(StringComparer.Ordinal) { ["sync"] = newSyncDomain }, inner)
    {
    }

    public DomainRenamer(IReadOnlyDictionary<string, string> map, IElaboratable inner)
    {
        Map = map ?? throw new ArgumentNullException(nameof(map));
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        foreach (var (from, to) in map)
        {
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to) || from == "comb" || to == "comb")
                throw new ArgumentException($"Invalid domain rename '{from}' -> '{to}'.");
        }
    }

    public RtlModule Elaborate(IPlatform? platform) => Inner.Elaborate(platform);
}

/// <summary>
/// Domain wrapper that injects a synchronous reset signal into a domain of an <see cref="IElaboratable"/>,
/// matching Amaranth's <c>ResetInserter</c>.
/// </summary>
public sealed class ResetInserter : IElaboratable
{
    public IReadOnlyDictionary<string, Value> Controls { get; }
    public IElaboratable Inner { get; }

    public ResetInserter(Value syncReset, IElaboratable inner)
        : this(new Dictionary<string, Value>(StringComparer.Ordinal) { ["sync"] = syncReset }, inner)
    {
    }

    public ResetInserter(IReadOnlyDictionary<string, Value> controls, IElaboratable inner)
    {
        Controls = controls ?? throw new ArgumentNullException(nameof(controls));
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public RtlModule Elaborate(IPlatform? platform) => Inner.Elaborate(platform);
}

/// <summary>
/// Domain wrapper that injects a clock-enable signal into a domain of an <see cref="IElaboratable"/>,
/// matching Amaranth's <c>EnableInserter</c>.
/// </summary>
public sealed class EnableInserter : IElaboratable
{
    public IReadOnlyDictionary<string, Value> Controls { get; }
    public IElaboratable Inner { get; }

    public EnableInserter(Value syncEnable, IElaboratable inner)
        : this(new Dictionary<string, Value>(StringComparer.Ordinal) { ["sync"] = syncEnable }, inner)
    {
    }

    public EnableInserter(IReadOnlyDictionary<string, Value> controls, IElaboratable inner)
    {
        Controls = controls ?? throw new ArgumentNullException(nameof(controls));
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public RtlModule Elaborate(IPlatform? platform) => Inner.Elaborate(platform);
}
