using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using SharpHDL.Core.Rtl;

namespace SharpHDL.HLS;

/// <summary>Target FPGA DSP resource profile and timing/mux cost parameters.</summary>
public sealed record DspTargetProfile(
    string Name,
    int SliceWidthA,
    int SliceWidthB,
    int MaxDspBlocks,
    int DspCost,
    int MuxCostPerInput,
    int StageBudget)
{
    public static DspTargetProfile Gowin18x18(int maxDspBlocks = 24, int stageBudget = 8) =>
        new("Gowin_MULT18X18", 18, 18, maxDspBlocks, DspCost: 4, MuxCostPerInput: 1, StageBudget: stageBudget);

    public static DspTargetProfile Ice40Mac16(int maxDspBlocks = 8, int stageBudget = 8) =>
        new("Lattice_SB_MAC16", 16, 16, maxDspBlocks, DspCost: 4, MuxCostPerInput: 1, StageBudget: stageBudget);

    public static DspTargetProfile Xilinx7Series27x18(int maxDspBlocks = 40, int stageBudget = 8) =>
        new("Xilinx_DSP48E1", 27, 18, maxDspBlocks, DspCost: 4, MuxCostPerInput: 1, StageBudget: stageBudget);

    public static DspTargetProfile Generic18x18(int maxDspBlocks = 4, int stageBudget = 8) =>
        new("Generic_18x18", 18, 18, maxDspBlocks, DspCost: 4, MuxCostPerInput: 1, StageBudget: stageBudget);

    public int ComputeDspBlocks(int widthA, int widthB)
    {
        if (widthA < 1 || widthB < 1)
            throw new ArgumentOutOfRangeException(nameof(widthA), "Operand widths must be >= 1.");
        int aSlices = (widthA + SliceWidthA - 1) / SliceWidthA;
        int bSlices = (widthB + SliceWidthB - 1) / SliceWidthB;
        int aSwap = (widthA + SliceWidthB - 1) / SliceWidthB;
        int bSwap = (widthB + SliceWidthA - 1) / SliceWidthA;
        return Math.Min(aSlices * bSlices, aSwap * bSwap);
    }
}

/// <summary>A multiply operation scheduled inside a specific FSM state.</summary>
public sealed record StateMultiplyOp(
    string Id,
    int StateIndex,
    int LeftWidth,
    int RightWidth,
    bool IsPowerOfTwoConstant = false,
    int OperandArrivalCost = 0,
    int DownstreamCost = 0,
    IReadOnlyList<string>? SameStatePredecessors = null);

public enum MultiplyBindingKind
{
    SharedDspUnit,
    DedicatedDspUnit,
    ShiftStrengthReduced,
    FabricLut
}

public sealed record BoundMultiplyAssignment(
    string OpId,
    int OriginalState,
    int EffectiveState,
    int LeftWidth,
    int RightWidth,
    MultiplyBindingKind Kind,
    string UnitId,
    int DspBlocks,
    bool PreRegisteredOperands,
    int EstimatedPathCost,
    string Reason);

public sealed record SharedDspUnitSummary(
    string UnitId,
    int WidthA,
    int WidthB,
    int BlocksPerUse,
    bool PreRegisteredOperands,
    int LongestPathCost,
    IReadOnlyList<string> AssignedOpIds);

public sealed class ResourceBindingReport
{
    public DspTargetProfile Profile { get; }
    public IReadOnlyList<BoundMultiplyAssignment> Assignments { get; }
    public IReadOnlyList<SharedDspUnitSummary> Units { get; }
    public int TotalDspBlocks { get; }
    public int LongestUnitPath { get; }
    public int PreRegisteredUnitCount { get; }
    public int DeferredOpCount { get; }
    public IReadOnlyList<string> Warnings { get; }

