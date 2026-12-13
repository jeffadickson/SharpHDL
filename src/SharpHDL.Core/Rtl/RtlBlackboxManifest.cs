using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpHDL.Core.Rtl;

public sealed record BlackboxPortSpec(string Name, InstancePortDirection Direction, int Width);

public sealed record BlackboxCommonSignals(
    string? Clock = "ap_clk",
    string? Reset = "ap_rst",
    string? ClockEnable = null,
    string? Start = null,
    string? Done = null,
    string? Idle = null,
    string? Ready = null);

/// <summary>
/// Declarative RTL blackbox manifest (<c>syn.blackbox</c>, <c>BUS-003</c>) pairing an external
/// Verilog module's ports, parameters, common handshake/clock signals, and cycle latency with
/// validated <see cref="BlackboxInstance"/> binding and C# reference simulation wrapping.
/// </summary>
public sealed class RtlBlackboxManifest
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public string Name { get; }
    public string TopModule { get; }
    public IReadOnlyList<string> RtlFiles { get; }
    public IReadOnlyList<BlackboxPortSpec> Ports { get; }
    public BlackboxCommonSignals CommonSignals { get; }
    public int Latency { get; }
    public IReadOnlyDictionary<string, object> Parameters { get; }

    public RtlBlackboxManifest(
        string name,
        string topModule,
        IReadOnlyList<string> rtlFiles,
        IReadOnlyList<BlackboxPortSpec> ports,
        BlackboxCommonSignals? commonSignals = null,
        int latency = 0,
        IReadOnlyDictionary<string, object>? parameters = null)
    {
        if (string.IsNullOrWhiteSpace(name) || !ValidId.IsMatch(name))
            throw new ArgumentException($"Invalid blackbox manifest name '{name}'.", nameof(name));
        if (string.IsNullOrWhiteSpace(topModule) || !ValidId.IsMatch(topModule))
            throw new ArgumentException($"Invalid RTL top module '{topModule}'.", nameof(topModule));
        if (latency < 0)
            throw new ArgumentOutOfRangeException(nameof(latency));

        Name = name;
        TopModule = topModule;
        RtlFiles = Array.AsReadOnly(rtlFiles.ToArray());
        Ports = Array.AsReadOnly(ports.ToArray());
        CommonSignals = commonSignals ?? new BlackboxCommonSignals();
        Latency = latency;
        Parameters = parameters is null
            ? new ReadOnlyDictionary<string, object>(new Dictionary<string, object>(StringComparer.Ordinal))
            : new ReadOnlyDictionary<string, object>(new Dictionary<string, object>(parameters, StringComparer.Ordinal));
    }

    public static BlackboxManifestResult ParseJson(string json, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return BlackboxManifestResult.Fail("syn.blackbox: manifest JSON is empty.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return BlackboxManifestResult.Fail($"syn.blackbox: invalid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return BlackboxManifestResult.Fail("syn.blackbox: root JSON value must be an object.");

            var errors = new List<string>();
            string name = ReadRequiredId(root, "name", errors);
            string topModule = ReadRequiredId(root, "rtl_top_module_name", errors);

            var rtlFiles = new List<string>();
            if (!root.TryGetProperty("rtl_files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array || filesEl.GetArrayLength() == 0)
            {
                errors.Add("syn.blackbox: missing non-empty 'rtl_files' array.");
            }
            else
            {
                foreach (var item in filesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        errors.Add("syn.blackbox: every entry in 'rtl_files' must be a string.");
                        continue;
                    }
                    string rel = item.GetString() ?? "";
                    if (!IsSafeRelativePath(rel))
                    {
                        errors.Add($"syn.blackbox: unsafe RTL path '{rel}'; absolute or '..' traversal paths are rejected.");
                        continue;
                    }
                    if (projectRoot is not null)
                    {
                        string full = Path.GetFullPath(Path.Combine(projectRoot, rel));
                        string rootFull = Path.GetFullPath(projectRoot);
                        if (!full.StartsWith(rootFull, StringComparison.Ordinal))
                        {
                            errors.Add($"syn.blackbox: path '{rel}' escapes project root.");
                            continue;
                        }
                        if (!File.Exists(full))
                        {
                            errors.Add($"syn.blackbox: referenced RTL file '{rel}' not found.");
                            continue;
                        }
                    }
                    rtlFiles.Add(rel);
                }
            }

            var ports = new List<BlackboxPortSpec>();
            var portNames = new HashSet<string>(StringComparer.Ordinal);
            if (!root.TryGetProperty("ports", out var portsEl) || portsEl.ValueKind != JsonValueKind.Array || portsEl.GetArrayLength() == 0)
            {
                errors.Add("syn.blackbox: missing non-empty 'ports' array.");
            }
            else
            {
                foreach (var pEl in portsEl.EnumerateArray())
                {
                    if (pEl.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add("syn.blackbox: port specification must be an object.");
                        continue;
                    }
                    string pName = pEl.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String
                        ? pn.GetString() ?? ""
                        : "";
                    if (string.IsNullOrWhiteSpace(pName) || !ValidId.IsMatch(pName))
                    {
                        errors.Add($"syn.blackbox: invalid port name '{pName}'.");
                        continue;
                    }
                    if (!portNames.Add(pName))
                    {
                        errors.Add($"syn.blackbox: duplicate port '{pName}'.");
                        continue;
                    }
                    string dirStr = pEl.TryGetProperty("direction", out var pd) && pd.ValueKind == JsonValueKind.String
                        ? pd.GetString() ?? ""
                        : "";
                    InstancePortDirection? dir = dirStr.ToLowerInvariant() switch
                    {
                        "in" or "input" => InstancePortDirection.Input,
                        "out" or "output" => InstancePortDirection.Output,
                        "inout" => InstancePortDirection.InOut,
                        _ => null
                    };
                    if (dir is null)
                    {
                        errors.Add($"syn.blackbox: port '{pName}' has invalid direction '{dirStr}'.");
                        continue;
                    }
                    if (!pEl.TryGetProperty("width", out var pw) || !pw.TryGetInt32(out int w) || w is < 1 or > 4096)
                    {
                        errors.Add($"syn.blackbox: port '{pName}' requires integer width in 1..4096.");
                        continue;
                    }
                    ports.Add(new BlackboxPortSpec(pName, dir.Value, w));
                }
            }

            int latency = 0;
            if (root.TryGetProperty("latency", out var latEl))
            {
                if (!latEl.TryGetInt32(out latency) || latency < 0)
                    errors.Add("syn.blackbox: 'latency' must be a nonnegative integer.");
            }

            BlackboxCommonSignals common = new();
            if (root.TryGetProperty("common_signals", out var csEl) && csEl.ValueKind == JsonValueKind.Object)
            {
                string? OptStr(string key, string? defVal) =>
                    csEl.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : defVal;
                common = new BlackboxCommonSignals(
                    Clock: OptStr("clock", "ap_clk"),
                    Reset: OptStr("reset", "ap_rst"),
                    ClockEnable: OptStr("clock_enable", null),
                    Start: OptStr("start", null),
                    Done: OptStr("done", null),
                    Idle: OptStr("idle", null),
                    Ready: OptStr("ready", null));
            }

            var parameters = new Dictionary<string, object>(StringComparer.Ordinal);
            if (root.TryGetProperty("parameters", out var paramEl) && paramEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in paramEl.EnumerateObject())
                {
                    if (!ValidId.IsMatch(prop.Name))
                    {
                        errors.Add($"syn.blackbox: invalid parameter name '{prop.Name}'.");
                        continue;
                    }
                    switch (prop.Value.ValueKind)
                    {
                        case JsonValueKind.Number when prop.Value.TryGetInt64(out long lv):
                            parameters[prop.Name] = lv;
                            break;
                        case JsonValueKind.String:
                            parameters[prop.Name] = prop.Value.GetString() ?? "";
                            break;
                        case JsonValueKind.True:
                            parameters[prop.Name] = true;
                            break;
                        case JsonValueKind.False:
                            parameters[prop.Name] = false;
                            break;
                        default:
                            errors.Add($"syn.blackbox: unsupported parameter value kind for '{prop.Name}'.");
                            break;
                    }
                }
            }

            if (errors.Count > 0)
                return new BlackboxManifestResult(false, null, Array.AsReadOnly(errors.ToArray()));

            var manifest = new RtlBlackboxManifest(name, topModule, rtlFiles, ports, common, latency, parameters);
            return new BlackboxManifestResult(true, manifest, Array.Empty<string>());
        }
    }

    /// <summary>
    /// Validate all port names, directions, and widths against the manifest and attach
    /// a <see cref="BlackboxInstance"/> onto <paramref name="module"/>.
    /// </summary>
    public BlackboxInstance Instantiate(
        RtlModule module,
        string instanceName,
        IReadOnlyDictionary<string, Value> bindings,
        string clockDomain = "sync")
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(bindings);
        if (string.IsNullOrWhiteSpace(instanceName) || !ValidId.IsMatch(instanceName))
            throw new ArgumentException($"Invalid blackbox instance name '{instanceName}'.", nameof(instanceName));

        var portList = new List<InstancePortBinding>();
        if (!string.IsNullOrWhiteSpace(CommonSignals.Clock))
            portList.Add(new InstancePortBinding(CommonSignals.Clock, InstancePortDirection.Input, ClockDomain.ClockSignal(clockDomain)));
        if (!string.IsNullOrWhiteSpace(CommonSignals.Reset))
            portList.Add(new InstancePortBinding(CommonSignals.Reset, InstancePortDirection.Input, ClockDomain.ResetSignal(clockDomain)));

        foreach (var spec in Ports)
        {
            if (!bindings.TryGetValue(spec.Name, out var boundVal))
                throw new ArgumentException($"Missing binding for blackbox port '{spec.Name}' on '{instanceName}'.", nameof(bindings));
            if (boundVal.Width != spec.Width)
                throw new ArgumentException(
                    $"Blackbox port '{spec.Name}' width mismatch: expected {spec.Width}, got {boundVal.Width}.", nameof(bindings));
            if (spec.Direction is InstancePortDirection.Output or InstancePortDirection.InOut && boundVal is not RtlSignal)
                throw new ArgumentException($"Blackbox output/inout port '{spec.Name}' must bind to an RtlSignal.");
            portList.Add(new InstancePortBinding(spec.Name, spec.Direction, boundVal));
        }

        foreach (var key in bindings.Keys)
        {
            if (!Ports.Any(p => string.Equals(p.Name, key, StringComparison.Ordinal)))
                throw new ArgumentException($"Unknown binding port '{key}' not declared in manifest '{Name}'.", nameof(bindings));
        }

        var inst = new BlackboxInstance(TopModule, instanceName, portList, Parameters);
        module.AddInstance(inst);
        return inst;
    }

    private static string ReadRequiredId(JsonElement root, string key, List<string> errors)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.String)
        {
            errors.Add($"syn.blackbox: missing string property '{key}'.");
            return "";
        }
        string v = el.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(v) || !ValidId.IsMatch(v))
        {
            errors.Add($"syn.blackbox: '{key}' value '{v}' is not a valid HDL identifier.");
            return "";
        }
        return v;
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Path.IsPathRooted(path) || path.StartsWith('/') || path.StartsWith('\\')) return false;
        if (path.Contains("..", StringComparison.Ordinal)) return false;
        return true;
    }
}

