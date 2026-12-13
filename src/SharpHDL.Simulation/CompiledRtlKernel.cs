using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>
/// Multi-domain .NET Expression-tree DAG JIT compiler for <see cref="RtlDesign"/>.
/// Compiles the combinational network and every clock domain's next-state register cones
/// into unboxed 64-bit <c>ulong</c> delegates with shared DAG locals and zero per-edge allocations.
/// Uses branchless inline helper calls and delegate chunking to compile arbitrarily complex datapaths
/// (e.g. IEEE-754 FPU pipelines) without basic-block blowup.
/// Supports designs whose signals and intermediate expressions fit within 64 bits; wider designs
/// fall back cleanly to the arbitrary-precision <see cref="BigInteger"/> evaluator.
/// </summary>
internal sealed class CompiledRtlKernel
{
    private const int ChunkLocalThreshold = 256;

    public sealed class DomainPlan
    {
        public required RtlSignal[] Registers { get; init; }
        public required int[] RegisterSlots { get; init; }
        public required ulong[] ResetBits { get; init; }
        public required bool[] ResetLess { get; init; }
        public required Action<ulong[], ulong[]> EvaluateNextState { get; init; }
    }

    public Dictionary<RtlSignal, int> SignalSlots { get; }
    public Dictionary<LoweredMemory, int> MemorySlots { get; }
    public Action<ulong[], ulong[][]> SettleComb { get; }
    public Dictionary<string, DomainPlan> Domains { get; }

