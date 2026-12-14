using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Check the compiled loop against a sequential byte-array oracle.</summary>
public sealed class AutomaticRamLoopTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reduction_and_alias_updates_match_under_stalls(bool alias)
    {
        byte[] a = [255, 3, 5, 7];
        byte[] b = alias ? a : [2, 4, 9, 11];
        int[] indices = [1, 0, 1, 1];
        var (d, plan) = CilCompiler.BuildScheduledRamLoop("RamLoop", a, b, indices,
            (acc, x, y) => acc + x * y, alias);
        Assert.Equal(!alias, plan.Starts["iter_00_left"] == plan.Starts["iter_00_right"]);
        var broken = plan.Starts.ToDictionary();
        broken["iter_00_commit"] = 0;
        Assert.Throws<ArgumentException>(() => plan.ValidateAssignments(broken));
        var machine = new HardwareGraphMachine(d.Graph, d.Inputs, d.Outputs, d.NextState, d.ResetValues, d.Memories);
        var rng = new Random(1214);
        for (int epoch = 0; epoch < 2; epoch++)
        {
            machine.Reset();
            byte expected = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                expected = unchecked((byte)(expected + a[indices[i]] * b[i]));
                if (alias) a[indices[i]] = expected;
            }
            int enabled = 0;
            for (int tick = 0; enabled < plan.CycleCount && tick < 512; tick++)
            {
                Assert.Equal(0, (int)machine.ReadOutput("done"));
                int advance = rng.Next(2);
                machine.SetInput("advance", advance);
                var before = machine.ReadOutput("result");
                machine.Tick();
                if (advance == 0) Assert.Equal(before, machine.ReadOutput("result"));
                enabled += advance;
            }
            Assert.Equal(1, (int)machine.ReadOutput("done"));
            Assert.Equal(expected, (byte)machine.ReadOutput("result"));
        }

        // Allow independent HDL replay from an explicitly selected artifact root.
        string? root = Environment.GetEnvironmentVariable("SHARPHDL_LOOP_EVIDENCE");
        if (root is not null)
        {
            Assert.True(Directory.Exists(root));
            var module = alias ? "UpdateLoop" : "FirLoop";
            File.WriteAllText(Path.Combine(root, module + ".v"),
                CoreVerilogEmitter.Emit(d.Graph, d.Inputs, d.Outputs, d.NextState, d.ResetValues, d.Memories, module));
        }
    }

    /// <summary>Restart before every enabled edge, including a stalled store.
    /// Only stores from the completed prefix may affect the restarted reduction.</summary>
    [Fact]
    public void Reset_at_each_phase_retains_only_committed_stores()
    {
        byte[] initial = [3, 7, 11];
        int[] addresses = [1, 0, 1];
        var (d, plan) = CilCompiler.BuildScheduledRamLoop("Restart", initial, initial,
            addresses, (s, x, y) => s + x * y, true);
        for (int cut = 0; cut <= plan.CycleCount; cut++)
        {
            var m = new HardwareGraphMachine(d.Graph, d.Inputs, d.Outputs, d.NextState, d.ResetValues, d.Memories);
            m.Reset();
            m.SetInput("advance", 1);
            for (int i = 0; i < cut; i++) m.Tick();
            m.SetInput("advance", 0);
            m.Tick();
            m.Reset();
            Assert.Equal(0, (int)m.ReadOutput("result"));
            Assert.Equal(0, (int)m.ReadOutput("done"));

            var ram = initial.ToArray();
            byte Replay(int edges)
            {
                byte sum = 0;
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (plan.Starts[$"iter_0{i}_store"] >= edges) break;
                    int index = addresses[i];
                    sum = unchecked((byte)(sum + ram[index] * ram[i]));
                    ram[index] = sum;
                }
                return sum;
            }
            Replay(cut);
            byte expected = Replay(plan.CycleCount);
            m.SetInput("advance", 1);
            for (int i = 0; i < plan.CycleCount; i++) m.Tick();
            Assert.Equal(1, (int)m.ReadOutput("done"));
            Assert.Equal(expected, (byte)m.ReadOutput("result"));
        }
    }

    [Fact]
    public void Invalid_indices_and_unadmitted_operations_fail_before_lowering()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CilCompiler.BuildScheduledRamLoop("Bad", [1], [2], [-1], (s,x,y) => s+x));
        Assert.Throws<NotSupportedException>(() =>
            CilCompiler.BuildScheduledRamLoop("Bad", [1], [2], [0], (s,x,y) => s+x/y));
        Assert.Throws<NotSupportedException>(() =>
            CilCompiler.BuildScheduledRamLoop("Bad", [1], [2], [0], (s,x,y) => checked(s+x)));
    }
}
