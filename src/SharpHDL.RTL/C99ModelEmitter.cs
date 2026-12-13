using System.Globalization;
using System.Numerics;
using System.Text;
using SharpHDL.Core.Rtl;

namespace SharpHDL.RTL;

/// <summary>Result of portable C99 model emission (<c>SIM-010</c> / <c>PAR-007</c>).</summary>
public sealed record C99EmitResult(
    bool Success,
    string? HeaderCode,
    string? SourceCode,
    IReadOnlyList<string> Errors)
{
    public static C99EmitResult Fail(params string[] errors) =>
        new(false, null, null, Array.AsReadOnly(errors));
}

/// <summary>
/// Portable C99 reference-model emitter generating strict C99 <c>&lt;prefix&gt;_init</c>,
/// <c>&lt;prefix&gt;_eval</c>, and <c>&lt;prefix&gt;_step</c> functions matching
/// <see cref="SharpHDL.Core.Rtl.RtlDesign"/> semantics cycle-for-cycle.
/// Supports single-clock (or combinational) designs with signals and intermediates &lt;= 64 bits
/// and no external blackbox instances; unsupported designs return typed errors rather than miscompiling.
/// </summary>
public static class C99ModelEmitter
{
    private static readonly HashSet<string> C99Keywords = new(StringComparer.Ordinal)
    {
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double",
        "else", "enum", "extern", "float", "for", "goto", "if", "inline", "int", "long",
        "register", "restrict", "return", "short", "signed", "sizeof", "static", "struct",
        "switch", "typedef", "union", "unsigned", "void", "volatile", "while", "_Bool",
        "_Complex", "_Imaginary", "bool", "true", "false", "uint64_t", "int64_t", "s", "prev"
    };

    public static C99EmitResult Emit(RtlDesign design, string? prefix = null)
    {
        ArgumentNullException.ThrowIfNull(design);

        string modelPrefix = SanitizePrefix(prefix ?? design.Top.Name);
        var errors = new List<string>();

        if (design.Domains.Count > 1)
            errors.Add($"C99 model emitter supports at most 1 clock domain (design has {design.Domains.Count}: {string.Join(", ", design.Domains.Keys)}).");

        if (design.AllInstances.Count > 0)
            errors.Add($"C99 model emitter does not model external blackbox instances ({design.AllInstances.Count} present).");

        foreach (var sig in design.AllSignals)
        {
            if (sig.Width > 64)
                errors.Add($"Signal '{sig.Name}' has width {sig.Width} > 64 bits (unsupported by 64-bit C99 word model).");
        }

        foreach (var mem in design.AllMemories)
        {
            if (mem.ElementShape.Width > 64)
                errors.Add($"Memory '{mem.Name}' word width {mem.ElementShape.Width} > 64 bits (unsupported by C99 model).");
        }

        foreach (var expr in design.AllCombDrivers.Values)
            CheckFits64(expr, errors);
        foreach (var dict in design.AllSyncDrivers.Values)
            foreach (var expr in dict.Values)
                CheckFits64(expr, errors);

        if (errors.Count > 0)
            return new C99EmitResult(false, null, null, Array.AsReadOnly(errors.ToArray()));

        // Assign deterministic unique C99 field names (top-level ports first so callers get clean field names).
        var usedFields = new HashSet<string>(C99Keywords, StringComparer.Ordinal);
        var sigFields = new Dictionary<RtlSignal, string>();
        var memFields = new Dictionary<LoweredMemory, string>();

        string AllocField(string raw)
        {
            string baseId = CleanCId(raw);
            if (C99Keywords.Contains(baseId)) baseId += "_r";
            string cand = baseId;
            int idx = 1;
            while (!usedFields.Add(cand)) cand = $"{baseId}_{idx++}";
            return cand;
        }

        foreach (var p in design.Top.Ports)
            if (!sigFields.ContainsKey(p.Signal)) sigFields[p.Signal] = AllocField(p.Signal.Name);
        foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (!sigFields.ContainsKey(dom.Clk)) sigFields[dom.Clk] = AllocField(dom.Clk.Name);
            if (dom.Rst is not null && !sigFields.ContainsKey(dom.Rst)) sigFields[dom.Rst] = AllocField(dom.Rst.Name);
        }
        foreach (var s in design.AllSignals)
            if (!sigFields.ContainsKey(s)) sigFields[s] = AllocField(s.Name);
        foreach (var mem in design.AllMemories)
            memFields[mem] = AllocField(mem.Name);

