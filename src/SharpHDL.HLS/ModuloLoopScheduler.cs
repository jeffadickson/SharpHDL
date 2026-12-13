using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;

namespace SharpHDL.HLS;

/// <summary>Metadata for an array access inside a pipelined loop body.</summary>
public sealed record LoopArrayAccess(
    string ArrayName,
    string IndexVar,
    int Stride,
    bool IsWrite,
    bool IsLocalRegisterArray = false);

/// <summary>One scheduled operation inside a modulo-pipelined loop body.</summary>
public sealed record LoopOperation(
    string Id,
    HardwareOperation Op,
    int Width,
    int Latency,
    string? Resource,
    IReadOnlyList<string> Operands,
    LoopArrayAccess? ArrayAccess = null,
    bool WritesExternalState = false);

/// <summary>Inter- or intra-iteration dependence edge between two loop operations.</summary>
public sealed record LoopDependence(
    string FromOp,
    string ToOp,
    int Distance,
    string Kind,
    string Reason);

/// <summary>Input specification for <see cref="ModuloLoopScheduler"/>.</summary>
public sealed record ModuloLoopSpec(
    string Name,
    IReadOnlyList<LoopOperation> Operations,
    IReadOnlyList<LoopDependence> Dependences,
    IReadOnlyDictionary<string, int> ResourceCapacities,
    int RequestedII = 1,
    int StageBudget = 4,
    string? ExitDecisionOp = null,
    IReadOnlySet<string>? InductionVars = null);

/// <summary>Diagnostic emitted when a requested initiation interval cannot be met or speculative exit squashing is unsafe.</summary>
public sealed record IiDegradationDiagnostic(
    string Code,
    int RequestedII,
    int AchievedII,
    string CauseKind,
    string BlockerName,
    string Message);

/// <summary>Result of modulo loop scheduling, matching Vitis-style II, depth, and cycle count reporting.</summary>
public sealed class ModuloLoopSchedule
{
    public string LoopName { get; }
    public int RequestedII { get; }
    public int AchievedII { get; }
    public int ResMII { get; }
    public int RecMII { get; }
    public int IterationDepth { get; }
    public IReadOnlyDictionary<string, int> OpCycles { get; }
    public IReadOnlyDictionary<string, int> OpStages { get; }
    public IReadOnlyList<string> ProvenIndependentAccesses { get; }
    public bool SpeculativeExitSafe { get; }
    public IReadOnlyList<IiDegradationDiagnostic> Diagnostics { get; }
    public bool IsValid { get; }

    internal ModuloLoopSchedule(
        string loopName,
        int requestedII,
        int achievedII,
        int resMII,
        int recMII,
        int iterationDepth,
        IReadOnlyDictionary<string, int> opCycles,
        IReadOnlyDictionary<string, int> opStages,
        IReadOnlyList<string> provenIndependentAccesses,
        bool speculativeExitSafe,
        IReadOnlyList<IiDegradationDiagnostic> diagnostics,
        bool isValid)
    {
        LoopName = loopName;
        RequestedII = requestedII;
        AchievedII = achievedII;
        ResMII = resMII;
        RecMII = recMII;
        IterationDepth = iterationDepth;
        OpCycles = opCycles;
        OpStages = opStages;
        ProvenIndependentAccesses = provenIndependentAccesses;
        SpeculativeExitSafe = speculativeExitSafe;
        Diagnostics = diagnostics;
        IsValid = isValid;
    }

    /// <summary>Total loop latency for <paramref name="tripCount"/> iterations: <c>(N - 1) * II + depth</c>.</summary>
    public int TotalCycles(int tripCount)
    {
        if (tripCount < 0) throw new ArgumentOutOfRangeException(nameof(tripCount));
        if (tripCount == 0) return 0;
        return checked((tripCount - 1) * AchievedII + IterationDepth);
    }
}

