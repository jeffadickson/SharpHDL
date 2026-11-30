using System.Numerics;
using System.Text;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>
/// Dual-rail 4-state (<c>0/1/X</c>) bit-vector up to 64 bits matching IEEE 1800 and VeloFormal <c>xcheck</c>.
/// Bit <c>i</c> is unknown (<c>X</c>) iff <c>((UnknownMask &gt;&gt; i) &amp; 1) == 1</c>.
/// Canonical invariant: bits marked unknown have their corresponding <see cref="Value"/> bit cleared to 0.
/// </summary>
public readonly record struct FourStateWord
{
    public ulong Value { get; }
    public ulong UnknownMask { get; }

    public bool HasUnknown => UnknownMask != 0;

    public FourStateWord(ulong value, ulong unknownMask, int width = 64)
    {
        ulong mask = MaskOf(width);
        ulong x = unknownMask & mask;
        Value = (value & mask) & ~x;
        UnknownMask = x;
    }

    public static FourStateWord Known(ulong value, int width) => new(value, 0UL, width);
    public static FourStateWord AllUnknown(int width) => new(0UL, MaskOf(width), width);

    public string FormatBinary(int width)
    {
        var chars = new char[width];
        for (int i = 0; i < width; i++)
        {
            bool isX = ((UnknownMask >> i) & 1UL) != 0;
            bool is1 = ((Value >> i) & 1UL) != 0;
            chars[width - 1 - i] = isX ? 'x' : (is1 ? '1' : '0');
        }
        return new string(chars);
    }

    public string FormatVerilog(int width) => $"{width}'b{FormatBinary(width)}";

    internal static ulong MaskOf(int width) => width >= 64 ? ulong.MaxValue : (1UL << width) - 1UL;
}

/// <summary>
/// IEEE 1800 / VeloFormal <c>xcheck</c>-aligned dual-rail 4-state bit-vector operators.
/// Known controlling values (<c>0 &amp; X = 0</c>, <c>1 | X = 1</c>, optimistic mux when branches agree)
/// never spuriously propagate <c>X</c>.
/// </summary>
public static class FourStateOps
{
    public static FourStateWord Not(FourStateWord a, int width) =>
        new(~a.Value, a.UnknownMask, width);

    public static FourStateWord And(FourStateWord a, FourStateWord b, int width)
    {
        ulong m = FourStateWord.MaskOf(width);
        // Bit is known 0 iff either input is known 0: (v==0 && x==0).
        // Bit is known 1 iff both inputs are known 1: (v==1 && x==0).
        ulong val = a.Value & b.Value;
        ulong aNotKnown0 = a.Value | a.UnknownMask;
        ulong bNotKnown0 = b.Value | b.UnknownMask;
        ulong x = (aNotKnown0 & bNotKnown0) & ~val;
        return new FourStateWord(val, x & m, width);
    }

    public static FourStateWord Or(FourStateWord a, FourStateWord b, int width)
    {
        ulong m = FourStateWord.MaskOf(width);
        // Bit is known 1 iff either input is known 1.
        ulong val = a.Value | b.Value;
        ulong x = (a.UnknownMask | b.UnknownMask) & ~val;
        return new FourStateWord(val, x & m, width);
    }

    public static FourStateWord Xor(FourStateWord a, FourStateWord b, int width) =>
        new(a.Value ^ b.Value, a.UnknownMask | b.UnknownMask, width);

    public static FourStateWord Mux(FourStateWord cond, FourStateWord whenTrue, FourStateWord whenFalse, int width)
    {
        // Cond is 1-bit boolean (non-zero if any known 1 bit exists).
        if (cond.Value != 0)
            return new FourStateWord(whenTrue.Value, whenTrue.UnknownMask, width);
        if (cond.UnknownMask == 0)
            return new FourStateWord(whenFalse.Value, whenFalse.UnknownMask, width);

        // Cond is X: IEEE 1800 / VeloFormal optimistic mux merge — bits where both branches are known & equal survive.
        ulong x = whenTrue.UnknownMask | whenFalse.UnknownMask | (whenTrue.Value ^ whenFalse.Value);
        ulong v = whenTrue.Value & whenFalse.Value;
        return new FourStateWord(v, x, width);
    }

