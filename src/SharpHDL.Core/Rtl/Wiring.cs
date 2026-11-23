using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

public enum PortDirection
{
    In,
    Out
}

/// <summary>One member inside an Amaranth-style <see cref="Signature"/> (either a leaf port or nested signature).</summary>
public sealed record SignatureMember(
    string Name,
    PortDirection Direction,
    Shape? Shape = null,
    Signature? Nested = null,
    BigInteger? Init = null)
{
    public bool IsNested => Nested is not null;

    public SignatureMember Flip() => this with
    {
        Direction = Direction == PortDirection.In ? PortDirection.Out : PortDirection.In
    };
}

/// <summary>
/// Structural port-bundle specification modeled after Amaranth's <c>lib.wiring.Signature</c>.
/// Supports directional leaf signals, nested sub-signatures, and <see cref="Flip"/>.
/// </summary>
public sealed class Signature
{
    private readonly Dictionary<string, SignatureMember> members;

    public IReadOnlyList<SignatureMember> Members { get; }

    public Signature(IEnumerable<SignatureMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var list = new List<SignatureMember>();
        var map = new Dictionary<string, SignatureMember>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (string.IsNullOrWhiteSpace(member.Name))
                throw new ArgumentException("Signature member name must not be empty.");
            if (member.Shape is null && member.Nested is null)
                throw new ArgumentException($"Signature member '{member.Name}' needs either a Shape or Nested signature.");
            if (member.Shape is not null && member.Nested is not null)
                throw new ArgumentException($"Signature member '{member.Name}' cannot have both Shape and Nested signature.");
            if (!map.TryAdd(member.Name, member))
                throw new ArgumentException($"Duplicate signature member '{member.Name}'.");
            list.Add(member);
        }
        Members = new ReadOnlyCollection<SignatureMember>(list);
        this.members = map;
    }

    public static SignatureMember In(string name, Shape shape, BigInteger? init = null) =>
        new(name, PortDirection.In, Shape: shape, Init: init);

    public static SignatureMember Out(string name, Shape shape, BigInteger? init = null) =>
        new(name, PortDirection.Out, Shape: shape, Init: init);

    public static SignatureMember In(string name, Signature nested) =>
        new(name, PortDirection.In, Nested: nested);

    public static SignatureMember Out(string name, Signature nested) =>
        new(name, PortDirection.Out, Nested: nested);

    public SignatureMember this[string name] => members[name];

    /// <summary>Return a new signature with every member's direction flipped.</summary>
    public Signature Flip() => new(Members.Select(m => m.Flip()));

    /// <summary>Instantiate concrete <see cref="RtlSignal"/>s for this signature.</summary>
    public InterfaceObject Create(string? prefix = null) => new(this, prefix);

    /// <summary>Flatten all leaf ports with their effective direction after applying nested flips.</summary>
    public IReadOnlyList<(string Path, PortDirection Direction, Shape Shape, BigInteger? Init)> Flatten(bool flip = false)
    {
        var result = new List<(string, PortDirection, Shape, BigInteger?)>();
        Collect("", flip, result);
        return result;
    }

    private void Collect(string prefix, bool flip, List<(string, PortDirection, Shape, BigInteger?)> acc)
    {
        foreach (var m in Members)
        {
            var effectiveDir = flip
                ? (m.Direction == PortDirection.In ? PortDirection.Out : PortDirection.In)
                : m.Direction;
            string path = string.IsNullOrEmpty(prefix) ? m.Name : $"{prefix}__{m.Name}";
            if (m.Nested is not null)
                m.Nested.Collect(path, effectiveDir == PortDirection.In, acc);
            else
                acc.Add((path, effectiveDir, m.Shape!.Value, m.Init));
        }
    }
}

/// <summary>
/// Runtime port bundle instantiated from a <see cref="Signature"/>.
/// </summary>
public sealed class InterfaceObject
{
    private readonly Dictionary<string, RtlSignal> leafSignals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InterfaceObject> nestedInterfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (PortDirection Direction, RtlSignal Signal)> flattened = new(StringComparer.Ordinal);

    public Signature Signature { get; }
    public IReadOnlyDictionary<string, (PortDirection Direction, RtlSignal Signal)> LeafPorts => flattened;