/// <summary>
/// .NET boundary schedule validator mirroring <c>SchedulingInvariantsSpec.ValidModuloSchedule</c>
/// in <c>tests/dafny/SchedulingInvariants.dfy</c>.
/// </summary>
public static class ModuloScheduleValidator
{
    public static bool Validate(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlyList<LoopDependence> effectiveDependences,
        IReadOnlyDictionary<string, int> resourceCapacities,
        int ii,
        IReadOnlyDictionary<string, int> opCycles)
    {
        if (operations is null || effectiveDependences is null || resourceCapacities is null || opCycles is null)
            return false;
        if (ii < 1 || operations.Count == 0 || opCycles.Count != operations.Count)
            return false;

        var opById = new Dictionary<string, LoopOperation>(StringComparer.Ordinal);
        foreach (var op in operations)
        {
            if (string.IsNullOrWhiteSpace(op.Id) || op.Latency < 1 || !opById.TryAdd(op.Id, op))
                return false;
            if (!opCycles.TryGetValue(op.Id, out int c) || c < 0)
                return false;
            if (op.Resource is not null && (!resourceCapacities.TryGetValue(op.Resource, out int cap) || cap < 1))
                return false;
        }

        // Intra-iteration dataflow operand constraints (distance = 0).
        foreach (var op in operations)
        {
            int dstCycle = opCycles[op.Id];
            foreach (var predId in op.Operands)
            {
                if (!opById.TryGetValue(predId, out var pred)) return false;
                if (opCycles[predId] + pred.Latency > dstCycle)
                    return false;
            }
        }

        // Inter/intra-iteration dependence constraints: sched[to] - sched[from] >= lat[from] - dist * II.
        foreach (var dep in effectiveDependences)
        {
            if (dep.Distance < 0) return false;
            if (!opById.TryGetValue(dep.FromOp, out var fromOp) || !opById.ContainsKey(dep.ToOp))
                return false;
            int lhs = opCycles[dep.ToOp] - opCycles[dep.FromOp];
            int rhs = fromOp.Latency - (dep.Distance * ii);
            if (lhs < rhs)
                return false;
        }

        // Modulo resource reservation table: slot = cycle % ii must never exceed capacity.
        var slotCounts = new Dictionary<(int Slot, string Resource), int>();
        foreach (var op in operations)
        {
            if (op.Resource is null) continue;
            var key = (opCycles[op.Id] % ii, op.Resource);
            slotCounts.TryGetValue(key, out int count);
            count++;
            if (count > resourceCapacities[op.Resource])
                return false;
            slotCounts[key] = count;
        }

        return true;
    }
}

