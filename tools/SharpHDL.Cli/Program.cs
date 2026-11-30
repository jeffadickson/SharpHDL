using System.Text.Json;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Tooling;

namespace SharpHDL.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0];
        var opts = ParseOptions(args.Skip(1).ToArray());

        return cmd switch
        {
            "list" => RunList(),
            "build-tang20k" => await RunBuildTang20K(opts, cts.Token),
            "flash" => await RunFlash(opts, cts.Token),
            _ => UnknownCommand(cmd)
        };
    }

    private static int RunList()
    {
        var descriptors = new[]
        {
            ToolCommandRegistry.Command.Descriptor,
            Ice40BitstreamRunner.Command.Descriptor,
            GowinBitstreamRunner.Command.Descriptor,
            VeloFormalRunner.Command.Descriptor,
            VerilatorRunner.Command.Descriptor
        };
        Console.WriteLine(JsonSerializer.Serialize(descriptors, JsonOpts));
        return 0;
    }

    private static async Task<int> RunBuildTang20K(Dictionary<string, string> opts, CancellationToken token)
    {
        string boardName = opts.GetValueOrDefault("board", "nano");
        string socKind = opts.GetValueOrDefault("soc", "rv32");
        string outDir = opts.GetValueOrDefault("out", Path.Combine(Environment.CurrentDirectory, "tang20k-out"));
        opts.TryGetValue("toolchain", out string? toolchainDir);

        BoardPlatform platform = boardName.ToLowerInvariant() switch
        {
            "nano" or "tangnano20k" => new TangNano20KPlatform(),
            "primer" or "tangprimer20k" => new TangPrimer20KPlatform(),
            _ => throw new ArgumentException($"Unknown Tang 20K board '{boardName}'. Use 'nano' or 'primer'.")
        };

        IElaboratable soc = socKind.ToLowerInvariant() switch
        {
            "rv32" => new Tang20KRv32Soc(),
            "proof" => new Tang20KProofSoc(),
            _ => throw new ArgumentException($"Unknown SoC '{socKind}'. Use 'rv32' or 'proof'.")
        };

        string topName = $"{platform.Name}{(socKind.Equals("rv32", StringComparison.OrdinalIgnoreCase) ? "Rv32Soc" : "ProofSoc")}";
        var pkg = platform.Build(soc, topName);

        Directory.CreateDirectory(outDir);
        string rtlilPath = Path.Combine(outDir, $"{topName}.il");
        string cstPath = Path.Combine(outDir, $"{topName}.cst");
        string verilogPath = Path.Combine(outDir, $"{topName}.v");
        await File.WriteAllTextAsync(rtlilPath, RtlilEmitter.Emit(pkg.Design), token);
        await File.WriteAllTextAsync(cstPath, pkg.Constraints, token);
        await File.WriteAllTextAsync(verilogPath, MultiDomainVerilogEmitter.Emit(pkg.Design), token);

        // Emit matching CSR spec artifacts (CSV + SystemRDL + C header) for VeloFormal regcheck & firmware.
        var csrBank = new CsrRegisterBank(socKind.Equals("rv32", StringComparison.OrdinalIgnoreCase)
            ? Tang20KRv32Soc.SocCsrMap
            : Tang20KProofSoc.StandardCsrMap);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.csv"), csrBank.EmitRegCheckCsv(), token);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.rdl"), csrBank.EmitSystemRdl(topName), token);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{topName}_csr.h"), csrBank.EmitCHeader(topName), token);

        string evDir = Path.Combine(outDir, "build-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        var res = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
            rtlilPath, cstPath, topName, pkg.Device, pkg.Family!, pkg.ClockFrequencyMHz,
            evDir, ToolchainBinDirectory: toolchainDir), token);

        Console.WriteLine(JsonSerializer.Serialize(res, JsonOpts));
        return res.Campaign.Status == CampaignStatus.Success ? 0 : 1;
    }

    private static async Task<int> RunFlash(Dictionary<string, string> opts, CancellationToken token)
    {
        if (!opts.TryGetValue("bitstream", out string? fsPath) || !File.Exists(fsPath))
        {
            Console.Error.WriteLine("Missing or nonexistent --bitstream <.fs> file.");
            return 2;
        }
        string board = opts.GetValueOrDefault("board", "tangnano20k");
        string? loader = BuildCampaign.ResolveExecutable("openFPGALoader");
        if (loader is null)
        {
            Console.Error.WriteLine("MissingDependency: openFPGALoader not found on PATH.");
            return 3;
        }

        string evDir = Path.Combine(Path.GetTempPath(), "sharphdl-flash-" + Guid.NewGuid().ToString("N"));
        var run = await HdlToolRunner.RunAsync(
            loader,
            ["-b", board, Path.GetFullPath(fsPath)],
            Environment.CurrentDirectory,
            evDir,
            TimeSpan.FromSeconds(60),
            token);
        Console.WriteLine(JsonSerializer.Serialize(run, JsonOpts));
        return run.Status == ToolRunStatus.Success ? 0 : 1;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                string key = args[i][2..];
                string val = (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ? args[++i]
                    : "true";
                map[key] = val;
            }
        }
        return map;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'.");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("SharpHDL CLI — Amaranth-style C# RTL, VeloFormal verification, and Tang 20K bitstream builder");
        Console.WriteLine("Commands:");
        Console.WriteLine("  list                                                List shared command descriptors (JSON)");
        Console.WriteLine("  build-tang20k --board nano|primer --soc rv32|proof  Emit RTLIL/CST/Verilog/CSRs and pack .fs bitstream");
        Console.WriteLine("                --out <dir> [--toolchain <binDir>]");
        Console.WriteLine("  flash --board tangnano20k|tangprimer20k             Program a Tang 20K board via openFPGALoader");
        Console.WriteLine("        --bitstream <file.fs>");
    }
}