    internal InterfaceObject(Signature signature, string? prefix, bool flip = false)
    {
        Signature = signature ?? throw new ArgumentNullException(nameof(signature));
        foreach (var m in signature.Members)
        {
            var effectiveDir = flip
                ? (m.Direction == PortDirection.In ? PortDirection.Out : PortDirection.In)
                : m.Direction;
            string signalName = string.IsNullOrEmpty(prefix) ? m.Name : $"{prefix}_{m.Name}";
            if (m.Nested is not null)
            {
                var sub = new InterfaceObject(m.Nested, signalName, effectiveDir == PortDirection.In);
                nestedInterfaces[m.Name] = sub;
                foreach (var (subPath, entry) in sub.LeafPorts)
                    flattened[$"{m.Name}__{subPath}"] = entry;
            }
            else
            {
                var sig = new RtlSignal(m.Shape!.Value, signalName, m.Init);
                leafSignals[m.Name] = sig;
                flattened[m.Name] = (effectiveDir, sig);
            }
        }
    }

    /// <summary>Access a leaf <see cref="RtlSignal"/> by member name.</summary>
    public RtlSignal Signal(string name) => leafSignals.TryGetValue(name, out var sig)
        ? sig
        : throw new KeyNotFoundException($"Interface has no leaf signal '{name}'.");

    /// <summary>Access a nested <see cref="InterfaceObject"/> by member name.</summary>
    public InterfaceObject Sub(string name) => nestedInterfaces.TryGetValue(name, out var sub)
        ? sub
        : throw new KeyNotFoundException($"Interface has no nested interface '{name}'.");

    /// <summary>All leaf signals in declaration order.</summary>
    public IReadOnlyList<RtlSignal> AllSignals => flattened.Values.Select(v => v.Signal).ToArray();
}

/// <summary>
/// Base class for signature-backed reusable hardware components, modeled after Amaranth's <c>lib.wiring.Component</c>.
/// </summary>
public abstract class Component : IElaboratable
{
    public Signature Signature { get; }
    public InterfaceObject Ports { get; }

    protected Component(Signature signature, string? prefix = null)
    {
        Signature = signature ?? throw new ArgumentNullException(nameof(signature));
        Ports = signature.Create(prefix);
    }

    protected RtlSignal Port(string name) => Ports.Signal(name);
    protected InterfaceObject SubPort(string name) => Ports.Sub(name);

    public abstract RtlModule Elaborate(IPlatform? platform);
}

/// <summary>
/// Signature-checked connection helper modeled after Amaranth's <c>lib.wiring.connect</c>.
/// Connects matching leaf signals automatically and rejects direction, shape, or member mismatches.
/// </summary>
public static class Wiring
{
    /// <summary>
    /// Connect two peer interfaces with complementary directions (<c>Out -&gt; In</c> and <c>In &lt;- Out</c>).
    /// Set <paramref name="passThrough"/> to <c>true</c> when forwarding a parent component's port directly
    /// to a child component's same-direction port (<c>In -&gt; In</c>, <c>Out &lt;- Out</c>).
    /// </summary>
    public static void Connect(RtlModule module, InterfaceObject first, InterfaceObject second, bool passThrough = false)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        if (first.LeafPorts.Count != second.LeafPorts.Count)
            throw new ArgumentException(
                $"Cannot connect interfaces with different port counts ({first.LeafPorts.Count} vs {second.LeafPorts.Count}).");

        foreach (var (path, (dirA, sigA)) in first.LeafPorts)
        {
            if (!second.LeafPorts.TryGetValue(path, out var entryB))
                throw new ArgumentException($"Target interface is missing port '{path}'.");
            var (dirB, sigB) = entryB;
            if (sigA.Shape != sigB.Shape)
                throw new ArgumentException(
                    $"Port '{path}' shape mismatch: {sigA.Shape} vs {sigB.Shape}.");

            if (!passThrough)
            {
                if (dirA == dirB)
                    throw new ArgumentException(
                        $"Peer port '{path}' has conflicting direction ({dirA} connected to {dirB}). Flip one signature or use passThrough.");
                if (dirA == PortDirection.Out)
                    module.Comb.Drive(sigB, sigA);
                else
                    module.Comb.Drive(sigA, sigB);
            }
            else
            {
                if (dirA != dirB)
                    throw new ArgumentException(
                        $"Pass-through port '{path}' must have matching directions ({dirA} vs {dirB}).");
                if (dirA == PortDirection.In)
                    module.Comb.Drive(sigB, sigA);
                else
                    module.Comb.Drive(sigA, sigB);
            }
        }
    }
}
