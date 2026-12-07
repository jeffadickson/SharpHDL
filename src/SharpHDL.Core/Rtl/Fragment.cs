using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

public sealed record LoweredMemoryReadPort(
    RtlMemory Memory,
    string Domain,
    RtlSignal Addr,
    RtlSignal Data,
    RtlSignal En,
    bool Transparent);

public sealed record LoweredMemoryWritePort(
    RtlMemory Memory,
    string Domain,
    RtlSignal Addr,
    RtlSignal Data,
    RtlSignal En);

public sealed record LoweredMemory(
    string Name,
    Shape ElementShape,
    int Depth,
    IReadOnlyList<BigInteger> Init,
    IReadOnlyList<LoweredMemoryReadPort> ReadPorts,
    IReadOnlyList<LoweredMemoryWritePort> WritePorts);

public sealed record FragmentPort(RtlSignal Signal, PortDirection Direction);

/// <summary>
/// Hierarchical, multi-clock lowered RTL fragment, modeled after Amaranth's <c>ir.Fragment</c>.
/// All <c>If</c>/<c>Switch</c>/<c>FSM</c> trees are already lowered to latch-free mux expressions.
/// </summary>
public sealed class Fragment
{
    public string Name { get; }
    public IReadOnlyList<FragmentPort> Ports { get; }
    public IReadOnlyDictionary<string, ClockDomain> Domains { get; }
    public IReadOnlyDictionary<RtlSignal, Value> CombDrivers { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>> SyncDrivers { get; }
    public IReadOnlyList<LoweredMemory> Memories { get; }
    public IReadOnlyList<BlackboxInstance> Instances { get; }
    public IReadOnlyList<FormalCheck> FormalChecks { get; }
    public IReadOnlyList<(string InstanceName, Fragment Child)> Subfragments { get; }
    public IReadOnlyList<RtlSignal> Signals { get; }

    internal Fragment(
        string name,
        IReadOnlyList<FragmentPort> ports,
        IReadOnlyDictionary<string, ClockDomain> domains,
        IReadOnlyDictionary<RtlSignal, Value> combDrivers,
        IReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>> syncDrivers,
        IReadOnlyList<LoweredMemory> memories,
        IReadOnlyList<BlackboxInstance> instances,
        IReadOnlyList<FormalCheck> formalChecks,
        IReadOnlyList<(string InstanceName, Fragment Child)> subfragments,
        IReadOnlyList<RtlSignal> signals)
    {
        Name = name;
        Ports = ports;
        Domains = domains;
        CombDrivers = combDrivers;
        SyncDrivers = syncDrivers;
        Memories = memories;
        Instances = instances;
        FormalChecks = formalChecks;
        Subfragments = subfragments;
        Signals = signals;
    }
}

/// <summary>
/// Validated, elaborated multi-clock RTL design ready for RTLIL/Verilog emission and async simulation.
/// </summary>
public sealed class RtlDesign
{
    public Fragment Top { get; }
    public IReadOnlyDictionary<string, ClockDomain> Domains { get; }
    public IReadOnlyDictionary<RtlSignal, Value> AllCombDrivers { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>> AllSyncDrivers { get; }
    public IReadOnlyList<LoweredMemory> AllMemories { get; }
    public IReadOnlyList<BlackboxInstance> AllInstances { get; }
    public IReadOnlyList<FormalCheck> AllFormalChecks { get; }
    public IReadOnlyList<RtlSignal> AllSignals { get; }

    private RtlDesign(
        Fragment top,
        IReadOnlyDictionary<string, ClockDomain> domains,
        IReadOnlyDictionary<RtlSignal, Value> allCombDrivers,
        IReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>> allSyncDrivers,
        IReadOnlyList<LoweredMemory> allMemories,
        IReadOnlyList<BlackboxInstance> allInstances,
        IReadOnlyList<FormalCheck> allFormalChecks,
        IReadOnlyList<RtlSignal> allSignals)
    {
        Top = top;
        Domains = domains;
        AllCombDrivers = allCombDrivers;
        AllSyncDrivers = allSyncDrivers;
        AllMemories = allMemories;
        AllInstances = allInstances;
        AllFormalChecks = allFormalChecks;
        AllSignals = allSignals;
    }

    /// <summary>
    /// Elaborate an <see cref="IElaboratable"/> hierarchy into a validated <see cref="RtlDesign"/>.
    /// If <paramref name="top"/> is a <see cref="Component"/> and <paramref name="ports"/> is null,
    /// its <see cref="Component.Ports"/> become the top-level module ports automatically.
    /// </summary>
    public static RtlDesign Elaborate(
        IElaboratable top,
        IReadOnlyList<RtlSignal>? ports = null,
        string? name = null,
        IPlatform? platform = null)
    {
        ArgumentNullException.ThrowIfNull(top);
        var elaborator = new RtlElaborator(platform);
        return elaborator.Elaborate(top, ports, name ?? UnwrapTypeName(top));
    }

    private static string UnwrapTypeName(IElaboratable e) => e switch
    {
        DomainRenamer r => UnwrapTypeName(r.Inner),
        ResetInserter r => UnwrapTypeName(r.Inner),
        EnableInserter r => UnwrapTypeName(r.Inner),
        _ => SanitizeName(e.GetType().Name)
    };

    private static string SanitizeName(string raw)
    {
        int tick = raw.IndexOf('`');
        var clean = tick >= 0 ? raw[..tick] : raw;
        return string.IsNullOrWhiteSpace(clean) ? "top" : clean;
    }

    private sealed class RawFragment
    {
        public string Name { get; }
        public Dictionary<string, ClockDomain> LocalDomains { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ClockDomain> ResolvedDomains { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReferencedDomains { get; } = new(StringComparer.Ordinal);
        public Dictionary<RtlSignal, Value> CombDrivers { get; } = new();
        public Dictionary<string, Dictionary<RtlSignal, Value>> SyncDrivers { get; } = new(StringComparer.Ordinal);
        public List<LoweredMemory> Memories { get; } = new();
        public List<BlackboxInstance> Instances { get; } = new();
        public List<FormalCheck> FormalChecks { get; } = new();
        public List<(string InstanceName, RawFragment Child)> Subfragments { get; } = new();
        public HashSet<RtlSignal> DrivenHere { get; } = new();
        public HashSet<RtlSignal> ReadHere { get; } = new();

        public RawFragment(string name) => Name = name;
    }

    private sealed class RtlElaborator
    {
        private readonly IPlatform? platform;

        public RtlElaborator(IPlatform? platform) => this.platform = platform;

        public RtlDesign Elaborate(IElaboratable top, IReadOnlyList<RtlSignal>? explicitPorts, string topName)
        {
            var rawTop = ElaborateNode(
                top,
                topName,
                domainMap: new Dictionary<string, string>(StringComparer.Ordinal),
                resetControls: new Dictionary<string, Value>(StringComparer.Ordinal),
                enableControls: new Dictionary<string, Value>(StringComparer.Ordinal));

            // Global domain table: start with top's local domains, then resolve propagated domains.
            var globalDomains = new Dictionary<string, ClockDomain>(StringComparer.Ordinal);
            foreach (var (dName, dom) in rawTop.LocalDomains)
                globalDomains[dName] = dom;

            CollectAndResolveDomains(rawTop, globalDomains);

            // Rewrite ClockSignalValue / ResetSignalValue into concrete ClockDomain.Clk / Rst signals.
            ResolveDomainSignals(rawTop);

            // Validate unique signal driver ownership across the entire hierarchy.
            var allComb = new Dictionary<RtlSignal, Value>();
            var allSync = new Dictionary<string, Dictionary<RtlSignal, Value>>(StringComparer.Ordinal);
            var allMemories = new List<LoweredMemory>();
            var allInstances = new List<BlackboxInstance>();
            var allFormals = new List<FormalCheck>();
            var ownerMap = new Dictionary<RtlSignal, string>();
            var allSignalsSet = new HashSet<RtlSignal>();
            var allSignals = new List<RtlSignal>();

            void RegisterSignal(RtlSignal s)
            {
                if (allSignalsSet.Add(s)) allSignals.Add(s);
            }

            foreach (var dom in globalDomains.Values)
            {
                RegisterSignal(dom.Clk);
                if (dom.Rst is not null) RegisterSignal(dom.Rst);
            }

            CollectGlobalAndValidateOwnership(
                rawTop,
                ownerMap,
                allComb,
                allSync,
                allMemories,
                allInstances,
                allFormals,
                RegisterSignal);

            // Check combinational cycles globally (including comb memory read ports).
            ValidateNoCombinationalCycles(allComb, allMemories);

            // Determine top-level ports.
            var topPortList = DetermineTopPorts(top, explicitPorts, rawTop, ownerMap, RegisterSignal);

            // Track which fragments reference each signal so child ports only expose shared boundary signals.
            var signalFragments = new Dictionary<RtlSignal, HashSet<RawFragment>>();
            void IndexFragmentSignals(RawFragment f)
            {
                void Mark(RtlSignal s)
                {
                    if (!signalFragments.TryGetValue(s, out var set))
                    {
                        set = new HashSet<RawFragment>();
                        signalFragments[s] = set;
                    }
                    set.Add(f);
                }
                foreach (var s in f.DrivenHere) Mark(s);
                foreach (var s in f.ReadHere) Mark(s);
                foreach (var (_, child) in f.Subfragments) IndexFragmentSignals(child);
            }
            IndexFragmentSignals(rawTop);
            foreach (var tp in topPortList)
            {
                if (!signalFragments.TryGetValue(tp.Signal, out var set))
                {
                    set = new HashSet<RawFragment>();
                    signalFragments[tp.Signal] = set;
                }
                set.Add(rawTop);
            }

            // Build immutable hierarchical fragments with inferred child ports.
            var finalTop = BuildFinalFragment(rawTop, isTop: true, explicitTopPorts: topPortList, signalFragments);

            var readOnlySync = new ReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>>(
                allSync.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyDictionary<RtlSignal, Value>)new ReadOnlyDictionary<RtlSignal, Value>(kv.Value),
                    StringComparer.Ordinal));

            return new RtlDesign(
                finalTop,
                new ReadOnlyDictionary<string, ClockDomain>(globalDomains),
                new ReadOnlyDictionary<RtlSignal, Value>(allComb),
                readOnlySync,
                Array.AsReadOnly(allMemories.ToArray()),
                Array.AsReadOnly(allInstances.ToArray()),
                Array.AsReadOnly(allFormals.ToArray()),
                Array.AsReadOnly(allSignals.ToArray()));
        }

        private RawFragment ElaborateNode(
            IElaboratable elaboratable,
            string name,
            IReadOnlyDictionary<string, string> domainMap,
            IReadOnlyDictionary<string, Value> resetControls,
            IReadOnlyDictionary<string, Value> enableControls)
        {
            // Peel off DomainRenamer / ResetInserter / EnableInserter wrappers cleanly.
            if (elaboratable is DomainRenamer renamer)
            {
                var merged = new Dictionary<string, string>(domainMap, StringComparer.Ordinal);
                foreach (var (from, to) in renamer.Map)
                {
                    string mappedTo = domainMap.TryGetValue(to, out var outer) ? outer : to;
                    merged[from] = mappedTo;
                }
                return ElaborateNode(renamer.Inner, name, merged, resetControls, enableControls);
            }

            if (elaboratable is ResetInserter resetInserter)
            {
                var merged = new Dictionary<string, Value>(resetControls, StringComparer.Ordinal);
                foreach (var (dom, ctrl) in resetInserter.Controls)
                {
                    string mappedDom = MapDomain(dom, domainMap);
                    merged[mappedDom] = merged.TryGetValue(mappedDom, out var existing)
                        ? (existing.Bool() | ctrl.Bool())
                        : ctrl.Bool();
                }
                return ElaborateNode(resetInserter.Inner, name, domainMap, merged, enableControls);
            }

            if (elaboratable is EnableInserter enableInserter)
            {
                var merged = new Dictionary<string, Value>(enableControls, StringComparer.Ordinal);
                foreach (var (dom, ctrl) in enableInserter.Controls)
                {
                    string mappedDom = MapDomain(dom, domainMap);
                    merged[mappedDom] = merged.TryGetValue(mappedDom, out var existing)
                        ? (existing.Bool() & ctrl.Bool())
                        : ctrl.Bool();
                }
                return ElaborateNode(enableInserter.Inner, name, domainMap, resetControls, merged);
            }

            var module = elaboratable.Elaborate(platform);
            var raw = new RawFragment(name);

            foreach (var d in module.Domains)
            {
                string mappedName = d.Local ? d.Name : MapDomain(d.Name, domainMap);
                var effectiveDomain = mappedName == d.Name
                    ? d
                    : new ClockDomain(mappedName, d.ClkEdge, d.Rst is null, d.AsyncReset, d.Local);
                raw.LocalDomains[effectiveDomain.Name] = effectiveDomain;
            }

            // 1. Collect all targets per domain in this module's statement tree and verify no single signal
            //    is assigned in two different domains within the same module.
            var targetDomains = new Dictionary<RtlSignal, string>();
            CollectStatementTargets(module.Statements, domainMap, targetDomains);

            // 2. Lower statement tree per domain with exact Amaranth semantics:
            //    - Comb defaults to target.InitBits (latch-free!)
            //    - Sync/clocked defaults to target (hold value!)
            //    - Last assignment wins in sequential order.
            var byDomain = targetDomains
                .GroupBy(kv => kv.Value, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList(), StringComparer.Ordinal);

            foreach (var (domain, targets) in byDomain)
            {
                var initialEnv = new Dictionary<RtlSignal, Value>();
                foreach (var sig in targets)
                {
                    initialEnv[sig] = domain == "comb"
                        ? Const.Of(sig.InitBits, sig.Shape)
                        : sig;
                }

                var lowered = LowerBlock(module.Statements, domain, domainMap, initialEnv);

                if (domain == "comb")
                {
                    foreach (var (sig, expr) in lowered)
                        raw.CombDrivers[sig] = RewriteDomainRefs(expr, domainMap).Resize(sig.Shape);
                }
                else
                {
                    raw.ReferencedDomains.Add(domain);
                    var dict = new Dictionary<RtlSignal, Value>();
                    foreach (var (sig, expr) in lowered)
                    {
                        var next = RewriteDomainRefs(expr, domainMap).Resize(sig.Shape);
                        if (enableControls.TryGetValue(domain, out var enCtrl))
                            next = Value.Mux(enCtrl, next, sig).Resize(sig.Shape);
                        if (!sig.ResetLess && resetControls.TryGetValue(domain, out var rstCtrl))
                            next = Value.Mux(rstCtrl, Const.Of(sig.InitBits, sig.Shape), next).Resize(sig.Shape);
                        dict[sig] = next;
                    }
                    raw.SyncDrivers[domain] = dict;
                }
            }

            // 3. Collect formal checks (path-conditioned if inside If/Switch!).
            CollectFormals(module.Statements, Const.Bit(true), domainMap, raw.FormalChecks, raw.ReferencedDomains);

            // 4. Lower memories (mapping port domains and applying EnableInserter to write/read enables).
            foreach (var mem in module.Memories)
            {
                var rPorts = new List<LoweredMemoryReadPort>();
                foreach (var rp in mem.ReadPorts)
                {
                    string mappedDom = rp.Domain == "comb" ? "comb" : MapDomain(rp.Domain, domainMap);
                    if (mappedDom != "comb") raw.ReferencedDomains.Add(mappedDom);
                    rPorts.Add(new LoweredMemoryReadPort(mem, mappedDom, rp.Addr, rp.Data, rp.En, rp.Transparent));
                }

                var wPorts = new List<LoweredMemoryWritePort>();
                foreach (var wp in mem.WritePorts)
                {
                    string mappedDom = MapDomain(wp.Domain, domainMap);
                    raw.ReferencedDomains.Add(mappedDom);
                    wPorts.Add(new LoweredMemoryWritePort(mem, mappedDom, wp.Addr, wp.Data, wp.En));
                }

                raw.Memories.Add(new LoweredMemory(mem.Name, mem.ElementShape, mem.Depth, mem.Init, rPorts, wPorts));
            }

            // 5. Blackbox instances.
            foreach (var inst in module.Instances)
            {
                var rewrittenPorts = inst.Ports
                    .Select(p => p with { Value = RewriteDomainRefs(p.Value, domainMap) })
                    .ToArray();
                raw.Instances.Add(new BlackboxInstance(inst.CellType, inst.Name, rewrittenPorts, inst.Parameters));
            }

            // 6. Recursively elaborate submodules.
            foreach (var (subName, child) in module.Submodules.Items)
            {
                var subRaw = ElaborateNode(child, $"{name}_{subName}", domainMap, resetControls, enableControls);
                raw.Subfragments.Add((subName, subRaw));
            }

            return raw;
        }

        private static string MapDomain(string domain, IReadOnlyDictionary<string, string> domainMap) =>
            domain == "comb" ? "comb" : (domainMap.TryGetValue(domain, out var mapped) ? mapped : domain);

        private static void CollectStatementTargets(
            IReadOnlyList<RtlStatement> statements,
            IReadOnlyDictionary<string, string> domainMap,
            Dictionary<RtlSignal, string> targetDomains)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case AssignStatement assign:
                        string dom = MapDomain(assign.Domain, domainMap);
                        if (targetDomains.TryGetValue(assign.Target, out var prev) && prev != dom)
                            throw new InvalidOperationException(
                                $"Signal '{assign.Target.Name}' cannot be driven in both domain '{prev}' and domain '{dom}'.");
                        targetDomains[assign.Target] = dom;
                        break;

                    case IfStatement ifStmt:
                        foreach (var b in ifStmt.Branches)
                            CollectStatementTargets(b.Body, domainMap, targetDomains);
                        CollectStatementTargets(ifStmt.ElseBody, domainMap, targetDomains);
                        break;

                    case SwitchStatement swStmt:
                        foreach (var c in swStmt.Cases)
                            CollectStatementTargets(c.Body, domainMap, targetDomains);
                        break;
                }
            }
        }

