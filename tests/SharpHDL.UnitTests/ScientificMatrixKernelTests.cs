using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class ScientificMatrixKernelTests
{
    [Fact]
    public void MatrixMultiplyKernel_signed_2x3_by_3x2_matches_reference_across_interp_jit_and_gate_level()
    {
        long[] matA =
        [
            2, -3, 4,
            -5, 1, 6
        ];
        long[] matB =
        [
            7, -2,
            3, 5,
            -1, 4
        ];

        VerifyAllBackends(
            matA, matB,
            rowsA: 2, innerDim: 3, colsB: 2,
            elementWidth: 8, accumulatorWidth: 24, signed: true);
    }

    [Fact]
    public void MatrixMultiplyKernel_unsigned_3x3_and_1x1_edge_match_reference_and_back_to_back_restart()
    {
        long[] matA =
        [
            1, 2, 3,
            4, 5, 6,
            7, 8, 9
        ];
        long[] matB =
        [
            9, 8, 7,
            6, 5, 4,
            3, 2, 1
        ];

        VerifyAllBackends(
            matA, matB,
            rowsA: 3, innerDim: 3, colsB: 3,
            elementWidth: 8, accumulatorWidth: 24, signed: false);

        // 1x1 * 1x1 edge case
        VerifyAllBackends(
            [-7], [-6],
            rowsA: 1, innerDim: 1, colsB: 1,
            elementWidth: 8, accumulatorWidth: 16, signed: true);
    }

    [Fact]
    public void MatrixMultiplyKernel_supports_back_to_back_restart_emits_verilog_and_validates_bounds()
    {
        var dut = new MatrixMultiplyKernel(2, 2, 2, elementWidth: 8, accumulatorWidth: 24, signed: true);
        Assert.Equal(2, dut.ScheduleReport.CyclesPerOutputElement);
        Assert.Equal(8, dut.ScheduleReport.TotalComputeCycles);

        var design = RtlDesign.Elaborate(dut, name: "Matrix2x2");
        string verilog = MultiDomainVerilogEmitter.Emit(design);
        Assert.Contains("module Matrix2x2", verilog);

        var elemShape = Shape.SignedOf(8);
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);

        long[] a1 = [1, 2, 3, 4];
        long[] b1 = [5, 6, 7, 8];
        long[] a2 = [-2, 3, 4, -5];
        long[] b2 = [6, -1, 2, 7];

        var exp1 = MatrixMultiplyReference.Multiply(a1, b1, 2, 2, 2, 8, 24, signed: true);
        var exp2 = MatrixMultiplyReference.Multiply(a2, b2, 2, 2, 2, 8, 24, signed: true);

        sim.AddTestbench(async ctx =>
        {
            // Run 1
            for (int i = 0; i < a1.Length; i++)
            {
                ctx.Set(dut.LoadAEn, 1);
                ctx.Set(dut.LoadAAddr, i);
                ctx.Set(dut.LoadAData, elemShape.NormalizeBits(a1[i]));
                ctx.Set(dut.LoadBEn, 1);
                ctx.Set(dut.LoadBAddr, i);
                ctx.Set(dut.LoadBData, elemShape.NormalizeBits(b1[i]));
                await ctx.Tick("sync");
            }
            ctx.Set(dut.LoadAEn, 0);
            ctx.Set(dut.LoadBEn, 0);
            ctx.Set(dut.Start, 1);
            await ctx.Tick("sync");
            ctx.Set(dut.Start, 0);

            int cycles1 = 0;
            while (ctx.Get(dut.Done) == 0 && cycles1 < 50)
            {
                await ctx.Tick("sync");
                cycles1++;
            }
            Assert.Equal(dut.ScheduleReport.TotalComputeCycles, cycles1);
            for (int idx = 0; idx < exp1.Length; idx++)
            {
                ctx.Set(dut.ReadCAddr, idx);
                Assert.Equal(exp1[idx], ctx.Get(dut.ReadCData));
            }

            // Run 2 back-to-back directly from Done state
            for (int i = 0; i < a2.Length; i++)
            {
                ctx.Set(dut.LoadAEn, 1);
                ctx.Set(dut.LoadAAddr, i);
                ctx.Set(dut.LoadAData, elemShape.NormalizeBits(a2[i]));
                ctx.Set(dut.LoadBEn, 1);
                ctx.Set(dut.LoadBAddr, i);
                ctx.Set(dut.LoadBData, elemShape.NormalizeBits(b2[i]));
                await ctx.Tick("sync");
            }
            ctx.Set(dut.LoadAEn, 0);
            ctx.Set(dut.LoadBEn, 0);
            ctx.Set(dut.Start, 1);
            await ctx.Tick("sync");
            ctx.Set(dut.Start, 0);

            int cycles2 = 0;
            while (ctx.Get(dut.Done) == 0 && cycles2 < 50)
            {
                await ctx.Tick("sync");
                cycles2++;
            }
            Assert.Equal(dut.ScheduleReport.TotalComputeCycles, cycles2);
            for (int idx = 0; idx < exp2.Length; idx++)
            {
                ctx.Set(dut.ReadCAddr, idx);
                Assert.Equal(exp2[idx], ctx.Get(dut.ReadCData));
            }
        });
        sim.Run();

        Assert.Throws<ArgumentOutOfRangeException>(() => new MatrixMultiplyKernel(0, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MatrixMultiplyKernel(2, 2, 2, elementWidth: 16, accumulatorWidth: 8));
        Assert.Throws<ArgumentException>(() => MatrixMultiplyReference.Multiply([1], [1, 2], 2, 2, 1));
    }

    private static void VerifyAllBackends(
        long[] flatA,
        long[] flatB,
        int rowsA,
        int innerDim,
        int colsB,
        int elementWidth,
        int accumulatorWidth,
        bool signed)
    {
        var expected = MatrixMultiplyReference.Multiply(
            flatA, flatB, rowsA, innerDim, colsB, elementWidth, accumulatorWidth, signed);

        var dut = new MatrixMultiplyKernel(rowsA, innerDim, colsB, elementWidth, accumulatorWidth, signed);
        Assert.Equal(innerDim, dut.ScheduleReport.CyclesPerOutputElement);
        Assert.Equal(rowsA * colsB * innerDim, dut.ScheduleReport.TotalComputeCycles);

        var design = RtlDesign.Elaborate(dut, name: $"MatMul_{rowsA}x{innerDim}x{colsB}_{(signed ? "S" : "U")}");
        var elemShape = signed ? Shape.SignedOf(elementWidth) : Shape.Unsigned(elementWidth);

        // 1 & 2. AsyncRtlSimulator interpreted + 64-bit JIT
        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(design, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);
            sim.AddTestbench(async ctx =>
            {
                for (int i = 0; i < flatA.Length; i++)
                {
                    ctx.Set(dut.LoadAEn, 1);
                    ctx.Set(dut.LoadAAddr, i);
                    ctx.Set(dut.LoadAData, elemShape.NormalizeBits(flatA[i]));
                    await ctx.Tick("sync");
                }
                ctx.Set(dut.LoadAEn, 0);

                for (int i = 0; i < flatB.Length; i++)
                {
                    ctx.Set(dut.LoadBEn, 1);
                    ctx.Set(dut.LoadBAddr, i);
                    ctx.Set(dut.LoadBData, elemShape.NormalizeBits(flatB[i]));
                    await ctx.Tick("sync");
                }
                ctx.Set(dut.LoadBEn, 0);

                ctx.Set(dut.Start, 1);
                await ctx.Tick("sync");
                ctx.Set(dut.Start, 0);

                int computeCycles = 0;
                while (ctx.Get(dut.Done) == 0 && computeCycles < 500)
                {
                    Assert.Equal(1, ctx.Get(dut.Busy));
                    await ctx.Tick("sync");
                    computeCycles++;
                }

                Assert.Equal(dut.ScheduleReport.TotalComputeCycles, computeCycles);
                Assert.Equal(1, ctx.Get(dut.Done));
                Assert.Equal(0, ctx.Get(dut.Busy));

                for (int idx = 0; idx < expected.Length; idx++)
                {
                    ctx.Set(dut.ReadCAddr, idx);
                    Assert.Equal(expected[idx], ctx.Get(dut.ReadCData));
                }
            });
            sim.Run();
        }

        // 3. GateLevelSimulator (bit-blasted AIG)
        var lowered = GateNetlist.Lower(design);
        Assert.True(lowered.Success, string.Join("; ", lowered.Diagnostics));
        var gateSim = new GateLevelSimulator(lowered.Netlist!);

        for (int i = 0; i < flatA.Length; i++)
        {
            gateSim.SetInput("load_a_en", 1);
            gateSim.SetInput("load_a_addr", i);
            gateSim.SetInput("load_a_data", elemShape.NormalizeBits(flatA[i]));
            gateSim.StepDomain("sync");
        }
        gateSim.SetInput("load_a_en", 0);

        for (int i = 0; i < flatB.Length; i++)
        {
            gateSim.SetInput("load_b_en", 1);
            gateSim.SetInput("load_b_addr", i);
            gateSim.SetInput("load_b_data", elemShape.NormalizeBits(flatB[i]));
            gateSim.StepDomain("sync");
        }
        gateSim.SetInput("load_b_en", 0);

        gateSim.SetInput("start", 1);
        gateSim.StepDomain("sync");
        gateSim.SetInput("start", 0);

        int gateCycles = 0;
        while (gateSim.GetOutput("done") == 0 && gateCycles < 500)
        {
            gateSim.StepDomain("sync");
            gateCycles++;
        }

        Assert.Equal(dut.ScheduleReport.TotalComputeCycles, gateCycles);
        for (int idx = 0; idx < expected.Length; idx++)
        {
            gateSim.SetInput("read_c_addr", idx);
            Assert.Equal(expected[idx], gateSim.GetOutput("read_c_data"));
        }
    }
}
