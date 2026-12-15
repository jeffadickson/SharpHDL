// Emit the actual Release CIL used by the CLR differential test.
open System.IO
open SharpHDL
open SharpHDL.RTL
open SharpHDL.UnitTests
let output = fsi.CommandLineArgs[1]
if not (Directory.Exists output) then invalidArg "output" "Missing output directory."
let init = [|0I;7I;1I;4294967295I;4I;9I;3I;2147483648I;1I|]
let opts = SequentialOptions(MemoryDepth=9,InitialMemory=init,Stallable=true,LoopInitiationInterval=System.Nullable 1,LoopMultiplyLatency=4)
let c = CilCompiler.BuildScheduledSequential(typeof<PredicatedLoopTests>.GetMethod("Update"),"Update",opts)
let d = c.Design
printfn "II %d depth %d" c.LoopSchedule.AchievedII c.LoopSchedule.Depth
File.WriteAllText(Path.Combine(output,"Update.v"),CoreVerilogEmitter.Emit(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories,"Update"))
let serial = SequentialOptions(MemoryDepth=9,InitialMemory=init,Stallable=true,LoopInitiationInterval=System.Nullable 1,ShareIterativeMultiplier=true)
let p = CilCompiler.BuildScheduledSequential(typeof<PredicatedLoopTests>.GetMethod("Update"),"Serial",serial)
let s = p.Design
printfn "serial II %d depth %d nodes %d" p.LoopSchedule.AchievedII p.LoopSchedule.Depth s.Graph.Nodes.Count
File.WriteAllText(Path.Combine(output,"Serial.v"),CoreVerilogEmitter.Emit(s.Graph,s.Inputs,s.Outputs,s.NextState,s.ResetValues,s.Memories,"Serial"))