        // Compute topological combinational schedule identical to AsyncRtlSimulator.
        var topoComb = BuildTopologicalCombSchedule(design);

        // Build header.
        string guard = $"{modelPrefix.ToUpperInvariant()}_H";
        var hdr = new StringBuilder();
        hdr.AppendLine($"#ifndef {guard}");
        hdr.AppendLine($"#define {guard}");
        hdr.AppendLine("#include <stdint.h>");
        hdr.AppendLine("#include <stdbool.h>");
        hdr.AppendLine();
        hdr.AppendLine($"typedef struct {{");
        foreach (var s in design.AllSignals)
            hdr.AppendLine($"    uint64_t {sigFields[s]}; /* {s.Width}b{(s.Signed ? " signed" : "")} */");
        foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (!design.AllSignals.Contains(dom.Clk))
                hdr.AppendLine($"    uint64_t {sigFields[dom.Clk]};");
            if (dom.Rst is not null && !design.AllSignals.Contains(dom.Rst))
                hdr.AppendLine($"    uint64_t {sigFields[dom.Rst]};");
        }
        foreach (var mem in design.AllMemories)
            hdr.AppendLine($"    uint64_t {memFields[mem]}[{mem.Depth}];");
        hdr.AppendLine($"}} {modelPrefix}_t;");
        hdr.AppendLine();
        hdr.AppendLine($"void {modelPrefix}_init({modelPrefix}_t *s);");
        hdr.AppendLine($"void {modelPrefix}_eval({modelPrefix}_t *s);");
        hdr.AppendLine($"void {modelPrefix}_step({modelPrefix}_t *s);");
        hdr.AppendLine();
        hdr.AppendLine($"#endif /* {guard} */");

        // Build source.
        var src = new StringBuilder();
        src.AppendLine("#include <string.h>");
        src.AppendLine($"#include \"{modelPrefix}.h\"");
        src.AppendLine();
        src.AppendLine("static inline uint64_t shdl_mask(int w) {");
        src.AppendLine("    return (w >= 64) ? ~0ULL : ((1ULL << w) - 1ULL);");
        src.AppendLine("}");
        src.AppendLine();
        src.AppendLine("static inline int64_t shdl_sext(uint64_t v, int w) {");
        src.AppendLine("    uint64_t m = shdl_mask(w);");
        src.AppendLine("    uint64_t x = v & m;");
        src.AppendLine("    if (w >= 64) return (int64_t)x;");
        src.AppendLine("    uint64_t sign = 1ULL << (w - 1);");
        src.AppendLine("    return (int64_t)((x & sign) ? (x | ~m) : x);");
        src.AppendLine("}");
        src.AppendLine();
        src.AppendLine("static inline uint64_t shdl_shl(uint64_t lhs, uint64_t rhs, int w) {");
        src.AppendLine("    if (rhs >= 64ULL) return 0ULL;");
        src.AppendLine("    return (lhs << (unsigned)rhs) & shdl_mask(w);");
        src.AppendLine("}");
        src.AppendLine();
        src.AppendLine("static inline uint64_t shdl_lshr(uint64_t lhs, uint64_t rhs, int src_w, int w) {");
        src.AppendLine("    if (rhs >= (uint64_t)src_w || rhs >= 64ULL) return 0ULL;");
        src.AppendLine("    return (lhs >> (unsigned)rhs) & shdl_mask(w);");
        src.AppendLine("}");
        src.AppendLine();
        src.AppendLine("static inline uint64_t shdl_ashr(uint64_t lhs, uint64_t rhs, int src_w, int w) {");
        src.AppendLine("    uint64_t x = lhs & shdl_mask(src_w);");
        src.AppendLine("    unsigned cl = (rhs >= (uint64_t)src_w) ? (unsigned)(src_w - 1) : (unsigned)rhs;");
        src.AppendLine("    uint64_t sbit = (x >> (src_w - 1)) & 1ULL;");
        src.AppendLine("    uint64_t shifted = x >> cl;");
        src.AppendLine("    uint64_t fill = (sbit && cl > 0) ? (~0ULL << (src_w - cl)) : 0ULL;");
        src.AppendLine("    return (shifted | fill) & shdl_mask(w);");
        src.AppendLine("}");
        src.AppendLine();
        src.AppendLine("static inline uint64_t shdl_xor_reduce(uint64_t v) {");
        src.AppendLine("    v ^= v >> 32; v ^= v >> 16; v ^= v >> 8; v ^= v >> 4; v ^= v >> 2; v ^= v >> 1;");
        src.AppendLine("    return v & 1ULL;");
        src.AppendLine("}");
        src.AppendLine();

        // Mark all static inline helpers potentially unused? Wait: static inline in C99 never emits -Wunused-function?
        // Actually GCC with -Wall emits no warning for 'static inline', only plain 'static'! Still, let's verify with gcc -std=c99 -Wall -Wextra -Werror!

        string EmitCExpr(Value val, string rootPtr, StringBuilder prep, ref int tmpIdx)
        {
            switch (val)
            {
                case Const c:
                    return $"{(ulong)c.RawBits}ULL";
                case RtlSignal s:
                    return $"({rootPtr}->{sigFields[s]} & shdl_mask({s.Width}))";
                case CastValue cast:
                    return $"({EmitCExpr(cast.Source, rootPtr, prep, ref tmpIdx)} & shdl_mask({cast.Width}))";
                case ResizeValue r:
                {
                    string srcE = EmitCExpr(r.Source, rootPtr, prep, ref tmpIdx);
                    if (r.Source.Signed && r.Width > r.Source.Width)
                        return $"(((uint64_t)shdl_sext({srcE}, {r.Source.Width})) & shdl_mask({r.Width}))";
                    return $"(({srcE}) & shdl_mask({r.Width}))";
                }
                case SliceValue sl:
                {
                    string srcE = EmitCExpr(sl.Source, rootPtr, prep, ref tmpIdx);
                    return sl.Start == 0
                        ? $"(({srcE}) & shdl_mask({sl.Width}))"
                        : $"((({srcE}) >> {sl.Start}) & shdl_mask({sl.Width}))";
                }
                case ConcatValue cat:
                {
                    string tmp = $"__cat_{++tmpIdx}";
                    prep.AppendLine($"    uint64_t {tmp} = 0ULL;");
                    int offset = 0;
                    foreach (var p in cat.Parts)
                    {
                        string pe = EmitCExpr(p, rootPtr, prep, ref tmpIdx);
                        string masked = $"(({pe}) & shdl_mask({p.Width}))";
                        prep.AppendLine(offset == 0
                            ? $"    {tmp} |= {masked};"
                            : $"    {tmp} |= ({masked} << {offset});");
                        offset += p.Width;
                    }
                    return tmp;
                }
                case ReplicateValue rep:
                {
                    string tmp = $"__rep_{++tmpIdx}";
                    string valTmp = $"__repv_{tmpIdx}";
                    string se = EmitCExpr(rep.Source, rootPtr, prep, ref tmpIdx);
                    prep.AppendLine($"    uint64_t {valTmp} = ({se}) & shdl_mask({rep.Source.Width});");
                    prep.AppendLine($"    uint64_t {tmp} = 0ULL;");
                    for (int i = 0; i < rep.Count; i++)
                    {
                        prep.AppendLine(i == 0
                            ? $"    {tmp} |= {valTmp};"
                            : $"    {tmp} |= ({valTmp} << {i * rep.Source.Width});");
                    }
                    return tmp;
                }
                case UnaryValue u:
                {
                    string oe = EmitCExpr(u.Operand, rootPtr, prep, ref tmpIdx);
                    return u.Op switch
                    {
                        UnaryOp.Not => $"((~({oe})) & shdl_mask({u.Width}))",
                        UnaryOp.Negate => $"((0ULL - (uint64_t)shdl_sext({oe}, {u.Operand.Width})) & shdl_mask({u.Width}))",
                        UnaryOp.Bool or UnaryOp.Any => $"((({oe}) & shdl_mask({u.Operand.Width})) != 0ULL ? 1ULL : 0ULL)",
                        UnaryOp.All => $"(((({oe}) & shdl_mask({u.Operand.Width})) == shdl_mask({u.Operand.Width})) ? 1ULL : 0ULL)",
                        UnaryOp.XorReduce => $"shdl_xor_reduce(({oe}) & shdl_mask({u.Operand.Width}))",
                        _ => throw new NotSupportedException()
                    };
                }
                case BinaryValue b:
                {
                    string le = EmitCExpr(b.Left, rootPtr, prep, ref tmpIdx);
                    string re = EmitCExpr(b.Right, rootPtr, prep, ref tmpIdx);
                    bool sCmp = b.Left.Signed || b.Right.Signed;
                    string lExt = $"(uint64_t)shdl_sext({le}, {b.Left.Width})";
                    string rExt = $"(uint64_t)shdl_sext({re}, {b.Right.Width})";
                    return b.Op switch
                    {
                        BinaryOp.Add => $"((({le}) + ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.Sub => $"((({le}) - ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.Mul => sCmp
                            ? $"((({lExt}) * ({rExt})) & shdl_mask({b.Width}))"
                            : $"((({le}) * ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.And => $"((({le}) & ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.Or => $"((({le}) | ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.Xor => $"((({le}) ^ ({re})) & shdl_mask({b.Width}))",
                        BinaryOp.Shl => $"shdl_shl({le}, {re}, {b.Width})",
                        BinaryOp.Shr => b.Left.Signed
                            ? $"shdl_ashr({le}, {re}, {b.Left.Width}, {b.Width})"
                            : $"shdl_lshr({le}, {re}, {b.Left.Width}, {b.Width})",
                        BinaryOp.Eq => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) == shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) == ({re})) ? 1ULL : 0ULL)",
                        BinaryOp.Ne => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) != shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) != ({re})) ? 1ULL : 0ULL)",
                        BinaryOp.Lt => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) < shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) < ({re})) ? 1ULL : 0ULL)",
                        BinaryOp.Le => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) <= shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) <= ({re})) ? 1ULL : 0ULL)",
                        BinaryOp.Gt => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) > shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) > ({re})) ? 1ULL : 0ULL)",
                        BinaryOp.Ge => sCmp
                            ? $"(shdl_sext({le}, {b.Left.Width}) >= shdl_sext({re}, {b.Right.Width}) ? 1ULL : 0ULL)"
                            : $"((({le}) >= ({re})) ? 1ULL : 0ULL)",
                        _ => throw new NotSupportedException()
                    };
                }
                case MuxValue mux:
                {
                    string ce = EmitCExpr(mux.Condition, rootPtr, prep, ref tmpIdx);
                    string te = EmitCExpr(mux.WhenTrue, rootPtr, prep, ref tmpIdx);
                    string fe = EmitCExpr(mux.WhenFalse, rootPtr, prep, ref tmpIdx);
                    return $"((({ce}) != 0ULL ? ({te}) : ({fe})) & shdl_mask({mux.Width}))";
                }
                default:
                    throw new NotSupportedException($"Unsupported RTL value {val.GetType().Name}.");
            }
        }

        // _eval function
        src.AppendLine($"void {modelPrefix}_eval({modelPrefix}_t *s) {{");
        int evalTmp = 0;
        var evalBody = new StringBuilder();
        foreach (var step in topoComb)
        {
            if (step is RtlSignal sig)
            {
                string rhs = EmitCExpr(design.AllCombDrivers[sig], "s", evalBody, ref evalTmp);
                evalBody.AppendLine($"    s->{sigFields[sig]} = ({rhs}) & shdl_mask({sig.Width});");
            }
            else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
            {
                var (mem, rp) = memRead;
                string addrField = sigFields[rp.Addr];
                string dataField = sigFields[rp.Data];
                string mField = memFields[mem];
                evalBody.AppendLine(
                    $"    s->{dataField} = (s->{addrField} < {mem.Depth}ULL) ? s->{mField}[s->{addrField}] : 0ULL;");
            }
        }
        src.Append(evalBody);

        // Enforce async reset immediately if single domain is asyncReset.
        foreach (var (domName, dom) in design.Domains)
        {
            if (dom.AsyncReset && dom.Rst is not null && design.AllSyncDrivers.TryGetValue(domName, out var regs))
            {
                var resettable = regs.Keys.Where(r => !r.ResetLess).ToArray();
                if (resettable.Length > 0)
                {
                    src.AppendLine($"    if (s->{sigFields[dom.Rst]} != 0ULL) {{");
                    foreach (var reg in resettable)
                        src.AppendLine($"        s->{sigFields[reg]} = {(ulong)reg.InitBits}ULL;");
                    // Re-run comb pass after async reset assignment.
                    int evalTmp2 = evalTmp;
                    var evalBody2 = new StringBuilder();
                    foreach (var step in topoComb)
                    {
                        if (step is RtlSignal sig)
                        {
                            string rhs = EmitCExpr(design.AllCombDrivers[sig], "s", evalBody2, ref evalTmp2);
                            evalBody2.AppendLine($"        s->{sigFields[sig]} = ({rhs}) & shdl_mask({sig.Width});");
                        }
                        else if (step is ValueTuple<LoweredMemory, LoweredMemoryReadPort> memRead)
                        {
                            var (mem, rp) = memRead;
                            evalBody2.AppendLine(
                                $"        s->{sigFields[rp.Data]} = (s->{sigFields[rp.Addr]} < {mem.Depth}ULL) ? s->{memFields[mem]}[s->{sigFields[rp.Addr]}] : 0ULL;");
                        }
                    }
                    src.Append(evalBody2);
                    src.AppendLine("    }");
                }
            }
        }
        src.AppendLine("}");
        src.AppendLine();

        // _init function
        src.AppendLine($"void {modelPrefix}_init({modelPrefix}_t *s) {{");
        src.AppendLine("    memset(s, 0, sizeof(*s));");
        foreach (var sig in design.AllSignals)
        {
            if (sig.InitBits != 0)
                src.AppendLine($"    s->{sigFields[sig]} = {(ulong)sig.InitBits}ULL;");
        }
        foreach (var mem in design.AllMemories)
        {
            for (int i = 0; i < mem.Depth; i++)
            {
                if (mem.Init[i] != 0)
                    src.AppendLine($"    s->{memFields[mem]}[{i}] = {(ulong)mem.Init[i]}ULL;");
            }
        }
        src.AppendLine($"    {modelPrefix}_eval(s);");
        src.AppendLine("}");
        src.AppendLine();

        // _step function
        src.AppendLine($"void {modelPrefix}_step({modelPrefix}_t *s) {{");
        src.AppendLine($"    {modelPrefix}_eval(s);");
        bool hasClockedState = design.AllSyncDrivers.Values.Any(d => d.Count > 0) ||
                               design.AllMemories.Any(m => m.WritePorts.Count > 0 || m.ReadPorts.Any(rp => rp.Domain != "comb"));
        if (hasClockedState)
        {
            src.AppendLine($"    {modelPrefix}_t prev = *s;");
            var stepPrep = new StringBuilder();
            int stepTmp = 0;

            // Non-transparent synchronous memory reads (read-before-write).
            foreach (var mem in design.AllMemories)
            {
                string mField = memFields[mem];
                foreach (var rp in mem.ReadPorts.Where(r => r.Domain != "comb" && !r.Transparent))
                {
                    stepPrep.AppendLine($"    if (prev.{sigFields[rp.En]} != 0ULL) {{");
                    stepPrep.AppendLine($"        s->{sigFields[rp.Data]} = (prev.{sigFields[rp.Addr]} < {mem.Depth}ULL) ? prev.{mField}[prev.{sigFields[rp.Addr]}] : 0ULL;");
                    stepPrep.AppendLine("    }");
                }
            }

            // Synchronous memory writes.
            foreach (var mem in design.AllMemories)
            {
                string mField = memFields[mem];
                foreach (var wp in mem.WritePorts)
                {
                    stepPrep.AppendLine($"    if (prev.{sigFields[wp.En]} != 0ULL && prev.{sigFields[wp.Addr]} < {mem.Depth}ULL) {{");
                    stepPrep.AppendLine($"        s->{mField}[prev.{sigFields[wp.Addr]}] = prev.{sigFields[wp.Data]} & shdl_mask({mem.ElementShape.Width});");
                    stepPrep.AppendLine("    }");
                }
            }

            // Transparent synchronous memory reads (write-before-read).
            foreach (var mem in design.AllMemories)
            {
                string mField = memFields[mem];
                foreach (var rp in mem.ReadPorts.Where(r => r.Domain != "comb" && r.Transparent))
                {
                    stepPrep.AppendLine($"    if (prev.{sigFields[rp.En]} != 0ULL) {{");
                    stepPrep.AppendLine($"        s->{sigFields[rp.Data]} = (prev.{sigFields[rp.Addr]} < {mem.Depth}ULL) ? s->{mField}[prev.{sigFields[rp.Addr]}] : 0ULL;");
                    stepPrep.AppendLine("    }");
                }
            }

            // Clocked registers.
            foreach (var (domName, regs) in design.AllSyncDrivers)
            {
                var dom = design.Domains[domName];
                if (dom.Rst is not null)
                    stepPrep.AppendLine($"    bool in_rst_{domName} = (prev.{sigFields[dom.Rst]} != 0ULL);");
                foreach (var (reg, nextExpr) in regs)
                {
                    string rhs = EmitCExpr(nextExpr, "(&prev)", stepPrep, ref stepTmp);
                    if (dom.Rst is not null && !reg.ResetLess)
                    {
                        stepPrep.AppendLine(
                            $"    s->{sigFields[reg]} = in_rst_{domName} ? {(ulong)reg.InitBits}ULL : (({rhs}) & shdl_mask({reg.Width}));");
                    }
                    else
                    {
                        stepPrep.AppendLine($"    s->{sigFields[reg]} = ({rhs}) & shdl_mask({reg.Width});");
                    }
                }
            }

            src.Append(stepPrep);
            src.AppendLine($"    {modelPrefix}_eval(s);");
        }
        src.AppendLine("}");

        return new C99EmitResult(true, hdr.ToString(), src.ToString(), Array.Empty<string>());
    }

    private static void CheckFits64(Value v, List<string> errors)
    {
        if (v.Width > 64)
        {
            errors.Add($"Intermediate expression node {v.GetType().Name} has width {v.Width} > 64 bits (unsupported by C99 word model).");
            return;
        }
        switch (v)
        {
            case SliceValue sl: CheckFits64(sl.Source, errors); break;
            case CastValue c: CheckFits64(c.Source, errors); break;
            case ResizeValue r: CheckFits64(r.Source, errors); break;
            case ConcatValue cat: foreach (var p in cat.Parts) CheckFits64(p, errors); break;
            case ReplicateValue rep: CheckFits64(rep.Source, errors); break;
            case UnaryValue u: CheckFits64(u.Operand, errors); break;
            case BinaryValue b: CheckFits64(b.Left, errors); CheckFits64(b.Right, errors); break;
            case MuxValue m: CheckFits64(m.Condition, errors); CheckFits64(m.WhenTrue, errors); CheckFits64(m.WhenFalse, errors); break;
        }
    }

    private static List<object> BuildTopologicalCombSchedule(RtlDesign design)
    {
        var combMemReads = design.AllMemories
            .SelectMany(m => m.ReadPorts.Where(rp => rp.Domain == "comb").Select(rp => (Mem: m, Port: rp)))
            .ToDictionary(x => x.Port.Data);

        var visited = new HashSet<RtlSignal>();
        var steps = new List<object>();

        void CollectDeps(Value v, HashSet<RtlSignal> deps)
        {
            switch (v)
            {
                case RtlSignal s: deps.Add(s); break;
                case SliceValue sl: CollectDeps(sl.Source, deps); break;
                case CastValue c: CollectDeps(c.Source, deps); break;
                case ResizeValue r: CollectDeps(r.Source, deps); break;
                case ConcatValue cat: foreach (var p in cat.Parts) CollectDeps(p, deps); break;
                case ReplicateValue rep: CollectDeps(rep.Source, deps); break;
                case UnaryValue u: CollectDeps(u.Operand, deps); break;
                case BinaryValue b: CollectDeps(b.Left, deps); CollectDeps(b.Right, deps); break;
                case MuxValue m: CollectDeps(m.Condition, deps); CollectDeps(m.WhenTrue, deps); CollectDeps(m.WhenFalse, deps); break;
            }
        }

        void Visit(RtlSignal sig)
        {
            if (!visited.Add(sig)) return;
            if (design.AllCombDrivers.TryGetValue(sig, out var expr))
            {
                var deps = new HashSet<RtlSignal>();
                CollectDeps(expr, deps);
                foreach (var d in deps) Visit(d);
                steps.Add(sig);
            }
            else if (combMemReads.TryGetValue(sig, out var entry))
            {
                Visit(entry.Port.Addr);
                steps.Add(entry);
            }
        }

        foreach (var sig in design.AllCombDrivers.Keys) Visit(sig);
        foreach (var sig in combMemReads.Keys) Visit(sig);
        return steps;
    }

    private static string SanitizePrefix(string raw)
    {
        string clean = CleanCId(raw).ToLowerInvariant();
        if (C99Keywords.Contains(clean)) clean += "_mod";
        return clean;
    }

    private static string CleanCId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "sig";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        if (char.IsAsciiDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }
}