/// <summary>
/// Clean-room modulo loop scheduler separating initiation interval (<c>II</c>) from iteration
/// stage depth (<c>depth</c>), eliminating false inter-iteration dependences on induction-indexed
/// local register arrays, enforcing speculative-exit write safety, and emitting explicit
/// II-degradation diagnostics.
/// </summary>
public static class ModuloLoopScheduler
{
    public static ModuloLoopSchedule Schedule(ModuloLoopSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.Name))
            throw new ArgumentException("Loop name is required.", nameof(spec));
        if (spec.Operations is null || spec.Operations.Count == 0)
            throw new ArgumentException("Loop requires at least one operation.", nameof(spec));
        if (spec.RequestedII < 1)
            throw new ArgumentOutOfRangeException(nameof(spec), "RequestedII must be >= 1.");
        if (spec.StageBudget < 1)
            throw new ArgumentOutOfRangeException(nameof(spec), "StageBudget must be >= 1.");
        ArgumentNullException.ThrowIfNull(spec.Dependences);
        ArgumentNullException.ThrowIfNull(spec.ResourceCapacities);

        var opById = new Dictionary<string, LoopOperation>(StringComparer.Ordinal);
        foreach (var op in spec.Operations)
        {
            if (string.IsNullOrWhiteSpace(op.Id))
                throw new ArgumentException("Operation Id must not be empty.");
            if (!opById.TryAdd(op.Id, op))
                throw new ArgumentException($"Duplicate operation Id '{op.Id}'.");
            if (op.Latency < 1)
                throw new ArgumentOutOfRangeException(nameof(spec), $"Operation '{op.Id}' latency must be >= 1.");
            if (op.Resource is not null && (!spec.ResourceCapacities.TryGetValue(op.Resource, out int cap) || cap < 1))
                throw new ArgumentException($"Resource '{op.Resource}' on '{op.Id}' must have positive capacity.");
        }

        foreach (var op in spec.Operations)
            foreach (var pred in op.Operands)
                if (!opById.ContainsKey(pred))
                    throw new ArgumentException($"Operation '{op.Id}' references unknown operand '{pred}'.");

        foreach (var dep in spec.Dependences)
        {
            if (!opById.ContainsKey(dep.FromOp) || !opById.ContainsKey(dep.ToOp))
                throw new ArgumentException($"Dependence '{dep.FromOp}' -> '{dep.ToOp}' references unknown operation.");
            if (dep.Distance < 0)
                throw new ArgumentException($"Dependence '{dep.FromOp}' -> '{dep.ToOp}' distance must be >= 0.");
        }

        if (spec.ExitDecisionOp is not null && !opById.ContainsKey(spec.ExitDecisionOp))
            throw new ArgumentException($"ExitDecisionOp '{spec.ExitDecisionOp}' not found in operations.");

        // 1. Identify local register arrays proven independent across iterations via induction indexing.
        var inductionVars = spec.InductionVars ?? new HashSet<string>(StringComparer.Ordinal);
        var independentArrays = DetectIndependentLocalArrays(spec.Operations, inductionVars);

        var effectiveDeps = new List<LoopDependence>();
        var provenIndependent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dep in spec.Dependences)
        {
            var fromAcc = opById[dep.FromOp].ArrayAccess;
            var toAcc = opById[dep.ToOp].ArrayAccess;
            if (dep.Distance > 0 &&
                fromAcc is not null &&
                toAcc is not null &&
                string.Equals(fromAcc.ArrayName, toAcc.ArrayName, StringComparison.Ordinal) &&
                independentArrays.Contains(fromAcc.ArrayName) &&
                string.Equals(fromAcc.IndexVar, toAcc.IndexVar, StringComparison.Ordinal) &&
                fromAcc.Stride == toAcc.Stride)
            {
                provenIndependent.Add(fromAcc.ArrayName);
                continue;
            }
            effectiveDeps.Add(dep);
        }

        // 2. Validate intra-iteration (Distance == 0) subgraph is acyclic.
        var topoOrder = ComputeIntraIterationTopologicalOrder(spec.Operations, effectiveDeps, opById);

        // 3. Compute Resource Minimum II (ResMII).
        int resMii = 1;
        string? resBlocker = null;
        int resCount = 0;
        int resCap = 1;
        foreach (var (resName, cap) in spec.ResourceCapacities.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (cap < 1)
                throw new ArgumentOutOfRangeException(nameof(spec), $"Capacity for '{resName}' must be >= 1.");
            int count = spec.Operations.Count(o => string.Equals(o.Resource, resName, StringComparison.Ordinal));
            int m = count == 0 ? 1 : (count + cap - 1) / cap;
            if (m > resMii)
            {
                resMii = m;
                resBlocker = resName;
                resCount = count;
                resCap = cap;
            }
        }

        // 4. Compute Recurrence Minimum II (RecMII) using Bellman-Ford difference constraints.
        int maxBudget = spec.Operations.Sum(o => o.Latency) + 32;
        int recMii = 1;
        string? recBlocker = null;
        string? recReason = null;
        var allEdges = BuildAllEdges(spec.Operations, effectiveDeps, opById);
        while (recMii <= maxBudget)
        {
            if (CheckDifferenceConstraintsFeasible(spec.Operations, allEdges, recMii, out var failingEdge))
                break;
            if (failingEdge is not null)
            {
                recBlocker = $"{failingEdge.FromOp}->{failingEdge.ToOp}";
                recReason = failingEdge.Reason;
            }
            recMii++;
        }
        if (recMii > maxBudget)
            throw new InvalidOperationException($"Loop '{spec.Name}' recurrence cycle cannot be satisfied within budget.");

        // 5. Modulo list scheduling starting from max(RequestedII, ResMII, RecMII).
        int ii = Math.Max(spec.RequestedII, Math.Max(resMii, recMii));
        Dictionary<string, int>? sched = null;
        var diagnostics = new List<IiDegradationDiagnostic>();
        bool speculativeExitSafe = true;
        bool exitBumpedII = false;
        int exitDecisionCycle = 0;
        string? exitWriteBlocker = null;

        while (ii <= maxBudget * 2)
        {
            if (TryModuloSchedule(spec.Operations, topoOrder, allEdges, spec.ResourceCapacities, opById, ii, out var candidate))
            {
                if (spec.ExitDecisionOp is not null)
                {
                    exitDecisionCycle = candidate[spec.ExitDecisionOp];
                    var unsafeWrite = spec.Operations
                        .Where(o => o.WritesExternalState && ii + candidate[o.Id] < exitDecisionCycle)
                        .OrderBy(o => candidate[o.Id])
                        .FirstOrDefault();
                    if (unsafeWrite is not null)
                    {
                        speculativeExitSafe = false;
                        exitWriteBlocker = unsafeWrite.Id;
                        exitBumpedII = true;
                        ii = Math.Max(ii + 1, exitDecisionCycle - candidate[unsafeWrite.Id]);
                        continue;
                    }
                }
                sched = candidate;
                break;
            }
            ii++;
        }

        if (sched is null)
            throw new InvalidOperationException($"Failed to find valid modulo schedule for loop '{spec.Name}'.");

        if (ii > spec.RequestedII)
        {
            if (resMii > spec.RequestedII && resBlocker is not null)
            {
                diagnostics.Add(new IiDegradationDiagnostic(
                    "HLS_II_RES",
                    spec.RequestedII,
                    ii,
                    "ResourcePortContention",
                    resBlocker,
                    $"Resource '{resBlocker}' requires {resCount} accesses with capacity {resCap} (ResMII={resMii}, achieved II={ii})."));
            }
            if (recMii > spec.RequestedII && recBlocker is not null)
            {
                diagnostics.Add(new IiDegradationDiagnostic(
                    "HLS_II_REC",
                    spec.RequestedII,
                    ii,
                    "LoopCarriedDependence",
                    recBlocker,
                    $"Loop-carried dependence on '{recBlocker}' ({recReason ?? "recurrence"}) raised RecMII to {recMii} (achieved II={ii})."));
            }
            if (exitBumpedII && exitWriteBlocker is not null)
            {
                diagnostics.Add(new IiDegradationDiagnostic(
                    "HLS_II_EXIT",
                    spec.RequestedII,
                    ii,
                    "SpeculativeExitWrite",
                    exitWriteBlocker,
                    $"External write '{exitWriteBlocker}' could commit before exit decision '{spec.ExitDecisionOp}' at cycle {exitDecisionCycle}; II raised to {ii} for squash safety."));
            }
            if (diagnostics.Count == 0)
            {
                diagnostics.Add(new IiDegradationDiagnostic(
                    "HLS_II_CONFLICT",
                    spec.RequestedII,
                    ii,
                    "ModuloReservationConflict",
                    spec.Name,
                    $"Modulo reservation table conflicts raised II from {spec.RequestedII} to {ii}."));
            }
        }

        int depth = spec.Operations.Max(o => sched[o.Id] + o.Latency);
        var opStages = sched.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        bool valid = ModuloScheduleValidator.Validate(spec.Operations, effectiveDeps, spec.ResourceCapacities, ii, sched);

        return new ModuloLoopSchedule(
            spec.Name,
            spec.RequestedII,
            ii,
            resMii,
            recMii,
            depth,
            new ReadOnlyDictionary<string, int>(sched),
            new ReadOnlyDictionary<string, int>(opStages),
            Array.AsReadOnly(provenIndependent.OrderBy(x => x, StringComparer.Ordinal).ToArray()),
            speculativeExitSafe && !exitBumpedII,
            Array.AsReadOnly(diagnostics.ToArray()),
            valid);
    }

    /// <summary>
    /// Build a synthesizable <see cref="Component"/> executing a reassociated multi-term reduction loop
    /// (<c>acc += (x_0 + x_1 + ... + x_{K-1})</c>) at <c>II = 1</c> by balancing the non-recurrent terms
    /// into a pipelined adder tree and pushing the loop-carried <c>acc</c> feedback to the sole final register stage.
    /// </summary>
    public static Component LowerReductionLoopToRtl(
        string name,
        int dataWidth,
        int termCount,
        int stageBudget = 4)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Component name is required.", nameof(name));
        if (dataWidth is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "dataWidth must be in 1..32.");
        if (termCount < 1 || termCount > 16)
            throw new ArgumentOutOfRangeException(nameof(termCount), "termCount must be in 1..16.");
        if (stageBudget < 1)
            throw new ArgumentOutOfRangeException(nameof(stageBudget));

        // Prove optimization on a symbolic C# expression tree: ((acc + x0) + x1) + ... -> balanced(x0..) + acc.
        var accParam = Expression.Parameter(typeof(uint), "acc");
        var termParams = Enumerable.Range(0, termCount)
            .Select(i => Expression.Parameter(typeof(uint), $"t{i}"))
            .ToArray();
        Expression rawChain = accParam;
        foreach (var tp in termParams)
            rawChain = Expression.Add(rawChain, tp);
        _ = HlsExpressionOptimizer.ReassociateRecurrence(rawChain, "acc", minNonRecurrentTerms: 2);

        return new ReassociatedReductionComponent(dataWidth, termCount);
    }

    private sealed class ReassociatedReductionComponent : Component
    {
        private readonly int width;
        private readonly int termCount;

        public ReassociatedReductionComponent(int width, int termCount)
            : base(BuildSig(width, termCount))
        {
            this.width = width;
            this.termCount = termCount;
        }

        private static Signature BuildSig(int width, int termCount)
        {
            var members = new List<SignatureMember>
            {
                Signature.In("clear", Shape.Bit),
                Signature.In("in_valid", Shape.Bit)
            };
            for (int i = 0; i < termCount; i++)
                members.Add(Signature.In($"t{i}", Shape.Unsigned(width)));
            members.Add(Signature.Out("out_valid", Shape.Bit));
            members.Add(Signature.Out("acc", Shape.Unsigned(width)));
            return new Signature(members);
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var dom = m.Domain("sync");
            var shape = Shape.Unsigned(width);

            // Build balanced binary adder tree over t0..t_{K-1}, registering each tree level so
            // any number of non-recurrent terms still meets timing while keeping acc at the sole final stage.
            var levelVals = Enumerable.Range(0, termCount)
                .Select(i => (Value)Port($"t{i}"))
                .ToList();
            Value levelValid = Port("in_valid");
            int stage = 0;

            while (levelVals.Count > 1)
            {
                stage++;
                var nextVals = new List<Value>();
                for (int i = 0; i < levelVals.Count; i += 2)
                {
                    if (i + 1 < levelVals.Count)
                    {
                        var reg = RtlSignal.Unsigned(width, $"tree_s{stage}_{i / 2}");
                        dom.Next(reg, (levelVals[i] + levelVals[i + 1]).Resize(shape));
                        nextVals.Add(reg);
                    }
                    else
                    {
                        var reg = RtlSignal.Unsigned(width, $"tree_s{stage}_pass_{i / 2}");
                        dom.Next(reg, levelVals[i].Resize(shape));
                        nextVals.Add(reg);
                    }
                }
                var vReg = RtlSignal.Bit($"tree_v{stage}");
                dom.Next(vReg, levelValid & ~Port("clear"));
                levelValid = vReg;
                levelVals = nextVals;
            }

            // If termCount == 1, register once to align input acceptance cleanly before accumulation.
            if (stage == 0)
            {
                var reg = RtlSignal.Unsigned(width, "tree_s1_0");
                dom.Next(reg, levelVals[0].Resize(shape));
                var vReg = RtlSignal.Bit("tree_v1");
                dom.Next(vReg, levelValid & ~Port("clear"));
                levelVals[0] = reg;
                levelValid = vReg;
            }

            // Single-cycle loop-carried accumulator (II = 1) added LAST.
            var accReg = RtlSignal.Unsigned(width, "acc_reg");
            var outValidReg = RtlSignal.Bit("out_valid_reg");

            m.If(Port("clear"), () =>
            {
                dom.Next(accReg, 0);
                dom.Next(outValidReg, 0);
            }).Else(() =>
            {
                dom.Next(outValidReg, levelValid);
                m.If(levelValid, () =>
                {
                    dom.Next(accReg, (accReg + levelVals[0]).Resize(shape));
                });
            });

            m.Comb.Drive(Port("acc"), accReg);
            m.Comb.Drive(Port("out_valid"), outValidReg);
            return m;
        }
    }

    private static HashSet<string> DetectIndependentLocalArrays(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlySet<string> inductionVars)
    {
        var byArray = operations
            .Where(o => o.ArrayAccess is not null)
            .GroupBy(o => o.ArrayAccess!.ArrayName, StringComparer.Ordinal);

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in byArray)
        {
            var accesses = group.Select(o => o.ArrayAccess!).ToArray();
            if (accesses.Length == 0) continue;
            if (!accesses.All(a => a.IsLocalRegisterArray &&
                                   a.Stride != 0 &&
                                   inductionVars.Contains(a.IndexVar)))
                continue;

            var first = accesses[0];
            if (accesses.All(a => string.Equals(a.IndexVar, first.IndexVar, StringComparison.Ordinal) &&
                                  a.Stride == first.Stride))
            {
                result.Add(group.Key);
            }
        }
        return result;
    }

    private sealed record ScheduleEdge(string FromOp, string ToOp, int WeightBase, int Distance, string Reason);

    private static List<ScheduleEdge> BuildAllEdges(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlyList<LoopDependence> deps,
        Dictionary<string, LoopOperation> opById)
    {
        var edges = new List<ScheduleEdge>();
        foreach (var op in operations)
        {
            foreach (var predId in op.Operands)
                edges.Add(new ScheduleEdge(predId, op.Id, opById[predId].Latency, 0, "dataflow"));
        }
        foreach (var dep in deps)
            edges.Add(new ScheduleEdge(dep.FromOp, dep.ToOp, opById[dep.FromOp].Latency, dep.Distance, dep.Reason));
        return edges;
    }

    private static List<string> ComputeIntraIterationTopologicalOrder(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlyList<LoopDependence> deps,
        Dictionary<string, LoopOperation> opById)
    {
        var inDeg = operations.ToDictionary(o => o.Id, _ => 0, StringComparer.Ordinal);
        var succ = operations.ToDictionary(o => o.Id, _ => new List<string>(), StringComparer.Ordinal);

        foreach (var op in operations)
        {
            foreach (var pred in op.Operands)
            {
                succ[pred].Add(op.Id);
                inDeg[op.Id]++;
            }
        }
        foreach (var dep in deps.Where(d => d.Distance == 0))
        {
            succ[dep.FromOp].Add(dep.ToOp);
            inDeg[dep.ToOp]++;
        }

        var ready = new SortedSet<string>(inDeg.Where(kv => kv.Value == 0).Select(kv => kv.Key), StringComparer.Ordinal);
        var order = new List<string>(operations.Count);
        while (ready.Count > 0)
        {
            string u = ready.Min!;
            ready.Remove(u);
            order.Add(u);
            foreach (var v in succ[u])
            {
                inDeg[v]--;
                if (inDeg[v] == 0) ready.Add(v);
            }
        }
        if (order.Count != operations.Count)
            throw new ArgumentException("Intra-iteration (distance=0) dependences contain a cycle.");
        return order;
    }

    private static bool CheckDifferenceConstraintsFeasible(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlyList<ScheduleEdge> edges,
        int ii,
        out ScheduleEdge? failingEdge)
    {
        var dist = operations.ToDictionary(o => o.Id, _ => 0, StringComparer.Ordinal);
        failingEdge = null;
        for (int iter = 0; iter <= operations.Count; iter++)
        {
            bool changed = false;
            foreach (var e in edges)
            {
                int w = e.WeightBase - (e.Distance * ii);
                int cand = dist[e.FromOp] + w;
                if (cand > dist[e.ToOp])
                {
                    if (iter == operations.Count)
                    {
                        failingEdge = e;
                        return false;
                    }
                    dist[e.ToOp] = cand;
                    changed = true;
                }
            }
            if (!changed) break;
        }
        return true;
    }

    private static bool TryModuloSchedule(
        IReadOnlyList<LoopOperation> operations,
        IReadOnlyList<string> topoOrder,
        IReadOnlyList<ScheduleEdge> edges,
        IReadOnlyDictionary<string, int> capacities,
        Dictionary<string, LoopOperation> opById,
        int ii,
        out Dictionary<string, int> result)
    {
        int n = operations.Count;
        var idxOf = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) idxOf[operations[i].Id] = i;

        const int NegInf = -1_000_000_000;
        var dist = new int[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                dist[i, j] = i == j ? 0 : NegInf;

        foreach (var e in edges)
        {
            int u = idxOf[e.FromOp];
            int v = idxOf[e.ToOp];
            int w = e.WeightBase - (e.Distance * ii);
            if (w > dist[u, v]) dist[u, v] = w;
        }

        for (int k = 0; k < n; k++)
            for (int i = 0; i < n; i++)
                if (dist[i, k] > NegInf / 2)
                    for (int j = 0; j < n; j++)
                        if (dist[k, j] > NegInf / 2 && dist[i, k] + dist[k, j] > dist[i, j])
                            dist[i, j] = dist[i, k] + dist[k, j];

        for (int i = 0; i < n; i++)
            if (dist[i, i] > 0)
            {
                result = new Dictionary<string, int>();
                return false;
            }

        var minCycle = new int[n];
        for (int j = 0; j < n; j++)
        {
            int m = 0;
            for (int i = 0; i < n; i++)
                if (dist[i, j] > m) m = dist[i, j];
            minCycle[j] = m;
        }

        var sched = new Dictionary<string, int>(StringComparer.Ordinal);
        var slotUsage = new Dictionary<(int Slot, string Resource), int>();

        foreach (var id in topoOrder)
        {
            var op = opById[id];
            int u = idxOf[id];
            int earliest = minCycle[u];
            int latest = int.MaxValue;

            foreach (var (placedId, placedC) in sched)
            {
                int k = idxOf[placedId];
                if (dist[k, u] > NegInf / 2)
                    earliest = Math.Max(earliest, placedC + dist[k, u]);
                if (dist[u, k] > NegInf / 2)
                    latest = Math.Min(latest, placedC - dist[u, k]);
            }

            int chosen = -1;
            int searchMax = Math.Min(latest, earliest + ii - 1);
            for (int c = earliest; c <= searchMax; c++)
            {
                if (op.Resource is null)
                {
                    chosen = c;
                    break;
                }
                var key = (c % ii, op.Resource);
                slotUsage.TryGetValue(key, out int used);
                if (used < capacities[op.Resource])
                {
                    chosen = c;
                    slotUsage[key] = used + 1;
                    break;
                }
            }

            if (chosen < 0)
            {
                result = new Dictionary<string, int>();
                return false;
            }
            sched[id] = chosen;
        }

        result = sched;
        return true;
    }
}
