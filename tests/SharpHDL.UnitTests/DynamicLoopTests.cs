using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Run actual compiled CIL against the independent CLR method.</summary>
public sealed class DynamicLoopTests
{
    public static uint Update(uint[] words, uint start, uint count)
    {
        uint total = 0;
        for (uint i = 0; i < count; i++)
        {
            uint index = start + i;
            total += words[index];
            words[index] = total + 1;
        }
        return total;
    }

    [Fact]
    public void Direct_capture_removes_one_edge_per_iteration_and_preserves_fault_prefix()
    {
        int[] costs = new int[2];
        foreach (bool direct in new[] { false, true })
        {
            var method = typeof(DynamicLoopTests).GetMethod(nameof(Update))!;
            var c = CilCompiler.BuildScheduledSequential(method, "Dynamic", new SequentialOptions
            {
                MemoryDepth = 3, InitialMemory = [5, 7, 11], Stallable = true, DirectRamLoads = direct
            });
            var d = c.Design;
            var m = new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
            m.Reset();
            uint[] reference = [5, 7, 11];
            int Run(uint start, uint count, bool fault)
            {
                m.SetInput("arg1", start);
                m.SetInput("arg2", count);
                m.SetInput("start", 1);
                m.SetInput("advance", 0);
                Assert.Equal(0, (int)m.ReadOutput("accept"));
                m.Tick();
                m.SetInput("advance", 1);
                Assert.Equal(1, (int)m.ReadOutput("accept"));
                m.Tick();
                m.SetInput("start", 0);
                int edges = 0;
                while (m.ReadOutput("done") == 0 && edges < 500)
                {
                    m.SetInput("advance", 0);
                    m.Tick();
                    Assert.Equal(0, (int)m.ReadOutput("done"));
                    m.SetInput("advance", 1);
                    m.Tick();
                    edges++;
                }
                Assert.Equal(1, (int)m.ReadOutput("done"));
                Assert.Equal(fault ? 1 : 0, (int)m.ReadOutput("fault"));
                Assert.Equal(0, (int)m.ReadOutput("timeout"));
                if (fault)
                {
                    Assert.Throws<IndexOutOfRangeException>(() => Update(reference, start, count));
                    int offset = (int)m.ReadOutput("fault_il");
                    Assert.True(offset > 0);
                    Assert.Equal(0x95, (int)method.GetMethodBody()!.GetILAsByteArray()![offset]); // ldelem.u4
                }
                else
                {
                    Assert.Equal(0, (int)m.ReadOutput("fault_il"));
                    Assert.Equal(Update(reference, start, count), (uint)m.ReadOutput("result"));
                }
                return edges;
            }
            int empty = Run(0, 0, false);
            costs[direct ? 1 : 0] = Run(0, 3, false) - empty;
            Run(1, 3, true);
            Run(uint.MaxValue, 1, true);
            Run(0, 3, false);
        }
        Assert.Equal(3, costs[0] - costs[1]);
    }
}
