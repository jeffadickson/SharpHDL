using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for critical-path timing attribution mapping <c>nextpnr</c> paths back to C# source lines.</summary>
public sealed record TimingAttributionRequest(
    string PnrLogPath,
    string EvidenceDirectory,
    string? SynthJsonPath = null,
    string? SourceMapPath = null);

/// <summary>One hop along a <c>nextpnr</c> critical timing path attributed back to its C# <c>file:line</c>.</summary>
public sealed record CriticalPathHop(
    double LogicDelayNs,
    double RoutingDelayNs,
    string SourcePort,
    string SinkPort,
    string NetName,
    string? SourceFile,
    int? SourceLine);

/// <summary>Structured critical-path timing attribution result ready for engineers and MCP agents.</summary>
public sealed record TimingAttributionResult(
    CampaignResult Campaign,
    string? ClockName,
    double? AchievedFmaxMHz,
    double? TargetFmaxMHz,
    bool? TimingMet,
    double TotalLogicDelayNs,
    double TotalRoutingDelayNs,
    IReadOnlyList<CriticalPathHop> CriticalPath,
    IReadOnlyList<string> RetimingHints);

/// <summary>
/// Railway command (<c>sharphdl.timing.attribute</c>) that parses <c>nextpnr-himbaechel</c> and
/// <c>nextpnr-ice40</c> timing logs, resolves net/cell names against Yosys <c>synth.json</c>
/// <c>attributes.src</c> and SharpHDL <c>.srcmap.json</c> sidecars, and produces C# <c>file:line</c>
/// critical-path attribution with actionable retiming suggestions.
/// </summary>
public static class TimingAttributionRunner
{
    private static readonly Regex FmaxLine = new(
        @"Max frequency for clock\s+'?(?<clk>[^':\r\n]+?)'?\s*:\s*(?<fmax>[0-9]+(?:\.[0-9]+)?)\s*MHz\s*\((?<status>PASS|FAIL)\s+at\s+(?<target>[0-9]+(?:\.[0-9]+)?)\s*MHz\)",
        RegexOptions.Compiled);

