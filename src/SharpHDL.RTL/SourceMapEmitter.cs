using System.Text.Json;
using SharpHDL.Core.Rtl;

namespace SharpHDL.RTL;

/// <summary>One signal entry in an emitted SharpHDL source map (<c>.srcmap.json</c>).</summary>
public sealed record SourceMapEntry(
    string SignalName,
    string HierarchicalName,
    string ModuleName,
    int Width,
    bool Signed,
    string Domain,
    string? SourceFile,
    string? FileName,
    int? LineNumber);

/// <summary>
/// Emits a structured <c>.srcmap.json</c> sidecar mapping every RTL wire/register in a
/// hierarchical <see cref="RtlDesign"/> back to its C# <c>file:line</c> provenance, consumed by
/// <c>TimingAttributionRunner</c> and <c>FormalCounterexampleRunner</c>.
/// </summary>
public static class SourceMapEmitter
{
    public static IReadOnlyList<SourceMapEntry> BuildEntries(RtlDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        var entries = new List<SourceMapEntry>();

        void Walk(Fragment frag, string prefix)
        {
            var names = RtlilEmitter.BuildUniqueSignalNames(frag);
            var sigDomain = new Dictionary<RtlSignal, string>();
            foreach (var sig in frag.CombDrivers.Keys) sigDomain[sig] = "comb";
            foreach (var (dName, drivers) in frag.SyncDrivers)
                foreach (var sig in drivers.Keys)
                    sigDomain[sig] = dName;

            foreach (var sig in frag.Signals)
            {
                string leaf = names.TryGetValue(sig, out var n) ? n : sig.Name;
                string hier = string.IsNullOrEmpty(prefix) ? leaf : $"{prefix}.{leaf}";
                string dom = sigDomain.TryGetValue(sig, out var d) ? d : "port";
                var origin = sig.BestOrigin;
                entries.Add(new SourceMapEntry(
                    leaf,
                    hier,
                    frag.Name,
                    sig.Width,
                    sig.Signed,
                    dom,
                    origin?.FilePath,
                    origin?.FileName,
                    origin?.LineNumber));
            }

            foreach (var (instName, child) in frag.Subfragments)
                Walk(child, string.IsNullOrEmpty(prefix) ? instName : $"{prefix}.{instName}");
        }

        Walk(design.Top, "");
        return entries;
    }

    public static string EmitJson(RtlDesign design)
    {
        var entries = BuildEntries(design);
        var doc = new
        {
            topModule = design.Top.Name,
            signalCount = entries.Count,
            signals = entries
        };
        return JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }
}
