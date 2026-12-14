// Emit the actual Release xUnit kernels, preserving the tested CIL shapes.
open System.IO
open System.Collections.Generic
open SharpHDL
open SharpHDL.RTL
open SharpHDL.UnitTests
let output = fsi.CommandLineArgs[1]
if not (Directory.Exists output) then invalidArg "output" "Select an existing output directory."
for name in ["Dot";"Feedback";"Polynomial";"Hash"] do
    let methodInfo = typeof<LoopPipelineTests>.GetMethod(name)
    let init = Dictionary<int,bigint[]>()
    init.Add(0,[|3I;5I;7I;11I;13I|])
    if name <> "Hash" then init.Add(1,[|17I;19I;23I;29I;31I|])
    let latency = if name = "Polynomial" || name = "Hash" then 3 else 1
    let opts = SequentialOptions(MemoryDepth=5,InitialMemories=init,Stallable=true,LoopInitiationInterval=System.Nullable 1,LoopMultiplyLatency=latency)
    let c = CilCompiler.BuildScheduledSequential(methodInfo,name,opts)
    let d = c.Design
    printfn "%s II %d depth %d" name c.LoopSchedule.AchievedII c.LoopSchedule.Depth
    File.WriteAllText(Path.Combine(output,name+".v"),CoreVerilogEmitter.Emit(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories,name))