    internal ResourceBindingReport(
        DspTargetProfile profile,
        IReadOnlyList<BoundMultiplyAssignment> assignments,
        IReadOnlyList<SharedDspUnitSummary> units,
        int totalDspBlocks,
        int longestUnitPath,
        int preRegisteredUnitCount,
        int deferredOpCount,
        IReadOnlyList<string> warnings)
    {
        Profile = profile;
        Assignments = assignments;
        Units = units;
        TotalDspBlocks = totalDspBlocks;
        LongestUnitPath = longestUnitPath;
        PreRegisteredUnitCount = preRegisteredUnitCount;
        DeferredOpCount = deferredOpCount;
        Warnings = warnings;
    }
}

/// <summary>
/// Clean-room cross-state DSP multiplier binder with skip-sharing heuristics (power-of-2 constants,
/// narrow operands &lt; 6 bits, same-state chained multiplies), device DSP slice budgeting across states,
/// and operand pre-registration fallback when multiplexer fan-in pushes a shared unit over the stage budget.
/// </summary>
public static class CrossStateResourceBinder
{
    private sealed class MutableUnit
    {
        public required string UnitId { get; init; }
        public required int WidthA { get; init; }
        public required int WidthB { get; init; }
        public required int Blocks { get; init; }
        public required bool AllowSharing { get; init; }
        public Dictionary<int, List<(StateMultiplyOp Op, int EffectiveState)>> ByState { get; } = new();
        public List<(StateMultiplyOp Op, int EffectiveState)> AllUses { get; } = new();
        public bool PreRegistered { get; set; }
    }

