using System.Numerics;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

public enum SatStatus
{
    Satisfiable,
    Unsatisfiable,
    BudgetExceeded,
    Cancelled
}

public sealed record SatResult(
    SatStatus Status,
    bool[]? Model,
    int Conflicts,
    int Decisions,
    int Propagations);

/// <summary>
/// Self-contained, zero-dependency pure-C# Conflict-Driven Clause Learning (CDCL) SAT solver
/// with 2-watched-literal propagation, 1-UIP conflict analysis, VSIDS branching, Luby restarts,
/// and mandatory post-solve model verification (<c>PAR-005</c>, <c>VER-005</c>).
/// </summary>
public sealed class CdclSatSolver
{
    private readonly List<int[]> clauses = new();
    private readonly List<int[]> originalClauses = new();
    private readonly List<List<int>> watches = new() { new(), new() }; // indexed by literal (var << 1 | neg)
    private readonly List<sbyte> values = new() { -1 }; // -1 = unassigned, 0 = false, 1 = true (1-indexed)
    private readonly List<int> level = new() { 0 };
    private readonly List<int> reason = new() { -1 };
    private readonly List<double> activity = new() { 0.0 };
    private readonly List<bool> phaseHint = new() { false };
    private readonly List<int> trail = new();
    private readonly List<int> trailLim = new();
    private readonly List<int> varOrder = new(); // maintained sorted lazily or via max scan / heap
    private readonly HashSet<int> inHeap = new();
    private readonly List<int> heap = new();
    private readonly List<int> heapPos = new() { -1 };

    private int propHead;
    private double varInc = 1.0;
    private bool topLevelConflict;

    public int NumVars => values.Count - 1;
    public int ClauseCount => originalClauses.Count;

    public static int MakeLit(int varId, bool negated = false)
    {
        if (varId < 1) throw new ArgumentOutOfRangeException(nameof(varId));
        return (varId << 1) | (negated ? 1 : 0);
    }

    public static int Neg(int lit) => lit ^ 1;

    public int AllocVar(bool defaultPhase = false)
    {
        int id = values.Count;
        values.Add(-1);
        level.Add(0);
        reason.Add(-1);
        activity.Add(0.0);
        phaseHint.Add(defaultPhase);
        watches.Add(new List<int>());
        watches.Add(new List<int>());
        heapPos.Add(-1);
        PushHeap(id);
        return id;
    }

    public void AddClause(params int[] lits) => AddClause(lits.AsSpan());

    public void AddClause(ReadOnlySpan<int> rawLits)
    {
        originalClauses.Add(rawLits.ToArray());
        if (topLevelConflict) return;

        // Deduplicate & drop tautological clauses cleanly.
        var clean = new List<int>(rawLits.Length);
        var seen = new HashSet<int>();
        foreach (int l in rawLits)
        {
            if (seen.Contains(Neg(l)))
                return; // Tautology
            if (seen.Add(l))
            {
                int ev = EvalLit(l);
                if (ev == 1) return; // Already satisfied at level 0
                if (ev == -1) clean.Add(l);
            }
        }

        if (clean.Count == 0)
        {
            topLevelConflict = true;
            return;
        }
        if (clean.Count == 1)
        {
            if (!Enqueue(clean[0], -1))
            {
                topLevelConflict = true;
                return;
            }
            if (Propagate() >= 0)
                topLevelConflict = true;
            return;
        }

        int idx = clauses.Count;
        var arr = clean.ToArray();
        clauses.Add(arr);
        watches[arr[0]].Add(idx);
        watches[arr[1]].Add(idx);
    }

