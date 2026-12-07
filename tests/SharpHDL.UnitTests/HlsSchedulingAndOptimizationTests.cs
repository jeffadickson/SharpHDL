using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using SharpHDL;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;
using SharpHDL.HLS;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class HlsSchedulingAndOptimizationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HlsExpressionOptimizer_balances_8_term_lambda_reducing_depth_and_matching_gold(bool compiled)
    {
        Expression<Func<uint, uint, uint, uint, uint, uint, uint, uint, uint>> sum8 =
            (x0, x1, x2, x3, x4, x5, x6, x7) => ((((((x0 + x1) + x2) + x3) + x4) + x5) + x6) + x7;

        var widths = new Dictionary<string, int>();
        for (int i = 0; i < 8; i++) widths[$"x{i}"] = 8;

        var unbalanced = CilToRtlBridge.CompileExpression(sum8, widths, resultWidth: 8, balanceExpressions: false);
        var balanced = CilToRtlBridge.CompileExpression(sum8, widths, resultWidth: 8, balanceExpressions: true);

        Assert.Equal(7, unbalanced.Witness!.OperatorDepth);
        Assert.Equal(3, balanced.Witness!.OperatorDepth);
        Assert.True(balanced.LatencyCycles < unbalanced.LatencyCycles);
        Assert.True(balanced.Witness.IsValid);

        // Balanced RTL and unrewritten GoldReference must agree bit-for-bit across random inputs.
        var goldDesign = RtlDesign.Elaborate(balanced.GoldReference, name: "Sum8Gold");
        var pipeDesign = RtlDesign.Elaborate(balanced.PipelinedImplementation, name: "Sum8BalancedPipe");

        var goldSim = new AsyncRtlSimulator(goldDesign, compiled: compiled);
        var pipeSim = new AsyncRtlSimulator(pipeDesign, compiled: compiled);
        pipeSim.AddClock("sync", periodPs: 10_000);

        var rng = new Random(0x0811_2233);
        var expectedQueue = new Queue<BigInteger>();

        pipeSim.AddTestbench(async ctx =>
        {
            for (int cycle = 0; cycle < 48; cycle++)
            {
                BigInteger sum = 0;
                for (int i = 0; i < 8; i++)
                {
                    int v = rng.Next(0, 256);
                    goldSim.Set(balanced.GoldReference.Ports.Signal($"x{i}"), v);
                    ctx.Set(balanced.PipelinedImplementation.Ports.Signal($"x{i}"), v);
                    sum = (sum + v) & 0xFF;
                }

                BigInteger goldVal = goldSim.Get(balanced.GoldReference.Ports.Signal("y"));
                Assert.Equal(sum, goldVal);
                expectedQueue.Enqueue(goldVal);

                await ctx.Tick("sync");
                if (cycle >= balanced.LatencyCycles - 1)
                {
                    BigInteger exp = expectedQueue.Dequeue();
                    BigInteger got = ctx.Get(balanced.PipelinedImplementation.Ports.Signal("y"));
                    Assert.Equal(exp, got);
                }
            }
        });

        pipeSim.Run();
    }

    [Fact]
    public void HlsExpressionOptimizer_reassociates_recurrence_and_balances_CoreGraph_elastic_pipeline()
    {
        var acc = Expression.Parameter(typeof(uint), "acc");
        var terms = Enumerable.Range(0, 4).Select(i => Expression.Parameter(typeof(uint), $"t{i}")).ToArray();
        Expression raw = acc;
        foreach (var t in terms) raw = Expression.Add(raw, t);

        var reassociated = Assert.IsAssignableFrom<BinaryExpression>(
            HlsExpressionOptimizer.ReassociateRecurrence(raw, "acc", minNonRecurrentTerms: 2));

        // Recurrence parameter must appear on the single outer addition only.
        var rightParam = Assert.IsAssignableFrom<ParameterExpression>(reassociated.Right);
        Assert.Equal("acc", rightParam.Name);

        var rawFn = Expression.Lambda<Func<uint, uint, uint, uint, uint, uint>>(
            raw, acc, terms[0], terms[1], terms[2], terms[3]).Compile();
        var reFn = Expression.Lambda<Func<uint, uint, uint, uint, uint, uint>>(
            reassociated, acc, terms[0], terms[1], terms[2], terms[3]).Compile();

        var rng = new Random(0x55AA_1234);
        for (int i = 0; i < 100; i++)
        {
            uint a = (uint)rng.Next();
            uint t0 = (uint)rng.Next();
            uint t1 = (uint)rng.Next();
            uint t2 = (uint)rng.Next();
            uint t3 = (uint)rng.Next();
            Assert.Equal(rawFn(a, t0, t1, t2, t3), reFn(a, t0, t1, t2, t3));
        }

        // Core HardwareGraph balancing reduces latency for HlsElasticCompiler while matching reference math.
        var m = new Module("BalancedElasticChain");
        var input = m.Input("input", 16);
        var output = m.Output("output", 16);
        Expr chain = input + Expr.Const(16, 1);
        for (int i = 2; i <= 8; i++)
            chain = chain + (input + Expr.Const(16, i));
        m.Drive(output, chain);

        var exported = m.ExportCoreGraph();
        var opt = HlsExpressionOptimizer.BalanceGraph(exported.Graph, minTerms: 4);
        Assert.True(opt.BalancedChains >= 1);

        var profile = new HlsCostProfile { MultiplyCost = 1, ArithmeticCost = 1 };
        var rawElastic = HlsElasticCompiler.Compile(
            exported.Graph, exported.Inputs["input"], exported.Outputs["output"],
            stageBudget: 3, profile: profile, balanceExpressions: false);
        var optElastic = HlsElasticCompiler.Compile(
            exported.Graph, exported.Inputs["input"], exported.Outputs["output"],
            stageBudget: 3, profile: profile, balanceExpressions: true);

        Assert.True(optElastic.Latency <= rawElastic.Latency);

        var machine = new HardwareGraphMachine(
            optElastic.Graph, optElastic.Inputs, optElastic.Outputs,
            optElastic.NextState, optElastic.ResetValues,
            new Dictionary<string, HardwareMemoryPort>());

        var expected = new Queue<BigInteger>();
        int accepted = 0, completed = 0;
        for (int cycle = 0; cycle < 180; cycle++)
        {
            bool draining = cycle >= 140;
            int valid = draining ? 0 : (rng.Next(3) != 0 ? 1 : 0);
            int ready = draining ? 1 : (rng.Next(4) == 0 ? 0 : 1);
            int val = rng.Next(0, 4096);

            machine.SetInput("hls_input_data", val);
            machine.SetInput("hls_input_valid", valid);
            machine.SetInput("hls_output_ready", ready);

            bool inReady = machine.ReadOutput("hls_input_ready") != 0;
            bool outValid = machine.ReadOutput("hls_output_valid") != 0;
            if (outValid && ready != 0)
            {
                Assert.NotEmpty(expected);
                Assert.Equal(expected.Dequeue(), machine.ReadOutput("hls_output_data"));
                completed++;
            }
            if (inReady && valid != 0)
            {
                BigInteger refSum = 0;
                for (int k = 1; k <= 8; k++) refSum += (val + k) & 0xFFFF;
                expected.Enqueue(refSum & 0xFFFF);
                accepted++;
            }
            machine.Tick();
        }
        Assert.Empty(expected);
        Assert.Equal(accepted, completed);
    }

    [Fact]
    public void ModuloLoopScheduler_handles_II1_resource_bound_recurrence_bound_local_arrays_and_speculative_exit()
    {
        // 1. Ideal loop with sufficient resources -> II = 1, 0 diagnostics.
        var idealSpec = new ModuloLoopSpec(
            Name: "ideal_vec_add",
            Operations:
            [
                new LoopOperation("ld_a", HardwareOperation.Input, 16, 1, null, []),
                new LoopOperation("ld_b", HardwareOperation.Input, 16, 1, null, []),
                new LoopOperation("add", HardwareOperation.Add, 16, 1, "alu", ["ld_a", "ld_b"]),
                new LoopOperation("st", HardwareOperation.MemoryWrite, 16, 1, null, ["add"])
            ],
            Dependences: [],
            ResourceCapacities: new Dictionary<string, int> { ["alu"] = 1 },
            RequestedII: 1);
        var ideal = ModuloLoopScheduler.Schedule(idealSpec);
        Assert.True(ideal.IsValid);
        Assert.Equal(1, ideal.AchievedII);
        Assert.Equal(1, ideal.ResMII);
        Assert.Equal(1, ideal.RecMII);
        Assert.Empty(ideal.Diagnostics);
        Assert.Equal((10 - 1) * 1 + ideal.IterationDepth, ideal.TotalCycles(10));

        // 2. Resource contention -> ResMII = 2, HLS_II_RES.
        var resSpec = new ModuloLoopSpec(
            Name: "res_bound",
            Operations:
            [
                new LoopOperation("m0", HardwareOperation.Multiply, 16, 1, "dsp", []),
                new LoopOperation("m1", HardwareOperation.Multiply, 16, 1, "dsp", []),
                new LoopOperation("m2", HardwareOperation.Multiply, 16, 1, "dsp", []),
                new LoopOperation("sum", HardwareOperation.Add, 16, 1, null, ["m0", "m1", "m2"])
            ],
            Dependences: [],
            ResourceCapacities: new Dictionary<string, int> { ["dsp"] = 2 },
            RequestedII: 1);
        var resSched = ModuloLoopScheduler.Schedule(resSpec);
        Assert.True(resSched.IsValid);
        Assert.Equal(2, resSched.ResMII);
        Assert.Equal(2, resSched.AchievedII);
        Assert.Contains(resSched.Diagnostics, d => d.Code == "HLS_II_RES" && d.BlockerName == "dsp");

        // 3. Loop-carried recurrence (latency 3 across distance 1) -> RecMII = 3, HLS_II_REC.
        var recSpec = new ModuloLoopSpec(
            Name: "rec_bound",
            Operations:
            [
                new LoopOperation("mul", HardwareOperation.Multiply, 16, 2, null, []),
                new LoopOperation("acc", HardwareOperation.Add, 16, 1, null, ["mul"])
            ],
            Dependences:
            [
                new LoopDependence("mul", "acc", 0, "RAW", "local"),
                new LoopDependence("acc", "mul", 1, "RAW", "accum_feedback")
            ],
            ResourceCapacities: new Dictionary<string, int>(),
            RequestedII: 1);
        var recSched = ModuloLoopScheduler.Schedule(recSpec);
        Assert.True(recSched.IsValid);
        Assert.Equal(3, recSched.RecMII);
        Assert.Equal(3, recSched.AchievedII);
        Assert.Contains(recSched.Diagnostics, d => d.Code == "HLS_II_REC");

        // 4. Induction-indexed local register array proves independence -> false dependence eliminated -> II = 1.
        var localArraySpec = new ModuloLoopSpec(
            Name: "local_reg_array",
            Operations:
            [
                new LoopOperation("rd", HardwareOperation.MemoryRead, 16, 1, null, [],
                    new LoopArrayAccess("scratch", "i", Stride: 1, IsWrite: false, IsLocalRegisterArray: true)),
                new LoopOperation("inc", HardwareOperation.Add, 16, 1, null, ["rd"]),
                new LoopOperation("wr", HardwareOperation.MemoryWrite, 16, 2, null, ["inc"],
                    new LoopArrayAccess("scratch", "i", Stride: 1, IsWrite: true, IsLocalRegisterArray: true))
            ],
            Dependences:
            [
                new LoopDependence("wr", "rd", 1, "RAW", "false_array_alias")
            ],
            ResourceCapacities: new Dictionary<string, int>(),
            RequestedII: 1,
            InductionVars: new HashSet<string>(StringComparer.Ordinal) { "i" });
        var arrSched = ModuloLoopScheduler.Schedule(localArraySpec);
        Assert.True(arrSched.IsValid);
        Assert.Equal(1, arrSched.AchievedII);
        Assert.Contains("scratch", arrSched.ProvenIndependentAccesses);
        Assert.Empty(arrSched.Diagnostics);

        // 5. Speculative exit before late decision with external-state write -> II bumped + HLS_II_EXIT.
        var exitSpec = new ModuloLoopSpec(
            Name: "speculative_exit_loop",
            Operations:
            [
                new LoopOperation("ext_wr", HardwareOperation.MemoryWrite, 16, 1, null, [], WritesExternalState: true),
                new LoopOperation("cmp0", HardwareOperation.Add, 16, 1, null, []),
                new LoopOperation("cmp1", HardwareOperation.Add, 16, 1, null, ["cmp0"]),
                new LoopOperation("exit_cmp", HardwareOperation.Equal, 1, 1, null, ["cmp1"])
            ],
            Dependences: [],
            ResourceCapacities: new Dictionary<string, int>(),
            RequestedII: 1,
            ExitDecisionOp: "exit_cmp");
        var exitSched = ModuloLoopScheduler.Schedule(exitSpec);
        Assert.True(exitSched.IsValid);
        Assert.False(exitSched.SpeculativeExitSafe);
        Assert.True(exitSched.AchievedII >= 2);
        Assert.Contains(exitSched.Diagnostics, d => d.Code == "HLS_II_EXIT" && d.BlockerName == "ext_wr");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModuloLoopScheduler_LowerReductionLoopToRtl_executes_at_II1(bool compiled)
    {
        var comp = ModuloLoopScheduler.LowerReductionLoopToRtl("sum8_loop", dataWidth: 16, termCount: 8);
        var design = RtlDesign.Elaborate(comp, name: "Sum8ReductionLoop");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        var clear = comp.Ports.Signal("clear");
        var inValid = comp.Ports.Signal("in_valid");
        var outValid = comp.Ports.Signal("out_valid");
        var acc = comp.Ports.Signal("acc");
        var inputs = Enumerable.Range(0, 8).Select(i => comp.Ports.Signal($"t{i}")).ToArray();

        var rng = new Random(0x5077_0008);
        var q = new Queue<ushort>();
        ushort refAcc = 0;

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(clear, 1);
            ctx.Set(inValid, 0);
            await ctx.Tick("sync");
            ctx.Set(clear, 0);

            for (int t = 0; t < 40; t++)
            {
                bool send = t < 30;
                ctx.Set(inValid, send);
                ushort iterSum = 0;
                for (int k = 0; k < 8; k++)
                {
                    ushort val = (ushort)rng.Next(0, 5000);
                    ctx.Set(inputs[k], val);
                    iterSum = unchecked((ushort)(iterSum + val));
                }
                if (send) q.Enqueue(iterSum);

                await ctx.Tick("sync");
                if (ctx.Get(outValid) != 0)
                {
                    refAcc = unchecked((ushort)(refAcc + q.Dequeue()));
                    Assert.Equal(refAcc, (ushort)ctx.Get(acc));
                }
            }
            Assert.Empty(q);
        });

        sim.Run();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossStateResourceBinder_applies_heuristics_budget_preregister_and_simulates_shared_dsp(bool compiled)
    {
        var profile = DspTargetProfile.Gowin18x18(maxDspBlocks: 2, stageBudget: 5);
        var ops = new StateMultiplyOp[]
        {
            // Power-of-2 constant multiply -> strength reduced (0 DSP)
            new("pow2_mul", StateIndex: 0, LeftWidth: 16, RightWidth: 16, IsPowerOfTwoConstant: true),
            // Narrow <6-bit operand -> fabric LUT (0 DSP)
            new("narrow_mul", StateIndex: 0, LeftWidth: 16, RightWidth: 5),
            // 3 multiplies in state 0 when MaxDspBlocks = 2 -> excess deferred across states & shared
            new("d0", StateIndex: 0, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 1, DownstreamCost: 1),
            new("d1", StateIndex: 0, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 1, DownstreamCost: 1),
            new("d2", StateIndex: 0, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 1, DownstreamCost: 1),
            // Heavy fan-in shared candidates in later states to push mux fan-in over StageBudget = 5 -> PreRegisteredOperands
            new("d3", StateIndex: 1, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 2, DownstreamCost: 1),
            new("d4", StateIndex: 2, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 2, DownstreamCost: 1),
            new("d5", StateIndex: 3, LeftWidth: 16, RightWidth: 16, OperandArrivalCost: 2, DownstreamCost: 1)
        };

        var report = CrossStateResourceBinder.Bind(ops, profile);
        Assert.Equal(MultiplyBindingKind.ShiftStrengthReduced, report.Assignments.Single(a => a.OpId == "pow2_mul").Kind);
        Assert.Equal(MultiplyBindingKind.FabricLut, report.Assignments.Single(a => a.OpId == "narrow_mul").Kind);
        Assert.True(report.TotalDspBlocks <= profile.MaxDspBlocks);
        Assert.True(report.DeferredOpCount >= 1);
        Assert.True(report.PreRegisteredUnitCount >= 1);

        // Elaborate & simulate generated shared DSP hardware against exact products.
        var comp = CrossStateResourceBinder.BuildSharedMultiplierComponent(report, dataWidth: 16);
        var design = RtlDesign.Elaborate(comp, name: "SharedDspMult");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        var start = comp.Ports.Signal("start");
        var done = comp.Ports.Signal("done");
        var rng = new Random(0xD59_0016);
        var aVals = new Dictionary<string, ushort>();
        var bVals = new Dictionary<string, ushort>();

        sim.AddTestbench(async ctx =>
        {
            foreach (var op in ops)
            {
                ushort a = (ushort)rng.Next(1, 500);
                ushort b = (ushort)rng.Next(1, 500);
                aVals[op.Id] = a;
                bVals[op.Id] = b;
                ctx.Set(comp.Ports.Signal($"in_{op.Id}_a"), a);
                ctx.Set(comp.Ports.Signal($"in_{op.Id}_b"), b);
            }

            ctx.Set(start, 1);
            await ctx.Tick("sync");
            ctx.Set(start, 0);

            int guard = 0;
            while (ctx.Get(done) == 0)
            {
                Assert.True(++guard < 64, "SharedMultiplier FSM timed out.");
                await ctx.Tick("sync");
            }

            foreach (var op in ops)
            {
                ushort expected = unchecked((ushort)(aVals[op.Id] * bVals[op.Id]));
                ushort got = (ushort)ctx.Get(comp.Ports.Signal($"out_{op.Id}"));
                Assert.Equal(expected, got);
            }
        });

        sim.Run();
    }

    [Fact]
    public void HlsRomFolder_folds_quantized_sine_and_pure_CoreGraph_loops_with_sha256_and_rejects_impure_graphs()
    {
        // 1. 64-entry Q1.14 sine LUT
        var sinRom = HlsRomFolder.FoldQuantizedDoubleTable(
            "sin_q1_14", width: 16, fractionalBits: 14, signed: true, depth: 64,
            i => Math.Sin(2.0 * Math.PI * i / 64.0));

        Assert.Equal(64, sinRom.Depth);
        Assert.Equal(64, sinRom.Words.Count);
        Assert.Equal(64, sinRom.Sha256Checksum.Length);
        Assert.All(sinRom.Sha256Checksum, ch => Assert.True(Uri.IsHexDigit(ch)));
        // sin(pi/2) = 1.0 -> 16384 in Q1.14
        Assert.Equal(new BigInteger(16384), sinRom.Words[16]);

        var rtlMem = sinRom.ToRtlMemory();
        Assert.Equal(64, rtlMem.Depth);
        var (lookupGraph, addrId, outId) = sinRom.ToCoreLookupGraph("idx");
        Assert.Equal(HardwareOperation.Input, lookupGraph.Nodes[addrId].Operation);
        Assert.Equal(HardwareOperation.Lookup, lookupGraph.Nodes[outId].Operation);

        // 2. Pure HardwareGraph loop body: y = i * 3 + 7
        var m = new Module("PureLoopBody");
        var idx = m.Input("i", 8);
        var y = m.Output("y", 16);
        m.Drive(y, (idx.Resize(16) * Expr.Const(16, 3)) + Expr.Const(16, 7));
        var exported = m.ExportCoreGraph();

        var foldedRom = HlsRomFolder.FoldPureLoopGraph(
            "affine_lut", exported.Graph, exported.Inputs["i"], exported.Outputs["y"], depth: 32);
        Assert.Equal(32, foldedRom.Depth);
        for (int i = 0; i < 32; i++)
            Assert.Equal(new BigInteger(i * 3 + 7), foldedRom.Words[i]);

        // 3. Reject impure graph containing an un-constant extra Input or stateful Register.
        var impureIn = new Module("ImpureExtraInput");
        var iPort = impureIn.Input("i", 8);
        var extPort = impureIn.Input("ext", 8);
        var impOut = impureIn.Output("y", 8);
        impureIn.Drive(impOut, iPort + extPort);
        var expImpIn = impureIn.ExportCoreGraph();
        Assert.Throws<NotSupportedException>(() =>
            HlsRomFolder.FoldPureLoopGraph("bad1", expImpIn.Graph, expImpIn.Inputs["i"], expImpIn.Outputs["y"], 16));

        var impureReg = new Module("ImpureRegister");
        var rIdx = impureReg.Input("i", 8);
        var reg = impureReg.Register("acc", 8, 0);
        var rOut = impureReg.Output("y", 8);
        impureReg.Next(reg, reg + rIdx);
        impureReg.Drive(rOut, reg);
        var expImpReg = impureReg.ExportCoreGraph();
        Assert.Throws<NotSupportedException>(() =>
            HlsRomFolder.FoldPureLoopGraph("bad2", expImpReg.Graph, expImpReg.Inputs["i"], expImpReg.Outputs["y"], 16));
    }
}