    public static ResourceBindingReport Bind(IReadOnlyList<StateMultiplyOp> ops, DspTargetProfile profile)
    {
        ArgumentNullException.ThrowIfNull(ops);
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.SliceWidthA < 1 || profile.SliceWidthB < 1 || profile.MaxDspBlocks < 1 ||
            profile.DspCost < 1 || profile.MuxCostPerInput < 0 || profile.StageBudget < 1)
            throw new ArgumentOutOfRangeException(nameof(profile), "Invalid DSP target profile.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in ops)
        {
            if (string.IsNullOrWhiteSpace(op.Id))
                throw new ArgumentException("Operation Id must not be empty.");
            if (!seen.Add(op.Id))
                throw new ArgumentException($"Duplicate operation Id '{op.Id}'.");
            if (op.StateIndex < 0 || op.LeftWidth < 1 || op.RightWidth < 1 ||
                op.OperandArrivalCost < 0 || op.DownstreamCost < 0)
                throw new ArgumentOutOfRangeException(nameof(ops), $"Invalid parameters on operation '{op.Id}'.");
        }
        foreach (var op in ops)
        {
            if (op.SameStatePredecessors is null) continue;
            foreach (var pred in op.SameStatePredecessors)
                if (!seen.Contains(pred))
                    throw new ArgumentException($"Operation '{op.Id}' references unknown predecessor '{pred}'.");
        }

        var warnings = new List<string>();
        var nonDspAssignments = new List<BoundMultiplyAssignment>();
        var dspCandidates = new List<StateMultiplyOp>();

        // 1. Apply skip-sharing strength reduction / narrow-LUT heuristics.
        foreach (var op in ops)
        {
            if (op.IsPowerOfTwoConstant)
            {
                int cost = op.OperandArrivalCost + op.DownstreamCost;
                nonDspAssignments.Add(new BoundMultiplyAssignment(
                    op.Id, op.StateIndex, op.StateIndex, op.LeftWidth, op.RightWidth,
                    MultiplyBindingKind.ShiftStrengthReduced, $"shift_{op.Id}", 0,
                    false, cost, "Power-of-two constant multiply lowered to wiring shift (0 DSP)."));
                continue;
            }
            if (Math.Min(op.LeftWidth, op.RightWidth) < 6)
            {
                int cost = op.OperandArrivalCost + 1 + op.DownstreamCost;
                nonDspAssignments.Add(new BoundMultiplyAssignment(
                    op.Id, op.StateIndex, op.StateIndex, op.LeftWidth, op.RightWidth,
                    MultiplyBindingKind.FabricLut, $"lut_mul_{op.Id}", 0,
                    false, cost, "Operand narrower than 6 bits kept in fabric LUTs (0 DSP)."));
                continue;
            }
            dspCandidates.Add(op);
        }

        // 2. Enforce per-cycle DSP block budget by deferring excess operations to later states.
        //    Defer operations sequentially in state order, shifting dependent states forward so dependencies hold.
        var opById = ops.ToDictionary(o => o.Id, StringComparer.Ordinal);
        var effectiveState = dspCandidates.ToDictionary(o => o.Id, o => o.StateIndex, StringComparer.Ordinal);
        int deferredCount = 0;

        // Topological sort within each state and overall state ordering.
        var orderedCandidates = dspCandidates
            .OrderBy(o => o.StateIndex)
            .ThenBy(o => o.SameStatePredecessors?.Count ?? 0)
            .ThenBy(o => o.Id, StringComparer.Ordinal)
            .ToList();

        var stateDspUsage = new Dictionary<int, int>();
        foreach (var op in orderedCandidates)
        {
            int blocks = profile.ComputeDspBlocks(op.LeftWidth, op.RightWidth);
            if (blocks > profile.MaxDspBlocks)
            {
                warnings.Add(
                    $"Operation '{op.Id}' ({op.LeftWidth}x{op.RightWidth}) requires {blocks} DSP blocks, exceeding device limit {profile.MaxDspBlocks}.");
            }

            int s = Math.Max(op.StateIndex, effectiveState[op.Id]);
            if (op.SameStatePredecessors is not null)
            {
                foreach (var pred in op.SameStatePredecessors)
                {
                    if (effectiveState.TryGetValue(pred, out int predState))
                        s = Math.Max(s, predState);
                }
            }

            while (stateDspUsage.GetValueOrDefault(s) + blocks > profile.MaxDspBlocks &&
                   stateDspUsage.GetValueOrDefault(s) > 0)
            {
                s++;
            }

            if (s != op.StateIndex)
            {
                deferredCount++;
                warnings.Add($"Deferred '{op.Id}' from state {op.StateIndex} to state {s} to honor MaxDspBlocks={profile.MaxDspBlocks}.");
            }
            effectiveState[op.Id] = s;
            stateDspUsage[s] = stateDspUsage.GetValueOrDefault(s) + blocks;
        }

        // 3. Cross-state unit sharing across mutually exclusive states (skip sharing for same-state chained multiplies).
        var units = new List<MutableUnit>();
        int sharedUnitIdx = 0;
        int dedicatedUnitIdx = 0;
        var opUnitMap = new Dictionary<string, MutableUnit>(StringComparer.Ordinal);

        foreach (var op in orderedCandidates)
        {
            int s = effectiveState[op.Id];
            int blocks = profile.ComputeDspBlocks(op.LeftWidth, op.RightWidth);
            bool hasSameStateChain = op.SameStatePredecessors is { Count: > 0 } preds &&
                                     preds.Any(p => effectiveState.TryGetValue(p, out int ps) && ps == s);

            // Also keep dedicated if any downstream op in the same state depends on this op.
            bool feedsSameStateMul = orderedCandidates.Any(other =>
                effectiveState[other.Id] == s &&
                other.SameStatePredecessors is not null &&
                other.SameStatePredecessors.Contains(op.Id, StringComparer.Ordinal));

            int wA = Math.Max(op.LeftWidth, op.RightWidth);
            int wB = Math.Min(op.LeftWidth, op.RightWidth);

            MutableUnit? chosen = null;
            if (!hasSameStateChain && !feedsSameStateMul)
            {
                foreach (var u in units)
                {
                    if (!u.AllowSharing || u.ByState.ContainsKey(s)) continue;
                    // Share units of matching shape or matching DSP slice footprint (18x18-equivalent).
                    if (u.WidthA == wA && u.WidthB == wB && u.Blocks == blocks)
                    {
                        // Only share if multiplexing does not immediately bust the stage budget (or if no unshared alternative fits budget).
                        int candidateFanIn = u.AllUses.Count + 1;
                        int maxArr = Math.Max(op.OperandArrivalCost, u.AllUses.Max(x => x.Op.OperandArrivalCost));
                        int maxDown = Math.Max(op.DownstreamCost, u.AllUses.Max(x => x.Op.DownstreamCost));
                        int muxCost = candidateFanIn > 1 ? (candidateFanIn - 1) * profile.MuxCostPerInput : 0;
                        int projectedCost = maxArr + muxCost + profile.DspCost + maxDown;
                        int unsharedCost = op.OperandArrivalCost + profile.DspCost + op.DownstreamCost;

                        // Keep sharing if projected fits stage budget OR total DSP blocks across states must stay within MaxDspBlocks.
                        int currentSharedBlocks = units.Sum(x => x.Blocks);
                        if (projectedCost <= profile.StageBudget || currentSharedBlocks + blocks > profile.MaxDspBlocks)
                        {
                            chosen = u;
                            break;
                        }
                    }
                }
            }

            if (chosen is null)
            {
                bool allowShare = !hasSameStateChain && !feedsSameStateMul;
                chosen = new MutableUnit
                {
                    UnitId = allowShare ? $"dsp_shared_{++sharedUnitIdx}" : $"dsp_ded_{++dedicatedUnitIdx}",
                    WidthA = wA,
                    WidthB = wB,
                    Blocks = blocks,
                    AllowSharing = allowShare
                };
                units.Add(chosen);
            }

            if (!chosen.ByState.TryGetValue(s, out var list))
            {
                list = new List<(StateMultiplyOp, int)>();
                chosen.ByState[s] = list;
            }
            list.Add((op, s));
            chosen.AllUses.Add((op, s));
            opUnitMap[op.Id] = chosen;
        }

        // 4. Check shared-unit mux path vs StageBudget; trigger operand pre-registration fallback if over clock.
        var unitSummaries = new List<SharedDspUnitSummary>();
        int preRegCount = 0;
        int longestPath = nonDspAssignments.Select(a => a.EstimatedPathCost).DefaultIfEmpty(0).Max();

        foreach (var u in units)
        {
            int maxArr = u.AllUses.Max(x => x.Op.OperandArrivalCost);
            int maxDown = u.AllUses.Max(x => x.Op.DownstreamCost);
            int fanIn = u.AllUses.Count;
            int muxCost = fanIn > 1 ? (fanIn - 1) * profile.MuxCostPerInput : 0;
            int pathCost = maxArr + muxCost + profile.DspCost + maxDown;

            if (pathCost > profile.StageBudget && fanIn > 1)
            {
                u.PreRegistered = true;
                preRegCount++;
                // Pre-registering latches muxed operands the cycle before, cutting arrival + mux cost out of the DSP cycle.
                pathCost = profile.DspCost + maxDown;
                warnings.Add(
                    $"Shared unit '{u.UnitId}' mux path exceeded StageBudget={profile.StageBudget}; " +
                    $"enabled operand pre-registration (post-register path cost={pathCost}).");
                if (pathCost > profile.StageBudget)
                {
                    warnings.Add(
                        $"Shared unit '{u.UnitId}' still exceeds StageBudget={profile.StageBudget} after operand pre-registration (cost={pathCost}).");
                }
            }
            else if (pathCost > profile.StageBudget)
            {
                warnings.Add(
                    $"Unit '{u.UnitId}' path cost {pathCost} exceeds StageBudget={profile.StageBudget}.");
            }

            longestPath = Math.Max(longestPath, pathCost);
            unitSummaries.Add(new SharedDspUnitSummary(
                u.UnitId,
                u.WidthA,
                u.WidthB,
                u.Blocks,
                u.PreRegistered,
                pathCost,
                Array.AsReadOnly(u.AllUses.Select(x => x.Op.Id).ToArray())));
        }

        var allAssignments = new List<BoundMultiplyAssignment>(nonDspAssignments);
        foreach (var op in orderedCandidates)
        {
            var u = opUnitMap[op.Id];
            var summary = unitSummaries.First(s => s.UnitId == u.UnitId);
            var kind = u.AllowSharing && u.AllUses.Count > 1
                ? MultiplyBindingKind.SharedDspUnit
                : MultiplyBindingKind.DedicatedDspUnit;
            string reason = kind == MultiplyBindingKind.SharedDspUnit
                ? (u.PreRegistered ? "Shared across states with pre-registered operands." : "Shared across mutually exclusive states.")
                : "Dedicated DSP unit (single use or same-state chained multiply).";
            allAssignments.Add(new BoundMultiplyAssignment(
                op.Id,
                op.StateIndex,
                effectiveState[op.Id],
                op.LeftWidth,
                op.RightWidth,
                kind,
                u.UnitId,
                u.Blocks,
                u.PreRegistered,
                summary.LongestPathCost,
                reason));
        }

        int totalBlocks = units.Sum(u => u.Blocks);
        return new ResourceBindingReport(
            profile,
            Array.AsReadOnly(allAssignments.ToArray()),
            Array.AsReadOnly(unitSummaries.ToArray()),
            totalBlocks,
            longestPath,
            preRegCount,
            deferredCount,
            Array.AsReadOnly(warnings.ToArray()));
    }

