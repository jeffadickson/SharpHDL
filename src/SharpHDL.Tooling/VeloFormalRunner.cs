using System.Globalization;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for invoking VeloFormal against SharpHDL-generated Verilog/SystemVerilog, .vfc contracts, and CSR specs.</summary>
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
    bool MultiClock = false,
    string? ReportPath = null,
    string? GateRtlPath = null,
    string? GateTopModule = null,
    int? LatencyGold = null,
    int? LatencyGate = null,
    int? SkipCycles = null,
    string? ResetSignal = null,
    bool? ResetActiveLow = null,
    string? WrEnSignal = null,
    string? RdEnSignal = null,
    string? AddrSignal = null,
    string? WDataSignal = null,
    string? RDataSignal = null,
    string? FsmSignal = null,
    bool CheckOverflow = false,
    string? VcdDirectory = null,
    string? VcdPath = null,
    IReadOnlyList<string>? XTargetSignals = null,
    IReadOnlyList<string>? XSourceSignals = null);

/// <summary>
/// Shared railway command wrapping <c>veloformal</c> (<c>contract</c>, <c>prove</c>, <c>bmc</c>,
/// <c>cdc</c>, <c>autocheck</c>, <c>cover</c>, <c>covercheck</c>, <c>xcheck</c>, <c>regcheck</c>, <c>equiv</c>)
/// for both CLI and MCP adapters.
/// </summary>
public static class VeloFormalRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedModes = new(StringComparer.Ordinal)
    {
        "contract", "prove", "bmc", "cdc", "autocheck", "cover", "covercheck", "xcheck", "regcheck", "equiv"
    };

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.formal.veloformal",
        McpName: "sharphdl_formal_veloformal",
        Description: "Run VeloFormal formal verification (contract, prove, bmc, cdc, autocheck, cover, covercheck, xcheck, regcheck, equiv) on SharpHDL RTL.");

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
            if (request.Mode is "contract" or "regcheck" && (string.IsNullOrWhiteSpace(request.SpecPath) || !File.Exists(request.SpecPath)))
                return campaign.Result(CampaignStatus.InvalidInput, $"Mode '{request.Mode}' requires an existing spec file: '{request.SpecPath}'.");
            if (request.Mode == "equiv" && (string.IsNullOrWhiteSpace(request.GateRtlPath) || !File.Exists(request.GateRtlPath)))
                return campaign.Result(CampaignStatus.InvalidInput, $"Equiv mode requires an existing GateRtlPath: '{request.GateRtlPath}'.");

            foreach (var (name, val) in new (string, string?)[]
            {
                ("TopModule", request.TopModule),
                ("GateTopModule", request.GateTopModule),
                ("GraySignal", request.GraySignal),
                ("ResetSignal", request.ResetSignal),
                ("WrEnSignal", request.WrEnSignal),
                ("RdEnSignal", request.RdEnSignal),
                ("AddrSignal", request.AddrSignal),
                ("WDataSignal", request.WDataSignal),
                ("RDataSignal", request.RDataSignal),
                ("FsmSignal", request.FsmSignal)
            })
            {
                if (val is not null && !ValidId.IsMatch(val))
                    return campaign.Result(CampaignStatus.InvalidInput, $"Invalid {name} identifier: '{val}'.");
            }

            if (request.Depth is <= 0 or > 1024)
                return campaign.Result(CampaignStatus.InvalidInput, "Depth must be in 1..1024.");
            if (request.LatencyGold is < 0 or > 256 || request.LatencyGate is < 0 or > 256 || request.SkipCycles is < 0 or > 256)
                return campaign.Result(CampaignStatus.InvalidInput, "Latency/SkipCycles must be in 0..256.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            string exeQuery = string.IsNullOrWhiteSpace(request.ExecutablePath) ? "veloformal" : request.ExecutablePath;
            string? exe = BuildCampaign.ResolveExecutable(exeQuery);
            if (exe is null)
                return campaign.Result(CampaignStatus.MissingDependency, $"VeloFormal executable not found: '{exeQuery}'.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            var args = new List<string> { request.Mode };
            if (request.Mode == "equiv")
            {
                args.Add("--gold");
                args.Add(Path.GetFullPath(request.RtlPath));
                args.Add("--gate");
                args.Add(Path.GetFullPath(request.GateRtlPath!));
                if (!string.IsNullOrWhiteSpace(request.TopModule))
                {
                    args.Add("--gold-top");
                    args.Add(request.TopModule);
                }
                if (!string.IsNullOrWhiteSpace(request.GateTopModule))
                {
                    args.Add("--gate-top");
                    args.Add(request.GateTopModule);
                }
                if (request.LatencyGold is int lg)
                {
                    args.Add("--latency-gold");
                    args.Add(lg.ToString(CultureInfo.InvariantCulture));
                }
                if (request.LatencyGate is int lgt)
                {
                    args.Add("--latency-gate");
                    args.Add(lgt.ToString(CultureInfo.InvariantCulture));
                }
                if (request.SkipCycles is int sc)
                {
                    args.Add("--skip-cycles");
                    args.Add(sc.ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                args.Add(Path.GetFullPath(request.RtlPath));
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
                if (request.MultiClock)
                    args.Add("--multiclock");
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
            if (!string.IsNullOrWhiteSpace(request.ReportPath))
            {
                args.Add("--report");
                args.Add(Path.GetFullPath(request.ReportPath));
            }
            if (request.Mode == "regcheck")
            {
                if (!string.IsNullOrWhiteSpace(request.ResetSignal)) { args.Add("--rst"); args.Add(request.ResetSignal); }
                if (request.ResetActiveLow is bool ral) { args.Add("--rst-active-low"); args.Add(ral ? "true" : "false"); }
                if (!string.IsNullOrWhiteSpace(request.WrEnSignal)) { args.Add("--wr-en"); args.Add(request.WrEnSignal); }
                if (!string.IsNullOrWhiteSpace(request.RdEnSignal)) { args.Add("--rd-en"); args.Add(request.RdEnSignal); }
                if (!string.IsNullOrWhiteSpace(request.AddrSignal)) { args.Add("--addr"); args.Add(request.AddrSignal); }
                if (!string.IsNullOrWhiteSpace(request.WDataSignal)) { args.Add("--wdata"); args.Add(request.WDataSignal); }
                if (!string.IsNullOrWhiteSpace(request.RDataSignal)) { args.Add("--rdata"); args.Add(request.RDataSignal); }
            }
            if (request.Mode == "autocheck")
            {
                if (request.CheckOverflow) args.Add("--check-overflow");
                if (!string.IsNullOrWhiteSpace(request.FsmSignal)) { args.Add("--fsm"); args.Add(request.FsmSignal); }
            }
            if (request.Mode == "xcheck")
            {
                if (request.SkipCycles is int xsc)
                {
                    args.Add("--skip-cycles");
                    args.Add(xsc.ToString(CultureInfo.InvariantCulture));
                }
                if (request.XTargetSignals is not null)
                {
                    foreach (var t in request.XTargetSignals)
                    {
                        if (!ValidId.IsMatch(t))
                            return campaign.Result(CampaignStatus.InvalidInput, $"Invalid XTargetSignal identifier: '{t}'.");
                        args.Add("--target");
                        args.Add(t);
                    }
                }
                if (request.XSourceSignals is not null)
                {
                    foreach (var s in request.XSourceSignals)
                    {
                        if (!ValidId.IsMatch(s))
                            return campaign.Result(CampaignStatus.InvalidInput, $"Invalid XSourceSignal identifier: '{s}'.");
                        args.Add("--x-source");
                        args.Add(s);
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(request.VcdDirectory))
            {
                string fullVcdDir = Path.GetFullPath(request.VcdDirectory);
                Directory.CreateDirectory(fullVcdDir);
                args.Add("--vcd-dir");
                args.Add(fullVcdDir);
            }
            if (!string.IsNullOrWhiteSpace(request.VcdPath))
            {
                args.Add("--vcd");
                args.Add(Path.GetFullPath(request.VcdPath));
            }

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
