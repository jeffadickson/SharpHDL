using System.Globalization;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for invoking VeloFormal against SharpHDL-generated Verilog/SystemVerilog and .vfc contracts.</summary>
public sealed record VeloFormalRequest(
    string Mode,
    string RtlPath,
    string EvidenceDirectory,
    string? SpecPath = null,
    string? TopModule = null,
    string? Engine = null,
    int? Depth = null,
    string? GraySignal = null,
    string? ExecutablePath = null,
    int TimeoutMilliseconds = 120_000,
    bool MultiClock = false);

/// <summary>
/// Shared railway command wrapping <c>veloformal</c> (<c>contract</c>, <c>prove</c>, <c>bmc</c>,
/// <c>cdc</c>, <c>autocheck</c>, <c>cover</c>) for both CLI and MCP adapters.
/// </summary>
public static class VeloFormalRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedModes = new(StringComparer.Ordinal)
    {
        "contract", "prove", "bmc", "cdc", "autocheck", "cover"
    };

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.formal.veloformal",
        McpName: "sharphdl_formal_veloformal",
        Description: "Run VeloFormal formal verification (contract, prove, bmc, cdc, autocheck, cover) on SharpHDL RTL.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<VeloFormalRequest, CampaignResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Execute VeloFormal in the requested mode and publish typed campaign outcomes and logs.</summary>
    public static Task<CampaignResult> RunAsync(VeloFormalRequest request, CancellationToken token = default) =>
        BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.Mode) || !AllowedModes.Contains(request.Mode))
                return campaign.Result(CampaignStatus.InvalidInput, $"Unsupported VeloFormal mode '{request.Mode}'. Allowed: {string.Join(", ", AllowedModes)}.");
            if (string.IsNullOrWhiteSpace(request.RtlPath) || !File.Exists(request.RtlPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"RTL file not found: '{request.RtlPath}'.");
            if (request.Mode == "contract" && (string.IsNullOrWhiteSpace(request.SpecPath) || !File.Exists(request.SpecPath)))
                return campaign.Result(CampaignStatus.InvalidInput, $"Contract mode requires an existing .vfc spec file: '{request.SpecPath}'.");
            if (request.TopModule is not null && !ValidId.IsMatch(request.TopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid TopModule identifier: '{request.TopModule}'.");
            if (request.GraySignal is not null && !ValidId.IsMatch(request.GraySignal))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid GraySignal identifier: '{request.GraySignal}'.");
            if (request.Depth is <= 0 or > 1024)
                return campaign.Result(CampaignStatus.InvalidInput, "Depth must be in 1..1024.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            string exeQuery = string.IsNullOrWhiteSpace(request.ExecutablePath) ? "veloformal" : request.ExecutablePath;
            string? exe = BuildCampaign.ResolveExecutable(exeQuery);
            if (exe is null)
                return campaign.Result(CampaignStatus.MissingDependency, $"VeloFormal executable not found: '{exeQuery}'.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            var args = new List<string> { request.Mode, Path.GetFullPath(request.RtlPath) };
            if (!string.IsNullOrWhiteSpace(request.SpecPath))
            {
                args.Add("--spec");
                args.Add(Path.GetFullPath(request.SpecPath));
            }
            if (!string.IsNullOrWhiteSpace(request.TopModule))
            {
                args.Add("--top");
                args.Add(request.TopModule);
            }
            if (!string.IsNullOrWhiteSpace(request.Engine))
            {
                args.Add("--engine");
                args.Add(request.Engine);
            }
            if (request.Depth is int depth)
            {
                args.Add("--depth");
                args.Add(depth.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(request.GraySignal))
            {
                args.Add("--gray");
                args.Add(request.GraySignal);
            }
            if (request.MultiClock)
                args.Add("--multiclock");

            string stageDir = Path.Combine(request.EvidenceDirectory, $"veloformal-{request.Mode}");
            campaign.EnterStage($"veloformal.{request.Mode}", stageDir);
            var run = await HdlToolRunner.RunAsync(
                exe,
                args,
                request.EvidenceDirectory,
                stageDir,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (run.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(run);

            return campaign.Result(
                CampaignStatus.Success,
                $"VeloFormal '{request.Mode}' passed for {Path.GetFileName(request.RtlPath)}.");
        }, token);
}
