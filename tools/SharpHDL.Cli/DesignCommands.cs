using SharpHDL.Tooling;
using System.Collections.ObjectModel;

namespace SharpHDL.Cli;

/// <summary>Options shared by design tools. Paths resolve in the invoking process.</summary>
public sealed record DesignRequest(
    string? Design = null,
    string? Out = null,
    string? Backend = null,
    string? Cycles = null,
    string? Vcd = null,
    string? SnapshotIn = null,
    string? SnapshotOut = null,
    string? Script = null,
    string? Board = null,
    string? Soc = null,
    string? Toolchain = null,
    string? Bitstream = null)
{
    internal static DesignRequest From(Dictionary<string,string> options) => new(
        options.GetValueOrDefault("design"),
        options.GetValueOrDefault("out"),
        options.GetValueOrDefault("backend"),
        options.GetValueOrDefault("cycles"),
        options.GetValueOrDefault("vcd"),
        options.GetValueOrDefault("snapshot-in"),
        options.GetValueOrDefault("snapshot-out"),
        options.GetValueOrDefault("script"),
        options.GetValueOrDefault("board"),
        options.GetValueOrDefault("soc"),
        options.GetValueOrDefault("toolchain"),
        options.GetValueOrDefault("bitstream"));

    internal Dictionary<string,string> Options()
    {
        var options = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (Design != null) options["design"] = Design;
        if (Out != null) options["out"] = Out;
        if (Backend != null) options["backend"] = Backend;
        if (Cycles != null) options["cycles"] = Cycles;
        if (Vcd != null) options["vcd"] = Vcd;
        if (SnapshotIn != null) options["snapshot-in"] = SnapshotIn;
        if (SnapshotOut != null) options["snapshot-out"] = SnapshotOut;
        if (Script != null) options["script"] = Script;
        if (Board != null) options["board"] = Board;
        if (Soc != null) options["soc"] = Soc;
        if (Toolchain != null) options["toolchain"] = Toolchain;
        if (Bitstream != null) options["bitstream"] = Bitstream;
        return options;
    }
}

/// <summary>Per-invocation console payload and diagnostics. Zero means success.</summary>
public sealed record DesignResult(int ExitCode, string Output, string Error);

/// <summary>Design commands shared by the console and MCP without global console redirection.</summary>
public static class DesignCommands
{
    /// <summary>Stable verb registrations. Automated debugging requires a script.</summary>
    public static IReadOnlyDictionary<string, RegisteredCommand<DesignRequest, DesignResult>> All { get; } =
        new ReadOnlyDictionary<string, RegisteredCommand<DesignRequest, DesignResult>>(
            new[] { "list", "elaborate", "simulate", "diagram", "inspect", "debug-tui", "build-tang20k", "flash" }
            .ToDictionary(verb => verb, verb => new RegisteredCommand<DesignRequest, DesignResult>(
                new("sharphdl.design." + verb, "sharphdl_design_" + verb.Replace('-', '_'),
                    "SharpHDL " + verb + ". " + (verb == "flash" ? "Programs a physical board. No undo." :
                     verb == "debug-tui" ? "Requires a noninteractive Script." : "Returns output and exit code.")),
                (request, token) => Invoke(verb, request, token)), StringComparer.Ordinal));

    private static async Task<DesignResult> Invoke(string verb, DesignRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request is null || verb == "debug-tui" && string.IsNullOrWhiteSpace(request.Script))
            return new(2, "", "Missing request or debug script.");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            int code = await new Program(stdout, stderr).Execute(verb, request.Options(), token);
            return new(code, stdout.ToString(), stderr.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new(1, stdout.ToString(), error.Message);
        }
    }
}
