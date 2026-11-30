using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.RegularExpressions;

namespace SharpHDL.Core.Rtl;

/// <summary>Optional target platform metadata passed to <see cref="IElaboratable.Elaborate"/>.</summary>
public interface IPlatform
{
    string Name { get; }
}

/// <summary>Amaranth-style elaboratable hardware block.</summary>
public interface IElaboratable
{
    RtlModule Elaborate(IPlatform? platform);
}

public enum FormalKind
{
    Assert,
    Assume,
    Cover
}

public sealed record FormalCheck(FormalKind Kind, string Domain, Value Condition, string? Message);

public enum InstancePortDirection
{
    Input,
    Output,
    InOut
}

public sealed record InstancePortBinding(string PortName, InstancePortDirection Direction, Value Value);

/// <summary>
/// Blackbox vendor/Verilog primitive instance (Amaranth's <c>Instance("SB_PLL40_CORE", ...)</c>).
/// </summary>
public sealed class BlackboxInstance
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public string CellType { get; }
    public string Name { get; }
    public IReadOnlyDictionary<string, object> Parameters { get; }
    public IReadOnlyList<InstancePortBinding> Ports { get; }

    public BlackboxInstance(
        string cellType,
        string name,
        IEnumerable<InstancePortBinding> ports,
        IReadOnlyDictionary<string, object>? parameters = null)
    {
        if (string.IsNullOrWhiteSpace(cellType) || !ValidId.IsMatch(cellType))
            throw new ArgumentException($"Invalid blackbox cell type '{cellType}'.", nameof(cellType));
        if (string.IsNullOrWhiteSpace(name) || !ValidId.IsMatch(name))
            throw new ArgumentException($"Invalid blackbox instance name '{name}'.", nameof(name));
        ArgumentNullException.ThrowIfNull(ports);

        var portList = ports.ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in portList)
        {
            if (string.IsNullOrWhiteSpace(p.PortName) || !ValidId.IsMatch(p.PortName))
                throw new ArgumentException($"Invalid port name '{p.PortName}'.");
            if (!seen.Add(p.PortName))
                throw new ArgumentException($"Duplicate port binding '{p.PortName}' on instance '{name}'.");
            if (p.Direction is InstancePortDirection.Output or InstancePortDirection.InOut && p.Value is not RtlSignal)
                throw new ArgumentException($"Output/InOut port '{p.PortName}' must bind to an RtlSignal.");
        }

        CellType = cellType;
        Name = name;
        Ports = Array.AsReadOnly(portList);
        Parameters = parameters is null
            ? new ReadOnlyDictionary<string, object>(new Dictionary<string, object>(StringComparer.Ordinal))
            : new ReadOnlyDictionary<string, object>(new Dictionary<string, object>(parameters, StringComparer.Ordinal));
    }
}

internal abstract record RtlStatement;

internal sealed record AssignStatement(string Domain, RtlSignal Target, Value Source) : RtlStatement;

internal sealed record IfBranch(Value Condition, IReadOnlyList<RtlStatement> Body);

internal sealed record IfStatement(IReadOnlyList<IfBranch> Branches, IReadOnlyList<RtlStatement> ElseBody) : RtlStatement;

internal sealed record SwitchCase(string? Pattern, IReadOnlyList<RtlStatement> Body);

internal sealed record SwitchStatement(Value Test, IReadOnlyList<SwitchCase> Cases) : RtlStatement;

internal sealed record FormalStatement(FormalKind Kind, string Domain, Value Condition, string? Message) : RtlStatement;

/// <summary>Domain assignment target (<c>m.Comb</c>, <c>m.Sync</c>, or <c>m.Domain("usb")</c>).</summary>
public sealed class DomainAssigner
{
    private readonly RtlModule module;
    public string DomainName { get; }

    internal DomainAssigner(RtlModule module, string domainName)
    {
        this.module = module;
        DomainName = domainName;
    }

    /// <summary>Assign <paramref name="source"/> to <paramref name="target"/> in this domain (last assignment wins).</summary>
    public void Assign(
        RtlSignal target,
        Value source,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        if (!string.IsNullOrEmpty(callerFile) && callerLine > 0)
            target.DriverOrigin = new SourceOrigin(callerFile, callerLine);
        module.EmitStatement(new AssignStatement(DomainName, target, source));
    }

