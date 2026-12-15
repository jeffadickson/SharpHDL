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

    public static uint OddRead(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
            if((i&1)!=0) sum+=data[i];
        return sum;
    }

#if !DEBUG
    public static uint SharedMath(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
        {
            uint x=data[i];
            sum+=((x+3)*(i+5))^(x*7);
        }
        return sum;
    }

    [Fact]
    public void Shared_lanes_serialize_independent_operations_and_preserve_results()
    {
        uint[] data=[0,1,7,uint.MaxValue,0x80000000,8];
        var method=typeof(PredicatedLoopTests).GetMethod(nameof(SharedMath))!;
        var c=CilCompiler.BuildScheduledSequential(method,"SharedMath",new()
        {
            LoopInitiationInterval=1,ShareLoopArithmetic=true,MemoryDepth=data.Length,
            InitialMemory=Array.ConvertAll(data,x=>(System.Numerics.BigInteger)x),Stallable=true
        });
        var d=c.Design;
        var plan=c.LoopSchedule!;
        Assert.Equal(3,plan.AchievedII);
        Assert.Contains("arithmetic",plan.Diagnostic);
        Assert.Single(d.Graph.Nodes,n=>n.Operation==Core.HardwareOperation.Multiply);
        Assert.Single(d.Graph.Nodes,n=>n.Name=="loop_add_0");
        var m=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        m.Reset();
        for(uint count=0;count<=7;count++)
        {
            m.SetInput("arg1",count);m.SetInput("advance",1);m.SetInput("start",1);m.Tick();m.SetInput("start",0);
            int edges=0;
            for(int t=0;t<100 && m.ReadOutput("done")==0;t++)
            {
                int active=t%4==0?0:1;
                m.SetInput("advance",active);m.Tick();edges+=active;
            }
            Assert.Equal(1,(int)m.ReadOutput("done"));
            Assert.Equal(plan.ExecutionEdges(count),edges);
            Assert.Equal(count>6?1:0,(int)m.ReadOutput("fault"));
            Assert.Equal(count>6?0u:SharedMath(data,count),(uint)m.ReadOutput("result"));
        }
        Assert.Throws<NotSupportedException>(()=>CilCompiler.BuildScheduledSequential(method,"Invalid",
            new() { ShareLoopArithmetic=true,LoopInitiationInterval=1,LoopMultiplyLatency=2 }));
        Assert.Throws<NotSupportedException>(()=>CilCompiler.BuildScheduledSequential(method,"Invalid",
            new() { ShareLoopArithmetic=true }));
    }

    public static uint Matrix(uint[] data,uint rows,uint columns)
    {
        uint sum=0;
        for(uint row=0;row<rows;row++)
            for(uint col=0;col<columns;col++)
                sum+=data[row*columns+col]*17;
        return sum;
    }

    public static uint WrongStride(uint[] data,uint rows,uint columns)
    {
        uint sum=0;
        for(uint row=0;row<rows;row++)
            for(uint col=0;col<columns;col++)
                sum+=data[row*rows+col];
        return sum;
    }

    [Fact]
    public void Row_boundaries_do_not_drain_the_pipeline()
    {
        uint[] data=[1,7,uint.MaxValue,4,9,8];
        var c=Compile(nameof(Matrix),data,3);
        var plan=c.LoopSchedule!;
        Assert.True(plan.IsRectangular);
        Assert.Equal(1,plan.AchievedII);
        Assert.Equal(2,c.ControlFlow.NaturalLoops.Count);
        var d=c.Design;
        var m=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        m.Reset();
        var rng=new Random(121421);
        foreach(var (rows,cols) in new (uint,uint)[]{(0,3),(uint.MaxValue,0),(2,3),(3,2),(6,1),(2,4),(65536,65536),(1,1)})
        {
            m.SetInput("arg1",rows);m.SetInput("arg2",cols);m.SetInput("start",1);m.SetInput("advance",1);m.Tick();
            m.SetInput("arg1",0);m.SetInput("arg2",0);m.SetInput("start",0);
            int edges=0;
            for(int t=0;t<200 && m.ReadOutput("done")==0;t++)
            {
                int enable=rng.Next(2);
                m.SetInput("advance",enable);m.Tick();edges+=enable;
            }
            ulong length=(ulong)rows*cols;
            Assert.Equal(1,(int)m.ReadOutput("done"));
            Assert.Equal(plan.ExecutionEdges((uint)Math.Min(length,7UL)),edges);
            Assert.Equal(length>6?1:0,(int)m.ReadOutput("fault"));
            Assert.Equal(length>6?plan.IlOffsets["left"]:0,(int)m.ReadOutput("fault_il"));
            Assert.Equal(length>6 || length==0?0u:Matrix(data,rows,cols),(uint)m.ReadOutput("result"));
        }
        Assert.Throws<NotSupportedException>(()=>Compile(nameof(WrongStride),data,1));
    }

    public static uint TwoProducts(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++)
        {
            uint x=data[i];
            sum+=(x*17)^(i*31);
        }
        return sum;
    }

    [Theory]
    [InlineData(nameof(Filter),32)]
    [InlineData(nameof(TwoProducts),64)]
    public void Iterative_reservations_prevent_cross_iteration_collisions(string name,int ii)
    {
        uint[] data=[uint.MaxValue,2,0x80000001,5,0,9];
        var compiled=CilCompiler.BuildScheduledSequential(typeof(PredicatedLoopTests).GetMethod(name)!,name,new()
        {
            MemoryDepth=data.Length,InitialMemory=Array.ConvertAll(data,w=>(System.Numerics.BigInteger)w),
            Stallable=true,LoopInitiationInterval=1,ShareIterativeMultiplier=true
        });
        var plan=compiled.LoopSchedule!;
        Assert.Equal(ii,plan.AchievedII);
        Assert.Contains("iterative",plan.Diagnostic);
        Assert.True(plan.Depth>ii);
        Assert.DoesNotContain(compiled.Design.Graph.Nodes,n=>n.Operation==Core.HardwareOperation.Multiply);
        var d=compiled.Design;
        var m=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        m.Reset();
        foreach(uint count in new uint[]{0,6,7,2})
        {
            m.SetInput("arg1",count);m.SetInput("advance",1);m.SetInput("start",1);m.Tick();m.SetInput("start",0);
            int edges=0;
            for(int t=0;t<900 && m.ReadOutput("done")==0;t++)
            {
                int advance=t%5==1?0:1;
                m.SetInput("advance",advance);m.Tick();edges+=advance;
            }
            Assert.Equal(1,(int)m.ReadOutput("done"));
            Assert.Equal(plan.ExecutionEdges(count),edges);
            Assert.Equal(count>6?1:0,(int)m.ReadOutput("fault"));
            Assert.Equal(count>6?0u:name==nameof(Filter)?Filter(data,count):TwoProducts(data,count),(uint)m.ReadOutput("result"));
        }
    }

    [Fact]
    public void Conflicting_multiplier_profiles_are_rejected()
    {
        Assert.Throws<NotSupportedException>(()=>CilCompiler.BuildScheduledSequential(
            typeof(PredicatedLoopTests).GetMethod(nameof(Filter))!,"Invalid",
            new() { ShareIterativeMultiplier=true, LoopInitiationInterval=1, LoopMultiplyLatency=2 }));
    }

    [Fact]
    public void Skipped_out_of_range_reads_neither_fault_nor_change_the_sum()
    {
        uint[] data=[7,13,19,23];
        var c=Compile(nameof(OddRead),data,1);
        var plan=c.LoopSchedule!;
        Assert.Equal(1,plan.AchievedII);
        var d=c.Design;
        var m=new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        m.Reset();
        for(uint count=0;count<=7;count++)
        {
            m.SetInput("arg1",count);m.SetInput("start",1);m.SetInput("advance",1);m.Tick();m.SetInput("start",0);
            int edges=0;
            for(int t=0;t<90 && m.ReadOutput("done")==0;t++)
            {
                int advance=t%3==1?0:1;
                m.SetInput("advance",advance);m.Tick();edges+=advance;
            }
            Assert.Equal(1,(int)m.ReadOutput("done"));
            Assert.Equal(plan.ExecutionEdges(Math.Min(count,6u)),edges);
            Assert.Equal(count>=6?1:0,(int)m.ReadOutput("fault"));
            Assert.Equal(count>=6?plan.IlOffsets["left"]:0,(int)m.ReadOutput("fault_il"));
            Assert.Equal(count>=6?0u:OddRead(data,count),(uint)m.ReadOutput("result"));
        }
    }

    public static uint RecurringGuard(uint[] data,uint count)
    {
        uint sum=0;
        for(uint i=0;i<count;i++) if(sum<i) sum+=data[i];
        return sum;
    }

    [Fact]
    public void Cannot_speculate_a_loop_carried_read_guard() =>
        Assert.Throws<NotSupportedException>(()=>Compile(nameof(RecurringGuard),[1,2],1));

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
