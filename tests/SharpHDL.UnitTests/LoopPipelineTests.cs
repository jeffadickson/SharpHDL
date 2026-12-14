using System.Numerics;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Compare physical issue cost and retirement with a plain CLR loop.</summary>
public sealed class LoopPipelineTests
{
    /// <summary>Two independent synchronous operands and a running sum.</summary>
    public static uint Dot(uint[] a,uint[] b,uint start,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++) sum+=a[start+i]*b[i];
        return sum;
    }

    /// <summary>When a and b alias, writes may feed future coefficients.</summary>
    public static uint Feedback(uint[] a,uint[] b,uint start,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
        {
            uint j=start+i;
            sum+=a[j]*b[i];
            a[j]=sum;
        }
        return sum;
    }

    /// <summary>Two names for one RAM should require only one read per index.</summary>
    public static uint Fold(uint[] a,uint[] b,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++) sum^=a[i]+b[i];
        return sum;
    }

    /// <summary>Unequal paths, multiple multiplies and an induction operand.</summary>
    public static uint Polynomial(uint[] a,uint[] b,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++) sum+=((a[i]*17u+i)^(b[i]+9u))*31u;
        return sum;
    }

    /// <summary>The accumulator must finish multiplying before the next iteration consumes it.</summary>
    public static uint Hash(uint[] a,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++) sum=(sum^a[i])*16777619u;
        return sum;
    }

#if DEBUG
    [Fact]
    public void Unoptimized_control_flow_is_diagnosed()
    {
        Assert.Throws<NotSupportedException>(()=>CilCompiler.BuildScheduledSequential(
            typeof(LoopPipelineTests).GetMethod(nameof(Fold))!,"DebugFold",
            new SequentialOptions{MemoryDepth=4,LoopInitiationInterval=1}));
    }
