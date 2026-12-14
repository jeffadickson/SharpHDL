// Use the exact Release CIL that passed CLR comparison.
open System.IO
open SharpHDL
open SharpHDL.RTL
open SharpHDL.UnitTests

let output = fsi.CommandLineArgs[1]
if not (Directory.Exists output) then invalidArg "output" "Select an existing output directory."
let opts = SequentialOptions(Stallable=true,ControlFlowBlockSize=6,ShareIterativeMultiplier=true)
let methodInfo = typeof<ControlScheduleTests>.GetMethod("Nested")
let c = CilCompiler.BuildScheduledSequential(methodInfo,"Nested",opts)
let d = c.Design
printfn "%d multiply sites, %d states" c.IterativeMultiplySites.Count c.StateEncodings.Count
File.WriteAllText(Path.Combine(output,"Nested.v"),CoreVerilogEmitter.Emit(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories,"Nested"))
