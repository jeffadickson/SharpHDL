using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Complemented And-Inverter Graph (AIG) literal (<c>PAR-005</c>).
/// Bit 0 stores polarity (<c>1 = inverted</c>); bits <c>[31:1]</c> store variable ID
/// (<c>Var = 0</c> is constant <c>False</c>/<c>True</c>).
/// </summary>
public readonly record struct AigLit(int Raw)
{
    public static readonly AigLit False = new(0);
    public static readonly AigLit True = new(1);

    public int Var => Raw >> 1;
    public bool IsInverted => (Raw & 1) != 0;
    public bool IsConst => (Raw >> 1) == 0;

    public static AigLit FromVar(int varId, bool inverted = false)
    {
        if (varId < 0) throw new ArgumentOutOfRangeException(nameof(varId));
        return new((varId << 1) | (inverted ? 1 : 0));
    }

    public static AigLit operator ~(AigLit lit) => new(lit.Raw ^ 1);

    public override string ToString() => IsConst
        ? (IsInverted ? "1" : "0")
        : (IsInverted ? $"~v{Var}" : $"v{Var}");
}

/// <summary>Topological 2-input AND node inside an AIG netlist.</summary>
public readonly record struct AigNode(int VarId, AigLit Left, AigLit Right);

/// <summary>Primary input bit-vector port on a lowered <see cref="GateNetlist"/>.</summary>
public sealed record GateSignalPort(string Name, Shape Shape, IReadOnlyList<int> VarIds);

/// <summary>Primary output bit-vector port on a lowered <see cref="GateNetlist"/>.</summary>
public sealed record GateOutputPort(string Name, Shape Shape, IReadOnlyList<AigLit> Bits);

/// <summary>Clock domain metadata preserved on a <see cref="GateNetlist"/>.</summary>
public sealed record GateDomainInfo(
    string Name,
    string ClkName,
    ClockEdge ClkEdge,
    string? RstName,
    bool AsyncReset,
    int? ResetInputVarId);

/// <summary>1-bit D flip-flop inside a lowered <see cref="GateNetlist"/>.</summary>
public sealed record GateDff(
    string SignalName,
    int BitIndex,
    string DomainName,
    int StateVarId,
    AigLit NextLit,
    bool InitBit,
    bool ResetLess,
    bool AsyncReset,
    int? ResetInputVarId);

/// <summary>Bit-blasted safety assertion attached to a domain or combinational logic.</summary>
public sealed record GateFormalAssert(string DomainName, AigLit Condition, string? Message);

/// <summary>Options controlling bit-blasting of RTL constructs into an AIG gate netlist.</summary>
public sealed record GateLoweringOptions(
    int MaxMemoryBits = 4096,
    int MaxGateCount = 2_000_000);

/// <summary>
/// Stable machine-readable gate netlist resource/depth metrics (<c>IR-006</c>, <c>IR-007</c>, <c>ENV-007</c>).
/// Analytical pre-technology-mapping counts are explicitly tagged <see cref="IsPreRouteAnalytical"/>.
/// </summary>
public sealed record GateMetrics(
    string DesignName,
    int PrimaryInputBits,
    int PrimaryOutputBits,
    int AndGateCount,
    int InvertedEdgeCount,
    int DffCount,
    int AsyncResetDffCount,
    int SyncResetDffCount,
    int ResetLessDffCount,
    int MaxLogicDepth,
    string? CriticalOutputName,
    int CriticalOutputBit,
    int EstimatedLut4UpperBound,
    int MemoryBitsLowered,
    string Sha256Digest,
    bool IsPreRouteAnalytical = true)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
}

