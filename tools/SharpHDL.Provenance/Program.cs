using System;
using System.IO;
using SharpHDL.Provenance;

// Generate an actual scheduled CIL pipeline, synthesizable RTL and an exact
// Portable-PDB -> scheduled RTL map. No hand-authored source mapping JSON.
var result = await ProvenanceCommand.Command.InvokeAsync(
    new(args.Length > 0 ? args[0] : Directory.GetCurrentDirectory()), default);
if (result.ExitCode != 0)
{
    Console.Error.WriteLine(result.Diagnostic);
    return result.ExitCode;
}
var target = result.Rtl;
Console.WriteLine("Generated "+target);
Console.WriteLine("Generated "+target+".source-map.json");
Console.WriteLine("Mapped "+result.Mappings+" source/RTL operations.");
return 0;
