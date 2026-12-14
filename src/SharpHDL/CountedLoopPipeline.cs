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
}

public static partial class CilCompiler
{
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
            locals.Count is < 2 or > 3 || locals.Any(l=>l.LocalType != typeof(uint))) throw Reject();
        Take("ldc.i4.0"); Take("stloc.0"); Take("ldc.i4.0"); Take("stloc.1");
        var jump = Take("br","br.s");
        int header = Peek().Offset;
        void Index()
        {
            if (hasOrigin) Take("ldarg."+n);
            Take("ldloc.1");
            if (hasOrigin) Take("add");
        }
        bool cached = hasOrigin && Peek().Name == "ldarg."+n;
        if (cached) { Index(); Take("stloc.2"); }
        Take("ldloc.0"); Take("ldarg.0");
        if (cached) Take("ldloc.2"); else Index();
        var first = Take("ldelem.u4");
        Instruction? second = null, combine = null;
        string[] binary = ["add","sub","mul","and","or","xor"];
        if (n == 2)
        {
            Take("ldarg.1"); Take("ldloc.1");
            second = Take("ldelem.u4");
            combine = Take(binary);
        }
        var reduce = Take(binary);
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
        Take("ldloc.1"); Take("ldc.i4.1"); Take("add"); Take("stloc.1");
        if ((int)jump.Operand != Peek().Offset) throw Reject();
        Take("ldloc.1"); Take("ldarg."+(hasOrigin ? n+1 : n));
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
        int termAt = shared && !forward ? 2 : 1;
        int sumAt = termAt + (combine == null ? 0 : 1);
        int writeAt = sumAt + 1;
        // A read and store cannot use the same single-port slot. Delay
        // writeback to the next odd slot to retain the optimal II of two.
        if (store != null && !serialize && writeAt % 2 == 0) writeAt++;
        int last = store == null ? sumAt : writeAt;
        var ops = new List<LoopOperation>();
        var cycles = new Dictionary<string,int>(StringComparer.Ordinal);
        var offsets = new Dictionary<string,int>(StringComparer.Ordinal);
        var caps = new Dictionary<string,int>(StringComparer.Ordinal);
        void Place(string id, Instruction ins, int cycle, string resource, params string[] inputs)
        {
            var kind = ins.Name switch {
                "ldelem.u4"=>HardwareOperation.MemoryRead, "stelem.i4"=>HardwareOperation.MemoryWrite,
                "mul"=>HardwareOperation.Multiply, "sub"=>HardwareOperation.Subtract,
                "and"=>HardwareOperation.And, "or"=>HardwareOperation.Or, "xor"=>HardwareOperation.Xor,
                "add"=>HardwareOperation.Add, _=>throw Reject() };
            ops.Add(new(id,kind,32,1,resource,inputs));
            cycles.Add(id,cycle); offsets.Add(id,ins.Offset); caps[resource]=1;
        }
        Place("left",first,0,"data");
        if (second != null)
        {
            if (forward) offsets.Add("right",second.Offset);
            else Place("right",second,shared?1:0,shared?"data":"coeff");
            Place("term",combine!,termAt,"termUnit","left",forward?"left":"right");
        }
        Place("sum",reduce,sumAt,"accumulator",combine == null?"left":"term");
        if (store != null) Place("write",store,writeAt,"data","sum");
        var deps = new List<LoopDependence>{new("sum","sum",1,"RAW","accumulator")};
        if (serialize) deps.Add(new("write","left",1,"RAW","unknown cross-iteration alias"));
        // Search from the physical port lower bound. The validator checks
        // modulo occupancy as well as the distance-one recurrences.
        int ii = ops.GroupBy(x=>x.Resource).Max(g=>g.Count());
        while (ii <= last+1 && !ModuloScheduleValidator.Validate(ops,deps,caps,ii,cycles)) ii++;
        if (ii > last+1) throw Error(method,header,"No legal modulo reservation table.");
        // Keep logical read provenance in the report only. The reservation
        // table contains precisely one row per physical scheduled operation.
        if (forward) cycles.Add("right",cycles["left"]);
        var report = new CilLoopSchedule(goal,ii,last+1,shared?1:n,
            new ReadOnlyDictionary<string,int>(cycles),new ReadOnlyDictionary<string,int>(offsets),
            ii <= goal ? null : serialize ? "Store-to-load alias requires retirement before reissue."
                                         : "Single-port RAM capacity limits issue.");
        return LowerCountedLoop(method,name,o,flow,banks,report,first,second,combine,reduce,store,increment);
    }

    private static ScheduledCilCompilation LowerCountedLoop(MethodInfo method,string name,SequentialOptions o,
        InstructionControlFlow flow,ScheduledRamPlan[] banks,CilLoopSchedule plan,Instruction first,
        Instruction? second,Instruction? combine,Instruction reduce,Instruction? store,int increment)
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
        var term=b.Register("term_word",32);
        var idle=b.State("idle");
        var slots=Enumerable.Range(0,plan.AchievedII).Select(i=>b.State("slot_"+i)).ToArray();
        int last=plan.Depth-1;
        ScheduledRegister[] Pipe(string prefix,int width)=>Enumerable.Range(1,last)
            .Select(i=>b.Register(prefix+i,width)).ToArray();
        var valid=Pipe("valid_",1); var final=Pipe("final_",1);
        var error=Pipe("error_",32); var address=Pipe("address_",32);
        var payload=Pipe("payload_",32);
        var addr=origin.Value.Add(index.Value);
        var bad=ScheduledValue.Select(addr.LessThan(K(banks[0].Depth)),zero,K(first.Offset));
        if (second!=null) bad=ScheduledValue.Select(bad.Equal(zero).And(index.Value.LessThan(K(banks[1].Depth)).Not()),K(second.Offset),bad);
        var ok=bad.Equal(zero);
        var live=age.Value.LessThan(K(o.MaxCycles));
        var empty=count.Value.Equal(zero);
        var retire=valid[^1].Value;
        var finish=retire.And(final[^1].Value).Or(empty);
        var failure=retire.And(error[^1].Value.Equal(zero).Not());
        var stop=finish.Or(live.Not());
        idle.Assign(origin,baseInput,start).Assign(count,countInput,start);
        foreach(var r in new[]{index,age,acc,faultIl}) idle.Assign(r,zero,start);
        foreach(var r in valid.Concat(new[]{done,fault,timeout})) idle.Assign(r,low,start);
        idle.Transition(slots[0].Name,start);
        ScheduledValue Apply(Instruction op,ScheduledValue a,ScheduledValue c)=>op.Name switch {
            "add"=>a.Add(c),"sub"=>a.Subtract(c),"mul"=>a.Multiply(c),
            "and"=>a.And(c),"or"=>a.Or(c),"xor"=>a.Xor(c),_=>throw Error(method,op.Offset,"Unsupported operator.") };
        int sumAt=plan.Cycles["sum"];
        for(int slot=0;slot<slots.Length;slot++)
        {
            var s=slots[slot];
            var issue=slot==0?index.Value.LessThan(count.Value):low;
            var end=index.Value.Add(one).Equal(count.Value).Or(ok.Not());
            // On a bad index inject a fault token, stop fetching and drain
            // older writes. Invalid tokens never modify the accumulator or RAM.
            s.Assign(index,ScheduledValue.Select(ok,index.Value.Add(one),count.Value),issue);
            s.Assign(age,age.Value.Add(one),live);
            s.Assign(done,high,stop).Assign(timeout,live.Not(),stop)
                .Assign(fault,live.Not().Or(failure),stop)
                .Assign(faultIl,error[^1].Value,live.And(failure))
                .Transition("idle",stop).Transition(slots[(slot+1)%slots.Length].Name);
            for(int i=0;i<last;i++)
            {
                s.Assign(valid[i],i==0?issue:valid[i-1].Value);
                s.Assign(final[i],i==0?end:final[i-1].Value);
                s.Assign(error[i],i==0?bad:error[i-1].Value);
                s.Assign(address[i],i==0?addr:address[i-1].Value);
            }
            if(slot==0)
            {
                s.Read(ram,addr.Resize(banks[0].AddressWidth),x,issue.And(ok).And(live));
                if(second!=null && plan.Banks==2)
                    s.Read(rhs,index.Value.Resize(banks[1].AddressWidth),y,issue.And(ok).And(live));
            }
            ScheduledValue Enabled(int at)=>valid[at-1].Value.And(error[at-1].Value.Equal(zero)).And(live);
            if(second!=null && plan.Banks==1 && !forward && slot==1)
                s.Read(rhs,index.Value.Subtract(one).Resize(banks[1].AddressWidth),y,Enabled(1));
            if(combine!=null && slot==plan.Cycles["term"]%slots.Length)
                s.Assign(term,Apply(combine,x.Value,forward?x.Value:y.Value),Enabled(plan.Cycles["term"]));
            if(slot==sumAt%slots.Length)
            {
                var next=Apply(reduce,acc.Value,combine==null?x.Value:term.Value);
                s.Assign(acc,next,Enabled(sumAt));
                if(store!=null) s.Assign(payload[sumAt],next);
            }
            if(store!=null)
            {
                for(int i=sumAt+1;i<last;i++) s.Assign(payload[i],payload[i-1].Value);
                if(slot==last%slots.Length)
                    s.Write(ram,address[^1].Value.Resize(banks[0].AddressWidth),
                        payload[^1].Value.Add(K(increment)),Enabled(last));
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
