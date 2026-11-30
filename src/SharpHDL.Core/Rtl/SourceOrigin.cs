using System.IO;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// C# source-location provenance captured automatically via <c>[CallerFilePath]</c> and
/// <c>[CallerLineNumber]</c>, preserved through RTLIL / Verilog emission (<c>(* src = "..." *)</c>),
/// Yosys synthesis, <c>nextpnr</c> place-and-route, and VeloFormal counterexamples.
/// </summary>
public sealed record SourceOrigin(string FilePath, int LineNumber)
{
    public string FileName => Path.GetFileName(FilePath);

    /// <summary>Compact <c>File.cs:123</c> attribute value suitable for Yosys/Verilog <c>(* src = ... *)</c>.</summary>
    public string ToSrcAttribute() => $"{FileName}:{LineNumber}";

    public override string ToString() => $"{FilePath}:{LineNumber}";
}
