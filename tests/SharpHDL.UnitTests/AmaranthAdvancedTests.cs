using System.Diagnostics;
using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;
using Xunit;
using Xunit.Abstractions;

namespace SharpHDL.UnitTests;

[RtlStruct]
[RtlField("Opcode", 4)]
[RtlField("Offset", 4, Signed = true)]
[RtlField("Valid", 1)]
public sealed partial class GeneratedPacketHeader;

[RtlSignature]
[RtlPort("Payload", PortDirection.Out, 8)]
[RtlPort("Valid", PortDirection.Out, 1)]
[RtlPort("Ready", PortDirection.In, 1)]
public sealed partial class GeneratedByteStream;

public sealed class AmaranthAdvancedTests(ITestOutputHelper output)
{
    [Fact]
    public void RoslynGenerator_EmitsStronglyTypedRtlStructAndSignature()
    {
        Assert.Equal(Shape.Unsigned(9), GeneratedPacketHeader.Shape);

        var rawIn = new RtlSignal(GeneratedPacketHeader.Shape, "raw_in");
        var repackedOut = new RtlSignal(GeneratedPacketHeader.Shape, "repacked_out");
        var signedOffsetOut = RtlSignal.SignedOf(4, "signed_offset_out");

        var producer = GeneratedByteStream.Create("prod");
        var consumer = GeneratedByteStream.CreateFlipped("cons");

        var elab = new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            var hdr = GeneratedPacketHeader.View(rawIn);
            m.Comb.Drive(signedOffsetOut, hdr.Offset);
            m.Comb.Drive(repackedOut, GeneratedPacketHeader.Pack(hdr.Opcode + 1, hdr.Offset, hdr.Valid));

            // Implicit conversion from GeneratedByteStream -> InterfaceObject works directly with Wiring.Connect!
            Wiring.Connect(m, producer, consumer);
            return m;
        });

        var design = RtlDesign.Elaborate(
            elab,
            [rawIn, repackedOut, signedOffsetOut, producer.Payload, producer.Valid, producer.Ready, consumer.Payload, consumer.Valid, consumer.Ready]);

        var sim = new AsyncRtlSimulator(design, compiled: true);
        Assert.True(sim.IsCompiled);

        // Opcode = 5, Offset = -2 (0b1110 = 14), Valid = 1 -> (1<<8) | (14<<4) | 5 = 0x1E5.
        sim.Set(rawIn, 0x1E5);
        Assert.Equal(-2, sim.GetSigned(signedOffsetOut));
        // Repacked has Opcode = 6 -> 0x1E6.
        Assert.Equal(0x1E6, sim.Get(repackedOut));

        sim.Set(producer.Payload, 0xAB);
        sim.Set(producer.Valid, true);
        sim.Set(consumer.Ready, true);
        Assert.Equal(0xAB, sim.Get(consumer.Payload));
        Assert.Equal(1, sim.Get(consumer.Valid));
        Assert.Equal(1, sim.Get(producer.Ready));
    }

    [Fact]
    public void RoundRobinArbiter_RotatesFairlyAndSatisfiesInvariants()
    {
        var arb = new RoundRobinArbiter(4);
        var design = RtlDesign.Elaborate(arb);

        // Verify BOTH interpreted and compiled 64-bit JIT engines produce identical grant traces!
        var interpGrants = RunArbiterTrace(design, arb, compiled: false);
        var jitGrants = RunArbiterTrace(design, arb, compiled: true);

        Assert.Equal(interpGrants, jitGrants);
        // With all 4 requesters active continuously, grants rotate 0, 1, 2, 3, 0, 1, 2, 3.
        Assert.Equal(new BigInteger[] { 0, 1, 2, 3, 0, 1, 2, 3 }, jitGrants);
    }

    private static List<BigInteger> RunArbiterTrace(RtlDesign design, RoundRobinArbiter arb, bool compiled)
    {
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        Assert.Equal(compiled, sim.IsCompiled);
        sim.AddClock("sync", periodPs: 10_000);
        var grants = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(arb.Req, 0b1111);
            for (int i = 0; i < 8; i++)
            {
                Assert.Equal(1, ctx.Get(arb.GrantValid));
                var g = ctx.Get(arb.Grant);
                // One-hot check.
                Assert.Equal(BigInteger.Zero, g & (g - 1));
                grants.Add(ctx.Get(arb.GrantIndex));
                await ctx.Tick();
            }
        });

        sim.Run();
        return grants;
    }

    [Fact]
    public void CompiledJit_MatchesInterpreterBitForBit_OnMultiClockAsyncFifo()
    {
        var fifo = new AsyncFifo(width: 8, depth: 8, wDomain: "wr", rDomain: "rd");
        var design = RtlDesign.Elaborate(fifo);

        var interpOut = RunFifoTrace(design, fifo, compiled: false);
        var jitOut = RunFifoTrace(design, fifo, compiled: true);

        Assert.Equal(interpOut, jitOut);
        Assert.Equal(48, jitOut.Count);
    }

    private static List<BigInteger> RunFifoTrace(RtlDesign design, AsyncFifo fifo, bool compiled)
    {
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        Assert.Equal(compiled, sim.IsCompiled);
        sim.AddClock("wr", periodPs: 10_000);
        sim.AddClock("rd", periodPs: 26_000);

        const int count = 48;
        var observed = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            int sent = 0;
            while (sent < count)
            {
                ctx.Set(fifo.WData, (sent * 29 + 5) & 0xFF);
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
        return observed;
    }

    [Fact]
    public async Task VeloFormalContractEmitter_GeneratesValidVfcContracts_And_RunnerRejectsInvalidInput()
    {
        var arb = new RoundRobinArbiter(4);
        var arbDesign = RtlDesign.Elaborate(arb, name: "Arb4");
        var vfcFromDesign = VeloFormalContractEmitter.EmitFromDesign(arbDesign, "Arb4Auto");
        Assert.Contains("contract Arb4Auto for Arb4", vfcFromDesign);
        Assert.Contains("invariant grant_implies_request:", vfcFromDesign);
        Assert.Contains("invariant work_conserving:", vfcFromDesign);

        var arbVfc = VeloFormalContractEmitter.EmitRoundRobinArbiterContract("Arb4", 4);
        Assert.Contains("invariant one_hot_grant:", arbVfc);
        Assert.Contains("cover grant_lane_3:", arbVfc);

        var fifoVfc = VeloFormalContractEmitter.EmitSyncFifoContract("Fifo8", 8);
        Assert.Contains("invariant level_bounded: unsigned(level) <= 8;", fifoVfc);

        var skidVfc = VeloFormalContractEmitter.EmitStreamSkidBufferContract("Skid8");
        Assert.Contains("invariant stable_under_backpressure:", skidVfc);

        // Railway validation rejects unknown mode without creating evidence directory.
        string ev = Path.Combine(Path.GetTempPath(), "sharphdl-vf-bad-" + Guid.NewGuid().ToString("N"));
        var res = await VeloFormalRunner.RunAsync(new VeloFormalRequest("bogus", "/no/such/file.v", ev));
        Assert.Equal(CampaignStatus.InvalidInput, res.Status);
        Assert.False(Directory.Exists(ev));
    }

    [Fact]
    public async Task Ice40BitstreamRunner_BuildsRealGoBoardAndIceBreakerBitstreams()
    {
        if (BuildCampaign.ResolveExecutable("yosys") is null ||
            BuildCampaign.ResolveExecutable("nextpnr-ice40") is null ||
            BuildCampaign.ResolveExecutable("icepack") is null)
        {
            return; // EDA toolchain not installed on this host; covered by local EDA verification.
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-ice40-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Go Board (HX1K VQ100, 25 MHz) with SyncFifo + RoundRobinArbiter!
            var goBoard = new GoBoardPlatform();
            var goPkg = goBoard.Build(new GoBoardArbiterFifoDemo(), "GoBoardDemo");
            string goRtlil = Path.Combine(tempRoot, "GoBoardDemo.il");
            string goPcf = Path.Combine(tempRoot, "GoBoardDemo.pcf");
            await File.WriteAllTextAsync(goRtlil, RtlilEmitter.Emit(goPkg.Design));
            await File.WriteAllTextAsync(goPcf, goPkg.PcfConstraints);

            var goRes = await Ice40BitstreamRunner.RunAsync(new Ice40BuildRequest(
                goRtlil, goPcf, "GoBoardDemo", goPkg.Device, goPkg.Package, goPkg.ClockFrequencyMHz,
                Path.Combine(tempRoot, "goboard-ev")));

            static string ReadErr(CampaignResult c) =>
                c.StageEvidenceDirectory is not null && File.Exists(Path.Combine(c.StageEvidenceDirectory, "stderr.bin"))
                    ? File.ReadAllText(Path.Combine(c.StageEvidenceDirectory, "stderr.bin"))
                    : "";

            Assert.True(
                goRes.Campaign.Status == CampaignStatus.Success,
                $"GoBoard build failed at {goRes.Campaign.Stage}: {goRes.Campaign.Status} - {goRes.Campaign.Diagnostic}\nSTDERR:\n{ReadErr(goRes.Campaign)}\nPCF:\n{goPkg.PcfConstraints}");
            Assert.NotNull(goRes.BitstreamPath);
            Assert.True(File.Exists(goRes.BitstreamPath));
            long goBytes = new FileInfo(goRes.BitstreamPath!).Length;
            Assert.True(goBytes > 0);
            Assert.True(goRes.MaxFrequencyMHz > goPkg.ClockFrequencyMHz,
                $"GoBoard Fmax {goRes.MaxFrequencyMHz} MHz <= target {goPkg.ClockFrequencyMHz} MHz");
            output.WriteLine($"[GoBoard HX1K-VQ100] Fmax={goRes.MaxFrequencyMHz:F2} MHz (target {goPkg.ClockFrequencyMHz} MHz), LUTs={goRes.LutCount}, DFFs={goRes.DffCount}, Bitstream={goBytes} bytes");

            // 2. iCEBreaker (UP5K SG48, 12 MHz)
            var ib = new IceBreakerPlatform();
            var ibPkg = ib.Build(new IceBreakerBlinky(), "IceBreakerDemo");
            string ibRtlil = Path.Combine(tempRoot, "IceBreakerDemo.il");
            string ibPcf = Path.Combine(tempRoot, "IceBreakerDemo.pcf");
            await File.WriteAllTextAsync(ibRtlil, RtlilEmitter.Emit(ibPkg.Design));
            await File.WriteAllTextAsync(ibPcf, ibPkg.PcfConstraints);

            var ibRes = await Ice40BitstreamRunner.RunAsync(new Ice40BuildRequest(
                ibRtlil, ibPcf, "IceBreakerDemo", ibPkg.Device, ibPkg.Package, ibPkg.ClockFrequencyMHz,
                Path.Combine(tempRoot, "icebreaker-ev")));

            Assert.True(
                ibRes.Campaign.Status == CampaignStatus.Success,
                $"iCEBreaker build failed at {ibRes.Campaign.Stage}: {ibRes.Campaign.Status} - {ibRes.Campaign.Diagnostic}\nSTDERR:\n{ReadErr(ibRes.Campaign)}\nPCF:\n{ibPkg.PcfConstraints}");
            Assert.NotNull(ibRes.BitstreamPath);
            Assert.True(File.Exists(ibRes.BitstreamPath));
            long ibBytes = new FileInfo(ibRes.BitstreamPath!).Length;
            Assert.True(ibBytes > 0);
            Assert.True(ibRes.MaxFrequencyMHz > ibPkg.ClockFrequencyMHz,
                $"iCEBreaker Fmax {ibRes.MaxFrequencyMHz} MHz <= target {ibPkg.ClockFrequencyMHz} MHz");
            output.WriteLine($"[iCEBreaker UP5K-SG48] Fmax={ibRes.MaxFrequencyMHz:F2} MHz (target {ibPkg.ClockFrequencyMHz} MHz), LUTs={ibRes.LutCount}, DFFs={ibRes.DffCount}, Bitstream={ibBytes} bytes");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ResetSynchronizer_AssertsAsynchronouslyAndReleasesAfterTwoSyncEdges()
    {
        var asyncRst = RtlSignal.Bit("async_rst_in");
        var syncRstOut = RtlSignal.Bit("sync_rst_out");
        var rstSync = new ResetSynchronizer(asyncRst, syncRstOut, domain: "sync", stages: 2);
        var design = RtlDesign.Elaborate(rstSync, ports: [asyncRst, syncRstOut], name: "RstSync2");

        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(design, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);
            var trace = new List<BigInteger>();

            sim.AddTestbench(async ctx =>
            {
                // Assert async reset: output must assert immediately on reset.
                ctx.Set(asyncRst, true);
                await ctx.Tick("sync");
                trace.Add(ctx.Get(syncRstOut)); // 1

                // Release async reset: output stays 1 for 2 sync edges, then releases to 0.
                ctx.Set(asyncRst, false);
                await ctx.Tick("sync");
                trace.Add(ctx.Get(syncRstOut)); // 1 (stage 0 cleared, stage 1 still 1)
                await ctx.Tick("sync");
                trace.Add(ctx.Get(syncRstOut)); // 0 (released synchronously!)
                await ctx.Tick("sync");
                trace.Add(ctx.Get(syncRstOut)); // 0
            });

            sim.Run();
            Assert.Equal(new BigInteger[] { 1, 1, 0, 0 }, trace);
        }
    }

    [Fact]
    public void CompiledJit_BenchmarkAndParity_OnRoundRobinArbiter()
    {
        const int cycles = 20_000;
        var arb = new RoundRobinArbiter(4);
        var design = RtlDesign.Elaborate(arb, name: "ArbBench");

        static (long Checksum, double ElapsedMs) Measure(RtlDesign d, RoundRobinArbiter a, bool compiled)
        {
            var sim = new AsyncRtlSimulator(d, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);
            long checksum = 0;
            var sw = Stopwatch.StartNew();
            sim.AddTestbench(async ctx =>
            {
                for (int i = 0; i < cycles; i++)
                {
                    ctx.Set(a.Req, (i & 15) == 0 ? 0b1111 : (i & 15));
                    await ctx.Tick("sync");
                    checksum = unchecked(checksum * 31 + (long)ctx.Get(a.Grant) + ((long)ctx.Get(a.GrantIndex) << 4));
                }
            });
            sim.Run();
            sw.Stop();
            return (checksum, sw.Elapsed.TotalMilliseconds);
        }

        // Warmup JIT compilation & tiered execution.
        var _ = Measure(design, arb, compiled: true);

        var interp = Measure(design, arb, compiled: false);
        var jit = Measure(design, arb, compiled: true);

        Assert.Equal(interp.Checksum, jit.Checksum);
        double speedup = interp.ElapsedMs / Math.Max(0.01, jit.ElapsedMs);
        output.WriteLine($"[AsyncRtlSimulator {cycles} cycles on RoundRobinArbiter(4)] Interp={interp.ElapsedMs:F2} ms, CompiledJit={jit.ElapsedMs:F2} ms, Speedup={speedup:F2}x");
    }

    [Fact]
    public async Task VeloFormal_LiveProvesArbiterFifoSkidContractsAndAsyncFifoGrayCode()
    {
        string? vfBin = Environment.GetEnvironmentVariable("VELOFORMAL_BIN");
        if (string.IsNullOrWhiteSpace(vfBin))
            vfBin = BuildCampaign.ResolveExecutable("veloformal");
        if (string.IsNullOrWhiteSpace(vfBin) || !File.Exists(vfBin))
            return; // VeloFormal binary not installed on this host.

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-vf-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            static string ReadStageLogs(string evDir, string mode)
            {
                string dir = Path.Combine(evDir, $"veloformal-{mode}");
                string so = Path.Combine(dir, "stdout.bin");
                string se = Path.Combine(dir, "stderr.bin");
                return (File.Exists(so) ? File.ReadAllText(so) : "") + (File.Exists(se) ? File.ReadAllText(se) : "");
            }

            // 1. RoundRobinArbiter(4) — contract proof (hand-crafted + auto-emitted from RtlDesign!)
            var arb = new RoundRobinArbiter(4);
            var arbDesign = RtlDesign.Elaborate(arb, name: "Arb4");
            string arbV = Path.Combine(tempRoot, "Arb4.v");
            string arbVfc = Path.Combine(tempRoot, "Arb4.vfc");
            string arbAutoVfc = Path.Combine(tempRoot, "Arb4Auto.vfc");
            await File.WriteAllTextAsync(arbV, MultiDomainVerilogEmitter.Emit(arbDesign));
            await File.WriteAllTextAsync(arbVfc, VeloFormalContractEmitter.EmitRoundRobinArbiterContract("Arb4", 4));
            await File.WriteAllTextAsync(arbAutoVfc, VeloFormalContractEmitter.EmitFromDesign(arbDesign, "Arb4Auto"));

            string arbEv = Path.Combine(tempRoot, "ev-arb");
            var arbRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract", RtlPath: arbV, EvidenceDirectory: arbEv,
                SpecPath: arbVfc, TopModule: "Arb4", Depth: 12, ExecutablePath: vfBin));
            Assert.True(arbRes.Status == CampaignStatus.Success,
                $"VeloFormal Arb4 failed: {arbRes.Status} - {arbRes.Diagnostic}\n{ReadStageLogs(arbEv, "contract")}");
            output.WriteLine("[VeloFormal Arb4]\n" + ReadStageLogs(arbEv, "contract"));

            string arbAutoEv = Path.Combine(tempRoot, "ev-arb-auto");
            var arbAutoRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract", RtlPath: arbV, EvidenceDirectory: arbAutoEv,
                SpecPath: arbAutoVfc, TopModule: "Arb4", Depth: 12, ExecutablePath: vfBin));
            Assert.True(arbAutoRes.Status == CampaignStatus.Success,
                $"VeloFormal Arb4Auto failed: {arbAutoRes.Status} - {arbAutoRes.Diagnostic}\n{ReadStageLogs(arbAutoEv, "contract")}");
            output.WriteLine("[VeloFormal Arb4Auto]\n" + ReadStageLogs(arbAutoEv, "contract"));

            // 2. SyncFifo(width: 8, depth: 8) — contract proof (level bounds, empty/full, cover)
            var fifo = new SyncFifo(width: 8, depth: 8);
            var fifoDesign = RtlDesign.Elaborate(fifo, name: "SyncFifo8");
            string fifoV = Path.Combine(tempRoot, "SyncFifo8.v");
            string fifoVfc = Path.Combine(tempRoot, "SyncFifo8.vfc");
            await File.WriteAllTextAsync(fifoV, MultiDomainVerilogEmitter.Emit(fifoDesign));
            await File.WriteAllTextAsync(fifoVfc, VeloFormalContractEmitter.EmitSyncFifoContract("SyncFifo8", 8));

            string fifoEv = Path.Combine(tempRoot, "ev-fifo");
            var fifoRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract", RtlPath: fifoV, EvidenceDirectory: fifoEv,
                SpecPath: fifoVfc, TopModule: "SyncFifo8", Depth: 12, ExecutablePath: vfBin));
            Assert.True(fifoRes.Status == CampaignStatus.Success,
                $"VeloFormal SyncFifo8 failed: {fifoRes.Status} - {fifoRes.Diagnostic}\n{ReadStageLogs(fifoEv, "contract")}");
            output.WriteLine("[VeloFormal SyncFifo8]\n" + ReadStageLogs(fifoEv, "contract"));

            // 3. StreamSkidBuffer(width: 8) — registered-ready backpressure stability contract
            var skid = new StreamSkidBuffer(Shape.Unsigned(8));
            var skidDesign = RtlDesign.Elaborate(skid, name: "Skid8");
            string skidV = Path.Combine(tempRoot, "Skid8.v");
            string skidVfc = Path.Combine(tempRoot, "Skid8.vfc");
            await File.WriteAllTextAsync(skidV, MultiDomainVerilogEmitter.Emit(skidDesign));
            await File.WriteAllTextAsync(skidVfc, VeloFormalContractEmitter.EmitStreamSkidBufferContract("Skid8"));

            string skidEv = Path.Combine(tempRoot, "ev-skid");
            var skidRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract", RtlPath: skidV, EvidenceDirectory: skidEv,
                SpecPath: skidVfc, TopModule: "Skid8", Depth: 12, ExecutablePath: vfBin));
            Assert.True(skidRes.Status == CampaignStatus.Success,
                $"VeloFormal Skid8 failed: {skidRes.Status} - {skidRes.Diagnostic}\n{ReadStageLogs(skidEv, "contract")}");
            output.WriteLine("[VeloFormal Skid8]\n" + ReadStageLogs(skidEv, "contract"));

            // 4. AsyncFifo(width: 8, depth: 8) — unbounded Gray-code single-bit step + bin-to-gray proof!
            var asyncFifo = new AsyncFifo(width: 8, depth: 8, wDomain: "write", rDomain: "read");
            var asyncDesign = RtlDesign.Elaborate(asyncFifo, name: "AsyncFifo8");
            string asyncV = Path.Combine(tempRoot, "AsyncFifo8.v");
            string asyncVfc = Path.Combine(tempRoot, "AsyncFifo8Gray.vfc");
            await File.WriteAllTextAsync(asyncV, MultiDomainVerilogEmitter.Emit(asyncDesign));
            await File.WriteAllTextAsync(asyncVfc, VeloFormalContractEmitter.EmitAsyncFifoGrayContract("AsyncFifo8", asyncFifo.PointerWidth, "write"));

            string grayEv = Path.Combine(tempRoot, "ev-async-gray");
            var grayRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract", RtlPath: asyncV, EvidenceDirectory: grayEv,
                SpecPath: asyncVfc, TopModule: "AsyncFifo8", Depth: 20, ExecutablePath: vfBin, MultiClock: true));
            Assert.True(grayRes.Status == CampaignStatus.Success,
                $"VeloFormal AsyncFifo8 Gray contract failed: {grayRes.Status} - {grayRes.Diagnostic}\n{ReadStageLogs(grayEv, "contract")}");
            output.WriteLine("[VeloFormal AsyncFifo8 Gray]\n" + ReadStageLogs(grayEv, "contract"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class GoBoardArbiterFifoDemo : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform)
        {
            var board = (BoardPlatform)platform!;
            var sw0 = board.Request("switch", 0);
            var sw1 = board.Request("switch", 1);
            var sw2 = board.Request("switch", 2);
            var sw3 = board.Request("switch", 3);
            var led0 = board.Request("led", 0);
            var led1 = board.Request("led", 1);
            var led2 = board.Request("led", 2);
            var led3 = board.Request("led", 3);

            var m = new RtlModule();
            var arb = new RoundRobinArbiter(4, prefix: "arb");
            var fifo = new SyncFifo(width: 4, depth: 8, prefix: "fifo");
            m.Submodules["arb"] = arb;
            m.Submodules["fifo"] = fifo;

            m.Comb.Drive(arb.Req, Value.Cat(sw0, sw1, sw2, sw3));
            m.Comb.Drive(fifo.WData, arb.Grant);
            m.Comb.Drive(fifo.WEn, arb.GrantValid);
            m.Comb.Drive(fifo.REn, sw0 ^ sw1);

            m.Comb.Drive(led0, fifo.RData[0]);
            m.Comb.Drive(led1, fifo.RData[1]);
            m.Comb.Drive(led2, fifo.RRdy);
            m.Comb.Drive(led3, fifo.WRdy);
            return m;
        }
    }

    private sealed class IceBreakerBlinky : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform)
        {
            var board = (BoardPlatform)platform!;
            var btn = board.Request("button", 0);
            var ledG = board.Request("led_g", 0);
            var ledR = board.Request("led_r", 0);

            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(16, "cnt");
            m.If(~btn, () => m.Sync.Next(cnt, cnt + 1));
            m.Comb.Drive(ledG, cnt[15]);
            m.Comb.Drive(ledR, cnt[14]);
            return m;
        }
    }

    private sealed class LambdaElaboratable(Func<RtlModule> build) : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform) => build();
    }
}