public sealed record BlackboxManifestResult(
    bool IsValid,
    RtlBlackboxManifest? Manifest,
    IReadOnlyList<string> Errors)
{
    public static BlackboxManifestResult Fail(params string[] errors) =>
        new(false, null, Array.AsReadOnly(errors));
}

/// <summary>
/// Functional simulation surrogate for a declared <see cref="RtlBlackboxManifest"/>,
/// executing a user-supplied C# combinational model followed by <see cref="RtlBlackboxManifest.Latency"/>
/// registered pipeline stages for pre-cosim verification.
/// </summary>
public sealed class BlackboxReferenceComponent : Component
{
    private readonly RtlBlackboxManifest manifest;
    private readonly Func<IReadOnlyDictionary<string, RtlSignal>, IReadOnlyDictionary<string, Value>> model;
    private readonly string domain;

    public BlackboxReferenceComponent(
        RtlBlackboxManifest manifest,
        Func<IReadOnlyDictionary<string, RtlSignal>, IReadOnlyDictionary<string, Value>> model,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(manifest), prefix)
    {
        this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("BlackboxReferenceComponent requires a clocked domain.", nameof(domain));
        this.domain = domain;
    }

    private static Signature BuildSignature(RtlBlackboxManifest manifest)
    {
        var members = manifest.Ports.Select(p =>
            p.Direction == InstancePortDirection.Input
                ? Signature.In(p.Name, Shape.Unsigned(p.Width))
                : Signature.Out(p.Name, Shape.Unsigned(p.Width))).ToArray();
        return new Signature(members);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(domain);

        var inMap = new Dictionary<string, RtlSignal>(StringComparer.Ordinal);
        foreach (var p in manifest.Ports.Where(x => x.Direction == InstancePortDirection.Input))
            inMap[p.Name] = Port(p.Name);

        var outValues = model(inMap);
        foreach (var p in manifest.Ports.Where(x => x.Direction != InstancePortDirection.Input))
        {
            if (!outValues.TryGetValue(p.Name, out var expr))
                throw new InvalidOperationException($"Blackbox reference model did not compute output '{p.Name}'.");

            Value cur = expr.Resize(Shape.Unsigned(p.Width));
            for (int stage = 0; stage < manifest.Latency; stage++)
            {
                var reg = RtlSignal.Unsigned(p.Width, $"bb_{p.Name}_s{stage}");
                dom.Next(reg, cur);
                cur = reg;
            }
            m.Comb.Drive(Port(p.Name), cur);
        }

        return m;
    }
}
