using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;
using Xunit;
using Xunit.Abstractions;

namespace SharpHDL.UnitTests;

public sealed class Tang20KAndVeloFormalSuiteTests(ITestOutputHelper output)
{
    private static string? ResolveVeloFormal()
    {
        string? bin = Environment.GetEnvironmentVariable("VELOFORMAL_BIN");
        if (string.IsNullOrWhiteSpace(bin))
            bin = BuildCampaign.ResolveExecutable("veloformal");
        return !string.IsNullOrWhiteSpace(bin) && File.Exists(bin) ? bin : null;
    }

    private static string? ResolveGowinToolchainDir()
    {
        string? dir = Environment.GetEnvironmentVariable("GOWIN_TOOLCHAIN_BIN");
        if (!string.IsNullOrWhiteSpace(dir) &&
            File.Exists(Path.Combine(dir, "yosys")) &&
            File.Exists(Path.Combine(dir, "nextpnr-himbaechel")) &&
            File.Exists(Path.Combine(dir, "gowin_pack")))
        {
            return dir;
        }

        if (BuildCampaign.ResolveExecutable("yosys") is not null &&
            BuildCampaign.ResolveExecutable("nextpnr-himbaechel") is not null &&
            BuildCampaign.ResolveExecutable("gowin_pack") is not null)
        {
            return null; // Available directly on PATH.
        }

        return "__MISSING__";
    }

    private static string ReadLogs(string evDir, string subDir)
    {
        string dir = Path.Combine(evDir, subDir);
        string so = Path.Combine(dir, "stdout.bin");
        string se = Path.Combine(dir, "stderr.bin");
        return (File.Exists(so) ? File.ReadAllText(so) : "") + "\n" + (File.Exists(se) ? File.ReadAllText(se) : "");
    }

    [Fact]
    public async Task CsrRegisterBank_SimulatesAllAccessPolicies_And_ProvesWithVeloFormalRegcheck()
    {
        var csr = new CsrRegisterBank(Tang20KProofSoc.StandardCsrMap);
        var design = RtlDesign.Elaborate(csr, name: "Tang20KCsr");

        // 1. Verify RW, RO, W1C, W1S, WO, masks, and reset values in both interpreter and 64-bit JIT.
        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(design, compiled: compiled);
            Assert.Equal(compiled, sim.IsCompiled);
            sim.AddClock("sync", periodPs: 10_000);

            sim.AddTestbench(async ctx =>
            {
                ctx.Set(csr.WrEn, false);
                ctx.Set(csr.RdEn, true);

                // Check reset values
                ctx.Set(csr.Addr, 0x00); Assert.Equal(0x0000_0001u, (uint)ctx.Get(csr.RData));
                ctx.Set(csr.Addr, 0x04); Assert.Equal(0x0020_2026u, (uint)ctx.Get(csr.RData));
                ctx.Set(csr.Addr, 0x08); Assert.Equal(0x0000_000Fu, (uint)ctx.Get(csr.RData));
                ctx.Set(csr.Addr, 0x0C); Assert.Equal(0x0000_0000u, (uint)ctx.Get(csr.RData));
                ctx.Set(csr.Addr, 0x10); Assert.Equal(0x0000_0000u, (uint)ctx.Get(csr.RData));
                ctx.Set(csr.Addr, 0x14); Assert.Equal(0x0000_00EAu, (uint)ctx.Get(csr.RData));

                // RW with mask 0xFF: upper bits must be masked off
                ctx.Set(csr.Addr, 0x00); ctx.Set(csr.WData, 0xDEAD_BEEFu); ctx.Set(csr.WrEn, true);
                await ctx.Tick("sync");
                ctx.Set(csr.WrEn, false);
                Assert.Equal(0x0000_00EFu, (uint)ctx.Get(csr.RData));

                // RO: write must be ignored
                ctx.Set(csr.Addr, 0x04); ctx.Set(csr.WData, 0x1234_5678u); ctx.Set(csr.WrEn, true);
                await ctx.Tick("sync");
                ctx.Set(csr.WrEn, false);
                Assert.Equal(0x0020_2026u, (uint)ctx.Get(csr.RData));

                // W1C: write 0b0101 clears bits 0 and 2 from 0xF -> 0xA
                ctx.Set(csr.Addr, 0x08); ctx.Set(csr.WData, 0x0000_0005u); ctx.Set(csr.WrEn, true);
                await ctx.Tick("sync");
                ctx.Set(csr.WrEn, false);
                Assert.Equal(0x0000_000Au, (uint)ctx.Get(csr.RData));

                // W1S: write 0b0011 sets bits 0 and 1, then write 0b1000 adds bit 3 -> 0xB
                ctx.Set(csr.Addr, 0x0C); ctx.Set(csr.WData, 0x0000_0003u); ctx.Set(csr.WrEn, true);
                await ctx.Tick("sync");
                ctx.Set(csr.WData, 0x0000_0008u);
                await ctx.Tick("sync");
                ctx.Set(csr.WrEn, false);
                Assert.Equal(0x0000_000Bu, (uint)ctx.Get(csr.RData));

                // WO: stores internally, always reads 0
                ctx.Set(csr.Addr, 0x10); ctx.Set(csr.WData, 0x0000_005Au); ctx.Set(csr.WrEn, true);
                await ctx.Tick("sync");
                ctx.Set(csr.WrEn, false);
                Assert.Equal(0x0000_0000u, (uint)ctx.Get(csr.RData));
                Assert.Equal(0x0000_005Au, (uint)ctx.Get(csr.Reg("TX_KICK")));
            });

            sim.Run();
        }

