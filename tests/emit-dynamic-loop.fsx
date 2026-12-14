// Reference the Release test assembly and managed compiler dependencies from
// the same build. Reuse the exact method body exercised by DynamicLoopTests.
open System
open System.IO
open SharpHDL
open SharpHDL.RTL
open SharpHDL.UnitTests

let output = fsi.CommandLineArgs[1]
if not (Directory.Exists output) then invalidArg "output" "Existing output directory required."
let methodInfo = typeof<DynamicLoopTests>.GetMethod("Update")
for direct in [false; true] do
    let name = if direct then "Direct" else "Buffered"
    let opts = SequentialOptions(MemoryDepth=3, InitialMemory=[|5I;7I;11I|], Stallable=true, DirectRamLoads=direct)
    let d = CilCompiler.BuildScheduledSequential(methodInfo, name, opts).Design
    let rtl = CoreVerilogEmitter.Emit(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories,name)
    File.WriteAllText(Path.Combine(output,name+".v"),rtl)