#else
    [Theory]
    [InlineData(false,1)]
    [InlineData(false,3)]
    [InlineData(false,8)]
    [InlineData(true,1)]
    [InlineData(true,3)]
    [InlineData(true,8)]
    public void Arithmetic_graph_tracks_data_and_recurrences(bool hash,int latency)
    {
        var rng=new Random(121416);
        uint[] Words()=>Enumerable.Range(0,17).Select(_=>(uint)rng.NextInt64(1L<<32)).ToArray();
        uint[] a=Words(),b=Words();
        var memories=new Dictionary<int,BigInteger[]>{{0,a.Select(x=>(BigInteger)x).ToArray()}};
        if(!hash) memories.Add(1,b.Select(x=>(BigInteger)x).ToArray());
        var method=typeof(LoopPipelineTests).GetMethod(hash?nameof(Hash):nameof(Polynomial))!;
        var c=CilCompiler.BuildScheduledSequential(method,"Arithmetic",new SequentialOptions {
            MemoryDepth=a.Length,InitialMemories=memories,LoopInitiationInterval=1,
            LoopMultiplyLatency=latency,Stallable=true});
        var schedule=c.LoopSchedule!;
        Assert.Equal(hash?latency+1:1,schedule.AchievedII);
        Assert.Equal(hash?latency+2:2*latency+4,schedule.Depth);
        if(hash) Assert.Contains("recurrence",schedule.Diagnostic);
        var d=c.Design;
        var sim=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        sim.Reset();
        foreach(uint count in new uint[]{0,1,17,18,7})
        {
            sim.SetInput(hash?"arg1":"arg2",count);
            sim.SetInput("start",1);sim.SetInput("advance",1);sim.Tick();sim.SetInput("start",0);
            int edges=0;
            for(int t=0;t<1000 && sim.ReadOutput("done")==0;t++)
            {
                int advance=rng.Next(2);
                sim.SetInput("advance",advance);sim.Tick();edges+=advance;
            }
            Assert.Equal(schedule.ExecutionEdges(count),edges);
            Assert.Equal(1,(int)sim.ReadOutput("done"));
            Assert.Equal(count>17?1:0,(int)sim.ReadOutput("fault"));
            Assert.Equal(count>17?0u:hash?Hash(a,count):Polynomial(a,b,count),(uint)sim.ReadOutput("result"));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void Invalid_pipeline_depth_fails_before_lowering(int depth)
    {
        var method=typeof(LoopPipelineTests).GetMethod(nameof(Hash))!;
        Assert.Throws<ArgumentOutOfRangeException>(()=>CilCompiler.BuildScheduledSequential(method,"Bad",
            new SequentialOptions{LoopInitiationInterval=1,LoopMultiplyLatency=depth}));
    }

    [Fact]
    public void Identical_reads_forward_and_timeout_does_not_poison_next_transaction()
    {
        uint[] words=[1,2,uint.MaxValue,4];
        var c=CilCompiler.BuildScheduledSequential(typeof(LoopPipelineTests).GetMethod(nameof(Fold))!,
            "Fold",new SequentialOptions{MemoryDepth=4,InitialMemories=new Dictionary<int,BigInteger[]>{{0,[1,2,uint.MaxValue,4]}},
                RamAliases=new Dictionary<int,int>{{1,0}},MaxCycles=5,LoopInitiationInterval=1});
        Assert.Equal(1,c.LoopSchedule!.AchievedII);
        var d=c.Design;
        var sim=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        sim.Reset();
        foreach(uint count in new uint[]{4,3})
        {
            sim.SetInput("arg2",count);
            sim.SetInput("start",1);sim.Tick();sim.SetInput("start",0);
            for(int i=0;i<7 && sim.ReadOutput("done")==0;i++)sim.Tick();
            Assert.Equal(1,(int)sim.ReadOutput("done"));
            Assert.Equal(count==4?1:0,(int)sim.ReadOutput("timeout"));
            Assert.Equal(count==4?0u:Fold(words,words,count),(uint)sim.ReadOutput("result"));
        }
    }

    [Theory]
    [InlineData("Dot",false,1)]
    [InlineData("Dot",true,2)]
    [InlineData("Feedback",false,2)]
    [InlineData("Feedback",true,5)]
    [InlineData("Update",false,2)]
    public void Counted_loop_preserves_prefix_and_interval(string kernel,bool alias,int interval)
    {
        uint[] a=[3,5,7,11,13];
        uint[] b=alias?a:[17,19,23,29];
        bool single=kernel=="Update";
        var m=(single?typeof(DynamicLoopTests):typeof(LoopPipelineTests)).GetMethod(kernel)!;
        var init=new Dictionary<int,BigInteger[]>{{0,a.Select(v=>(BigInteger)v).ToArray()}};
        var depths=new Dictionary<int,int>{{0,a.Length}};
        if(!single&&!alias){init.Add(1,b.Select(v=>(BigInteger)v).ToArray());depths.Add(1,b.Length);}
        var c=CilCompiler.BuildScheduledSequential(m,"Pipe",new SequentialOptions {
            LoopInitiationInterval=1,Stallable=true,InitialMemories=init,MemoryDepths=depths,
            RamAliases=alias?new Dictionary<int,int>{{1,0}}:null
        });
        var plan=Assert.IsType<CilLoopSchedule>(c.LoopSchedule);
        Assert.Equal(interval,plan.AchievedII);
        Assert.Equal(interval==1,plan.Diagnostic==null);
        Assert.Equal(plan.Banks,c.Design.Memories.Count);
        var d=c.Design;
        var sim=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        sim.Reset();
        var rng=new Random(121415);
        foreach(var (origin,count) in new (uint,uint)[]{(0,0),(1,4),(0,3),(3,4),(0,5),(uint.MaxValue,1),(0,4)})
        {
            uint result=0;
            bool failed=false;
            try
            {
                result=single?DynamicLoopTests.Update(a,origin,count):
                    kernel=="Dot"?Dot(a,b,origin,count):Feedback(a,b,origin,count);
            }
            catch(IndexOutOfRangeException){failed=true;}
            sim.SetInput(single?"arg1":"arg2",origin);
            sim.SetInput(single?"arg2":"arg3",count);
            sim.SetInput("advance",1);sim.SetInput("start",1);sim.Tick();sim.SetInput("start",0);
            int edges=0;
            for(int tick=0;tick<200&&sim.ReadOutput("done")==0;tick++)
            {
                int enable=rng.Next(2);
                sim.SetInput("advance",enable);sim.Tick();edges+=enable;
                if(enable==0)Assert.Equal(0,(int)sim.ReadOutput("done"));
            }
            Assert.Equal(1,(int)sim.ReadOutput("done"));
            Assert.Equal(failed?1:0,(int)sim.ReadOutput("fault"));
            Assert.Equal(result,(uint)sim.ReadOutput("result"));
            if(!failed)Assert.Equal(plan.ExecutionEdges(count),edges);
            else Assert.Contains((int)sim.ReadOutput("fault_il"),plan.IlOffsets.Values);
        }
    }

#endif
    [Fact]
    public void Unsupported_control_flow_is_rejected()
    {
        var m=typeof(DynamicLoopTests).GetMethod("Store")!;
        var ex=Assert.Throws<NotSupportedException>(()=>CilCompiler.BuildScheduledSequential(m,"Bad",
            new SequentialOptions{MemoryDepth=4,LoopInitiationInterval=1}));
        Assert.Contains("counted reduction",ex.Message);
        Assert.Throws<ArgumentOutOfRangeException>(()=>CilCompiler.BuildScheduledSequential(m,"Bad",
            new SequentialOptions{MemoryDepth=4,LoopInitiationInterval=0}));
    }
}
