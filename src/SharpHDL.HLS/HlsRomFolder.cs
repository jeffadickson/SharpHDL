using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;

namespace SharpHDL.HLS;

/// <summary>
/// Immutable ROM table synthesized at elaboration/compile time from a pure constant
/// initialization function, math expression, or pure <see cref="HardwareGraph"/> loop body.
/// Carries SHA-256 provenance (<c>MEM-004</c>).
/// </summary>
public sealed class RomTableArtifact
{
    public string Name { get; }
    public Shape ElementShape { get; }
    public int Depth { get; }
    public IReadOnlyList<BigInteger> Words { get; }
    public string Sha256Checksum { get; }
    public string SourceDescription { get; }

    internal RomTableArtifact(
        string name,
        Shape elementShape,
        int depth,
        IReadOnlyList<BigInteger> words,
        string sha256Checksum,
        string sourceDescription)
    {
        Name = name;
        ElementShape = elementShape;
        Depth = depth;
        Words = words;
        Sha256Checksum = sha256Checksum;
        SourceDescription = sourceDescription;
    }

    /// <summary>Materialize as an initialized <see cref="RtlMemory"/> ready for combinational or synchronous ROM reads.</summary>
    public RtlMemory ToRtlMemory(string? overrideName = null) =>
        new(ElementShape, Depth, overrideName ?? Name, Words);

    /// <summary>Materialize as a single-node <see cref="HardwareOperation.Lookup"/> Core IR graph.</summary>
    public (HardwareGraph Graph, int AddressInputId, int LookupOutputId) ToCoreLookupGraph(string addressPortName = "addr")
    {
        if (string.IsNullOrWhiteSpace(addressPortName))
            throw new ArgumentException("Address port name required.", nameof(addressPortName));

        int addrWidth = Depth <= 1 ? 1 : (int)((BigInteger)(Depth - 1)).GetBitLength();
        var nodes = new HardwareNode[]
        {
            new(0, HardwareOperation.Input, new HardwareType(addrWidth, false), Array.Empty<int>(), Name: addressPortName),
            new(1, HardwareOperation.Lookup, new HardwareType(ElementShape.Width, ElementShape.Signed), new[] { 0 }, Name: Name, Table: Words)
        };
        return (new HardwareGraph(nodes), 0, 1);
    }
}

/// <summary>
/// Synthesis-time ROM folding extending <see cref="HlsConstantFolder"/> from scalar literals
/// to pure constant-input array initialization loops and mathematical lookup tables.
/// Impure graphs (containing registers, external reads/writes, or non-index inputs) are rejected.
/// </summary>
public static class HlsRomFolder
{
    public static RomTableArtifact FoldFromFunction(
        string name,
        Shape elementShape,
        int depth,
        Func<int, BigInteger> generator,
        string sourceDescription = "pure-function")
    {
        ValidateParams(name, depth, sourceDescription);
        ArgumentNullException.ThrowIfNull(generator);

        var words = new BigInteger[depth];
        for (int i = 0; i < depth; i++)
            words[i] = elementShape.NormalizeBits(generator(i));

        return BuildArtifact(name, elementShape, depth, words, sourceDescription);
    }

    /// <summary>
    /// Evaluate a pure floating-point table formula at synthesis time using nearest-even fixed-point quantization,
    /// rejecting NaN, infinity, or overflow outside <paramref name="width"/> bits.
    /// </summary>
    public static RomTableArtifact FoldQuantizedDoubleTable(
        string name,
        int width,
        int fractionalBits,
        bool signed,
        int depth,
        Func<int, double> generator,
        string sourceDescription = "quantized-math-rom")
    {
        ValidateParams(name, depth, sourceDescription);
        ArgumentNullException.ThrowIfNull(generator);
        if (fractionalBits < 0 || fractionalBits > width)
            throw new ArgumentOutOfRangeException(nameof(fractionalBits));

        var shape = new Shape(width, signed);
        double scale = Math.Pow(2.0, fractionalBits);
        var minAllowed = shape.MinValue;
        var maxAllowed = shape.MaxValue;
        var words = new BigInteger[depth];

        for (int i = 0; i < depth; i++)
        {
            double raw = generator(i);
            if (double.IsNaN(raw) || double.IsInfinity(raw))
                throw new InvalidOperationException($"ROM '{name}' entry {i} produced non-finite value {raw}.");
            double scaled = Math.Round(raw * scale, MidpointRounding.ToEven);
            if (scaled < (double)minAllowed || scaled > (double)maxAllowed)
                throw new OverflowException($"ROM '{name}' entry {i} ({raw}) overflows {shape} with Q.{fractionalBits}.");
            words[i] = shape.NormalizeBits((BigInteger)scaled);
        }

        return BuildArtifact(name, shape, depth, words, sourceDescription);
    }

