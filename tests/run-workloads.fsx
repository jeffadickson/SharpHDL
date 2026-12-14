// Exercise the real registry in a trusted disposable Linux source snapshot.
// The JSON files are independent inputs to qualify-workloads.fsx.
open System
open System.Diagnostics
open System.IO
open System.Text.Json

if not (OperatingSystem.IsLinux()) then failwith "Linux required for the AFL++ launchers."
let args = fsi.CommandLineArgs
if args.Length<3 then failwith "Expected ToolCli.dll, an existing empty evidence directory and optionally operation IDs to retry."
let cli,root = Path.GetFullPath args[1],Path.GetFullPath args[2]
let workspace = Directory.GetCurrentDirectory()
let rom = Path.Combine(workspace,"generated/tinyrisc/hello_world.hex")
if not (File.Exists cli && File.Exists rom && Directory.Exists root) then failwith "Check the CLI, checkout and evidence directory."
let invoke (argv:string list) path =
    let start = ProcessStartInfo("dotnet",UseShellExecute=false,RedirectStandardOutput=true)
    for arg in cli::argv do start.ArgumentList.Add(arg)
    use output = new FileStream(path,FileMode.CreateNew,FileAccess.Write)
    use child = Process.Start(start)
    child.StandardOutput.BaseStream.CopyTo(output)
    child.WaitForExit()
    child.ExitCode

let inventory=Path.Combine(root,"ids.json")
let retry = args.Length>3
if retry then
    if not (File.Exists inventory) then failwith "Retry requires the original inventory."
else
    if not (Seq.isEmpty (Directory.EnumerateFileSystemEntries root)) then failwith "Select an empty evidence directory."
    if invoke ["workloads"] inventory<>0 then failwith "Unable to enumerate workloads."
let ids =
    use document = JsonDocument.Parse(File.ReadAllText inventory)
    document.RootElement.EnumerateArray() |> Seq.map (fun item->item.GetProperty("Id").GetString()) |> Seq.toArray
let selected = if retry then args[3..] else ids
if ids.Length<>19 || (Array.distinct selected).Length<>selected.Length ||
   Array.exists (fun (id:string) -> not (Array.contains id ids && id.StartsWith("sharphdl.",StringComparison.Ordinal))
                                  || id.Contains('/') || id.Contains("..")) selected then
    failwith "Unknown operation or unexpected inventory."
let parent = if retry then Path.Combine(root,"replay") else root
if not (Directory.Exists parent) then Directory.CreateDirectory(parent) |> ignore
let mutable failed = 0
for id in selected do
    let dest = Path.Combine(parent,id.Substring("sharphdl.".Length))
    if Directory.Exists dest then failwith ("Evidence exists at "+dest)
    Directory.CreateDirectory(dest) |> ignore
    let request = JsonSerializer.Serialize({|workspace=workspace; outputDirectory=dest; evidenceDirectory=Path.Combine(dest,"ev");
                                             seconds=180; cycles=200000; trials=3; rom=rom; timeoutMilliseconds=1800000|})
    let status = invoke ["workload";id;request] (Path.Combine(dest,"result"))
    printfn "%s exit %d" id status
    if status<>0 then failed<-failed+1
if failed<>0 then failwithf "%d failed workloads" failed
