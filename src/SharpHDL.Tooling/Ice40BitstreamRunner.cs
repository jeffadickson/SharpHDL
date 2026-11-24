using System.Globalization;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for end-to-end Lattice iCE40 bitstream generation (Yosys -> nextpnr-ice40 -> icepack).</summary>
public sealed record Ice40BuildRequest(
    string RtlilPath,
    string PcfPath,
    string TopModule,
    string Device,
    string Package,
    double FrequencyMHz,
    string EvidenceDirectory,
    int TimeoutMilliseconds = 120_000);

/// <summary>Structured outcome of an iCE40 bitstream build, including parsed Fmax and utilization.</summary>
public sealed record Ice40BuildResult(
    CampaignResult Campaign,
    double? MaxFrequencyMHz,
    string? BitstreamPath,
    string? AscPath,
    string? JsonPath,
    int? LutCount,
    int? DffCount);

/// <summary>
/// Shared railway command executing <c>yosys synth_ice40</c>, <c>nextpnr-ice40</c>, and <c>icepack</c>
/// with strict preflight validation, stage-by-stage cancellation, and atomic completion publication.
/// </summary>
public static class Ice40BitstreamRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex FmaxPattern = new(@"Max frequency for clock[^\r\n]*?:\s*([0-9]+(?:\.[0-9]+)?)\s*MHz", RegexOptions.Compiled);
    private static readonly Regex LutPattern = new(@"ICESTORM_LC:\s*([0-9]+)/", RegexOptions.Compiled);
    private static readonly Regex DffPattern = new(@"SB_DFF\w*\s+([0-9]+)", RegexOptions.Compiled);

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.rtl.ice40_build",
        McpName: "sharphdl_rtl_ice40_build",
        Description: "Synthesize RTLIL with yosys, place-and-route with nextpnr-ice40, and pack an iCE40 bitstream with icepack.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<Ice40BuildRequest, Ice40BuildResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Execute yosys -> nextpnr-ice40 -> icepack and publish typed build results and evidence.</summary>
    public static async Task<Ice40BuildResult> RunAsync(Ice40BuildRequest request, CancellationToken token = default)
    {
        double? fmax = null;
        string? jsonPath = null;
        string? ascPath = null;
        string? binPath = null;
        int? lutCount = null;
        int? dffCount = null;

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.RtlilPath) || !File.Exists(request.RtlilPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"RTLIL file not found: '{request.RtlilPath}'.");
            if (string.IsNullOrWhiteSpace(request.PcfPath) || !File.Exists(request.PcfPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"PCF constraint file not found: '{request.PcfPath}'.");
            if (string.IsNullOrWhiteSpace(request.TopModule) || !ValidId.IsMatch(request.TopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid top module identifier: '{request.TopModule}'.");
            if (request.Device is not ("hx1k" or "hx8k" or "lp384" or "lp1k" or "lp8k" or "up5k"))
                return campaign.Result(CampaignStatus.InvalidInput, $"Unsupported iCE40 device '{request.Device}'.");
            if (string.IsNullOrWhiteSpace(request.Package) || !ValidId.IsMatch(request.Package))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid package identifier: '{request.Package}'.");
            if (request.FrequencyMHz <= 0 || double.IsNaN(request.FrequencyMHz) || double.IsInfinity(request.FrequencyMHz))
                return campaign.Result(CampaignStatus.InvalidInput, "FrequencyMHz must be finite and positive.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            string? yosys = BuildCampaign.ResolveExecutable("yosys");
            if (yosys is null)
                return campaign.Result(CampaignStatus.MissingDependency, "yosys not found on PATH.");
            string? nextpnr = BuildCampaign.ResolveExecutable("nextpnr-ice40");
            if (nextpnr is null)
                return campaign.Result(CampaignStatus.MissingDependency, "nextpnr-ice40 not found on PATH.");
            string? icepack = BuildCampaign.ResolveExecutable("icepack");
            if (icepack is null)
                return campaign.Result(CampaignStatus.MissingDependency, "icepack not found on PATH.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            string outDir = request.EvidenceDirectory;
            string rtlilFull = Path.GetFullPath(request.RtlilPath);
            string pcfFull = Path.GetFullPath(request.PcfPath);
            jsonPath = Path.Combine(outDir, $"{request.TopModule}.json");
            ascPath = Path.Combine(outDir, $"{request.TopModule}.asc");
            binPath = Path.Combine(outDir, $"{request.TopModule}.bin");

            // Stage 1: Yosys synthesis from RTLIL to iCE40 JSON netlist.
            string yosysEv = Path.Combine(outDir, "stage-yosys");
            campaign.EnterStage("yosys-synth", yosysEv);
            string yosysScript = $"read_rtlil {rtlilFull}; hierarchy -check -top {request.TopModule}; proc; chformal -remove; check -assert; synth_ice40 -top {request.TopModule} -json {jsonPath}; stat";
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
            int dffTotal = 0;
            foreach (Match m in DffPattern.Matches(yosysLog))
                dffTotal += int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            dffCount = dffTotal;

            // Stage 2: nextpnr-ice40 place-and-route with timing constraint.
            string pnrEv = Path.Combine(outDir, "stage-nextpnr");
            campaign.EnterStage("nextpnr-ice40", pnrEv);
            var pnrRun = await HdlToolRunner.RunAsync(
                nextpnr,
                [
                    $"--{request.Device}",
                    "--package", request.Package,
                    "--json", jsonPath,
                    "--pcf", pcfFull,
                    "--asc", ascPath,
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
            var lutMatch = LutPattern.Match(pnrLog);
            if (lutMatch.Success)
                lutCount = int.Parse(lutMatch.Groups[1].Value, CultureInfo.InvariantCulture);

            // Stage 3: icepack bitstream packing.
            string packEv = Path.Combine(outDir, "stage-icepack");
            campaign.EnterStage("icepack", packEv);
            var packRun = await HdlToolRunner.RunAsync(
                icepack,
                [ascPath, binPath],
                outDir,
                packEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (packRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(packRun);

            if (!File.Exists(binPath) || new FileInfo(binPath).Length == 0)
                return campaign.Result(CampaignStatus.Failed, "icepack succeeded but produced an empty bitstream.");

            return campaign.Result(
                CampaignStatus.Success,
                $"Built iCE40 {request.Device}-{request.Package} bitstream ({new FileInfo(binPath).Length} bytes, Fmax={(fmax?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a")} MHz).");
        }, token);

        return new Ice40BuildResult(campaignResult, fmax, binPath, ascPath, jsonPath, lutCount, dffCount);
    }
}