    /// <summary>
    /// Fold a pure <see cref="HardwareGraph"/> loop body parameterized solely by <paramref name="indexInputNodeId"/>
    /// over <c>0 .. depth - 1</c> using <see cref="HlsConstantFolder"/>, emitting an immutable ROM with no init FSM.
    /// </summary>
    public static RomTableArtifact FoldPureLoopGraph(
        string name,
        HardwareGraph loopBody,
        int indexInputNodeId,
        int valueOutputNodeId,
        int depth,
        bool signed = false,
        string sourceDescription = "pure-core-graph-loop")
    {
        ValidateParams(name, depth, sourceDescription);
        ArgumentNullException.ThrowIfNull(loopBody);
        if (loopBody.StateInputNodeIds.Count > 0)
            throw new NotSupportedException("Cannot ROM-fold a graph with stateful register inputs.");

        var byId = loopBody.Nodes.ToDictionary(n => n.Id);
        if (!byId.TryGetValue(indexInputNodeId, out var indexNode) || indexNode.Operation != HardwareOperation.Input)
            throw new ArgumentException("indexInputNodeId must identify a Core IR Input node.", nameof(indexInputNodeId));
        if (!byId.TryGetValue(valueOutputNodeId, out var outNode))
            throw new ArgumentException("Unknown valueOutputNodeId.", nameof(valueOutputNodeId));

        // Verify purity across all nodes reachable from valueOutputNodeId.
        var visited = new HashSet<int>();
        void CheckPure(int id)
        {
            if (!visited.Add(id)) return;
            var n = byId[id];
            if (n.Operation == HardwareOperation.Input && id != indexInputNodeId)
                throw new NotSupportedException($"ROM loop body depends on non-constant external input node {id} ('{n.Name}').");
            if (n.Operation is HardwareOperation.Register or HardwareOperation.MemoryRead or HardwareOperation.MemoryWrite)
                throw new NotSupportedException($"ROM loop body contains stateful/memory node {id} ({n.Operation}).");
            foreach (int opId in n.Operands)
                CheckPure(opId);
        }
        CheckPure(valueOutputNodeId);

        int outIdx = -1;
        for (int idx = 0; idx < loopBody.Nodes.Count; idx++)
        {
            if (loopBody.Nodes[idx].Id == valueOutputNodeId)
            {
                outIdx = idx;
                break;
            }
        }

        var shape = new Shape(outNode.Type.Width, signed);
        var words = new BigInteger[depth];
        var idxMask = (BigInteger.One << indexNode.Type.Width) - 1;

        for (int i = 0; i < depth; i++)
        {
            var substitutedNodes = loopBody.Nodes.Select(n =>
                n.Id == indexInputNodeId
                    ? n with { Operation = HardwareOperation.Constant, ConstantValue = ((BigInteger)i) & idxMask }
                    : n).ToArray();
            var folded = HlsConstantFolder.Fold(new HardwareGraph(substitutedNodes));
            var foldedOut = folded.Nodes[outIdx];
            if (foldedOut.Operation != HardwareOperation.Constant || !foldedOut.ConstantValue.HasValue)
                throw new InvalidOperationException($"ROM loop body did not fold to a constant at index {i}.");
            words[i] = shape.NormalizeBits(foldedOut.ConstantValue.Value);
        }

        return BuildArtifact(name, shape, depth, words, sourceDescription);
    }

    private static void ValidateParams(string name, int depth, string sourceDescription)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("ROM name must not be empty.", nameof(name));
        if (depth is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "ROM depth must be in 1..65536.");
        if (string.IsNullOrWhiteSpace(sourceDescription))
            throw new ArgumentException("Source description must not be empty.", nameof(sourceDescription));
    }

    private static RomTableArtifact BuildArtifact(
        string name,
        Shape elementShape,
        int depth,
        BigInteger[] words,
        string sourceDescription)
    {
        var sb = new StringBuilder();
        sb.Append(name).Append('|').Append(elementShape.Width).Append('|').Append(elementShape.Signed).Append('|').Append(depth);
        foreach (var w in words)
            sb.Append('|').Append(w.ToString(CultureInfo.InvariantCulture));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        string hex = Convert.ToHexString(hash).ToLowerInvariant();

        return new RomTableArtifact(
            name,
            elementShape,
            depth,
            new ReadOnlyCollection<BigInteger>(words),
            hex,
            sourceDescription);
    }
}