        // 2. Verify SystemRDL & C header emission.
        string csv = csr.EmitRegCheckCsv();
        string rdl = csr.EmitSystemRdl("Tang20KCsr");
        string hdr = csr.EmitCHeader("TANG20K");
        Assert.Contains("CTRL,0x00,32,0x00000001,RW,0x000000FF", csv);
        Assert.Contains("addrmap Tang20KCsr", rdl);
        Assert.Contains("#define TANG20K_BAUD_DIV_ADDR 0x14u", hdr);

        // 3. Live VeloFormal regcheck proving all 6 CSRs + cross-register non-aliasing!
        string? vfBin = ResolveVeloFormal();
        if (vfBin is null) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-regcheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string rtlPath = Path.Combine(tempRoot, "Tang20KCsr.v");
            string csvPath = Path.Combine(tempRoot, "Tang20KCsr.csv");
            await File.WriteAllTextAsync(rtlPath, MultiDomainVerilogEmitter.Emit(design));
            await File.WriteAllTextAsync(csvPath, csv);

            string evDir = Path.Combine(tempRoot, "ev-regcheck");
            var res = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "regcheck",
                RtlPath: rtlPath,
                EvidenceDirectory: evDir,
                SpecPath: csvPath,
                TopModule: "Tang20KCsr",
                Depth: 10,
                ExecutablePath: vfBin,
                ResetSignal: "sync_rst",
                ResetActiveLow: false,
                WrEnSignal: "wr_en",
                RdEnSignal: "rd_en",
                AddrSignal: "addr",
                WDataSignal: "wdata",
                RDataSignal: "rdata"));

            string logs = ReadLogs(evDir, "veloformal-regcheck");
            Assert.True(res.Status == CampaignStatus.Success,
                $"VeloFormal regcheck failed: {res.Status} - {res.Diagnostic}\n{logs}");
            output.WriteLine("[VeloFormal regcheck Tang20KCsr]\n" + logs);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UartTx_TransmitsExact8N1Frame_And_PassesVeloFormalAutocheck()
    {
        const int baudDiv = 4;
        var uart = new UartTx(defaultBaudDivisor: baudDiv);
        var design = RtlDesign.Elaborate(uart, name: "Tang20KUartTx");

        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(design, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);

            byte[] sent = [0xA5, 0x53];
            var received = new List<byte>();

            sim.AddTestbench(async ctx =>
            {
                ctx.Set(uart.BaudDiv, baudDiv);
                ctx.Set(uart.Valid, false);
                await ctx.Tick("sync");

                foreach (byte b in sent)
                {
                    Assert.Equal(1, ctx.Get(uart.Ready));
                    ctx.Set(uart.Data, b);
                    ctx.Set(uart.Valid, true);
                    await ctx.Tick("sync");
                    ctx.Set(uart.Valid, false);

                    // Sample start bit (must be 0)
                    Assert.Equal(0, ctx.Get(uart.TxPin));
                    for (int t = 0; t < baudDiv; t++) await ctx.Tick("sync");

                    // Sample 8 data bits LSB-first
                    int decoded = 0;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if (ctx.Get(uart.TxPin) != 0) decoded |= (1 << bit);
                        for (int t = 0; t < baudDiv; t++) await ctx.Tick("sync");
                    }

                    // Sample stop bit (must be 1)
                    Assert.Equal(1, ctx.Get(uart.TxPin));
                    for (int t = 0; t < baudDiv; t++) await ctx.Tick("sync");

                    received.Add((byte)decoded);
                }
            });

            sim.Run();
            Assert.Equal(sent, received);
        }

        string? vfBin = ResolveVeloFormal();
        if (vfBin is null) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-autocheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string rtlPath = Path.Combine(tempRoot, "Tang20KUartTx.v");
            await File.WriteAllTextAsync(rtlPath, MultiDomainVerilogEmitter.Emit(design));

            string evDir = Path.Combine(tempRoot, "ev-autocheck");
            var res = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "autocheck",
                RtlPath: rtlPath,
                EvidenceDirectory: evDir,
                TopModule: "Tang20KUartTx",
                Depth: 12,
                ExecutablePath: vfBin));

            string logs = ReadLogs(evDir, "veloformal-autocheck");
            Assert.True(res.Status == CampaignStatus.Success,
                $"VeloFormal autocheck failed: {res.Status} - {res.Diagnostic}\n{logs}");
            output.WriteLine("[VeloFormal autocheck Tang20KUartTx]\n" + logs);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task VeloFormal_Equiv_ProvesPipelinedVsGoldRtlEquivalent_And_GeneratesHtmlReport()
    {
        string? vfBin = ResolveVeloFormal();
        if (vfBin is null) return;

        // Gold: single-cycle combinational MAC: y = (a * b + c)[15:0]
        var aG = RtlSignal.Unsigned(8, "a");
        var bG = RtlSignal.Unsigned(8, "b");
        var cG = RtlSignal.Unsigned(16, "c");
        var yG = RtlSignal.Unsigned(16, "y");
        var goldDesign = RtlDesign.Elaborate(new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("sync", resetLess: true));
            var dummy = RtlSignal.Bit("keep_clk");
            m.Sync.Next(dummy, 1);
            m.Comb.Drive(yG, ((aG * bG) + cG).Resize(Shape.Unsigned(16)));
            return m;
        }), ports: [aG, bG, cG, yG], name: "MacGold");

        // Gate: 2-stage pipelined MAC (stage 1 registers prod & c, stage 2 registers sum)
        var aP = RtlSignal.Unsigned(8, "a");
        var bP = RtlSignal.Unsigned(8, "b");
        var cP = RtlSignal.Unsigned(16, "c");
        var yP = RtlSignal.Unsigned(16, "y");
        var pipeDesign = RtlDesign.Elaborate(new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain("sync", resetLess: true));
            var prodReg = RtlSignal.Unsigned(16, "prod_s1");
            var cReg = RtlSignal.Unsigned(16, "c_s1");
            var sumReg = RtlSignal.Unsigned(16, "sum_s2");
            m.Sync.Next(prodReg, (aP * bP).Resize(Shape.Unsigned(16)));
            m.Sync.Next(cReg, cP);
            m.Sync.Next(sumReg, (prodReg + cReg).Resize(Shape.Unsigned(16)));
            m.Comb.Drive(yP, sumReg);
            return m;
        }), ports: [aP, bP, cP, yP], name: "MacPipe2");

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-equiv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string goldV = Path.Combine(tempRoot, "MacGold.v");
            string gateV = Path.Combine(tempRoot, "MacPipe2.v");
            await File.WriteAllTextAsync(goldV, MultiDomainVerilogEmitter.Emit(goldDesign));
            await File.WriteAllTextAsync(gateV, MultiDomainVerilogEmitter.Emit(pipeDesign));

            string equivEv = Path.Combine(tempRoot, "ev-equiv");
            var equivRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "equiv",
                RtlPath: goldV,
                GateRtlPath: gateV,
                TopModule: "MacGold",
                GateTopModule: "MacPipe2",
                LatencyGold: 2,
                SkipCycles: 2,
                Depth: 12,
                EvidenceDirectory: equivEv,
                ExecutablePath: vfBin));

            string equivLogs = ReadLogs(equivEv, "veloformal-equiv");
            Assert.True(equivRes.Status == CampaignStatus.Success,
                $"VeloFormal equiv failed: {equivRes.Status} - {equivRes.Diagnostic}\n{equivLogs}\n--- GOLD ---\n{await File.ReadAllTextAsync(goldV)}\n--- GATE ---\n{await File.ReadAllTextAsync(gateV)}");
            output.WriteLine("[VeloFormal equiv MacGold vs MacPipe2 (latency=2)]\n" + equivLogs);

            // Also verify interactive HTML Sign-Off Dashboard (--report) generation!
            var arb = new RoundRobinArbiter(4);
            var arbDesign = RtlDesign.Elaborate(arb, name: "Arb4Report");
            string arbV = Path.Combine(tempRoot, "Arb4Report.v");
            string arbVfc = Path.Combine(tempRoot, "Arb4Report.vfc");
            string htmlPath = Path.Combine(tempRoot, "signoff-dashboard.html");
            await File.WriteAllTextAsync(arbV, MultiDomainVerilogEmitter.Emit(arbDesign));
            await File.WriteAllTextAsync(arbVfc, VeloFormalContractEmitter.EmitRoundRobinArbiterContract("Arb4Report", 4));

            string repEv = Path.Combine(tempRoot, "ev-report");
            var repRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "contract",
                RtlPath: arbV,
                SpecPath: arbVfc,
                TopModule: "Arb4Report",
                Depth: 10,
                ReportPath: htmlPath,
                EvidenceDirectory: repEv,
                ExecutablePath: vfBin));

            Assert.True(repRes.Status == CampaignStatus.Success,
                $"VeloFormal HTML report failed: {repRes.Status} - {repRes.Diagnostic}\n{ReadLogs(repEv, "veloformal-contract")}");
            Assert.True(File.Exists(htmlPath));
            string html = await File.ReadAllTextAsync(htmlPath);
            Assert.Contains("<svg", html, StringComparison.OrdinalIgnoreCase);
            output.WriteLine($"[VeloFormal HTML Sign-Off Dashboard] Generated {html.Length} bytes with embedded SVG waveforms.");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Tang20KProofSoc_BuildsRealTangNano20KAndTangPrimer20KBitstreams()
    {
        // Railway preflight check: invalid inputs must fail without creating evidence dir.
        string badEv = Path.Combine(Path.GetTempPath(), "sharphdl-gowin-bad-" + Guid.NewGuid().ToString("N"));
        var badRes = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
            "/no/such/file.il", "/no/such/file.cst", "Top", "GW2AR-LV18QN88C8/I7", "GW2A-18C", 27.0, badEv));
        Assert.Equal(CampaignStatus.InvalidInput, badRes.Campaign.Status);
        Assert.False(Directory.Exists(badEv));

        string? toolDir = ResolveGowinToolchainDir();
        if (toolDir == "__MISSING__")
            return; // Gowin toolchain (nextpnr-himbaechel + gowin_pack) not installed on this host.

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-tang20k-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Tang Nano 20K (GW2AR-LV18QN88C8/I7, 27 MHz)
            var nano = new TangNano20KPlatform();
            var nanoPkg = nano.Build(new Tang20KProofSoc(), "TangNano20KProofSoc");
            Assert.Equal(BoardConstraintFormat.GowinCst, nanoPkg.ConstraintFormat);
            Assert.Contains("IO_LOC \"sync_clk\" 4;", nanoPkg.Constraints);

            string nanoIl = Path.Combine(tempRoot, "TangNano20KProofSoc.il");
            string nanoCst = Path.Combine(tempRoot, "TangNano20KProofSoc.cst");
            await File.WriteAllTextAsync(nanoIl, RtlilEmitter.Emit(nanoPkg.Design));
            await File.WriteAllTextAsync(nanoCst, nanoPkg.Constraints);

            string nanoEv = Path.Combine(tempRoot, "nano20k-ev");
            var nanoRes = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
                nanoIl, nanoCst, "TangNano20KProofSoc", nanoPkg.Device, nanoPkg.Family!, nanoPkg.ClockFrequencyMHz,
                nanoEv, ToolchainBinDirectory: toolDir));

            Assert.True(nanoRes.Campaign.Status == CampaignStatus.Success,
                $"Tang Nano 20K build failed at {nanoRes.Campaign.Stage}: {nanoRes.Campaign.Status} - {nanoRes.Campaign.Diagnostic}\n" +
                $"STDERR:\n{(nanoRes.Campaign.StageEvidenceDirectory is not null && File.Exists(Path.Combine(nanoRes.Campaign.StageEvidenceDirectory, "stderr.bin")) ? File.ReadAllText(Path.Combine(nanoRes.Campaign.StageEvidenceDirectory, "stderr.bin")) : "")}");
            Assert.NotNull(nanoRes.BitstreamPath);
            Assert.True(File.Exists(nanoRes.BitstreamPath));
            long nanoBytes = new FileInfo(nanoRes.BitstreamPath!).Length;
            Assert.True(nanoBytes > 0);
            Assert.True(nanoRes.LutCount > 0 && nanoRes.DffCount > 0);
            Assert.True(nanoRes.MaxFrequencyMHz > nanoPkg.ClockFrequencyMHz,
                $"Tang Nano 20K Fmax {nanoRes.MaxFrequencyMHz} MHz <= {nanoPkg.ClockFrequencyMHz} MHz");
            output.WriteLine($"[Tang Nano 20K GW2AR-LV18QN88C8/I7] Fmax={nanoRes.MaxFrequencyMHz:F2} MHz (target 27 MHz), LUTs={nanoRes.LutCount}, DFFs={nanoRes.DffCount}, Bitstream(.fs)={nanoBytes} bytes");

            // 2. Tang Primer 20K Dock/Lite (GW2A-LV18PG256C8/I7, 27 MHz)
            var primer = new TangPrimer20KPlatform();
            var primerPkg = primer.Build(new Tang20KProofSoc(), "TangPrimer20KProofSoc");
            Assert.Contains("IO_LOC \"sync_clk\" H11;", primerPkg.Constraints);

            string primerIl = Path.Combine(tempRoot, "TangPrimer20KProofSoc.il");
            string primerCst = Path.Combine(tempRoot, "TangPrimer20KProofSoc.cst");
            await File.WriteAllTextAsync(primerIl, RtlilEmitter.Emit(primerPkg.Design));
            await File.WriteAllTextAsync(primerCst, primerPkg.Constraints);

            string primerEv = Path.Combine(tempRoot, "primer20k-ev");
            var primerRes = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
                primerIl, primerCst, "TangPrimer20KProofSoc", primerPkg.Device, primerPkg.Family!, primerPkg.ClockFrequencyMHz,
                primerEv, ToolchainBinDirectory: toolDir));

            Assert.True(primerRes.Campaign.Status == CampaignStatus.Success,
                $"Tang Primer 20K build failed at {primerRes.Campaign.Stage}: {primerRes.Campaign.Status} - {primerRes.Campaign.Diagnostic}\n" +
                $"STDERR:\n{(primerRes.Campaign.StageEvidenceDirectory is not null && File.Exists(Path.Combine(primerRes.Campaign.StageEvidenceDirectory, "stderr.bin")) ? File.ReadAllText(Path.Combine(primerRes.Campaign.StageEvidenceDirectory, "stderr.bin")) : "")}");
            Assert.NotNull(primerRes.BitstreamPath);
            Assert.True(File.Exists(primerRes.BitstreamPath));
            long primerBytes = new FileInfo(primerRes.BitstreamPath!).Length;
            Assert.True(primerBytes > 0);
            Assert.True(primerRes.LutCount > 0 && primerRes.DffCount > 0);
            Assert.True(primerRes.MaxFrequencyMHz > primerPkg.ClockFrequencyMHz,
                $"Tang Primer 20K Fmax {primerRes.MaxFrequencyMHz} MHz <= {primerPkg.ClockFrequencyMHz} MHz");
            output.WriteLine($"[Tang Primer 20K GW2A-LV18PG256C8/I7] Fmax={primerRes.MaxFrequencyMHz:F2} MHz (target 27 MHz), LUTs={primerRes.LutCount}, DFFs={primerRes.DffCount}, Bitstream(.fs)={primerBytes} bytes");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class LambdaElaboratable(Func<RtlModule> build) : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform) => build();
    }
}
