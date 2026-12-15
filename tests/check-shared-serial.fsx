// Exercise the composition of guarded lanes and the 32-phase product unit.
open SharpHDL
open SharpHDL.Simulation
open SharpHDL.UnitTests
let data = [|0u;1u;7u;System.UInt32.MaxValue;2147483648u;8u|]
let opts = SequentialOptions(MemoryDepth=data.Length,InitialMemory=Array.map (fun (x:uint32) -> bigint x) data,Stallable=true,
                             LoopInitiationInterval=System.Nullable 1,ShareIterativeMultiplier=true,
                             ShareLoopArithmetic=true)
let c = CilCompiler.BuildScheduledSequential(typeof<PredicatedLoopTests>.GetMethod("SharedMath"),"Combined",opts)
let d = c.Design
let m = HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories)
m.Reset()
for count in [0u;6u;7u;2u] do
    m.SetInput("arg1",bigint count)
    m.SetInput("advance",1I)
    m.SetInput("start",1I)
    m.Tick()
    m.SetInput("start",0I)
    let mutable edges = 0
    let mutable ticks = 0
    while m.ReadOutput("done")=0I && ticks<1000 do
        let step = if ticks%5=1 then 0 else 1
        m.SetInput("advance",bigint step)
        m.Tick()
        edges <- edges + step
        ticks <- ticks + 1
    let expected = if count>6u then 0u else PredicatedLoopTests.SharedMath(data,count)
    if m.ReadOutput("done")<>1I || m.ReadOutput("result")<>bigint expected ||
       m.ReadOutput("fault")<>(if count>6u then 1I else 0I) || edges<>int(c.LoopSchedule.ExecutionEdges(count)) then
        failwithf "combined schedule failed at length %d after %d enabled edges" count edges
printfn "Combined II %d depth %d passed" c.LoopSchedule.AchievedII c.LoopSchedule.Depth