    /// <summary>Alias for <see cref="Assign"/> emphasizing combinational drive.</summary>
    public void Drive(
        RtlSignal target,
        Value source,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        Assign(target, source, callerFile, callerLine);

    /// <summary>Alias for <see cref="Assign"/> emphasizing synchronous next-state update.</summary>
    public void Next(
        RtlSignal target,
        Value source,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        Assign(target, source, callerFile, callerLine);

    public void Assert(
        Value condition,
        string? message = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        var msg = message;
        if (string.IsNullOrWhiteSpace(msg) && !string.IsNullOrEmpty(callerFile) && callerLine > 0)
            msg = $"{Path.GetFileName(callerFile)}:{callerLine}";
        module.EmitStatement(new FormalStatement(FormalKind.Assert, DomainName, condition, msg));
    }

    public void Assume(
        Value condition,
        string? message = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        module.EmitStatement(new FormalStatement(FormalKind.Assume, DomainName, condition, message));

    public void Cover(
        Value condition,
        string? message = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0) =>
        module.EmitStatement(new FormalStatement(FormalKind.Cover, DomainName, condition, message));
}

/// <summary>Fluent chain returned by <see cref="RtlModule.If"/> for attaching <c>Elif</c> and <c>Else</c> clauses.</summary>
public sealed class IfChain
{
    private readonly RtlModule module;
    private readonly List<IfBranch> branches;
    private List<RtlStatement>? elseBody;

    internal IfChain(RtlModule module, List<IfBranch> branches, IfStatement statement)
    {
        this.module = module;
        this.branches = branches;
        Statement = statement;
    }

    internal IfStatement Statement { get; private set; }

    public IfChain Elif(Value condition, Action body)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(body);
        if (elseBody is not null)
            throw new InvalidOperationException("Cannot add Elif after Else.");
        var stmts = module.CaptureBlock(body);
        branches.Add(new IfBranch(condition, stmts));
        Statement = new IfStatement(branches.ToArray(), Array.Empty<RtlStatement>());
        module.ReplaceLastStatement(Statement);
        return this;
    }

    public void Else(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (elseBody is not null)
            throw new InvalidOperationException("Else clause was already attached.");
        elseBody = module.CaptureBlock(body);
        Statement = new IfStatement(branches.ToArray(), elseBody.ToArray());
        module.ReplaceLastStatement(Statement);
    }
}

/// <summary>Builder for <see cref="RtlModule.Switch"/> supporting bit values and wildcard patterns like <c>"10--"</c>.</summary>
public sealed class SwitchBuilder
{
    private readonly RtlModule module;
    internal List<SwitchCase> Cases { get; } = new();

    internal SwitchBuilder(RtlModule module) => this.module = module;

    /// <summary>Match an exact integer literal.</summary>
    public void Case(BigInteger value, Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        Cases.Add(new SwitchCase(value.ToString(System.Globalization.CultureInfo.InvariantCulture), module.CaptureBlock(body)));
    }

    /// <summary>
    /// Match a bit pattern string using <c>'0'</c>, <c>'1'</c>, <c>'-'</c> (don't-care), and optional <c>'_'</c> separators,
    /// MSB-first (matching Amaranth's <c>m.Case("10--")</c>).
    /// </summary>
    public void Case(string pattern, Action body)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(body);
        var clean = pattern.Replace("_", "", StringComparison.Ordinal).Trim();
        if (clean.Length == 0 || clean.Any(c => c is not ('0' or '1' or '-')))
            throw new ArgumentException($"Invalid Switch bit pattern '{pattern}'. Use '0', '1', '-' and optional '_'.", nameof(pattern));
        Cases.Add(new SwitchCase("b:" + clean, module.CaptureBlock(body)));
    }

    public void Default(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        Cases.Add(new SwitchCase(null, module.CaptureBlock(body)));
    }
}

/// <summary>
/// Declarative FSM builder modeled after Amaranth's <c>with m.FSM()</c>.
/// Automatically creates the state register, assigns binary encodings, and defaults to holding state.
/// </summary>
public sealed class FsmBuilder
{
    private readonly RtlModule module;
    private readonly string domain;
    private readonly List<(string Name, Action Body)> states = new();
    private readonly Dictionary<string, int> stateIndices = new(StringComparer.Ordinal);
    private string? activeStateName;