    public SatResult Solve(int conflictBudget = 50_000, CancellationToken cancellationToken = default)
    {
        if (conflictBudget < 0) throw new ArgumentOutOfRangeException(nameof(conflictBudget));
        if (topLevelConflict || Propagate() >= 0)
            return new SatResult(SatStatus.Unsatisfiable, null, 0, 0, propHead);

        int conflicts = 0;
        int decisions = 0;
        int propagations = propHead;
        int restartIdx = 0;
        int conflictsUntilRestart = Luby(restartIdx) * 64;

        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
                return new SatResult(SatStatus.Cancelled, null, conflicts, decisions, propagations);

            int confl = Propagate();
            propagations = Math.Max(propagations, propHead);

            if (confl >= 0)
            {
                conflicts++;
                if (CurrentLevel() == 0)
                    return new SatResult(SatStatus.Unsatisfiable, null, conflicts, decisions, propagations);

                if (conflicts > conflictBudget)
                    return new SatResult(SatStatus.BudgetExceeded, null, conflicts, decisions, propagations);

                AnalyzeConflict(confl, out var learnt, out int btLevel);
                CancelUntil(btLevel);

                if (learnt.Count == 1)
                {
                    if (!Enqueue(learnt[0], -1))
                        return new SatResult(SatStatus.Unsatisfiable, null, conflicts, decisions, propagations);
                }
                else
                {
                    int ci = clauses.Count;
                    var arr = learnt.ToArray();
                    clauses.Add(arr);
                    watches[arr[0]].Add(ci);
                    watches[arr[1]].Add(ci);
                    Enqueue(arr[0], ci);
                }

                varInc /= 0.95;
                if (varInc > 1e100)
                {
                    for (int v = 1; v <= NumVars; v++) activity[v] *= 1e-100;
                    varInc *= 1e-100;
                }

                if (--conflictsUntilRestart <= 0)
                {
                    CancelUntil(0);
                    restartIdx++;
                    conflictsUntilRestart = Luby(restartIdx) * 64;
                }
            }
            else
            {
                int nextVar = PickBranchVar();
                if (nextVar == 0)
                {
                    var model = new bool[NumVars + 1];
                    for (int v = 1; v <= NumVars; v++)
                        model[v] = values[v] == 1;

                    VerifyModel(model);
                    return new SatResult(SatStatus.Satisfiable, model, conflicts, decisions, propagations);
                }

                decisions++;
                NewDecisionLevel();
                int decLit = MakeLit(nextVar, negated: !phaseHint[nextVar]);
                Enqueue(decLit, -1);
            }
        }
    }

    private void VerifyModel(bool[] model)
    {
        foreach (var cl in originalClauses)
        {
            bool sat = false;
            foreach (int l in cl)
            {
                int v = l >> 1;
                bool sign = (l & 1) != 0;
                if (v >= 1 && v < model.Length && (model[v] ^ sign))
                {
                    sat = true;
                    break;
                }
            }
            if (!sat)
                throw new InvalidOperationException("CDCL SAT solver internal error: candidate model violates an input clause.");
        }
    }

    private int CurrentLevel() => trailLim.Count;

    private void NewDecisionLevel() => trailLim.Add(trail.Count);

    private int EvalLit(int lit)
    {
        int s = values[lit >> 1];
        if (s < 0) return -1;
        return s ^ (lit & 1);
    }

    private bool Enqueue(int lit, int reasonClause)
    {
        int ev = EvalLit(lit);
        if (ev == 0) return false;
        if (ev == 1) return true;

        int v = lit >> 1;
        values[v] = (sbyte)((lit & 1) == 0 ? 1 : 0);
        level[v] = CurrentLevel();
        reason[v] = reasonClause;
        phaseHint[v] = values[v] == 1;
        trail.Add(lit);
        return true;
    }

    private void CancelUntil(int targetLevel)
    {
        if (CurrentLevel() <= targetLevel) return;
        int cut = trailLim[targetLevel];
        for (int i = trail.Count - 1; i >= cut; i--)
        {
            int v = trail[i] >> 1;
            values[v] = -1;
            reason[v] = -1;
            PushHeap(v);
        }
        trail.RemoveRange(cut, trail.Count - cut);
        trailLim.RemoveRange(targetLevel, trailLim.Count - targetLevel);
        propHead = cut;
    }

    private int Propagate()
    {
        while (propHead < trail.Count)
        {
            int p = trail[propHead++];
            int falseLit = Neg(p);
            var ws = watches[falseLit];
            int i = 0;
            while (i < ws.Count)
            {
                int ci = ws[i];
                var c = clauses[ci];
                if (c[0] == falseLit)
                {
                    c[0] = c[1];
                    c[1] = falseLit;
                }

                if (EvalLit(c[0]) == 1)
                {
                    i++;
                    continue;
                }

                bool moved = false;
                for (int k = 2; k < c.Length; k++)
                {
                    if (EvalLit(c[k]) != 0)
                    {
                        c[1] = c[k];
                        c[k] = falseLit;
                        watches[c[1]].Add(ci);
                        ws[i] = ws[^1];
                        ws.RemoveAt(ws.Count - 1);
                        moved = true;
                        break;
                    }
                }
                if (moved) continue;

                if (EvalLit(c[0]) == 0)
                    return ci;

                Enqueue(c[0], ci);
                i++;
            }
        }
        return -1;
    }

    private void AnalyzeConflict(int conflictClause, out List<int> learnt, out int btLevel)
    {
        learnt = new List<int> { 0 }; // reserve slot 0 for UIP literal
        var seenVars = new List<int>();
        var seen = new HashSet<int>();
        int pathC = 0;
        int p = -1;
        int idx = trail.Count - 1;

        do
        {
            var c = p == -1 ? clauses[conflictClause] : clauses[reason[p >> 1]];
            int start = p == -1 ? 0 : 1;
            for (int j = start; j < c.Length; j++)
            {
                int q = c[j];
                int qVar = q >> 1;
                if (level[qVar] > 0 && seen.Add(qVar))
                {
                    BumpVar(qVar);
                    seenVars.Add(qVar);
                    if (level[qVar] >= CurrentLevel())
                        pathC++;
                    else
                        learnt.Add(q);
                }
            }

            while (true)
            {
                p = trail[idx--];
                if (seen.Contains(p >> 1)) break;
            }
            seen.Remove(p >> 1);
            pathC--;
        } while (pathC > 0);

        learnt[0] = Neg(p);
        int writeIdx = 1;
        for (int i = 1; i < learnt.Count; i++)
        {
            int lit = learnt[i];
            int rIdx = reason[lit >> 1];
            bool redundant = false;
            if (rIdx >= 0)
            {
                var rClause = clauses[rIdx];
                redundant = true;
                for (int k = 1; k < rClause.Length; k++)
                {
                    int rv = rClause[k] >> 1;
                    if (level[rv] > 0 && !seen.Contains(rv))
                    {
                        redundant = false;
                        break;
                    }
                }
            }
            if (!redundant)
                learnt[writeIdx++] = lit;
        }
        if (writeIdx < learnt.Count)
            learnt.RemoveRange(writeIdx, learnt.Count - writeIdx);

        if (learnt.Count == 1)
        {
            btLevel = 0;
        }
        else
        {
            int maxIdx = 1;
            int maxLvl = level[learnt[1] >> 1];
            for (int i = 2; i < learnt.Count; i++)
            {
                int l = level[learnt[i] >> 1];
                if (l > maxLvl)
                {
                    maxLvl = l;
                    maxIdx = i;
                }
            }
            (learnt[1], learnt[maxIdx]) = (learnt[maxIdx], learnt[1]);
            btLevel = maxLvl;
        }
    }

    private void BumpVar(int v)
    {
        activity[v] += varInc;
        int pos = heapPos[v];
        if (pos >= 0) SiftUp(pos);
    }

    private int PickBranchVar()
    {
        while (heap.Count > 0)
        {
            int top = PopHeap();
            if (values[top] < 0) return top;
        }
        return 0;
    }

    private void PushHeap(int v)
    {
        if (heapPos[v] >= 0) return;
        int pos = heap.Count;
        heap.Add(v);
        heapPos[v] = pos;
        SiftUp(pos);
    }

    private int PopHeap()
    {
        int top = heap[0];
        heapPos[top] = -1;
        int last = heap[^1];
        heap.RemoveAt(heap.Count - 1);
        if (heap.Count > 0)
        {
            heap[0] = last;
            heapPos[last] = 0;
            SiftDown(0);
        }
        return top;
    }

    private void SiftUp(int pos)
    {
        int v = heap[pos];
        double act = activity[v];
        while (pos > 0)
        {
            int parent = (pos - 1) >> 1;
            int pv = heap[parent];
            if (activity[pv] >= act) break;
            heap[pos] = pv;
            heapPos[pv] = pos;
            pos = parent;
        }
        heap[pos] = v;
        heapPos[v] = pos;
    }

    private void SiftDown(int pos)
    {
        int v = heap[pos];
        double act = activity[v];
        int n = heap.Count;
        while (true)
        {
            int left = (pos << 1) + 1;
            if (left >= n) break;
            int right = left + 1;
            int child = (right < n && activity[heap[right]] > activity[heap[left]]) ? right : left;
            int cv = heap[child];
            if (activity[cv] <= act) break;
            heap[pos] = cv;
            heapPos[cv] = pos;
            pos = child;
        }
        heap[pos] = v;
        heapPos[v] = pos;
    }

    private static int Luby(int i)
    {
        int size = 1, seq = 0;
        while (size < i + 1)
        {
            seq++;
            size = (2 * size) + 1;
        }
        while (size - 1 != i)
        {
            size = (size - 1) >> 1;
            seq--;
            i %= size;
        }
        return 1 << seq;
    }
}

