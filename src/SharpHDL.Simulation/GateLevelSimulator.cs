using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>
/// Structural AIG gate-level simulator supporting both cycle-accurate multi-clock sequential
/// stepping (including synchronous/asynchronous reset, bit-blasted RAMs, assertions, and switching
/// activity counters) and 64-way bit-parallel combinational evaluation (<c>PAR-005</c>, <c>ENV-007</c>).
/// </summary>
public sealed class GateLevelSimulator
{
    private readonly GateNetlist netlist;
    private readonly Dictionary<string, GateSignalPort> inputsByName;
    private readonly Dictionary<string, GateOutputPort> outputsByName;
    private readonly Dictionary<string, GateDomainInfo> domainsByName;
    private readonly Dictionary<string, List<GateDff>> dffsByDomain;
    private readonly bool[] vars;
    private long totalGateToggles;

    public GateNetlist Netlist => netlist;
    public bool CheckAssertions { get; set; }
    public long TotalGateToggles => totalGateToggles;

    public GateLevelSimulator(GateNetlist netlist, bool checkAssertions = true)
    {
        this.netlist = netlist ?? throw new ArgumentNullException(nameof(netlist));
        CheckAssertions = checkAssertions;

        inputsByName = netlist.Inputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        outputsByName = netlist.Outputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        domainsByName = netlist.Domains.ToDictionary(d => d.Name, StringComparer.Ordinal);
        dffsByDomain = netlist.Dffs
            .GroupBy(d => d.DomainName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        vars = new bool[netlist.VariableCount];
        Reset();
    }

    public void Reset()
    {
        Array.Clear(vars);
        totalGateToggles = 0;
        foreach (var dff in netlist.Dffs)
            vars[dff.StateVarId] = dff.InitBit;
        Settle(countToggles: false);
    }

    public void SetReset(string domainName, bool active)
    {
        if (!domainsByName.TryGetValue(domainName, out var dom))
            throw new ArgumentException($"Unknown domain '{domainName}'.", nameof(domainName));
        if (dom.ResetInputVarId is not int rstVar)
            throw new InvalidOperationException($"Domain '{domainName}' is reset-less.");

        vars[rstVar] = active;
        if (active && dom.AsyncReset && dffsByDomain.TryGetValue(domainName, out var dffs))
        {
            foreach (var dff in dffs)
            {
                if (!dff.ResetLess)
                    vars[dff.StateVarId] = dff.InitBit;
            }
        }
        Settle();
    }

    public void SetInput(string portName, BigInteger value)
    {
        if (!inputsByName.TryGetValue(portName, out var port))
        {
            foreach (var dom in netlist.Domains)
            {
                if (string.Equals(dom.RstName, portName, StringComparison.Ordinal))
                {
                    SetReset(dom.Name, !value.IsZero);
                    return;
                }
            }
            throw new ArgumentException($"Unknown gate netlist input port '{portName}'.", nameof(portName));
        }

        BigInteger norm = port.Shape.NormalizeBits(value);
        for (int b = 0; b < port.VarIds.Count; b++)
            vars[port.VarIds[b]] = !((norm >> b) & 1).IsZero;

        Settle();
    }

    public void SetInput(string portName, bool value) => SetInput(portName, value ? BigInteger.One : BigInteger.Zero);

    public BigInteger GetOutput(string portName)
    {
        if (!outputsByName.TryGetValue(portName, out var port))
            throw new ArgumentException($"Unknown gate netlist output port '{portName}'.", nameof(portName));
        return ReadVector(port.Bits);
    }

    public BigInteger GetOutputSigned(string portName)
    {
        if (!outputsByName.TryGetValue(portName, out var port))
            throw new ArgumentException($"Unknown gate netlist output port '{portName}'.", nameof(portName));
        return port.Shape.Interpret(ReadVector(port.Bits));
    }

    public BigInteger GetSignal(string signalName)
    {
        if (!netlist.TrackedSignals.TryGetValue(signalName, out var bits))
            throw new ArgumentException($"Unknown tracked signal '{signalName}'.", nameof(signalName));
        return ReadVector(bits);
    }

    /// <summary>Advance one active clock edge on <paramref name="domainName"/> atomically.</summary>
    public void StepDomain(string domainName = "sync")
    {
        Settle();

        bool inReset = domainsByName.TryGetValue(domainName, out var dom) &&
                       dom.ResetInputVarId is int rstVar &&
                       vars[rstVar];

        if (CheckAssertions && netlist.Assertions.Count > 0)
        {
            foreach (var fc in netlist.Assertions)
            {
                bool matchesDom = fc.DomainName == "comb" || fc.DomainName == domainName;
                if (!matchesDom || (inReset && fc.DomainName == domainName)) continue;
                if (!EvalLit(fc.Condition))
                    throw new RtlAssertionException(fc.DomainName, 0, fc.Message);
            }
        }

        if (dffsByDomain.TryGetValue(domainName, out var dffs) && dffs.Count > 0)
        {
            var nextBits = new bool[dffs.Count];
            for (int i = 0; i < dffs.Count; i++)
            {
                var dff = dffs[i];
                nextBits[i] = (inReset && !dff.ResetLess) ? dff.InitBit : EvalLit(dff.NextLit);
            }
            for (int i = 0; i < dffs.Count; i++)
                vars[dffs[i].StateVarId] = nextBits[i];
        }

        Settle();
    }

    public void StepAllDomains()
    {
        Settle();

        var activeResets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dom in netlist.Domains)
        {
            if (dom.ResetInputVarId is int rstVar && vars[rstVar])
                activeResets.Add(dom.Name);
        }

        if (CheckAssertions)
        {
            foreach (var fc in netlist.Assertions)
            {
                if (activeResets.Contains(fc.DomainName)) continue;
                if (!EvalLit(fc.Condition))
                    throw new RtlAssertionException(fc.DomainName, 0, fc.Message);
            }
        }

        if (netlist.Dffs.Count > 0)
        {
            var nextBits = new bool[netlist.Dffs.Count];
            for (int i = 0; i < netlist.Dffs.Count; i++)
            {
                var dff = netlist.Dffs[i];
                bool inRst = activeResets.Contains(dff.DomainName);
                nextBits[i] = (inRst && !dff.ResetLess) ? dff.InitBit : EvalLit(dff.NextLit);
            }
            for (int i = 0; i < netlist.Dffs.Count; i++)
                vars[netlist.Dffs[i].StateVarId] = nextBits[i];
        }

        Settle();
    }

