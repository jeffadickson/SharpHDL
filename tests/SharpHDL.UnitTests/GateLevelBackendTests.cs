using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;
using SharpHDL.HLS;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class GateLevelBackendTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GateLevelSimulator_matches_AsyncRtlSimulator_across_all_combinational_operators(bool compiled)
    {
        var comp = new CombAllOpsComponent();
        var design = RtlDesign.Elaborate(comp, name: "CombAllOps");
        var lower = GateNetlist.Lower(design);
        Assert.True(lower.Success, string.Join("; ", lower.Diagnostics));
        var netlist = lower.Netlist!;
        Assert.True(netlist.Metrics.AndGateCount > 0);
        Assert.True(netlist.Metrics.MaxLogicDepth > 0);

        var gateSim = new GateLevelSimulator(netlist);
        var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);

        var rng = new Random(0x30B0_2026);
        var vectors = new List<(int A, int B, sbyte SA, sbyte SB, int Sh, bool Sel)>
        {
            (0, 0, 0, 0, 0, false),
            (255, 255, -128, -1, 7, true),
            (1, 255, -128, 127, 1, false),
            (0xA5, 0x5A, -91, 90, 8, true)
        };
        for (int i = 0; i < 60; i++)
        {
            vectors.Add((
                rng.Next(0, 256),
                rng.Next(0, 256),
                (sbyte)rng.Next(-128, 128),
                (sbyte)rng.Next(-128, 128),
                rng.Next(0, 10),
                rng.Next(2) == 0));
        }

        string[] outNames =
        [
            "add_u", "sub_u", "mul_u", "and_u", "or_u", "xor_u", "not_u", "neg_s",
            "shl_u", "shr_u", "ashr_s", "cmp_bits", "mux_u", "slice_u", "concat_u",
            "rep_u", "sext_s", "zext_u", "red_bits"
        ];

        var rtlResults = new List<Dictionary<string, BigInteger>>(vectors.Count);
        foreach (var v in vectors)
        {
            rtlSim.Set(comp.A, v.A);
            rtlSim.Set(comp.B, v.B);
            rtlSim.Set(comp.SA, v.SA);
            rtlSim.Set(comp.SB, v.SB);
            rtlSim.Set(comp.Sh, v.Sh);
            rtlSim.Set(comp.Sel, v.Sel);

            var snap = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var on in outNames)
                snap[on] = rtlSim.Get(comp.Out(on));
            rtlResults.Add(snap);
        }

        for (int i = 0; i < vectors.Count; i++)
        {
            var v = vectors[i];
            gateSim.SetInput("a", v.A);
            gateSim.SetInput("b", v.B);
            gateSim.SetInput("sa", v.SA);
            gateSim.SetInput("sb", v.SB);
            gateSim.SetInput("sh", v.Sh);
            gateSim.SetInput("sel", v.Sel);

            foreach (var on in outNames)
            {
                BigInteger expected = rtlResults[i][on];
                BigInteger actual = gateSim.GetOutput(on);
                Assert.True(actual == expected,
                    $"Vector #{i} output '{on}' mismatch (compiled={compiled}): expected {expected}, got {actual}.");
            }
        }
    }

    [Fact]
    public void GateLevelSimulator_matches_AsyncRtlSimulator_on_wide_72_bit_arithmetic_and_comparisons()
    {
        var comp = new Wide72OpsComponent();
        var design = RtlDesign.Elaborate(comp, name: "Wide72Ops");
        var lower = GateNetlist.Lower(design);
        Assert.True(lower.Success, string.Join("; ", lower.Diagnostics));
        var netlist = lower.Netlist!;

        var gateSim = new GateLevelSimulator(netlist);
        var rtlSim = new AsyncRtlSimulator(design, compiled: false);
        var rng = new Random(0x7272_1111);
        BigInteger mask72 = (BigInteger.One << 72) - 1;

        BigInteger Rand72()
        {
            Span<byte> buf = stackalloc byte[10];
            rng.NextBytes(buf);
            buf[9] = 0;
            return new BigInteger(buf) & mask72;
        }

        var pairs = new (BigInteger X, BigInteger Y)[24];
        for (int i = 0; i < pairs.Length; i++)
            pairs[i] = (Rand72(), Rand72());

        var rtlSum = new BigInteger[pairs.Length];
        var rtlSub = new BigInteger[pairs.Length];
        var rtlCmp = new BigInteger[pairs.Length];
        var rtlShr = new BigInteger[pairs.Length];

        for (int i = 0; i < pairs.Length; i++)
        {
            rtlSim.Set(comp.X, pairs[i].X);
            rtlSim.Set(comp.Y, pairs[i].Y);
            rtlSum[i] = rtlSim.Get(comp.Sum72);
            rtlSub[i] = rtlSim.Get(comp.Sub72);
            rtlCmp[i] = rtlSim.Get(comp.CmpFlags);
            rtlShr[i] = rtlSim.Get(comp.Shr20);
        }

        for (int i = 0; i < pairs.Length; i++)
        {
            gateSim.SetInput("x", pairs[i].X);
            gateSim.SetInput("y", pairs[i].Y);
            Assert.Equal(rtlSum[i], gateSim.GetOutput("sum72"));
            Assert.Equal(rtlSub[i], gateSim.GetOutput("sub72"));
            Assert.Equal(rtlCmp[i], gateSim.GetOutput("cmp_flags"));
            Assert.Equal(rtlShr[i], gateSim.GetOutput("shr20"));
        }
    }

    [Fact]
    public void GateNetlist_LowerCoreGraph_with_Lookup_ROM_matches_HardwareGraphEvaluator()
    {
        var table = new BigInteger[] { 0x11, 0x29, 0x3F, 0x42, 0x55, 0x6A, 0x7C, 0x8E };
        var graph = new HardwareGraph(
        [
            new HardwareNode(1, HardwareOperation.Input, new HardwareType(3, Signed: false), [], Name: "idx"),
            new HardwareNode(2, HardwareOperation.Input, new HardwareType(8, Signed: false), [], Name: "bias"),
            new HardwareNode(3, HardwareOperation.Lookup, new HardwareType(8, Signed: false), [1], Table: table),
            new HardwareNode(4, HardwareOperation.Add, new HardwareType(8, Signed: false), [3, 2]),
            new HardwareNode(5, HardwareOperation.Constant, new HardwareType(4, Signed: false), [], ConstantValue: 3),
            new HardwareNode(6, HardwareOperation.Concat, new HardwareType(12, Signed: false), [4, 5]),
            new HardwareNode(7, HardwareOperation.SignExtend, new HardwareType(12, Signed: true), [4])
        ]);

        var lower = GateNetlist.LowerCoreGraph(
            graph,
            inputs: new Dictionary<string, int> { ["idx"] = 1, ["bias"] = 2 },
            outputs: new Dictionary<string, int> { ["sum"] = 4, ["cat"] = 6, ["sext"] = 7 },
            name: "CoreRomAdd");

        Assert.True(lower.Success, string.Join("; ", lower.Diagnostics));
        var gateSim = new GateLevelSimulator(lower.Netlist!);

        var mask8 = (BigInteger)0xFF;
        var mask12 = (BigInteger)0xFFF;
        for (int idx = 0; idx < 8; idx++)
        {
            for (int bias = 0; bias < 256; bias += 17)
            {
                var refMap = HardwareGraphEvaluator.Evaluate(graph, new Dictionary<int, BigInteger>
                {
                    [1] = idx,
                    [2] = bias
                });

                gateSim.SetInput("idx", idx);
                gateSim.SetInput("bias", bias);

                Assert.Equal(refMap[4] & mask8, gateSim.GetOutput("sum"));
                Assert.Equal(refMap[6] & mask12, gateSim.GetOutput("cat"));
                Assert.Equal(refMap[7] & mask12, gateSim.GetOutput("sext"));
            }
        }
    }

    [Fact]
    public void EvaluateVectors64_evaluates_64_parallel_lanes_matching_AsyncRtlSimulator()
    {
        var comp = new CombAllOpsComponent();
        var design = RtlDesign.Elaborate(comp, name: "Batch64Ops");
        var netlist = GateNetlist.Lower(design).Netlist!;

        var rng = new Random(0x6464_6464);
        var vectors = new List<IReadOnlyDictionary<string, BigInteger>>(64);
        for (int lane = 0; lane < 64; lane++)
        {
            vectors.Add(new Dictionary<string, BigInteger>(StringComparer.Ordinal)
            {
                ["a"] = rng.Next(0, 256),
                ["b"] = rng.Next(0, 256),
                ["sa"] = (BigInteger)(byte)(sbyte)rng.Next(-128, 128),
                ["sb"] = (BigInteger)(byte)(sbyte)rng.Next(-128, 128),
                ["sh"] = rng.Next(0, 9),
                ["sel"] = rng.Next(2)
            });
        }

        var rtlMul = new BigInteger[64];
        var rtlAdd = new BigInteger[64];
        var rtlSim = new AsyncRtlSimulator(design, compiled: true);
        for (int lane = 0; lane < 64; lane++)
        {
            var v = vectors[lane];
            rtlSim.Set(comp.A, v["a"]);
            rtlSim.Set(comp.B, v["b"]);
            rtlSim.Set(comp.SA, (sbyte)(byte)v["sa"]);
            rtlSim.Set(comp.SB, (sbyte)(byte)v["sb"]);
            rtlSim.Set(comp.Sh, v["sh"]);
            rtlSim.Set(comp.Sel, v["sel"]);
            rtlMul[lane] = rtlSim.Get(comp.Out("mul_u"));
            rtlAdd[lane] = rtlSim.Get(comp.Out("add_u"));
        }

        var batchOut = GateLevelSimulator.EvaluateVectors64(netlist, vectors);
        Assert.Equal(64, batchOut.Count);
        for (int lane = 0; lane < 64; lane++)
        {
            Assert.Equal(rtlMul[lane], batchOut[lane]["mul_u"]);
            Assert.Equal(rtlAdd[lane], batchOut[lane]["add_u"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GateLevelSimulator_matches_AsyncRtlSimulator_on_sync_async_reset_and_resetless_counters(bool compiled)
    {
        // Synchronous reset counter.
        {
            var syncComp = new SyncAndAsyncCounterComponent(asyncReset: false, initCounter: 0x05);
            var syncDesign = RtlDesign.Elaborate(syncComp, name: "SyncCnt");
            var syncNet = GateNetlist.Lower(syncDesign).Netlist!;
            Assert.Equal(0, syncNet.Metrics.AsyncResetDffCount);
            Assert.Equal(8, syncNet.Metrics.SyncResetDffCount);
            Assert.Equal(8, syncNet.Metrics.ResetLessDffCount);

            RunCounterParity(syncComp, syncDesign, syncNet, compiled);
        }

        // Asynchronous reset counter with a ResetLess companion register.
        {
            var asyncComp = new SyncAndAsyncCounterComponent(asyncReset: true, initCounter: 0x0A);
            var asyncDesign = RtlDesign.Elaborate(asyncComp, name: "AsyncCnt");
            var asyncNet = GateNetlist.Lower(asyncDesign).Netlist!;
            Assert.Equal(8, asyncNet.Metrics.AsyncResetDffCount);
            Assert.Equal(0, asyncNet.Metrics.SyncResetDffCount);
            Assert.Equal(8, asyncNet.Metrics.ResetLessDffCount);

            RunCounterParity(asyncComp, asyncDesign, asyncNet, compiled);
        }
    }

    private static void RunCounterParity(SyncAndAsyncCounterComponent comp, RtlDesign design, GateNetlist netlist, bool compiled)
    {
        var gateSim = new GateLevelSimulator(netlist);
        Assert.Equal(0, gateSim.TotalGateToggles);

        var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);
        rtlSim.AddClock("sync", periodPs: 10_000);

        var rng = new Random(0x5252_0001);
        var stim = new (bool Rst, bool En, int Din)[48];
        for (int t = 0; t < stim.Length; t++)
            stim[t] = (t is 0 or 17 or 18 or 33, rng.Next(4) != 0, rng.Next(0, 256));

        var rtlCount = new BigInteger[stim.Length];
        var rtlLatch = new BigInteger[stim.Length];

        rtlSim.AddTestbench(async ctx =>
        {
            var rstSig = design.Domains["sync"].Rst!;
            for (int t = 0; t < stim.Length; t++)
            {
                ctx.Set(rstSig, stim[t].Rst);
                ctx.Set(comp.En, stim[t].En);
                ctx.Set(comp.Din, stim[t].Din);
                rtlCount[t] = ctx.Get(comp.Count);
                rtlLatch[t] = ctx.Get(comp.HoldResetLess);
                await ctx.Tick("sync");
            }
        });
        rtlSim.Run();

        for (int t = 0; t < stim.Length; t++)
        {
            gateSim.SetReset("sync", stim[t].Rst);
            gateSim.SetInput("en", stim[t].En);
            gateSim.SetInput("din", stim[t].Din);
            Assert.Equal(rtlCount[t], gateSim.GetOutput("count"));
            Assert.Equal(rtlLatch[t], gateSim.GetOutput("hold_rl"));
            gateSim.StepDomain("sync");
        }

        Assert.True(gateSim.TotalGateToggles > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GateLevelSimulator_matches_AsyncRtlSimulator_on_Arbiter_SkidBuffer_and_SyncFifo_with_memory(bool compiled)
    {
        // 1. RoundRobinArbiter(4)
        {
            var arb = new RoundRobinArbiter(4);
            var design = RtlDesign.Elaborate(arb, name: "Arb4Gate");
            var netlist = GateNetlist.Lower(design).Netlist!;
            var gateSim = new GateLevelSimulator(netlist);
            var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);
            rtlSim.AddClock("sync", periodPs: 10_000);

            var rng = new Random(0x24B4_0001);
            var stim = Enumerable.Range(0, 64).Select(t => (Rst: t < 2, Req: rng.Next(0, 16))).ToArray();
            var expGnt = new BigInteger[stim.Length];

            rtlSim.AddTestbench(async ctx =>
            {
                var rst = design.Domains["sync"].Rst!;
                for (int t = 0; t < stim.Length; t++)
                {
                    ctx.Set(rst, stim[t].Rst);
                    ctx.Set(arb.Req, stim[t].Req);
                    expGnt[t] = ctx.Get(arb.Grant);
                    await ctx.Tick("sync");
                }
            });
            rtlSim.Run();

            for (int t = 0; t < stim.Length; t++)
            {
                gateSim.SetReset("sync", stim[t].Rst);
                gateSim.SetInput("req", stim[t].Req);
                Assert.Equal(expGnt[t], gateSim.GetOutput("grant"));
                gateSim.StepDomain("sync");
            }
            Assert.True(gateSim.TotalGateToggles > 0);
        }

        // 2. StreamSkidBuffer(8) via SkidFlatHarness
        {
            var skid = new SkidFlatHarness();
            var design = RtlDesign.Elaborate(skid, name: "SkidGate");
            var netlist = GateNetlist.Lower(design).Netlist!;
            var gateSim = new GateLevelSimulator(netlist);
            var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);
            rtlSim.AddClock("sync", periodPs: 10_000);

            var rng = new Random(0x51D8_0001);
            var stim = Enumerable.Range(0, 64).Select(t => (
                Rst: t < 2,
                InV: rng.Next(2) == 1,
                InP: rng.Next(0, 256),
                OutR: rng.Next(3) != 0)).ToArray();

            var expSnap = new (BigInteger InR, BigInteger OutV, BigInteger OutP)[stim.Length];
            rtlSim.AddTestbench(async ctx =>
            {
                var rst = design.Domains["sync"].Rst!;
                for (int t = 0; t < stim.Length; t++)
                {
                    ctx.Set(rst, stim[t].Rst);
                    ctx.Set(skid.InValid, stim[t].InV);
                    ctx.Set(skid.InPayload, stim[t].InP);
                    ctx.Set(skid.OutReady, stim[t].OutR);
                    expSnap[t] = (ctx.Get(skid.InReady), ctx.Get(skid.OutValid), ctx.Get(skid.OutPayload));
                    await ctx.Tick("sync");
                }
            });
            rtlSim.Run();

            for (int t = 0; t < stim.Length; t++)
            {
                gateSim.SetReset("sync", stim[t].Rst);
                gateSim.SetInput("in_valid", stim[t].InV);
                gateSim.SetInput("in_payload", stim[t].InP);
                gateSim.SetInput("out_ready", stim[t].OutR);
                Assert.Equal(expSnap[t].InR, gateSim.GetOutput("in_ready"));
                Assert.Equal(expSnap[t].OutV, gateSim.GetOutput("out_valid"));
                Assert.Equal(expSnap[t].OutP, gateSim.GetOutput("out_payload"));
                gateSim.StepDomain("sync");
            }
            Assert.True(gateSim.TotalGateToggles > 0);
        }

        // 3. SyncFifo(8, 4) — lowers embedded 8x4 = 32-bit RtlMemory into DFFs + balanced muxes.
        {
            var fifo = new SyncFifo(8, 4);
            var design = RtlDesign.Elaborate(fifo, name: "SyncFifo8x4Gate");
            var netlist = GateNetlist.Lower(design).Netlist!;
            Assert.Equal(32, netlist.Metrics.MemoryBitsLowered);

            var gateSim = new GateLevelSimulator(netlist);
            var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);
            rtlSim.AddClock("sync", periodPs: 10_000);

            var rng = new Random(0x11F0_0804);
            var stim = Enumerable.Range(0, 64).Select(t => (
                Rst: t < 2,
                WEn: rng.Next(2) == 1,
                WData: rng.Next(0, 256),
                REn: rng.Next(2) == 1)).ToArray();

            var expSnap = new (BigInteger WRdy, BigInteger RRdy, BigInteger RData, BigInteger Level)[stim.Length];
            rtlSim.AddTestbench(async ctx =>
            {
                var rst = design.Domains["sync"].Rst!;
                for (int t = 0; t < stim.Length; t++)
                {
                    ctx.Set(rst, stim[t].Rst);
                    ctx.Set(fifo.WEn, stim[t].WEn);
                    ctx.Set(fifo.WData, stim[t].WData);
                    ctx.Set(fifo.REn, stim[t].REn);
                    expSnap[t] = (ctx.Get(fifo.WRdy), ctx.Get(fifo.RRdy), ctx.Get(fifo.RData), ctx.Get(fifo.Level));
                    await ctx.Tick("sync");
                }
            });
            rtlSim.Run();

            for (int t = 0; t < stim.Length; t++)
            {
                gateSim.SetReset("sync", stim[t].Rst);
                gateSim.SetInput("w_en", stim[t].WEn);
                gateSim.SetInput("w_data", stim[t].WData);
                gateSim.SetInput("r_en", stim[t].REn);
                Assert.Equal(expSnap[t].WRdy, gateSim.GetOutput("w_rdy"));
                Assert.Equal(expSnap[t].RRdy, gateSim.GetOutput("r_rdy"));
                Assert.Equal(expSnap[t].RData, gateSim.GetOutput("r_data"));
                Assert.Equal(expSnap[t].Level, gateSim.GetOutput("level"));
                gateSim.StepDomain("sync");
            }
            Assert.True(gateSim.TotalGateToggles > 0);
        }
    }

    [Fact]
    public void GateEquivalenceChecker_CheckCombinational_proves_identities_strength_reduction_bugs_and_railway_errors()
    {
        // 1. De Morgan identity -> StructuralHash instant proof.
        var dmRef = RtlDesign.Elaborate(new CombFuncComponent(
            [( "a", 8 ), ( "b", 8 )], "y", 8,
            p => (~(p["a"] & p["b"])).Resize(Shape.Unsigned(8))), name: "DeMorganRef");
        var dmCand = RtlDesign.Elaborate(new CombFuncComponent(
            [( "a", 8 ), ( "b", 8 )], "y", 8,
            p => ((~p["a"]) | (~p["b"])).Resize(Shape.Unsigned(8))), name: "DeMorganCand");

        var dmRes = GateEquivalenceChecker.CheckCombinational(dmRef, dmCand);
        Assert.Equal(GateEquivalenceStatus.Equivalent, dmRes.Status);
        Assert.Equal("StructuralHash", dmRes.ProvenMethod);

        // 2. Unbalanced vs balanced adder trees -> proved via InternalCdclSat (per-bit COI + learnt-clause minimization).
        var unbal4x16 = RtlDesign.Elaborate(new AdderTreeComponent(4, 16, balanced: false), name: "Adder4x16Unbal");
        var bal4x16 = RtlDesign.Elaborate(new AdderTreeComponent(4, 16, balanced: true), name: "Adder4x16Bal");
        var tree4x16Res = GateEquivalenceChecker.CheckCombinational(unbal4x16, bal4x16);
        Assert.Equal(GateEquivalenceStatus.Equivalent, tree4x16Res.Status);
        Assert.Equal("InternalCdclSat", tree4x16Res.ProvenMethod);
        Assert.True(tree4x16Res.CnfClauses > 0);

        var unbal8x4 = RtlDesign.Elaborate(new AdderTreeComponent(8, 4, balanced: false), name: "Adder8x4Unbal");
        var bal8x4 = RtlDesign.Elaborate(new AdderTreeComponent(8, 4, balanced: true), name: "Adder8x4Bal");
        var tree8x4Res = GateEquivalenceChecker.CheckCombinational(unbal8x4, bal8x4);
        Assert.Equal(GateEquivalenceStatus.Equivalent, tree8x4Res.Status);
        Assert.Equal("InternalCdclSat", tree8x4Res.ProvenMethod);
        Assert.True(tree8x4Res.CnfClauses > 0);

        var unbal8x8 = RtlDesign.Elaborate(new AdderTreeComponent(8, 8, balanced: false), name: "Adder8x8Unbal");
        var bal8x8 = RtlDesign.Elaborate(new AdderTreeComponent(8, 8, balanced: true), name: "Adder8x8Bal");

        // 3. Strength reduction: a * 6 == (a << 2) + (a << 1) (8-bit operands).
        var mulRef = RtlDesign.Elaborate(new CombFuncComponent(
            [( "a", 8 )], "y", 8,
            p => (p["a"] * Const.Unsigned(6, 3)).Resize(Shape.Unsigned(8))), name: "Mul6Ref");
        var shiftCand = RtlDesign.Elaborate(new CombFuncComponent(
            [( "a", 8 )], "y", 8,
            p => ((p["a"] << 2).Resize(Shape.Unsigned(8)) + (p["a"] << 1).Resize(Shape.Unsigned(8))).Resize(Shape.Unsigned(8))), name: "Mul6ShiftCand");

        var strengthRes = GateEquivalenceChecker.CheckCombinational(mulRef, shiftCand);
        Assert.Equal(GateEquivalenceStatus.Equivalent, strengthRes.Status);

        // 4. Rare single-point injected defect (only fails at a=0x5A, b=0xA5): SAT finds counterexample & replays on AsyncRtlSimulator.
        var addRefComp = new CombFuncComponent(
            [( "a", 8 ), ( "b", 8 )], "y", 8,
            p => (p["a"] + p["b"]).Resize(Shape.Unsigned(8)));
        var addBugComp = new CombFuncComponent(
            [( "a", 8 ), ( "b", 8 )], "y", 8,
            p =>
            {
                Value trigger = p["a"].Eq(0x5A) & p["b"].Eq(0xA5);
                return ((p["a"] + p["b"]).Resize(Shape.Unsigned(8)) + Value.Mux(trigger, Const.Unsigned(1, 8), Const.Unsigned(0, 8))).Resize(Shape.Unsigned(8));
            });
        var addRefDesign = RtlDesign.Elaborate(addRefComp, name: "AddRef");
        var addBugDesign = RtlDesign.Elaborate(addBugComp, name: "AddBug");

        var bugRes = GateEquivalenceChecker.CheckCombinational(
            addRefDesign,
            addBugDesign,
            new GateEquivalenceOptions(RandomSimBatches: 1));
        Assert.Equal(GateEquivalenceStatus.Counterexample, bugRes.Status);
        Assert.Single(bugRes.CounterexampleTrace);
        var cex = bugRes.CounterexampleTrace[0];
        Assert.NotEqual(cex.ReferenceOutputs["y"], cex.CandidateOutputs["y"]);

        BigInteger rtlRefVal = EvalCombSingle(addRefComp, addRefDesign, cex.Inputs);
        BigInteger rtlBugVal = EvalCombSingle(addBugComp, addBugDesign, cex.Inputs);
        Assert.Equal(cex.ReferenceOutputs["y"], rtlRefVal);
        Assert.Equal(cex.CandidateOutputs["y"], rtlBugVal);
        Assert.NotEqual(rtlRefVal, rtlBugVal);

        // 5. BudgetExceeded on tiny conflict budget with RandomSimBatches = 0 on 8x8 adder tree.
        var budgetRes = GateEquivalenceChecker.CheckCombinational(
            unbal8x8,
            bal8x8,
            new GateEquivalenceOptions(RandomSimBatches: 0, ConflictBudget: 1));
        Assert.Equal(GateEquivalenceStatus.BudgetExceeded, budgetRes.Status);

        // 6. Cancellation token pre-cancelled -> Cancelled.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelRes = GateEquivalenceChecker.CheckCombinational(unbal8x8, bal8x8, cancellationToken: cts.Token);
        Assert.Equal(GateEquivalenceStatus.Cancelled, cancelRes.Status);

        // 7. Unsupported inputs: oversized memory and blackbox instance.
        var bigFifo = RtlDesign.Elaborate(new SyncFifo(8, 8), name: "Fifo64Bits");
        var memUnsup = GateEquivalenceChecker.CheckCombinational(
            bigFifo, bigFifo,
            new GateEquivalenceOptions(MaxMemoryBits: 16));
        Assert.Equal(GateEquivalenceStatus.Unsupported, memUnsup.Status);

        var bbDesign = RtlDesign.Elaborate(new BlackboxDummyComponent(), name: "BlackboxDummy");
        var bbUnsup = GateEquivalenceChecker.CheckCombinational(bbDesign, bbDesign);
        Assert.Equal(GateEquivalenceStatus.Unsupported, bbUnsup.Status);
    }

    [Fact]
    public void GateEquivalenceChecker_CheckSequentialBounded_proves_CilToRtlBridge_pipeline_and_catches_defect()
    {
        Expression<Func<uint, uint, uint, uint>> kernel = (a, b, c) => (a + b) * c;
        var widths = new Dictionary<string, int> { ["a"] = 4, ["b"] = 4, ["c"] = 4 };
        var pair = CilToRtlBridge.CompileExpression(kernel, widths, resultWidth: 8);

        var goldDesign = RtlDesign.Elaborate(pair.GoldReference, name: "CilGateGold");
        var pipeDesign = RtlDesign.Elaborate(pair.PipelinedImplementation, name: "CilGatePipe");

        int totalCycles = pair.LatencyCycles + 3;
        var eqRes = GateEquivalenceChecker.CheckSequentialBounded(
            goldDesign,
            pipeDesign,
            cycles: totalCycles,
            referenceOutputLag: pair.LatencyCycles);
        Assert.Equal(GateEquivalenceStatus.Equivalent, eqRes.Status);

        // Unconditional bit-0 flip exercises ConstantMiter sequential counterexample path.
        var constBugPipe = new FlipOutputBitComponent(pair.PipelinedImplementation, "y");
        var constBugDesign = RtlDesign.Elaborate(constBugPipe, name: "CilGatePipeConstBug");
        var constCexRes = GateEquivalenceChecker.CheckSequentialBounded(
            goldDesign,
            constBugDesign,
            cycles: totalCycles,
            referenceOutputLag: pair.LatencyCycles);

        Assert.Equal(GateEquivalenceStatus.Counterexample, constCexRes.Status);
        Assert.True(constCexRes.CounterexampleTrace.Count > pair.LatencyCycles);
        var constLast = constCexRes.CounterexampleTrace[^1];
        var constAlignedGold = constCexRes.CounterexampleTrace[constLast.Cycle - pair.LatencyCycles];
        Assert.NotEqual(constAlignedGold.ReferenceOutputs["y"], constLast.CandidateOutputs["y"]);

        // Conditional defect (flips bit 0 only when y == 16) forces InternalCdclSat sequential solving.
        var condBugPipe = new FlipOutputBitComponent(pair.PipelinedImplementation, "y", triggerValue: 16);
        var condBugDesign = RtlDesign.Elaborate(condBugPipe, name: "CilGatePipeCondBug");
        var condCexRes = GateEquivalenceChecker.CheckSequentialBounded(
            goldDesign,
            condBugDesign,
            cycles: totalCycles,
            referenceOutputLag: pair.LatencyCycles);

        Assert.Equal(GateEquivalenceStatus.Counterexample, condCexRes.Status);
        Assert.Equal("InternalCdclSat", condCexRes.ProvenMethod);
        Assert.True(condCexRes.CounterexampleTrace.Count > pair.LatencyCycles);
        var condLast = condCexRes.CounterexampleTrace[^1];
        var condAlignedGold = condCexRes.CounterexampleTrace[condLast.Cycle - pair.LatencyCycles];
        Assert.NotEqual(condAlignedGold.ReferenceOutputs["y"], condLast.CandidateOutputs["y"]);
    }

    [Fact]
    [Trait("Tier", "ExternalHdl")]
    public void GateNetlistEmitter_passes_iverilog_yosys_check_and_proves_live_equiv_against_MultiDomainVerilogEmitter()
    {
        // 1. Combinational multi-op ALU: live equivalence between MultiDomainVerilogEmitter and GateNetlistEmitter.
        {
            var alu = new CombAllOpsComponent();
            var aluDesign = RtlDesign.Elaborate(alu, name: "CombAllOpsGold");
            var aluGateNet = GateNetlist.Lower(aluDesign).Netlist!;

            string goldVerilog = MultiDomainVerilogEmitter.Emit(aluDesign);
            string gateVerilog = GateNetlistEmitter.EmitVerilog(aluGateNet, moduleName: "gate");

            RunIverilogAndYosysCheck(gateVerilog, "gate");
            RunYosysEquivalenceProof(goldVerilog, "CombAllOpsGold", gateVerilog, "gate", YosysProofMode.Comb);
        }

        // 2. Async-reset counter + ResetLess companion register: live iverilog + yosys + sequential equiv proof.
        {
            var asyncCnt = new SyncAndAsyncCounterComponent(asyncReset: true, initCounter: 0x15);
            var asyncDesign = RtlDesign.Elaborate(asyncCnt, name: "AsyncCntGold");
            var asyncGateNet = GateNetlist.Lower(asyncDesign).Netlist!;

            string goldVerilog = MultiDomainVerilogEmitter.Emit(asyncDesign);
            string gateVerilog = GateNetlistEmitter.EmitVerilog(asyncGateNet, moduleName: "gate");

            RunIverilogAndYosysCheck(gateVerilog, "gate");
            RunYosysEquivalenceProof(goldVerilog, "AsyncCntGold", gateVerilog, "gate", YosysProofMode.SeqEquiv);
        }

        // 3. StreamSkidBuffer(8): live iverilog + yosys + unbounded temporal k-induction equivalence proof.
        {
            var skid = new SkidFlatHarness();
            var skidDesign = RtlDesign.Elaborate(skid, name: "SkidFlatGold");
            var skidGateNet = GateNetlist.Lower(skidDesign).Netlist!;

            string goldVerilog = MultiDomainVerilogEmitter.Emit(skidDesign);
            string gateVerilog = GateNetlistEmitter.EmitVerilog(skidGateNet, moduleName: "gate");

            RunIverilogAndYosysCheck(gateVerilog, "gate");
            RunYosysEquivalenceProof(goldVerilog, "SkidFlatGold", gateVerilog, "gate", YosysProofMode.SeqTempInduct);
        }
    }

    [Fact]
    public void GateMetrics_ToJson_and_Hierarchy_and_GateCone_DOT_SVG_exporters_emit_valid_outputs()
    {
        // 1. Machine-readable GateMetrics JSON on an 8-bit adder.
        var addComp = new CombFuncComponent(
            [( "a", 8 ), ( "b", 8 )], "sum", 9,
            p => (p["a"] + p["b"]).Resize(Shape.Unsigned(9)));
        var addDesign = RtlDesign.Elaborate(addComp, name: "Adder8Metrics");
        var addNet = GateNetlist.Lower(addDesign).Netlist!;

        string json = addNet.Metrics.ToJson();
        using var jDoc = JsonDocument.Parse(json);
        var root = jDoc.RootElement;
        Assert.True(root.GetProperty("isPreRouteAnalytical").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("sha256Digest").GetString()));
        Assert.True(root.GetProperty("andGateCount").GetInt32() > 0);
        Assert.True(root.GetProperty("maxLogicDepth").GetInt32() > 0);
        Assert.True(root.GetProperty("estimatedLut4UpperBound").GetInt32() > 0);

        // 2. Hierarchical DOT and SVG exporters on Tang20KProofSoc.
        var socDesign = RtlDesign.Elaborate(new Tang20KProofSoc(), name: "Tang20KProofSoc", platform: new TangNano20KPlatform());
        string hierDot = GateNetlistEmitter.EmitHierarchyDot(socDesign);
        string hierSvg = GateNetlistEmitter.EmitHierarchySvg(socDesign);

        Assert.Contains("digraph \"Tang20KProofSoc_Hierarchy\"", hierDot, StringComparison.Ordinal);
        Assert.Contains("csr", hierDot, StringComparison.Ordinal);
        Assert.Contains("arb", hierDot, StringComparison.Ordinal);
        Assert.Contains("txfifo", hierDot, StringComparison.Ordinal);
        Assert.Contains("txskid", hierDot, StringComparison.Ordinal);
        Assert.Contains("uart", hierDot, StringComparison.Ordinal);

        var hierXml = XDocument.Parse(hierSvg);
        Assert.Equal("svg", hierXml.Root!.Name.LocalName);
        Assert.Contains("Tang20KProofSoc", hierSvg, StringComparison.Ordinal);
        Assert.Contains("txfifo", hierSvg, StringComparison.Ordinal);
        Assert.Contains("uart", hierSvg, StringComparison.Ordinal);

        // 3. Backward AIG gate-cone DOT and SVG on lowered 4-bit adder MSB.
        var add4Comp = new CombFuncComponent(
            [( "a", 4 ), ( "b", 4 )], "sum", 5,
            p => (p["a"] + p["b"]).Resize(Shape.Unsigned(5)));
        var add4Net = GateNetlist.Lower(RtlDesign.Elaborate(add4Comp, name: "Adder4Cone")).Netlist!;

        string coneDot = GateNetlistEmitter.EmitGateConeDot(add4Net, "sum", outputBit: 4, maxNodes: 64);
        string coneSvg = GateNetlistEmitter.EmitGateConeSvg(add4Net, "sum", outputBit: 4, maxNodes: 64);

        Assert.Contains("Generic AIG Gate Cone (pre-techmap, analytical depth)", coneDot, StringComparison.Ordinal);
        Assert.Contains("AND", coneDot, StringComparison.Ordinal);

        var coneXml = XDocument.Parse(coneSvg);
        Assert.Equal("svg", coneXml.Root!.Name.LocalName);
        Assert.Contains("Generic AIG Gate Cone (pre-techmap, analytical depth)", coneSvg, StringComparison.Ordinal);
        Assert.Contains("<ellipse", coneSvg, StringComparison.Ordinal);
        Assert.Contains("<rect", coneSvg, StringComparison.Ordinal);
        Assert.Contains("<circle", coneSvg, StringComparison.Ordinal);
    }

    private static BigInteger EvalCombSingle(Component comp, RtlDesign design, IReadOnlyDictionary<string, BigInteger> inputs)
    {
        var sim = new AsyncRtlSimulator(design, compiled: false);
        foreach (var (name, val) in inputs)
            sim.Set(comp.Ports.Signal(name), val);
        return sim.Get(comp.Ports.Signal("y"));
    }

    private static void RunIverilogAndYosysCheck(string verilog, string topModule)
    {
        string tmp = Path.Combine("/tmp", "sharphdl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string vPath = Path.Combine(tmp, "gate.v");
            File.WriteAllText(vPath, verilog);

            RunTool("iverilog", $"-g2012 -Wall -s {topModule} -o \"{Path.Combine(tmp, "sim.vvp")}\" \"{vPath}\"");
            RunTool("yosys", $"-q -p \"read_verilog \\\"{vPath}\\\"; hierarchy -check -top {topModule}; proc; check -assert\"");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private enum YosysProofMode
    {
        Comb,
        SeqEquiv,
        SeqTempInduct
    }

    private static void RunYosysEquivalenceProof(
        string goldVerilog,
        string goldModuleName,
        string gateVerilog,
        string gateModuleName,
        YosysProofMode mode)
    {
        string tmp = Path.Combine("/tmp", "sharphdl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string goldPath = Path.Combine(tmp, "gold.v");
            string gatePath = Path.Combine(tmp, "gate.v");
            File.WriteAllText(goldPath, goldVerilog);
            File.WriteAllText(gatePath, gateVerilog);

            string script = mode switch
            {
                YosysProofMode.Comb =>
                    $"read_verilog -sv \"{goldPath}\"; rename {goldModuleName} gold; read_verilog -sv \"{gatePath}\"; proc; flatten; equiv_make gold {gateModuleName} equiv; prep -top equiv; equiv_simple; equiv_status -assert",
                YosysProofMode.SeqEquiv =>
                    $"read_verilog -sv \"{goldPath}\"; rename {goldModuleName} gold; read_verilog -sv \"{gatePath}\"; proc; async2sync; flatten; equiv_make gold {gateModuleName} equiv; prep -top equiv; equiv_simple -seq 4; equiv_induct; equiv_status -assert",
                YosysProofMode.SeqTempInduct =>
                    $"read_verilog -sv \"{goldPath}\"; rename {goldModuleName} gold; read_verilog -sv \"{gatePath}\"; proc; flatten; miter -equiv -flatten gold {gateModuleName} miter; prep -top miter; sat -tempinduct -prove trigger 0 -set-init-zero -verify",
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };

            string scriptPath = Path.Combine(tmp, "equiv.ys");
            File.WriteAllText(scriptPath, script + Environment.NewLine);
            RunTool("yosys", $"-q -s \"{scriptPath}\"");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static void RunTool(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException($"Failed to launch '{fileName}'.");

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"{fileName} {arguments} failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
    }

    private sealed class CombAllOpsComponent : Component
    {
        private static readonly string[] OutNames =
        [
            "add_u", "sub_u", "mul_u", "and_u", "or_u", "xor_u", "not_u", "neg_s",
            "shl_u", "shr_u", "ashr_s", "cmp_bits", "mux_u", "slice_u", "concat_u",
            "rep_u", "sext_s", "zext_u", "red_bits"
        ];

        public RtlSignal A => Port("a");
        public RtlSignal B => Port("b");
        public RtlSignal SA => Port("sa");
        public RtlSignal SB => Port("sb");
        public RtlSignal Sh => Port("sh");
        public RtlSignal Sel => Port("sel");
        public RtlSignal Out(string name) => Port(name);

        public CombAllOpsComponent()
            : base(new Signature([
                Signature.In("a", Shape.Unsigned(8)),
                Signature.In("b", Shape.Unsigned(8)),
                Signature.In("sa", Shape.SignedOf(8)),
                Signature.In("sb", Shape.SignedOf(8)),
                Signature.In("sh", Shape.Unsigned(4)),
                Signature.In("sel", Shape.Bit),
                Signature.Out("add_u", Shape.Unsigned(9)),
                Signature.Out("sub_u", Shape.Unsigned(9)),
                Signature.Out("mul_u", Shape.Unsigned(16)),
                Signature.Out("and_u", Shape.Unsigned(8)),
                Signature.Out("or_u", Shape.Unsigned(8)),
                Signature.Out("xor_u", Shape.Unsigned(8)),
                Signature.Out("not_u", Shape.Unsigned(8)),
                Signature.Out("neg_s", Shape.SignedOf(9)),
                Signature.Out("shl_u", Shape.Unsigned(12)),
                Signature.Out("shr_u", Shape.Unsigned(8)),
                Signature.Out("ashr_s", Shape.SignedOf(8)),
                Signature.Out("cmp_bits", Shape.Unsigned(8)),
                Signature.Out("mux_u", Shape.Unsigned(8)),
                Signature.Out("slice_u", Shape.Unsigned(4)),
                Signature.Out("concat_u", Shape.Unsigned(12)),
                Signature.Out("rep_u", Shape.Unsigned(8)),
                Signature.Out("sext_s", Shape.SignedOf(12)),
                Signature.Out("zext_u", Shape.Unsigned(12)),
                Signature.Out("red_bits", Shape.Unsigned(4))
            ]))
        {
            _ = OutNames;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.Comb.Drive(Port("add_u"), A.Resize(Shape.Unsigned(9)) + B.Resize(Shape.Unsigned(9)));
            m.Comb.Drive(Port("sub_u"), (A.Resize(Shape.Unsigned(9)) - B.Resize(Shape.Unsigned(9))).Resize(Shape.Unsigned(9)));
            m.Comb.Drive(Port("mul_u"), (A * B).Resize(Shape.Unsigned(16)));
            m.Comb.Drive(Port("and_u"), (A & B).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("or_u"), (A | B).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("xor_u"), (A ^ B).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("not_u"), (~A).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("neg_s"), (-SA).Resize(Shape.SignedOf(9)));
            m.Comb.Drive(Port("shl_u"), A.ShiftLeft(Sh).Resize(Shape.Unsigned(12)));
            m.Comb.Drive(Port("shr_u"), A.ShiftRight(Sh).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("ashr_s"), SA.ShiftRight(Sh.Slice(0, 3)).Resize(Shape.SignedOf(8)));

            Value cmpVec = Value.Cat(
                A.Eq(B),
                A.Ne(B),
                A.Lt(B),
                A.Le(B),
                A.Gt(B),
                A.Ge(B),
                SA.Lt(SB),
                SA.Ge(SB)).Resize(Shape.Unsigned(8));
            m.Comb.Drive(Port("cmp_bits"), cmpVec);

            m.Comb.Drive(Port("mux_u"), Value.Mux(Sel, A, B).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("slice_u"), A.Slice(2, 6));
            m.Comb.Drive(Port("concat_u"), Value.Cat(B.Slice(0, 4), A).Resize(Shape.Unsigned(12)));
            m.Comb.Drive(Port("rep_u"), Value.Repl(A.Slice(0, 2), 4));
            m.Comb.Drive(Port("sext_s"), SA.Resize(Shape.SignedOf(12)));
            m.Comb.Drive(Port("zext_u"), A.Resize(Shape.Unsigned(12)));

            Value redVec = Value.Cat(
                A.Any(),
                A.All(),
                A.XorReduce(),
                B.Any()).Resize(Shape.Unsigned(4));
            m.Comb.Drive(Port("red_bits"), redVec);
            return m;
        }
    }

    private sealed class Wide72OpsComponent : Component
    {
        public RtlSignal X => Port("x");
        public RtlSignal Y => Port("y");
        public RtlSignal Sum72 => Port("sum72");
        public RtlSignal Sub72 => Port("sub72");
        public RtlSignal CmpFlags => Port("cmp_flags");
        public RtlSignal Shr20 => Port("shr20");

        public Wide72OpsComponent()
            : base(new Signature([
                Signature.In("x", Shape.Unsigned(72)),
                Signature.In("y", Shape.Unsigned(72)),
                Signature.Out("sum72", Shape.Unsigned(72)),
                Signature.Out("sub72", Shape.Unsigned(72)),
                Signature.Out("cmp_flags", Shape.Unsigned(4)),
                Signature.Out("shr20", Shape.Unsigned(72))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.Comb.Drive(Sum72, (X + Y).Resize(Shape.Unsigned(72)));
            m.Comb.Drive(Sub72, (X - Y).Resize(Shape.Unsigned(72)));
            m.Comb.Drive(CmpFlags, Value.Cat(X.Eq(Y), X.Lt(Y), X.AsSigned().Lt(Y.AsSigned()), X.Gt(Y)).Resize(Shape.Unsigned(4)));
            m.Comb.Drive(Shr20, (X >> 20).Resize(Shape.Unsigned(72)));
            return m;
        }
    }

    private sealed class SyncAndAsyncCounterComponent : Component
    {
        private readonly bool asyncReset;
        private readonly int initCounter;

        public RtlSignal En => Port("en");
        public RtlSignal Din => Port("din");
        public RtlSignal Count => Port("count");
        public RtlSignal HoldResetLess => Port("hold_rl");

        public SyncAndAsyncCounterComponent(bool asyncReset, int initCounter)
            : base(new Signature([
                Signature.In("en", Shape.Bit),
                Signature.In("din", Shape.Unsigned(8)),
                Signature.Out("count", Shape.Unsigned(8)),
                Signature.Out("hold_rl", Shape.Unsigned(8))
            ]))
        {
            this.asyncReset = asyncReset;
            this.initCounter = initCounter;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("sync", asyncReset: asyncReset));
            var cnt = RtlSignal.Unsigned(8, "cnt_reg", init: initCounter);
            var holdRl = RtlSignal.Unsigned(8, "hold_rl_reg", init: 0x33, resetLess: true);

            m.If(En, () => m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(8))));
            m.Sync.Next(holdRl, Din);

            m.Comb.Drive(Count, cnt);
            m.Comb.Drive(HoldResetLess, holdRl);
            return m;
        }
    }

    private sealed class SkidFlatHarness : Component
    {
        public RtlSignal InValid => Port("in_valid");
        public RtlSignal InReady => Port("in_ready");
        public RtlSignal InPayload => Port("in_payload");
        public RtlSignal OutValid => Port("out_valid");
        public RtlSignal OutReady => Port("out_ready");
        public RtlSignal OutPayload => Port("out_payload");

        public SkidFlatHarness()
            : base(new Signature([
                Signature.In("in_valid", Shape.Bit),
                Signature.Out("in_ready", Shape.Bit),
                Signature.In("in_payload", Shape.Unsigned(8)),
                Signature.Out("out_valid", Shape.Bit),
                Signature.In("out_ready", Shape.Bit),
                Signature.Out("out_payload", Shape.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var skid = new StreamSkidBuffer(Shape.Unsigned(8));
            m.Submodules["skid"] = skid;
            m.Comb.Drive(skid.Input.Signal("valid"), InValid);
            m.Comb.Drive(InReady, skid.Input.Signal("ready"));
            m.Comb.Drive(skid.Input.Signal("payload"), InPayload);
            m.Comb.Drive(OutValid, skid.Output.Signal("valid"));
            m.Comb.Drive(skid.Output.Signal("ready"), OutReady);
            m.Comb.Drive(OutPayload, skid.Output.Signal("payload"));
            return m;
        }
    }

    private sealed class CombFuncComponent : Component
    {
        private readonly (string Name, int Width)[] inputs;
        private readonly string outName;
        private readonly Func<IReadOnlyDictionary<string, RtlSignal>, Value> builder;

        public CombFuncComponent(
            (string Name, int Width)[] inputs,
            string outName,
            int outWidth,
            Func<IReadOnlyDictionary<string, RtlSignal>, Value> builder)
            : base(BuildSig(inputs, outName, outWidth))
        {
            this.inputs = inputs;
            this.outName = outName;
            this.builder = builder;
        }

        private static Signature BuildSig((string Name, int Width)[] inputs, string outName, int outWidth)
        {
            var ports = inputs.Select(i => Signature.In(i.Name, Shape.Unsigned(i.Width))).ToList();
            ports.Add(Signature.Out(outName, Shape.Unsigned(outWidth)));
            return new Signature(ports);
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var dict = inputs.ToDictionary(i => i.Name, i => Port(i.Name), StringComparer.Ordinal);
            m.Comb.Drive(Port(outName), builder(dict));
            return m;
        }
    }

    private sealed class AdderTreeComponent : Component
    {
        private readonly int terms;
        private readonly int width;
        private readonly bool balanced;

        public AdderTreeComponent(int terms, int width, bool balanced)
            : base(new Signature(
                Enumerable.Range(0, terms).Select(i => Signature.In($"x{i}", Shape.Unsigned(width)))
                    .Concat([Signature.Out("y", Shape.Unsigned(width))]).ToArray()))
        {
            this.terms = terms;
            this.width = width;
            this.balanced = balanced;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var shape = Shape.Unsigned(width);
            Value AddW(Value l, Value r) => (l + r).Resize(shape);

            Value BuildBalanced(Value[] arr)
            {
                if (arr.Length == 1) return arr[0];
                int mid = arr.Length / 2;
                return AddW(BuildBalanced(arr[..mid]), BuildBalanced(arr[mid..]));
            }

            var xs = Enumerable.Range(0, terms).Select(i => (Value)Port($"x{i}")).ToArray();
            Value expr = balanced
                ? BuildBalanced(xs)
                : xs.Aggregate(AddW);

            m.Comb.Drive(Port("y"), expr);
            return m;
        }
    }

    private sealed class FlipOutputBitComponent : Component
    {
        private readonly Component inner;
        private readonly string targetOut;
        private readonly int? triggerValue;

        public FlipOutputBitComponent(Component inner, string targetOut, int? triggerValue = null)
            : base(inner.Signature)
        {
            this.inner = inner;
            this.targetOut = targetOut;
            this.triggerValue = triggerValue;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.Submodules["inner"] = inner;
            foreach (var (pName, dir, shape, _) in inner.Signature.Flatten())
            {
                if (dir == PortDirection.In)
                {
                    m.Comb.Drive(inner.Ports.Signal(pName), Port(pName));
                }
                else if (string.Equals(pName, targetOut, StringComparison.Ordinal))
                {
                    var sig = inner.Ports.Signal(pName);
                    Value flipped = (sig ^ Const.Unsigned(1, shape.Width)).Resize(shape);
                    Value driven = triggerValue is int trig
                        ? Value.Mux(sig.Eq(Const.Unsigned(trig, shape.Width)), flipped, sig).Resize(shape)
                        : flipped;
                    m.Comb.Drive(Port(pName), driven);
                }
                else
                {
                    m.Comb.Drive(Port(pName), inner.Ports.Signal(pName));
                }
            }
            return m;
        }
    }

    private sealed class BlackboxDummyComponent : Component
    {
        public BlackboxDummyComponent()
            : base(new Signature([
                Signature.In("din", Shape.Bit),
                Signature.Out("dout", Shape.Bit)
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var q = RtlSignal.Bit("bb_out");
            m.AddInstance(new BlackboxInstance(
                "SB_LUT4",
                "u_lut",
                [
                    new InstancePortBinding("I0", InstancePortDirection.Input, Port("din")),
                    new InstancePortBinding("O", InstancePortDirection.Output, q)
                ]));
            m.Comb.Drive(Port("dout"), q);
            return m;
        }
    }
}
