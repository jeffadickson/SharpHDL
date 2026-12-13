using System.Numerics;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class RtlToCoreGraphBridgeTests
{
    [Fact]
    public void Bridge_exports_stateful_arithmetic_cat_slice_mux_shift_comparisons_with_bitexact_parity()
    {
        var dut = new StatefulAluBridgeComponent();
        var design = RtlDesign.Elaborate(dut, name: "StatefulAluBridge");

        var exp1 = RtlToCoreGraphBridge.Export(design);
        Assert.True(exp1.Success, string.Join("; ", exp1.Diagnostics));
        Assert.NotNull(exp1.Graph);
        Assert.NotNull(exp1.CanonicalJson);
        Assert.NotNull(exp1.Sha256Digest);

        // Deterministic re-export & Schema v1 JSON round-trip
        var exp2 = RtlToCoreGraphBridge.Export(design);
        Assert.Equal(exp1.Sha256Digest, exp2.Sha256Digest);
        Assert.Equal(exp1.CanonicalJson, exp2.CanonicalJson);

        var parsed = HardwareGraphSerializer.Deserialize(exp1.CanonicalJson!);
        Assert.True(parsed.Success, string.Join("; ", parsed.Diagnostics));
        Assert.Equal(exp1.Sha256Digest, parsed.Sha256Digest);

        // CoreVerilogEmitter must emit valid Verilog cleanly
        string coreV = CoreVerilogEmitter.Emit(
            exp1.Graph!,
            exp1.Inputs,
            exp1.Outputs,
            exp1.NextState,
            exp1.ResetValues,
            exp1.Memories,
            "StatefulAluBridge");
        Assert.Contains("module h_StatefulAluBridge", coreV);

        // Bit-exact comparison between AsyncRtlSimulator and HardwareGraphMachine across 30 cycles
        var machine = new HardwareGraphMachine(
            exp1.Graph!,
            exp1.Inputs,
            exp1.Outputs,
            exp1.NextState,
            exp1.ResetValues,
            exp1.Memories);

        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);

        var sShape = Shape.SignedOf(8);
        sim.AddTestbench(async ctx =>
        {
            for (int cyc = 0; cyc < 30; cyc++)
            {
                BigInteger uIn = (cyc * 13 + 5) & 0xFF;
                BigInteger sIn = sShape.NormalizeBits((cyc % 2 == 0 ? 1 : -1) * ((cyc * 7) % 100));
                int sel = cyc % 2;

                ctx.Set(dut.UIn, uIn);
                ctx.Set(dut.SIn, sIn);
                ctx.Set(dut.Sel, sel);

                machine.SetInput("u_in", uIn);
                machine.SetInput("s_in", sIn);
                machine.SetInput("sel", sel);

                Assert.Equal(ctx.Get(dut.Counter), machine.ReadOutput("counter"));
                Assert.Equal(ctx.Get(dut.ArithOut), machine.ReadOutput("arith_out"));
                Assert.Equal(ctx.Get(dut.CatOut), machine.ReadOutput("cat_out"));
                Assert.Equal(ctx.Get(dut.CmpFlags), machine.ReadOutput("cmp_flags"));
                Assert.Equal(ctx.Get(dut.ShiftOut), machine.ReadOutput("shift_out"));

                await ctx.Tick("sync");
                machine.Tick();
            }
        });
        sim.Run();
    }

    [Fact]
    public void Bridge_handles_memory_and_registered_output_port_without_identifier_collision()
    {
        var dut = new MemAndRegisteredOutBridgeComponent();
        var design = RtlDesign.Elaborate(dut, name: "MemRegOutBridge");

        var exp = RtlToCoreGraphBridge.Export(design);
        Assert.True(exp.Success, string.Join("; ", exp.Diagnostics));
        Assert.NotNull(exp.Graph);
        Assert.Empty(exp.Inputs.Keys.Intersect(exp.Outputs.Keys));
        Assert.Single(exp.Memories);

        string coreV = CoreVerilogEmitter.Emit(
            exp.Graph!,
            exp.Inputs,
            exp.Outputs,
            exp.NextState,
            exp.ResetValues,
            exp.Memories,
            "MemRegOutBridge");
        Assert.Contains("module h_MemRegOutBridge", coreV);
        Assert.Contains("mem_scratch", coreV);

        var machine = new HardwareGraphMachine(
            exp.Graph!,
            exp.Inputs,
            exp.Outputs,
            exp.NextState,
            exp.ResetValues,
            exp.Memories);

        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            // Initial read at addr=2 -> 30, reg_out initialized to 0xAA
            ctx.Set(dut.We, 0);
            ctx.Set(dut.Addr, 2);
            ctx.Set(dut.WData, 0);
            machine.SetInput("we", 0);
            machine.SetInput("addr", 2);
            machine.SetInput("wdata", 0);

            Assert.Equal(30, ctx.Get(dut.RData));
            Assert.Equal(30, machine.ReadOutput("rdata"));
            Assert.Equal(0xAA, ctx.Get(dut.RegOut));
            Assert.Equal(0xAA, machine.ReadOutput("reg_out"));

            // Write 0x77 to addr=2 while updating RegOut <= rdata + 1
            ctx.Set(dut.We, 1);
            ctx.Set(dut.WData, 0x77);
            machine.SetInput("we", 1);
            machine.SetInput("wdata", 0x77);
            await ctx.Tick("sync");
            machine.Tick();

            Assert.Equal(0x77, ctx.Get(dut.RData));
            Assert.Equal(0x77, machine.ReadOutput("rdata"));
            Assert.Equal(31, ctx.Get(dut.RegOut));
            Assert.Equal(31, machine.ReadOutput("reg_out"));
        });
        sim.Run();
    }

    [Fact]
    public void Bridge_exports_MatrixMultiplyKernel_and_matches_reference_on_HardwareGraphMachine()
    {
        var kernel = new MatrixMultiplyKernel(2, 2, 2, elementWidth: 8, accumulatorWidth: 24, signed: true);
        var design = RtlDesign.Elaborate(kernel, name: "MatMul2x2Bridge");

        var exp = RtlToCoreGraphBridge.Export(design);
        Assert.True(exp.Success, string.Join("; ", exp.Diagnostics));
        Assert.NotNull(exp.Graph);
        Assert.Equal(3, exp.Memories.Count);

        string coreV = CoreVerilogEmitter.Emit(
            exp.Graph!,
            exp.Inputs,
            exp.Outputs,
            exp.NextState,
            exp.ResetValues,
            exp.Memories,
            "MatMul2x2Bridge");
        Assert.Contains("module h_MatMul2x2Bridge", coreV);

        var machine = new HardwareGraphMachine(
            exp.Graph!,
            exp.Inputs,
            exp.Outputs,
            exp.NextState,
            exp.ResetValues,
            exp.Memories);

        long[] a = [2, -3, 4, -5];
        long[] b = [6, -1, 3, 7];
        var expected = MatrixMultiplyReference.Multiply(a, b, 2, 2, 2, 8, 24, signed: true);
        var elemShape = Shape.SignedOf(8);

        machine.SetInput("start", 0);
        machine.SetInput("load_b_en", 0);
        machine.SetInput("load_b_addr", 0);
        machine.SetInput("load_b_data", 0);
        machine.SetInput("read_c_addr", 0);

        for (int i = 0; i < a.Length; i++)
        {
            machine.SetInput("load_a_en", 1);
            machine.SetInput("load_a_addr", i);
            machine.SetInput("load_a_data", elemShape.NormalizeBits(a[i]));
            machine.Tick();
        }
        machine.SetInput("load_a_en", 0);

        for (int i = 0; i < b.Length; i++)
        {
            machine.SetInput("load_b_en", 1);
            machine.SetInput("load_b_addr", i);
            machine.SetInput("load_b_data", elemShape.NormalizeBits(b[i]));
            machine.Tick();
        }
        machine.SetInput("load_b_en", 0);

        machine.SetInput("start", 1);
        machine.Tick();
        machine.SetInput("start", 0);

        int cycles = 0;
        while (machine.ReadOutput("done") == 0 && cycles < 50)
        {
            machine.Tick();
            cycles++;
        }
        Assert.Equal(kernel.ScheduleReport.TotalComputeCycles, cycles);
        for (int i = 0; i < expected.Length; i++)
        {
            machine.SetInput("read_c_addr", i);
            Assert.Equal(expected[i], machine.ReadOutput("read_c_data"));
        }
    }

    [Fact]
    public void Bridge_rejects_unsupported_rtl_designs_with_typed_railway_diagnostics()
    {
        Assert.False(RtlToCoreGraphBridge.Export(null!).Success);

        // 1. Multi-clock domain
        var multiClk = RtlToCoreGraphBridge.Export(RtlDesign.Elaborate(new MultiClkInvalid(), name: "MultiClk"));
        Assert.False(multiClk.Success);
        Assert.Null(multiClk.Graph);
        Assert.NotEmpty(multiClk.Diagnostics);

        // 2. Async reset domain
        var asyncRst = RtlToCoreGraphBridge.Export(RtlDesign.Elaborate(new AsyncResetInvalid(), name: "AsyncRst"));
        Assert.False(asyncRst.Success);
        Assert.Null(asyncRst.Graph);
        Assert.NotEmpty(asyncRst.Diagnostics);

        // 3. Blackbox instance
        var bb = RtlToCoreGraphBridge.Export(RtlDesign.Elaborate(new BlackboxInvalid(), name: "Blackbox"));
        Assert.False(bb.Success);
        Assert.Null(bb.Graph);
        Assert.NotEmpty(bb.Diagnostics);

        // 4. Reset-less register
        var rl = RtlToCoreGraphBridge.Export(RtlDesign.Elaborate(new ResetLessInvalid(), name: "ResetLess"));
        Assert.False(rl.Success);
        Assert.Null(rl.Graph);
        Assert.NotEmpty(rl.Diagnostics);

        // 5. Synchronous memory read port
        var syncMem = RtlToCoreGraphBridge.Export(RtlDesign.Elaborate(new SyncMemReadInvalid(), name: "SyncMem"));
        Assert.False(syncMem.Success);
        Assert.Null(syncMem.Graph);
        Assert.NotEmpty(syncMem.Diagnostics);
    }

    private sealed class StatefulAluBridgeComponent : Component
    {
        public RtlSignal UIn => Port("u_in");
        public RtlSignal SIn => Port("s_in");
        public RtlSignal Sel => Port("sel");
        public RtlSignal Counter => Port("counter");
        public RtlSignal ArithOut => Port("arith_out");
        public RtlSignal CatOut => Port("cat_out");
        public RtlSignal CmpFlags => Port("cmp_flags");
        public RtlSignal ShiftOut => Port("shift_out");

        public StatefulAluBridgeComponent() : base(new Signature([
            Signature.In("u_in", Shape.Unsigned(8)),
            Signature.In("s_in", Shape.SignedOf(8)),
            Signature.In("sel", Shape.Bit),
            Signature.Out("counter", Shape.Unsigned(8)),
            Signature.Out("arith_out", Shape.SignedOf(16)),
            Signature.Out("cat_out", Shape.Unsigned(12)),
            Signature.Out("cmp_flags", Shape.Unsigned(6)),
            Signature.Out("shift_out", Shape.SignedOf(8))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(8, "cnt_reg", init: 3);
            m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Counter, cnt);

            var negS = (-SIn).Resize(Shape.SignedOf(16));
            var sum = ((UIn.AsSigned() + SIn) - cnt).Resize(Shape.SignedOf(16));
            var prod = (SIn * Const.From(-3)).Resize(Shape.SignedOf(16));
            m.Comb.Drive(ArithOut, Value.Mux(Sel, sum + prod, negS).Resize(Shape.SignedOf(16)));

            // LSB-first concatenation: lower 4 bits = u_in[0..4], upper 8 bits = cnt
            m.Comb.Drive(CatOut, Value.Cat(UIn[0..4], cnt));

            // Pack all 6 comparison flags (LSB-first)
            m.Comb.Drive(CmpFlags, Value.Cat(
                UIn.Eq(cnt),
                UIn.Ne(cnt),
                SIn.Lt(0),
                SIn.Le(0),
                SIn.Gt(-5),
                SIn.Ge(-5)));

            // Arithmetic right shift preserves sign on SIn, Mux with u_in left-shift truncated
            var ashr = (SIn >> 2).Resize(Shape.SignedOf(8));
            var shl = (UIn << 1)[0..8].AsSigned();
            m.Comb.Drive(ShiftOut, Value.Mux(Sel, ashr, shl).Resize(Shape.SignedOf(8)));

            return m;
        }
    }

    private sealed class MemAndRegisteredOutBridgeComponent : Component
    {
        public RtlSignal We => Port("we");
        public RtlSignal Addr => Port("addr");
        public RtlSignal WData => Port("wdata");
        public RtlSignal RData => Port("rdata");
        public RtlSignal RegOut => Port("reg_out");

        public MemAndRegisteredOutBridgeComponent() : base(new Signature([
            Signature.In("we", Shape.Bit),
            Signature.In("addr", Shape.Unsigned(2)),
            Signature.In("wdata", Shape.Unsigned(8)),
            Signature.Out("rdata", Shape.Unsigned(8)),
            Signature.Out("reg_out", Shape.Unsigned(8))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var mem = new RtlMemory(Shape.Unsigned(8), 4, "scratch", [10, 20, 30, 40]);
            m.AddMemory(mem);
            var wp = mem.AddWritePort("sync");
            var rp = mem.AddReadPort("comb");

            m.Comb.Drive(wp.En, We);
            m.Comb.Drive(wp.Addr, Addr);
            m.Comb.Drive(wp.Data, WData);
            m.Comb.Drive(rp.Addr, Addr);
            m.Comb.Drive(RData, rp.Data);

            var outReg = new RtlSignal(Shape.Unsigned(8), "reg_out", init: 0xAA);
            m.Sync.Next(outReg, (rp.Data + 1).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(RegOut, outReg);
            return m;
        }
    }

    private sealed class MultiClkInvalid : Component
    {
        public MultiClkInvalid() : base(new Signature([Signature.In("d", Shape.Bit), Signature.Out("q", Shape.Bit)])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("fast"));
            m.AddDomain(new ClockDomain("slow"));
            var a = RtlSignal.Bit("a");
            var b = RtlSignal.Bit("b");
            m.Domain("fast").Next(a, Port("d"));
            m.Domain("slow").Next(b, a);
            m.Comb.Drive(Port("q"), b);
            return m;
        }
    }

    private sealed class AsyncResetInvalid : Component
    {
        public AsyncResetInvalid() : base(new Signature([Signature.In("d", Shape.Bit), Signature.Out("q", Shape.Bit)])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("sync", asyncReset: true));
            m.Sync.Next(Port("q"), Port("d"));
            return m;
        }
    }

    private sealed class BlackboxInvalid : Component
    {
        public BlackboxInvalid() : base(new Signature([Signature.In("a", Shape.Bit), Signature.Out("y", Shape.Bit)])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddInstance(new BlackboxInstance("MY_BB", "u_bb", [
                new InstancePortBinding("A", InstancePortDirection.Input, Port("a")),
                new InstancePortBinding("Y", InstancePortDirection.Output, Port("y"))
            ]));
            return m;
        }
    }

    private sealed class ResetLessInvalid : Component
    {
        public ResetLessInvalid() : base(new Signature([Signature.In("d", Shape.Unsigned(8)), Signature.Out("q", Shape.Unsigned(8))])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var r = RtlSignal.Unsigned(8, "rl", resetLess: true);
            m.Sync.Next(r, Port("d"));
            m.Comb.Drive(Port("q"), r);
            return m;
        }
    }

    private sealed class SyncMemReadInvalid : Component
    {
        public SyncMemReadInvalid() : base(new Signature([Signature.In("a", Shape.Unsigned(2)), Signature.Out("y", Shape.Unsigned(8))])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var mem = new RtlMemory(Shape.Unsigned(8), 4, "sync_mem", [1, 2, 3, 4]);
            m.AddMemory(mem);
            var rp = mem.AddReadPort("sync");
            m.Comb.Drive(rp.Addr, Port("a"));
            m.Comb.Drive(Port("y"), rp.Data);
            return m;
        }
    }
}
