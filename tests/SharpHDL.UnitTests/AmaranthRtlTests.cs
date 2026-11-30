using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class AmaranthRtlTests
{
    // --- Sample Amaranth-style Components ---

    private sealed class CounterComponent : Component
    {
        private readonly int width;
        public RtlSignal En => Port("en");
        public RtlSignal Count => Port("count");

        public CounterComponent(int width, string? prefix = null)
            : base(new Signature([
                Signature.In("en", Shape.Bit),
                Signature.Out("count", Shape.Unsigned(width))
            ]), prefix)
        {
            this.width = width;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var reg = RtlSignal.Unsigned(width, "reg_count");
            m.Comb.Drive(Count, reg);
            m.If(En, () => m.Sync.Next(reg, reg + 1));
            return m;
        }
    }

    private sealed class StreamStage : Component
    {
        public static Signature StreamSig(int dataWidth) => new([
            Signature.Out("payload", Shape.Unsigned(dataWidth)),
            Signature.Out("valid", Shape.Bit),
            Signature.In("ready", Shape.Bit)
        ]);

        public InterfaceObject Input => SubPort("in");
        public InterfaceObject Output => SubPort("out");

        public StreamStage(int dataWidth, string? prefix = null)
            : base(new Signature([
                Signature.In("in", StreamSig(dataWidth)),
                Signature.Out("out", StreamSig(dataWidth))
            ]), prefix)
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var full = RtlSignal.Bit("full");
            var buf = RtlSignal.Unsigned(Input.Signal("payload").Width, "buf");

            m.Comb.Drive(Input.Signal("ready"), ~full | Output.Signal("ready"));
            m.Comb.Drive(Output.Signal("valid"), full);
            m.Comb.Drive(Output.Signal("payload"), buf);

            m.If(Input.Signal("valid") & Input.Signal("ready"), () =>
            {
                m.Sync.Next(buf, Input.Signal("payload") + 1);
                m.Sync.Next(full, 1);
            }).Elif(Output.Signal("ready"), () =>
            {
                m.Sync.Next(full, 0);
            });

            return m;
        }
    }

    private sealed class TwoStageStreamPipeline : Component
    {
        public InterfaceObject Input => SubPort("in");
        public InterfaceObject Output => SubPort("out");

        public TwoStageStreamPipeline(int width)
            : base(new Signature([
                Signature.In("in", StreamStage.StreamSig(width)),
                Signature.Out("out", StreamStage.StreamSig(width))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var s0 = new StreamStage(Input.Signal("payload").Width, "s0");
            var s1 = new StreamStage(Input.Signal("payload").Width, "s1");
            m.Submodules["stage0"] = s0;
            m.Submodules["stage1"] = s1;

            Wiring.Connect(m, Input, s0.Input, passThrough: true);
            Wiring.Connect(m, s0.Output, s1.Input);
            Wiring.Connect(m, Output, s1.Output, passThrough: true);
            return m;
        }
    }

    private sealed class MultiClockBridge : Component
    {
        public RtlSignal FastEn => Port("fast_en");
        public RtlSignal FastPulse => Port("fast_pulse");
        public RtlSignal SlowSynced => Port("slow_synced");

        public MultiClockBridge()
            : base(new Signature([
                Signature.In("fast_en", Shape.Bit),
                Signature.Out("fast_pulse", Shape.Bit),
                Signature.Out("slow_synced", Shape.Bit)
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("fast"));
            m.AddDomain(new ClockDomain("slow", asyncReset: true));

            var counter = new CounterComponent(4, "fast_cnt");
            m.Submodules["fast_counter"] = new DomainRenamer("fast", counter);
            m.Comb.Drive(counter.En, FastEn);
            m.Comb.Drive(FastPulse, counter.Count[1]);

            m.Submodules["cdc"] = new FFSynchronizer(FastPulse, SlowSynced, oDomain: "slow", stages: 2);
            return m;
        }
    }

    // --- Tests ---

    [Fact]
    public void Shape_Range_StructLayout_And_RangeSlicing_MatchAmaranthSemantics()
    {
        Assert.Equal(Shape.Unsigned(4), Shape.Range(16));
        Assert.Equal(Shape.Unsigned(5), Shape.Range(17));
        Assert.Equal(Shape.SignedOf(4), Shape.Range(-8, 8));
        Assert.Equal(Shape.SignedOf(5), Shape.Range(-9, 8));
        Assert.Equal(Shape.SignedOf(9), Shape.Promote(Shape.SignedOf(8), Shape.Unsigned(8)));

        var layout = new StructLayout([
            ("opcode", Shape.Unsigned(4)),
            ("offset", Shape.SignedOf(4)),
            ("valid", Shape.Bit)
        ]);
        Assert.Equal(Shape.Unsigned(9), layout.Shape);

        var raw = RtlSignal.Unsigned(9, "pkt");
        var opOut = RtlSignal.Unsigned(4, "op_out");
        var offOut = RtlSignal.SignedOf(4, "off_out");
        var catOut = RtlSignal.Unsigned(8, "cat_out");
        var sliceOut = RtlSignal.Unsigned(4, "slice_out");

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            var view = layout.View(raw);
            m.Comb.Drive(opOut, view["opcode"]);
            m.Comb.Drive(offOut, view["offset"]);
            // LSB-first Cat: low nibble = 0x5, high nibble = 0xA -> 0xA5.
            m.Comb.Drive(catOut, Value.Cat(Const.Unsigned(0x5, 4), Const.Unsigned(0xA, 4)));
            // C# Range slicing [4..8] extracts bits 4..7 (high nibble of pkt).
            m.Comb.Drive(sliceOut, raw[4..8]);
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [raw, opOut, offOut, catOut, sliceOut]);
        var sim = new AsyncRtlSimulator(design);

        // opcode = 0b0011 (3), offset = -3 (0b1101 = 13), valid = 1 => (1<<8) | (13<<4) | 3 = 0x1D3.
        sim.Set(raw, 0x1D3);
        Assert.Equal(3, sim.Get(opOut));
        Assert.Equal(-3, sim.GetSigned(offOut));
        Assert.Equal(0xA5, sim.Get(catOut));
        Assert.Equal(0xD, sim.Get(sliceOut));
    }

    [Fact]
    public void Comb_LastAssignmentWins_LatchFreeDefault_And_SwitchWildcards()
    {
        var opcode = RtlSignal.Unsigned(4, "opcode");
        var flag = RtlSignal.Bit("flag");
        var y = RtlSignal.Unsigned(8, "y", init: 0xEE);

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.Switch(opcode, sw =>
            {
                sw.Case("10--", () =>
                {
                    m.Comb.Drive(y, 0x10);
                    m.If(flag, () => m.Comb.Drive(y, 0x11)); // Last assignment wins.
                });
                sw.Case(3, () => m.Comb.Drive(y, 0x33));
                // Unmatched values fall back to y's InitBits (0xEE) — never a latch!
            });
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [opcode, flag, y]);
        var sim = new AsyncRtlSimulator(design);

        sim.Set(opcode, 0b1000);
        sim.Set(flag, 0);
        Assert.Equal(0x10, sim.Get(y));

        sim.Set(opcode, 0b1011);
        sim.Set(flag, 1);
        Assert.Equal(0x11, sim.Get(y));

        sim.Set(opcode, 3);
        Assert.Equal(0x33, sim.Get(y));

        sim.Set(opcode, 0b0101);
        Assert.Equal(0xEE, sim.Get(y)); // Latch-free default to init!
    }

    [Fact]
    public void Fsm_StateTransitions_And_OngoingSignals_SimulateCorrectly()
    {
        var start = RtlSignal.Bit("start");
        var done = RtlSignal.Bit("done");
        var inBusy = RtlSignal.Bit("in_busy");
        var count = RtlSignal.Unsigned(4, "count");

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            var fsm = m.Fsm("ctrl", f =>
            {
                f.State("IDLE", () =>
                {
                    m.If(start, () =>
                    {
                        m.Sync.Next(count, 0);
                        f.Next = "BUSY";
                    });
                });
                f.State("BUSY", () =>
                {
                    m.Sync.Next(count, count + 1);
                    m.If(count.Eq(2), () => f.Next = "DONE");
                });
                f.State("DONE", () =>
                {
                    m.Comb.Drive(done, 1);
                    f.Next = "IDLE";
                });
            });
            m.Comb.Drive(inBusy, fsm.Ongoing("BUSY"));
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [start, done, inBusy, count]);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            Assert.Equal(0, ctx.Get(inBusy));
            Assert.Equal(0, ctx.Get(done));

            ctx.Set(start, true);
            await ctx.Tick();
            ctx.Set(start, false);

            // Now in BUSY, count = 0.
            Assert.Equal(1, ctx.Get(inBusy));
            Assert.Equal(0, ctx.Get(count));

            await ctx.Tick(); // count -> 1
            Assert.Equal(1, ctx.Get(inBusy));
            Assert.Equal(1, ctx.Get(count));

            await ctx.Tick(); // count -> 2
            Assert.Equal(1, ctx.Get(inBusy));
            Assert.Equal(2, ctx.Get(count));

            await ctx.Tick(); // transitions to DONE
            Assert.Equal(0, ctx.Get(inBusy));
            Assert.Equal(1, ctx.Get(done));

            await ctx.Tick(); // returns to IDLE
            Assert.Equal(0, ctx.Get(done));
        });

        sim.Run();
    }

    [Fact]
    public void Component_Signature_WiringConnect_TwoStagePipeline_WorksEndToEnd()
    {
        var pipe = new TwoStageStreamPipeline(8);
        var design = RtlDesign.Elaborate(pipe);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(pipe.Output.Signal("ready"), true);
            ctx.Set(pipe.Input.Signal("valid"), true);
            ctx.Set(pipe.Input.Signal("payload"), 10);
            await ctx.Tick(); // s0 captures 11

            ctx.Set(pipe.Input.Signal("payload"), 20);
            await ctx.Tick(); // s1 captures 12, s0 captures 21
            Assert.Equal(1, ctx.Get(pipe.Output.Signal("valid")));
            Assert.Equal(12, ctx.Get(pipe.Output.Signal("payload")));

            // Apply backpressure: output must hold 12 while ready=0.
            ctx.Set(pipe.Output.Signal("ready"), false);
            ctx.Set(pipe.Input.Signal("valid"), false);
            await ctx.Tick();
            Assert.Equal(1, ctx.Get(pipe.Output.Signal("valid")));
            Assert.Equal(12, ctx.Get(pipe.Output.Signal("payload")));

            // Release backpressure -> 22 drains out.
            ctx.Set(pipe.Output.Signal("ready"), true);
            await ctx.Tick();
            Assert.Equal(1, ctx.Get(pipe.Output.Signal("valid")));
            Assert.Equal(22, ctx.Get(pipe.Output.Signal("payload")));
        });

        sim.Run();
    }

    [Fact]
    public void MultiClock_FFSynchronizer_AsyncReset_And_VcdExport()
    {
        var bridge = new MultiClockBridge();
        var design = RtlDesign.Elaborate(bridge);

        Assert.Contains("fast", design.Domains.Keys);
        Assert.Contains("slow", design.Domains.Keys);
        Assert.True(design.Domains["slow"].AsyncReset);

        var sim = new AsyncRtlSimulator(design);
        sim.EnableVcd();
        sim.AddClock("fast", periodPs: 10_000); // 100 MHz
        sim.AddClock("slow", periodPs: 30_000); // 33.3 MHz

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(bridge.FastEn, true);
            // Fast counter ticks: 0 -> 1 -> 2 (bit 1 becomes 1 at 2nd fast edge).
            await ctx.Tick("fast", 2);
            ctx.Set(bridge.FastEn, false); // Hold FastPulse high so slow domain can sample it.
            Assert.Equal(1, ctx.Get(bridge.FastPulse));
            Assert.Equal(0, ctx.Get(bridge.SlowSynced));

            // Two slow-domain edges propagate FastPulse through 2-stage FFSynchronizer.
            await ctx.Tick("slow", 2);
            Assert.Equal(1, ctx.Get(bridge.SlowSynced));

            // Asynchronous reset on slow domain clears SlowSynced immediately without waiting for slow clk!
            ctx.SetReset("slow", true);
            Assert.Equal(0, ctx.Get(bridge.SlowSynced));
            ctx.SetReset("slow", false);
        });

        sim.Run();

        var vcd = sim.ExportVcd();
        Assert.Contains("$timescale 1ps $end", vcd);
        Assert.Contains("fast_clk", vcd);
        Assert.Contains("slow_clk", vcd);
        Assert.Contains("slow_synced", vcd);
    }

    [Fact]
    public void EnableInserter_And_ResetInserter_GateAndResetSubmodule()
    {
        var ce = RtlSignal.Bit("ce");
        var srst = RtlSignal.Bit("srst");
        var counter = new CounterComponent(8, "c");

        var top = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.Comb.Drive(counter.En, 1);
            m.Submodules["cnt"] = new ResetInserter(srst, new EnableInserter(ce, counter));
            return m;
        });

        var design = RtlDesign.Elaborate(top, [ce, srst, counter.Count]);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(ce, false);
            await ctx.Tick("sync", 3);
            Assert.Equal(0, ctx.Get(counter.Count)); // Frozen by EnableInserter.

            ctx.Set(ce, true);
            await ctx.Tick("sync", 3);
            Assert.Equal(3, ctx.Get(counter.Count));

            ctx.Set(srst, true);
            await ctx.Tick();
            Assert.Equal(0, ctx.Get(counter.Count)); // Cleared by ResetInserter.
        });

        sim.Run();
    }

    [Fact]
    public void MultiPort_RtlMemory_SupportsSyncAndCombReadsAndWrites()
    {
        var wAddr = RtlSignal.Unsigned(2, "w_addr");
        var wData = RtlSignal.Unsigned(8, "w_data");
        var wEn = RtlSignal.Bit("w_en");
        var rAddr = RtlSignal.Unsigned(2, "r_addr");
        var syncOut = RtlSignal.Unsigned(8, "sync_out");
        var combOut = RtlSignal.Unsigned(8, "comb_out");

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            var mem = new RtlMemory(Shape.Unsigned(8), depth: 4, name: "rf", init: [10, 20, 30, 40]);
            var wp = mem.AddWritePort("sync");
            var rpSync = mem.AddReadPort("sync", transparent: false);
            var rpComb = mem.AddReadPort("comb");
            m.AddMemory(mem);

            m.Comb.Drive(wp.Addr, wAddr);
            m.Comb.Drive(wp.Data, wData);
            m.Comb.Drive(wp.En, wEn);
            m.Comb.Drive(rpSync.Addr, rAddr);
            m.Comb.Drive(rpComb.Addr, rAddr);
            m.Comb.Drive(syncOut, rpSync.Data);
            m.Comb.Drive(combOut, rpComb.Data);
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [wAddr, wData, wEn, rAddr, syncOut, combOut]);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(rAddr, 2);
            Assert.Equal(30, ctx.Get(combOut)); // Combinational read observes initial value immediately.

            // Simultaneous read + write to address 2: non-transparent sync read sees old value (30).
            ctx.Set(wAddr, 2);
            ctx.Set(wData, 99);
            ctx.Set(wEn, true);
            await ctx.Tick();
            Assert.Equal(30, ctx.Get(syncOut));
            Assert.Equal(99, ctx.Get(combOut)); // Comb read sees newly written 99 immediately.

            ctx.Set(wEn, false);
            await ctx.Tick();
            Assert.Equal(99, ctx.Get(syncOut)); // Next sync read sees 99.
        });

        sim.Run();
    }

    [Fact]
    public void Rtlil_And_MultiDomainVerilog_EmitHierarchyBlackboxMemoryAndFormal()
    {
        var extIn = RtlSignal.Bit("ext_in");
        var pllLocked = RtlSignal.Bit("pll_locked");
        var outPulse = RtlSignal.Bit("out_pulse");

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("fast"));
            m.AddDomain(new ClockDomain("slow", asyncReset: true));

            m.AddInstance(new BlackboxInstance(
                "SB_PLL40_CORE",
                "u_pll",
                [
                    new InstancePortBinding("REFERENCECLK", InstancePortDirection.Input, ClockDomain.ClockSignal("fast")),
                    new InstancePortBinding("LOCK", InstancePortDirection.Output, pllLocked)
                ],
                new Dictionary<string, object>
                {
                    ["FEEDBACK_PATH"] = "SIMPLE",
                    ["DIVR"] = 0
                }));

            var sub = new CounterComponent(4, "sub_cnt");
            m.Submodules["counter"] = new DomainRenamer("fast", sub);
            m.Comb.Drive(sub.En, extIn & pllLocked);
            m.Submodules["sync_cdc"] = new FFSynchronizer(sub.Count[0], outPulse, oDomain: "slow");

            m.Domain("fast").Assert(sub.Count.Lt(16), "counter fits in 4 bits");
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [extIn, pllLocked, outPulse], name: "PllTop");

        var rtlil = RtlilEmitter.Emit(design);
        Assert.Contains("attribute \\top 1", rtlil);
        Assert.Contains("module \\PllTop", rtlil);
        Assert.Contains("module \\PllTop_counter", rtlil);
        Assert.Contains("module \\PllTop_sync_cdc", rtlil);
        Assert.Contains("cell \\SB_PLL40_CORE \\u_pll", rtlil);
        Assert.Contains("parameter \\FEEDBACK_PATH \"SIMPLE\"", rtlil);
        Assert.Contains("cell $sdff", rtlil);
        Assert.Contains("cell $adff", rtlil);
        Assert.Contains("cell $assert", rtlil);

        var verilog = MultiDomainVerilogEmitter.Emit(design);
        Assert.Contains("module PllTop (", verilog);
        Assert.Contains("module PllTop_counter (", verilog);
        Assert.Contains("module PllTop_sync_cdc (", verilog);
        Assert.Contains("SB_PLL40_CORE #(.FEEDBACK_PATH(\"SIMPLE\"), .DIVR(0)) u_pll (", verilog);
        Assert.Contains("always @(posedge slow_clk or posedge slow_rst)", verilog);
        Assert.Contains("`ifdef FORMAL", verilog);
        Assert.Contains("assert(", verilog);
    }

    [Fact]
    public void Simulation_ChecksHardwareAssertions_AtRuntime()
    {
        var x = RtlSignal.Unsigned(4, "x");
        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.Sync.Assert(x.Lt(10), "x must stay below 10");
            return m;
        });

        var design = RtlDesign.Elaborate(elab, [x]);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            ctx.Set(x, 5);
            await ctx.Tick();
            ctx.Set(x, 12);
            await ctx.Tick(); // Must fail assertion here!
        });

        var ex = Assert.Throws<RtlAssertionException>(() => sim.Run());
        Assert.Contains("x must stay below 10", ex.Message);
    }

    [Fact]
    public void Elaboration_RejectsMultiDomainConflict_CombinationalCycle_And_BadWiring()
    {
        // 1. Multi-domain conflict on same signal.
        var badSig = RtlSignal.Bit("bad");
        Assert.Throws<InvalidOperationException>(() =>
            RtlDesign.Elaborate(new LambdaElaboratable(() =>
            {
                var m = new RtlModule();
#pragma warning disable SHDL103 // Deliberate multi-domain conflict verifying runtime elaboration guard
                m.Comb.Drive(badSig, 1);
                m.Sync.Next(badSig, 0);
#pragma warning restore SHDL103
                return m;
            })));

        // 2. Combinational cycle detection.
        var a = RtlSignal.Bit("a");
        var b = RtlSignal.Bit("b");
        Assert.Throws<InvalidOperationException>(() =>
            RtlDesign.Elaborate(new LambdaElaboratable(() =>
            {
                var m = new RtlModule();
                m.Comb.Drive(a, ~b);
                m.Comb.Drive(b, a);
                return m;
            })));

        // 3. Wiring direction conflict (Out connected to Out without flip/passThrough).
        var sig = new Signature([Signature.Out("data", Shape.Unsigned(8))]);
        var left = sig.Create("l");
        var right = sig.Create("r");
        Assert.Throws<ArgumentException>(() => Wiring.Connect(new RtlModule(), left, right));
    }

    [Fact]
    public void SyncFifo_HandlesFillSimultaneousReadWriteAndDrain()
    {
        var fifo = new SyncFifo(width: 8, depth: 4);
        var design = RtlDesign.Elaborate(fifo);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            Assert.Equal(1, ctx.Get(fifo.WRdy));
            Assert.Equal(0, ctx.Get(fifo.RRdy));
            Assert.Equal(0, ctx.Get(fifo.Level));

            // Fill 4 items.
            for (int i = 0; i < 4; i++)
            {
                ctx.Set(fifo.WData, 100 + i);
                ctx.Set(fifo.WEn, true);
                ctx.Set(fifo.REn, false);
                await ctx.Tick();
            }
            ctx.Set(fifo.WEn, false);
            Assert.Equal(0, ctx.Get(fifo.WRdy));
            Assert.Equal(1, ctx.Get(fifo.RRdy));
            Assert.Equal(4, ctx.Get(fifo.Level));
            Assert.Equal(100, ctx.Get(fifo.RData)); // FWFT!

            // Drain 1, then simultaneously write + read.
            ctx.Set(fifo.REn, true);
            await ctx.Tick();
            Assert.Equal(3, ctx.Get(fifo.Level));
            Assert.Equal(101, ctx.Get(fifo.RData));

            ctx.Set(fifo.WData, 200);
            ctx.Set(fifo.WEn, true);
            ctx.Set(fifo.REn, true);
            await ctx.Tick();
            Assert.Equal(3, ctx.Get(fifo.Level));
            Assert.Equal(102, ctx.Get(fifo.RData));

            // Drain remaining 3 items: 102, 103, 200.
            ctx.Set(fifo.WEn, false);
            var drained = new List<BigInteger>();
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(1, ctx.Get(fifo.RRdy));
                drained.Add(ctx.Get(fifo.RData));
                await ctx.Tick();
            }
            Assert.Equal(new BigInteger[] { 102, 103, 200 }, drained);
            Assert.Equal(0, ctx.Get(fifo.RRdy));
            Assert.Equal(0, ctx.Get(fifo.Level));
        });

        sim.Run();
    }

    [Fact]
    public void AsyncFifo_TransfersLosslesslyAcrossAsymmetricClocks()
    {
        var fifo = new AsyncFifo(width: 8, depth: 8, wDomain: "wr", rDomain: "rd");
        var design = RtlDesign.Elaborate(fifo);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("wr", periodPs: 10_000);
        sim.AddClock("rd", periodPs: 26_000);

        const int count = 32;
        var expected = Enumerable.Range(0, count).Select(i => (BigInteger)((i * 19 + 7) & 0xFF)).ToArray();
        var observed = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            int sent = 0;
            while (sent < count)
            {
                ctx.Set(fifo.WData, expected[sent]);
                ctx.Set(fifo.WEn, true);
                bool accept = ctx.Get(fifo.WRdy) == 1;
                await ctx.Tick("wr");
                if (accept) sent++;
            }
            ctx.Set(fifo.WEn, false);
        });

        sim.AddTestbench(async ctx =>
        {
            while (observed.Count < count)
            {
                bool ready = ctx.Get(fifo.RRdy) == 1;
                var val = ctx.Get(fifo.RData);
                ctx.Set(fifo.REn, ready);
                await ctx.Tick("rd");
                if (ready) observed.Add(val);
            }
            ctx.Set(fifo.REn, false);
        });

        sim.Run();
        Assert.Equal(expected, observed);
    }

    [Fact]
    public void StreamSkidBuffer_And_StreamAsyncFifo_ComposeWithWiringConnect()
    {
        var top = new StreamCdcTop();
        var design = RtlDesign.Elaborate(top);
        var sim = new AsyncRtlSimulator(design);
        sim.AddClock("wr", periodPs: 10_000);
        sim.AddClock("rd", periodPs: 22_000);

        const int count = 24;
        var expected = Enumerable.Range(1, count).Select(i => (BigInteger)(i * 3)).ToArray();
        var observed = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            int sent = 0;
            while (sent < count)
            {
                ctx.Set(top.Input.Signal("payload"), expected[sent]);
                ctx.Set(top.Input.Signal("valid"), true);
                bool accept = ctx.Get(top.Input.Signal("ready")) == 1;
                await ctx.Tick("wr");
                if (accept) sent++;
            }
            ctx.Set(top.Input.Signal("valid"), false);
        });

        sim.AddTestbench(async ctx =>
        {
            int cycle = 0;
            while (observed.Count < count)
            {
                // Apply periodic backpressure every 3rd read cycle to exercise the skid buffer.
                bool ready = (cycle++ % 3) != 0;
                ctx.Set(top.Output.Signal("ready"), ready);
                bool fire = ready && ctx.Get(top.Output.Signal("valid")) == 1;
                var data = ctx.Get(top.Output.Signal("payload"));
                await ctx.Tick("rd");
                if (fire) observed.Add(data);
            }
            ctx.Set(top.Output.Signal("ready"), false);
        });

        sim.Run();
        Assert.Equal(expected, observed);
    }

    [Fact]
    public void GoBoardPlatform_RequestsPins_PreventsDuplicates_And_EmitsPcfAndRtlil()
    {
        var platform = new GoBoardPlatform();
        var pkg = platform.Build(new GoBoardBlinky(), "GoBoardBlinky");

        Assert.Equal("hx1k", pkg.Device);
        Assert.Equal("vq100", pkg.Package);
        Assert.Equal(25.0, pkg.ClockFrequencyMHz);
        Assert.Contains("set_io sync_clk 15", pkg.PcfConstraints);
        Assert.Contains("set_io led_0 56", pkg.PcfConstraints);
        Assert.Contains("set_io switch_0 53", pkg.PcfConstraints);

        var rtlil = RtlilEmitter.Emit(pkg.Design);
        var verilog = MultiDomainVerilogEmitter.Emit(pkg.Design);
        Assert.Contains("module \\GoBoardBlinky", rtlil);
        Assert.Contains("module GoBoardBlinky (", verilog);

        // Requesting the same pin twice inside one design must throw.
        var badPlatform = new GoBoardPlatform();
        Assert.Throws<InvalidOperationException>(() =>
            badPlatform.Build(new DuplicatePinDesign()));
    }

    private sealed class StreamCdcTop : Component
    {
        public InterfaceObject Input => SubPort("in");
        public InterfaceObject Output => SubPort("out");

        public StreamCdcTop()
            : base(new Signature([
                Signature.In("in", StreamSignature.Unsigned(8)),
                Signature.Out("out", StreamSignature.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var skidIn = new StreamSkidBuffer(Shape.Unsigned(8), domain: "wr", prefix: "skid_in");
            var cdc = new StreamAsyncFifo(8, 8, wDomain: "wr", rDomain: "rd", prefix: "cdc");
            var skidOut = new StreamSkidBuffer(Shape.Unsigned(8), domain: "rd", prefix: "skid_out");

            m.Submodules["skid_in"] = skidIn;
            m.Submodules["cdc"] = cdc;
            m.Submodules["skid_out"] = skidOut;

            Wiring.Connect(m, Input, skidIn.Input, passThrough: true);
            Wiring.Connect(m, skidIn.Output, cdc.Input);
            Wiring.Connect(m, cdc.Output, skidOut.Input);
            Wiring.Connect(m, Output, skidOut.Output, passThrough: true);
            return m;
        }
    }

    private sealed class GoBoardBlinky : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform)
        {
            var board = (BoardPlatform)platform!;
            var sw0 = board.Request("switch", 0);
            var led0 = board.Request("led", 0);

            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(4, "cnt");
            m.If(sw0, () => m.Sync.Next(cnt, cnt + 1));
            m.Comb.Drive(led0, cnt[3]);
            return m;
        }
    }

    private sealed class DuplicatePinDesign : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform)
        {
            var board = (BoardPlatform)platform!;
            _ = board.Request("led", 0);
            _ = board.Request("led", 0);
            return new RtlModule();
        }
    }

    private sealed class LambdaElaboratable(Func<RtlModule> build) : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform) => build();
    }
}
