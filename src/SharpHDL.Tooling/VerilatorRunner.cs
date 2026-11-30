using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>Typed request for invoking Verilator (<c>lint</c> or C++ <c>sim</c> testbench compilation and execution).</summary>
public sealed record VerilatorRequest(
    string Mode,
    string RtlPath,
    string TopModule,
    string EvidenceDirectory,
    string? TestbenchCppPath = null,
    string? ToolchainBinDirectory = null,
    int TimeoutMilliseconds = 180_000);

/// <summary>Structured outcome of a Verilator lint or C++ simulation run.</summary>
public sealed record VerilatorResult(
    CampaignResult Campaign,
    string? SimulationStdout,
    string? ExecutablePath);

/// <summary>
/// Shared railway command wrapping Verilator (<c>lint</c> and C++ <c>sim</c> builds)
/// with preflight validation, cancellation, and retained build/sim evidence.
/// </summary>
public static class VerilatorRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.sim.verilator",
        McpName: "sharphdl_sim_verilator",
        Description: "Run Verilator lint or compile and execute a Verilator C++ simulation testbench on SharpHDL Verilog.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<VerilatorRequest, VerilatorResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Execute Verilator in <c>lint</c> or <c>sim</c> mode and return structured campaign outcomes.</summary>
    public static async Task<VerilatorResult> RunAsync(VerilatorRequest request, CancellationToken token = default)
    {
        string? simStdout = null;
        string? simExe = null;

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (request.Mode is not ("lint" or "sim"))
                return campaign.Result(CampaignStatus.InvalidInput, $"Unsupported Verilator mode '{request.Mode}'. Allowed: lint, sim.");
            if (string.IsNullOrWhiteSpace(request.RtlPath) || !File.Exists(request.RtlPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"RTL file not found: '{request.RtlPath}'.");
            if (string.IsNullOrWhiteSpace(request.TopModule) || !ValidId.IsMatch(request.TopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid TopModule identifier: '{request.TopModule}'.");
            if (request.Mode == "sim" && (string.IsNullOrWhiteSpace(request.TestbenchCppPath) || !File.Exists(request.TestbenchCppPath)))
                return campaign.Result(CampaignStatus.InvalidInput, $"Sim mode requires an existing C++ testbench file: '{request.TestbenchCppPath}'.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            string? verilator = null;
            if (!string.IsNullOrWhiteSpace(request.ToolchainBinDirectory))
            {
                string cand = Path.Combine(request.ToolchainBinDirectory, "verilator");
                if (File.Exists(cand)) verilator = Path.GetFullPath(cand);
            }
            verilator ??= BuildCampaign.ResolveExecutable("verilator");
            if (verilator is null)
                return campaign.Result(CampaignStatus.MissingDependency, "verilator not found.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            string outDir = request.EvidenceDirectory;
            string rtlFull = Path.GetFullPath(request.RtlPath);

            if (request.Mode == "lint")
            {
                string lintEv = Path.Combine(outDir, "stage-verilator-lint");
                campaign.EnterStage("verilator-lint", lintEv);
                var lintRun = await HdlToolRunner.RunAsync(
                    verilator,
                    ["--lint-only", "-Wall", "-Wno-DECLFILENAME", "-Wno-UNUSEDSIGNAL", "-Wno-WIDTHEXPAND", "-Wno-WIDTHTRUNC", "--top-module", request.TopModule, rtlFull],
                    outDir,
                    lintEv,
                    TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                    campaign.Token);
                if (lintRun.Status != ToolRunStatus.Success)
                    return campaign.ToolFailure(lintRun);

                return campaign.Result(CampaignStatus.Success, $"Verilator lint passed for {request.TopModule}.");
            }

            // Stage 1: Build C++ simulation executable via Verilator.
            string objDir = Path.Combine(outDir, "obj_dir");
            string buildEv = Path.Combine(outDir, "stage-verilator-build");
            campaign.EnterStage("verilator-build", buildEv);
            var buildRun = await HdlToolRunner.RunAsync(
                verilator,
                [
                    "--cc", "--exe", "--build", "-j", "0",
                    "-Wno-DECLFILENAME", "-Wno-UNUSEDSIGNAL", "-Wno-WIDTHEXPAND", "-Wno-WIDTHTRUNC",
                    "--Mdir", objDir,
                    "--top-module", request.TopModule,
                    rtlFull,
                    Path.GetFullPath(request.TestbenchCppPath!)
                ],
                outDir,
                buildEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (buildRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(buildRun);

            simExe = Path.Combine(objDir, $"V{request.TopModule}");
            if (!File.Exists(simExe))
                return campaign.Result(CampaignStatus.Failed, $"Verilator build succeeded but executable not found at '{simExe}'.");

            // Stage 2: Execute compiled C++ simulation binary.
            string runEv = Path.Combine(outDir, "stage-verilator-run");
            campaign.EnterStage("verilator-run", runEv);
            var simRun = await HdlToolRunner.RunAsync(
                simExe,
                [],
                outDir,
                runEv,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);
            if (simRun.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(simRun);

            simStdout = await File.ReadAllTextAsync(Path.Combine(runEv, "stdout.bin"), campaign.Token);
            return campaign.Result(CampaignStatus.Success, $"Verilator C++ simulation passed for {request.TopModule}.");
        }, token);

        return new VerilatorResult(campaignResult, simStdout, simExe);
    }
}
