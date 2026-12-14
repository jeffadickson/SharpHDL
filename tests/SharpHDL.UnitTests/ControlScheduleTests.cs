using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Execute scheduled control paths against actual CLR results and instruction timing.</summary>
public sealed class ControlScheduleTests
{
    public static uint Choose(uint x, uint y)
    {
        uint value = (x + y) ^ (y - 13);
        switch (x & 7)
        {
            case 0: return ~value;
            case 1: value += x; break;
            case 2: value ^= y; break;
            case 3: value &= y; break;
            case 4: value -= x; break;
            default: value |= y; break;
        }
        return value + (x < y ? x + 5 : y - 2);
    }

    static ScheduledCilCompilation Compile(string method, SequentialOptions options) =>
        CilCompiler.BuildScheduledSequential(typeof(ControlScheduleTests).GetMethod(method)!, method, options);

    static (uint Value, int Edges) Run(ScheduledCilCompilation program, uint x, uint y, bool timeout = false)
    {
        var d = program.Design;
        var m = new HardwareGraphMachine(d.Graph,d.Inputs,d.Outputs,d.NextState,d.ResetValues,d.Memories);
        m.Reset();
        m.SetInput("advance", 1);
        m.SetInput("arg0", x);
        m.SetInput("arg1", y);
        m.SetInput("start", 1);
        m.Tick();
        m.SetInput("start", 0);
        int edges = 0;
        for (int tick = 0; tick < 8192 && m.ReadOutput("done") == 0; ++tick)
        {
            int enable = tick % 4 == 1 ? 0 : 1;
            m.SetInput("advance", enable);
            m.Tick();
            edges += enable;
        }
        Assert.Equal(1, (int)m.ReadOutput("done"));
        Assert.Equal(timeout ? 1 : 0, (int)m.ReadOutput("fault"));
        Assert.Equal(timeout ? 1 : 0, (int)m.ReadOutput("timeout"));
        return ((uint)m.ReadOutput("result"), edges);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(17, null)]
    [InlineData(2, 1)]
    public void Reject_invalid_or_conflicting_budgets(int size, int? interval)
    {
        var options = new SequentialOptions { ControlFlowBlockSize = size, LoopInitiationInterval = interval };
        Assert.Throws<NotSupportedException>(() => Compile(nameof(Choose), options));
        Assert.Throws<NotSupportedException>(() => CilCompiler.BuildSequential(
            typeof(ControlScheduleTests).GetMethod(nameof(Choose))!, "legacy", options));
    }

    [Fact]
    public void Switch_join_and_early_return_preserve_wraparound()
    {
        var single = Compile(nameof(Choose), new() { Stallable = true });
        var grouped = Compile(nameof(Choose), new() { Stallable = true, ControlFlowBlockSize = 8 });
        Assert.Empty(single.GroupedOffsets);
        Assert.True(grouped.StateOffsets.Count < single.StateOffsets.Count);
        Assert.All(grouped.GroupedOffsets, pair =>
        {
            Assert.InRange(pair.Value.Count, 2, 8);
            Assert.Equal(grouped.StateOffsets[pair.Key], pair.Value[0]);
        });
        var rng = new Random(7741);
        for (uint i = 0; i < 32; i++)
        {
            uint x = ((uint)rng.NextInt64(1L << 32) & ~7u) | (i & 7);
            uint y = (uint)rng.NextInt64(1L << 32);
            var actual = Run(grouped, x, y);
            Assert.Equal(Choose(x, y), actual.Value);
            Assert.True(actual.Edges < Run(single, x, y).Edges);
        }
    }
}