public enum GateEquivalenceStatus
{
    Equivalent,
    Counterexample,
    BudgetExceeded,
    Cancelled,
    Unsupported
}

public sealed record GateEquivalenceOptions(
    int ConflictBudget = 50_000,
    int RandomSimBatches = 4,
    int Seed = 0x5A7_E01,
    int MaxMemoryBits = 4096);

public sealed record GateCounterexampleCycle(
    int Cycle,
    IReadOnlyDictionary<string, BigInteger> Inputs,
    IReadOnlyDictionary<string, BigInteger> ReferenceOutputs,
    IReadOnlyDictionary<string, BigInteger> CandidateOutputs);

public sealed record GateEquivalenceResult(
    GateEquivalenceStatus Status,
    string ProvenMethod,
    int MiterAndGates,
    int CnfVariables,
    int CnfClauses,
    int SatConflicts,
    IReadOnlyList<GateCounterexampleCycle> CounterexampleTrace,
    IReadOnlyList<string> Diagnostics)
{
    public static GateEquivalenceResult FailUnsupported(params string[] diagnostics) =>
        new(GateEquivalenceStatus.Unsupported, "PreconditionRejected", 0, 0, 0, 0,
            Array.Empty<GateCounterexampleCycle>(), Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Internal zero-dependency AIG + Tseitin + CDCL SAT formal equivalence checker supporting
/// combinational designs and bounded sequential pipelines (<c>PAR-005</c>, <c>VER-005</c>).
/// </summary>
public static class GateEquivalenceChecker
{
    public static GateEquivalenceResult CheckCombinational(
        RtlDesign reference,
        RtlDesign candidate,
        GateEquivalenceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        options ??= new GateEquivalenceOptions();

        if (cancellationToken.IsCancellationRequested)
            return new GateEquivalenceResult(GateEquivalenceStatus.Cancelled, "Cancelled", 0, 0, 0, 0,
                Array.Empty<GateCounterexampleCycle>(), new[] { "Equivalence check cancelled before start." });

        var lowOpts = new GateLoweringOptions(MaxMemoryBits: options.MaxMemoryBits);
        var refLow = GateNetlist.Lower(reference, lowOpts);
        if (!refLow.Success)
            return GateEquivalenceResult.FailUnsupported(refLow.Diagnostics.Select(d => $"Reference: {d}").ToArray());

        var candLow = GateNetlist.Lower(candidate, lowOpts);
        if (!candLow.Success)
            return GateEquivalenceResult.FailUnsupported(candLow.Diagnostics.Select(d => $"Candidate: {d}").ToArray());

        var refG = refLow.Netlist!;
        var candG = candLow.Netlist!;

        if (refG.Dffs.Count > 0 || candG.Dffs.Count > 0)
            return GateEquivalenceResult.FailUnsupported(
                $"CheckCombinational requires purely combinational designs (reference DFFs={refG.Dffs.Count}, candidate DFFs={candG.Dffs.Count}); use CheckSequentialBounded.");

        if (!PortsMatch(refG, candG, out var mismatch))
            return GateEquivalenceResult.FailUnsupported(mismatch!);

        var aig = new AigBuilder();
        var sharedInputs = new List<GateSignalPort>(refG.Inputs.Count);
        var refMap = new AigLit[refG.VariableCount];
        var candMap = new AigLit[candG.VariableCount];
        refMap[0] = AigLit.False;
        candMap[0] = AigLit.False;

        var candInByName = candG.Inputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var rp in refG.Inputs)
        {
            var cp = candInByName[rp.Name];
            var vars = aig.AllocInputVector(rp.VarIds.Count);
            sharedInputs.Add(new GateSignalPort(rp.Name, rp.Shape, Array.AsReadOnly(vars)));
            for (int b = 0; b < vars.Length; b++)
            {
                var lit = AigLit.FromVar(vars[b]);
                refMap[rp.VarIds[b]] = lit;
                candMap[cp.VarIds[b]] = lit;
            }
        }

        CopyAndGates(aig, refG, refMap);
        CopyAndGates(aig, candG, candMap);

        var candOutByName = candG.Outputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var diffBits = new List<AigLit>();
        foreach (var ro in refG.Outputs)
        {
            var co = candOutByName[ro.Name];
            for (int b = 0; b < ro.Bits.Count; b++)
            {
                var rLit = MapLit(ro.Bits[b], refMap);
                var cLit = MapLit(co.Bits[b], candMap);
                diffBits.Add(aig.Xor(rLit, cLit));
            }
        }

        var miterLit = aig.ReduceTree(diffBits, isOr: true);
        if (miterLit == AigLit.False)
            return new GateEquivalenceResult(GateEquivalenceStatus.Equivalent, "StructuralHash", aig.Gates.Count, 0, 0, 0,
                Array.Empty<GateCounterexampleCycle>(), Array.Empty<string>());

        if (miterLit == AigLit.True)
        {
            var emptyInputs = sharedInputs.ToDictionary(p => p.Name, _ => BigInteger.Zero, StringComparer.Ordinal);
            var trace = ReplayCounterexample(refG, candG, new[] { emptyInputs });
            return new GateEquivalenceResult(GateEquivalenceStatus.Counterexample, "ConstantMiter", aig.Gates.Count, 0, 0, 0,
                trace, new[] { "Combinational miter simplifies identically to constant 1." });
        }

        // Fast 64-way parallel random falsification before encoding CNF.
        var rng = new Random(options.Seed);
        var miterNetlist = BuildMiterNetlist("MiterComb", aig, sharedInputs, miterLit);
        for (int batch = 0; batch < options.RandomSimBatches; batch++)
        {
            var planes = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
            foreach (var sp in sharedInputs)
            {
                var pArr = new ulong[sp.VarIds.Count];
                for (int b = 0; b < pArr.Length; b++)
                {
                    ulong lo = (uint)rng.Next();
                    ulong hi = (uint)rng.Next();
                    pArr[b] = (hi << 32) | lo;
                }
                planes[sp.Name] = pArr;
            }
            ulong outPlane = GateLevelSimulator.EvaluateBatch64(miterNetlist, planes)["miter"][0];
            if (outPlane != 0UL)
            {
                int lane = BitOperations.TrailingZeroCount(outPlane);
                var cexInputs = ExtractLaneInputs(sharedInputs, planes, lane);
                var trace = ReplayCounterexample(refG, candG, new[] { cexInputs });
                return new GateEquivalenceResult(GateEquivalenceStatus.Counterexample, "SimulationFalsified",
                    aig.Gates.Count, 0, 0, 0, trace,
                    new[] { $"Falsified during 64-way parallel random batch #{batch + 1} (lane {lane})." });
            }
        }

        // Decompose Cone-of-Influence per output bit and invoke internal CDCL SAT solver.
        int totalConflicts = 0;
        int maxVars = 0;
        int totalClauses = 0;

        foreach (var diffBit in diffBits)
        {
            if (diffBit == AigLit.False) continue;
            if (diffBit == AigLit.True)
            {
                var emptyInputs = sharedInputs.ToDictionary(p => p.Name, _ => BigInteger.Zero, StringComparer.Ordinal);
                var trace = ReplayCounterexample(refG, candG, new[] { emptyInputs });
                return new GateEquivalenceResult(
                    GateEquivalenceStatus.Counterexample, "ConstantMiter", aig.Gates.Count, maxVars, totalClauses, totalConflicts,
                    trace, new[] { "Combinational output bit miter simplifies identically to constant 1." });
            }

            int remainingBudget = Math.Max(0, options.ConflictBudget - totalConflicts);
            var satRes = SolveMiterCnf(aig, diffBit, remainingBudget, cancellationToken, out var varToSat, out int cnfVars, out int cnfClauses);
            totalConflicts += satRes.Conflicts;
            maxVars = Math.Max(maxVars, cnfVars);
            totalClauses += cnfClauses;

            if (satRes.Status == SatStatus.Satisfiable)
                return BuildCombinationalCex(refG, candG, sharedInputs, varToSat, satRes.Model!, aig.Gates.Count, maxVars, totalClauses, totalConflicts);

            if (satRes.Status == SatStatus.BudgetExceeded)
                return new GateEquivalenceResult(
                    GateEquivalenceStatus.BudgetExceeded, "InternalCdclSat", aig.Gates.Count, maxVars, totalClauses, totalConflicts,
                    Array.Empty<GateCounterexampleCycle>(), new[] { $"SAT solver exceeded ConflictBudget={options.ConflictBudget}." });

            if (satRes.Status == SatStatus.Cancelled)
                return new GateEquivalenceResult(
                    GateEquivalenceStatus.Cancelled, "Cancelled", aig.Gates.Count, maxVars, totalClauses, totalConflicts,
                    Array.Empty<GateCounterexampleCycle>(), new[] { "SAT solver cancelled." });
        }

        return new GateEquivalenceResult(
            GateEquivalenceStatus.Equivalent, "InternalCdclSat", aig.Gates.Count, maxVars, totalClauses, totalConflicts,
            Array.Empty<GateCounterexampleCycle>(), Array.Empty<string>());
    }

    /// <summary>
    /// Bounded sequential equivalence check unrolling <paramref name="reference"/> and
    /// <paramref name="candidate"/> across <paramref name="cycles"/> active clock ticks starting
    /// from reset initialization, supporting pipeline latency alignment via <paramref name="referenceOutputLag"/>.
    /// </summary>
    public static GateEquivalenceResult CheckSequentialBounded(
        RtlDesign reference,
        RtlDesign candidate,
        int cycles,
        int referenceOutputLag = 0,
        GateEquivalenceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        if (cycles < 1) throw new ArgumentOutOfRangeException(nameof(cycles));
        if (referenceOutputLag < 0 || referenceOutputLag >= cycles)
            throw new ArgumentOutOfRangeException(nameof(referenceOutputLag));
        options ??= new GateEquivalenceOptions();

        if (cancellationToken.IsCancellationRequested)
            return new GateEquivalenceResult(GateEquivalenceStatus.Cancelled, "Cancelled", 0, 0, 0, 0,
                Array.Empty<GateCounterexampleCycle>(), new[] { "Bounded check cancelled before start." });

        var lowOpts = new GateLoweringOptions(MaxMemoryBits: options.MaxMemoryBits);
        var refLow = GateNetlist.Lower(reference, lowOpts);
        if (!refLow.Success)
            return GateEquivalenceResult.FailUnsupported(refLow.Diagnostics.Select(d => $"Reference: {d}").ToArray());

        var candLow = GateNetlist.Lower(candidate, lowOpts);
        if (!candLow.Success)
            return GateEquivalenceResult.FailUnsupported(candLow.Diagnostics.Select(d => $"Candidate: {d}").ToArray());

        var refG = refLow.Netlist!;
        var candG = candLow.Netlist!;

        if (refG.Domains.Count > 1 || candG.Domains.Count > 1)
            return GateEquivalenceResult.FailUnsupported("CheckSequentialBounded supports at most 1 clock domain per design.");

        if (!PortsMatch(refG, candG, out var mismatch))
            return GateEquivalenceResult.FailUnsupported(mismatch!);

        var aig = new AigBuilder();
        var perCycleInputs = new List<List<GateSignalPort>>(cycles);
        var refOutHistory = new List<IReadOnlyDictionary<string, AigLit[]>>(cycles);

        var refState = InitializeDffLits(refG);
        var candState = InitializeDffLits(candG);

        var candInByName = candG.Inputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var diffBits = new List<AigLit>();

        for (int t = 0; t < cycles; t++)
        {
            var cycleInputs = new List<GateSignalPort>(refG.Inputs.Count);
            var refMap = new AigLit[refG.VariableCount];
            var candMap = new AigLit[candG.VariableCount];
            refMap[0] = AigLit.False;
            candMap[0] = AigLit.False;

            foreach (var d in refG.Domains)
                if (d.ResetInputVarId is int rv) refMap[rv] = AigLit.False;
            foreach (var d in candG.Domains)
                if (d.ResetInputVarId is int cv) candMap[cv] = AigLit.False;

            foreach (var (sVar, lit) in refState) refMap[sVar] = lit;
            foreach (var (sVar, lit) in candState) candMap[sVar] = lit;

            foreach (var rp in refG.Inputs)
            {
                var cp = candInByName[rp.Name];
                var vars = aig.AllocInputVector(rp.VarIds.Count);
                cycleInputs.Add(new GateSignalPort(rp.Name, rp.Shape, Array.AsReadOnly(vars)));
                for (int b = 0; b < vars.Length; b++)
                {
                    var lit = AigLit.FromVar(vars[b]);
                    refMap[rp.VarIds[b]] = lit;
                    candMap[cp.VarIds[b]] = lit;
                }
            }
            perCycleInputs.Add(cycleInputs);

            CopyAndGates(aig, refG, refMap);
            CopyAndGates(aig, candG, candMap);

            var rOuts = new Dictionary<string, AigLit[]>(StringComparer.Ordinal);
            foreach (var ro in refG.Outputs)
                rOuts[ro.Name] = ro.Bits.Select(bit => MapLit(bit, refMap)).ToArray();
            refOutHistory.Add(rOuts);

            if (t >= referenceOutputLag)
            {
                var alignedRef = refOutHistory[t - referenceOutputLag];
                foreach (var co in candG.Outputs)
                {
                    var rVec = alignedRef[co.Name];
                    for (int b = 0; b < co.Bits.Count; b++)
                    {
                        var cBit = MapLit(co.Bits[b], candMap);
                        diffBits.Add(aig.Xor(rVec[b], cBit));
                    }
                }
            }

            foreach (var dff in refG.Dffs)
                refState[dff.StateVarId] = MapLit(dff.NextLit, refMap);
            foreach (var dff in candG.Dffs)
                candState[dff.StateVarId] = MapLit(dff.NextLit, candMap);
        }

        var miterLit = aig.ReduceTree(diffBits, isOr: true);
        if (miterLit == AigLit.False)
            return new GateEquivalenceResult(GateEquivalenceStatus.Equivalent, "StructuralHash", aig.Gates.Count, 0, 0, 0,
                Array.Empty<GateCounterexampleCycle>(), Array.Empty<string>());

        if (miterLit == AigLit.True)
        {
            var zeroTraceInputs = perCycleInputs
                .Select(cycIn => cycIn.ToDictionary(
                    p => p.Name, _ => BigInteger.Zero, StringComparer.Ordinal))
                .ToArray();
            var trace = ReplayCounterexample(refG, candG, zeroTraceInputs, referenceOutputLag);
            return new GateEquivalenceResult(
                GateEquivalenceStatus.Counterexample, "ConstantMiter", aig.Gates.Count, 0, 0, 0,
                trace, new[] { $"Bounded sequential miter simplifies identically to constant 1 within {cycles} cycle(s)." });
        }

        var allFlatInputs = perCycleInputs.SelectMany(x => x).ToList();
        var satRes = SolveMiterCnf(aig, miterLit, options.ConflictBudget, cancellationToken, out var varToSat, out int cnfVars, out int cnfClauses);
        return satRes.Status switch
        {
            SatStatus.Unsatisfiable => new GateEquivalenceResult(
                GateEquivalenceStatus.Equivalent, "InternalCdclSat", aig.Gates.Count, cnfVars, cnfClauses, satRes.Conflicts,
                Array.Empty<GateCounterexampleCycle>(), Array.Empty<string>()),
            SatStatus.Satisfiable => BuildSequentialCex(refG, candG, perCycleInputs, referenceOutputLag, varToSat, satRes.Model!, aig.Gates.Count, cnfVars, cnfClauses, satRes.Conflicts),
            SatStatus.BudgetExceeded => new GateEquivalenceResult(
                GateEquivalenceStatus.BudgetExceeded, "InternalCdclSat", aig.Gates.Count, cnfVars, cnfClauses, satRes.Conflicts,
                Array.Empty<GateCounterexampleCycle>(), new[] { $"Bounded SAT solver exceeded ConflictBudget={options.ConflictBudget} at depth={cycles}." }),
            _ => new GateEquivalenceResult(
                GateEquivalenceStatus.Cancelled, "Cancelled", aig.Gates.Count, cnfVars, cnfClauses, satRes.Conflicts,
                Array.Empty<GateCounterexampleCycle>(), new[] { "Bounded SAT check cancelled." })
        };
    }

    private static Dictionary<int, AigLit> InitializeDffLits(GateNetlist g)
    {
        var map = new Dictionary<int, AigLit>(g.Dffs.Count);
        foreach (var dff in g.Dffs)
            map[dff.StateVarId] = dff.InitBit ? AigLit.True : AigLit.False;
        return map;
    }

    private static bool PortsMatch(GateNetlist r, GateNetlist c, out string? diagnostic)
    {
        if (r.Inputs.Count != c.Inputs.Count)
        {
            diagnostic = $"Input port count mismatch: reference has {r.Inputs.Count}, candidate has {c.Inputs.Count}.";
            return false;
        }
        var cIn = c.Inputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var rp in r.Inputs)
        {
            if (!cIn.TryGetValue(rp.Name, out var cp))
            {
                diagnostic = $"Candidate lacks input port '{rp.Name}'.";
                return false;
            }
            if (rp.Shape.Width != cp.Shape.Width)
            {
                diagnostic = $"Input port '{rp.Name}' width mismatch ({rp.Shape.Width} vs {cp.Shape.Width}).";
                return false;
            }
        }

        if (r.Outputs.Count != c.Outputs.Count)
        {
            diagnostic = $"Output port count mismatch: reference has {r.Outputs.Count}, candidate has {c.Outputs.Count}.";
            return false;
        }
        var cOut = c.Outputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var ro in r.Outputs)
        {
            if (!cOut.TryGetValue(ro.Name, out var co))
            {
                diagnostic = $"Candidate lacks output port '{ro.Name}'.";
                return false;
            }
            if (ro.Shape.Width != co.Shape.Width)
            {
                diagnostic = $"Output port '{ro.Name}' width mismatch ({ro.Shape.Width} vs {co.Shape.Width}).";
                return false;
            }
        }

        diagnostic = null;
        return true;
    }

    private static void CopyAndGates(AigBuilder target, GateNetlist src, AigLit[] map)
    {
        foreach (var node in src.AndGates)
        {
            var l = MapLit(node.Left, map);
            var r = MapLit(node.Right, map);
            map[node.VarId] = target.And(l, r);
        }
    }

    private static AigLit MapLit(AigLit src, AigLit[] map)
    {
        AigLit mapped = src.Var == 0 ? AigLit.False : map[src.Var];
        return src.IsInverted ? ~mapped : mapped;
    }

    private static SatResult SolveMiterCnf(
        AigBuilder aig,
        AigLit miterLit,
        int conflictBudget,
        CancellationToken cancellationToken,
        out Dictionary<int, int> varToSat,
        out int cnfVars,
        out int cnfClauses)
    {
        if (miterLit == AigLit.False)
        {
            varToSat = new Dictionary<int, int>();
            cnfVars = 0;
            cnfClauses = 0;
            return new SatResult(SatStatus.Unsatisfiable, null, 0, 0, 0);
        }

        if (miterLit == AigLit.True)
        {
            varToSat = new Dictionary<int, int>();
            cnfVars = 0;
            cnfClauses = 0;
            return new SatResult(SatStatus.Satisfiable, new bool[1], 0, 0, 0);
        }

        // Backward BFS from miterLit.Var for Cone-of-Influence pruning.
        var gateByVar = new Dictionary<int, AigNode>(aig.Gates.Count);
        foreach (var g in aig.Gates) gateByVar[g.VarId] = g;

        var coiVars = new HashSet<int>();
        var queue = new Queue<int>();
        if (miterLit.Var != 0 && coiVars.Add(miterLit.Var))
            queue.Enqueue(miterLit.Var);

        while (queue.Count > 0)
        {
            int v = queue.Dequeue();
            if (gateByVar.TryGetValue(v, out var g))
            {
                if (g.Left.Var != 0 && coiVars.Add(g.Left.Var)) queue.Enqueue(g.Left.Var);
                if (g.Right.Var != 0 && coiVars.Add(g.Right.Var)) queue.Enqueue(g.Right.Var);
            }
        }

        var solver = new CdclSatSolver();
        var map = new Dictionary<int, int>(coiVars.Count);
        foreach (int v in coiVars.OrderBy(x => x))
            map[v] = solver.AllocVar();
        varToSat = map;

        int ToSatLit(AigLit lit)
        {
            return CdclSatSolver.MakeLit(map[lit.Var], lit.IsInverted);
        }

        foreach (int v in coiVars.OrderBy(x => x))
        {
            if (!gateByVar.TryGetValue(v, out var g)) continue;
            // Tseitin encoding for c <=> (a & b): (~a | ~b | c) & (a | ~c) & (b | ~c)
            int cLit = CdclSatSolver.MakeLit(varToSat[g.VarId]);
            bool aConstTrue = g.Left == AigLit.True;
            bool bConstTrue = g.Right == AigLit.True;
            if (aConstTrue && !bConstTrue)
            {
                int bLit = ToSatLit(g.Right);
                solver.AddClause(CdclSatSolver.Neg(bLit), cLit);
                solver.AddClause(bLit, CdclSatSolver.Neg(cLit));
            }
            else if (bConstTrue && !aConstTrue)
            {
                int aLit = ToSatLit(g.Left);
                solver.AddClause(CdclSatSolver.Neg(aLit), cLit);
                solver.AddClause(aLit, CdclSatSolver.Neg(cLit));
            }
            else if (aConstTrue && bConstTrue)
            {
                solver.AddClause(cLit);
            }
            else if (g.Left == AigLit.False || g.Right == AigLit.False)
            {
                solver.AddClause(CdclSatSolver.Neg(cLit));
            }
            else
            {
                int aLit = ToSatLit(g.Left);
                int bLit = ToSatLit(g.Right);
                solver.AddClause(CdclSatSolver.Neg(aLit), CdclSatSolver.Neg(bLit), cLit);
                solver.AddClause(aLit, CdclSatSolver.Neg(cLit));
                solver.AddClause(bLit, CdclSatSolver.Neg(cLit));
            }
        }

        // Assert miter output must equal 1 (disagreement).
        solver.AddClause(ToSatLit(miterLit));

        cnfVars = solver.NumVars;
        cnfClauses = solver.ClauseCount;
        return solver.Solve(conflictBudget, cancellationToken);
    }

    private static GateEquivalenceResult BuildCombinationalCex(
        GateNetlist refG,
        GateNetlist candG,
        List<GateSignalPort> sharedInputs,
        Dictionary<int, int> varToSat,
        bool[] model,
        int miterAnds,
        int cnfVars,
        int cnfClauses,
        int satConflicts)
    {
        var inputs = ExtractModelInputs(sharedInputs, varToSat, model);
        var trace = ReplayCounterexample(refG, candG, new[] { inputs });
        return new GateEquivalenceResult(
            GateEquivalenceStatus.Counterexample,
            "InternalCdclSat",
            miterAnds,
            cnfVars,
            cnfClauses,
            satConflicts,
            trace,
            new[] { "SAT solver discovered a counterexample differentiating reference and candidate." });
    }

    private static GateEquivalenceResult BuildSequentialCex(
        GateNetlist refG,
        GateNetlist candG,
        List<List<GateSignalPort>> perCycleInputs,
        int refLag,
        Dictionary<int, int> varToSat,
        bool[] model,
        int miterAnds,
        int cnfVars,
        int cnfClauses,
        int satConflicts)
    {
        var seqInputs = perCycleInputs.Select(ports => ExtractModelInputs(ports, varToSat, model)).ToArray();
        var trace = ReplayCounterexample(refG, candG, seqInputs, refLag);
        return new GateEquivalenceResult(
            GateEquivalenceStatus.Counterexample,
            "InternalCdclSat",
            miterAnds,
            cnfVars,
            cnfClauses,
            satConflicts,
            trace,
            new[] { $"Bounded sequential check found counterexample within {seqInputs.Length} cycle(s) (lag={refLag})." });
    }

    private static Dictionary<string, BigInteger> ExtractModelInputs(
        IEnumerable<GateSignalPort> ports,
        Dictionary<int, int> varToSat,
        bool[] model)
    {
        var dict = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
        foreach (var p in ports)
        {
            BigInteger val = BigInteger.Zero;
            for (int b = 0; b < p.VarIds.Count; b++)
            {
                int aigVar = p.VarIds[b];
                if (varToSat.TryGetValue(aigVar, out int satVar) && model[satVar])
                    val |= BigInteger.One << b;
            }
            dict[p.Name] = val;
        }
        return dict;
    }

    private static Dictionary<string, BigInteger> ExtractLaneInputs(
        IEnumerable<GateSignalPort> ports,
        IReadOnlyDictionary<string, ulong[]> planes,
        int lane)
    {
        var dict = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
        ulong bitMask = 1UL << lane;
        foreach (var p in ports)
        {
            var arr = planes[p.Name];
            BigInteger val = BigInteger.Zero;
            for (int b = 0; b < arr.Length; b++)
            {
                if ((arr[b] & bitMask) != 0)
                    val |= BigInteger.One << b;
            }
            dict[p.Name] = val;
        }
        return dict;
    }

    private static IReadOnlyList<GateCounterexampleCycle> ReplayCounterexample(
        GateNetlist refG,
        GateNetlist candG,
        IReadOnlyList<Dictionary<string, BigInteger>> inputsPerCycle,
        int refLag = 0)
    {
        var rSim = new GateLevelSimulator(refG, checkAssertions: false);
        var cSim = new GateLevelSimulator(candG, checkAssertions: false);
        var trace = new List<GateCounterexampleCycle>(inputsPerCycle.Count);

        for (int t = 0; t < inputsPerCycle.Count; t++)
        {
            var cycleIn = inputsPerCycle[t];
            foreach (var (name, val) in cycleIn)
            {
                rSim.SetInput(name, val);
                cSim.SetInput(name, val);
            }

            var rOuts = refG.Outputs.ToDictionary(o => o.Name, o => rSim.GetOutput(o.Name), StringComparer.Ordinal);
            var cOuts = candG.Outputs.ToDictionary(o => o.Name, o => cSim.GetOutput(o.Name), StringComparer.Ordinal);
            trace.Add(new GateCounterexampleCycle(t, cycleIn, rOuts, cOuts));

            bool stop = false;
            if (t >= refLag)
            {
                var alignedRef = trace[t - refLag].ReferenceOutputs;
                if (cOuts.Any(kv => alignedRef[kv.Key] != kv.Value))
                    stop = true;
            }
            if (stop) break;

            rSim.StepAllDomains();
            cSim.StepAllDomains();
        }

        return Array.AsReadOnly(trace.ToArray());
    }

    private static GateNetlist BuildMiterNetlist(
        string name,
        AigBuilder aig,
        IReadOnlyList<GateSignalPort> inputs,
        AigLit miterLit)
    {
        var outputs = new[] { new GateOutputPort("miter", Shape.Bit, new[] { miterLit }) };
        return GateNetlist.FromCombinationalAig(name, aig, inputs, outputs);
    }
}