/// <summary>Railway outcome of gate-level lowering.</summary>
public sealed record GateLoweringResult(
    bool Success,
    GateNetlist? Netlist,
    IReadOnlyList<string> Diagnostics)
{
    public static GateLoweringResult Ok(GateNetlist netlist) =>
        new(true, netlist, Array.Empty<string>());

    public static GateLoweringResult Fail(params string[] diagnostics) =>
        new(false, null, Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Hash-consed structural AIG builder providing canonical 1-bit and arbitrary-width bit-vector
/// synthesis with exact structural hashing (strashing) and constant folding.
/// </summary>
public sealed class AigBuilder
{
    private int nextVarId = 1; // 0 is constant false/true
    private readonly List<AigNode> gates = new();
    private readonly List<int> gateIndexByVar = new() { -1 }; // varId -> index in gates, or -1 for const/input
    private readonly Dictionary<(int LeftRaw, int RightRaw), AigLit> strash = new();

    public int VariableCount => nextVarId;
    public IReadOnlyList<AigNode> Gates => gates;
    internal IReadOnlyList<int> GateIndexByVar => gateIndexByVar;

    public AigLit AllocInputLit()
    {
        int id = AllocInputVar();
        return AigLit.FromVar(id);
    }

    public int AllocInputVar()
    {
        int id = nextVarId++;
        gateIndexByVar.Add(-1);
        return id;
    }

    public int[] AllocInputVector(int width)
    {
        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width));
        var vars = new int[width];
        for (int i = 0; i < width; i++) vars[i] = AllocInputVar();
        return vars;
    }

    public static AigLit Not(AigLit a) => ~a;

    public AigLit And(AigLit a, AigLit b)
    {
        if (a == AigLit.False || b == AigLit.False || a.Raw == (b.Raw ^ 1))
            return AigLit.False;
        if (a == AigLit.True) return b;
        if (b == AigLit.True) return a;
        if (a == b) return a;

        if (a.Raw > b.Raw)
            (a, b) = (b, a);

        var key = (a.Raw, b.Raw);
        if (strash.TryGetValue(key, out var cached))
            return cached;

        int varId = nextVarId++;
        int gateIdx = gates.Count;
        gates.Add(new AigNode(varId, a, b));
        gateIndexByVar.Add(gateIdx);
        var lit = AigLit.FromVar(varId);
        strash[key] = lit;
        return lit;
    }

    public AigLit Or(AigLit a, AigLit b) => ~And(~a, ~b);

    public AigLit Xor(AigLit a, AigLit b)
    {
        if (a == AigLit.False) return b;
        if (a == AigLit.True) return ~b;
        if (b == AigLit.False) return a;
        if (b == AigLit.True) return ~a;
        if (a == b) return AigLit.False;
        if (a.Raw == (b.Raw ^ 1)) return AigLit.True;
        return Or(And(a, ~b), And(~a, b));
    }

    public AigLit Xnor(AigLit a, AigLit b) => ~Xor(a, b);

    public AigLit Mux(AigLit sel, AigLit whenTrue, AigLit whenFalse)
    {
        if (sel == AigLit.True) return whenTrue;
        if (sel == AigLit.False) return whenFalse;
        if (whenTrue == whenFalse) return whenTrue;
        if (whenTrue == AigLit.True && whenFalse == AigLit.False) return sel;
        if (whenTrue == AigLit.False && whenFalse == AigLit.True) return ~sel;
        return Or(And(sel, whenTrue), And(~sel, whenFalse));
    }

    public static AigLit[] ConstBits(BigInteger rawBits, int width)
    {
        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width));
        var bits = new AigLit[width];
        var cur = rawBits;
        for (int i = 0; i < width; i++)
        {
            bits[i] = !cur.IsEven ? AigLit.True : AigLit.False;
            cur >>= 1;
        }
        return bits;
    }

    public static AigLit[] Resize(AigLit[] src, bool srcSigned, int targetWidth)
    {
        if (targetWidth < 1) throw new ArgumentOutOfRangeException(nameof(targetWidth));
        if (src.Length == targetWidth) return src;
        var res = new AigLit[targetWidth];
        int copy = Math.Min(src.Length, targetWidth);
        for (int i = 0; i < copy; i++) res[i] = src[i];
        var fill = srcSigned ? src[^1] : AigLit.False;
        for (int i = copy; i < targetWidth; i++) res[i] = fill;
        return res;
    }

    public static AigLit[] Slice(AigLit[] src, int start, int width)
    {
        var res = new AigLit[width];
        Array.Copy(src, start, res, 0, width);
        return res;
    }

    public static AigLit[] Concat(IReadOnlyList<AigLit[]> parts)
    {
        int total = 0;
        foreach (var p in parts) total += p.Length;
        var res = new AigLit[total];
        int offset = 0;
        foreach (var p in parts)
        {
            Array.Copy(p, 0, res, offset, p.Length);
            offset += p.Length;
        }
        return res;
    }

    public static AigLit[] Replicate(AigLit[] src, int count)
    {
        var res = new AigLit[src.Length * count];
        for (int i = 0; i < count; i++)
            Array.Copy(src, 0, res, i * src.Length, src.Length);
        return res;
    }

    public static AigLit[] BitNot(AigLit[] src)
    {
        var res = new AigLit[src.Length];
        for (int i = 0; i < src.Length; i++) res[i] = ~src[i];
        return res;
    }

    public AigLit[] BitAnd(AigLit[] a, AigLit[] b)
    {
        var res = new AigLit[a.Length];
        for (int i = 0; i < a.Length; i++) res[i] = And(a[i], b[i]);
        return res;
    }

    public AigLit[] BitOr(AigLit[] a, AigLit[] b)
    {
        var res = new AigLit[a.Length];
        for (int i = 0; i < a.Length; i++) res[i] = Or(a[i], b[i]);
        return res;
    }

    public AigLit[] BitXor(AigLit[] a, AigLit[] b)
    {
        var res = new AigLit[a.Length];
        for (int i = 0; i < a.Length; i++) res[i] = Xor(a[i], b[i]);
        return res;
    }

    public AigLit ReduceTree(IReadOnlyList<AigLit> bits, bool isOr, bool isXor = false)
    {
        if (bits.Count == 0) return isOr || isXor ? AigLit.False : AigLit.True;
        var cur = bits.ToArray();
        while (cur.Length > 1)
        {
            int nextLen = (cur.Length + 1) / 2;
            var next = new AigLit[nextLen];
            for (int i = 0; i < cur.Length / 2; i++)
            {
                next[i] = isXor ? Xor(cur[2 * i], cur[2 * i + 1])
                    : isOr ? Or(cur[2 * i], cur[2 * i + 1])
                    : And(cur[2 * i], cur[2 * i + 1]);
            }
            if ((cur.Length & 1) != 0)
                next[^1] = cur[^1];
            cur = next;
        }
        return cur[0];
    }

    public AigLit Any(AigLit[] bits) => ReduceTree(bits, isOr: true);
    public AigLit All(AigLit[] bits) => ReduceTree(bits, isOr: false);
    public AigLit XorReduce(AigLit[] bits) => ReduceTree(bits, isOr: false, isXor: true);

    public AigLit[] RippleAdd(AigLit[] a, AigLit[] b, AigLit carryIn, out AigLit carryOut)
    {
        if (a.Length != b.Length) throw new ArgumentException("Width mismatch in RippleAdd.");
        var sum = new AigLit[a.Length];
        var carry = carryIn;
        for (int i = 0; i < a.Length; i++)
        {
            var axb = Xor(a[i], b[i]);
            sum[i] = Xor(axb, carry);
            carry = Or(And(a[i], b[i]), And(carry, axb));
        }
        carryOut = carry;
        return sum;
    }

    public AigLit[] Add(AigLit[] a, AigLit[] b) => RippleAdd(a, b, AigLit.False, out _);

    public AigLit[] Sub(AigLit[] a, AigLit[] b) => RippleAdd(a, BitNot(b), AigLit.True, out _);

    public AigLit[] Negate(AigLit[] src, bool srcSigned, int resultWidth)
    {
        var ext = Resize(src, srcSigned, resultWidth);
        var zero = ConstBits(BigInteger.Zero, resultWidth);
        return RippleAdd(BitNot(ext), zero, AigLit.True, out _);
    }

    public AigLit[] Multiply(AigLit[] a, bool aSigned, AigLit[] b, bool bSigned, int resultWidth)
    {
        var lhs = Resize(a, aSigned, resultWidth);
        var rhs = Resize(b, bSigned, resultWidth);
        var acc = ConstBits(BigInteger.Zero, resultWidth);

        for (int i = 0; i < resultWidth; i++)
        {
            if (rhs[i] == AigLit.False) continue;
            var partial = new AigLit[resultWidth];
            for (int bit = 0; bit < i; bit++)
                partial[bit] = AigLit.False;
            for (int j = 0; j + i < resultWidth; j++)
                partial[i + j] = And(lhs[j], rhs[i]);
            acc = Add(acc, partial);
        }

        return acc;
    }

    public AigLit[] ShiftLeft(AigLit[] left, bool leftSigned, AigLit[] right, int resultWidth)
    {
        var cur = Resize(left, leftSigned, resultWidth);
        if (TryEvalConst(right, out var constAmt))
        {
            if (constAmt >= resultWidth) return ConstBits(BigInteger.Zero, resultWidth);
            int s = (int)constAmt;
            if (s == 0) return cur;
            var shifted = new AigLit[resultWidth];
            for (int i = 0; i < s; i++) shifted[i] = AigLit.False;
            for (int i = s; i < resultWidth; i++) shifted[i] = cur[i - s];
            return shifted;
        }

        int kLimit = 0;
        while ((1L << kLimit) < resultWidth && kLimit < 30) kLimit++;
        int stages = Math.Min(kLimit, right.Length);

        for (int k = 0; k < stages; k++)
        {
            int step = 1 << k;
            var next = new AigLit[resultWidth];
            for (int b = 0; b < resultWidth; b++)
            {
                var fromLower = b >= step ? cur[b - step] : AigLit.False;
                next[b] = Mux(right[k], fromLower, cur[b]);
            }
            cur = next;
        }

        if (right.Length > kLimit)
        {
            var overflow = Any(Slice(right, kLimit, right.Length - kLimit));
            var notOvf = ~overflow;
            for (int b = 0; b < resultWidth; b++)
                cur[b] = And(notOvf, cur[b]);
        }

        return cur;
    }

    public AigLit[] ShiftRight(AigLit[] left, bool leftSigned, AigLit[] right, int resultWidth)
    {
        var cur = left;
        var fill = leftSigned ? left[^1] : AigLit.False;
        if (TryEvalConst(right, out var constAmt))
        {
            if (constAmt >= cur.Length)
            {
                var filled = new AigLit[cur.Length];
                Array.Fill(filled, fill);
                return Resize(filled, leftSigned, resultWidth);
            }
            int s = (int)constAmt;
            if (s == 0) return Resize(cur, leftSigned, resultWidth);
            var shifted = new AigLit[cur.Length];
            for (int i = 0; i < cur.Length; i++)
                shifted[i] = i + s < cur.Length ? cur[i + s] : fill;
            return Resize(shifted, leftSigned, resultWidth);
        }

        int kLimit = 0;
        while ((1L << kLimit) < cur.Length && kLimit < 30) kLimit++;
        int stages = Math.Min(kLimit, right.Length);

        for (int k = 0; k < stages; k++)
        {
            int step = 1 << k;
            var next = new AigLit[cur.Length];
            for (int b = 0; b < cur.Length; b++)
            {
                var fromUpper = b + step < cur.Length ? cur[b + step] : fill;
                next[b] = Mux(right[k], fromUpper, cur[b]);
            }
            cur = next;
        }

        if (right.Length > kLimit)
        {
            var overflow = Any(Slice(right, kLimit, right.Length - kLimit));
            for (int b = 0; b < cur.Length; b++)
                cur[b] = Mux(overflow, fill, cur[b]);
        }

        return Resize(cur, leftSigned, resultWidth);
    }

    public AigLit CompareEqual(AigLit[] a, AigLit[] b)
    {
        int w = Math.Max(a.Length, b.Length);
        var xnor = new AigLit[w];
        for (int i = 0; i < w; i++)
            xnor[i] = Xnor(a[i], b[i]);
        return All(xnor);
    }

    public AigLit CompareLessThan(AigLit[] a, bool aSigned, AigLit[] b, bool bSigned)
    {
        bool signed = aSigned || bSigned;
        int w = Math.Max(a.Length, b.Length);
        if (aSigned != bSigned) w++;
        var lhs = Resize(a, aSigned, w).ToArray();
        var rhs = Resize(b, bSigned, w).ToArray();
        if (signed)
        {
            lhs[^1] = ~lhs[^1];
            rhs[^1] = ~rhs[^1];
        }
        _ = RippleAdd(lhs, BitNot(rhs), AigLit.True, out var carryOut);
        return ~carryOut;
    }

    public AigLit[] MuxVector(AigLit cond, AigLit[] whenTrue, AigLit[] whenFalse)
    {
        if (whenTrue.Length != whenFalse.Length)
            throw new ArgumentException("Mux branch width mismatch.");
        if (cond == AigLit.True) return whenTrue;
        if (cond == AigLit.False) return whenFalse;
        var res = new AigLit[whenTrue.Length];
        for (int i = 0; i < res.Length; i++)
            res[i] = Mux(cond, whenTrue[i], whenFalse[i]);
        return res;
    }

    public AigLit[] LookupMuxTree(AigLit[] addrBits, IReadOnlyList<AigLit[]> tableWords, int elementWidth)
    {
        if (tableWords.Count == 0)
            return ConstBits(BigInteger.Zero, elementWidth);

        int depth = tableWords.Count;
        var zeroWord = ConstBits(BigInteger.Zero, elementWidth);

        AigLit[] EvalRec(int level, int baseIdx)
        {
            if (level < 0)
                return baseIdx < depth ? tableWords[baseIdx] : zeroWord;
            int stride = 1 << level;
            if (baseIdx + stride >= depth)
            {
                // High addresses past depth yield 0 when bit is 1.
                var lowBranch = EvalRec(level - 1, baseIdx);
                return MuxVector(addrBits[level], zeroWord, lowBranch);
            }
            var lo = EvalRec(level - 1, baseIdx);
            var hi = EvalRec(level - 1, baseIdx + stride);
            return MuxVector(addrBits[level], hi, lo);
        }

        // Clamp if addrBits has more bits than needed for depth.
        int activeBits = depth <= 1 ? 0 : (int)((BigInteger)(depth - 1)).GetBitLength();
        int usedBits = Math.Min(activeBits, addrBits.Length);
        var core = EvalRec(usedBits - 1, 0);
        if (addrBits.Length > usedBits)
        {
            var outOfRange = Any(Slice(addrBits, usedBits, addrBits.Length - usedBits));
            core = MuxVector(outOfRange, zeroWord, core);
        }
        return core;
    }

    public static bool TryEvalConst(AigLit[] bits, out BigInteger value)
    {
        value = BigInteger.Zero;
        for (int i = 0; i < bits.Length; i++)
        {
            if (!bits[i].IsConst) return false;
            if (bits[i].IsInverted) value |= BigInteger.One << i;
        }
        return true;
    }
}