    private static readonly MethodInfo PopCountOddMethod =
        typeof(CompiledRtlKernel).GetMethod(nameof(PopCountOddU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo SelectU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(SelectU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ShlU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(ShlU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ShrU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(ShrU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ShrSignedU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(ShrSignedU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo AnyU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(AnyU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo AllU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(AllU64), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo BoolToU64Method =
        typeof(CompiledRtlKernel).GetMethod(nameof(BoolToU64Helper), BindingFlags.Static | BindingFlags.NonPublic)!;

    private CompiledRtlKernel(
        Dictionary<RtlSignal, int> signalSlots,
        Dictionary<LoweredMemory, int> memorySlots,
        Action<ulong[], ulong[][]> settleComb,
        Dictionary<string, DomainPlan> domains)
    {
        SignalSlots = signalSlots;
        MemorySlots = memorySlots;
        SettleComb = settleComb;
        Domains = domains;
    }

    public static CompiledRtlKernel? TryCompile(
        RtlDesign design,
        IReadOnlyList<object> topoCombSteps)
    {
        // Preflight: confirm every signal, memory word, and expression intermediate fits in <= 64 bits.
        // Memoize visited Value DAG nodes so shared Mux/expression trees are scanned in O(V) time.
        var visited = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        foreach (var sig in design.AllSignals)
            if (sig.Width > 64) return null;
        foreach (var mem in design.AllMemories)
            if (mem.ElementShape.Width > 64) return null;
        foreach (var expr in design.AllCombDrivers.Values)
            if (!Fits64(expr, visited)) return null;
        foreach (var dict in design.AllSyncDrivers.Values)
            foreach (var expr in dict.Values)
                if (!Fits64(expr, visited)) return null;

        var signalSlots = new Dictionary<RtlSignal, int>(design.AllSignals.Count);
        int slot = 0;
        foreach (var sig in design.AllSignals)
            signalSlots[sig] = slot++;
        foreach (var dom in design.Domains.Values)
        {
            if (!signalSlots.ContainsKey(dom.Clk)) signalSlots[dom.Clk] = slot++;
            if (dom.Rst is not null && !signalSlots.ContainsKey(dom.Rst)) signalSlots[dom.Rst] = slot++;
        }

        var memSlots = new Dictionary<LoweredMemory, int>(design.AllMemories.Count);
        for (int i = 0; i < design.AllMemories.Count; i++)
            memSlots[design.AllMemories[i]] = i;

        var settleComb = CompileComb(design, topoCombSteps, signalSlots, memSlots);

        var domainPlans = new Dictionary<string, DomainPlan>(StringComparer.Ordinal);
        foreach (var (domName, drivers) in design.AllSyncDrivers)
        {
            var regs = drivers.Keys.ToArray();
            var regSlots = regs.Select(r => signalSlots[r]).ToArray();
            var resetBits = regs.Select(r => (ulong)r.InitBits).ToArray();
            var resetLess = regs.Select(r => r.ResetLess).ToArray();
            var evalNext = CompileDomainNext(regs, drivers, signalSlots);
            domainPlans[domName] = new DomainPlan
            {
                Registers = regs,
                RegisterSlots = regSlots,
                ResetBits = resetBits,
                ResetLess = resetLess,
                EvaluateNextState = evalNext
            };
        }

        return new CompiledRtlKernel(signalSlots, memSlots, settleComb, domainPlans);
    }

    private static bool Fits64(Value v, HashSet<Value> visited)
    {
        if (v.Width > 64) return false;
        if (!visited.Add(v)) return true;
        return v switch
        {
            Const or RtlSignal => true,
            SliceValue sl => Fits64(sl.Source, visited),
            CastValue c => Fits64(c.Source, visited),
            ResizeValue r => Fits64(r.Source, visited),
            ConcatValue cat => cat.Parts.All(p => Fits64(p, visited)),
            ReplicateValue rep => Fits64(rep.Source, visited),
            UnaryValue u => Fits64(u.Operand, visited),
            BinaryValue b => Fits64(b.Left, visited) && Fits64(b.Right, visited),
            MuxValue m => Fits64(m.Condition, visited) && Fits64(m.WhenTrue, visited) && Fits64(m.WhenFalse, visited),
            _ => false
        };
    }

    private static Action<ulong[], ulong[][]> CompileComb(
        RtlDesign design,
        IReadOnlyList<object> topoCombSteps,
        Dictionary<RtlSignal, int> signalSlots,
        Dictionary<LoweredMemory, int> memSlots)
    {
        var stateParam = Expression.Parameter(typeof(ulong[]), "state");
        var memsParam = Expression.Parameter(typeof(ulong[][]), "mems");
        var locals = new List<ParameterExpression>();
        var stmts = new List<Expression>();
        var cache = new Dictionary<Value, ParameterExpression>();
        var chunks = new List<Action<ulong[], ulong[][]>>();

        void FlushChunk()
        {
            if (stmts.Count == 0) return;
            var body = Expression.Block(locals, stmts);
            chunks.Add(Expression.Lambda<Action<ulong[], ulong[][]>>(body, stateParam, memsParam).Compile());
            locals.Clear();
            stmts.Clear();
            cache.Clear();
        }

        foreach (var step in topoCombSteps)
        {
            if (step is RtlSignal sig)
            {
                // Clear DAG cache when a signal that earlier expressions might depend on is updated.
                cache.Clear();
                var rhs = EmitMasked(design.AllCombDrivers[sig], sig.Shape, stateParam, signalSlots, locals, stmts, cache);
                stmts.Add(Expression.Assign(
                    Expression.ArrayAccess(stateParam, Expression.Constant(signalSlots[sig])),
                    rhs));
            }
            else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
            {
                cache.Clear();
                var (mem, rp) = memRead;
                var memArr = Expression.ArrayIndex(memsParam, Expression.Constant(memSlots[mem]));
                var addrU64 = Expression.ArrayIndex(stateParam, Expression.Constant(signalSlots[rp.Addr]));
                var addrInt = Expression.Convert(addrU64, typeof(int));
                var inBounds = Expression.LessThan(addrU64, Expression.Constant((ulong)mem.Depth));
                var readExpr = Expression.Condition(
                    inBounds,
                    Expression.ArrayIndex(memArr, addrInt),
                    Expression.Constant(0UL));
                stmts.Add(Expression.Assign(
                    Expression.ArrayAccess(stateParam, Expression.Constant(signalSlots[rp.Data])),
                    readExpr));
            }

            if (locals.Count >= ChunkLocalThreshold)
                FlushChunk();
        }

        FlushChunk();
        if (chunks.Count == 0) return static (_, _) => { };
        if (chunks.Count == 1) return chunks[0];
        var arr = chunks.ToArray();
        return (state, mems) =>
        {
            for (int i = 0; i < arr.Length; i++)
                arr[i](state, mems);
        };
    }

    private static Action<ulong[], ulong[]> CompileDomainNext(
        RtlSignal[] regs,
        IReadOnlyDictionary<RtlSignal, Value> drivers,
        Dictionary<RtlSignal, int> signalSlots)
    {
        var stateParam = Expression.Parameter(typeof(ulong[]), "state");
        var pendingParam = Expression.Parameter(typeof(ulong[]), "pending");
        var locals = new List<ParameterExpression>();
        var stmts = new List<Expression>();
        // Shared DAG cache across ALL register cones within the current compiled chunk.
        var cache = new Dictionary<Value, ParameterExpression>();
        var chunks = new List<Action<ulong[], ulong[]>>();

        void FlushChunk()
        {
            if (stmts.Count == 0) return;
            var body = Expression.Block(locals, stmts);
            chunks.Add(Expression.Lambda<Action<ulong[], ulong[]>>(body, stateParam, pendingParam).Compile());
            locals.Clear();
            stmts.Clear();
            cache.Clear();
        }

        for (int i = 0; i < regs.Length; i++)
        {
            var reg = regs[i];
            var rhs = EmitMasked(drivers[reg], reg.Shape, stateParam, signalSlots, locals, stmts, cache);
            stmts.Add(Expression.Assign(
                Expression.ArrayAccess(pendingParam, Expression.Constant(i)),
                rhs));

            if (locals.Count >= ChunkLocalThreshold)
                FlushChunk();
        }

        FlushChunk();
        if (chunks.Count == 0) return static (_, _) => { };
        if (chunks.Count == 1) return chunks[0];
        var arr = chunks.ToArray();
        return (state, pending) =>
        {
            for (int i = 0; i < arr.Length; i++)
                arr[i](state, pending);
        };
    }

    private static Expression EmitMasked(
        Value value,
        Shape targetShape,
        ParameterExpression stateParam,
        Dictionary<RtlSignal, int> signalSlots,
        List<ParameterExpression> locals,
        List<Expression> stmts,
        Dictionary<Value, ParameterExpression> cache)
    {
        var raw = EmitValue(value, stateParam, signalSlots, locals, stmts, cache);
        return MaskExpr(raw, targetShape.Width);
    }

    private static Expression EmitValue(
        Value value,
        ParameterExpression stateParam,
        Dictionary<RtlSignal, int> signalSlots,
        List<ParameterExpression> locals,
        List<Expression> stmts,
        Dictionary<Value, ParameterExpression> cache)
    {
        if (value is Const c)
            return Expression.Constant((ulong)c.RawBits);
        if (value is RtlSignal s)
            return Expression.ArrayIndex(stateParam, Expression.Constant(signalSlots[s]));
        if (cache.TryGetValue(value, out var existing))
            return existing;

        Expression E(Value v) => EmitValue(v, stateParam, signalSlots, locals, stmts, cache);

        Expression raw;
        switch (value)
        {
            case CastValue cast:
                raw = MaskExpr(E(cast.Source), cast.Width);
                break;

            case ResizeValue resize:
            {
                var src = E(resize.Source);
                if (resize.Source.Signed && resize.Width > resize.Source.Width)
                {
                    var signed64 = SignExtendToI64(src, resize.Source.Width);
                    raw = MaskExpr(Expression.Convert(signed64, typeof(ulong)), resize.Width);
                }
                else
                {
                    raw = MaskExpr(src, resize.Width);
                }
                break;
            }

            case SliceValue sl:
            {
                var src = E(sl.Source);
                var shifted = sl.Start == 0 ? src : Expression.RightShift(src, Expression.Constant(sl.Start));
                raw = MaskExpr(shifted, sl.Width);
                break;
            }

            case ConcatValue cat:
            {
                Expression acc = Expression.Constant(0UL);
                int offset = 0;
                foreach (var part in cat.Parts)
                {
                    var bits = MaskExpr(E(part), part.Width);
                    var shifted = offset == 0 ? bits : Expression.LeftShift(bits, Expression.Constant(offset));
                    acc = offset == 0 ? shifted : Expression.Or(acc, shifted);
                    offset += part.Width;
                }
                raw = acc;
                break;
            }

            case ReplicateValue rep:
            {
                var bits = MaskExpr(E(rep.Source), rep.Source.Width);
                var vLocal = Expression.Variable(typeof(ulong));
                locals.Add(vLocal);
                stmts.Add(Expression.Assign(vLocal, bits));
                Expression acc = vLocal;
                int w = rep.Source.Width;
                for (int i = 1; i < rep.Count; i++)
                    acc = Expression.Or(acc, Expression.LeftShift(vLocal, Expression.Constant(i * w)));
                raw = acc;
                break;
            }

            case UnaryValue u:
            {
                var op = MaskExpr(E(u.Operand), u.Operand.Width);
                raw = u.Op switch
                {
                    UnaryOp.Not => MaskExpr(Expression.Not(op), u.Width),
                    UnaryOp.Negate => MaskExpr(
                        Expression.Convert(Expression.Negate(SignExtendToI64(op, u.Operand.Width)), typeof(ulong)),
                        u.Width),
                    UnaryOp.Bool or UnaryOp.Any => Expression.Call(AnyU64Method, op),
                    UnaryOp.All => Expression.Call(AllU64Method, op, Expression.Constant(MaskOf(u.Operand.Width))),
                    UnaryOp.XorReduce => Expression.Call(PopCountOddMethod, op),
                    _ => throw new NotSupportedException($"Unsupported unary op {u.Op}")
                };
                break;
            }

            case BinaryValue b:
            {
                var lRaw = MaskExpr(E(b.Left), b.Left.Width);
                var rRaw = MaskExpr(E(b.Right), b.Right.Width);
                bool signedCmp = b.Left.Signed || b.Right.Signed;
                raw = b.Op switch
                {
                    BinaryOp.Add => MaskExpr(Expression.Add(lRaw, rRaw), b.Width),
                    BinaryOp.Sub => MaskExpr(Expression.Subtract(lRaw, rRaw), b.Width),
                    BinaryOp.Mul => MaskExpr(
                        signedCmp
                            ? Expression.Convert(
                                Expression.Multiply(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width)),
                                typeof(ulong))
                            : Expression.Multiply(lRaw, rRaw),
                        b.Width),
                    BinaryOp.And => MaskExpr(Expression.And(lRaw, rRaw), b.Width),
                    BinaryOp.Or => MaskExpr(Expression.Or(lRaw, rRaw), b.Width),
                    BinaryOp.Xor => MaskExpr(Expression.ExclusiveOr(lRaw, rRaw), b.Width),
                    BinaryOp.Shl => EmitShiftLeft(lRaw, rRaw, b.Width),
                    BinaryOp.Shr => EmitShiftRight(lRaw, rRaw, b.Left.Width, b.Left.Signed, b.Width),
                    BinaryOp.Eq => BoolToU64(signedCmp
                        ? Expression.Equal(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.Equal(lRaw, rRaw)),
                    BinaryOp.Ne => BoolToU64(signedCmp
                        ? Expression.NotEqual(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.NotEqual(lRaw, rRaw)),
                    BinaryOp.Lt => BoolToU64(signedCmp
                        ? Expression.LessThan(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.LessThan(lRaw, rRaw)),
                    BinaryOp.Le => BoolToU64(signedCmp
                        ? Expression.LessThanOrEqual(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.LessThanOrEqual(lRaw, rRaw)),
                    BinaryOp.Gt => BoolToU64(signedCmp
                        ? Expression.GreaterThan(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.GreaterThan(lRaw, rRaw)),
                    BinaryOp.Ge => BoolToU64(signedCmp
                        ? Expression.GreaterThanOrEqual(SignExtendToI64(lRaw, b.Left.Width), SignExtendToI64(rRaw, b.Right.Width))
                        : Expression.GreaterThanOrEqual(lRaw, rRaw)),
                    _ => throw new NotSupportedException($"Unsupported binary op {b.Op}")
                };
                break;
            }

            case MuxValue m:
            {
                var cond = E(m.Condition);
                var wt = E(m.WhenTrue);
                var wf = E(m.WhenFalse);
                raw = MaskExpr(Expression.Call(SelectU64Method, cond, wt, wf), m.Width);
                break;
            }

            default:
                throw new NotSupportedException($"Unsupported RTL value {value.GetType().Name}");
        }

        var local = Expression.Variable(typeof(ulong));
        locals.Add(local);
        stmts.Add(Expression.Assign(local, raw));
        cache[value] = local;
        return local;
    }

    private static Expression EmitShiftLeft(Expression lhs, Expression rhs, int resultWidth) =>
        Expression.Call(ShlU64Method, lhs, rhs, Expression.Constant(MaskOf(resultWidth)));

    private static Expression EmitShiftRight(Expression lhs, Expression rhs, int srcWidth, bool signed, int resultWidth) =>
        signed
            ? Expression.Call(ShrSignedU64Method, lhs, rhs, Expression.Constant(srcWidth), Expression.Constant(MaskOf(resultWidth)))
            : Expression.Call(ShrU64Method, lhs, rhs, Expression.Constant(srcWidth), Expression.Constant(MaskOf(resultWidth)));

    private static Expression SignExtendToI64(Expression u64Bits, int width)
    {
        var asI64 = Expression.Convert(u64Bits, typeof(long));
        if (width >= 64) return asI64;
        int shift = 64 - width;
        return Expression.RightShift(Expression.LeftShift(asI64, Expression.Constant(shift)), Expression.Constant(shift));
    }

    private static Expression BoolToU64(Expression boolExpr) =>
        Expression.Call(BoolToU64Method, boolExpr);

    private static Expression MaskExpr(Expression expr, int width) =>
        width >= 64 ? expr : Expression.And(expr, Expression.Constant(MaskOf(width)));

    private static ulong MaskOf(int width) => width >= 64 ? ulong.MaxValue : (1UL << width) - 1UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PopCountOddU64(ulong v) => (ulong)(BitOperations.PopCount(v) & 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SelectU64(ulong cond, ulong whenTrue, ulong whenFalse) => cond != 0UL ? whenTrue : whenFalse;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShlU64(ulong lhs, ulong rhs, ulong mask) => rhs < 64UL ? ((lhs << (int)rhs) & mask) : 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShrU64(ulong lhs, ulong rhs, int srcWidth, ulong mask) => rhs < (ulong)srcWidth ? ((lhs >> (int)rhs) & mask) : 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShrSignedU64(ulong lhs, ulong rhs, int srcWidth, ulong mask)
    {
        long s64 = (long)lhs;
        if (srcWidth < 64)
        {
            int shift = 64 - srcWidth;
            s64 = (s64 << shift) >> shift;
        }
        int sh = rhs < (ulong)srcWidth ? (int)rhs : srcWidth - 1;
        return ((ulong)(s64 >> sh)) & mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong AnyU64(ulong v) => v != 0UL ? 1UL : 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong AllU64(ulong v, ulong mask) => v == mask ? 1UL : 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BoolToU64Helper(bool b) => b ? 1UL : 0UL;
}
