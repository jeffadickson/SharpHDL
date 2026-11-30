using System.Globalization;
using System.Text.Json;

namespace SharpHDL.Tooling;

/// <summary>Typed request for parsing a VeloFormal VCD counterexample or cover witness with C# source attribution.</summary>
public sealed record FormalCounterexampleRequest(
    string VcdPath,
    string EvidenceDirectory,
    string? SourceMapPath = null,
    int MaxFrames = 128);

/// <summary>Signal metadata enriched with C# <c>file:line</c> provenance from <c>.srcmap.json</c>.</summary>
public sealed record AttributedSignalInfo(
    string Name,
    int Width,
    string? SourceFile,
    int? SourceLine);

/// <summary>One timestamped frame in a structured VeloFormal counterexample trace.</summary>
public sealed record CounterexampleFrame(
    long Timestamp,
    IReadOnlyDictionary<string, string> Values);

/// <summary>Structured VeloFormal counterexample/witness report ready for MCP repair loops.</summary>
public sealed record FormalCounterexampleResult(
    CampaignResult Campaign,
    int SignalCount,
    int FrameCount,
    IReadOnlyList<string> SignalsWithUnknowns,
    IReadOnlyList<AttributedSignalInfo> Signals,
    IReadOnlyList<CounterexampleFrame> Frames,
    string? ReportPath);

/// <summary>
/// Railway command (<c>sharphdl.formal.counterexample</c>) parsing VeloFormal VCD traces
/// (<c>bmc</c>, <c>prove</c>, <c>equiv --vcd</c>, <c>xcheck --vcd-dir</c>, <c>cover --vcd-dir</c>)
/// into structured JSON enriched with C# <c>file:line</c> provenance from <c>.srcmap.json</c>.
/// </summary>
public static class FormalCounterexampleRunner
{
    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.formal.counterexample",
        McpName: "sharphdl_formal_counterexample",
        Description: "Parse a VeloFormal VCD counterexample or cover witness into structured C#-attributed JSON frames for automated formal repair.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<FormalCounterexampleRequest, FormalCounterexampleResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Parse a VeloFormal VCD counterexample/witness and enrich signals with C# source provenance.</summary>
    public static async Task<FormalCounterexampleResult> RunAsync(FormalCounterexampleRequest request, CancellationToken token = default)
    {
        var attributedSignals = new List<AttributedSignalInfo>();
        var frames = new List<CounterexampleFrame>();
        var xSignals = new HashSet<string>(StringComparer.Ordinal);
        string? reportPath = null;

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.VcdPath) || !File.Exists(request.VcdPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"VCD file not found: '{request.VcdPath}'.");
            if (!string.IsNullOrWhiteSpace(request.SourceMapPath) && !File.Exists(request.SourceMapPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Source map file not found: '{request.SourceMapPath}'.");
            if (request.MaxFrames is < 1 or > 4096)
                return campaign.Result(CampaignStatus.InvalidInput, "MaxFrames must be in 1..4096.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            campaign.EnterStage("parse-counterexample-vcd", request.EvidenceDirectory);

            var originLookup = new Dictionary<string, (string File, int Line)>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(request.SourceMapPath))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(request.SourceMapPath, campaign.Token));
                if (doc.RootElement.TryGetProperty("signals", out var sigs) && sigs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sigs.EnumerateArray())
                    {
                        string? name = s.TryGetProperty("signalName", out var sn) ? sn.GetString() : null;
                        string? file = s.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
                        int? line = s.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out int l) ? l : null;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(file) && line is not null)
                            originLookup[name] = (file, line.Value);
                    }
                }
            }

            string content = await File.ReadAllTextAsync(request.VcdPath, campaign.Token);
            var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var idToNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var sigWidths = new Dictionary<string, int>(StringComparer.Ordinal);
            int idx = 0;
            bool inDefs = true;

            while (idx < lines.Length && inDefs)
            {
                string line = lines[idx++].Trim();
                if (line.StartsWith("$var", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width))
                    {
                        string id = parts[3];
                        string name = parts[4];
                        if (!idToNames.TryGetValue(id, out var list))
                        {
                            list = new List<string>();
                            idToNames[id] = list;
                        }
                        list.Add(name);
                        sigWidths[name] = width;
                    }
                }
                else if (line.StartsWith("$enddefinitions", StringComparison.Ordinal))
                {
                    inDefs = false;
                }
            }

            foreach (var (name, width) in sigWidths.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                originLookup.TryGetValue(name, out var origin);
                attributedSignals.Add(new AttributedSignalInfo(
                    name,
                    width,
                    string.IsNullOrEmpty(origin.File) ? null : origin.File,
                    origin.Line > 0 ? origin.Line : null));
            }

            var current = new Dictionary<string, string>(StringComparer.Ordinal);
            long currentTime = -1;

            void Flush()
            {
                if (currentTime >= 0 && frames.Count < request.MaxFrames)
                    frames.Add(new CounterexampleFrame(currentTime, new Dictionary<string, string>(current, StringComparer.Ordinal)));
            }

            while (idx < lines.Length)
            {
                string line = lines[idx++].Trim();
                if (line.Length == 0 || line[0] == '$') continue;
                if (line[0] == '#')
                {
                    Flush();
                    long.TryParse(line.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentTime);
                    continue;
                }
                if (line[0] is 'b' or 'B')
                {
                    int sp = line.IndexOf(' ');
                    if (sp <= 1) continue;
                    string bits = line[1..sp];
                    string id = line[(sp + 1)..].Trim();
                    if (!idToNames.TryGetValue(id, out var names)) continue;
                    bool hasX = bits.IndexOfAny(['x', 'X', 'z', 'Z']) >= 0;
                    foreach (var n in names)
                    {
                        current[n] = "b" + bits;
                        if (hasX) xSignals.Add(n);
                    }
                }
                else if (line[0] is '0' or '1' or 'x' or 'X' or 'z' or 'Z')
                {
                    string id = line[1..].Trim();
                    if (!idToNames.TryGetValue(id, out var names)) continue;
                    bool hasX = line[0] is 'x' or 'X' or 'z' or 'Z';
                    string val = line[..1];
                    foreach (var n in names)
                    {
                        current[n] = val;
                        if (hasX) xSignals.Add(n);
                    }
                }
            }
            Flush();

            reportPath = Path.Combine(request.EvidenceDirectory, "counterexample-trace.json");
            await File.WriteAllTextAsync(
                reportPath,
                JsonSerializer.Serialize(new
                {
                    vcdPath = Path.GetFullPath(request.VcdPath),
                    signalCount = attributedSignals.Count,
                    frameCount = frames.Count,
                    signalsWithUnknowns = xSignals.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                    signals = attributedSignals,
                    frames
                }, new JsonSerializerOptions { WriteIndented = true }),
                campaign.Token);

            return campaign.Result(
                CampaignStatus.Success,
                $"Parsed {frames.Count} frame(s) across {attributedSignals.Count} signal(s) ({xSignals.Count} with X/Z).");
        }, token);

        return new FormalCounterexampleResult(
            campaignResult,
            attributedSignals.Count,
            frames.Count,
            xSignals.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            attributedSignals,
            frames,
            reportPath);
    }
}
