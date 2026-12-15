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

    /// <summary>Two dynamic trip counts, a skipped update and a data dependent exit.</summary>
    public static uint Nested(uint rows, uint columns)
    {
        uint total = 0xfffffff1;
        for (uint i = 0; i < rows; i++)
        {
            for (uint j = 0; j < columns; j++)
            {
                if (i == j) continue;
                if (j > i + 2) break;
                total = (total + i) * (j + 3);
            }
            total = total * 17 + i;
        }
        return total;
    }

    [Fact]
    public void Nested_dynamic_latches_share_one_component_but_keep_two_headers()
    {
        var nested = Compile(nameof(Nested), new() { Stallable = true, ControlFlowBlockSize = 6 });
        Assert.Single(nested.ControlFlow.LoopComponents);
        var loops = nested.ControlFlow.NaturalLoops.OrderBy(l => l.Depth).ToArray();
        Assert.Equal(new[] { 1, 2 }, loops.Select(l => l.Depth));
        Assert.All(loops[1].Body, offset => Assert.Contains(offset, loops[0].Body));
        Assert.All(loops, loop => Assert.Contains(loop.Header, nested.StateOffsets.Values));
        foreach (uint rows in new uint[] { 0, 1, 3, 5 })
            foreach (uint cols in new uint[] { 0, 1, 4, 8 })
                Assert.Equal(Nested(rows, cols), Run(nested, rows, cols).Value);
    }

    [Fact]
    public void Multiple_latches_merge_but_multi_entry_cycles_and_dead_code_do_not()
    {
        var graph = HLS.InstructionControlFlow.Analyze(new Dictionary<int,IReadOnlyList<int>>
        {
            [10] = [10], [5] = [4], [4] = [5], [3] = [1], [2] = [1],
            [1] = [1,2,3,4,5], [0] = [1]
        });
        var loop = Assert.Single(graph.NaturalLoops);
        Assert.Equal(new[] { 1, 2, 3 }, loop.Latches);
        Assert.Equal(loop.Latches, loop.Body);
    }

    public static uint Products(uint a, uint b) => a*b + (a+1)*(b-1);

#if !DEBUG
    [Fact]
    public void Group_budget_restarts_after_the_first_product()
    {
        // Release CIL emits ldarg, ldc, add, ldarg, ldc, sub between
        // the two multiply boundaries. The budget is local to each group.
        var c = Compile(nameof(Products), new() { ControlFlowBlockSize = 3 });
        Assert.Equal(new[] { 2, 3, 3 }, c.GroupedOffsets.Values
            .OrderBy(group => group[0]).Select(group => group.Count));
    }
#endif

    [Fact]
    public void Shared_multiplier_retires_to_each_stack_slot_and_charges_all_edges()
    {
        var opts = new SequentialOptions { Stallable = true, ControlFlowBlockSize = 6, ShareIterativeMultiplier = true };
        var fast = Compile(nameof(Products), new() { Stallable = true, ControlFlowBlockSize = 6 });
        var shared = Compile(nameof(Products), opts);
        Assert.Equal(2, shared.IterativeMultiplySites.Count);
        Assert.Contains("mul_step", shared.StateEncodings.Keys);
        Assert.DoesNotContain(shared.Design.Graph.Nodes, n => n.Operation == Core.HardwareOperation.Multiply);
        var rng = new Random(121414);
        foreach (uint a in new uint[] { 0, 1, uint.MaxValue, 0x80000000, (uint)rng.NextInt64(1L<<32) })
            foreach (uint b in new uint[] { 0, 1, 0x80000000, uint.MaxValue, (uint)rng.NextInt64(1L<<32) })
                Assert.Equal((Products(a,b), Run(fast,a,b).Edges + 62), Run(shared,a,b));
        var nested = Compile(nameof(Nested), opts);
        Assert.Equal(Nested(4,7), Run(nested,4,7).Value);
        var timeout = Compile(nameof(Products), new() { MaxCycles = 12, Stallable = true, ShareIterativeMultiplier = true });
        Assert.Equal(13, Run(timeout,2,3,true).Edges);
        Assert.Throws<NotSupportedException>(() => Compile(nameof(Products),
            new() { LoopInitiationInterval = 1, ShareIterativeMultiplier = true }));
    }

    public static uint Mixed(uint x, uint count) =>
        ((x << (int)count) + (x >> (int)count)) * (uint)((int)x >> (int)count);

    [Fact]
    public void Shared_shifts_mask_counts_and_preserve_signed_fill()
    {
        var slow = Compile(nameof(Mixed), new() { Stallable = true, ControlFlowBlockSize = 8,
            ShareIterativeMultiplier = true, ShareIterativeShifter = true });
        var fast = Compile(nameof(Mixed), new() { Stallable = true, ControlFlowBlockSize = 8 });
        Assert.Equal(3, slow.IterativeShiftSites.Count);
        Assert.Single(slow.IterativeMultiplySites);
        foreach (uint count in new uint[] { 0, 1, 7, 15, 30, 31, 32, 33, uint.MaxValue })
            foreach (uint x in new uint[] { 0x800001f3, 0x7fffffff, uint.MaxValue })
            {
                var actual = Run(slow,x,count);
                Assert.Equal(Mixed(x,count), actual.Value);
                Assert.Equal(Run(fast,x,count).Edges + 31 + 3*(int)(count&31), actual.Edges);
            }
        Assert.Throws<NotSupportedException>(() => Compile(nameof(Mixed),
            new() { ShareIterativeShifter = true, LoopInitiationInterval = 1 }));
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
