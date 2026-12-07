using SharpHDL.Core.Rtl;

namespace SharpHDL.RTL;

/// <summary>Diagnostic emitted when a Verilog/SystemVerilog identifier is sanitized to avoid a keyword or collision.</summary>
public sealed record VerilogNamingDiagnostic(
    string Scope,
    string OriginalName,
    string SanitizedName,
    string Reason);

/// <summary>Result of Verilog emission paired with identifier sanitization diagnostics.</summary>
public sealed record VerilogEmitResult(
    string Verilog,
    IReadOnlyList<VerilogNamingDiagnostic> Diagnostics);

/// <summary>
/// IEEE 1364-2005 / IEEE 1800-2017 Verilog &amp; SystemVerilog reserved-keyword sanitizer.
/// Leaves non-reserved valid identifiers completely unchanged while deterministically renaming
/// reserved words to <c>&lt;name&gt;_r</c> (with numeric suffixing on collision) and recording diagnostics.
/// </summary>
public static class VerilogNameSanitizer
{
    private static readonly HashSet<string> ReservedWords = new(StringComparer.Ordinal)
    {
        // IEEE 1364 Verilog keywords
        "always", "and", "assign", "automatic", "begin", "buf", "bufif0", "bufif1", "case",
        "casex", "casez", "cell", "cmos", "config", "deassign", "default", "defparam",
        "design", "disable", "edge", "else", "end", "endcase", "endconfig", "endfunction",
        "endgenerate", "endmodule", "endprimitive", "endspecify", "endtable", "endtask",
        "event", "for", "force", "forever", "fork", "function", "generate", "genvar",
        "highz0", "highz1", "if", "ifnone", "incdir", "include", "initial", "inout",
        "input", "instance", "integer", "join", "large", "liblist", "library", "localparam",
        "macromodule", "medium", "module", "nand", "negedge", "nmos", "nor", "noshowcancelled",
        "not", "notif0", "notif1", "or", "output", "parameter", "pmos", "posedge",
        "primitive", "pull0", "pull1", "pulldown", "pullup", "pulsestyle_onevent",
        "pulsestyle_ondetect", "rcmos", "real", "realtime", "reg", "release", "repeat",
        "rnmos", "rpmos", "rtran", "rtranif0", "rtranif1", "scalared", "showcancelled",
        "signed", "small", "specify", "specparam", "strong0", "strong1", "supply0",
        "supply1", "table", "task", "time", "tran", "tranif0", "tranif1", "tri", "tri0",
        "tri1", "triand", "trior", "trireg", "unsigned", "use", "uwire", "vectored",
        "wait", "wand", "weak0", "weak1", "while", "wire", "wor", "xnor", "xor",

        // IEEE 1800 SystemVerilog additional reserved words (including C/HLS common port names like in/out/int)
        "accept_on", "alias", "always_comb", "always_ff", "always_latch", "assert", "assume",
        "before", "bind", "bins", "binsof", "bit", "break", "byte", "chandle", "checker",
        "class", "clocking", "const", "constraint", "context", "continue", "cover",
        "covergroup", "coverpoint", "cross", "dist", "do", "endchecker", "endclass",
        "endclocking", "endgroup", "endinterface", "endpackage", "endprogram", "endproperty",
        "endsequence", "enum", "eventually", "expect", "export", "extends", "extern",
        "final", "first_match", "foreach", "forkjoin", "global", "iff", "ignore_bins",
        "illegal_bins", "implements", "implies", "import", "in", "inside", "int",
        "interconnect", "interface", "intersect", "join_any", "join_none", "let", "local",
        "logic", "longint", "matches", "modport", "nettype", "new", "nexttime", "null",
        "out", "package", "packed", "priority", "program", "property", "protected", "pure",
        "rand", "randc", "randcase", "randsequence", "ref", "reject_on", "return",
        "s_always", "s_eventually", "s_nexttime", "s_until", "s_until_with", "sequence",
        "shortint", "shortreal", "soft", "solve", "static", "string", "strong", "struct",
        "super", "sync_accept_on", "sync_reject_on", "tagged", "this", "throughout",
        "timeprecision", "timeunit", "type", "typedef", "union", "unique", "unique0",
        "until", "until_with", "untyped", "var", "virtual", "void", "wait_order", "weak",
        "wildcard", "with", "within"
    };

    public static bool IsReservedKeyword(string identifier) =>
        !string.IsNullOrEmpty(identifier) && ReservedWords.Contains(identifier);

    public static string SanitizeModuleName(
        string name,
        string scope,
        List<VerilogNamingDiagnostic> diagnostics)
    {
        if (!IsReservedKeyword(name))
            return name;
        string sanitized = $"{name}_r";
        diagnostics.Add(new VerilogNamingDiagnostic(
            scope,
            name,
            sanitized,
            $"Module name '{name}' is a Verilog/SystemVerilog reserved word; renamed to '{sanitized}'."));
        return sanitized;
    }

    public static string SanitizeIdentifier(
        string name,
        ISet<string> used,
        string scope,
        List<VerilogNamingDiagnostic> diagnostics)
    {
        bool reserved = IsReservedKeyword(name);
        string baseName = reserved ? $"{name}_r" : name;
        string candidate = baseName;
        if (!used.Add(candidate))
        {
            int suffix = 1;
            while (!used.Add($"{baseName}_{suffix}")) suffix++;
            candidate = $"{baseName}_{suffix}";
        }

        if (reserved || !string.Equals(candidate, name, StringComparison.Ordinal))
        {
            string reason = reserved
                ? $"Identifier '{name}' is a Verilog/SystemVerilog reserved word; renamed to '{candidate}'."
                : $"Duplicate identifier '{name}' disambiguated to '{candidate}'.";
            diagnostics.Add(new VerilogNamingDiagnostic(scope, name, candidate, reason));
        }

        return candidate;
    }

    internal static Dictionary<RtlSignal, string> BuildSanitizedSignalNames(
        Fragment frag,
        List<VerilogNamingDiagnostic> diagnostics,
        out HashSet<string> usedNames)
    {
        var map = new Dictionary<RtlSignal, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        string scope = $"module:{frag.Name}";

        void Assign(RtlSignal sig)
        {
            if (map.ContainsKey(sig)) return;
            map[sig] = SanitizeIdentifier(sig.Name, used, scope, diagnostics);
        }

        foreach (var dom in frag.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            Assign(dom.Clk);
            if (dom.Rst is not null) Assign(dom.Rst);
        }
        foreach (var p in frag.Ports) Assign(p.Signal);
        foreach (var s in frag.Signals) Assign(s);

        usedNames = used;
        return map;
    }
}