    public static FourStateWord Slice(FourStateWord src, int start, int width) =>
        new(src.Value >> start, src.UnknownMask >> start, width);

    public static FourStateWord Resize(FourStateWord src, int srcWidth, bool srcSigned, int dstWidth)
    {
        if (dstWidth <= srcWidth)
            return new FourStateWord(src.Value, src.UnknownMask, dstWidth);
        if (!srcSigned)
            return new FourStateWord(src.Value, src.UnknownMask, dstWidth);

        ulong signBitX = (src.UnknownMask >> (srcWidth - 1)) & 1UL;
        ulong signBitV = (src.Value >> (srcWidth - 1)) & 1UL;
        ulong extMask = FourStateWord.MaskOf(dstWidth) & ~FourStateWord.MaskOf(srcWidth);
        ulong dstV = src.Value | (signBitV != 0 && signBitX == 0 ? extMask : 0UL);
        ulong dstX = src.UnknownMask | (signBitX != 0 ? extMask : 0UL);
        return new FourStateWord(dstV, dstX, dstWidth);
    }

    public static FourStateWord ReduceAny(FourStateWord a)
    {
        if (a.Value != 0) return FourStateWord.Known(1UL, 1);
        if (a.UnknownMask != 0) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known(0UL, 1);
    }

    public static FourStateWord ReduceAll(FourStateWord a, int srcWidth)
    {
        ulong m = FourStateWord.MaskOf(srcWidth);
        ulong knownZero = (~a.Value & ~a.UnknownMask) & m;
        if (knownZero != 0) return FourStateWord.Known(0UL, 1);
        if ((a.UnknownMask & m) != 0) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known(1UL, 1);
    }

    public static FourStateWord ReduceXor(FourStateWord a)
    {
        if (a.UnknownMask != 0) return FourStateWord.AllUnknown(1);
        return FourStateWord.Known((ulong)(BitOperations.PopCount(a.Value) & 1), 1);
    }

    public static FourStateWord Binary(BinaryOp op, FourStateWord l, Shape lShape, FourStateWord r, Shape rShape, int resultWidth)
    {
        switch (op)
        {
            case BinaryOp.And: return And(l, r, resultWidth);
            case BinaryOp.Or: return Or(l, r, resultWidth);
            case BinaryOp.Xor: return Xor(l, r, resultWidth);
        }

        // For Eq / Ne, known differing bits resolve even if other bits are X.
        if (op is BinaryOp.Eq or BinaryOp.Ne)
        {
            ulong knownBoth = ~(l.UnknownMask | r.UnknownMask) & FourStateWord.MaskOf(Math.Max(lShape.Width, rShape.Width));
            if (((l.Value ^ r.Value) & knownBoth) != 0)
                return FourStateWord.Known(op == BinaryOp.Ne ? 1UL : 0UL, 1);
            if (l.HasUnknown || r.HasUnknown)
                return FourStateWord.AllUnknown(1);
            bool eq = lShape.Signed || rShape.Signed
                ? SignExtend(l.Value, lShape.Width) == SignExtend(r.Value, rShape.Width)
                : l.Value == r.Value;
            return FourStateWord.Known((op == BinaryOp.Eq ? eq : !eq) ? 1UL : 0UL, 1);
        }

        // IEEE 1800: arithmetic, shifts, and relational comparisons with X yield X.
        if (l.HasUnknown || r.HasUnknown)
            return FourStateWord.AllUnknown(resultWidth);

        bool signed = lShape.Signed || rShape.Signed;
        ulong res = op switch
        {
            BinaryOp.Add => l.Value + r.Value,
            BinaryOp.Sub => l.Value - r.Value,
            BinaryOp.Mul => signed
                ? unchecked((ulong)(SignExtend(l.Value, lShape.Width) * SignExtend(r.Value, rShape.Width)))
                : l.Value * r.Value,
            BinaryOp.Shl => r.Value < 64 ? l.Value << (int)r.Value : 0UL,
            BinaryOp.Shr => lShape.Signed
                ? unchecked((ulong)(SignExtend(l.Value, lShape.Width) >> (int)Math.Min(r.Value, (ulong)(lShape.Width - 1))))
                : (r.Value < (ulong)lShape.Width ? l.Value >> (int)r.Value : 0UL),
            BinaryOp.Lt => (signed ? SignExtend(l.Value, lShape.Width) < SignExtend(r.Value, rShape.Width) : l.Value < r.Value) ? 1UL : 0UL,
            BinaryOp.Le => (signed ? SignExtend(l.Value, lShape.Width) <= SignExtend(r.Value, rShape.Width) : l.Value <= r.Value) ? 1UL : 0UL,
            BinaryOp.Gt => (signed ? SignExtend(l.Value, lShape.Width) > SignExtend(r.Value, rShape.Width) : l.Value > r.Value) ? 1UL : 0UL,
            BinaryOp.Ge => (signed ? SignExtend(l.Value, lShape.Width) >= SignExtend(r.Value, rShape.Width) : l.Value >= r.Value) ? 1UL : 0UL,
            _ => throw new NotSupportedException($"Unsupported binary op {op}")
        };
        return FourStateWord.Known(res, resultWidth);
    }

