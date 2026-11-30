using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpHDL.Core.Rtl;
using SharpHDL.Generators;
using SharpHDL.HLS;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;
using Xunit;
using Xunit.Abstractions;

namespace SharpHDL.UnitTests;

// Real [RtlUnion] tagged ADT generated live by SharpHDL.Generators at compile time!
[RtlUnion]
[RtlVariant("Nop")]
[RtlVariant("LoadImm", 16)]
[RtlVariant("AddReg", 8)]
[RtlVariant("Branch", 12, Signed = true)]
public partial class CpuCommandUnion;

public sealed class FiveLeapsTests(ITestOutputHelper output)
{
    private const string VeloFormalBin = "/tmp/veloformal/target/release/veloformal";
    private const string OssCadBin = "/tmp/oss-cad/oss-cad-suite/bin";

    // =========================================================================
    // LEAP 1: Phantom Clock Domains, [RtlUnion] Tagged ADTs & Roslyn Analyzer
    // =========================================================================

    [Fact]
    public void Leap1_PhantomTypedClockDomains_PreventCrossDomainMixing_AndCrossSafelyViaSynchronizer()
    {
        // 1. Verify safe cross-domain design using DomainSignal<FastDomain> -> FFSynchronizer -> DomainSignal<SlowDomain>.
        var design = RtlDesign.Elaborate(new PhantomCdcDemo(), name: "PhantomCdcDemo");
        var verilog = MultiDomainVerilogEmitter.Emit(design);
        Assert.Contains("module PhantomCdcDemo", verilog);
        Assert.Contains("fast_clk", verilog);
        Assert.Contains("slow_clk", verilog);

        // Simulate multi-clock crossing through FFSynchronizer in 64-bit JIT.
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("fast", periodPs: 10_000);
        sim.AddClock("slow", periodPs: 26_000);
        var fastDone = design.Top.Ports.Single(p => p.Signal.Name == "fast_pulse").Signal;
        var slowSeen = design.Top.Ports.Single(p => p.Signal.Name == "slow_seen").Signal;

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(fastDone, true);
            await ctx.Tick("slow", 4);
            Assert.Equal(1, ctx.Get(slowSeen));
        });
        sim.Run();

        // 2. Prove that mixing FastDomain and SlowDomain directly is a C# COMPILE-TIME type error (like RHDL)!
        const string badCdcSource = """
            using SharpHDL.Core.Rtl;
            public sealed class BadCdc
            {
                public void Build(RtlModule m)
                {
                    var fastSig = DomainSignal<FastDomain>.Unsigned(8, "fast_x");
                    var slowSig = DomainSignal<SlowDomain>.Unsigned(8, "slow_y");
                    m.TypedDomain<SlowDomain>().Next(slowSig, fastSig);
                }
            }
            """;
        var comp = CreateCompilation(badCdcSource);
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.Contains(errors, e => e.Id == "CS1503"); // Cannot convert DomainSignal<FastDomain> to DomainValue<SlowDomain>
    }

    [Fact]
    public void Leap1_RtlUnion_GeneratesTaggedAdt_ExhaustiveMatch_AndWaveformFilter()
    {
        Assert.Equal(2, CpuCommandUnion.TagWidth);
        Assert.Equal(16, CpuCommandUnion.PayloadWidth);
        Assert.Equal(18, CpuCommandUnion.TotalWidth);

        string filter = CpuCommandUnion.EmitWaveformEnumFilter();
        Assert.Contains("00 Nop", filter);
        Assert.Contains("01 LoadImm", filter);
        Assert.Contains("10 AddReg", filter);
        Assert.Contains("11 Branch", filter);

        // Wire a combinational decoder using compile-time exhaustive CpuCommandUnion.Match(...) and simulate!
        var cmdIn = new RtlSignal(CpuCommandUnion.Shape, "cmd_in");
        var decodedOut = RtlSignal.Unsigned(16, "decoded_out");
        var isImmOut = RtlSignal.Bit("is_imm");

        var mod = new UnionDecoderComponent(cmdIn, decodedOut, isImmOut);
        var design = RtlDesign.Elaborate(mod, ports: [cmdIn, decodedOut, isImmOut], name: "UnionDecoder");
        var sim = new AsyncRtlSimulator(design, compiled: true);

        // Nop (tag = 0) -> 0
        sim.Set(cmdIn, 0);
        Assert.Equal(0, sim.Get(decodedOut));
        Assert.Equal(0, sim.Get(isImmOut));

        // LoadImm(0x1234) -> tag 1 in bits [1:0], payload 0x1234 in bits [17:2]
        sim.Set(cmdIn, (0x1234 << 2) | 1);
        Assert.Equal(0x1234, sim.Get(decodedOut));
        Assert.Equal(1, sim.Get(isImmOut));

        // AddReg(0x2A) -> tag 2 -> 0x100 + 0x2A = 0x12A
        sim.Set(cmdIn, (0x2A << 2) | 2);
        Assert.Equal(0x12A, sim.Get(decodedOut));
        Assert.Equal(0, sim.Get(isImmOut));
    }

    [Fact]
    public async Task Leap1_RoslynStaticAnalyzer_ReportsCdcWidthAndMultiDriverDiagnostics()
    {
        const string source = """
            using SharpHDL.Core.Rtl;
            public sealed class BuggyModule
            {
                [ClockDomain("fast")]
                private readonly RtlSignal fastReg = RtlSignal.Unsigned(16, "fast_reg");

                [ClockDomain("slow")]
                private readonly RtlSignal slowReg = RtlSignal.Unsigned(8, "slow_reg");

                public void Build(RtlModule m)
                {
                    var narrow = RtlSignal.Unsigned(8, "narrow");
                    var wide = RtlSignal.Unsigned(16, "wide");
                    var multi = RtlSignal.Unsigned(8, "multi");

                    // SHDL101: reading [ClockDomain("fast")] signal in slow domain!
                    m.Domain("slow").Next(slowReg, fastReg.Resize(Shape.Unsigned(8)));

                    // SHDL102: assigning 16-bit signal to 8-bit target without Resize!
                    m.Comb.Drive(narrow, wide);

                    // Clean when Resize is used (no SHDL102):
                    m.Sync.Next(slowReg, wide.Resize(Shape.Unsigned(8)));

                    // SHDL103: same signal driven in both comb and sync!
                    m.Comb.Drive(multi, narrow);
                    m.Sync.Next(multi, narrow);
                }
            }
            """;

        var comp = CreateCompilation(source);
        var withAnalyzers = comp.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new RtlStaticAnalyzer()));
        var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync();

        Assert.Contains(diags, d => d.Id == "SHDL101"); // Cross-domain mixing (fastReg in slow + slowReg in sync)
        Assert.Contains(diags, d => d.Id == "SHDL102"); // Silent 16 -> 8 truncation
        Assert.Contains(diags, d => d.Id == "SHDL103"); // Multi-domain driver on `multi`
    }

    // =========================================================================
    // LEAP 2: Certifying Hardware Compilation (Dafny Witness + VeloFormal Equiv)
    // =========================================================================

    [Fact]
    public async Task Leap2_CertifyingBuildRunner_ProvesPipelinedEquivalence_AndPublishesHashedBundle()
    {
        if (!File.Exists(VeloFormalBin)) return;

        // Compile a 3-input expression at retimed latency L=4 (extra cut beyond op depth 2).
        Expression<Func<uint, uint, uint, uint>> expr = (a, b, c) => (a * b) + c;
        var pair = CilToRtlBridge.CompileExpression(
            expr,
            new Dictionary<string, int> { ["a"] = 8, ["b"] = 8, ["c"] = 16 },
            resultWidth: 16,
            minLatency: 4);

        Assert.NotNull(pair.Witness);
        Assert.True(pair.Witness!.IsValid);
        Assert.Equal(2, pair.Witness.OperatorDepth);
        Assert.Equal(4, pair.Witness.TotalLatency);

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-certify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string goldV = Path.Combine(workDir, "gold.v");
            string gateV = Path.Combine(workDir, "gate.v");
            string witnessJson = Path.Combine(workDir, "retiming-witness.json");
            File.WriteAllText(goldV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.GoldReference, name: "MacGold")));
            File.WriteAllText(gateV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.PipelinedImplementation, name: "MacGate")));
            File.WriteAllText(witnessJson, JsonSerializer.Serialize(pair.Witness));

            // 1. Positive certification: Dafny witness + live veloformal equiv -> EQUIVALENT + hashed bundle!
            string evOk = Path.Combine(workDir, "cert-ok");
            var res = await CertifyingBuildRunner.RunAsync(new CertifyEquivRequest(
                GoldRtlPath: goldV,
                GateRtlPath: gateV,
                LatencyGold: pair.LatencyCycles,
                EvidenceDirectory: evOk,
                GoldTopModule: "MacGold",
                GateTopModule: "MacGate",
                Depth: 12,
                Engine: "kind",
                RetimingWitnessJsonPath: witnessJson,
                VeloFormalExecutablePath: VeloFormalBin));

            Assert.Equal(CampaignStatus.Success, res.Campaign.Status);
            Assert.True(res.Equivalent);
            Assert.True(res.WitnessValid);
            Assert.NotNull(res.GoldSha256);
            Assert.NotNull(res.GateSha256);
            Assert.NotNull(res.BundlePath);
            Assert.True(File.Exists(res.BundlePath));
            output.WriteLine($"Certified L={res.LatencyGold} EQUIVALENT: gold={res.GoldSha256![..12]}, gate={res.GateSha256![..12]}");

            // 2. Negative certification: corrupt gate RTL -> must FAIL, never publish bundle, and emit counterexample VCD!
            string badGateV = Path.Combine(workDir, "bad_gate.v");
            File.WriteAllText(badGateV, File.ReadAllText(gateV).Replace("+", "^", StringComparison.Ordinal));
            string evBad = Path.Combine(workDir, "cert-bad");
            var badRes = await CertifyingBuildRunner.RunAsync(new CertifyEquivRequest(
                GoldRtlPath: goldV,
                GateRtlPath: badGateV,
                LatencyGold: pair.LatencyCycles,
                EvidenceDirectory: evBad,
                GoldTopModule: "MacGold",
                GateTopModule: "MacGate",
                Depth: 10,
                Engine: "kind",
                VeloFormalExecutablePath: VeloFormalBin));

            Assert.NotEqual(CampaignStatus.Success, badRes.Campaign.Status);
            Assert.False(badRes.Equivalent);
            Assert.Null(badRes.BundlePath);
            Assert.False(File.Exists(Path.Combine(evBad, "certification-bundle.json")));
            Assert.NotNull(badRes.CounterexampleVcdPath);
            Assert.True(File.Exists(badRes.CounterexampleVcdPath));

            // Feed the real counterexample VCD into Leap 5's FormalCounterexampleRunner!
            string srcMapPath = Path.Combine(workDir, "gate.srcmap.json");
            File.WriteAllText(srcMapPath, SourceMapEmitter.EmitJson(RtlDesign.Elaborate(pair.PipelinedImplementation, name: "MacGate")));
            string evCex = Path.Combine(workDir, "cex-parsed");
            var cexRes = await FormalCounterexampleRunner.RunAsync(new FormalCounterexampleRequest(
                VcdPath: badRes.CounterexampleVcdPath!,
                EvidenceDirectory: evCex,
                SourceMapPath: srcMapPath));

            Assert.Equal(CampaignStatus.Success, cexRes.Campaign.Status);
            Assert.True(cexRes.FrameCount > 0);
            Assert.True(cexRes.SignalCount > 0);
            Assert.True(File.Exists(cexRes.ReportPath));
            output.WriteLine($"Parsed real counterexample VCD: {cexRes.FrameCount} frames across {cexRes.SignalCount} signals");
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    // =========================================================================
    // LEAP 3: Single-Source Hardware + Firmware + On-Chip Assertion Co-Synthesis
    // =========================================================================

    [Fact]
    public async Task Leap3_OnChipAssertionMonitor_CapturesPreTriggerRingBuffer_StreamsUartCrashPacket_AndSynthesizesForTang20K()
    {
        var assertNames = new[] { "fifo_no_overflow", "bus_ack_within_bound", "fsm_legal_state" };
        var mon = new OnChipAssertionMonitor(assertNames, probeWidth: 16, traceDepth: 16, uartBaudDivisor: 4);
        var design = RtlDesign.Elaborate(mon, name: "AssertionMonitorTest");

        // Run in BOTH interpreter and 64-bit JIT and verify hardware crash frame over real UartRx!
        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(design, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);

            var receivedBytes = new List<byte>();

            sim.AddTestbench(async ctx =>
            {
                ctx.Set(mon.AssertOk, 0b111); // All 3 assertions healthy
                for (int c = 0; c < 10; c++)
                {
                    ctx.Set(mon.Probe, 0x1000 + c);
                    await ctx.Tick("sync");
                }
                Assert.Equal(0, ctx.Get(mon.Triggered));

                // Trip assertion #2 ("fsm_legal_state", bit 2 = 0) with probe 0xBEEF!
                ctx.Set(mon.Probe, 0xBEEF);
                ctx.Set(mon.AssertOk, 0b011);
                await ctx.Tick("sync");

                Assert.Equal(1, ctx.Get(mon.Triggered));
                Assert.Equal(2, ctx.Get(mon.FailedId));
                Assert.Equal(10, ctx.Get(mon.FailCycle));

                // Ring buffer must be frozen and preserve pre-trigger history!
                ctx.Set(mon.ReadAddr, 5);
                Assert.Equal(0x1005, ctx.Get(mon.TraceData));
                ctx.Set(mon.ReadAddr, 10);
                Assert.Equal(0xBEEF, ctx.Get(mon.TraceData));

                // Sample 8N1 UART frames directly off mon.UartTxPin (baudDiv = 4 cycles/bit).
                int maxWait = 400;
                while (receivedBytes.Count < 6 && maxWait-- > 0)
                {
                    // Wait for start bit (0)
                    if (ctx.Get(mon.UartTxPin) == 0)
                    {
                        await ctx.Tick("sync", 2); // Middle of start bit
                        byte b = 0;
                        for (int bit = 0; bit < 8; bit++)
                        {
                            await ctx.Tick("sync", 4);
                            if (ctx.Get(mon.UartTxPin) != 0) b |= (byte)(1 << bit);
                        }
                        await ctx.Tick("sync", 4); // Stop bit
                        Assert.Equal(1, ctx.Get(mon.UartTxPin));
                        receivedBytes.Add(b);
                    }
                    else
                    {
                        await ctx.Tick("sync");
                    }
                }
            });

            sim.Run();

            Assert.Equal(6, receivedBytes.Count);
            var decoded = SocCoSynthesizer.TryDecodeAssertionPacket(receivedBytes.ToArray(), assertNames);
            Assert.NotNull(decoded);
            Assert.Equal(2, decoded!.AssertionId);
            Assert.Equal("fsm_legal_state", decoded.AssertionName);
            Assert.Equal((ushort)10, decoded.CycleLow16);
            Assert.Equal((byte)0xEF, decoded.ProbeLow8);
        }

        // Verify SocCoSynthesizer emits compiling C# Host Client + Rust HAL + C HAL + JSON Manifest!
        var bank = new CsrRegisterBank([
            new CsrSpec("CTRL",   0x00, 0x0000_0001, CsrAccess.RW,  0x0000_00FF),
            new CsrSpec("STATUS", 0x04, 0x2026_0001, CsrAccess.RO,  0xFFFF_FFFF),
            new CsrSpec("IRQ",    0x08, 0x0000_0000, CsrAccess.W1C, 0x0000_000F),
            new CsrSpec("KICK",   0x0C, 0x0000_0000, CsrAccess.WO,  0x0000_0001)
        ]);
        var socSpec = new SocCoSynthesisSpec("Tang20KLab", 0x1000_0000u, bank, assertNames);

        string csClient = SocCoSynthesizer.EmitCSharpHostClient(socSpec);
        string rustHal = SocCoSynthesizer.EmitRustHal(socSpec);
        string cHal = SocCoSynthesizer.EmitRv32CHal(socSpec);
        string manifest = SocCoSynthesizer.EmitManifestJson(socSpec);

        // Compile the emitted C# host client with Roslyn — 0 errors!
        var clientComp = CreateCompilation(csClient);
        Assert.Empty(clientComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        // Access policy safety: RO has no write method, WO has no read method, W1C has clear!
        Assert.Contains("ReadStatusAsync", csClient);
        Assert.DoesNotContain("WriteStatusAsync", csClient);
        Assert.DoesNotContain("ReadKickAsync", csClient);
        Assert.Contains("WriteKickAsync", csClient);
        Assert.Contains("ClearIrqBitsAsync", csClient);

        Assert.Contains("pub fn read_status", rustHal);
        Assert.DoesNotContain("pub fn write_status", rustHal);
        Assert.Contains("pub fn clear_irq", rustHal);
        Assert.Contains("tang20klab_read_status", cHal);
        Assert.Contains("fsm_legal_state", manifest);

        // Verify OnChipAssertionMonitor synthesizes cleanly with Yosys synth_gowin for Tang 20K!
        string yosysPath = Path.Combine(OssCadBin, "yosys");
        if (File.Exists(yosysPath))
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"sharphdl-mon-synth-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string ilPath = Path.Combine(tmpDir, "mon.il");
                File.WriteAllText(ilPath, RtlilEmitter.Emit(design));
                var run = await HdlToolRunner.RunAsync(
                    yosysPath,
                    ["-p", $"read_rtlil {ilPath}; hierarchy -check -top AssertionMonitorTest; proc; synth_gowin -family gw2a -top AssertionMonitorTest; stat"],
                    tmpDir,
                    Path.Combine(tmpDir, "ev"),
                    TimeSpan.FromSeconds(60));
                Assert.Equal(ToolRunStatus.Success, run.Status);
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
        }
    }

    // =========================================================================
    // LEAP 4: Dual-Rail 4-State (0/1/X) JIT + VeloFormal X-Check & Cover Replay
    // =========================================================================

    [Fact]
    public async Task Leap4_FourStateDualRailJit_MatchesIeee1800AndVeloFormalXCheck_AndReplaysCoverWitness()
    {
        // 1. Verify dual-rail 4-state X-propagation rules (0 & X = 0, 1 | X = 1, optimistic mux, reset-less FF as X).
        var dut = new FourStateProbeComponent();
        var design = RtlDesign.Elaborate(dut, name: "FourStateProbe");
        var sim = new AsyncRtlSimulator(design, fourState: true, initResetLessAsX: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.EnableVcd();
        sim.EnableCoverage();

        // At t=0: reset-less register `uninitReg` starts all-X!
        Assert.True(sim.HasUnknown(dut.UninitOut));
        Assert.Equal("8'bxxxxxxxx", sim.FormatFourState(dut.UninitOut));

        // When gateEn == 0, `gatedOut = gateEn ? uninitReg : 0` -> MUST be X-free (known 0)!
        sim.Set(dut.GateEn, false);
        Assert.False(sim.HasUnknown(dut.GatedOut));
        Assert.Equal(0, sim.Get(dut.GatedOut));

        // When gateEn == 1, `gatedOut` exposes X from `uninitReg`!
        sim.Set(dut.GateEn, true);
        Assert.True(sim.HasUnknown(dut.GatedOut));

        // Masking with known 0 kills X (`0x0F & 0xXX == 0x0X`):
        sim.SetUnknown(dut.DynIn, unknownMask: 0xFF, knownValue: 0x00);
        Assert.Equal(0x0FUL, sim.GetUnknownMask(dut.MaskedAnd));

        // Optimistic mux: when cond is X and both inputs are equal on lower nibble (0x0A), lower nibble stays known!
        sim.SetUnknown(dut.MuxSel, unknownMask: 0x1, knownValue: 0x0);
        Assert.Equal(0xF0UL, sim.GetUnknownMask(dut.OptMuxOut));
        Assert.Equal(0x0A, sim.Get(dut.OptMuxOut));

        // Load a known value into the reset-less FF on a clock edge -> clears X!
        sim.AddTestbench(async ctx =>
        {
            ctx.Set(dut.LoadVal, 0x5A);
            await ctx.Tick("sync");
            Assert.False(sim.HasUnknown(dut.UninitOut));
            Assert.Equal(0x5A, ctx.Get(dut.UninitOut));
        });
        sim.Run();

        // VCD must contain real 4-state 'x' bits!
        string vcd = sim.ExportVcd();
        Assert.Contains("bxxxxxxxx", vcd);

        // 2. Run LIVE VeloFormal xcheck & cover --vcd-dir, then replay mined witness into AsyncRtlSimulator!
        if (!File.Exists(VeloFormalBin)) return;

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-leap4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            // Live VeloFormal cover mining on a small 3-step unlock FSM!
            var unlock = new CoverUnlockFsm();
            var unlockDesign = RtlDesign.Elaborate(unlock, name: "CoverUnlockFsm");
            string unlockV = Path.Combine(workDir, "unlock.v");
            File.WriteAllText(unlockV, MultiDomainVerilogEmitter.Emit(unlockDesign));

            string vcdDir = Path.Combine(workDir, "cover-vcds");
            var coverRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "cover",
                RtlPath: unlockV,
                EvidenceDirectory: Path.Combine(workDir, "ev-cover"),
                TopModule: "CoverUnlockFsm",
                Depth: 12,
                ExecutablePath: VeloFormalBin,
                VcdDirectory: vcdDir));
            Assert.Equal(CampaignStatus.Success, coverRes.Status);

            var vcdFiles = Directory.GetFiles(vcdDir, "*.vcd");
            Assert.NotEmpty(vcdFiles);

            // Parse VeloFormal's mined witness and replay it into SharpHDL's 4-state simulator with coverage!
            var witness = VcdWitnessParser.ParseFile(vcdFiles[0]);
            Assert.True(witness.Samples.Count >= 3);

            var replaySim = new AsyncRtlSimulator(unlockDesign, compiled: true);
            replaySim.AddClock("sync", periodPs: 10_000);
            replaySim.EnableCoverage();
            var replay = WitnessReplayer.ReplayIntoSimulator(unlockDesign, replaySim, witness);

            Assert.True(replay.CyclesReplayed >= 3);
            Assert.NotNull(replay.Coverage);
            Assert.True(replay.Coverage!.ToggleCoveragePercent > 0);
            Assert.True(replay.Coverage.CoverHits.Values.Sum() >= 1, "Replayed VeloFormal cover witness must trigger Cover() hit in SharpHDL simulator!");
            output.WriteLine($"Replayed VeloFormal witness ({replay.CyclesReplayed} cycles): toggle={replay.Coverage.ToggleCoveragePercent:F1}%, coverHits={replay.Coverage.CoverHits.Values.Sum()}");

            // Live VeloFormal xcheck on a gated-output module (proves X-free output when reset clears state)!
            var xfree = new XFreeGatedReg();
            string xfreeV = Path.Combine(workDir, "xfree.v");
            File.WriteAllText(xfreeV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(xfree, name: "XFreeGatedReg")));
            var xcheckRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "xcheck",
                RtlPath: xfreeV,
                EvidenceDirectory: Path.Combine(workDir, "ev-xcheck"),
                TopModule: "XFreeGatedReg",
                Depth: 8,
                SkipCycles: 2,
                ExecutablePath: VeloFormalBin,
                XTargetSignals: ["safe_out"]));
            Assert.Equal(CampaignStatus.Success, xcheckRes.Status);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    // =========================================================================
    // LEAP 5: Source-Location Attribution & Closed-Loop Tang 20K Timing Closure
    // =========================================================================

    [Fact]
    public async Task Leap5_ClosedLoopTang20KTimingAttribution_MapsCriticalPathToCSharpSourceLines()
    {
        if (!File.Exists(Path.Combine(OssCadBin, "nextpnr-himbaechel"))) return;

        var top = new Tang20KAttributedMacTop();
        var design = RtlDesign.Elaborate(top, name: "Tang20KAttributedMac");

        string rtlil = RtlilEmitter.Emit(design);
        string verilog = MultiDomainVerilogEmitter.Emit(design);
        string srcMap = SourceMapEmitter.EmitJson(design);

        // Verify C# file:line provenance is preserved in RTLIL, Verilog, AND .srcmap.json!
        Assert.Contains("attribute \\src \"FiveLeapsTests.cs:", rtlil);
        Assert.Contains("(* src = \"FiveLeapsTests.cs:", verilog);
        Assert.Contains("FiveLeapsTests.cs", srcMap);

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-leap5-timing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string ilPath = Path.Combine(workDir, "mac.il");
            string cstPath = Path.Combine(workDir, "mac.cst");
            string srcMapPath = Path.Combine(workDir, "mac.srcmap.json");
            File.WriteAllText(ilPath, rtlil);
            File.WriteAllText(srcMapPath, srcMap);

            // Real Tang Nano 20K pin constraints (27 MHz clock pin 4 + 6 LEDs).
            var plat = new TangNano20KPlatform();
            File.WriteAllText(cstPath, string.Join("\n", [
                $"IO_LOC \"sync_clk\" {plat.DefaultClockPin};",
                "IO_PORT \"sync_clk\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"sync_rst\" 88;",
                "IO_PORT \"sync_rst\" IO_TYPE=LVCMOS33 PULL_MODE=DOWN;",
                "IO_LOC \"led_out[0]\" 15;",
                "IO_PORT \"led_out[0]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[1]\" 16;",
                "IO_PORT \"led_out[1]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[2]\" 17;",
                "IO_PORT \"led_out[2]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[3]\" 18;",
                "IO_PORT \"led_out[3]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[4]\" 19;",
                "IO_PORT \"led_out[4]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[5]\" 20;",
                "IO_PORT \"led_out[5]\" IO_TYPE=LVCMOS33;"
            ]) + "\n");

            string buildEv = Path.Combine(workDir, "gowin-build");
            var build = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
                RtlilPath: ilPath,
                CstPath: cstPath,
                TopModule: "Tang20KAttributedMac",
                Device: plat.Device,
                Family: plat.Family!,
                FrequencyMHz: 27.0,
                EvidenceDirectory: buildEv,
                ToolchainBinDirectory: OssCadBin));

            Assert.Equal(CampaignStatus.Success, build.Campaign.Status);
            Assert.NotNull(build.MaxFrequencyMHz);

            string pnrLog = Path.Combine(buildEv, "stage-nextpnr-himbaechel", "stderr.bin");
            string attrEv = Path.Combine(workDir, "timing-attr");
            var attr = await TimingAttributionRunner.RunAsync(new TimingAttributionRequest(
                PnrLogPath: pnrLog,
                EvidenceDirectory: attrEv,
                SynthJsonPath: build.SynthJsonPath,
                SourceMapPath: srcMapPath));

            Assert.Equal(CampaignStatus.Success, attr.Campaign.Status);
            Assert.NotNull(attr.AchievedFmaxMHz);
            Assert.True(attr.AchievedFmaxMHz > 27.0);
            Assert.NotEmpty(attr.CriticalPath);
            Assert.NotEmpty(attr.RetimingHints);
            Assert.Contains(attr.CriticalPath, h => h.SourceFile == "FiveLeapsTests.cs" && h.SourceLine > 0);

            output.WriteLine($"Tang Nano 20K Fmax={attr.AchievedFmaxMHz:F2} MHz, critical hops={attr.CriticalPath.Count}, top hint: {attr.RetimingHints[0]}");
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    // =========================================================================
    // Helpers & Fixture Components
    // =========================================================================

    private static CSharpCompilation CreateCompilation(string source)
    {
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(RtlModule).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Numerics.BigInteger).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll" })
        {
            string full = Path.Combine(runtimeDir, dll);
            if (File.Exists(full)) refs.Add(MetadataReference.CreateFromFile(full));
        }

        return CSharpCompilation.Create(
            "LeapTestAssembly",
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private sealed class PhantomCdcDemo : Component
    {
        public PhantomCdcDemo() : base(new Signature([
            Signature.In("fast_pulse", Shape.Bit),
            Signature.Out("slow_seen", Shape.Bit)
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("fast"));
            m.AddDomain(new ClockDomain("slow"));

            var fastIn = new DomainSignal<FastDomain>(Port("fast_pulse"));
            var fastLatched = DomainSignal<FastDomain>.Bit("fast_latched");
            var fastScope = m.TypedDomain<FastDomain>("fast");
            fastScope.Next(fastLatched, fastIn);

            // Compile-time type-safe CDC crossing from FastDomain -> SlowDomain via 2-FF synchronizer!
            DomainSignal<SlowDomain> slowSynced = fastLatched.CrossViaSynchronizer<SlowDomain>(m, "slow", stages: 2, instanceName: "cdc_sync");
            var slowOut = new DomainSignal<SlowDomain>(Port("slow_seen"));
            var slowScope = m.TypedDomain<SlowDomain>("slow");
            slowScope.Drive(slowOut, slowSynced);
            return m;
        }
    }

    private sealed class UnionDecoderComponent(RtlSignal cmdIn, RtlSignal decodedOut, RtlSignal isImmOut) : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var u = CpuCommandUnion.View(cmdIn);
            m.Comb.Drive(isImmOut, u.IsLoadImm);
            u.Match(
                m,
                onNop: () => m.Comb.Drive(decodedOut, 0),
                onLoadImm: imm => m.Comb.Drive(decodedOut, imm),
                onAddReg: reg => m.Comb.Drive(decodedOut, (reg + 0x100).Resize(Shape.Unsigned(16))),
                onBranch: off => m.Comb.Drive(decodedOut, off.Resize(Shape.Unsigned(16))));
            return m;
        }
    }

    private sealed class FourStateProbeComponent : Component
    {
        public RtlSignal GateEn => Port("gate_en");
        public RtlSignal LoadVal => Port("load_val");
        public RtlSignal DynIn => Port("dyn_in");
        public RtlSignal MuxSel => Port("mux_sel");
        public RtlSignal UninitOut => Port("uninit_out");
        public RtlSignal GatedOut => Port("gated_out");
        public RtlSignal MaskedAnd => Port("masked_and");
        public RtlSignal OptMuxOut => Port("opt_mux_out");

        public FourStateProbeComponent() : base(new Signature([
            Signature.In("gate_en", Shape.Bit),
            Signature.In("load_val", Shape.Unsigned(8)),
            Signature.In("dyn_in", Shape.Unsigned(8)),
            Signature.In("mux_sel", Shape.Bit),
            Signature.Out("uninit_out", Shape.Unsigned(8)),
            Signature.Out("gated_out", Shape.Unsigned(8)),
            Signature.Out("masked_and", Shape.Unsigned(8)),
            Signature.Out("opt_mux_out", Shape.Unsigned(8))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var uninitReg = RtlSignal.Unsigned(8, "uninit_reg", resetLess: true);
            m.Sync.Next(uninitReg, LoadVal);

            m.Comb.Drive(UninitOut, uninitReg);
            m.Comb.Drive(GatedOut, Value.Mux(GateEn, uninitReg, Const.Unsigned(0, 8)));
            m.Comb.Drive(MaskedAnd, DynIn & Const.Unsigned(0x0F, 8));
            // Branches agree on lower nibble (0x0A) and disagree on upper nibble (0x5A vs 0xAA).
            m.Comb.Drive(OptMuxOut, Value.Mux(MuxSel, Const.Unsigned(0x5A, 8), Const.Unsigned(0xAA, 8)));
            return m;
        }
    }

    private sealed class CoverUnlockFsm : Component
    {
        public RtlSignal Key => Port("key");
        public RtlSignal Unlocked => Port("unlocked");

        public CoverUnlockFsm() : base(new Signature([
            Signature.In("key", Shape.Unsigned(4)),
            Signature.Out("unlocked", Shape.Bit)
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var state = RtlSignal.Unsigned(2, "lock_state");
            m.Comb.Drive(Unlocked, state.Eq(3));

            m.Switch(state, sw =>
            {
                sw.Case(0, () => m.If(Key.Eq(0xA), () => m.Sync.Next(state, 1)));
                sw.Case(1, () => m.If(Key.Eq(0x5), () => m.Sync.Next(state, 2)).Else(() => m.Sync.Next(state, 0)));
                sw.Case(2, () => m.If(Key.Eq(0xC), () => m.Sync.Next(state, 3)).Else(() => m.Sync.Next(state, 0)));
                sw.Case(3, () => m.Sync.Next(state, 3));
            });

            m.Sync.Cover(Unlocked, "reached_unlocked");
            return m;
        }
    }

    private sealed class XFreeGatedReg : Component
    {
        public RtlSignal SafeOut => Port("safe_out");

        public XFreeGatedReg() : base(new Signature([
            Signature.In("din", Shape.Unsigned(8)),
            Signature.Out("safe_out", Shape.Unsigned(8))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var reg = RtlSignal.Unsigned(8, "clean_reg", init: 0);
            m.Sync.Next(reg, Port("din"));
            m.Comb.Drive(SafeOut, reg);
            return m;
        }
    }

    private sealed class Tang20KAttributedMacTop : Component
    {
        public Tang20KAttributedMacTop() : base(new Signature([
            Signature.Out("led_out", Shape.Unsigned(6))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(16, "mac_cnt");
            var acc = RtlSignal.Unsigned(16, "mac_acc");
            m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(16)));
            // Deliberate combinational MAC path attributed to this exact C# file:line!
            var prod = (cnt[0..8] * cnt[8..16]).Resize(Shape.Unsigned(16));
            m.Sync.Next(acc, (acc + prod).Resize(Shape.Unsigned(16)));
            m.Comb.Drive(Port("led_out"), ~acc[10..16]);
            return m;
        }
    }
}