    public string Name { get; }
    public RtlSignal StateSignal { get; private set; } = null!;

    /// <summary>Assign inside a state body to transition on the next active clock edge.</summary>
    public string Next
    {
        set
        {
            if (activeStateName is null)
                throw new InvalidOperationException("Fsm.Next can only be assigned inside an FSM State body.");
            if (!stateIndices.TryGetValue(value, out int targetIdx))
                throw new ArgumentException($"Unknown FSM target state '{value}' in FSM '{Name}'.", nameof(value));
            module.Domain(domain).Next(StateSignal, Const.Unsigned(targetIdx, StateSignal.Width));
        }
    }

    internal FsmBuilder(RtlModule module, string name, string domain)
    {
        this.module = module;
        Name = name;
        this.domain = domain;
    }

    public void State(string stateName, Action body)
    {
        if (string.IsNullOrWhiteSpace(stateName))
            throw new ArgumentException("FSM state name must not be empty.", nameof(stateName));
        ArgumentNullException.ThrowIfNull(body);
        if (stateIndices.ContainsKey(stateName))
            throw new ArgumentException($"Duplicate FSM state '{stateName}' in FSM '{Name}'.", nameof(stateName));
        stateIndices.Add(stateName, states.Count);
        states.Add((stateName, body));
    }

    /// <summary>1-bit expression that is high while the FSM is in <paramref name="stateName"/>.</summary>
    public Value Ongoing(string stateName)
    {
        if (!stateIndices.TryGetValue(stateName, out int idx))
            throw new ArgumentException($"Unknown FSM state '{stateName}' in FSM '{Name}'.", nameof(stateName));
        return StateSignal.Eq(idx);
    }

    internal void Lower(string? resetState)
    {
        if (states.Count == 0)
            throw new InvalidOperationException($"FSM '{Name}' must declare at least one state.");
        int resetIdx = 0;
        if (resetState is not null && !stateIndices.TryGetValue(resetState, out resetIdx))
            throw new ArgumentException($"Reset state '{resetState}' does not exist in FSM '{Name}'.");

        int width = states.Count == 1 ? 1 : (int)((BigInteger)(states.Count - 1)).GetBitLength();
        StateSignal = RtlSignal.Unsigned(width, $"{Name}_state", init: resetIdx);

        module.Switch(StateSignal, sw =>
        {
            for (int i = 0; i < states.Count; i++)
            {
                var (stateName, body) = states[i];
                sw.Case(i, () =>
                {
                    activeStateName = stateName;
                    try { body(); }
                    finally { activeStateName = null; }
                });
            }
        });
    }
}

/// <summary>Submodule registry supporting named and anonymous child elaboratables.</summary>
public sealed class SubmoduleCollection
{
    private readonly List<(string Name, IElaboratable Child)> items = new();
    private readonly HashSet<string> names = new(StringComparer.Ordinal);
    private int anonCounter;

    public IReadOnlyList<(string Name, IElaboratable Child)> Items => items;

    public IElaboratable this[string name]
    {
        set => Add(name, value);
    }

    public void Add(string name, IElaboratable child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Submodule name must not be empty.", nameof(name));
        if (!names.Add(name))
            throw new ArgumentException($"Duplicate submodule name '{name}'.", nameof(name));
        items.Add((name, child));
    }