    private static readonly Regex HopLine = new(
        @"^\s*Info:\s*(?:(?<kind>logic|routing|setup)\s+)?(?<d1>[0-9]+(?:\.[0-9]+)?)\s+(?<d2>[0-9]+(?:\.[0-9]+)?)\s+(?<role>Source|Net)\s+(?<detail>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex SinkLine = new(
        @"^\s*Info:\s*Sink\s+(?<sink>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex SrcFileLine = new(
        @"(?<file>[^|:\s""/\\]+\.cs):(?<line>[0-9]+)",
        RegexOptions.Compiled);

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.timing.attribute",
        McpName: "sharphdl_timing_attribute",
        Description: "Parse nextpnr critical-path timing logs and attribute worst-slack nets/cells back to exact C# file:line origins with retiming hints.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<TimingAttributionRequest, TimingAttributionResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Parse nextpnr timing logs and attribute critical-path hops to C# file:line origins.</summary>
    public static async Task<TimingAttributionResult> RunAsync(TimingAttributionRequest request, CancellationToken token = default)
    {
        string? clockName = null;
        double? achievedFmax = null;
        double? targetFmax = null;
        bool? timingMet = null;
        double totalLogic = 0;
        double totalRouting = 0;
        var hops = new List<CriticalPathHop>();
        var hints = new List<string>();

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.PnrLogPath) || !File.Exists(request.PnrLogPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"PnR log file not found: '{request.PnrLogPath}'.");
            if (!string.IsNullOrWhiteSpace(request.SynthJsonPath) && !File.Exists(request.SynthJsonPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Synth JSON file not found: '{request.SynthJsonPath}'.");
            if (!string.IsNullOrWhiteSpace(request.SourceMapPath) && !File.Exists(request.SourceMapPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Source map file not found: '{request.SourceMapPath}'.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            campaign.EnterStage("parse-timing-attribution", request.EvidenceDirectory);

            var originLookup = new Dictionary<string, (string File, int Line)>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(request.SourceMapPath))
                LoadSourceMap(request.SourceMapPath, originLookup);
            if (!string.IsNullOrWhiteSpace(request.SynthJsonPath))
                LoadYosysSynthJsonOrigins(request.SynthJsonPath, originLookup);

            string logText = await File.ReadAllTextAsync(request.PnrLogPath, campaign.Token);
            var fmaxMatch = FmaxLine.Match(logText);
            if (fmaxMatch.Success)
            {
                clockName = fmaxMatch.Groups["clk"].Value.Trim();
                achievedFmax = double.Parse(fmaxMatch.Groups["fmax"].Value, CultureInfo.InvariantCulture);
                targetFmax = double.Parse(fmaxMatch.Groups["target"].Value, CultureInfo.InvariantCulture);
                timingMet = string.Equals(fmaxMatch.Groups["status"].Value, "PASS", StringComparison.OrdinalIgnoreCase);
            }

            // Parse critical-path table lines emitted by nextpnr-himbaechel / nextpnr-ice40.
            var lines = logText.Split(['\r', '\n']);
            bool inCrit = false;
            string pendingSrc = "";
            double pendingLogic = 0;

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Contains("Critical path report for clock", StringComparison.Ordinal))
                {
                    inCrit = true;
                    continue;
                }
                if (!inCrit) continue;
                if (line.Contains("ns logic,", StringComparison.Ordinal) && line.Contains("ns routing", StringComparison.Ordinal))
                {
                    inCrit = false;
                    continue;
                }

                var sinkMatch = SinkLine.Match(line);
                if (sinkMatch.Success && hops.Count > 0)
                {
                    var last = hops[^1];
                    string sinkPort = sinkMatch.Groups["sink"].Value.Trim();
                    var (f, l) = last.SourceFile is not null
                        ? (last.SourceFile, last.SourceLine)
                        : ResolveOrigin(last.NetName, sinkPort, originLookup);
                    hops[^1] = last with { SinkPort = sinkPort, SourceFile = f, SourceLine = l };
                    continue;
                }

                // Capture direct C# file:line emitted under "Defined in:" by nextpnr-himbaechel!
                var definedMatch = SrcFileLine.Match(line);
                if (definedMatch.Success && hops.Count > 0 && hops[^1].SourceFile is null)
                {
                    hops[^1] = hops[^1] with
                    {
                        SourceFile = definedMatch.Groups["file"].Value,
                        SourceLine = int.Parse(definedMatch.Groups["line"].Value, CultureInfo.InvariantCulture)
                    };
                    continue;
                }

                var m = HopLine.Match(line);
                if (!m.Success) continue;

                double delta = double.Parse(m.Groups["d1"].Value, CultureInfo.InvariantCulture);
                string role = m.Groups["role"].Value;
                string detail = m.Groups["detail"].Value.Trim();

                if (role == "Source")
                {
                    pendingSrc = detail;
                    pendingLogic = delta;
                    totalLogic += delta;
                }
                else if (role == "Net")
                {
                    totalRouting += delta;
                    string netName = detail.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? detail;
                    var (srcFile, srcLine) = ResolveOrigin(netName, pendingSrc, originLookup);
                    hops.Add(new CriticalPathHop(
                        Math.Round(pendingLogic, 3),
                        Math.Round(delta, 3),
                        pendingSrc,
                        detail,
                        netName,
                        srcFile,
                        srcLine));
                    pendingLogic = 0;
                    pendingSrc = "";
                }
            }

            // Build concise, actionable retiming hints.
            var attributed = hops.Where(h => h.SourceFile is not null && h.SourceLine is not null)
                .GroupBy(h => $"{h.SourceFile}:{h.SourceLine}")
                .Select(g => (Loc: g.Key, DelayNs: g.Sum(x => x.LogicDelayNs + x.RoutingDelayNs), Hops: g.Count()))
                .OrderByDescending(x => x.DelayNs)
                .ToList();

            foreach (var item in attributed.Take(3))
                hints.Add($"Hotspot {item.Loc}: {item.DelayNs:F2} ns across {item.Hops} hop(s) — consider inserting a pipeline register cut here.");

            if (timingMet == false && achievedFmax is double af && targetFmax is double tf)
                hints.Add($"Fmax shortfall ({af:F2} MHz vs {tf:F2} MHz target): step CilToRtlBridge minLatency by +1 and re-certify via sharphdl_certify_equiv.");
            else if (hints.Count == 0 && achievedFmax is double okFmax)
                hints.Add($"Timing closed cleanly at {okFmax:F2} MHz (logic={totalLogic:F2} ns, routing={totalRouting:F2} ns).");

            string reportPath = Path.Combine(request.EvidenceDirectory, "timing-attribution.json");
            await File.WriteAllTextAsync(
                reportPath,
                JsonSerializer.Serialize(new
                {
                    clockName,
                    achievedFmaxMHz = achievedFmax,
                    targetFmaxMHz = targetFmax,
                    timingMet,
                    totalLogicDelayNs = Math.Round(totalLogic, 3),
                    totalRoutingDelayNs = Math.Round(totalRouting, 3),
                    criticalPath = hops,
                    retimingHints = hints
                }, new JsonSerializerOptions { WriteIndented = true }),
                campaign.Token);

            return campaign.Result(
                CampaignStatus.Success,
                $"Attributed {hops.Count} critical-path hop(s) (Fmax={(achievedFmax?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a")} MHz).");
        }, token);

        return new TimingAttributionResult(
            campaignResult,
            clockName,
            achievedFmax,
            targetFmax,
            timingMet,
            Math.Round(totalLogic, 3),
            Math.Round(totalRouting, 3),
            hops,
            hints);
    }

    private static void LoadSourceMap(string path, Dictionary<string, (string File, int Line)> lookup)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("signals", out var sigs) || sigs.ValueKind != JsonValueKind.Array)
            return;
        foreach (var entry in sigs.EnumerateArray())
        {
            string? sigName = entry.TryGetProperty("signalName", out var sn) ? sn.GetString() : null;
            string? hierName = entry.TryGetProperty("hierarchicalName", out var hn) ? hn.GetString() : null;
            string? file = entry.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
            int? line = entry.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out int l) ? l : null;
            if (string.IsNullOrWhiteSpace(file) || line is null) continue;
            if (!string.IsNullOrWhiteSpace(sigName)) lookup[sigName] = (file, line.Value);
            if (!string.IsNullOrWhiteSpace(hierName)) lookup[hierName] = (file, line.Value);
        }
    }

    private static void LoadYosysSynthJsonOrigins(string path, Dictionary<string, (string File, int Line)> lookup)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("modules", out var mods) || mods.ValueKind != JsonValueKind.Object)
            return;
        foreach (var mod in mods.EnumerateObject())
        {
            if (mod.Value.TryGetProperty("netnames", out var nets) && nets.ValueKind == JsonValueKind.Object)
            {
                foreach (var net in nets.EnumerateObject())
                {
                    if (net.Value.TryGetProperty("attributes", out var attrs) &&
                        attrs.TryGetProperty("src", out var srcProp) &&
                        srcProp.GetString() is string src)
                    {
                        var m = SrcFileLine.Match(src);
                        if (m.Success)
                            lookup[net.Name] = (m.Groups["file"].Value, int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture));
                    }
                }
            }
            if (mod.Value.TryGetProperty("cells", out var cells) && cells.ValueKind == JsonValueKind.Object)
            {
                foreach (var cell in cells.EnumerateObject())
                {
                    if (cell.Value.TryGetProperty("attributes", out var attrs) &&
                        attrs.TryGetProperty("src", out var srcProp) &&
                        srcProp.GetString() is string src)
                    {
                        var m = SrcFileLine.Match(src);
                        if (m.Success)
                            lookup[cell.Name] = (m.Groups["file"].Value, int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture));
                    }
                }
            }
        }
    }

    private static (string? File, int? Line) ResolveOrigin(
        string netName,
        string sourcePort,
        Dictionary<string, (string File, int Line)> lookup)
    {
        static string StripBitIndex(string name)
        {
            int br = name.IndexOf('[');
            string stripped = br >= 0 ? name[..br] : name;
            return stripped.TrimStart('$', '\\');
        }

        string cleanNet = StripBitIndex(netName);
        if (lookup.TryGetValue(netName, out var exact)) return exact;
        if (lookup.TryGetValue(cleanNet, out var clean)) return clean;

        // Check substring matches against known RTL signal names (e.g. "u_alu.hls_s1_r1_LUT4_Z" -> "hls_s1_r1").
        foreach (var (sig, origin) in lookup)
        {
            if (sig.Length >= 3 && (netName.Contains(sig, StringComparison.Ordinal) || sourcePort.Contains(sig, StringComparison.Ordinal)))
                return origin;
        }
        return (null, null);
    }
}
