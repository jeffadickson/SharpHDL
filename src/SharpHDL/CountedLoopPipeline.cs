#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using SharpHDL.Core;
using SharpHDL.HLS;

namespace SharpHDL;

/// <summary>Enabled-edge timings for a nonempty, fault-free counted loop.
/// Latency excludes the start edge. The bank count reflects physical aliases.</summary>
public sealed record CilLoopSchedule(int RequestedII, int AchievedII, int Depth, int Banks,
    IReadOnlyDictionary<string,int> Cycles, IReadOnlyDictionary<string,int> IlOffsets,
    string? Diagnostic)
{
    /// <summary>Includes one execution edge for an empty invocation.</summary>
    public long ExecutionEdges(uint count) => count == 0 ? 1 : Depth + (count - 1L) * AchievedII;
    /// <summary>True when count denotes flattened elements and arg1/arg2 supply rows and columns.</summary>
    public bool IsRectangular { get; internal init; }
}

public static partial class CilCompiler
{
    private sealed record LoopExpression(string Id,Instruction Op,string Left,string Right,int Latency);

    // Recognize the complete method, including branch targets and local types.
    // Matching only the body could silently discard a prologue or a second exit.
    private static ScheduledCilCompilation PipelineCountedLoop(MethodInfo method, string name,
        SequentialOptions o, List<Instruction> code, InstructionControlFlow flow,
        ScheduledRamPlan[] banks, int goal)
    {
        if (goal < 1) throw new ArgumentOutOfRangeException(nameof(o.LoopInitiationInterval));
        int pos = 0;
        Instruction Peek() => code[Math.Min(pos, code.Count - 1)];
        Exception Reject() => Error(method, Peek().Offset,
            "Expected a zero-based uint counted reduction over RAM[start+i], optional second RAM[i] and same-index writeback. Disable LoopInitiationInterval for sequential lowering.");
        Instruction Take(params string[] names)
        {
            if (pos >= code.Count || !names.Contains(Peek().Name)) throw Reject();
            return code[pos++];
        }
        int n = banks.Length;
        var locals = method.GetMethodBody()!.LocalVariables;
        bool hasOrigin = method.GetParameters().Length == n + 2;
        if (n is < 1 or > 2 || method.ReturnType != typeof(uint) ||
            !method.GetParameters().Select(p=>p.ParameterType).SequenceEqual(
                Enumerable.Repeat(typeof(uint[]),n).Concat(Enumerable.Repeat(typeof(uint),hasOrigin ? 2 : 1))) ||
            locals.Count is < 2 or > 4 || locals.Any(l=>l.LocalType != typeof(uint))) throw Reject();
        Take("ldc.i4.0"); Take("stloc.0"); Take("ldc.i4.0"); Take("stloc.1");
        var jump = Take("br","br.s");
        int header = Peek().Offset;
        bool matrix=n==1 && hasOrigin && locals.Count==3 && Peek().Name=="ldc.i4.0";
        Instruction? innerJump=null;
        int innerHeader=0;
        if(matrix)
        {
            Take("ldc.i4.0");Take("stloc.2");
            innerJump=Take("br","br.s");
            innerHeader=Peek().Offset;
        }
        void Index()
        {
            if(matrix)
            {
                // Only contiguous row-major addresses can use the linear
                // issue counter without a general affine dependence proof.
                Take("ldloc.1");Take("ldarg.2");Take("mul");Take("ldloc.2");Take("add");
                return;
            }
            if (hasOrigin) Take("ldarg."+n);
            Take("ldloc.1");
            if (hasOrigin) Take("add");
        }
        bool cached = !matrix && hasOrigin && Peek().Name == "ldarg."+n;
        if (cached) { Index(); Take("stloc.2"); }
        // Translate stack values to SSA names. A temporary can feed several
        // consumers, each of which must see the same iteration's value.
        if (o.LoopMultiplyLatency is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(o.LoopMultiplyLatency));
        var stack = new Stack<string>();
        var temps = new Dictionary<int,string>();
        var nodes = new List<LoopExpression>();
        var literals = new Dictionary<string,uint>();
        Instruction? first = null, second = null, guard = null;
        string[] binary = ["add","sub","mul","and","or","xor"];
        string Pop() => stack.Count > 0 ? stack.Pop() : throw Reject();
        while (Peek().Name != "stloc.0")
        {
            var ins = Peek();
            if (Conditional(ins.Name))
            {
                // An early predicate must be evaluable before the first RAM
                // request. No outstanding data, recurrence or multiplier may
                // participate in the address-enable path.
                if (guard!=null || (n==2 && second==null) || nodes.Count>=16)
                    throw Reject();
                guard=Take(ins.Name);
                bool unary=ins.Name.StartsWith("brtrue",StringComparison.Ordinal)
                    || ins.Name.StartsWith("brfalse",StringComparison.Ordinal);
                string right=unary?"guard_zero":Pop();
                if(unary) literals.Add(right,0);
                nodes.Add(new("guard",guard,Pop(),right,1));
                if(first==null && nodes.Any(x=>x.Left=="acc" || x.Right=="acc" || x.Op.Name=="mul"))
                    throw Reject();
                if(stack.Count!=0) throw Reject();
            }
            else if (ins.Name == "ldarg.0")
            {
                if (first != null) throw Reject();
                Take("ldarg.0");
                if (cached) Take("ldloc.2"); else Index();
                first = Take("ldelem.u4");
                stack.Push("left");
            }
            else if (ins.Name == "ldarg.1" && n == 2 && first != null && second == null)
            {
                Take("ldarg.1"); Take("ldloc.1");
                second = Take("ldelem.u4");
                stack.Push("right");
            }
            else if (ins.Name is "ldloc.0" or "ldloc.1")
            {
                if(matrix && ins.Name=="ldloc.1") throw Reject();
                stack.Push(Take(ins.Name).Name == "ldloc.0" ? "acc" : "iteration");
            }
            else if (ins.Name is "ldloc.2" or "ldloc.3" or "stloc.2" or "stloc.3")
            {
                int local = ins.Name[^1]-'0';
                if (matrix || (cached && local == 2)) throw Reject();
                Take(ins.Name);
                if (ins.Name[0]=='s') temps[local]=Pop();
                else stack.Push(temps.TryGetValue(local,out var value) ? value : throw Reject());
            }
            else if (ins.Name.StartsWith("ldc.i4",StringComparison.Ordinal))
            {
                Take(ins.Name);
                int value = ins.Name switch {
                    "ldc.i4.m1" => -1, "ldc.i4" or "ldc.i4.s" => (int)ins.Operand,
                    _ => ins.Name[^1]-'0' };
                string key = "literal_"+ins.Offset;
                literals.Add(key,unchecked((uint)value));
                stack.Push(key);
            }
            else
            {
                var op = Take(binary);
                string right = Pop(), left = Pop();
                if (nodes.Count >= 16) throw Reject();
                string id = Peek().Name=="stloc.0" ? "sum" : nodes.Count==0 ? "term" : "op_"+nodes.Count;
                int latency=op.Name!="mul"?1:o.ShareIterativeMultiplier?32:o.LoopMultiplyLatency;
                nodes.Add(new(id,op,left,right,latency));
                stack.Push(id);
            }
        }
        if (first==null || (n==2 && second==null) || stack.Count!=1 || Pop()!="sum") throw Reject();
        Take("stloc.0");
        Instruction? store = null;
        int increment = 0;
        if (Peek().Name == "ldarg.0")
        {
            Take("ldarg.0");
            if (cached) Take("ldloc.2"); else Index();
            Take("ldloc.0");
            if (Peek().Name.StartsWith("ldc.i4.",StringComparison.Ordinal))
            {
                increment = Take("ldc.i4.0","ldc.i4.1","ldc.i4.2","ldc.i4.3","ldc.i4.4",
                    "ldc.i4.5","ldc.i4.6","ldc.i4.7","ldc.i4.8").Name[^1]-'0';
                Take("add");
            }
            store = Take("stelem.i4");
        }
        if (guard!=null && (int)guard.Operand!=Peek().Offset) throw Reject();
        if(matrix)
        {
            Take("ldloc.2");Take("ldc.i4.1");Take("add");Take("stloc.2");
            if((int)innerJump!.Operand!=Peek().Offset) throw Reject();
            Take("ldloc.2");Take("ldarg.2");
            if((int)Take("blt.un","blt.un.s").Operand!=innerHeader) throw Reject();
        }
        Take("ldloc.1"); Take("ldc.i4.1"); Take("add"); Take("stloc.1");
        if ((int)jump.Operand != Peek().Offset) throw Reject();
        Take("ldloc.1"); Take("ldarg."+(hasOrigin && !matrix ? n+1 : n));
        if ((int)Take("blt.un","blt.un.s").Operand != header) throw Reject();
        Take("ldloc.0"); Take("ret");
        if (pos != code.Count) throw Reject();

        bool shared = n == 2 && banks[0].Tag == banks[1].Tag;
        // An aliased coefficient at i may observe an earlier store to start+j.
        // Without knowing start we must retire the store before the next load.
        // Without a base parameter both reads address the same physical
        // word when aliased. Forward it and remove the redundant reservation.
        bool forward = shared && !hasOrigin;
        bool serialize = shared && !forward && store != null;
        var ready = new Dictionary<string,int>(StringComparer.Ordinal) {
            ["left"]=1, ["right"]=shared && !forward ? 2 : 1, ["acc"]=0, ["iteration"]=0 };
        foreach (var key in literals.Keys) ready.Add(key,0);
        var laneFree = new Dictionary<string,int>(StringComparer.Ordinal);
        int accRead = int.MaxValue;
        int multiplierFree=0, productsPerIteration=0;
        foreach (var node in nodes)
        {
            // Issue no arithmetic before cycle one so every value has a
            // matching valid/error token, including constant-only subtrees.
            int at = Math.Max(1,Math.Max(ready[node.Left],ready[node.Right]));
            if (node.Id=="sum" && guard!=null) at=Math.Max(at,ready["guard"]);
            if(node.Latency==32)
            {
                if(++productsPerIteration>2) throw Error(method,node.Op.Offset,"At most two iterative products per counted body.");
                at=Math.Max(at,multiplierFree);
                multiplierFree=at+32;
            }
            // Reserve in CIL order within an iteration. The modulo validator
            // below independently checks collisions across iterations.
            if (SharesLane(o,node))
            {
                at=Math.Max(at,laneFree.GetValueOrDefault(node.Op.Name));
                laneFree[node.Op.Name]=at+1;
            }
            if (node.Left=="acc" || node.Right=="acc") accRead=Math.Min(accRead,at);
            ready.Add(node.Id,at+node.Latency);
        }
        if (accRead==int.MaxValue) throw Reject();
        int commit = ready["sum"]-1;
        if (ready.Values.Max()>commit+1) throw Reject();
        int writeAt = commit+1;
        // A later read of the accumulator in the same iteration must sample
        // the old value. The first such read sets the recurrence lower bound.
        int recurrence = commit+1-accRead;
        int bound = Math.Max(recurrence,store!=null || (shared && !forward) ? 2 : 1);
        bound=Math.Max(bound,32*productsPerIteration);
        if (store!=null && !serialize && writeAt%bound==0) writeAt++;
        int last = store==null ? commit : writeAt;
        var ops = new List<LoopOperation>();
        var cycles = new Dictionary<string,int>(StringComparer.Ordinal);
        var offsets = new Dictionary<string,int>(StringComparer.Ordinal);
        var caps = new Dictionary<string,int>(StringComparer.Ordinal);
        void Place(string id, Instruction ins, int cycle, string resource, params string[] inputs)
        {
            var kind = id=="guard" ? HardwareOperation.Select : ins.Name switch {
                "ldelem.u4"=>HardwareOperation.MemoryRead, "stelem.i4"=>HardwareOperation.MemoryWrite,
                "mul"=>HardwareOperation.Multiply, "sub"=>HardwareOperation.Subtract,
                "and"=>HardwareOperation.And, "or"=>HardwareOperation.Or, "xor"=>HardwareOperation.Xor,
                "add"=>HardwareOperation.Add, _=>throw Reject() };
            int latency=ins.Name!="mul"?1:o.ShareIterativeMultiplier?32:o.LoopMultiplyLatency;
            ops.Add(new(id,kind,32,latency,resource,inputs));
            cycles.Add(id,cycle); offsets.Add(id,ins.Offset); caps[resource]=1;
        }
        Place("left",first,0,"data");
        if (second != null)
        {
            if (forward) offsets.Add("right",second.Offset);
            else Place("right",second,shared?1:0,shared?"data":"coeff");
        }
        foreach (var node in nodes)
        {
            string[] inputs = new[]{node.Left,node.Right}
                .Where(id=>id!="acc" && id!="iteration" && !literals.ContainsKey(id))
                .Select(id=>forward && id=="right"?"left":id).ToArray();
            if(node.Id=="sum" && guard!=null) inputs=inputs.Append("guard").ToArray();
            int at=ready[node.Id]-node.Latency;
            Place(node.Id,node.Op,at,node.Latency==32?"serialProduct":
                SharesLane(o,node)?"loop_"+node.Op.Name:node.Id+"Unit",inputs);
            // A start reservation alone would falsely allow another product
            // while the preceding one is still consuming its multiplier bits.
            if(node.Latency==32)
                for(int bit=1;bit<32;bit++)
                {
                    string phase=node.Id+"_bit_"+bit;
                    ops.Add(new(phase,HardwareOperation.Add,32,1,"serialProduct",Array.Empty<string>()));
                    cycles.Add(phase,at+bit);
                    offsets.Add(phase,node.Op.Offset);
                }
        }
        if (store != null) Place("write",store,writeAt,"data","sum");
        var deps = nodes.Where(x=>x.Left=="acc" || x.Right=="acc")
            .Select(x=>new LoopDependence("sum",x.Id,1,"RAW","accumulator")).ToList();
        if (serialize) deps.Add(new("write","left",1,"RAW","unknown cross-iteration alias"));
        // Search from the physical port lower bound. The validator checks
        // modulo occupancy as well as the distance-one recurrences.
        int ii = Math.Max(bound,ops.GroupBy(x=>x.Resource).Max(g=>g.Count()));
        while (ii <= last+1 && !ModuloScheduleValidator.Validate(ops,deps,caps,ii,cycles)) ii++;
        if (ii > last+1) throw Error(method,header,"No legal modulo reservation table.");
        // Keep logical read provenance in the report only. The reservation
        // table contains precisely one row per physical scheduled operation.
        if (forward) cycles.Add("right",cycles["left"]);
        var report = new CilLoopSchedule(goal,ii,last+1,shared?1:n,
            new ReadOnlyDictionary<string,int>(cycles),new ReadOnlyDictionary<string,int>(offsets),
            ii <= goal ? null : serialize ? "Store-to-load alias requires retirement before reissue."
                                         : recurrence>goal ? "Accumulator recurrence limits issue."
                                         : productsPerIteration>0 ? "Shared iterative multiplier occupancy limits issue."
                                         : ii>bound && o.ShareLoopArithmetic ? "Shared arithmetic lane occupancy limits issue."
                                         : "Single-port RAM capacity limits issue.");
        return LowerCountedLoop(method,name,o,flow,banks,report with { IsRectangular=matrix },first,second,nodes,ready,literals,store,increment);
    }

