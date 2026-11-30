using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpHDL.Tooling;

/// <summary>
/// Typed request for certifying translation validation between a golden reference RTL file
/// and a pipelined/lowered implementation RTL file via <c>veloformal equiv</c> plus optional
/// Dafny-aligned retiming witness verification.
/// </summary>
public sealed record CertifyEquivRequest(
    string GoldRtlPath,
    string GateRtlPath,
    int LatencyGold,
    string EvidenceDirectory,
    string? GoldTopModule = null,
    string? GateTopModule = null,
    int LatencyGate = 0,
    int? SkipCycles = null,
    int Depth = 20,
    string Engine = "auto",
    string? RetimingWitnessJsonPath = null,
    string? VeloFormalExecutablePath = null,
    int TimeoutMilliseconds = 120_000);

/// <summary>
/// Structured outcome of a certifying hardware compilation equivalence proof, including
/// SHA-256 digests of all verified artifacts and the path to the published proof bundle.
/// </summary>
public sealed record CertifyEquivResult(
    CampaignResult Campaign,
    bool Equivalent,
    bool WitnessValid,
    int LatencyGold,
    string? GoldSha256,
    string? GateSha256,
    string? WitnessSha256,
    string? BundlePath,
    string? CounterexampleVcdPath);

/// <summary>
/// Certifying compiler railway command (<c>sharphdl.certify.equiv</c>).
/// Validates the optional Dafny-aligned retiming schedule witness at the .NET boundary,
/// runs <c>veloformal equiv</c> with exact latency alignment, hashes all verified artifacts,
/// and atomically publishes <c>certification-bundle.json</c> only after mathematical proof succeeds.
/// </summary>
public static class CertifyingBuildRunner
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedEngines = new(StringComparer.Ordinal) { "auto", "kind", "pdr" };

    /// <summary>Stable discovery metadata for CLI and MCP adapters.</summary>
    public static readonly ToolCommandDescriptor Descriptor = new(
        Id: "sharphdl.certify.equiv",
        McpName: "sharphdl_certify_equiv",
        Description: "Run certifying translation validation (Dafny retiming schedule check + veloformal equiv + SHA-256 proof bundle) between golden and lowered RTL.");

    /// <summary>Shared typed registration consumed by CLI and MCP hosts.</summary>
    public static readonly RegisteredCommand<CertifyEquivRequest, CertifyEquivResult> Command =
        new(Descriptor, RunAsync);

    /// <summary>Execute certifying equivalence validation and atomically publish a SHA-256 proof bundle on success.</summary>
    public static async Task<CertifyEquivResult> RunAsync(CertifyEquivRequest request, CancellationToken token = default)
    {
        bool equivalent = false;
        bool witnessValid = true;
        string? goldSha = null;
        string? gateSha = null;
        string? witnessSha = null;
        string? bundlePath = null;
        string? cexVcdPath = null;

        var campaignResult = await BuildCampaign.ExecuteAsync(Descriptor.Id, async campaign =>
        {
            if (request is null)
                return campaign.Result(CampaignStatus.InvalidInput, "Request is required.");
            if (string.IsNullOrWhiteSpace(request.GoldRtlPath) || !File.Exists(request.GoldRtlPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Gold RTL file not found: '{request.GoldRtlPath}'.");
            if (string.IsNullOrWhiteSpace(request.GateRtlPath) || !File.Exists(request.GateRtlPath))
                return campaign.Result(CampaignStatus.InvalidInput, $"Gate RTL file not found: '{request.GateRtlPath}'.");
            if (request.LatencyGold is < 0 or > 256 || request.LatencyGate is < 0 or > 256)
                return campaign.Result(CampaignStatus.InvalidInput, "LatencyGold and LatencyGate must be in 0..256.");
            if (request.SkipCycles is < 0 or > 256)
                return campaign.Result(CampaignStatus.InvalidInput, "SkipCycles must be in 0..256.");
            if (request.Depth is < 1 or > 1024)
                return campaign.Result(CampaignStatus.InvalidInput, "Depth must be in 1..1024.");
            if (string.IsNullOrWhiteSpace(request.Engine) || !AllowedEngines.Contains(request.Engine))
                return campaign.Result(CampaignStatus.InvalidInput, $"Unsupported engine '{request.Engine}'. Allowed: auto, kind, pdr.");
            if (request.GoldTopModule is not null && !ValidId.IsMatch(request.GoldTopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid GoldTopModule identifier: '{request.GoldTopModule}'.");
            if (request.GateTopModule is not null && !ValidId.IsMatch(request.GateTopModule))
                return campaign.Result(CampaignStatus.InvalidInput, $"Invalid GateTopModule identifier: '{request.GateTopModule}'.");
            if (request.TimeoutMilliseconds is < 1000 or > 600_000)
                return campaign.Result(CampaignStatus.InvalidInput, "TimeoutMilliseconds must be in 1000..600000.");

            // Preflight: validate optional RetimingWitness JSON against exact PipelineRetiming.ValidSchedule invariant.
            if (!string.IsNullOrWhiteSpace(request.RetimingWitnessJsonPath))
            {
                if (!File.Exists(request.RetimingWitnessJsonPath))
                    return campaign.Result(CampaignStatus.InvalidInput, $"Retiming witness file not found: '{request.RetimingWitnessJsonPath}'.");
                var (ok, reason) = ValidateRetimingWitnessJson(request.RetimingWitnessJsonPath, request.LatencyGold);
                if (!ok)
                {
                    witnessValid = false;
                    return campaign.Result(CampaignStatus.InvalidInput, $"Retiming witness invariant failed: {reason}");
                }
            }

            string exeQuery = string.IsNullOrWhiteSpace(request.VeloFormalExecutablePath) ? "veloformal" : request.VeloFormalExecutablePath;
            string? exe = BuildCampaign.ResolveExecutable(exeQuery);
            if (exe is null)
                return campaign.Result(CampaignStatus.MissingDependency, $"VeloFormal executable not found: '{exeQuery}'.");

            var beginError = campaign.Begin(request.EvidenceDirectory);
            if (beginError is not null) return beginError;

            string goldFull = Path.GetFullPath(request.GoldRtlPath);
            string gateFull = Path.GetFullPath(request.GateRtlPath);
            goldSha = ComputeSha256Hex(goldFull);
            gateSha = ComputeSha256Hex(gateFull);
            if (!string.IsNullOrWhiteSpace(request.RetimingWitnessJsonPath))
                witnessSha = ComputeSha256Hex(Path.GetFullPath(request.RetimingWitnessJsonPath));

            string stageDir = Path.Combine(request.EvidenceDirectory, "certify-equiv");
            string candidateCex = Path.Combine(request.EvidenceDirectory, "counterexample.vcd");
            campaign.EnterStage("veloformal.equiv", stageDir);

            var args = new List<string>
            {
                "equiv",
                "--gold", goldFull,
                "--gate", gateFull,
                "--latency-gold", request.LatencyGold.ToString(CultureInfo.InvariantCulture),
                "--engine", request.Engine,
                "--depth", request.Depth.ToString(CultureInfo.InvariantCulture),
                "--vcd", candidateCex
            };
            if (request.LatencyGate > 0)
            {
                args.Add("--latency-gate");
                args.Add(request.LatencyGate.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(request.GoldTopModule))
            {
                args.Add("--gold-top");
                args.Add(request.GoldTopModule);
            }
            if (!string.IsNullOrWhiteSpace(request.GateTopModule))
            {
                args.Add("--gate-top");
                args.Add(request.GateTopModule);
            }
            if (request.SkipCycles is int sc)
            {
                args.Add("--skip-cycles");
                args.Add(sc.ToString(CultureInfo.InvariantCulture));
            }

            var run = await HdlToolRunner.RunAsync(
                exe,
                args,
                request.EvidenceDirectory,
                stageDir,
                TimeSpan.FromMilliseconds(request.TimeoutMilliseconds),
                campaign.Token);

            if (File.Exists(candidateCex))
                cexVcdPath = candidateCex;

            if (run.Status != ToolRunStatus.Success)
                return campaign.ToolFailure(run);

            equivalent = true;

            // Atomically publish certification-bundle.json only after proof succeeds.
            string targetBundle = Path.Combine(request.EvidenceDirectory, "certification-bundle.json");
            string pendingBundle = targetBundle + ".pending";
            var bundleDoc = new
            {
                schema = "sharphdl.certify.v1",
                certifiedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                equivalent = true,
                witnessValid,
                engine = request.Engine,
                depth = request.Depth,
                latencyGold = request.LatencyGold,
                latencyGate = request.LatencyGate,
                gold = new { path = goldFull, top = request.GoldTopModule, sha256 = goldSha },
                gate = new { path = gateFull, top = request.GateTopModule, sha256 = gateSha },
                retimingWitness = string.IsNullOrWhiteSpace(request.RetimingWitnessJsonPath)
                    ? null
                    : new { path = Path.GetFullPath(request.RetimingWitnessJsonPath), sha256 = witnessSha }
            };
            await File.WriteAllTextAsync(
                pendingBundle,
                JsonSerializer.Serialize(bundleDoc, new JsonSerializerOptions { WriteIndented = true }),
                campaign.Token);
            File.Move(pendingBundle, targetBundle, overwrite: true);
            bundlePath = targetBundle;

            return campaign.Result(
                CampaignStatus.Success,
                $"Certified EQUIVALENT (latencyGold={request.LatencyGold}, goldSha={goldSha[..12]}, gateSha={gateSha[..12]}).");
        }, token);

        return new CertifyEquivResult(
            campaignResult,
            equivalent,
            witnessValid,
            request?.LatencyGold ?? 0,
            goldSha,
            gateSha,
            witnessSha,
            bundlePath,
            cexVcdPath);
    }

    private static (bool Ok, string Reason) ValidateRetimingWitnessJson(string path, int expectedLatency)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            int opDepth = GetIntProp(root, "operatorDepth", "OperatorDepth");
            int totalLatency = GetIntProp(root, "totalLatency", "TotalLatency");
            if (totalLatency < opDepth)
                return (false, $"totalLatency ({totalLatency}) < operatorDepth ({opDepth}).");
            if (totalLatency != expectedLatency)
                return (false, $"witness totalLatency ({totalLatency}) does not match request LatencyGold ({expectedLatency}).");

            if (TryGetProp(root, "stageEdges", "StageEdges", out var edges) && edges.ValueKind == JsonValueKind.Array)
            {
                foreach (var edge in edges.EnumerateArray())
                {
                    int from = GetIntProp(edge, "fromStage", "FromStage");
                    int to = GetIntProp(edge, "toStage", "ToStage");
                    if (from < 0 || from >= to || to > totalLatency)
                        return (false, $"non-monotonic stage edge ({from} -> {to}) for latency {totalLatency}.");
                }
            }
            return (true, "ok");
        }
        catch (Exception ex)
        {
            return (false, $"malformed JSON: {ex.Message}");
        }
    }

    private static bool TryGetProp(JsonElement obj, string camel, string pascal, out JsonElement value) =>
        obj.TryGetProperty(camel, out value) || obj.TryGetProperty(pascal, out value);

    private static int GetIntProp(JsonElement obj, string camel, string pascal) =>
        TryGetProp(obj, camel, pascal, out var v) && v.TryGetInt32(out int i) ? i : -1;

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