    public void Add(IElaboratable child)
    {
        ArgumentNullException.ThrowIfNull(child);
        string name;
        do { name = $"sub_{++anonCounter}"; } while (!names.Add(name));
        items.Add((name, child));
    }
}

/// <summary>
/// Declarative RTL module builder modeled directly after Amaranth's <c>Module</c>.
/// Supports <c>Comb</c>, <c>Sync</c>, arbitrary named clock domains, <c>If</c>/<c>Elif</c>/<c>Else</c>,
/// <c>Switch</c>/<c>Case</c>, <c>Fsm</c>, <c>Submodules</c>, <c>Domains</c>, <c>Memories</c>, and blackbox <c>Instances</c>.
/// </summary>
public sealed class RtlModule
{
    private readonly Stack<List<RtlStatement>> statementStack = new();
    private readonly List<RtlStatement> rootStatements = new();
    private readonly Dictionary<string, DomainAssigner> domainAssigners = new(StringComparer.Ordinal);
    private readonly List<ClockDomain> domains = new();
    private readonly List<BlackboxInstance> instances = new();
    private readonly List<RtlMemory> memories = new();

    public DomainAssigner Comb { get; }
    public DomainAssigner Sync { get; }
    public SubmoduleCollection Submodules { get; } = new();
    public IReadOnlyList<ClockDomain> Domains => domains;
    public IReadOnlyList<BlackboxInstance> Instances => instances;
    public IReadOnlyList<RtlMemory> Memories => memories;
    internal IReadOnlyList<RtlStatement> Statements => rootStatements;

    public RtlModule()
    {
        statementStack.Push(rootStatements);
        Comb = Domain("comb");
        Sync = Domain("sync");
    }

    public DomainAssigner Domain(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Domain name must not be empty.", nameof(name));
        if (!domainAssigners.TryGetValue(name, out var assigner))
        {
            assigner = new DomainAssigner(this, name);
            domainAssigners[name] = assigner;
        }
        return assigner;
    }

    /// <summary>
    /// Returns a compile-time domain-checked <see cref="DomainScope{TDomain}"/> whose <c>Next</c>/<c>Drive</c>
    /// calls only accept <see cref="DomainSignal{TDomain}"/> and <see cref="DomainValue{TDomain}"/> in <typeparamref name="TDomain"/>.
    /// </summary>
    public DomainScope<TDomain> TypedDomain<TDomain>(string? domainName = null)
        where TDomain : struct, IClockDomainTag =>
        new(this, domainName ?? TDomain.DefaultName);

    public void AddDomain(ClockDomain domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        if (domains.Any(d => d.Name == domain.Name))
            throw new ArgumentException($"Clock domain '{domain.Name}' is already declared in this module.");
        domains.Add(domain);
    }

    public void AddInstance(BlackboxInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (instances.Any(i => i.Name == instance.Name))
            throw new ArgumentException($"Blackbox instance '{instance.Name}' is already declared in this module.");
        instances.Add(instance);
    }

    public void AddMemory(RtlMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (memories.Any(m => m.Name == memory.Name))
            throw new ArgumentException($"Memory '{memory.Name}' is already declared in this module.");
        memories.Add(memory);
    }

    public IfChain If(Value condition, Action body)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(body);
        var stmts = CaptureBlock(body);
        var branches = new List<IfBranch> { new(condition, stmts) };
        var ifStmt = new IfStatement(branches.ToArray(), Array.Empty<RtlStatement>());
        EmitStatement(ifStmt);
        return new IfChain(this, branches, ifStmt);
    }

    public void Switch(Value test, Action<SwitchBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(test);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new SwitchBuilder(this);
        configure(builder);
        EmitStatement(new SwitchStatement(test, builder.Cases.ToArray()));
    }

    public FsmBuilder Fsm(string name, Action<FsmBuilder> configure, string domain = "sync", string? resetState = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("FSM name must not be empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(configure);
        var fsm = new FsmBuilder(this, name, domain);
        configure(fsm);
        fsm.Lower(resetState);
        return fsm;
    }

    internal void EmitStatement(RtlStatement statement) => statementStack.Peek().Add(statement);

    internal void ReplaceLastStatement(RtlStatement statement)
    {
        var list = statementStack.Peek();
        list[^1] = statement;
    }

    internal List<RtlStatement> CaptureBlock(Action body)
    {
        var block = new List<RtlStatement>();
        statementStack.Push(block);
        try { body(); }
        finally { statementStack.Pop(); }
        return block;
    }
}
