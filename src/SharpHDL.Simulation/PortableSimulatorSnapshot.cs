using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpHDL.Core.Rtl;

namespace SharpHDL.Simulation;

/// <summary>Result of parsing a serialized <see cref="PortableSimulatorSnapshot"/> JSON payload.</summary>
public sealed record PortableSnapshotParseResult(
    bool Success,
    PortableSimulatorSnapshot? Snapshot,
    IReadOnlyList<string> Diagnostics)
{
    public static PortableSnapshotParseResult Fail(params string[] diagnostics) =>
        new(false, null, Array.AsReadOnly(diagnostics));
}

/// <summary>Railway outcome of restoring a <see cref="PortableSimulatorSnapshot"/> into a simulator instance.</summary>
public sealed record SnapshotRestoreResult(
    bool Success,
    IReadOnlyList<string> Diagnostics)
{
    public static SnapshotRestoreResult Ok() => new(true, Array.Empty<string>());
    public static SnapshotRestoreResult Fail(params string[] diagnostics) => new(false, Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Portable JSON simulator checkpoint containing schema version, design SHA-256 identity,
/// backend kind, simulation time, 4-state (<c>0/1/X/Z</c>) signal planes, and memory images
/// (<c>PAR-010</c>, <c>PAR-016</c>, <c>DBG-009</c>).
/// </summary>
public sealed record PortableSimulatorSnapshot(
    int SchemaVersion,
    string DesignName,
    string DesignSha256,
    string Backend,
    long TimePs,
    IReadOnlyDictionary<string, string> SignalValues,
    IReadOnlyDictionary<string, string> SignalUnknownMasks,
    IReadOnlyDictionary<string, string> SignalHighZMasks,
    IReadOnlyDictionary<string, string[]> Memories,
    IReadOnlyDictionary<string, string[]> MemoryUnknownMasks,
    IReadOnlyDictionary<string, string[]> MemoryHighZMasks)
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static PortableSnapshotParseResult FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return PortableSnapshotParseResult.Fail("Snapshot JSON must not be empty.");

        PortableSimulatorSnapshot? snap;
        try
        {
            snap = JsonSerializer.Deserialize<PortableSimulatorSnapshot>(json, JsonOpts);
        }
        catch (JsonException ex)
        {
            return PortableSnapshotParseResult.Fail($"Invalid snapshot JSON: {ex.Message}");
        }

        if (snap is null)
            return PortableSnapshotParseResult.Fail("Snapshot JSON deserialized to null.");
        if (snap.SchemaVersion != CurrentSchemaVersion)
            return PortableSnapshotParseResult.Fail(
                $"Unsupported snapshot schemaVersion {snap.SchemaVersion}; expected {CurrentSchemaVersion}.");
        if (string.IsNullOrWhiteSpace(snap.DesignSha256))
            return PortableSnapshotParseResult.Fail("Snapshot is missing required 'designSha256'.");
        if (snap.SignalValues is null || snap.SignalUnknownMasks is null || snap.SignalHighZMasks is null
            || snap.Memories is null || snap.MemoryUnknownMasks is null || snap.MemoryHighZMasks is null)
            return PortableSnapshotParseResult.Fail("Snapshot JSON is missing required signal or memory state dictionaries.");

        return new PortableSnapshotParseResult(true, snap, Array.Empty<string>());
    }

    public static string ComputeDesignSha256(RtlDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        var keyMap = BuildUniqueSignalKeys(design);
        var sb = new StringBuilder();
        sb.Append("design:").AppendLine(design.Top.Name);

        foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
            sb.Append("dom:").Append(dom.Name).Append('|').Append(dom.ClkEdge).Append('|').Append(dom.AsyncReset).AppendLine();

        foreach (var (sig, key) in keyMap.OrderBy(kv => kv.Value, StringComparer.Ordinal))
            sb.Append("sig:").Append(key).Append(':').Append(sig.Width).Append(':').Append(sig.Signed).Append(':').Append(sig.ResetLess).AppendLine();

        foreach (var mem in BuildUniqueMemoryKeys(design).OrderBy(kv => kv.Value, StringComparer.Ordinal))
            sb.Append("mem:").Append(mem.Value).Append(':').Append(mem.Key.Depth).Append(':').Append(mem.Key.ElementShape.Width).AppendLine();

        sb.Append("comb:").Append(design.AllCombDrivers.Count)
          .Append(":sync:").Append(design.AllSyncDrivers.Values.Sum(d => d.Count)).AppendLine();

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public static string ComputeGateNetlistSha256(GateNetlist netlist)
    {
        ArgumentNullException.ThrowIfNull(netlist);
        return netlist.Metrics.Sha256Digest;
    }

    internal static Dictionary<RtlSignal, string> BuildUniqueSignalKeys(RtlDesign design)
    {
        var result = new Dictionary<RtlSignal, string>(design.AllSignals.Count);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Register(RtlSignal s)
        {
            if (result.ContainsKey(s)) return;
            counts.TryGetValue(s.Name, out int c);
            counts[s.Name] = c + 1;
            result[s] = c == 0 ? s.Name : $"{s.Name}#{c}";
        }

        foreach (var dom in design.Domains.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            Register(dom.Clk);
            if (dom.Rst is not null) Register(dom.Rst);
        }
        foreach (var s in design.AllSignals)
            Register(s);

        return result;
    }

    internal static Dictionary<LoweredMemory, string> BuildUniqueMemoryKeys(RtlDesign design)
    {
        var result = new Dictionary<LoweredMemory, string>(design.AllMemories.Count);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var mem in design.AllMemories)
        {
            counts.TryGetValue(mem.Name, out int c);
            counts[mem.Name] = c + 1;
            result[mem] = c == 0 ? mem.Name : $"{mem.Name}#{c}";
        }
        return result;
    }

    internal static string FormatDecimal(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);

    internal static bool TryParseDecimal(string text, out BigInteger value) =>
        BigInteger.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