    private void Settle(bool countToggles = true)
    {
        vars[0] = false;
        foreach (var node in netlist.AndGates)
        {
            bool nv = EvalLit(node.Left) & EvalLit(node.Right);
            if (countToggles && vars[node.VarId] != nv)
                totalGateToggles++;
            vars[node.VarId] = nv;
        }
    }

    private bool EvalLit(AigLit lit)
    {
        bool v = vars[lit.Var];
        return lit.IsInverted ? !v : v;
    }

    private BigInteger ReadVector(IReadOnlyList<AigLit> bits)
    {
        BigInteger acc = BigInteger.Zero;
        for (int i = 0; i < bits.Count; i++)
        {
            if (EvalLit(bits[i]))
                acc |= BigInteger.One << i;
        }
        return acc;
    }

    /// <summary>
    /// Evaluate up to 64 independent input vectors simultaneously using bitwise 64-lane
    /// SIMD-within-a-register AIG execution across <paramref name="netlist"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, ulong[]> EvaluateBatch64(
        GateNetlist netlist,
        IReadOnlyDictionary<string, ulong[]> inputBitPlanes)
    {
        ArgumentNullException.ThrowIfNull(netlist);
        ArgumentNullException.ThrowIfNull(inputBitPlanes);

        var vals = new ulong[netlist.VariableCount];
        vals[0] = 0UL;

        foreach (var dff in netlist.Dffs)
            vals[dff.StateVarId] = dff.InitBit ? ulong.MaxValue : 0UL;

        foreach (var dom in netlist.Domains)
        {
            if (dom.ResetInputVarId is int rstVar)
            {
                if (dom.RstName is not null && inputBitPlanes.TryGetValue(dom.RstName, out var rPlanes) && rPlanes.Length > 0)
                    vals[rstVar] = rPlanes[0];
                else
                    vals[rstVar] = 0UL;
            }
        }

        foreach (var port in netlist.Inputs)
        {
            if (!inputBitPlanes.TryGetValue(port.Name, out var planes))
                continue;
            int n = Math.Min(port.VarIds.Count, planes.Length);
            for (int b = 0; b < n; b++)
                vals[port.VarIds[b]] = planes[b];
        }

        foreach (var node in netlist.AndGates)
        {
            ulong l = node.Left.IsInverted ? ~vals[node.Left.Var] : vals[node.Left.Var];
            ulong r = node.Right.IsInverted ? ~vals[node.Right.Var] : vals[node.Right.Var];
            vals[node.VarId] = l & r;
        }

        var result = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
        foreach (var op in netlist.Outputs)
        {
            var outPlanes = new ulong[op.Bits.Count];
            for (int b = 0; b < op.Bits.Count; b++)
            {
                var lit = op.Bits[b];
                ulong raw = vals[lit.Var];
                outPlanes[b] = lit.IsInverted ? ~raw : raw;
            }
            result[op.Name] = outPlanes;
        }
        return result;
    }

    /// <summary>Evaluate 1..64 scalar input dictionaries in a single 64-lane batch.</summary>
    public static List<Dictionary<string, BigInteger>> EvaluateVectors64(
        GateNetlist netlist,
        IReadOnlyList<IReadOnlyDictionary<string, BigInteger>> vectors)
    {
        ArgumentNullException.ThrowIfNull(netlist);
        ArgumentNullException.ThrowIfNull(vectors);
        if (vectors.Count is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(vectors), "Batch size must be in 1..64.");

        var planes = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
        foreach (var port in netlist.Inputs)
        {
            var pArr = new ulong[port.VarIds.Count];
            for (int lane = 0; lane < vectors.Count; lane++)
            {
                if (!vectors[lane].TryGetValue(port.Name, out var v)) continue;
                BigInteger norm = port.Shape.NormalizeBits(v);
                ulong maskBit = 1UL << lane;
                for (int b = 0; b < port.VarIds.Count; b++)
                {
                    if (!((norm >> b) & 1).IsZero)
                        pArr[b] |= maskBit;
                }
            }
            planes[port.Name] = pArr;
        }

        foreach (var dom in netlist.Domains)
        {
            if (dom.RstName is null) continue;
            ulong rstPlane = 0UL;
            for (int lane = 0; lane < vectors.Count; lane++)
            {
                if (vectors[lane].TryGetValue(dom.RstName, out var rv) && !rv.IsZero)
                    rstPlane |= 1UL << lane;
            }
            planes[dom.RstName] = new[] { rstPlane };
        }

        var outPlanes = EvaluateBatch64(netlist, planes);
        var res = new List<Dictionary<string, BigInteger>>(vectors.Count);
        for (int lane = 0; lane < vectors.Count; lane++)
        {
            var dict = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            ulong maskBit = 1UL << lane;
            foreach (var op in netlist.Outputs)
            {
                var arr = outPlanes[op.Name];
                BigInteger acc = BigInteger.Zero;
                for (int b = 0; b < arr.Length; b++)
                {
                    if ((arr[b] & maskBit) != 0)
                        acc |= BigInteger.One << b;
                }
                dict[op.Name] = acc;
            }
            res.Add(dict);
        }
        return res;
    }

    /// <summary>Capture inputs, reset lines, and flip-flop state into a versioned <see cref="PortableSimulatorSnapshot"/>.</summary>
    public PortableSimulatorSnapshot CapturePortableSnapshot()
    {
        var sigValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var port in netlist.Inputs)
        {
            BigInteger acc = BigInteger.Zero;
            for (int b = 0; b < port.VarIds.Count; b++)
            {
                if (vars[port.VarIds[b]])
                    acc |= BigInteger.One << b;
            }
            sigValues[$"in:{port.Name}"] = PortableSimulatorSnapshot.FormatDecimal(acc);
        }

        foreach (var dom in netlist.Domains)
        {
            if (dom.ResetInputVarId is int rstVar)
                sigValues[$"rst:{dom.Name}"] = vars[rstVar] ? "1" : "0";
        }

        for (int i = 0; i < netlist.Dffs.Count; i++)
        {
            var dff = netlist.Dffs[i];
            sigValues[$"dff:{i}:{dff.DomainName}:{dff.SignalName}[{dff.BitIndex}]"] = vars[dff.StateVarId] ? "1" : "0";
        }

        return new PortableSimulatorSnapshot(
            PortableSimulatorSnapshot.CurrentSchemaVersion,
            netlist.Name,
            PortableSimulatorSnapshot.ComputeGateNetlistSha256(netlist),
            "GateLevelAig",
            0L,
            sigValues,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string[]>(StringComparer.Ordinal),
            new Dictionary<string, string[]>(StringComparer.Ordinal),
            new Dictionary<string, string[]>(StringComparer.Ordinal));
    }

    /// <summary>Validate and atomically restore a <see cref="PortableSimulatorSnapshot"/> into this gate-level simulator.</summary>
    public SnapshotRestoreResult RestorePortableSnapshot(PortableSimulatorSnapshot snapshot)
    {
        if (snapshot is null)
            return SnapshotRestoreResult.Fail("Snapshot cannot be null.");
        if (snapshot.SchemaVersion != PortableSimulatorSnapshot.CurrentSchemaVersion)
            return SnapshotRestoreResult.Fail(
                $"Unsupported snapshot schemaVersion {snapshot.SchemaVersion}; expected {PortableSimulatorSnapshot.CurrentSchemaVersion}.");

        string expectedSha = PortableSimulatorSnapshot.ComputeGateNetlistSha256(netlist);
        if (!string.Equals(snapshot.DesignSha256, expectedSha, StringComparison.OrdinalIgnoreCase))
            return SnapshotRestoreResult.Fail(
                $"Gate netlist SHA-256 mismatch: snapshot targets '{snapshot.DesignName}' ({snapshot.DesignSha256}), current simulator runs '{netlist.Name}' ({expectedSha}).");

        if (snapshot.SignalUnknownMasks.Count > 0 || snapshot.SignalHighZMasks.Count > 0)
            return SnapshotRestoreResult.Fail("GateLevelAig simulator does not accept 4-state X/Z snapshot masks.");

        var parsedInputs = new List<(GateSignalPort Port, BigInteger Value)>(netlist.Inputs.Count);
        foreach (var port in netlist.Inputs)
        {
            string key = $"in:{port.Name}";
            if (!snapshot.SignalValues.TryGetValue(key, out var raw) || !PortableSimulatorSnapshot.TryParseDecimal(raw, out var val))
                return SnapshotRestoreResult.Fail($"Snapshot is missing or has invalid gate input '{key}'.");
            parsedInputs.Add((port, port.Shape.NormalizeBits(val)));
        }

        var parsedResets = new List<(int VarId, bool Active)>();
        foreach (var dom in netlist.Domains)
        {
            if (dom.ResetInputVarId is not int rstVar) continue;
            string key = $"rst:{dom.Name}";
            if (!snapshot.SignalValues.TryGetValue(key, out var raw) || !PortableSimulatorSnapshot.TryParseDecimal(raw, out var val))
                return SnapshotRestoreResult.Fail($"Snapshot is missing or has invalid gate reset '{key}'.");
            parsedResets.Add((rstVar, !val.IsZero));
        }

        var parsedDffs = new bool[netlist.Dffs.Count];
        for (int i = 0; i < netlist.Dffs.Count; i++)
        {
            var dff = netlist.Dffs[i];
            string key = $"dff:{i}:{dff.DomainName}:{dff.SignalName}[{dff.BitIndex}]";
            if (!snapshot.SignalValues.TryGetValue(key, out var raw) || !PortableSimulatorSnapshot.TryParseDecimal(raw, out var val))
                return SnapshotRestoreResult.Fail($"Snapshot is missing or has invalid flip-flop '{key}'.");
            parsedDffs[i] = !val.IsZero;
        }

        foreach (var (port, val) in parsedInputs)
        {
            for (int b = 0; b < port.VarIds.Count; b++)
                vars[port.VarIds[b]] = !((val >> b) & 1).IsZero;
        }
        foreach (var (rstVar, active) in parsedResets)
            vars[rstVar] = active;
        for (int i = 0; i < netlist.Dffs.Count; i++)
            vars[netlist.Dffs[i].StateVarId] = parsedDffs[i];

        Settle(countToggles: false);
        return SnapshotRestoreResult.Ok();
    }
}
