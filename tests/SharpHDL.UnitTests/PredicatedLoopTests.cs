using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Compare scheduled write effects and precise exceptions to the CLR.</summary>
public sealed class PredicatedLoopTests
{
    public static uint Filter(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
        {
            uint word=data[i];
            if((word&1)!=0) sum+=word*17;
        }
        return sum;
    }

    public static uint Update(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
        {
            uint word=data[i];
            if(word<=i) continue;
            sum+=word*17;
            data[i]=sum+1;
        }
        return sum;
    }

    public static uint UnsafeRead(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
            if((i&1)!=0) sum+=data[i];
        return sum;
    }

#if !DEBUG
    [Fact]
    public void Reject_a_load_bypassed_by_the_predicate()
    {
        Assert.Throws<NotSupportedException>(()=>Compile(nameof(UnsafeRead),[1,2],1));
    }

    static ScheduledCilCompilation Compile(string name,uint[] words,int latency) =>
        CilCompiler.BuildScheduledSequential(typeof(PredicatedLoopTests).GetMethod(name)!,name,new()
        {
            MemoryDepth=words.Length,InitialMemory=Array.ConvertAll(words,w=>(System.Numerics.BigInteger)w),
            Stallable=true,LoopInitiationInterval=1,LoopMultiplyLatency=latency
        });

    [Theory]
    [InlineData(nameof(Filter),1)]
    [InlineData(nameof(Filter),3)]
    [InlineData(nameof(Update),1)]
    [InlineData(nameof(Update),4)]
    public void Guard_follows_each_token_and_preserves_the_fault_prefix(string name,int latency)
    {
        uint[] data=[0,7,1,0xffffffff,4,9,3,0x80000000,1];
        var compiled=Compile(name,data,latency);
        var plan=compiled.LoopSchedule!;
        Assert.Equal(name==nameof(Update)?2:1,plan.AchievedII);
        Assert.Contains("guard",plan.IlOffsets.Keys);
        var d=compiled.Design;
        var machine=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        machine.Reset();
        var rng=new Random(261214);
        // Reuse RAM across invocations. A skipped or speculative write changes a later result.
        foreach(uint count in new uint[]{0,1,2,9,14,9,3,8})
        {
            uint expected=0;
            bool fault=false;
            try { expected=name==nameof(Update)?Update(data,count):Filter(data,count); }
            catch(IndexOutOfRangeException) { fault=true; }
            machine.SetInput("arg1",count);
            machine.SetInput("advance",1);machine.SetInput("start",1);machine.Tick();
            machine.SetInput("start",0);machine.SetInput("arg1",0);
            int edges=0;
            for(int t=0;t<300 && machine.ReadOutput("done")==0;t++)
            {
                int advance=rng.Next(2);
                machine.SetInput("advance",advance);machine.Tick();edges+=advance;
            }
            Assert.Equal(1,(int)machine.ReadOutput("done"));
            Assert.Equal(plan.ExecutionEdges(Math.Min(count,10u)),edges);
            Assert.Equal(fault?1:0,(int)machine.ReadOutput("fault"));
            Assert.Equal(fault?plan.IlOffsets["left"]:0,(int)machine.ReadOutput("fault_il"));
            Assert.Equal(expected,(uint)machine.ReadOutput("result"));
        }
    }
#endif
}
