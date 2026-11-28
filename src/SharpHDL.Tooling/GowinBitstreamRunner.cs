using System.Globalization;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for end-to-end Gowin Tang 20K/GW2A/GW1N bitstream generation (Yosys -> nextpnr-himbaechel -> gowin_pack).</summary>
public sealed record GowinBuildRequest(
    string RtlilPath,
    string CstPath,
    string TopModule,
    string Device,
    string Family,
    double FrequencyMHz,
    string EvidenceDirectory,
    string? ToolchainBinDirectory = null,
    int TimeoutMilliseconds = 180_000);

/// <summary>Structured outcome of a Gowin FPGA bitstream build, including parsed Fmax, LUT/DFF counts, and .fs path.</summary>
public sealed record GowinBuildResult(
    CampaignResult Campaign,
    double? MaxFrequencyMHz,
    string? BitstreamPath,
    string? RoutedJsonPath,
    string? SynthJsonPath,
    int? LutCount,
    int? DffCount);

/// <summary>
/// Shared railway command executing <c>yosys synth_gowin</c>, <c>nextpnr-himbaechel</c>, and <c>gowin_pack</c>
/// for Gowin Tang 20K (GW2A-18C / GW2AR-18) and GW1N FPGAs with preflight validation, cancellation, and retained evidence.
/// </summary>
public static class GowinBitstreamRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex ValidDevice = new(@"^[A-Za-z0-9_/-]+$", RegexOptions.Compiled);
    private static readonly Regex FmaxPattern = new(@"Max frequency for clock[^\r\n]*?:\s*([0-9]+(?:\.[0-9]+)?)\s*MHz", RegexOptions.Compiled);
    private static readonly Regex LutCellPattern = new(@"^\s*(?:(?<c1>[0-9]+)\s+(?:LUT[1-4]|ALU)|(?:LUT[1-4]|ALU)\s+(?<c2>[0-9]+))\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex DffCellPattern = new(@"^\s*(?:(?<c1>[0-9]+)\s+DFF\w*|DFF\w*\s+(?<c2>[0-9]+))\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.rtl.gowin_build",
        McpName: "sharphdl_rtl_gowin_build",
        Description: "Synthesize RTLIL with yosys synth_gowin, place-and-route with nextpnr-himbaechel, and pack a Tang 20K/Gowin .fs bitstream with gowin_pack.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<GowinBuildRequest, GowinBuildResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Execute yosys synth_gowin -> nextpnr-himbaechel -> gowin_pack and publish typed build results and evidence.</summary>
    public static async Task<GowinBuildResult> RunAsync(GowinBuildRequest request, CancellationToken token = default)
    {
        double? fmax = null;
        string? synthJson = null;
        string? routedJson = null;
        string? fsPath = null;
        int? lutCount = null;
        int? dffCount = null;

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.RtlilPath) || !File.Exists(request.RtlilPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"RTLIL file not found: '{request.RtlilPath}'.");
            if (string.IsNullOrWhiteSpace(request.CstPath) || !File.Exists(request.CstPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Gowin CST constraint file not found: '{request.CstPath}'.");
            if (string.IsNullOrWhiteSpace(request.TopModule) || !ValidId.IsMatch(request.TopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid top module identifier: '{request.TopModule}'.");
            if (string.IsNullOrWhiteSpace(request.Device) || !ValidDevice.IsMatch(request.Device))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid Gowin device identifier: '{request.Device}'.");
            if (string.IsNullOrWhiteSpace(request.Family) || !ValidDevice.IsMatch(request.Family))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid Gowin family identifier: '{request.Family}'.");
            if (request.FrequencyMHz <= 0 || double.IsNaN(request.FrequencyMHz) || double.IsInfinity(request.FrequencyMHz))
                return campaign.Result(CampaignStatus.InvalidInput, "FrequencyMHz must be finite and positive.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            string? ResolveTool(string name)
            {
                if (!string.IsNullOrWhiteSpace(request.ToolchainBinDirectory))
                {
                    string candidate = Path.Combine(request.ToolchainBinDirectory, name);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                return BuildCampaign.ResolveExecutable(name);
            }

            string? yosys = ResolveTool("yosys");
            if (yosys is null)
                return campaign.Result(CampaignStatus.MissingDependency, "yosys not found.");
            string? nextpnr = ResolveTool("nextpnr-himbaechel");
            if (nextpnr is null)
                return campaign.Result(CampaignStatus.MissingDependency, "nextpnr-himbaechel not found (required for Gowin Tang 20K / GW2A-18C).");
            string? gowinPack = ResolveTool("gowin_pack");
            if (gowinPack is null)
                return campaign.Result(CampaignStatus.MissingDependency, "gowin_pack not found.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            string outDir = request.EvidenceDirectory;
            string rtlilFull = Path.GetFullPath(request.RtlilPath);
            string cstFull = Path.GetFullPath(request.CstPath);
            synthJson = Path.Combine(outDir, $"{request.TopModule}.synth.json");
            routedJson = Path.Combine(outDir, $"{request.TopModule}.routed.json");
            fsPath = Path.Combine(outDir, $"{request.TopModule}.fs");

            string yosysFamily = request.Family.StartsWith("GW2A", StringComparison.OrdinalIgnoreCase)
                ? "gw2a"
                : request.Family.StartsWith("GW5A", StringComparison.OrdinalIgnoreCase)
                    ? "gw5a"
                    : "gw1n";

            // Stage 1: Yosys synthesis to Gowin primitives.
            string yosysEv = Path.Combine(outDir, "stage-yosys");
            campaign.EnterStage("yosys-synth-gowin", yosysEv);
            string yosysScript = $"read_rtlil {rtlilFull}; hierarchy -check -top {request.TopModule}; proc; chformal -remove; check -assert; synth_gowin -family {yosysFamily} -top {request.TopModule} -json {synthJson}; stat";
            var yosysRun = await HdlToolRunner.RunAsync(
                yosys,
                ["-p", yosysScript],
                outDir,
                yosysEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (yosysRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(yosysRun);

            string yosysLog = await File.ReadAllTextAsync(Path.Combine(yosysEv, "stdout.bin"), campaign.Token);
            int lastStatIdx = yosysLog.LastIndexOf("Printing statistics.", StringComparison.Ordinal);
            string finalStat = lastStatIdx >= 0 ? yosysLog[lastStatIdx..] : yosysLog;
            int luts = 0;
            foreach (Match m in LutCellPattern.Matches(finalStat))
                luts += int.Parse(m.Groups["c1"].Success ? m.Groups["c1"].Value : m.Groups["c2"].Value, CultureInfo.InvariantCulture);
            int dffs = 0;
            foreach (Match m in DffCellPattern.Matches(finalStat))
                dffs += int.Parse(m.Groups["c1"].Success ? m.Groups["c1"].Value : m.Groups["c2"].Value, CultureInfo.InvariantCulture);
            lutCount = luts;
            dffCount = dffs;

            // Stage 2: nextpnr-himbaechel place-and-route with CST pin constraints & target frequency.
            string pnrEv = Path.Combine(outDir, "stage-nextpnr-himbaechel");
            campaign.EnterStage("nextpnr-himbaechel", pnrEv);
            var pnrRun = await HdlToolRunner.RunAsync(
                nextpnr,
                [
                    "--json", synthJson,
                    "--write", routedJson,
                    "--device", request.Device,
                    "--vopt", $"family={request.Family}",
                    "--vopt", $"cst={cstFull}",
                    "--freq", request.FrequencyMHz.ToString(CultureInfo.InvariantCulture)
                ],
                outDir,
                pnrEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (pnrRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(pnrRun);

            string pnrLog = await File.ReadAllTextAsync(Path.Combine(pnrEv, "stderr.bin"), campaign.Token)
                          + "\n"
                          + await File.ReadAllTextAsync(Path.Combine(pnrEv, "stdout.bin"), campaign.Token);
            var fmaxMatch = FmaxPattern.Match(pnrLog);
            if (fmaxMatch.Success)
                fmax = double.Parse(fmaxMatch.Groups[1].Value, CultureInfo.InvariantCulture);

            // Stage 3: gowin_pack bitstream (.fs) generation.
            string packEv = Path.Combine(outDir, "stage-gowin-pack");
            campaign.EnterStage("gowin_pack", packEv);
            var packRun = await HdlToolRunner.RunAsync(
                gowinPack,
                ["-d", request.Family, "-o", fsPath, routedJson],
                outDir,
                packEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (packRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(packRun);

            if (!File.Exists(fsPath) || new FileInfo(fsPath).Length == 0)
                return campaign.Result(CampaignStatus.Failed, "gowin_pack succeeded but produced an empty .fs bitstream.");

            return campaign.Result(
                CampaignStatus.Success,
                $"Built Gowin {request.Device} ({request.Family}) bitstream ({new FileInfo(fsPath).Length} bytes, Fmax={(fmax?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a")} MHz, LUTs={lutCount}, DFFs={dffCount}).");
        }, token);

        return new GowinBuildResult(campaignResult, fmax, fsPath, routedJson, synthJson, lutCount, dffCount);
    }
}
