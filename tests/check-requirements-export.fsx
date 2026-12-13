// Validate the real StrictDoc JSON export through the production catalog.
// Run from the pinned SDK with --reference:<built SharpHDL.DocBuilder.dll>.
open System
open System.IO
open SharpHDL.Documentation

let args = fsi.CommandLineArgs |> Array.skip 1
if args.Length <> 2 then invalidArg "args" "Supply repository and StrictDoc JSON index paths."
let repository = Path.GetFullPath args[0]
let index = Path.GetFullPath args[1]
if not (Directory.Exists repository) then raise (DirectoryNotFoundException repository)
if not (Directory.Exists (Path.GetDirectoryName index)) then raise (DirectoryNotFoundException index)
if not (File.Exists index) then raise (FileNotFoundException("Missing StrictDoc JSON export.", index))
let requirements = DocumentationCatalog.ReadRequirements(File.ReadAllText index)
let traceFile = DocumentationCatalog.RepositoryFile(repository, "docs/requirements-trace.json")
let trace = DocumentationCatalog.ReadTrace(repository, File.ReadAllText traceFile, requirements)
printfn "Validated %d requirements and %d trace rows; unmapped requirements remain open." requirements.Count trace.Count
trace |> Seq.countBy (fun row -> row.Status) |> Seq.sortBy fst
      |> Seq.iter (fun (status, count) -> printfn "%s: %d" status count)
