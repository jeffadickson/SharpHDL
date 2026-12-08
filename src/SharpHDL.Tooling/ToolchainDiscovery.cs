using System.Collections.ObjectModel;
using System.Text;

namespace SharpHDL.Tooling;

/// <summary>Structured discovery outcome for an external HDL, synthesis, formal, or container tool.</summary>
/// <param name="ToolName">Requested executable name (without platform extension unless supplied).</param>
/// <param name="Found">True only when an existing executable file was resolved.</param>
/// <param name="ExecutablePath">Full resolved path when found; null otherwise.</param>
/// <param name="Source">Discovery channel that resolved the tool (for example <c>explicit-file</c>, <c>env:SHARPHDL_YOSYS</c>, <c>PATH</c>).</param>
/// <param name="Diagnostic">Diagnostic message explaining which locations were probed when missing.</param>
public sealed record ToolDiscoveryResult(
    string ToolName,
    bool Found,
    string? ExecutablePath,
    string? Source,
    string? Diagnostic);

/// <summary>
/// Deterministic external toolchain discovery helper resolving explicit overrides,
/// canonical <c>SHARPHDL_*</c> / <c>OSS_CAD_SUITE_BIN</c> environment variables, and <c>PATH</c>
/// without hardcoding host-specific <c>/tmp</c> paths.
/// </summary>
public static class ToolchainDiscovery
{
    /// <summary>Discover a single external executable.</summary>
    /// <param name="toolName">Tool binary name (e.g., <c>iverilog</c>, <c>yosys</c>, <c>docker</c>).</param>
    /// <param name="explicitPathOrDir">Optional explicit executable file path or containing bin directory. When supplied and missing, discovery fails immediately without silent fallback.</param>
    /// <param name="envVarNames">Optional additional environment variable names to inspect before default SharpHDL/PATH lookups.</param>
    /// <returns>Structured <see cref="ToolDiscoveryResult"/>.</returns>
    public static ToolDiscoveryResult Discover(
        string toolName,
        string? explicitPathOrDir = null,
        IReadOnlyList<string>? envVarNames = null)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return new ToolDiscoveryResult(toolName ?? string.Empty, false, null, "invalid", "Tool name must not be empty.");

        if (!string.IsNullOrWhiteSpace(explicitPathOrDir))
        {
            string? resolved = TryResolveInFileOrDir(explicitPathOrDir, toolName, out string kind);
            if (resolved is not null)
                return new ToolDiscoveryResult(toolName, true, resolved, kind, null);

            return new ToolDiscoveryResult(
                toolName,
                false,
                null,
                "explicit",
                $"Missing '{toolName}' at explicit override '{explicitPathOrDir}'.");
        }

        var probed = new List<string>();
        var candidateEnvVars = new List<string>();
        if (envVarNames is not null)
        {
            foreach (string ev in envVarNames)
            {
                if (!string.IsNullOrWhiteSpace(ev) && !candidateEnvVars.Contains(ev, StringComparer.Ordinal))
                    candidateEnvVars.Add(ev);
            }
        }

        string toolEnvVar = $"SHARPHDL_{NormalizeEnvName(toolName)}";
        if (!candidateEnvVars.Contains(toolEnvVar, StringComparer.Ordinal))
            candidateEnvVars.Add(toolEnvVar);
        foreach (string sharedEnv in new[] { "SHARPHDL_TOOLCHAIN_DIR", "OSS_CAD_SUITE_BIN" })
        {
            if (!candidateEnvVars.Contains(sharedEnv, StringComparer.Ordinal))
                candidateEnvVars.Add(sharedEnv);
        }

        foreach (string envVar in candidateEnvVars)
        {
            string? val = Environment.GetEnvironmentVariable(envVar);
            probed.Add($"env:{envVar}");
            if (string.IsNullOrWhiteSpace(val)) continue;
            string? resolved = TryResolveInFileOrDir(val, toolName, out _);
            if (resolved is not null)
                return new ToolDiscoveryResult(toolName, true, resolved, $"env:{envVar}", null);
        }

        probed.Add("PATH");
        string? fromPath = BuildCampaign.ResolveExecutable(toolName);
        if (fromPath is not null)
            return new ToolDiscoveryResult(toolName, true, Path.GetFullPath(fromPath), "PATH", null);

        return new ToolDiscoveryResult(
            toolName,
            false,
            null,
            "missing",
            $"Executable '{toolName}' was not found. Probed: {string.Join(", ", probed)}.");
    }

    /// <summary>Discover a collection of external tools by name.</summary>
    /// <param name="toolNames">Sequence of tool names to probe.</param>
    /// <param name="explicitDir">Optional explicit bin directory override applied to all requested tools.</param>
    /// <returns>Read-only dictionary mapping each tool name to its <see cref="ToolDiscoveryResult"/>.</returns>
    public static IReadOnlyDictionary<string, ToolDiscoveryResult> DiscoverAll(
        IEnumerable<string> toolNames,
        string? explicitDir = null)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        var map = new Dictionary<string, ToolDiscoveryResult>(StringComparer.Ordinal);
        foreach (string name in toolNames)
        {
            if (!map.ContainsKey(name))
                map[name] = Discover(name, explicitDir);
        }
        return new ReadOnlyDictionary<string, ToolDiscoveryResult>(map);
    }

    private static string? TryResolveInFileOrDir(string pathOrDir, string toolName, out string kind)
    {
        if (File.Exists(pathOrDir))
        {
            kind = "explicit-file";
            return Path.GetFullPath(pathOrDir);
        }

        if (Directory.Exists(pathOrDir))
        {
            string direct = Path.Combine(pathOrDir, toolName);
            if (File.Exists(direct))
            {
                kind = "explicit-directory";
                return Path.GetFullPath(direct);
            }
            if (OperatingSystem.IsWindows() && !toolName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string exe = direct + ".exe";
                if (File.Exists(exe))
                {
                    kind = "explicit-directory";
                    return Path.GetFullPath(exe);
                }
            }
        }

        kind = "missing";
        return null;
    }

    private static string NormalizeEnvName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_');
        return sb.ToString();
    }
}
