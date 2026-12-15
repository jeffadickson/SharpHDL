// Compile the same optimized methods as the CLR differential tests.
open System.IO
open SharpHDL
open SharpHDL.RTL
open SharpHDL.UnitTests
let output = fsi.CommandLineArgs[1]
if not (Directory.Exists output) then invalidArg "output" "Missing output directory."
let init = [|0I;1I;7I;4294967295I;2147483648I;8I|]
for name in ["OddRead"; "Matrix"; "SharedMath"] do
    let opts = SequentialOptions(MemoryDepth=init.Length,InitialMemory=init,Stallable=true,
                                 LoopInitiationInterval=System.Nullable 1,LoopMultiplyLatency=(if name="Matrix" then 3 else 1),
                                 ShareLoopArithmetic=(name="SharedMath"))
    let c = CilCompiler.BuildScheduledSequential(typeof<PredicatedLoopTests>.GetMethod(name),name,opts)
    let d = c.Design
    printfn "%s II %d depth %d" name c.LoopSchedule.AchievedII c.LoopSchedule.Depth
    File.WriteAllText(Path.Combine(output,name+".v"),CoreVerilogEmitter.Emit(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories,name))