    private static bool SharesLane(SequentialOptions options,LoopExpression node) =>
        options.ShareLoopArithmetic && node.Latency==1 && node.Op.Name is "add" or "sub" or "mul";

    private static ScheduledCilCompilation LowerCountedLoop(MethodInfo method,string name,SequentialOptions o,
        InstructionControlFlow flow,ScheduledRamPlan[] banks,CilLoopSchedule plan,Instruction first,
        Instruction? second,List<LoopExpression> nodes,Dictionary<string,int> ready,
        Dictionary<string,uint> literals,Instruction? store,int increment)
    {
        var b = new ScheduledMachineBuilder(name);
        ScheduledValue K(int x)=>b.Constant(32,x);
        var zero=K(0); var one=K(1); var low=b.Constant(1,0); var high=b.Constant(1,1);
        var start=b.Input("start",1);
        var advance=o.Stallable?b.Input("advance",1):high;
        int n=banks.Length;
        bool hasOrigin=method.GetParameters().Length==n+2;
        bool forward=n==2 && plan.Banks==1 && !hasOrigin;
        var baseInput=hasOrigin?b.Input("arg"+n,32):zero;
        var countInput=b.Input("arg"+(hasOrigin?n+1:n),32);
        var origin=b.Register("origin",32); var count=b.Register("count",32);
        var index=b.Register("index",32); var age=b.Register("age",32);
        var acc=b.Register("acc",32); var done=b.Register("completed",1);
        var fault=b.Register("failed",1); var faultIl=b.Register("failed_il",32);
        var timeout=b.Register("expired",1);
        var ram=b.Memory("data",32,banks[0].Depth,banks[0].Initial);
        var rhs=n==1 || plan.Banks==1 ? ram : b.Memory("data_arg1",32,banks[1].Depth,banks[1].Initial);
        var x=b.Register("left_word",32); var y=b.Register("right_word",32);
        var idle=b.State("idle");
        var slots=Enumerable.Range(0,plan.AchievedII).Select(i=>b.State("slot_"+i)).ToArray();
        int last=plan.Depth-1;
        ScheduledRegister[] Pipe(string prefix,int width)=>Enumerable.Range(1,last)
            .Select(i=>b.Register(prefix+i,width)).ToArray();
        var valid=Pipe("valid_",1); var final=Pipe("final_",1);
        var error=Pipe("error_",32); var address=Pipe("address_",32);
        var payload=Pipe("payload_",32);
        var addr=plan.IsRectangular?index.Value:origin.Value.Add(index.Value);
        // In matrix mode origin holds rows and count holds columns. Compare
        // each dimension independently. A product of 2^32 is not empty.
        var row=plan.IsRectangular?b.Register("row",32):null;
        var column=plan.IsRectangular?b.Register("column",32):null;
        var rowEnd=plan.IsRectangular?column!.Value.Add(one).Equal(count.Value):low;
        var exhausted=plan.IsRectangular?row!.Value.Equal(origin.Value):index.Value.Equal(count.Value);
        var lastElement=plan.IsRectangular?rowEnd.And(row!.Value.Add(one).Equal(origin.Value)):index.Value.Add(one).Equal(count.Value);
        var readEnable=high;
        var predicate=nodes.FindIndex(node=>node.Id=="guard" && node.Op.Offset<first.Offset);
        if(predicate>=0)
        {
            // Derive issue and retirement decisions from the same pure DAG.
            // Retirement still uses the pipelined version aligned to its token.
            var values=new Dictionary<string,ScheduledValue>{{"iteration",index.Value}};
            foreach(var (id,value) in literals) values.Add(id,b.Constant(32,value));
            foreach(var node in nodes.Take(predicate+1))
                values.Add(node.Id,Apply(node.Op,values[node.Left],values[node.Right]));
            readEnable=values["guard"].Resize(1);
        }
        var bad=ScheduledValue.Select(addr.LessThan(K(banks[0].Depth)),zero,K(first.Offset));
        if(predicate>=0) bad=ScheduledValue.Select(readEnable,bad,zero);
        if (second!=null) bad=ScheduledValue.Select(bad.Equal(zero).And(index.Value.LessThan(K(banks[1].Depth)).Not()),K(second.Offset),bad);
        var ok=bad.Equal(zero);
        var live=age.Value.LessThan(K(o.MaxCycles));
        var empty=count.Value.Equal(zero);
        if(plan.IsRectangular)
        {
            empty=empty.Or(origin.Value.Equal(zero));
            idle.Assign(row!,zero,start).Assign(column!,zero,start);
        }
        var retire=valid[^1].Value;
        // Delay taps hold their previous value between visits to the owning
        // slot. Never retire a held token on a different phase.
        var retiring=retire.And(b.InState(slots[last%slots.Length]));
        var finish=retiring.And(final[^1].Value).Or(empty);
        var failure=retiring.And(error[^1].Value.Equal(zero).Not());
        var stop=finish.Or(live.Not());
        idle.Assign(origin,baseInput,start).Assign(count,countInput,start);
        foreach(var r in new[]{index,age,acc,faultIl}) idle.Assign(r,zero,start);
        foreach(var r in valid.Concat(new[]{done,fault,timeout})) idle.Assign(r,low,start);
        idle.Transition(slots[0].Name,start);
        // The taken edge jumps over the update. Encode fall-through as a
        // word so it uses the same latency alignment as the data operands.
        ScheduledValue FallThrough(string op,ScheduledValue a,ScheduledValue c)
        {
            if(op.EndsWith(".s",StringComparison.Ordinal)) op=op[..^2];
            bool unsigned=op.EndsWith(".un",StringComparison.Ordinal);
            if(unsigned) op=op[..^3];
            ScheduledValue Less(ScheduledValue x,ScheduledValue y)=>unsigned?x.LessThan(y):x.SignedLessThan(y);
            return (op switch {
                "brtrue" or "bne"=>a.Equal(c), "brfalse" or "beq"=>a.Equal(c).Not(),
                "blt"=>Less(a,c).Not(), "bge"=>Less(a,c),
                "bgt"=>Less(c,a).Not(), "ble"=>Less(c,a),
                _=>throw new InvalidOperationException("Unexpected counted-loop branch.")
            }).Resize(32);
        }
        ScheduledValue Apply(Instruction op,ScheduledValue a,ScheduledValue c)=>op.Name switch {
            "add"=>a.Add(c),"sub"=>a.Subtract(c),"mul"=>a.Multiply(c),
            "and"=>a.And(c),"or"=>a.Or(c),"xor"=>a.Xor(c),
            _ when Conditional(op.Name)=>FallThrough(op.Name,a,c),
            _=>throw Error(method,op.Offset,"Unsupported operator.") };
        // Cache register chains by producer. A fan-out to consumers at
        // different depths taps the same delay line at different stages.
        var sources = new Dictionary<string,ScheduledValue> {
            ["left"]=x.Value, ["right"]=forward?x.Value:y.Value };
        var iteration = b.Register("iteration",32);
        sources.Add("iteration",iteration.Value);
        var chains = new Dictionary<string,ScheduledRegister[]>();
        foreach (string id in sources.Keys.Concat(nodes.Select(node=>node.Id)))
        {
            int startAt = id=="iteration" ? 1 : ready[id];
            int through = nodes.Where(node=>node.Left==id || node.Right==id)
                .Select(node=>plan.Cycles[node.Id]).DefaultIfEmpty(startAt).Max();
            if(id=="guard") through=last;
            int length = Math.Max(0,through-startAt);
            chains.Add(id,Enumerable.Range(0,length).Select(i=>b.Register(id+"_delay_"+i,32)).ToArray());
        }
        var stages = nodes.ToDictionary(node=>node.Id,node=>Enumerable.Range(0,node.Latency==32?1:node.Latency)
            .Select(i=>b.Register(node.Id+"_stage_"+i,32)).ToArray());
        foreach (var node in nodes) sources.Add(node.Id,stages[node.Id][^1].Value);
        ScheduledValue Operand(string id,int at)
        {
            if (id=="acc") return acc.Value;
            if (literals.TryGetValue(id,out uint value)) return b.Constant(32,value);
            int delay = at-(id=="iteration"?1:ready[id]);
            return delay==0?sources[id]:chains[id][delay-1].Value;
        }
        // Each multiplier stage consumes a disjoint slice of the right
        // operand. Pipeline both inputs alongside the partial product.
        var products = nodes.Where(node=>node.Latency is >1 and <32).ToDictionary(node=>node.Id,node=>
            Enumerable.Range(1,node.Latency-1).Select(i=>(
                A:b.Register(node.Id+"_a_"+i,32),B:b.Register(node.Id+"_b_"+i,32))).ToArray());
        // One physical shift/add datapath. Validate state occupancy again in
        // the lowerer using the actual bound resource, independent of the planner.
        var lanes=nodes.Where(node=>SharesLane(o,node)).Select(node=>node.Op.Name).Distinct()
            .ToDictionary(op=>op,op=>b.ArithmeticResource("loop_"+op,op switch {
                "add"=>HardwareOperation.Add,"sub"=>HardwareOperation.Subtract,
                _=>HardwareOperation.Multiply },32));
        bool serial=nodes.Any(node=>node.Latency==32);
        var unit=serial?b.Resource("serial_product"):null;
        var lhs=serial?b.Register("mul_lhs",32):null;
        var rhsBits=serial?b.Register("mul_rhs",32):null;
        var partial=serial?b.Register("mul_partial",32):null;
        ScheduledValue Digit(ScheduledValue a,ScheduledValue c)=>ScheduledValue.Select(c.And(one).Equal(one),a,zero);
        var step=serial?partial!.Value.Add(Digit(lhs!.Value,rhsBits!.Value)):zero;
        int commit=ready["sum"]-1;
        ScheduledValue Active(int cycle)=>ready.ContainsKey("guard")?Operand("guard",cycle).Resize(1):high;
        for(int slot=0;slot<slots.Length;slot++)
        {
            var s=slots[slot];
            var issue=slot==0?exhausted.Not().And(empty.Not()):low;
            var end=lastElement.Or(ok.Not());
            if(plan.IsRectangular && slot==0)
            {
                s.Assign(column!,ScheduledValue.Select(rowEnd,zero,column!.Value.Add(one)),issue);
                s.Assign(row!,ScheduledValue.Select(ok,row!.Value.Add(one),origin.Value),issue.And(rowEnd.Or(ok.Not())));
            }
            // On a bad index inject a fault token, stop fetching and drain
            // older writes. Invalid tokens never modify the accumulator or RAM.
            s.Assign(index,ScheduledValue.Select(ok,index.Value.Add(one),count.Value),issue);
            s.Assign(age,age.Value.Add(one),live);
            s.Assign(done,high,stop).Assign(timeout,live.Not(),stop)
                .Assign(fault,live.Not().Or(failure),stop)
                .Assign(faultIl,error[^1].Value,live.And(failure))
                .Transition("idle",stop).Transition(slots[(slot+1)%slots.Length].Name);
            // A token reaches tap i only on cycle i modulo II. Binding it
            // once avoids an II-way mux on every delay register.
            for(int i=slot;i<last;i+=slots.Length)
            {
                s.Assign(valid[i],i==0?issue:valid[i-1].Value);
                s.Assign(final[i],i==0?end:final[i-1].Value);
                s.Assign(error[i],i==0?bad:error[i-1].Value);
                if(store!=null) s.Assign(address[i],i==0?addr:address[i-1].Value);
            }
            if(slot==0)
            {
                s.Read(ram,addr.Resize(banks[0].AddressWidth),x,issue.And(ok).And(live).And(readEnable));
                if(second!=null && plan.Banks==2)
                    s.Read(rhs,index.Value.Resize(banks[1].AddressWidth),y,issue.And(ok).And(live));
            }
            ScheduledValue Enabled(int at)=>valid[at-1].Value.And(error[at-1].Value.Equal(zero)).And(live);
            if(second!=null && plan.Banks==1 && !forward && slot==1)
                s.Read(rhs,index.Value.Subtract(one).Resize(banks[1].AddressWidth),y,Enabled(1));
            if(slot==0) s.Assign(iteration,index.Value);
            foreach (var (id,chain) in chains)
                for (int i=0;i<chain.Length;i++)
                    if(((id=="iteration"?1:ready[id])+i)%slots.Length==slot)
                        s.Assign(chain[i],i==0?sources[id]:chain[i-1].Value);
            foreach (var node in nodes)
            {
                int at=plan.Cycles[node.Id];
                for(int stage=0;stage<node.Latency;stage++)
                {
                    int cycle=at+stage;
                    if(slot!=cycle%slots.Length) continue;
                    if(node.Latency==32)
                    {
                        s.Use(unit!);
                        var left=stage==0?Operand(node.Left,at):lhs!.Value;
                        var right=stage==0?Operand(node.Right,at):rhsBits!.Value;
                        s.Assign(lhs!,left.ShiftLeft(1)).Assign(rhsBits!,right.ShiftRight(1));
                        s.Assign(partial!,stage==0?Digit(left,right):step);
                        if(stage==31)
                        {
                            s.Assign(stages[node.Id][0],step,Enabled(cycle));
                            if(node.Id=="sum")
                            {
                                s.Assign(acc,step,Enabled(commit).And(Active(commit)));
                                if(store!=null) s.Assign(payload[commit],step);
                            }
                        }
                        continue;
                    }
                    var a=stage==0?Operand(node.Left,at):products[node.Id][stage-1].A.Value;
                    var c=stage==0?Operand(node.Right,at):products[node.Id][stage-1].B.Value;
                    ScheduledValue next;
                    if(node.Latency==1) next=lanes.TryGetValue(node.Op.Name,out var resource)
                        ? s.Compute(resource,a,c,Enabled(cycle)) : Apply(node.Op,a,c);
                    else
                    {
                        int lo=32*stage/node.Latency, hi=32*(stage+1)/node.Latency;
                        var digit=c.ShiftRight(lo).Resize(hi-lo).Resize(32);
                        next=a.Multiply(digit).ShiftLeft(lo);
                        if(stage!=0) next=next.Add(stages[node.Id][stage-1].Value);
                        if(stage+1<node.Latency)
                        {
                            var pair=products[node.Id][stage];
                            s.Assign(pair.A,a).Assign(pair.B,c);
                        }
                    }
                    s.Assign(stages[node.Id][stage],next,Enabled(cycle));
                    if(node.Id=="sum" && cycle==commit)
                    {
                        s.Assign(acc,next,Enabled(commit).And(Active(commit)));
                        if(store!=null) s.Assign(payload[commit],next);
                    }
                }
            }
            if(store!=null)
            {
                for(int i=commit+1;i<last;i++)
                    if(i%slots.Length==slot) s.Assign(payload[i],payload[i-1].Value);
                if(slot==last%slots.Length)
                    s.Write(ram,address[^1].Value.Resize(banks[0].AddressWidth),
                        payload[^1].Value.Add(K(increment)),Enabled(last).And(Active(last)));
            }
        }
        b.Output("accept",b.InState(idle).And(start).And(advance));
        b.Output("done",done.Value); b.Output("busy",b.InState(idle).Not());
        b.Output("fault",fault.Value); b.Output("timeout",timeout.Value);
        b.Output("assertion_failed",low); b.Output("conversion_overflow",low);
        b.Output("fault_il",faultIl.Value);
        b.Output("result",ScheduledValue.Select(done.Value.And(fault.Value.Not()),acc.Value,zero));
        var encodings=slots.Append(idle).ToDictionary(s=>s.Name,s=>s.Encoding);
        // Concurrent slots have several IL origins. Preserve each operation
        // in the report rather than attaching a guessed single source line.
        return new ScheduledCilCompilation(b.Lower(advance),method,new(),encodings,flow){LoopSchedule=plan};
    }
}