        private static Dictionary<RtlSignal, Value> LowerBlock(
            IReadOnlyList<RtlStatement> statements,
            string domain,
            IReadOnlyDictionary<string, string> domainMap,
            Dictionary<RtlSignal, Value> env)
        {
            var current = new Dictionary<RtlSignal, Value>(env);
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case AssignStatement assign when MapDomain(assign.Domain, domainMap) == domain:
                        current[assign.Target] = assign.Source.Resize(assign.Target.Shape);
                        break;

                    case IfStatement ifStmt:
                        current = LowerIf(ifStmt, domain, domainMap, current);
                        break;

                    case SwitchStatement swStmt:
                        current = LowerSwitch(swStmt, domain, domainMap, current);
                        break;
                }
            }
            return current;
        }

        private static Dictionary<RtlSignal, Value> LowerIf(
            IfStatement ifStmt,
            string domain,
            IReadOnlyDictionary<string, string> domainMap,
            Dictionary<RtlSignal, Value> incoming)
        {
            var branchEnvs = new List<(Value Cond, Dictionary<RtlSignal, Value> Env)>();
            foreach (var b in ifStmt.Branches)
                branchEnvs.Add((b.Condition.Bool(), LowerBlock(b.Body, domain, domainMap, incoming)));

            var elseEnv = LowerBlock(ifStmt.ElseBody, domain, domainMap, incoming);

            // Fold from bottom up: last branch / else is fallback, earlier branches take priority.
            var merged = new Dictionary<RtlSignal, Value>(elseEnv);
            for (int i = branchEnvs.Count - 1; i >= 0; i--)
            {
                var (cond, bEnv) = branchEnvs[i];
                foreach (var sig in incoming.Keys)
                {
                    var yes = bEnv[sig];
                    var no = merged[sig];
                    merged[sig] = ReferenceEquals(yes, no) ? yes : Value.Mux(cond, yes, no).Resize(sig.Shape);
                }
            }
            return merged;
        }

        private static Dictionary<RtlSignal, Value> LowerSwitch(
            SwitchStatement swStmt,
            string domain,
            IReadOnlyDictionary<string, string> domainMap,
            Dictionary<RtlSignal, Value> incoming)
        {
            // Find default case (if any) and ordered explicit cases.
            Dictionary<RtlSignal, Value>? defaultEnv = null;
            var explicitCases = new List<(Value Cond, Dictionary<RtlSignal, Value> Env)>();

            foreach (var c in swStmt.Cases)
            {
                var cEnv = LowerBlock(c.Body, domain, domainMap, incoming);
                if (c.Pattern is null)
                {
                    defaultEnv = cEnv;
                }
                else
                {
                    var matchCond = BuildPatternMatch(swStmt.Test, c.Pattern);
                    explicitCases.Add((matchCond, cEnv));
                }
            }

            var merged = new Dictionary<RtlSignal, Value>(defaultEnv ?? incoming);
            for (int i = explicitCases.Count - 1; i >= 0; i--)
            {
                var (cond, cEnv) = explicitCases[i];
                foreach (var sig in incoming.Keys)
                {
                    var yes = cEnv[sig];
                    var no = merged[sig];
                    merged[sig] = ReferenceEquals(yes, no) ? yes : Value.Mux(cond, yes, no).Resize(sig.Shape);
                }
            }
            return merged;
        }

        private static Value BuildPatternMatch(Value test, string pattern)
        {
            if (!pattern.StartsWith("b:", StringComparison.Ordinal))
            {
                var literal = BigInteger.Parse(pattern, CultureInfo.InvariantCulture);
                return test.Eq(Const.Of(literal, test.Shape));
            }

            var bits = pattern[2..];
            if (bits.Length != test.Width)
                throw new ArgumentException(
                    $"Switch pattern '{bits}' width ({bits.Length}) does not match test expression width ({test.Width}).");

            BigInteger mask = BigInteger.Zero;
            BigInteger expected = BigInteger.Zero;
            for (int i = 0; i < bits.Length; i++)
            {
                int bitPos = bits.Length - 1 - i;
                if (bits[i] == '1')
                {
                    mask |= BigInteger.One << bitPos;
                    expected |= BigInteger.One << bitPos;
                }
                else if (bits[i] == '0')
                {
                    mask |= BigInteger.One << bitPos;
                }
            }

            if (mask == BigInteger.Zero)
                return Const.Bit(true);

            var maskVal = Const.Unsigned(mask, test.Width);
            var expVal = Const.Unsigned(expected, test.Width);
            return (test.AsUnsigned() & maskVal).Eq(expVal);
        }

        private static void CollectFormals(
            IReadOnlyList<RtlStatement> statements,
            Value pathGuard,
            IReadOnlyDictionary<string, string> domainMap,
            List<FormalCheck> target,
            HashSet<string> referencedDomains)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case FormalStatement f:
                        string dom = MapDomain(f.Domain, domainMap);
                        if (dom != "comb") referencedDomains.Add(dom);
                        var cond = RewriteDomainRefs(f.Condition.Bool(), domainMap);
                        var guarded = f.Kind == FormalKind.Cover
                            ? (pathGuard & cond)
                            : (~pathGuard | cond);
                        target.Add(new FormalCheck(f.Kind, dom, guarded.Bool(), f.Message));
                        break;

                    case IfStatement ifStmt:
                        Value priorMissed = pathGuard;
                        foreach (var b in ifStmt.Branches)
                        {
                            var c = RewriteDomainRefs(b.Condition.Bool(), domainMap);
                            CollectFormals(b.Body, priorMissed & c, domainMap, target, referencedDomains);
                            priorMissed = priorMissed & ~c;
                        }
                        CollectFormals(ifStmt.ElseBody, priorMissed, domainMap, target, referencedDomains);
                        break;

                    case SwitchStatement swStmt:
                        Value unmatched = pathGuard;
                        foreach (var c in swStmt.Cases)
                        {
                            if (c.Pattern is null)
                            {
                                CollectFormals(c.Body, unmatched, domainMap, target, referencedDomains);
                            }
                            else
                            {
                                var match = RewriteDomainRefs(BuildPatternMatch(swStmt.Test, c.Pattern), domainMap);
                                CollectFormals(c.Body, unmatched & match, domainMap, target, referencedDomains);
                                unmatched = unmatched & ~match;
                            }
                        }
                        break;
                }
            }
        }

        private static Value RewriteDomainRefs(
            Value value,
            IReadOnlyDictionary<string, string> domainMap,
            Dictionary<Value, Value>? memo = null)
        {
            if (domainMap.Count == 0)
                return value;

            memo ??= new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
            if (memo.TryGetValue(value, out var cached))
                return cached;

            Value result;
            switch (value)
            {
                case ClockSignalValue c:
                {
                    var mapped = MapDomain(c.Domain, domainMap);
                    result = mapped == c.Domain ? value : new ClockSignalValue(mapped);
                    break;
                }
                case ResetSignalValue r:
                {
                    var mapped = MapDomain(r.Domain, domainMap);
                    result = mapped == r.Domain ? value : new ResetSignalValue(mapped);
                    break;
                }
                case SliceValue s:
                {
                    var ns = RewriteDomainRefs(s.Source, domainMap, memo);
                    result = ReferenceEquals(ns, s.Source) ? value : new SliceValue(ns, s.Start, s.Stop);
                    break;
                }
                case CastValue c:
                {
                    var ns = RewriteDomainRefs(c.Source, domainMap, memo);
                    result = ReferenceEquals(ns, c.Source) ? value : new CastValue(ns, c.Shape);
                    break;
                }
                case ResizeValue r:
                {
                    var ns = RewriteDomainRefs(r.Source, domainMap, memo);
                    result = ReferenceEquals(ns, r.Source) ? value : new ResizeValue(ns, r.Shape);
                    break;
                }
                case ConcatValue cat:
                {
                    bool changed = false;
                    var arr = new Value[cat.Parts.Count];
                    for (int i = 0; i < arr.Length; i++)
                    {
                        arr[i] = RewriteDomainRefs(cat.Parts[i], domainMap, memo);
                        if (!ReferenceEquals(arr[i], cat.Parts[i])) changed = true;
                    }
                    result = !changed ? value : new ConcatValue(arr);
                    break;
                }
                case ReplicateValue rep:
                {
                    var ns = RewriteDomainRefs(rep.Source, domainMap, memo);
                    result = ReferenceEquals(ns, rep.Source) ? value : new ReplicateValue(ns, rep.Count);
                    break;
                }
                case UnaryValue u:
                {
                    var no = RewriteDomainRefs(u.Operand, domainMap, memo);
                    result = ReferenceEquals(no, u.Operand) ? value : new UnaryValue(u.Op, no, u.Shape);
                    break;
                }
                case BinaryValue b:
                {
                    var nl = RewriteDomainRefs(b.Left, domainMap, memo);
                    var nr = RewriteDomainRefs(b.Right, domainMap, memo);
                    result = ReferenceEquals(nl, b.Left) && ReferenceEquals(nr, b.Right)
                        ? value
                        : new BinaryValue(b.Op, nl, nr, b.Shape);
                    break;
                }
                case MuxValue m:
                {
                    var nc = RewriteDomainRefs(m.Condition, domainMap, memo);
                    var nt = RewriteDomainRefs(m.WhenTrue, domainMap, memo);
                    var nf = RewriteDomainRefs(m.WhenFalse, domainMap, memo);
                    result = ReferenceEquals(nc, m.Condition) && ReferenceEquals(nt, m.WhenTrue) && ReferenceEquals(nf, m.WhenFalse)
                        ? value
                        : new MuxValue(nc, nt, nf, m.Shape);
                    break;
                }
                default:
                    result = value;
                    break;
            }

            memo[value] = result;
            return result;
        }

        private static void CollectAndResolveDomains(RawFragment frag, Dictionary<string, ClockDomain> inherited)
        {
            var effective = new Dictionary<string, ClockDomain>(inherited, StringComparer.Ordinal);
            foreach (var (dName, dom) in frag.LocalDomains)
            {
                effective[dName] = dom;
                if (!dom.Local && !inherited.ContainsKey(dName))
                    inherited[dName] = dom;
            }

            // Collect any ClockSignalValue/ResetSignalValue domain references in expressions.
            var scanned = new HashSet<Value>(ReferenceEqualityComparer.Instance);
            void ScanValueForDomains(Value v)
            {
                if (!scanned.Add(v)) return;
                switch (v)
                {
                    case ClockSignalValue c: frag.ReferencedDomains.Add(c.Domain); break;
                    case ResetSignalValue r: frag.ReferencedDomains.Add(r.Domain); break;
                    case SliceValue s: ScanValueForDomains(s.Source); break;
                    case CastValue c: ScanValueForDomains(c.Source); break;
                    case ResizeValue r: ScanValueForDomains(r.Source); break;
                    case ConcatValue cat: foreach (var p in cat.Parts) ScanValueForDomains(p); break;
                    case ReplicateValue rep: ScanValueForDomains(rep.Source); break;
                    case UnaryValue u: ScanValueForDomains(u.Operand); break;
                    case BinaryValue b: ScanValueForDomains(b.Left); ScanValueForDomains(b.Right); break;
                    case MuxValue m: ScanValueForDomains(m.Condition); ScanValueForDomains(m.WhenTrue); ScanValueForDomains(m.WhenFalse); break;
                }
            }

            foreach (var expr in frag.CombDrivers.Values) ScanValueForDomains(expr);
            foreach (var domDict in frag.SyncDrivers.Values)
                foreach (var expr in domDict.Values) ScanValueForDomains(expr);
            foreach (var inst in frag.Instances)
                foreach (var p in inst.Ports) ScanValueForDomains(p.Value);
            foreach (var f in frag.FormalChecks) ScanValueForDomains(f.Condition);

            // Auto-create implicit domains (like "sync") in the inherited table if referenced.
            foreach (var domName in frag.ReferencedDomains)
            {
                if (!effective.ContainsKey(domName))
                {
                    var implicitDom = new ClockDomain(domName);
                    effective[domName] = implicitDom;
                    inherited[domName] = implicitDom;
                }
            }

            foreach (var (dName, dom) in effective)
                frag.ResolvedDomains[dName] = dom;

            foreach (var (_, child) in frag.Subfragments)
            {
                CollectAndResolveDomains(child, effective);
                foreach (var (dName, dom) in child.ResolvedDomains)
                {
                    if (!dom.Local && !frag.ResolvedDomains.ContainsKey(dName))
                    {
                        frag.ResolvedDomains[dName] = dom;
                        inherited.TryAdd(dName, dom);
                    }
                }
            }
        }

        private static void ResolveDomainSignals(RawFragment frag)
        {
            var memo = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
            Value Resolve(Value v)
            {
                if (memo.TryGetValue(v, out var cached))
                    return cached;

                Value result;
                switch (v)
                {
                    case ClockSignalValue c:
                        result = frag.ResolvedDomains[c.Domain].Clk;
                        break;
                    case ResetSignalValue r:
                        result = frag.ResolvedDomains[r.Domain].Rst
                            ?? throw new InvalidOperationException($"Clock domain '{r.Domain}' is reset-less and has no ResetSignal.");
                        break;
                    case SliceValue s:
                    {
                        var ns = Resolve(s.Source);
                        result = ReferenceEquals(ns, s.Source) ? v : new SliceValue(ns, s.Start, s.Stop);
                        break;
                    }
                    case CastValue c:
                    {
                        var ns = Resolve(c.Source);
                        result = ReferenceEquals(ns, c.Source) ? v : new CastValue(ns, c.Shape);
                        break;
                    }
                    case ResizeValue r:
                    {
                        var ns = Resolve(r.Source);
                        result = ReferenceEquals(ns, r.Source) ? v : new ResizeValue(ns, r.Shape);
                        break;
                    }
                    case ConcatValue cat:
                    {
                        bool changed = false;
                        var arr = new Value[cat.Parts.Count];
                        for (int i = 0; i < arr.Length; i++)
                        {
                            arr[i] = Resolve(cat.Parts[i]);
                            if (!ReferenceEquals(arr[i], cat.Parts[i])) changed = true;
                        }
                        result = !changed ? v : new ConcatValue(arr);
                        break;
                    }
                    case ReplicateValue rep:
                    {
                        var ns = Resolve(rep.Source);
                        result = ReferenceEquals(ns, rep.Source) ? v : new ReplicateValue(ns, rep.Count);
                        break;
                    }
                    case UnaryValue u:
                    {
                        var no = Resolve(u.Operand);
                        result = ReferenceEquals(no, u.Operand) ? v : new UnaryValue(u.Op, no, u.Shape);
                        break;
                    }
                    case BinaryValue b:
                    {
                        var nl = Resolve(b.Left);
                        var nr = Resolve(b.Right);
                        result = ReferenceEquals(nl, b.Left) && ReferenceEquals(nr, b.Right)
                            ? v
                            : new BinaryValue(b.Op, nl, nr, b.Shape);
                        break;
                    }
                    case MuxValue m:
                    {
                        var nc = Resolve(m.Condition);
                        var nt = Resolve(m.WhenTrue);
                        var nf = Resolve(m.WhenFalse);
                        result = ReferenceEquals(nc, m.Condition) && ReferenceEquals(nt, m.WhenTrue) && ReferenceEquals(nf, m.WhenFalse)
                            ? v
                            : new MuxValue(nc, nt, nf, m.Shape);
                        break;
                    }
                    default:
                        result = v;
                        break;
                }

                memo[v] = result;
                return result;
            }

            foreach (var key in frag.CombDrivers.Keys.ToArray())
                frag.CombDrivers[key] = Resolve(frag.CombDrivers[key]);
            foreach (var domDict in frag.SyncDrivers.Values)
                foreach (var key in domDict.Keys.ToArray())
                    domDict[key] = Resolve(domDict[key]);
            for (int i = 0; i < frag.Instances.Count; i++)
            {
                var inst = frag.Instances[i];
                frag.Instances[i] = new BlackboxInstance(
                    inst.CellType,
                    inst.Name,
                    inst.Ports.Select(p => p with { Value = Resolve(p.Value) }),
                    inst.Parameters);
            }
            for (int i = 0; i < frag.FormalChecks.Count; i++)
                frag.FormalChecks[i] = frag.FormalChecks[i] with { Condition = Resolve(frag.FormalChecks[i].Condition) };

            foreach (var (_, child) in frag.Subfragments)
                ResolveDomainSignals(child);
        }

        private static void CollectGlobalAndValidateOwnership(
            RawFragment frag,
            Dictionary<RtlSignal, string> ownerMap,
            Dictionary<RtlSignal, Value> allComb,
            Dictionary<string, Dictionary<RtlSignal, Value>> allSync,
            List<LoweredMemory> allMemories,
            List<BlackboxInstance> allInstances,
            List<FormalCheck> allFormals,
            Action<RtlSignal> registerSignal)
        {
            void ClaimDriver(RtlSignal target, string ownerDescription)
            {
                if (ownerMap.TryGetValue(target, out var existing))
                    throw new InvalidOperationException(
                        $"Signal '{target.Name}' has multiple drivers: '{existing}' and '{ownerDescription}'.");
                ownerMap[target] = ownerDescription;
                frag.DrivenHere.Add(target);
                registerSignal(target);
            }

            var readVisited = new HashSet<Value>(ReferenceEqualityComparer.Instance);
            void ScanReads(Value v)
            {
                if (!readVisited.Add(v)) return;
                switch (v)
                {
                    case RtlSignal s:
                        frag.ReadHere.Add(s);
                        registerSignal(s);
                        break;
                    case SliceValue sl: ScanReads(sl.Source); break;
                    case CastValue c: ScanReads(c.Source); break;
                    case ResizeValue r: ScanReads(r.Source); break;
                    case ConcatValue cat: foreach (var p in cat.Parts) ScanReads(p); break;
                    case ReplicateValue rep: ScanReads(rep.Source); break;
                    case UnaryValue u: ScanReads(u.Operand); break;
                    case BinaryValue b: ScanReads(b.Left); ScanReads(b.Right); break;
                    case MuxValue m: ScanReads(m.Condition); ScanReads(m.WhenTrue); ScanReads(m.WhenFalse); break;
                }
            }

            foreach (var (sig, expr) in frag.CombDrivers)
            {
                ClaimDriver(sig, $"{frag.Name}:comb");
                allComb[sig] = expr;
                ScanReads(expr);
            }

            foreach (var (dom, dict) in frag.SyncDrivers)
            {
                if (!allSync.TryGetValue(dom, out var globalDict))
                {
                    globalDict = new Dictionary<RtlSignal, Value>();
                    allSync[dom] = globalDict;
                }
                foreach (var (sig, expr) in dict)
                {
                    ClaimDriver(sig, $"{frag.Name}:{dom}");
                    globalDict[sig] = expr;
                    ScanReads(expr);
                }
            }

            foreach (var mem in frag.Memories)
            {
                allMemories.Add(mem);
                foreach (var rp in mem.ReadPorts)
                {
                    ClaimDriver(rp.Data, $"{frag.Name}:mem({mem.Name}).read({rp.Domain})");
                    frag.ReadHere.Add(rp.Addr); registerSignal(rp.Addr);
                    if (rp.Domain != "comb") { frag.ReadHere.Add(rp.En); registerSignal(rp.En); }
                }
                foreach (var wp in mem.WritePorts)
                {
                    frag.ReadHere.Add(wp.Addr); registerSignal(wp.Addr);
                    frag.ReadHere.Add(wp.Data); registerSignal(wp.Data);
                    frag.ReadHere.Add(wp.En); registerSignal(wp.En);
                }
            }

            foreach (var inst in frag.Instances)
            {
                allInstances.Add(inst);
                foreach (var p in inst.Ports)
                {
                    if (p.Direction == InstancePortDirection.Output)
                        ClaimDriver((RtlSignal)p.Value, $"{frag.Name}:instance({inst.Name}).{p.PortName}");
                    else
                        ScanReads(p.Value);
                }
            }

            foreach (var f in frag.FormalChecks)
            {
                allFormals.Add(f);
                ScanReads(f.Condition);
            }

            foreach (var (_, child) in frag.Subfragments)
                CollectGlobalAndValidateOwnership(child, ownerMap, allComb, allSync, allMemories, allInstances, allFormals, registerSignal);
        }

        private static void ValidateNoCombinationalCycles(
            Dictionary<RtlSignal, Value> allComb,
            List<LoweredMemory> allMemories)
        {
            var combDeps = new Dictionary<RtlSignal, HashSet<RtlSignal>>();

            void CollectSignals(Value v, HashSet<RtlSignal> set, HashSet<Value> visited)
            {
                if (!visited.Add(v)) return;
                switch (v)
                {
                    case RtlSignal s: set.Add(s); break;
                    case SliceValue sl: CollectSignals(sl.Source, set, visited); break;
                    case CastValue c: CollectSignals(c.Source, set, visited); break;
                    case ResizeValue r: CollectSignals(r.Source, set, visited); break;
                    case ConcatValue cat: foreach (var p in cat.Parts) CollectSignals(p, set, visited); break;
                    case ReplicateValue rep: CollectSignals(rep.Source, set, visited); break;
                    case UnaryValue u: CollectSignals(u.Operand, set, visited); break;
                    case BinaryValue b: CollectSignals(b.Left, set, visited); CollectSignals(b.Right, set, visited); break;
                    case MuxValue m: CollectSignals(m.Condition, set, visited); CollectSignals(m.WhenTrue, set, visited); CollectSignals(m.WhenFalse, set, visited); break;
                }
            }

            foreach (var (sig, expr) in allComb)
            {
                var deps = new HashSet<RtlSignal>();
                CollectSignals(expr, deps, new HashSet<Value>(ReferenceEqualityComparer.Instance));
                combDeps[sig] = deps;
            }

            foreach (var mem in allMemories)
            {
                foreach (var rp in mem.ReadPorts.Where(p => p.Domain == "comb"))
                    combDeps[rp.Data] = new HashSet<RtlSignal> { rp.Addr };
            }

            // 0 = unvisited, 1 = visiting, 2 = visited.
            var state = new Dictionary<RtlSignal, int>();
            var stack = new List<RtlSignal>();

            void Dfs(RtlSignal sig)
            {
                state[sig] = 1;
                stack.Add(sig);
                if (combDeps.TryGetValue(sig, out var deps))
                {
                    foreach (var dep in deps)
                    {
                        if (!combDeps.ContainsKey(dep)) continue;
                        int st = state.GetValueOrDefault(dep);
                        if (st == 1)
                        {
                            int idx = stack.IndexOf(dep);
                            var cycle = string.Join(" -> ", stack.Skip(idx).Append(dep).Select(s => s.Name));
                            throw new InvalidOperationException($"Combinational cycle detected: {cycle}.");
                        }
                        if (st == 0) Dfs(dep);
                    }
                }
                stack.RemoveAt(stack.Count - 1);
                state[sig] = 2;
            }

            foreach (var sig in combDeps.Keys)
                if (state.GetValueOrDefault(sig) == 0)
                    Dfs(sig);
        }

        private static List<FragmentPort> DetermineTopPorts(
            IElaboratable top,
            IReadOnlyList<RtlSignal>? explicitPorts,
            RawFragment rawTop,
            Dictionary<RtlSignal, string> ownerMap,
            Action<RtlSignal> registerSignal)
        {
            var result = new List<FragmentPort>();
            var seen = new HashSet<RtlSignal>();

            if (explicitPorts is not null)
            {
                foreach (var sig in explicitPorts)
                {
                    if (!seen.Add(sig)) continue;
                    registerSignal(sig);
                    var dir = ownerMap.ContainsKey(sig) ? PortDirection.Out : PortDirection.In;
                    result.Add(new FragmentPort(sig, dir));
                }
                return result;
            }

            var inner = UnwrapElaboratable(top);
            if (inner is Component comp)
            {
                foreach (var (_, (dir, sig)) in comp.Ports.LeafPorts)
                {
                    if (!seen.Add(sig)) continue;
                    registerSignal(sig);
                    result.Add(new FragmentPort(sig, dir));
                }
            }

            // Also expose any undriven signals referenced anywhere in the design (e.g., non-Component top inputs).
            var allRead = new HashSet<RtlSignal>();
            CollectSubtreeReads(rawTop, allRead);
            var clockResetSignals = rawTop.ResolvedDomains.Values
                .SelectMany(d => d.Rst is null ? new[] { d.Clk } : new[] { d.Clk, d.Rst })
                .ToHashSet();

            foreach (var sig in allRead)
            {
                if (clockResetSignals.Contains(sig)) continue;
                if (!ownerMap.ContainsKey(sig) && seen.Add(sig))
                    result.Add(new FragmentPort(sig, PortDirection.In));
            }

            return result;
        }

        private static IElaboratable UnwrapElaboratable(IElaboratable e) => e switch
        {
            DomainRenamer r => UnwrapElaboratable(r.Inner),
            ResetInserter r => UnwrapElaboratable(r.Inner),
            EnableInserter r => UnwrapElaboratable(r.Inner),
            _ => e
        };

        private static void CollectSubtreeReads(RawFragment frag, HashSet<RtlSignal> reads)
        {
            foreach (var s in frag.ReadHere) reads.Add(s);
            foreach (var (_, child) in frag.Subfragments) CollectSubtreeReads(child, reads);
        }

        private static void CollectSubtreeDriven(RawFragment frag, HashSet<RtlSignal> driven)
        {
            foreach (var s in frag.DrivenHere) driven.Add(s);
            foreach (var (_, child) in frag.Subfragments) CollectSubtreeDriven(child, driven);
        }

        private static void CollectSubtreeFragments(RawFragment frag, HashSet<RawFragment> set)
        {
            set.Add(frag);
            foreach (var (_, child) in frag.Subfragments) CollectSubtreeFragments(child, set);
        }

        private static Fragment BuildFinalFragment(
            RawFragment raw,
            bool isTop,
            List<FragmentPort>? explicitTopPorts,
            Dictionary<RtlSignal, HashSet<RawFragment>> signalFragments)
        {
            var children = new List<(string InstanceName, Fragment Child)>();
            var childPortSignals = new HashSet<RtlSignal>();

            foreach (var (instName, childRaw) in raw.Subfragments)
            {
                var childFrag = BuildFinalFragment(childRaw, isTop: false, explicitTopPorts: null, signalFragments);
                children.Add((instName, childFrag));
                foreach (var cp in childFrag.Ports)
                    childPortSignals.Add(cp.Signal);
            }

            var subtreeFragments = new HashSet<RawFragment>();
            CollectSubtreeFragments(raw, subtreeFragments);

            var subtreeDriven = new HashSet<RtlSignal>();
            var subtreeRead = new HashSet<RtlSignal>();
            CollectSubtreeDriven(raw, subtreeDriven);
            CollectSubtreeReads(raw, subtreeRead);

            var domainClockResetSignals = raw.ResolvedDomains.Values
                .SelectMany(d => d.Rst is null ? new[] { d.Clk } : new[] { d.Clk, d.Rst })
                .ToHashSet();

            List<FragmentPort> ports;
            if (isTop && explicitTopPorts is not null)
            {
                ports = explicitTopPorts;
            }
            else
            {
                ports = new List<FragmentPort>();
                var added = new HashSet<RtlSignal>();
                // Any signal read in this subtree that is NOT driven in this subtree is an input port.
                foreach (var sig in subtreeRead)
                {
                    if (domainClockResetSignals.Contains(sig)) continue;
                    if (!subtreeDriven.Contains(sig) && added.Add(sig))
                        ports.Add(new FragmentPort(sig, PortDirection.In));
                }
                // Expose driven signals only if referenced outside this subtree (keeps internal registers private).
                foreach (var sig in subtreeDriven)
                {
                    if (domainClockResetSignals.Contains(sig)) continue;
                    bool usedOutside = signalFragments.TryGetValue(sig, out var users)
                        && users.Any(u => !subtreeFragments.Contains(u));
                    if (usedOutside && added.Add(sig))
                        ports.Add(new FragmentPort(sig, PortDirection.Out));
                }
            }

            var localSignals = new HashSet<RtlSignal>();
            foreach (var p in ports) localSignals.Add(p.Signal);
            foreach (var s in raw.DrivenHere) localSignals.Add(s);
            foreach (var s in raw.ReadHere) localSignals.Add(s);
            foreach (var s in childPortSignals) localSignals.Add(s);

            var syncReadOnly = new ReadOnlyDictionary<string, IReadOnlyDictionary<RtlSignal, Value>>(
                raw.SyncDrivers.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyDictionary<RtlSignal, Value>)new ReadOnlyDictionary<RtlSignal, Value>(kv.Value),
                    StringComparer.Ordinal));

            return new Fragment(
                raw.Name,
                Array.AsReadOnly(ports.ToArray()),
                new ReadOnlyDictionary<string, ClockDomain>(raw.ResolvedDomains),
                new ReadOnlyDictionary<RtlSignal, Value>(raw.CombDrivers),
                syncReadOnly,
                Array.AsReadOnly(raw.Memories.ToArray()),
                Array.AsReadOnly(raw.Instances.ToArray()),
                Array.AsReadOnly(raw.FormalChecks.ToArray()),
                Array.AsReadOnly(children.ToArray()),
                Array.AsReadOnly(localSignals.ToArray()));
        }
    }
}