    internal static long SignExtend(ulong raw, int width)
    {
        if (width >= 64) return unchecked((long)raw);
        int shift = 64 - width;
        return (unchecked((long)raw) << shift) >> shift;
    }
}

/// <summary>
/// Dual-rail 4-state (<c>0/1/X</c>) unboxed execution kernel for <see cref="RtlDesign"/>.
/// Operates on flat <see cref="FourStateWord"/> arrays with zero per-cycle heap allocations and
/// tracks X-propagation matching <c>veloformal xcheck</c>.
/// </summary>
internal sealed class FourStateRtlKernel
{
    public sealed class DomainPlan
    {
        public required RtlSignal[] Registers { get; init; }
        public required int[] RegisterSlots { get; init; }
        public required Value[] NextExprs { get; init; }
        public required FourStateWord[] ResetValues { get; init; }
        public required bool[] ResetLess { get; init; }
    }

    public Dictionary<RtlSignal, int> SignalSlots { get; }
    public Dictionary<LoweredMemory, int> MemorySlots { get; }
    public IReadOnlyList<object> TopoCombSteps { get; }
    public Dictionary<string, DomainPlan> Domains { get; }
    private readonly RtlDesign design;

    private FourStateRtlKernel(
        RtlDesign design,
        Dictionary<RtlSignal, int> signalSlots,
        Dictionary<LoweredMemory, int> memSlots,
        IReadOnlyList<object> topoCombSteps,
        Dictionary<string, DomainPlan> domains)
    {
        this.design = design;
        SignalSlots = signalSlots;
        MemorySlots = memSlots;
        TopoCombSteps = topoCombSteps;
        Domains = domains;
    }

    public static FourStateRtlKernel? TryBuild(RtlDesign design, IReadOnlyList<object> topoCombSteps)
    {
        foreach (var sig in design.AllSignals)
            if (sig.Width > 64) return null;
        foreach (var mem in design.AllMemories)
            if (mem.ElementShape.Width > 64) return null;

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

        var domainPlans = new Dictionary<string, DomainPlan>(StringComparer.Ordinal);
        foreach (var (domName, drivers) in design.AllSyncDrivers)
        {
            var regs = drivers.Keys.ToArray();
            domainPlans[domName] = new DomainPlan
            {
                Registers = regs,
                RegisterSlots = regs.Select(r => signalSlots[r]).ToArray(),
                NextExprs = regs.Select(r => drivers[r]).ToArray(),
                ResetValues = regs.Select(r => FourStateWord.Known((ulong)r.InitBits, r.Width)).ToArray(),
                ResetLess = regs.Select(r => r.ResetLess).ToArray()
            };
        }

        return new FourStateRtlKernel(design, signalSlots, memSlots, topoCombSteps, domainPlans);
    }

