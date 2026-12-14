// Run against retained ToolCli workloads output and per-workload results.
// Keep raw evidence outside the tree. An unsuccessful attempt cannot be
// silently replaced by a successful process without its own manifest.
open System
open System.IO
open System.Text.Json

let root = Path.GetFullPath fsi.CommandLineArgs[1]
if not (Directory.Exists root) then invalidArg "root" "Missing evidence root"
let json path = JsonDocument.Parse(File.ReadAllText path)
let prop (name:string) (e:JsonElement) = e.GetProperty(name)
let str key e = (prop key e).GetString()
let require b why = if not b then failwith why
let inventory = json (Path.Combine(root,"ids.json"))
let ids = inventory.RootElement.EnumerateArray() |> Seq.map (str "Id") |> Seq.toArray
require (ids.Length=19 && (Array.distinct ids).Length = 19) "Unexpected workload inventory"
let check (id:string) =
    require (id.StartsWith("sharphdl.",StringComparison.Ordinal)) "Bad identifier"
    let name = id.Substring("sharphdl.".Length)
    let original = Path.Combine(root,name)
    let retry = Path.Combine(root,"replay",name)
    let folder = if Directory.Exists retry then retry else original
    use result = json (Path.Combine(folder,"result"))
    let r = result.RootElement
    require (str "operation" r=id && str "status" r="Success" && (prop "exitCode" r).GetInt32()=0) "Command failed"
    let manifest = prop "manifest" r
    require ((prop "exitCode" manifest).GetInt32()=0) "Process failed"
    let log = Path.Combine(folder,"ev","stdout.bin")
    require (FileInfo(log).Length=(prop "stdoutBytes" manifest).GetInt64()) "Incomplete stdout"
    let stdout = File.ReadAllText log
    let has (s:string) = require (stdout.Contains(s,StringComparison.Ordinal)) ("Missing "+s)
    let artifacts =
        Directory.EnumerateFiles(folder,"*.v",SearchOption.AllDirectories)
        |> Seq.filter (fun p -> not (p.StartsWith(Path.Combine(folder,"ev")+string Path.DirectorySeparatorChar,StringComparison.Ordinal)))
        |> Seq.filter (fun p -> FileInfo(p).Length>0L)
        |> Seq.toArray
    let hdl = artifacts.Length
    let measures count =
        // Require the terminal summary so a partial or empty run cannot pass.
        let summary = stdout.Split('\n') |> Array.findBack (fun s -> s.StartsWith("Global total time:",StringComparison.Ordinal))
        require (summary.TrimEnd().EndsWith("executed benchmarks: "+string count,StringComparison.Ordinal)) "Incomplete benchmark set"
    match name with
    | "bench.observation" -> measures 4
    | "bench.scheduled" -> measures 2
    | "bench.simulator" -> has "PASS matching final register state"
    | "bench.tinyrisc" -> has "PASS matched .NET workload"
    | "bench.conformance" -> has "PASS compiled/reference"; require (hdl>=8) "Missing RTL or testbench"
    | "demo.native_tinyrisc" ->
        has "Generated native Core RTL"
        require (FileInfo(Path.Combine(str "workingDirectory" manifest,"generated/tinyrisc/native/HelloWorld.v")).Length>0L) "Missing native HDL"
    | s when s.StartsWith("fuzz.",StringComparison.Ordinal) ->
        let metric key =
            stdout.Split('\n')
            |> Array.find (fun line -> line.StartsWith(key,StringComparison.Ordinal))
            |> fun line -> Int64.Parse((line.Split(':').[1]).Trim())
        require (metric "execs_done">0L && metric "saved_crashes"=0L && metric "saved_hangs"=0L) "Check AFL findings"
        require (not (stdout.Contains("timeout (skipping)",StringComparison.Ordinal))) "Seed skipped"
    | "demo.core" | "demo.cil" -> require (hdl>=2) "Missing dual emitters"
    | "demo.z80" -> has "independent vectors"; require (hdl>0) "Missing Z80 HDL"
    | "bench.multiplier" -> has "Generated direct DSP48E2"; require (hdl>=2) "Missing multiplier HDL"
    | s when s.StartsWith("demo.axi",StringComparison.Ordinal) ->
        require (hdl>0) "Missing RTL"
        for file in artifacts do
            let tb = Path.Combine(Path.GetDirectoryName(file),Path.GetFileNameWithoutExtension(file)+"_tb.sv")
            require (FileInfo(tb).Length>0L) "Missing replay"
    | _ -> failwith "Missing workload check"
    printfn "PASS %s %.1f ms" name ((prop "elapsedMilliseconds" manifest).GetDouble())

let mutable failures = 0
for id in ids do
    try check id
    with ex ->
        failures <- failures+1
        eprintfn "FAIL %s %s" id ex.Message
if failures<>0 then failwithf "%d workload failures" failures
