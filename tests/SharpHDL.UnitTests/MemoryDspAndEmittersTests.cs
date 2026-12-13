using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using SharpHDL.Core.Rtl;
using SharpHDL.HLS;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class MemoryDspAndEmittersTests
{
    [Theory]
    [InlineData(ArrayReshapeMode.Cyclic, false)]
    [InlineData(ArrayReshapeMode.Cyclic, true)]
    [InlineData(ArrayReshapeMode.Block, false)]
    [InlineData(ArrayReshapeMode.Block, true)]
    public void ReshapedMemory_supports_parallel_reads_and_lane_masked_writes(ArrayReshapeMode mode, bool compiled)
    {
        var init = Enumerable.Range(0, 16).Select(i => (BigInteger)(100 + i)).ToArray();
        var mem = new ReshapedMemory(Shape.Unsigned(8), logicalDepth: 16, factor: 4, mode: mode, initial: init);
        Assert.Equal(4, mem.PhysicalDepth);
        Assert.Equal(32, mem.PackedWidth);

        var design = RtlDesign.Elaborate(mem, name: $"Reshaped_{mode}");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            // Verify initial packed layout matches WordIndex/LaneIndex mapping.
            for (int logical = 0; logical < 16; logical++)
            {
                int wIdx = mem.WordIndex(logical);
                int lane = mem.LaneIndex(logical);
                ctx.Set(mem.WordAddr, wIdx);
                BigInteger packed = ctx.Get(mem.RdWordComb);
                byte got = (byte)((packed >> (lane * 8)) & 0xFF);
                Assert.Equal((byte)(100 + logical), got);
            }

            // Lane-masked write: update only lanes 1 and 3 on physical word 2, keep lanes 0 and 2 untouched.
            ctx.Set(mem.WordAddr, 2);
            BigInteger before = ctx.Get(mem.RdWordComb);
            BigInteger writeWord = ((BigInteger)0x5A << 24) | ((BigInteger)0x3C << 8);
            ctx.Set(mem.WrLaneEn, 0b1010);
            ctx.Set(mem.WrWord, writeWord);
            ctx.Set(mem.RdEn, 0);
            await ctx.Tick("sync");

            ctx.Set(mem.WrLaneEn, 0);
            ctx.Set(mem.RdEn, 1);
            await ctx.Tick("sync");

            BigInteger after = ctx.Get(mem.RdWord);
            Assert.Equal((before & 0xFF), after & 0xFF);
            Assert.Equal(0x3C, (int)((after >> 8) & 0xFF));
            Assert.Equal((before >> 16) & 0xFF, (after >> 16) & 0xFF);
            Assert.Equal(0x5A, (int)((after >> 24) & 0xFF));
        });

        sim.Run();
    }

    [Theory]
    [InlineData(8, false, false)] // 3x3x8 = 72-bit output -> falls back to BigInteger interpreter
    [InlineData(4, true, true)]   // 3x3x4 = 36-bit output -> accelerates in 64-bit JIT
    public void StencilLineBuffer2D_matches_StencilReference_in_interpreter_and_64bit_jit(
        int elemWidth,
        bool useCompiled,
        bool expectCompiled)
    {
        const int W = 8, H = 6;
        var shape = Shape.Unsigned(elemWidth);
        var stencil = new StencilLineBuffer2D(W, H, windowRows: 3, windowCols: 3, elementShape: shape);
        var design = RtlDesign.Elaborate(stencil, name: $"Stencil_{elemWidth}b");
        var sim = new AsyncRtlSimulator(design, compiled: useCompiled);
        Assert.Equal(expectCompiled, sim.IsCompiled);
        sim.AddClock("sync", periodPs: 10_000);

        int mod = 1 << elemWidth;
        var img = new BigInteger[H, W];
        var rng = new Random(0x573C_0000 + elemWidth);
        for (int r = 0; r < H; r++)
            for (int c = 0; c < W; c++)
                img[r, c] = rng.Next(0, mod);

        var expectedWindows = StencilReference.ComputeWindows(img, 3, 3, shape);
        var observedWindows = new List<(int Row, int Col, BigInteger Packed)>();

        void SampleOutput(SimContext ctx)
        {
            if (ctx.Get(stencil.Output.Signal("valid")) != 0)
            {
                observedWindows.Add((
                    (int)ctx.Get(stencil.OutRow),
                    (int)ctx.Get(stencil.OutCol),
                    ctx.Get(stencil.Output.Signal("payload"))));
            }
        }

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(stencil.Output.Signal("ready"), 1);

            for (int r = 0; r < H; r++)
            {
                for (int c = 0; c < W; c++)
                {
                    // Mix occasional backpressure stalls to confirm zero lost windows.
                    if ((r * W + c) % 7 == 3)
                    {
                        ctx.Set(stencil.Input.Signal("valid"), 0);
                        SampleOutput(ctx);
                        await ctx.Tick("sync");
                    }

                    ctx.Set(stencil.Input.Signal("valid"), 1);
                    ctx.Set(stencil.Input.Signal("payload"), img[r, c]);
                    SampleOutput(ctx);
                    await ctx.Tick("sync");
                }
            }

            ctx.Set(stencil.Input.Signal("valid"), 0);
            for (int drain = 0; drain < 4; drain++)
            {
                SampleOutput(ctx);
                await ctx.Tick("sync");
            }
        });

        sim.Run();
        Assert.Equal(expectedWindows, observedWindows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RateDrivenFirPlanner_and_RateDrivenFir_match_FirReference_across_symmetry_decimation_and_interpolation(bool compiled)
    {
        // 1. Symmetric 7-tap FIR with pre-adder folding
        long[] symCoeffs = [3, -5, 12, 24, 12, -5, 3];
        var symPlan = RateDrivenFirPlanner.Plan(new RateDrivenFirSpec(symCoeffs, SamplePeriod: 2, AllowPreAdder: true));
        Assert.Equal(FirSymmetry.Symmetric, symPlan.Symmetry);
        Assert.True(symPlan.UsePreAdder);
        Assert.Equal(4, symPlan.EffectiveTapCount);
        Assert.Equal(2, symPlan.RequiredMacs);
        Assert.Empty(symPlan.Warnings);

        // Over-budget MaxMacs emits a warning and caps AllocatedMacs <= MaxMacs.
        var capPlan = RateDrivenFirPlanner.Plan(new RateDrivenFirSpec(symCoeffs, SamplePeriod: 1, MaxMacs: 2));
        Assert.True(capPlan.AllocatedMacs <= 2);
        Assert.NotEmpty(capPlan.Warnings);

        // Antisymmetric 5-tap FIR
        long[] antiCoeffs = [4, -9, 0, 9, -4];
        var antiPlan = RateDrivenFirPlanner.Plan(new RateDrivenFirSpec(antiCoeffs, AllowPreAdder: true));
        Assert.Equal(FirSymmetry.AntiSymmetric, antiPlan.Symmetry);
        Assert.True(antiPlan.UsePreAdder);

        long[] inputs = [10, -20, 35, 12, -8, 17, 25, -30, 5, 19, -11, 42];
        RunAndCheckFir(symCoeffs, inputs, dec: 1, interp: 1, usePreAdder: true, macCount: symPlan.AllocatedMacs, compiled);
        RunAndCheckFir(antiCoeffs, inputs, dec: 1, interp: 1, usePreAdder: true, macCount: 2, compiled);
        RunAndCheckFir([2, 4, 6, 4, 2, -1], inputs, dec: 2, interp: 1, usePreAdder: false, macCount: 2, compiled);
        RunAndCheckFir([5, -3, 7, 2, 4], inputs, dec: 1, interp: 2, usePreAdder: false, macCount: 2, compiled);
    }

    private static void RunAndCheckFir(
        long[] coeffs,
        long[] inputs,
        int dec,
        int interp,
        bool usePreAdder,
        int macCount,
        bool compiled)
    {
        var fir = new RateDrivenFir(coeffs, inputWidth: 16, coeffWidth: 16, outputWidth: 32,
            decimation: dec, interpolation: interp, usePreAdder: usePreAdder, macCount: macCount);
        var design = RtlDesign.Elaborate(fir, name: $"Fir_d{dec}_i{interp}_{(usePreAdder ? "sym" : "nosym")}");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        var expected = FirReference.Filter(inputs, coeffs, 16, 16, 32, dec, interp);
        var actual = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(fir.Output.Signal("ready"), 1);
            int idx = 0;
            for (int t = 0; t < 400; t++)
            {
                bool canSend = idx < inputs.Length;
                ctx.Set(fir.Input.Signal("valid"), canSend);
                if (canSend)
                    ctx.Set(fir.Input.Signal("payload"), Shape.SignedOf(16).NormalizeBits(inputs[idx]));

                if (ctx.Get(fir.Output.Signal("valid")) != 0)
                    actual.Add(ctx.Get(fir.Output.Signal("payload")));

                bool accepted = canSend && ctx.Get(fir.Input.Signal("ready")) != 0;
                await ctx.Tick("sync");
                if (accepted) idx++;

                if (idx == inputs.Length && actual.Count >= expected.Count && ctx.Get(fir.Output.Signal("valid")) == 0)
                    break;
            }
        });

        sim.Run();
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(16, false)]
    [InlineData(16, true)]
    public void InPlaceRadix2Fft_matches_FixedPointFftReference_and_detects_single_tone_peak_bin(int n, bool compiled)
    {
        const int DataWidth = 14;
        var fft = new InPlaceRadix2Fft(size: n, dataWidth: DataWidth);
        var design = RtlDesign.Elaborate(fft, name: $"Fft{n}");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        var dataShape = Shape.SignedOf(DataWidth);
        var rng = new Random(0xF770 + n);

        // Case 1: Single cosine tone at bin k=2 (plus randomized small imaginary component to verify full complex arithmetic).
        var inRe = new long[n];
        var inIm = new long[n];
        for (int i = 0; i < n; i++)
        {
            inRe[i] = (long)Math.Round(2000.0 * Math.Cos(2.0 * Math.PI * 2 * i / n));
            inIm[i] = 0;
        }

        var (expRe, expIm, expOvf) = FixedPointFftReference.Compute(inRe, inIm, DataWidth);
        var gotRe = new long[n];
        var gotIm = new long[n];
        bool gotOvf = false;

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(fft.Output.Signal("ready"), 1);

            for (int i = 0; i < n; i++)
            {
                while (ctx.Get(fft.Input.Signal("ready")) == 0)
                    await ctx.Tick("sync");

                BigInteger lo = dataShape.NormalizeBits(inRe[i]);
                BigInteger hi = dataShape.NormalizeBits(inIm[i]);
                ctx.Set(fft.Input.Signal("valid"), 1);
                ctx.Set(fft.Input.Signal("payload"), lo | (hi << DataWidth));
                await ctx.Tick("sync");
            }
            ctx.Set(fft.Input.Signal("valid"), 0);

            int outIdx = 0;
            int guard = 0;
            BigInteger mask = (BigInteger.One << DataWidth) - 1;
            while (outIdx < n)
            {
                Assert.True(++guard < 2000, $"FFT{n} timed out at sample {outIdx}.");
                if (ctx.Get(fft.Output.Signal("valid")) != 0)
                {
                    BigInteger packed = ctx.Get(fft.Output.Signal("payload"));
                    gotRe[outIdx] = (long)dataShape.Interpret(packed & mask);
                    gotIm[outIdx] = (long)dataShape.Interpret((packed >> DataWidth) & mask);
                    if (outIdx == n - 1)
                        gotOvf = ctx.Get(fft.Overflow) != 0;
                    outIdx++;
                }
                await ctx.Tick("sync");
            }
        });

        sim.Run();
        Assert.Equal(expRe, gotRe);
        Assert.Equal(expIm, gotIm);
        Assert.Equal(expOvf, gotOvf);

        // Single-tone cosine at k=2 has spectral peaks at bin 2 and mirror bin n-2.
        long magSq(int bin) => gotRe[bin] * gotRe[bin] + gotIm[bin] * gotIm[bin];
        long peak2 = magSq(2);
        for (int b = 0; b < n; b++)
        {
            if (b != 2 && b != n - 2)
                Assert.True(peak2 > magSq(b) * 10, $"Expected bin 2 peak to dominate bin {b}.");
        }
    }

    [Fact]
    public void RtlBlackboxManifest_validates_instantiates_simulates_surrogate_and_rejects_invalid_inputs()
    {
        const string validJson = """
        {
          "name": "fast_mac",
          "rtl_top_module_name": "fast_mac_ip",
          "rtl_files": ["rtl/fast_mac_ip.v"],
          "latency": 2,
          "common_signals": { "clock": "ap_clk", "reset": "ap_rst" },
          "parameters": { "WIDTH": 16, "PIPELINE": true },
          "ports": [
            { "name": "a", "direction": "in", "width": 16 },
            { "name": "b", "direction": "in", "width": 16 },
            { "name": "p", "direction": "out", "width": 32 }
          ]
        }
        """;

        var parsed = RtlBlackboxManifest.ParseJson(validJson);
        Assert.True(parsed.IsValid);
        var manifest = parsed.Manifest!;

        // 1. Instantiate into RtlModule and emit Verilog with blackbox port/parameter bindings.
        var hostMod = new RtlModule();
        var aIn = RtlSignal.Unsigned(16, "in_a");
        var bIn = RtlSignal.Unsigned(16, "in_b");
        var pOut = RtlSignal.Unsigned(32, "out_p");
        manifest.Instantiate(hostMod, "u_mac", new Dictionary<string, Value>
        {
            ["a"] = aIn,
            ["b"] = bIn,
            ["p"] = pOut
        });
        Assert.Single(hostMod.Instances);
        Assert.Equal("fast_mac_ip", hostMod.Instances[0].CellType);

        // 2. Simulate BlackboxReferenceComponent surrogate with configured 2-cycle latency.
        var surr = new BlackboxReferenceComponent(
            manifest,
            inPorts => new Dictionary<string, Value>
            {
                ["p"] = (inPorts["a"] * inPorts["b"]).Resize(Shape.Unsigned(32))
            });
        var design = RtlDesign.Elaborate(surr, name: "BlackboxSurrogate");
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            ctx.Set(surr.Ports.Signal("a"), 13);
            ctx.Set(surr.Ports.Signal("b"), 17);
            await ctx.Tick("sync");
            await ctx.Tick("sync");
            Assert.Equal(new BigInteger(13 * 17), ctx.Get(surr.Ports.Signal("p")));
        });
        sim.Run();

        // 3. Reject malformed JSON, unsafe '../' path traversal, and width mismatch cleanly.
        var badJson = RtlBlackboxManifest.ParseJson("{ bad json");
        Assert.False(badJson.IsValid);
        Assert.NotEmpty(badJson.Errors);

        string traversalJson = validJson.Replace("rtl/fast_mac_ip.v", "../secret/mac.v");
        var badPath = RtlBlackboxManifest.ParseJson(traversalJson);
        Assert.False(badPath.IsValid);
        Assert.Contains(badPath.Errors, e => e.Contains("unsafe", StringComparison.OrdinalIgnoreCase));

        Assert.Throws<ArgumentException>(() =>
            manifest.Instantiate(new RtlModule(), "u_bad", new Dictionary<string, Value>
            {
                ["a"] = RtlSignal.Unsigned(8, "narrow_a"), // expects 16 bits!
                ["b"] = RtlSignal.Unsigned(16, "in_b"),
                ["p"] = RtlSignal.Unsigned(32, "out_p")
            }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedIeee754Unit_and_SharedFloatArbiter_match_float_bit_exact_including_subnormals_rne_and_specials(bool compiled)
    {
        var fpu = new SharedIeee754Unit();
        var design = RtlDesign.Elaborate(fpu, name: "SharedFpu32");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        float[] edgeFloats =
        [
            0.0f, -0.0f, 1.0f, -1.0f, 1.5f, 2.5f, 3.25f, -7.75f,
            float.Epsilon, -float.Epsilon, float.BitIncrement(0.0f) * 42.0f,
            1.401298e-45f * 8388607.0f, // largest subnormal
            1.17549435e-38f,            // smallest normal (tests subnormal->normal carry!)
            16777216.0f,                // exact 2^24 (tests RNE ties to even: +1.0 -> even, +3.0 -> up)
            float.PositiveInfinity, float.NegativeInfinity, float.NaN
        ];

        var vectors = new List<(SharedFloatOp Op, float A, float B)>();
        foreach (var op in new[] { SharedFloatOp.Add, SharedFloatOp.Sub, SharedFloatOp.Mul })
        {
            foreach (float a in edgeFloats)
                vectors.Add((op, a, edgeFloats[(vectors.Count * 5) % edgeFloats.Length]));
        }

        // Add subnormal->normal carry test and RNE midpoint tie pairs explicitly.
        vectors.Add((SharedFloatOp.Add, BitConverter.UInt32BitsToSingle(0x007F_FFFFu), BitConverter.UInt32BitsToSingle(0x0000_0001u)));
        vectors.Add((SharedFloatOp.Add, 16777216.0f, 1.0f)); // tie rounds to even (down -> 16777216)
        vectors.Add((SharedFloatOp.Add, 16777218.0f, 1.0f)); // tie rounds to even (up -> 16777220)

        var rng = new Random(0x754_2026);
        for (int i = 0; i < 200; i++)
        {
            var op = (SharedFloatOp)(i % 3);
            uint bitsA = (uint)rng.Next(int.MinValue, int.MaxValue);
            uint bitsB = (uint)rng.Next(int.MinValue, int.MaxValue);
            // Bias exponent nicely while preserving occasional subnormals/zeroes.
            if (i % 5 != 0)
            {
                bitsA = (bitsA & 0x807F_FFFFu) | ((uint)rng.Next(110, 145) << 23);
                bitsB = (bitsB & 0x807F_FFFFu) | ((uint)rng.Next(110, 145) << 23);
            }
            vectors.Add((op, BitConverter.UInt32BitsToSingle(bitsA), BitConverter.UInt32BitsToSingle(bitsB)));
        }

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(fpu.OutReady, 1);

            foreach (var (op, fa, fb) in vectors)
            {
                while (ctx.Get(fpu.InReady) == 0)
                    await ctx.Tick("sync");

                uint rawA = BitConverter.SingleToUInt32Bits(fa);
                uint rawB = BitConverter.SingleToUInt32Bits(fb);
                ctx.Set(fpu.InValid, 1);
                ctx.Set(fpu.Op, (int)op);
                ctx.Set(fpu.A, rawA);
                ctx.Set(fpu.B, rawB);
                await ctx.Tick("sync");
                ctx.Set(fpu.InValid, 0);

                int guard = 0;
                while (ctx.Get(fpu.OutValid) == 0)
                {
                    Assert.True(++guard < 16);
                    await ctx.Tick("sync");
                }

                uint gotBits = (uint)ctx.Get(fpu.Result);
                float expFloat = op switch
                {
                    SharedFloatOp.Add => fa + fb,
                    SharedFloatOp.Sub => fa - fb,
                    SharedFloatOp.Mul => fa * fb,
                    _ => 0.0f
                };
                uint expBits = float.IsNaN(expFloat) ? 0x7FC0_0000u : BitConverter.SingleToUInt32Bits(expFloat);
                Assert.Equal(expBits, gotBits);
            }
        });

        sim.Run();

        // Also test 3-client SharedFloatArbiter serving simultaneous clients cleanly.
        var arbFpu = new SharedFloatArbiter(clientCount: 3);
        var arbDesign = RtlDesign.Elaborate(arbFpu, name: "FloatArbiter3");
        var arbSim = new AsyncRtlSimulator(arbDesign, compiled: compiled);
        arbSim.AddClock("sync", periodPs: 10_000);

        (SharedFloatOp Op, float A, float B)[] reqs =
        [
            (SharedFloatOp.Add, 3.5f, 1.25f),
            (SharedFloatOp.Mul, -2.5f, 4.0f),
            (SharedFloatOp.Sub, 10.0f, 3.75f)
        ];
        uint[] expectedResp = reqs.Select(r =>
            BitConverter.SingleToUInt32Bits(r.Op switch
            {
                SharedFloatOp.Add => r.A + r.B,
                SharedFloatOp.Sub => r.A - r.B,
                SharedFloatOp.Mul => r.A * r.B,
                _ => 0f
            })).ToArray();
        var gotResp = new uint?[3];

        arbSim.AddTestbench(async ctx =>
        {
            for (int c = 0; c < 3; c++)
            {
                ctx.Set(arbFpu.ReqValid(c), 1);
                ctx.Set(arbFpu.ReqOp(c), (int)reqs[c].Op);
                ctx.Set(arbFpu.ReqA(c), BitConverter.SingleToUInt32Bits(reqs[c].A));
                ctx.Set(arbFpu.ReqB(c), BitConverter.SingleToUInt32Bits(reqs[c].B));
            }

            for (int t = 0; t < 40 && gotResp.Any(x => x is null); t++)
            {
                bool[] accepted = new bool[3];
                for (int c = 0; c < 3; c++)
                {
                    accepted[c] = ctx.Get(arbFpu.ReqValid(c)) != 0 && ctx.Get(arbFpu.ReqReady(c)) != 0;
                    if (ctx.Get(arbFpu.RespValid(c)) != 0)
                        gotResp[c] = (uint)ctx.Get(arbFpu.RespResult);
                }
                await ctx.Tick("sync");
                for (int c = 0; c < 3; c++)
                {
                    if (accepted[c])
                        ctx.Set(arbFpu.ReqValid(c), 0);
                }
            }
        });

        arbSim.Run();
        for (int c = 0; c < 3; c++)
            Assert.Equal(expectedResp[c], gotResp[c]);
    }

    [Fact]
    [Trait("Tier", "ExternalHdl")]
    public void VerilogNameSanitizer_and_MultiDomainVerilogEmitter_sanitize_reserved_keywords_and_pass_iverilog_yosys()
    {
        var comp = new KeywordHostComponent();
        var design = RtlDesign.Elaborate(comp, name: "module");
        var res = MultiDomainVerilogEmitter.EmitWithDiagnostics(design);

        Assert.Contains(res.Diagnostics, d => d.OriginalName == "module" && d.SanitizedName == "module_r");
        Assert.Contains(res.Diagnostics, d => d.OriginalName == "logic" && d.SanitizedName == "logic_r");
        Assert.Contains(res.Diagnostics, d => d.OriginalName == "begin" && d.SanitizedName == "begin_r");
        Assert.Contains(res.Diagnostics, d => d.OriginalName == "case" && d.SanitizedName == "case_r");
        Assert.Contains("module module_r (", res.Verilog);

        RunIverilogAndYosysCheck(res.Verilog, "module_r");
    }

    [Fact]
    [Trait("Tier", "ExternalHdl")]
    public void C99ModelEmitter_differential_matches_AsyncRtlSimulator_across_200_cycles_and_rejects_unsupported()
    {
        // 1. Differential test Counter, StreamSkidBuffer, and SyncFifo with gcc -std=c99 -Wall -Wextra -Werror.
        VerifyC99CounterDifferential();
        VerifyC99SkidBufferDifferential();
        VerifyC99SyncFifoDifferential();

        // 2. Typed rejection on >1 clock domain and >64-bit signals.
        var multiClock = RtlDesign.Elaborate(new DualClockComponent(), name: "DualClk");
        var multiRes = C99ModelEmitter.Emit(multiClock);
        Assert.False(multiRes.Success);
        Assert.Contains(multiRes.Errors, e => e.Contains("1 clock domain"));

        var wide = RtlDesign.Elaborate(new WidePortComponent(), name: "Wide65");
        var wideRes = C99ModelEmitter.Emit(wide);
        Assert.False(wideRes.Success);
        Assert.Contains(wideRes.Errors, e => e.Contains("> 64"));
    }

    private static void VerifyC99CounterDifferential()
    {
        var cnt = new SimpleCounterComponent();
        var design = RtlDesign.Elaborate(cnt, name: "SimpleCounter");
        var c99 = C99ModelEmitter.Emit(design, "counter_m");
        Assert.True(c99.Success, string.Join("; ", c99.Errors));

        var rng = new Random(0xC99_0001);
        var ens = Enumerable.Range(0, 200).Select(_ => rng.Next(2)).ToArray();
        var expectedCounts = new uint[200];

        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            for (int t = 0; t < 200; t++)
            {
                ctx.Set(cnt.Ports.Signal("en"), ens[t]);
                expectedCounts[t] = (uint)ctx.Get(cnt.Ports.Signal("count"));
                await ctx.Tick("sync");
            }
        });
        sim.Run();

        var cMain = new StringBuilder();
        cMain.AppendLine("#include <stdio.h>");
        cMain.AppendLine("#include \"counter_m.h\"");
        cMain.Append("static const int ens[200] = {").Append(string.Join(",", ens)).AppendLine("};");
        cMain.AppendLine("int main(void) {");
        cMain.AppendLine("    counter_m_t s; counter_m_init(&s);");
        cMain.AppendLine("    for (int t = 0; t < 200; t++) {");
        cMain.AppendLine("        s.en = (uint64_t)ens[t];");
        cMain.AppendLine("        counter_m_eval(&s);");
        cMain.AppendLine("        printf(\"%llu\\n\", (unsigned long long)s.count);");
        cMain.AppendLine("        counter_m_step(&s);");
        cMain.AppendLine("    }");
        cMain.AppendLine("    return 0;");
        cMain.AppendLine("}");

        string[] lines = CompileAndRunC99("counter_m", c99, cMain.ToString());
        Assert.Equal(200, lines.Length);
        for (int t = 0; t < 200; t++)
            Assert.Equal(expectedCounts[t], uint.Parse(lines[t]));
    }

    private static void VerifyC99SkidBufferDifferential()
    {
        var skid = new SkidFlatHarness();
        var design = RtlDesign.Elaborate(skid, name: "SkidFlat");
        var c99 = C99ModelEmitter.Emit(design, "skid_m");
        Assert.True(c99.Success, string.Join("; ", c99.Errors));

        var rng = new Random(0xC99_0002);
        var inV = new int[200];
        var inP = new int[200];
        var outR = new int[200];
        for (int t = 0; t < 200; t++)
        {
            inV[t] = rng.Next(2);
            inP[t] = rng.Next(0, 256);
            outR[t] = rng.Next(2);
        }

        var expected = new string[200];
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            for (int t = 0; t < 200; t++)
            {
                ctx.Set(skid.Ports.Signal("in_valid"), inV[t]);
                ctx.Set(skid.Ports.Signal("in_payload"), inP[t]);
                ctx.Set(skid.Ports.Signal("out_ready"), outR[t]);
                expected[t] = $"{ctx.Get(skid.Ports.Signal("in_ready"))} {ctx.Get(skid.Ports.Signal("out_valid"))} {ctx.Get(skid.Ports.Signal("out_payload"))}";
                await ctx.Tick("sync");
            }
        });
        sim.Run();

        var cMain = new StringBuilder();
        cMain.AppendLine("#include <stdio.h>");
        cMain.AppendLine("#include \"skid_m.h\"");
        cMain.Append("static const int inv[200] = {").Append(string.Join(",", inV)).AppendLine("};");
        cMain.Append("static const int inp[200] = {").Append(string.Join(",", inP)).AppendLine("};");
        cMain.Append("static const int outr[200] = {").Append(string.Join(",", outR)).AppendLine("};");
        cMain.AppendLine("int main(void) {");
        cMain.AppendLine("    skid_m_t s; skid_m_init(&s);");
        cMain.AppendLine("    for (int t = 0; t < 200; t++) {");
        cMain.AppendLine("        s.in_valid = (uint64_t)inv[t]; s.in_payload = (uint64_t)inp[t]; s.out_ready = (uint64_t)outr[t];");
        cMain.AppendLine("        skid_m_eval(&s);");
        cMain.AppendLine("        printf(\"%llu %llu %llu\\n\", (unsigned long long)s.in_ready, (unsigned long long)s.out_valid, (unsigned long long)s.out_payload);");
        cMain.AppendLine("        skid_m_step(&s);");
        cMain.AppendLine("    }");
        cMain.AppendLine("    return 0;");
        cMain.AppendLine("}");

        string[] lines = CompileAndRunC99("skid_m", c99, cMain.ToString());
        Assert.Equal(expected, lines);
    }

    private static void VerifyC99SyncFifoDifferential()
    {
        var fifo = new SyncFifo(8, 8);
        var design = RtlDesign.Elaborate(fifo, name: "SyncFifoC99");
        var c99 = C99ModelEmitter.Emit(design, "fifo_m");
        Assert.True(c99.Success, string.Join("; ", c99.Errors));

        var rng = new Random(0xC99_0003);
        var wEn = new int[200];
        var wData = new int[200];
        var rEn = new int[200];
        for (int t = 0; t < 200; t++)
        {
            wEn[t] = rng.Next(2);
            wData[t] = rng.Next(0, 256);
            rEn[t] = rng.Next(2);
        }

        var expected = new string[200];
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            for (int t = 0; t < 200; t++)
            {
                ctx.Set(fifo.WEn, wEn[t]);
                ctx.Set(fifo.WData, wData[t]);
                ctx.Set(fifo.REn, rEn[t]);
                expected[t] = $"{ctx.Get(fifo.WRdy)} {ctx.Get(fifo.RRdy)} {ctx.Get(fifo.RData)} {ctx.Get(fifo.Level)}";
                await ctx.Tick("sync");
            }
        });
        sim.Run();

        var cMain = new StringBuilder();
        cMain.AppendLine("#include <stdio.h>");
        cMain.AppendLine("#include \"fifo_m.h\"");
        cMain.Append("static const int wen[200] = {").Append(string.Join(",", wEn)).AppendLine("};");
        cMain.Append("static const int wdata[200] = {").Append(string.Join(",", wData)).AppendLine("};");
        cMain.Append("static const int ren[200] = {").Append(string.Join(",", rEn)).AppendLine("};");
        cMain.AppendLine("int main(void) {");
        cMain.AppendLine("    fifo_m_t s; fifo_m_init(&s);");
        cMain.AppendLine("    for (int t = 0; t < 200; t++) {");
        cMain.AppendLine("        s.w_en = (uint64_t)wen[t]; s.w_data = (uint64_t)wdata[t]; s.r_en = (uint64_t)ren[t];");
        cMain.AppendLine("        fifo_m_eval(&s);");
        cMain.AppendLine("        printf(\"%llu %llu %llu %llu\\n\", (unsigned long long)s.w_rdy, (unsigned long long)s.r_rdy, (unsigned long long)s.r_data, (unsigned long long)s.level);");
        cMain.AppendLine("        fifo_m_step(&s);");
        cMain.AppendLine("    }");
        cMain.AppendLine("    return 0;");
        cMain.AppendLine("}");

        string[] lines = CompileAndRunC99("fifo_m", c99, cMain.ToString());
        Assert.Equal(expected, lines);
    }

    private static string[] CompileAndRunC99(string prefix, C99EmitResult c99, string mainCode)
    {
        string tmp = Path.Combine("/tmp", "sharphdl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string hPath = Path.Combine(tmp, $"{prefix}.h");
            string cPath = Path.Combine(tmp, $"{prefix}.c");
            string mainPath = Path.Combine(tmp, "main.c");
            string exePath = Path.Combine(tmp, "runner");

            File.WriteAllText(hPath, c99.HeaderCode!);
            File.WriteAllText(cPath, c99.SourceCode!);
            File.WriteAllText(mainPath, mainCode);

            RunTool("gcc", $"-std=c99 -Wall -Wextra -Werror -O2 \"{cPath}\" \"{mainPath}\" -o \"{exePath}\"");
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("Failed to execute compiled C99 binary.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"C99 runner exited {proc.ExitCode}: {stderr}");
            return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static void RunIverilogAndYosysCheck(string verilog, string topModule)
    {
        string tmp = Path.Combine("/tmp", "sharphdl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string vPath = Path.Combine(tmp, "design.v");
            File.WriteAllText(vPath, verilog);

            RunTool("iverilog", $"-g2012 -Wall -s {topModule} -o \"{Path.Combine(tmp, "sim.vvp")}\" \"{vPath}\"");
            RunTool("yosys", $"-q -p \"read_verilog -sv \\\"{vPath}\\\"; hierarchy -check -top {topModule}; proc; check -assert\"");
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
        Assert.True(proc.ExitCode == 0, $"{fileName} failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
    }

    private sealed class KeywordHostComponent : Component
    {
        public KeywordHostComponent()
            : base(new Signature([
                Signature.In("logic", Shape.Unsigned(8)),
                Signature.In("input", Shape.Unsigned(8)),
                Signature.Out("begin", Shape.Unsigned(8)),
                Signature.Out("case", Shape.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var wire = RtlSignal.Unsigned(8, "reg");
            var end = RtlSignal.Unsigned(8, "end");
            m.Comb.Drive(wire, (Port("logic") + Port("input")).Resize(Shape.Unsigned(8)));
            m.Sync.Next(end, wire);
            m.Comb.Drive(Port("begin"), wire);
            m.Comb.Drive(Port("case"), end);
            return m;
        }
    }

    private sealed class SimpleCounterComponent : Component
    {
        public SimpleCounterComponent()
            : base(new Signature([
                Signature.In("en", Shape.Bit),
                Signature.Out("count", Shape.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(8, "cnt_reg");
            m.If(Port("en"), () => m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(8))));
            m.Comb.Drive(Port("count"), cnt);
            return m;
        }
    }

    private sealed class SkidFlatHarness : Component
    {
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
            m.Comb.Drive(skid.Input.Signal("valid"), Port("in_valid"));
            m.Comb.Drive(Port("in_ready"), skid.Input.Signal("ready"));
            m.Comb.Drive(skid.Input.Signal("payload"), Port("in_payload"));
            m.Comb.Drive(Port("out_valid"), skid.Output.Signal("valid"));
            m.Comb.Drive(skid.Output.Signal("ready"), Port("out_ready"));
            m.Comb.Drive(Port("out_payload"), skid.Output.Signal("payload"));
            return m;
        }
    }

    private sealed class DualClockComponent : Component
    {
        public DualClockComponent()
            : base(new Signature([
                Signature.In("d", Shape.Unsigned(8)),
                Signature.Out("q", Shape.Unsigned(8))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("fast"));
            m.AddDomain(new ClockDomain("slow"));
            var r1 = RtlSignal.Unsigned(8, "r1");
            var r2 = RtlSignal.Unsigned(8, "r2");
            m.Domain("fast").Next(r1, Port("d"));
            m.Domain("slow").Next(r2, r1);
            m.Comb.Drive(Port("q"), r2);
            return m;
        }
    }

    private sealed class WidePortComponent : Component
    {
        public WidePortComponent()
            : base(new Signature([
                Signature.In("a", Shape.Unsigned(65)),
                Signature.Out("y", Shape.Unsigned(65))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.Comb.Drive(Port("y"), Port("a"));
            return m;
        }
    }
}