/// <summary>
/// Structural AIG gate-level netlist lowered from a multi-clock <see cref="RtlDesign"/>
/// or canonical <see cref="HardwareGraph"/> (<c>PAR-005</c>, <c>IR-006</c>, <c>IR-007</c>, <c>VER-005</c>).
/// </summary>
public sealed class GateNetlist
{
    public string Name { get; }
    public int VariableCount { get; }
    public IReadOnlyList<GateDomainInfo> Domains { get; }
    public IReadOnlyList<GateSignalPort> Inputs { get; }
    public IReadOnlyList<GateOutputPort> Outputs { get; }
    public IReadOnlyList<AigNode> AndGates { get; }
    public IReadOnlyList<GateDff> Dffs { get; }
    public IReadOnlyList<GateFormalAssert> Assertions { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<AigLit>> TrackedSignals { get; }
    public GateMetrics Metrics { get; }

    internal GateNetlist(
        string name,
        int variableCount,
        IReadOnlyList<GateDomainInfo> domains,
        IReadOnlyList<GateSignalPort> inputs,
        IReadOnlyList<GateOutputPort> outputs,
        IReadOnlyList<AigNode> andGates,
        IReadOnlyList<GateDff> dffs,
        IReadOnlyList<GateFormalAssert> assertions,
        IReadOnlyDictionary<string, IReadOnlyList<AigLit>> trackedSignals,
        GateMetrics metrics)
    {
        Name = name;
        VariableCount = variableCount;
        Domains = domains;
        Inputs = inputs;
        Outputs = outputs;
        AndGates = andGates;
        Dffs = dffs;
        Assertions = assertions;
        TrackedSignals = trackedSignals;
        Metrics = metrics;
    }

    /// <summary>
    /// Wraps a purely combinational <see cref="AigBuilder"/> (for example, an equivalence miter)
    /// into a <see cref="GateNetlist"/> with computed analytical gate metrics.
    /// </summary>
    public static GateNetlist FromCombinationalAig(
        string name,
        AigBuilder aig,
        IReadOnlyList<GateSignalPort> inputs,
        IReadOnlyList<GateOutputPort> outputs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(aig);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(outputs);

        var metrics = ComputeMetrics(name, aig, inputs, outputs, Array.Empty<GateDff>(), 0);
        return new GateNetlist(
            name,
            aig.VariableCount,
            Array.Empty<GateDomainInfo>(),
            Array.AsReadOnly(inputs.ToArray()),
            Array.AsReadOnly(outputs.ToArray()),
            Array.AsReadOnly(aig.Gates.ToArray()),
            Array.Empty<GateDff>(),
            Array.Empty<GateFormalAssert>(),
            new ReadOnlyDictionary<string, IReadOnlyList<AigLit>>(
                new Dictionary<string, IReadOnlyList<AigLit>>(StringComparer.Ordinal)),
            metrics);
    }

    /// <summary>
    /// Lower an elaborated <see cref="RtlDesign"/> into a structural AIG netlist.
    /// Validates blackbox absence and memory size/domain limits before building gates.
    /// </summary>
    public static GateLoweringResult Lower(RtlDesign design, GateLoweringOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(design);
        options ??= new GateLoweringOptions();
        if (options.MaxMemoryBits < 0 || options.MaxGateCount < 1)
            return GateLoweringResult.Fail("Invalid GateLoweringOptions limits.");

        var errors = new List<string>();
        if (design.AllInstances.Count > 0)
            errors.Add($"Gate-level lowering cannot bit-blast {design.AllInstances.Count} external blackbox instance(s) without structural definitions.");

        long totalMemBits = 0;
        foreach (var mem in design.AllMemories)
        {
            long bits = (long)mem.Depth * mem.ElementShape.Width;
            totalMemBits += bits;
            if (bits > options.MaxMemoryBits)
                errors.Add($"Memory '{mem.Name}' ({mem.Depth}x{mem.ElementShape.Width} = {bits} bits) exceeds MaxMemoryBits={options.MaxMemoryBits}.");
            var writeDoms = mem.WritePorts.Select(w => w.Domain).Distinct(StringComparer.Ordinal).ToArray();
            if (writeDoms.Length > 1)
                errors.Add($"Memory '{mem.Name}' has write ports in multiple domains ({string.Join(", ", writeDoms)}), unsupported by single-clock DFF array lowering.");
        }

        if (errors.Count > 0)
            return new GateLoweringResult(false, null, Array.AsReadOnly(errors.ToArray()));

        var aig = new AigBuilder();
        var signalBits = new Dictionary<RtlSignal, AigLit[]>();
        var inputPorts = new List<GateSignalPort>();
        var outputPorts = new List<GateOutputPort>();
        var domainInfos = new List<GateDomainInfo>();
        var dffs = new List<GateDff>();

        var domainSignals = new HashSet<RtlSignal>();
        var domainRstVars = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            domainSignals.Add(dom.Clk);
            int? rstVar = null;
            if (dom.Rst is not null)
            {
                domainSignals.Add(dom.Rst);
                rstVar = aig.AllocInputVar();
                signalBits[dom.Rst] = new[] { AigLit.FromVar(rstVar.Value) };
                domainRstVars[dom.Name] = rstVar.Value;
            }
            domainInfos.Add(new GateDomainInfo(dom.Name, dom.Clk.Name, dom.ClkEdge, dom.Rst?.Name, dom.AsyncReset, rstVar));
        }

        // 1. Allocate primary input variables.
        foreach (var p in design.Top.Ports)
        {
            if (p.Direction != PortDirection.In || domainSignals.Contains(p.Signal)) continue;
            var vars = aig.AllocInputVector(p.Signal.Width);
            inputPorts.Add(new GateSignalPort(p.Signal.Name, p.Signal.Shape, Array.AsReadOnly(vars)));
            signalBits[p.Signal] = vars.Select(v => AigLit.FromVar(v)).ToArray();
        }

        // 2. Allocate state variables for synchronous registers.
        var syncRegVars = new Dictionary<RtlSignal, int[]>();
        foreach (var (domName, drivers) in design.AllSyncDrivers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var sig in drivers.Keys.OrderBy(s => s.Id))
            {
                var vars = aig.AllocInputVector(sig.Width);
                syncRegVars[sig] = vars;
                signalBits[sig] = vars.Select(v => AigLit.FromVar(v)).ToArray();
            }
        }