    public void SettleComb(FourStateWord[] state, FourStateWord[][] mems)
    {
        foreach (var step in TopoCombSteps)
        {
            if (step is RtlSignal sig)
            {
                var v = Eval(design.AllCombDrivers[sig], state);
                state[SignalSlots[sig]] = new FourStateWord(v.Value, v.UnknownMask, sig.Width);
            }
            else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
            {
                var (mem, rp) = memRead;
                var addrW = state[SignalSlots[rp.Addr]];
                if (addrW.HasUnknown)
                {
                    state[SignalSlots[rp.Data]] = FourStateWord.AllUnknown(mem.ElementShape.Width);
                }
                else
                {
                    int addr = (int)addrW.Value;
                    var img = mems[MemorySlots[mem]];
                    state[SignalSlots[rp.Data]] = (addr >= 0 && addr < img.Length)
                        ? img[addr]
                        : FourStateWord.Known(0UL, mem.ElementShape.Width);
                }
            }
        }
    }

    public void EvaluateDomainNext(string domainName, FourStateWord[] state, FourStateWord[] pending, bool inReset)
    {
        var plan = Domains[domainName];
        for (int i = 0; i < plan.Registers.Length; i++)
        {
            if (inReset && !plan.ResetLess[i])
                pending[i] = plan.ResetValues[i];
            else
            {
                var v = Eval(plan.NextExprs[i], state);
                pending[i] = new FourStateWord(v.Value, v.UnknownMask, plan.Registers[i].Width);
            }
        }
    }

    public FourStateWord Eval(Value value, FourStateWord[] state)
    {
        switch (value)
        {
            case Const c:
                return FourStateWord.Known((ulong)c.RawBits, c.Width);

            case RtlSignal s:
                return state[SignalSlots[s]];

            case CastValue cast:
            {
                var src = Eval(cast.Source, state);
                return new FourStateWord(src.Value, src.UnknownMask, cast.Width);
            }

            case ResizeValue r:
            {
                var src = Eval(r.Source, state);
                return FourStateOps.Resize(src, r.Source.Width, r.Source.Signed, r.Width);
            }

            case SliceValue sl:
            {
                var src = Eval(sl.Source, state);
                return FourStateOps.Slice(src, sl.Start, sl.Width);
            }

            case ConcatValue cat:
            {
                ulong accV = 0, accX = 0;
                int offset = 0;
                foreach (var p in cat.Parts)
                {
                    var pw = Eval(p, state);
                    ulong m = FourStateWord.MaskOf(p.Width);
                    accV |= (pw.Value & m) << offset;
                    accX |= (pw.UnknownMask & m) << offset;
                    offset += p.Width;
                }
                return new FourStateWord(accV, accX, cat.Width);
            }

            case ReplicateValue rep:
            {
                var sw = Eval(rep.Source, state);
                ulong accV = 0, accX = 0;
                int w = rep.Source.Width;
                ulong m = FourStateWord.MaskOf(w);
                for (int i = 0; i < rep.Count; i++)
                {
                    accV |= (sw.Value & m) << (i * w);
                    accX |= (sw.UnknownMask & m) << (i * w);
                }
                return new FourStateWord(accV, accX, rep.Width);
            }

            case UnaryValue u:
            {
                var op = Eval(u.Operand, state);
                return u.Op switch
                {
                    UnaryOp.Not => FourStateOps.Not(op, u.Width),
                    UnaryOp.Negate => op.HasUnknown
                        ? FourStateWord.AllUnknown(u.Width)
                        : FourStateWord.Known(unchecked((ulong)(-FourStateOps.SignExtend(op.Value, u.Operand.Width))), u.Width),
                    UnaryOp.Bool or UnaryOp.Any => FourStateOps.ReduceAny(op),
                    UnaryOp.All => FourStateOps.ReduceAll(op, u.Operand.Width),
                    UnaryOp.XorReduce => FourStateOps.ReduceXor(op),
                    _ => throw new NotSupportedException($"Unsupported unary op {u.Op}")
                };
            }

            case BinaryValue b:
            {
                var l = Eval(b.Left, state);
                var r = Eval(b.Right, state);
                return FourStateOps.Binary(b.Op, l, b.Left.Shape, r, b.Right.Shape, b.Width);
            }

            case MuxValue m:
            {
                var c = Eval(m.Condition, state);
                var t = Eval(m.WhenTrue, state);
                var f = Eval(m.WhenFalse, state);
                return FourStateOps.Mux(c, t, f, m.Width);
            }

            default:
                throw new NotSupportedException($"Unsupported RTL value {value.GetType().Name}");
        }
    }
}
