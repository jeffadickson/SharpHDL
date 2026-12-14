using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpHDL.Tooling;

namespace SharpHDL.Provenance;

/// <summary>Existing workspace for generated/vscode output.</summary>
public sealed record ProvenanceRequest(string Workspace);

/// <summary>Output file and exact source mapping count when generation succeeded.</summary>
public sealed record ProvenanceResult(int ExitCode, string Diagnostic, string? Rtl = null, int? Mappings = null);

/// <summary>Generate the scheduled polynomial and its Portable PDB map.</summary>
public static class ProvenanceCommand
{
    /// <summary>Both console and MCP replace the same generated file pair.</summary>
    public static RegisteredCommand<ProvenanceRequest, ProvenanceResult> Command { get; } =
        new(new("sharphdl.provenance.generate", "sharphdl_provenance_generate",
            "Replace scheduled polynomial RTL and source map under generated/vscode. No undo."),
            (request, token) => Task.FromResult(Generate(request, token)));

    private static ProvenanceResult Generate(ProvenanceRequest? request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request?.Workspace) || !Directory.Exists(request.Workspace))
            return new(2, "An existing workspace directory is required.");
        try
        {
            var root = Path.GetFullPath(request.Workspace);
            var target = Path.Combine(root, "generated/vscode/ScheduledPolynomial1.v");
            var module = ScheduledPipeline.Build(out _);
            token.ThrowIfCancellationRequested();
            using var map = JsonDocument.Parse(HardwareSourceProvenance.Write(module, target, root));
            return new(0, "Generated RTL and source map.", target,
                map.RootElement.GetProperty("mappings").GetArrayLength());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(1, ex.Message);
        }
    }
}