        // 3. Allocate state variables for bit-blasted memory words and sync read ports.
        var memCellVars = new Dictionary<LoweredMemory, int[][]>();
        var syncMemReadVars = new Dictionary<LoweredMemoryReadPort, int[]>();
        foreach (var mem in design.AllMemories)
        {
            int w = mem.ElementShape.Width;
            var cellVars = new int[mem.Depth][];
            for (int r = 0; r < mem.Depth; r++)
                cellVars[r] = aig.AllocInputVector(w);
            memCellVars[mem] = cellVars;

            foreach (var rp in mem.ReadPorts)
            {
                if (rp.Domain != "comb")
                {
                    var rVars = aig.AllocInputVector(w);
                    syncMemReadVars[rp] = rVars;
                    signalBits[rp.Data] = rVars.Select(v => AigLit.FromVar(v)).ToArray();
                }
            }
        }

        // Helper for expression DAG bit-blasting with ReferenceEquality memoization.
        var memo = new Dictionary<Value, AigLit[]>(ReferenceEqualityComparer.Instance);
        AigLit[] LowerExpr(Value v)
        {
            if (v is Const c)
                return AigBuilder.ConstBits(c.RawBits, c.Width);
            if (v is RtlSignal s)
            {
                if (signalBits.TryGetValue(s, out var existing))
                    return existing;
                var def = AigBuilder.ConstBits(s.InitBits, s.Width);
                signalBits[s] = def;
                return def;
            }
            if (memo.TryGetValue(v, out var cached))
                return cached;

            AigLit[] res;
            switch (v)
            {
                case CastValue cast:
                    res = LowerExpr(cast.Source);
                    break;
                case ResizeValue r:
                    res = AigBuilder.Resize(LowerExpr(r.Source), r.Source.Signed, r.Width);
                    break;
                case SliceValue sl:
                    res = AigBuilder.Slice(LowerExpr(sl.Source), sl.Start, sl.Width);
                    break;
                case ConcatValue cat:
                    res = AigBuilder.Concat(cat.Parts.Select(LowerExpr).ToArray());
                    break;
                case ReplicateValue rep:
                    res = AigBuilder.Replicate(LowerExpr(rep.Source), rep.Count);
                    break;
                case UnaryValue u:
                {
                    var op = LowerExpr(u.Operand);
                    res = u.Op switch
                    {
                        UnaryOp.Not => AigBuilder.BitNot(op),
                        UnaryOp.Negate => aig.Negate(op, u.Operand.Signed, u.Width),
                        UnaryOp.Bool or UnaryOp.Any => new[] { aig.Any(op) },
                        UnaryOp.All => new[] { aig.All(op) },
                        UnaryOp.XorReduce => new[] { aig.XorReduce(op) },
                        _ => throw new NotSupportedException($"Unsupported unary gate op {u.Op}")
                    };
                    break;
                }
                case BinaryValue b:
                {
                    var l = LowerExpr(b.Left);
                    var r = LowerExpr(b.Right);
                    res = b.Op switch
                    {
                        BinaryOp.Add => aig.Add(AigBuilder.Resize(l, b.Left.Signed, b.Width), AigBuilder.Resize(r, b.Right.Signed, b.Width)),
                        BinaryOp.Sub => aig.Sub(AigBuilder.Resize(l, b.Left.Signed, b.Width), AigBuilder.Resize(r, b.Right.Signed, b.Width)),
                        BinaryOp.Mul => aig.Multiply(l, b.Left.Signed, r, b.Right.Signed, b.Width),
                        BinaryOp.And => aig.BitAnd(AigBuilder.Resize(l, b.Left.Signed, b.Width), AigBuilder.Resize(r, b.Right.Signed, b.Width)),
                        BinaryOp.Or => aig.BitOr(AigBuilder.Resize(l, b.Left.Signed, b.Width), AigBuilder.Resize(r, b.Right.Signed, b.Width)),
                        BinaryOp.Xor => aig.BitXor(AigBuilder.Resize(l, b.Left.Signed, b.Width), AigBuilder.Resize(r, b.Right.Signed, b.Width)),
                        BinaryOp.Shl => aig.ShiftLeft(l, b.Left.Signed, r, b.Width),
                        BinaryOp.Shr => aig.ShiftRight(l, b.Left.Signed, r, b.Width),
                        BinaryOp.Eq => new[] { aig.CompareEqual(AigBuilder.Resize(l, b.Left.Signed, Math.Max(l.Length, r.Length) + (b.Left.Signed != b.Right.Signed ? 1 : 0)), AigBuilder.Resize(r, b.Right.Signed, Math.Max(l.Length, r.Length) + (b.Left.Signed != b.Right.Signed ? 1 : 0))) },
                        BinaryOp.Ne => new[] { ~aig.CompareEqual(AigBuilder.Resize(l, b.Left.Signed, Math.Max(l.Length, r.Length) + (b.Left.Signed != b.Right.Signed ? 1 : 0)), AigBuilder.Resize(r, b.Right.Signed, Math.Max(l.Length, r.Length) + (b.Left.Signed != b.Right.Signed ? 1 : 0))) },
                        BinaryOp.Lt => new[] { aig.CompareLessThan(l, b.Left.Signed, r, b.Right.Signed) },
                        BinaryOp.Le => new[] { ~aig.CompareLessThan(r, b.Right.Signed, l, b.Left.Signed) },
                        BinaryOp.Gt => new[] { aig.CompareLessThan(r, b.Right.Signed, l, b.Left.Signed) },
                        BinaryOp.Ge => new[] { ~aig.CompareLessThan(l, b.Left.Signed, r, b.Right.Signed) },
                        _ => throw new NotSupportedException($"Unsupported binary gate op {b.Op}")
                    };
                    break;
                }
                case MuxValue m:
                {
                    var condBit = aig.Any(LowerExpr(m.Condition));
                    var wt = AigBuilder.Resize(LowerExpr(m.WhenTrue), m.WhenTrue.Signed, m.Width);
                    var wf = AigBuilder.Resize(LowerExpr(m.WhenFalse), m.WhenFalse.Signed, m.Width);
                    res = aig.MuxVector(condBit, wt, wf);
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported RTL value {v.GetType().Name}");
            }

            memo[v] = res;
            return res;
        }

        // 4. Topologically lower combinational signals & async memory reads.
        var combMemReads = design.AllMemories
            .SelectMany(m => m.ReadPorts.Where(rp => rp.Domain == "comb").Select(rp => (Mem: m, Port: rp)))
            .ToDictionary(x => x.Port.Data);

        var visitedSignals = new HashSet<RtlSignal>();
        var depSeen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        void VisitComb(RtlSignal sig)
        {
            if (!visitedSignals.Add(sig)) return;
            if (design.AllCombDrivers.TryGetValue(sig, out var expr))
            {
                var deps = new HashSet<RtlSignal>();
                depSeen.Clear();
                CollectReadSignals(expr, deps, depSeen);
                foreach (var d in deps) VisitComb(d);
                signalBits[sig] = AigBuilder.Resize(LowerExpr(expr), expr.Signed, sig.Width);
            }
            else if (combMemReads.TryGetValue(sig, out var entry))
            {
                VisitComb(entry.Port.Addr);
                var addrBits = signalBits[entry.Port.Addr];
                var words = memCellVars[entry.Mem]
                    .Select(vars => vars.Select(v => AigLit.FromVar(v)).ToArray())
                    .ToArray();
                signalBits[sig] = aig.LookupMuxTree(addrBits, words, entry.Mem.ElementShape.Width);
            }
        }

        foreach (var sig in design.AllCombDrivers.Keys.OrderBy(s => s.Id))
            VisitComb(sig);
        foreach (var sig in combMemReads.Keys.OrderBy(s => s.Id))
            VisitComb(sig);

        // 5. Lower synchronous register DFF next-state cones.
        foreach (var (domName, drivers) in design.AllSyncDrivers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var dom = design.Domains[domName];
            domainRstVars.TryGetValue(domName, out int rstVarId);
            bool hasRst = dom.Rst is not null;

            foreach (var (sig, nextExpr) in drivers.OrderBy(kv => kv.Key.Id))
            {
                var regVars = syncRegVars[sig];
                var nextVec = AigBuilder.Resize(LowerExpr(nextExpr), nextExpr.Signed, sig.Width);

                for (int bit = 0; bit < sig.Width; bit++)
                {
                    bool initBit = ((sig.InitBits >> bit) & 1) != 0;
                    AigLit finalNext = nextVec[bit];
                    if (hasRst && !sig.ResetLess && !dom.AsyncReset)
                    {
                        var rstLit = AigLit.FromVar(rstVarId);
                        finalNext = aig.Mux(rstLit, initBit ? AigLit.True : AigLit.False, finalNext);
                    }
                    dffs.Add(new GateDff(
                        sig.Name,
                        bit,
                        domName,
                        regVars[bit],
                        finalNext,
                        initBit,
                        sig.ResetLess,
                        dom.AsyncReset && !sig.ResetLess,
                        (hasRst && !sig.ResetLess) ? rstVarId : null));
                }
            }
        }

        // 6. Lower bit-blasted memory write ports and synchronous read ports into DFFs.
        foreach (var mem in design.AllMemories)
        {
            int w = mem.ElementShape.Width;
            int addrW = mem.Depth <= 1 ? 1 : (int)((BigInteger)(mem.Depth - 1)).GetBitLength();
            var cellVars = memCellVars[mem];

            // Precompute current and post-write cell vectors.
            var curWords = cellVars.Select(vars => vars.Select(v => AigLit.FromVar(v)).ToArray()).ToArray();
            var postWords = curWords.Select(arr => (AigLit[])arr.Clone()).ToArray();

            string writeDom = mem.WritePorts.Count > 0 ? mem.WritePorts[0].Domain : "sync";
            if (mem.WritePorts.Count > 0)
            {
                for (int row = 0; row < mem.Depth; row++)
                {
                    var rowConst = AigBuilder.ConstBits(row, addrW);
                    var nextRowVec = postWords[row];
                    foreach (var wp in mem.WritePorts)
                    {
                        var enLit = aig.Any(LowerExpr(wp.En));
                        var addrVec = AigBuilder.Resize(LowerExpr(wp.Addr), false, addrW);
                        var wDataVec = AigBuilder.Resize(LowerExpr(wp.Data), mem.ElementShape.Signed, w);
                        var hit = aig.And(enLit, aig.CompareEqual(addrVec, rowConst));
                        nextRowVec = aig.MuxVector(hit, wDataVec, nextRowVec);
                    }
                    postWords[row] = nextRowVec;

                    for (int bit = 0; bit < w; bit++)
                    {
                        bool initBit = ((mem.Init[row] >> bit) & 1) != 0;
                        dffs.Add(new GateDff(
                            $"{mem.Name}_r{row}",
                            bit,
                            writeDom,
                            cellVars[row][bit],
                            nextRowVec[bit],
                            initBit,
                            ResetLess: true,
                            AsyncReset: false,
                            ResetInputVarId: null));
                    }
                }
            }

            foreach (var rp in mem.ReadPorts.Where(r => r.Domain != "comb"))
            {
                var rVars = syncMemReadVars[rp];
                var curData = rVars.Select(v => AigLit.FromVar(v)).ToArray();
                var enLit = aig.Any(LowerExpr(rp.En));
                var addrVec = AigBuilder.Resize(LowerExpr(rp.Addr), false, addrW);
                var lookupWords = rp.Transparent ? postWords : curWords;
                var readVal = aig.LookupMuxTree(addrVec, lookupWords, w);
                var nextRead = aig.MuxVector(enLit, readVal, curData);

                for (int bit = 0; bit < w; bit++)
                {
                    bool initBit = ((rp.Data.InitBits >> bit) & 1) != 0;
                    dffs.Add(new GateDff(
                        rp.Data.Name,
                        bit,
                        rp.Domain,
                        rVars[bit],
                        nextRead[bit],
                        initBit,
                        ResetLess: true,
                        AsyncReset: false,
                        ResetInputVarId: null));
                }
            }
        }

        // 7. Collect primary outputs & assertions.
        foreach (var p in design.Top.Ports.Where(p => p.Direction == PortDirection.Out))
        {
            var bits = signalBits.TryGetValue(p.Signal, out var existing)
                ? existing
                : AigBuilder.ConstBits(p.Signal.InitBits, p.Signal.Width);
            outputPorts.Add(new GateOutputPort(p.Signal.Name, p.Signal.Shape, Array.AsReadOnly(bits)));
        }

        var assertions = new List<GateFormalAssert>();
        foreach (var fc in design.AllFormalChecks.Where(c => c.Kind == FormalKind.Assert))
        {
            var condLit = aig.Any(LowerExpr(fc.Condition));
            assertions.Add(new GateFormalAssert(fc.Domain, condLit, fc.Message));
        }

        if (aig.Gates.Count > options.MaxGateCount)
        {
            return GateLoweringResult.Fail(
                $"Lowered AIG has {aig.Gates.Count} AND gates, exceeding MaxGateCount={options.MaxGateCount}.");
        }

        var tracked = new Dictionary<string, IReadOnlyList<AigLit>>(StringComparer.Ordinal);
        foreach (var (sig, bits) in signalBits)
        {
            if (!tracked.ContainsKey(sig.Name))
                tracked[sig.Name] = Array.AsReadOnly(bits);
        }

        string topName = string.IsNullOrWhiteSpace(design.Top.Name) ? "Top" : design.Top.Name;
        var metrics = ComputeMetrics(topName, aig, inputPorts, outputPorts, dffs, (int)totalMemBits);

        return GateLoweringResult.Ok(new GateNetlist(
            topName,
            aig.VariableCount,
            Array.AsReadOnly(domainInfos.ToArray()),
            Array.AsReadOnly(inputPorts.ToArray()),
            Array.AsReadOnly(outputPorts.ToArray()),
            Array.AsReadOnly(aig.Gates.ToArray()),
            Array.AsReadOnly(dffs.ToArray()),
            Array.AsReadOnly(assertions.ToArray()),
            new ReadOnlyDictionary<string, IReadOnlyList<AigLit>>(tracked),
            metrics));
    }