    /// <summary>
    /// Lower a <see cref="ResourceBindingReport"/> into a synthesizable multi-state <see cref="Component"/>
    /// with state-multiplexed shared DSP multipliers and optional operand pre-registration stages.
    /// </summary>
    public static Component BuildSharedMultiplierComponent(ResourceBindingReport report, int dataWidth = 16)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (dataWidth is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "dataWidth must be in 1..32.");
        if (report.Assignments.Count == 0)
            throw new ArgumentException("Report must contain at least one multiply assignment.", nameof(report));

        return new SharedMultiplierRtlComponent(report, dataWidth);
    }

    private sealed class SharedMultiplierRtlComponent : Component
    {
        private readonly ResourceBindingReport report;
        private readonly int dataWidth;

        public SharedMultiplierRtlComponent(ResourceBindingReport report, int dataWidth)
            : base(BuildSig(report, dataWidth))
        {
            this.report = report;
            this.dataWidth = dataWidth;
        }

        private static Signature BuildSig(ResourceBindingReport report, int dataWidth)
        {
            var members = new List<SignatureMember>
            {
                Signature.In("start", Shape.Bit),
                Signature.Out("busy", Shape.Bit),
                Signature.Out("done", Shape.Bit)
            };
            foreach (var a in report.Assignments.OrderBy(x => x.OpId, StringComparer.Ordinal))
            {
                members.Add(Signature.In($"in_{a.OpId}_a", Shape.Unsigned(dataWidth)));
                members.Add(Signature.In($"in_{a.OpId}_b", Shape.Unsigned(dataWidth)));
                members.Add(Signature.Out($"out_{a.OpId}", Shape.Unsigned(dataWidth)));
            }
            return new Signature(members);
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var dom = m.Domain("sync");
            var shape = Shape.Unsigned(dataWidth);

            var outRegs = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
            foreach (var a in report.Assignments)
            {
                var r = RtlSignal.Unsigned(dataWidth, $"res_{a.OpId}");
                outRegs[a.OpId] = r;
                m.Comb.Drive(Port($"out_{a.OpId}"), r);
            }

            // Build one physical multiplier expression per unit (SharedDspUnit or DedicatedDspUnit),
            // and pre-registers where PreRegisteredOperands == true.
            var unitByOp = new Dictionary<string, SharedDspUnitSummary>(StringComparer.Ordinal);
            foreach (var u in report.Units)
                foreach (var opId in u.AssignedOpIds)
                    unitByOp[opId] = u;

            var preRegA = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
            var preRegB = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
            var unitMuxA = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
            var unitMuxB = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
            var unitProduct = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);

            foreach (var u in report.Units)
            {
                var muxA = RtlSignal.Unsigned(dataWidth, $"{u.UnitId}_mux_a");
                var muxB = RtlSignal.Unsigned(dataWidth, $"{u.UnitId}_mux_b");
                var prod = RtlSignal.Unsigned(dataWidth, $"{u.UnitId}_prod");
                unitMuxA[u.UnitId] = muxA;
                unitMuxB[u.UnitId] = muxB;
                unitProduct[u.UnitId] = prod;

                if (u.PreRegisteredOperands)
                {
                    var ra = RtlSignal.Unsigned(dataWidth, $"{u.UnitId}_pre_a");
                    var rb = RtlSignal.Unsigned(dataWidth, $"{u.UnitId}_pre_b");
                    preRegA[u.UnitId] = ra;
                    preRegB[u.UnitId] = rb;
                    m.Comb.Drive(prod, (ra * rb).Resize(shape));
                }
                else
                {
                    m.Comb.Drive(prod, (muxA * muxB).Resize(shape));
                }
            }

            var statesList = report.Assignments.Select(a => a.EffectiveState).Distinct().OrderBy(s => s).ToArray();
            var byState = report.Assignments.GroupBy(a => a.EffectiveState).ToDictionary(g => g.Key, g => g.ToArray());

            var doneReg = RtlSignal.Bit("done_reg");
            var busySig = RtlSignal.Bit("busy_sig");
            m.Comb.Drive(Port("done"), doneReg);
            m.Comb.Drive(Port("busy"), busySig);
            dom.Next(doneReg, 0);

            // Build sequential FSM with optional PREP_<state> cycles before EXEC_<state> when pre-registered units run in that state.
            var scheduleNames = new List<string>();
            var preStates = new HashSet<int>();
            foreach (int st in statesList)
            {
                bool needsPre = byState[st].Any(a => a.PreRegisteredOperands);
                if (needsPre)
                {
                    preStates.Add(st);
                    scheduleNames.Add($"PREP_{st}");
                }
                scheduleNames.Add($"EXEC_{st}");
            }

            m.Fsm("dsp_sched", fsm =>
            {
                fsm.State("IDLE", () =>
                {
                    m.Comb.Drive(busySig, 0);
                    m.If(Port("start"), () =>
                    {
                        fsm.Next = scheduleNames[0];
                    });
                });

                for (int si = 0; si < statesList.Length; si++)
                {
                    int st = statesList[si];
                    var opsInState = byState[st];
                    bool hasPre = preStates.Contains(st);
                    string execName = $"EXEC_{st}";
                    string nextAfterExec = si + 1 < statesList.Length
                        ? (preStates.Contains(statesList[si + 1]) ? $"PREP_{statesList[si + 1]}" : $"EXEC_{statesList[si + 1]}")
                        : "DONE";

                    if (hasPre)
                    {
                        fsm.State($"PREP_{st}", () =>
                        {
                            m.Comb.Drive(busySig, 1);
                            foreach (var a in opsInState.Where(x => x.PreRegisteredOperands))
                            {
                                dom.Next(preRegA[a.UnitId], Port($"in_{a.OpId}_a"));
                                dom.Next(preRegB[a.UnitId], Port($"in_{a.OpId}_b"));
                            }
                            fsm.Next = execName;
                        });
                    }

                    fsm.State(execName, () =>
                    {
                        m.Comb.Drive(busySig, 1);
                        foreach (var a in opsInState)
                        {
                            if (a.Kind is MultiplyBindingKind.SharedDspUnit or MultiplyBindingKind.DedicatedDspUnit)
                            {
                                if (!a.PreRegisteredOperands)
                                {
                                    m.Comb.Drive(unitMuxA[a.UnitId], Port($"in_{a.OpId}_a"));
                                    m.Comb.Drive(unitMuxB[a.UnitId], Port($"in_{a.OpId}_b"));
                                }
                                dom.Next(outRegs[a.OpId], unitProduct[a.UnitId]);
                            }
                            else
                            {
                                dom.Next(outRegs[a.OpId], (Port($"in_{a.OpId}_a") * Port($"in_{a.OpId}_b")).Resize(shape));
                            }
                        }
                        if (nextAfterExec == "DONE")
                            dom.Next(doneReg, 1);
                        fsm.Next = nextAfterExec;
                    });
                }

                fsm.State("DONE", () =>
                {
                    m.Comb.Drive(busySig, 0);
                    fsm.Next = "IDLE";
                });
            });

            return m;
        }
    }
}