    /// <summary>
    /// Lower a combinational canonical <see cref="HardwareGraph"/> (including <c>Lookup</c> ROM tables)
    /// into a structural <see cref="GateNetlist"/>.
    /// </summary>
    public static GateLoweringResult LowerCoreGraph(
        HardwareGraph graph,
        IReadOnlyDictionary<string, int> inputs,
        IReadOnlyDictionary<string, int> outputs,
        string name = "CoreGraphGates")
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(outputs);

        if (graph.Nodes.Any(n => n.Operation is HardwareOperation.Register or HardwareOperation.MemoryRead or HardwareOperation.MemoryWrite))
            return GateLoweringResult.Fail("CoreGraph GateNetlist lowering supports purely combinational / ROM-lookup HardwareGraphs.");

        var aig = new AigBuilder();
        var nodeBits = new Dictionary<int, AigLit[]>();
        var inPorts = new List<GateSignalPort>();
        var outPorts = new List<GateOutputPort>();

        var idToInName = inputs.ToDictionary(kv => kv.Value, kv => kv.Key);
        var byId = graph.Nodes.ToDictionary(n => n.Id);

        foreach (var node in graph.Nodes)
        {
            AigLit[] bits;
            switch (node.Operation)
            {
                case HardwareOperation.Constant:
                    bits = AigBuilder.ConstBits(node.ConstantValue ?? BigInteger.Zero, node.Type.Width);
                    break;
                case HardwareOperation.Input:
                {
                    int[] vars = aig.AllocInputVector(node.Type.Width);
                    string pName = idToInName.TryGetValue(node.Id, out var explicitName)
                        ? explicitName
                        : (node.Name ?? $"in_{node.Id}");
                    inPorts.Add(new GateSignalPort(pName, new Shape(node.Type.Width, node.Type.Signed), Array.AsReadOnly(vars)));
                    bits = vars.Select(v => AigLit.FromVar(v)).ToArray();
                    break;
                }
                case HardwareOperation.Not:
                    bits = AigBuilder.BitNot(nodeBits[node.Operands[0]]);
                    break;
                case HardwareOperation.Add:
                    bits = aig.Add(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]);
                    break;
                case HardwareOperation.Subtract:
                    bits = aig.Sub(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]);
                    break;
                case HardwareOperation.Multiply:
                case HardwareOperation.DspMultiplyUnsigned:
                {
                    bits = aig.Multiply(nodeBits[node.Operands[0]], false, nodeBits[node.Operands[1]], false, node.Type.Width);
                    break;
                }
                case HardwareOperation.And:
                    bits = aig.BitAnd(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]);
                    break;
                case HardwareOperation.Or:
                    bits = aig.BitOr(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]);
                    break;
                case HardwareOperation.Xor:
                    bits = aig.BitXor(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]);
                    break;
                case HardwareOperation.Equal:
                    bits = new[] { aig.CompareEqual(nodeBits[node.Operands[0]], nodeBits[node.Operands[1]]) };
                    break;
                case HardwareOperation.LessThan:
                    bits = new[] { aig.CompareLessThan(nodeBits[node.Operands[0]], false, nodeBits[node.Operands[1]], false) };
                    break;
                case HardwareOperation.SignedLessThan:
                    bits = new[] { aig.CompareLessThan(nodeBits[node.Operands[0]], true, nodeBits[node.Operands[1]], true) };
                    break;
                case HardwareOperation.Select:
                    bits = aig.MuxVector(nodeBits[node.Operands[0]][0], nodeBits[node.Operands[1]], nodeBits[node.Operands[2]]);
                    break;
                case HardwareOperation.ShiftLeft:
                    bits = aig.ShiftLeft(nodeBits[node.Operands[0]], false, AigBuilder.ConstBits(node.Offset, 32), node.Type.Width);
                    break;
                case HardwareOperation.ShiftRight:
                    bits = aig.ShiftRight(nodeBits[node.Operands[0]], false, AigBuilder.ConstBits(node.Offset, 32), node.Type.Width);
                    break;
                case HardwareOperation.ArithmeticShiftRight:
                {
                    int clamped = Math.Min(node.Offset, Math.Max(0, node.Type.Width - 1));
                    bits = aig.ShiftRight(nodeBits[node.Operands[0]], true, AigBuilder.ConstBits(clamped, 32), node.Type.Width);
                    break;
                }
                case HardwareOperation.Slice:
                    bits = AigBuilder.Slice(nodeBits[node.Operands[0]], node.Offset, node.Type.Width);
                    break;
                case HardwareOperation.Resize:
                case HardwareOperation.SignExtend:
                    bits = AigBuilder.Resize(nodeBits[node.Operands[0]], node.Operation == HardwareOperation.SignExtend, node.Type.Width);
                    break;
                case HardwareOperation.Concat:
                    bits = AigBuilder.Concat(new[] { nodeBits[node.Operands[1]], nodeBits[node.Operands[0]] }); // Core IR Concat(hi, lo)
                    break;
                case HardwareOperation.Lookup:
                {
                    var tbl = node.Table!.Select(v => AigBuilder.ConstBits(v, node.Type.Width)).ToArray();
                    bits = aig.LookupMuxTree(nodeBits[node.Operands[0]], tbl, node.Type.Width);
                    break;
                }
                default:
                    return GateLoweringResult.Fail($"Unsupported Core IR op {node.Operation} in GateNetlist.LowerCoreGraph.");
            }
            nodeBits[node.Id] = bits;
        }

        foreach (var (outName, nodeId) in outputs)
        {
            var n = byId[nodeId];
            outPorts.Add(new GateOutputPort(outName, new Shape(n.Type.Width, n.Type.Signed), Array.AsReadOnly(nodeBits[nodeId])));
        }

        var metrics = ComputeMetrics(name, aig, inPorts, outPorts, Array.Empty<GateDff>(), 0);
        return GateLoweringResult.Ok(new GateNetlist(
            name,
            aig.VariableCount,
            Array.Empty<GateDomainInfo>(),
            Array.AsReadOnly(inPorts.ToArray()),
            Array.AsReadOnly(outPorts.ToArray()),
            Array.AsReadOnly(aig.Gates.ToArray()),
            Array.Empty<GateDff>(),
            Array.Empty<GateFormalAssert>(),
            new ReadOnlyDictionary<string, IReadOnlyList<AigLit>>(new Dictionary<string, IReadOnlyList<AigLit>>(StringComparer.Ordinal)),
            metrics));
    }

    private static GateMetrics ComputeMetrics(
        string designName,
        AigBuilder aig,
        IReadOnlyList<GateSignalPort> inputs,
        IReadOnlyList<GateOutputPort> outputs,
        IReadOnlyList<GateDff> dffs,
        int memoryBitsLowered)
    {
        var depthByVar = new int[aig.VariableCount];
        int invEdges = 0;

        foreach (var g in aig.Gates)
        {
            if (g.Left.IsInverted && !g.Left.IsConst) invEdges++;
            if (g.Right.IsInverted && !g.Right.IsConst) invEdges++;
            int d = 1 + Math.Max(depthByVar[g.Left.Var], depthByVar[g.Right.Var]);
            depthByVar[g.VarId] = d;
        }

        int maxDepth = 0;
        string? critOut = null;
        int critBit = 0;

        foreach (var op in outputs)
        {
            for (int b = 0; b < op.Bits.Count; b++)
            {
                var lit = op.Bits[b];
                if (lit.IsInverted && !lit.IsConst) invEdges++;
                int d = depthByVar[lit.Var];
                if (d > maxDepth || critOut is null)
                {
                    maxDepth = d;
                    critOut = op.Name;
                    critBit = b;
                }
            }
        }

        foreach (var dff in dffs)
        {
            if (dff.NextLit.IsInverted && !dff.NextLit.IsConst) invEdges++;
            int d = depthByVar[dff.NextLit.Var];
            if (d > maxDepth)
            {
                maxDepth = d;
                critOut ??= dff.SignalName;
                critBit = dff.BitIndex;
            }
        }

        int asyncCount = dffs.Count(d => d.AsyncReset && !d.ResetLess);
        int syncCount = dffs.Count(d => !d.AsyncReset && !d.ResetLess);
        int resetLessCount = dffs.Count(d => d.ResetLess);

        int inBits = inputs.Sum(p => p.VarIds.Count);
        int outBits = outputs.Sum(p => p.Bits.Count);
        int lut4Bound = aig.Gates.Count == 0 ? 0 : Math.Max(1, (aig.Gates.Count + 2) / 3);

        var hashInput = new StringBuilder();
        hashInput.Append(designName).Append('|').Append(inBits).Append('|').Append(outBits).Append('|').Append(dffs.Count);
        foreach (var g in aig.Gates)
            hashInput.Append(';').Append(g.VarId).Append(':').Append(g.Left.Raw).Append(',').Append(g.Right.Raw);
        foreach (var d in dffs)
            hashInput.Append("|D").Append(d.StateVarId).Append('=').Append(d.NextLit.Raw);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString()))).ToLowerInvariant();

        return new GateMetrics(
            DesignName: designName,
            PrimaryInputBits: inBits,
            PrimaryOutputBits: outBits,
            AndGateCount: aig.Gates.Count,
            InvertedEdgeCount: invEdges,
            DffCount: dffs.Count,
            AsyncResetDffCount: asyncCount,
            SyncResetDffCount: syncCount,
            ResetLessDffCount: resetLessCount,
            MaxLogicDepth: maxDepth,
            CriticalOutputName: critOut,
            CriticalOutputBit: critBit,
            EstimatedLut4UpperBound: lut4Bound,
            MemoryBitsLowered: memoryBitsLowered,
            Sha256Digest: sha,
            IsPreRouteAnalytical: true);
    }

    private static void CollectReadSignals(Value v, HashSet<RtlSignal> set, HashSet<Value> visited)
    {
        if (!visited.Add(v)) return;
        switch (v)
        {
            case RtlSignal s: set.Add(s); break;
            case SliceValue sl: CollectReadSignals(sl.Source, set, visited); break;
            case CastValue c: CollectReadSignals(c.Source, set, visited); break;
            case ResizeValue r: CollectReadSignals(r.Source, set, visited); break;
            case ConcatValue cat: foreach (var p in cat.Parts) CollectReadSignals(p, set, visited); break;
            case ReplicateValue rep: CollectReadSignals(rep.Source, set, visited); break;
            case UnaryValue u: CollectReadSignals(u.Operand, set, visited); break;
            case BinaryValue b: CollectReadSignals(b.Left, set, visited); CollectReadSignals(b.Right, set, visited); break;
            case MuxValue m: CollectReadSignals(m.Condition, set, visited); CollectReadSignals(m.WhenTrue, set, visited); CollectReadSignals(m.WhenFalse, set, visited); break;
        }
    }
}
