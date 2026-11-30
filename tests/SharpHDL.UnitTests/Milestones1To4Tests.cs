using System.Linq.Expressions;
using System.Numerics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpHDL.Core.Rtl;
using SharpHDL.Generators;
using SharpHDL.HLS;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;
using Xunit;
using Xunit.Abstractions;

namespace SharpHDL.UnitTests;

[RtlCsrBank]
[RtlCsrField("CTRL", 0x00, 0x0000_0001u, CsrAccess.RW, 0x0000_00FFu)]
[RtlCsrField("VERSION", 0x04, 0x2026_2020u, CsrAccess.RO)]
[RtlCsrField("IRQ_FLAGS", 0x08, 0x0000_000Fu, CsrAccess.W1C, 0x0000_000Fu)]
[RtlCsrField("TX_DATA", 0x0C, 0x0000_0000u, CsrAccess.WO, 0x0000_00FFu)]
public sealed partial class GeneratedTangCsrBank;

public sealed class Milestones1To4Tests(ITestOutputHelper output)
{
    private static string? ResolveVeloFormal()
    {
        string? bin = Environment.GetEnvironmentVariable("VELOFORMAL_BIN");
        if (string.IsNullOrWhiteSpace(bin))
            bin = BuildCampaign.ResolveExecutable("veloformal");
        return !string.IsNullOrWhiteSpace(bin) && File.Exists(bin) ? bin : null;
    }

    private static string? ResolveToolchainDir()
    {
        string? dir = Environment.GetEnvironmentVariable("GOWIN_TOOLCHAIN_BIN");
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            return dir;
        return null;
    }

    private static string ReadLogs(string evDir, string subDir)
    {
        string dir = Path.Combine(evDir, subDir);
        string so = Path.Combine(dir, "stdout.bin");
        string se = Path.Combine(dir, "stderr.bin");
        return (File.Exists(so) ? File.ReadAllText(so) : "") + "\n" + (File.Exists(se) ? File.ReadAllText(se) : "");
    }

    [Fact]
    public async Task Rv32iCore_BootsFirmware_ComputesSum55_TransmitsOkOverUart_InJitAndVerilator()
    {
        const int simBaudDiv = 4;
        var nano = new TangNano20KPlatform();
        var pkg = nano.Build(new Tang20KRv32Soc(defaultBaudDivisor: simBaudDiv), "TangNano20KRv32Soc");

        var uartTxPort = pkg.Design.Top.Ports.Single(p => p.Signal.Name == "uart_tx_0").Signal;
        var uartRxPort = pkg.Design.Top.Ports.Single(p => p.Signal.Name == "uart_rx_0").Signal;
        var ledPorts = Enumerable.Range(0, 6)
            .Select(i => pkg.Design.Top.Ports.Single(p => p.Signal.Name == $"led_{i}").Signal)
            .ToArray();

        // 1. Run RV32I SoC firmware in BOTH interpreted and compiled 64-bit JIT modes!
        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(pkg.Design, compiled: compiled);
            Assert.Equal(compiled, sim.IsCompiled);
            sim.AddClock("sync", periodPs: 10_000);

            var decodedBytes = new List<byte>();
            int observedLeds = 0;

            sim.AddTestbench(async ctx =>
            {
                ctx.Set(uartRxPort, true); // Idle high
                int cycles = 0;
                while (decodedBytes.Count < 3 && cycles < 2000)
                {
                    await ctx.Tick("sync");
                    cycles++;
                    if (ctx.Get(uartTxPort) == 0)
                    {
                        // Start bit detected: step to mid-bit of bit 0 (1.5 bit times = 6 cycles)
                        for (int k = 0; k < simBaudDiv + simBaudDiv / 2; k++) { await ctx.Tick("sync"); cycles++; }
                        int val = 0;
                        for (int bit = 0; bit < 8; bit++)
                        {
                            if (ctx.Get(uartTxPort) != 0) val |= (1 << bit);
                            for (int k = 0; k < simBaudDiv; k++) { await ctx.Tick("sync"); cycles++; }
                        }
                        Assert.Equal(1, ctx.Get(uartTxPort)); // Stop bit high!
                        decodedBytes.Add((byte)val);
                    }
                }

                // Active-low Tang 20K LEDs reflect LED_OUT = 55 (0x37 = 0b110111)
                for (int i = 0; i < 6; i++)
                    if (ctx.Get(ledPorts[i]) == 0) observedLeds |= (1 << i);
            });

            sim.Run();
            Assert.Equal("OK\n", Encoding.ASCII.GetString(decodedBytes.ToArray()));
            Assert.Equal(55, observedLeds);
        }

        // 2. Run LIVE Verilator 5.055 C++ simulation of the exact same emitted Verilog RV32I SoC!
        string? toolDir = ResolveToolchainDir();
        bool hasVerilator = (toolDir is not null && File.Exists(Path.Combine(toolDir, "verilator")))
                         || BuildCampaign.ResolveExecutable("verilator") is not null;
        if (!hasVerilator) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-verilator-rv32-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string verilogPath = Path.Combine(tempRoot, "TangNano20KRv32Soc.v");
            string tbCppPath = Path.Combine(tempRoot, "tb_rv32.cpp");
            await File.WriteAllTextAsync(verilogPath, MultiDomainVerilogEmitter.Emit(pkg.Design));
            await File.WriteAllTextAsync(tbCppPath, """
                #include <cstdio>
                #include <string>
                #include "VTangNano20KRv32Soc.h"
                #include "verilated.h"

                int main(int argc, char** argv) {
                    Verilated::commandArgs(argc, argv);
                    auto* top = new VTangNano20KRv32Soc;
                    top->sync_clk = 0;
                    top->uart_rx_0 = 1;
                    auto tick = [&]() {
                        top->sync_clk = 1; top->eval();
                        top->sync_clk = 0; top->eval();
                    };
                    std::string out;
                    const int baud = 4;
                    for (int cyc = 0; cyc < 2000 && out.size() < 3; ) {
                        tick(); cyc++;
                        if (top->uart_tx_0 == 0) {
                            for (int k = 0; k < baud + baud / 2; k++) { tick(); cyc++; }
                            int b = 0;
                            for (int bit = 0; bit < 8; bit++) {
                                if (top->uart_tx_0) b |= (1 << bit);
                                for (int k = 0; k < baud; k++) { tick(); cyc++; }
                            }
                            out.push_back((char)b);
                        }
                    }
                    int leds = (!top->led_0) | ((!top->led_1) << 1) | ((!top->led_2) << 2)
                             | ((!top->led_3) << 3) | ((!top->led_4) << 4) | ((!top->led_5) << 5);
                    std::printf("UART=%s LEDS=%d\n", out.c_str(), leds);
                    delete top;
                    return (out == "OK\n" && leds == 55) ? 0 : 1;
                }
                """);

            string evDir = Path.Combine(tempRoot, "ev-verilator");
            var vRes = await VerilatorRunner.RunAsync(new VerilatorRequest(
                Mode: "sim",
                RtlPath: verilogPath,
                TopModule: "TangNano20KRv32Soc",
                EvidenceDirectory: evDir,
                TestbenchCppPath: tbCppPath,
                ToolchainBinDirectory: toolDir));

            Assert.True(vRes.Campaign.Status == CampaignStatus.Success,
                $"Verilator RV32I SoC failed at {vRes.Campaign.Stage}: {vRes.Campaign.Diagnostic}\n{ReadLogs(evDir, "stage-verilator-build")}\n{ReadLogs(evDir, "stage-verilator-run")}");
            Assert.Contains("LEDS=55", vRes.SimulationStdout);
            output.WriteLine($"[Verilator 5.055 C++ RV32I SoC] {vRes.SimulationStdout?.Trim()}");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Tang20KRv32Soc_BuildsRealTangNano20KAndTangPrimer20KBitstreams_And_PassesVeloFormal()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-rv32-tang20k-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. VeloFormal verification of RV32I x0==0 invariant, CSR regcheck, and peripheral autocheck.
            string? vfBin = ResolveVeloFormal();
            if (vfBin is not null)
            {
                // Prove Rv32iCore x0==0 invariant via auto-emitted .vfc contract!
                var cpu = new Rv32iCore();
                var cpuDesign = RtlDesign.Elaborate(cpu, name: "SharpRv32Core");
                string cpuV = Path.Combine(tempRoot, "SharpRv32Core.v");
                string cpuVfc = Path.Combine(tempRoot, "SharpRv32Core.vfc");
                await File.WriteAllTextAsync(cpuV, MultiDomainVerilogEmitter.Emit(cpuDesign));
                await File.WriteAllTextAsync(cpuVfc, VeloFormalContractEmitter.EmitFromDesign(cpuDesign, "SharpRv32Contract"));

                string cpuEv = Path.Combine(tempRoot, "ev-rv32-contract");
                var cpuRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                    Mode: "contract", RtlPath: cpuV, SpecPath: cpuVfc, TopModule: "SharpRv32Core",
                    Depth: 8, EvidenceDirectory: cpuEv, ExecutablePath: vfBin));
                Assert.True(cpuRes.Status == CampaignStatus.Success,
                    $"VeloFormal RV32I x0 contract failed: {cpuRes.Diagnostic}\n{ReadLogs(cpuEv, "veloformal-contract")}");
                output.WriteLine("[VeloFormal SharpRv32Core]\n" + ReadLogs(cpuEv, "veloformal-contract"));

                // Prove RV32 SoC CSR map via regcheck!
                var csr = new CsrRegisterBank(Tang20KRv32Soc.SocCsrMap);
                var csrDesign = RtlDesign.Elaborate(csr, name: "Rv32SocCsr");
                string csrV = Path.Combine(tempRoot, "Rv32SocCsr.v");
                string csrCsv = Path.Combine(tempRoot, "Rv32SocCsr.csv");
                await File.WriteAllTextAsync(csrV, MultiDomainVerilogEmitter.Emit(csrDesign));
                await File.WriteAllTextAsync(csrCsv, csr.EmitRegCheckCsv());

                string csrEv = Path.Combine(tempRoot, "ev-rv32-regcheck");
                var csrRes = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                    Mode: "regcheck", RtlPath: csrV, SpecPath: csrCsv, TopModule: "Rv32SocCsr",
                    Depth: 10, EvidenceDirectory: csrEv, ExecutablePath: vfBin,
                    ResetSignal: "sync_rst", ResetActiveLow: false,
                    WrEnSignal: "wr_en", RdEnSignal: "rd_en", AddrSignal: "addr", WDataSignal: "wdata", RDataSignal: "rdata"));
                Assert.True(csrRes.Status == CampaignStatus.Success,
                    $"VeloFormal Rv32SocCsr regcheck failed: {csrRes.Diagnostic}\n{ReadLogs(csrEv, "veloformal-regcheck")}");
                output.WriteLine("[VeloFormal Rv32SocCsr regcheck]\n" + ReadLogs(csrEv, "veloformal-regcheck"));

                // Autocheck UartRx & SpiMaster
                foreach (var (name, comp) in new (string, Component)[] { ("UartRx", new UartRx(8)), ("SpiMaster", new SpiMaster(2)) })
                {
                    var d = RtlDesign.Elaborate(comp, name: name);
                    string v = Path.Combine(tempRoot, $"{name}.v");
                    await File.WriteAllTextAsync(v, MultiDomainVerilogEmitter.Emit(d));
                    string ev = Path.Combine(tempRoot, $"ev-ac-{name}");
                    var ac = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                        Mode: "autocheck", RtlPath: v, TopModule: name, Depth: 10, EvidenceDirectory: ev, ExecutablePath: vfBin));
                    Assert.True(ac.Status == CampaignStatus.Success, $"Autocheck {name} failed: {ac.Diagnostic}\n{ReadLogs(ev, "veloformal-autocheck")}");
                }
            }

            // 2. Build REAL Tang Nano 20K & Tang Primer 20K .fs bitstreams for the full RV32I SoC!
            string? toolDir = ResolveToolchainDir();
            bool hasGowin = (toolDir is not null && File.Exists(Path.Combine(toolDir, "nextpnr-himbaechel")))
                         || BuildCampaign.ResolveExecutable("nextpnr-himbaechel") is not null;
            if (!hasGowin) return;

            foreach (var (label, plat) in new (string, BoardPlatform)[]
            {
                ("Tang Nano 20K", new TangNano20KPlatform()),
                ("Tang Primer 20K", new TangPrimer20KPlatform())
            })
            {
                string top = $"{plat.Name}Rv32Soc";
                var pkg = plat.Build(new Tang20KRv32Soc(), top);
                string il = Path.Combine(tempRoot, $"{top}.il");
                string cst = Path.Combine(tempRoot, $"{top}.cst");
                await File.WriteAllTextAsync(il, RtlilEmitter.Emit(pkg.Design));
                await File.WriteAllTextAsync(cst, pkg.Constraints);

                string ev = Path.Combine(tempRoot, $"ev-{top}");
                var res = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
                    il, cst, top, pkg.Device, pkg.Family!, pkg.ClockFrequencyMHz, ev, ToolchainBinDirectory: toolDir));

                Assert.True(res.Campaign.Status == CampaignStatus.Success,
                    $"{label} RV32I SoC build failed at {res.Campaign.Stage}: {res.Campaign.Diagnostic}\n{ReadLogs(ev, "stage-nextpnr-himbaechel")}\n{ReadLogs(ev, "stage-yosys")}");
                long fsBytes = new FileInfo(res.BitstreamPath!).Length;
                Assert.True(fsBytes > 0);
                Assert.True(res.LutCount > 100 && res.DffCount > 50);
                Assert.True(res.MaxFrequencyMHz > pkg.ClockFrequencyMHz,
                    $"{label} RV32I Fmax {res.MaxFrequencyMHz} MHz <= 27 MHz");
                output.WriteLine($"[{label} RV32I SoC ({pkg.Device})] Fmax={res.MaxFrequencyMHz:F2} MHz (target 27 MHz), LUTs={res.LutCount}, DFFs={res.DffCount}, Bitstream(.fs)={fsBytes} bytes");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CilToRtlBridge_CompilesCSharpExpression_And_ProvesEquivWithVeloFormal()
    {
        // Compile a 3-stage C# arithmetic/bitwise accelerator expression directly into RTL!
        Expression<Func<uint, uint, uint, uint, uint>> kernel = (a, b, c, d) => ((a * b) + c) ^ d;
        var widths = new Dictionary<string, int> { ["a"] = 8, ["b"] = 8, ["c"] = 16, ["d"] = 16 };
        var pair = CilToRtlBridge.CompileExpression(kernel, widths, resultWidth: 16);
        Assert.Equal(3, pair.LatencyCycles);

        // Verify ElasticStreamWrapper under backpressure in 64-bit JIT simulation!
        var streamDesign = RtlDesign.Elaborate(pair.ElasticStreamWrapper, name: "CilElasticKernel");
        var sim = new AsyncRtlSimulator(streamDesign, compiled: true);
        Assert.True(sim.IsCompiled);
        sim.AddClock("sync", periodPs: 10_000);

        var inPort = pair.ElasticStreamWrapper.Ports.Sub("in");
        var outPort = pair.ElasticStreamWrapper.Ports.Sub("out");
        (uint A, uint B, uint C, uint D)[] vectors =
        [
            (3, 7, 10, 0x1234),
            (15, 12, 5, 0x00FF),
            (20, 4, 100, 0xAAAA),
            (9, 9, 1, 0x5555)
        ];
        var expected = vectors.Select(v => (BigInteger)((((v.A * v.B) + v.C) ^ v.D) & 0xFFFFu)).ToList();
        var observed = new List<BigInteger>();

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(outPort.Signal("ready"), true);
            for (int i = 0; i < vectors.Length; i++)
            {
                var v = vectors[i];
                ulong packed = v.A | ((ulong)v.B << 8) | ((ulong)v.C << 16) | ((ulong)v.D << 32);
                ctx.Set(inPort.Signal("payload"), packed);
                ctx.Set(inPort.Signal("valid"), true);
                await ctx.Tick("sync");
                if (ctx.Get(outPort.Signal("valid")) != 0)
                    observed.Add(ctx.Get(outPort.Signal("payload")));
            }
            ctx.Set(inPort.Signal("valid"), false);
            for (int drain = 0; drain < 12 && observed.Count < vectors.Length; drain++)
            {
                await ctx.Tick("sync");
                if (ctx.Get(outPort.Signal("valid")) != 0)
                    observed.Add(ctx.Get(outPort.Signal("payload")));
            }
        });
        sim.Run();
        Assert.Equal(expected, observed);

        // Prove LIVE formal equivalence between C# GoldReference and 3-stage PipelinedImplementation!
        string? vfBin = ResolveVeloFormal();
        if (vfBin is null) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "sharphdl-cil-equiv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string goldV = Path.Combine(tempRoot, "CilGold.v");
            string pipeV = Path.Combine(tempRoot, "CilPipe3.v");
            await File.WriteAllTextAsync(goldV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.GoldReference, name: "CilGold")));
            await File.WriteAllTextAsync(pipeV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.PipelinedImplementation, name: "CilPipe3")));

            string evDir = Path.Combine(tempRoot, "ev-cil-equiv");
            var res = await VeloFormalRunner.RunAsync(new VeloFormalRequest(
                Mode: "equiv",
                RtlPath: goldV,
                GateRtlPath: pipeV,
                TopModule: "CilGold",
                GateTopModule: "CilPipe3",
                LatencyGold: pair.LatencyCycles,
                SkipCycles: pair.LatencyCycles,
                Depth: 12,
                EvidenceDirectory: evDir,
                ExecutablePath: vfBin));

            string logs = ReadLogs(evDir, "veloformal-equiv");
            Assert.True(res.Status == CampaignStatus.Success, $"CIL equiv failed: {res.Diagnostic}\n{logs}");
            output.WriteLine($"[VeloFormal CIL-to-RTL equiv (latency={pair.LatencyCycles})]\n{logs}");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RoslynGenerator_EmitsTypedCsrBank_And_ReportsCompileTimeDiagnosticsSHDL001To004()
    {
        // 1. Verify [RtlCsrBank] generated class works seamlessly with SharpHDL.Core.Rtl + simulation!
        var csr = new GeneratedTangCsrBank();
        Assert.Equal(4, GeneratedTangCsrBank.Specs.Length);
        Assert.Contains("VERSION,0x04,32,0x20262020,RO,0xFFFFFFFF", csr.EmitRegCheckCsv());
        Assert.Contains("addrmap GeneratedTangCsrBank", csr.EmitSystemRdl());
        Assert.Contains("#define GENERATEDTANGCSRBANK_TX_DATA_ADDR 0x0Cu", csr.EmitCHeader());

        var design = RtlDesign.Elaborate(csr.Bank, name: "GenCsr");
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);
        sim.AddTestbench(async ctx =>
        {
            ctx.Set(csr.Bank.Addr, 0x04);
            Assert.Equal(0x2026_2020u, (uint)ctx.Get(csr.Bank.RData));
            ctx.Set(csr.Bank.Addr, 0x08);
            ctx.Set(csr.Bank.WData, 0x05u);
            ctx.Set(csr.Bank.WrEn, true);
            await ctx.Tick("sync");
            ctx.Set(csr.Bank.WrEn, false);
            Assert.Equal(0x0Au, (uint)ctx.Get(csr.IRQ_FLAGS));
        });
        sim.Run();

        // 2. Verify Roslyn compile-time diagnostics SHDL001, SHDL002, SHDL003, SHDL004 fire!
        string brokenSource = """
            using SharpHDL.Core.Rtl;
            namespace BadTest;

            [RtlStruct]
            [RtlField("Dup", 4)]
            [RtlField("Dup", 4)]
            [RtlField("Zero", 0)]
            public partial class BadStruct;

            [RtlCsrBank]
            [RtlCsrField("A", 0x00, 0, CsrAccess.RW)]
            [RtlCsrField("B", 0x00, 0, CsrAccess.RO)]
            public partial class BadCsr;

            [RtlStruct]
            [RtlField("X", 4)]
            public class NonPartialStruct;
            """;

        var tree = CSharpSyntaxTree.ParseText(brokenSource);
        var refs = new MetadataReference[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(RtlStructAttribute).Assembly.Location)
        };
        var compilation = CSharpCompilation.Create("DiagTest", [tree], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new RtlSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);

        var ids = diagnostics.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SHDL001", ids); // Duplicate field
        Assert.Contains("SHDL002", ids); // Invalid width 0
        Assert.Contains("SHDL003", ids); // Duplicate CSR address 0x00
        Assert.Contains("SHDL004", ids); // Missing partial modifier
    }

    [Fact]
    public void Peripherals_UartLoopbackWithClockDrift_SpiMaster_Ws2812_And_GowinRpllBlackbox()
    {
        // 1. Multi-clock UART TX -> RX loopback under ~2% clock drift (matching UartFraming.dfy!).
        var tx = new UartTx(defaultBaudDivisor: 16, domain: "tx_dom", prefix: "tx");
        var rx = new UartRx(defaultBaudDivisor: 16, domain: "rx_dom", prefix: "rx");
        var uartLoopDesign = RtlDesign.Elaborate(new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.Submodules["tx"] = tx;
            m.Submodules["rx"] = rx;
            m.Comb.Drive(rx.RxPin, tx.TxPin);
            return m;
        }), ports: [tx.Data, tx.Valid, tx.Ready, tx.BaudDiv, rx.BaudDiv, rx.Data, rx.Valid, rx.FramingError], name: "UartDriftLoop");

        var sim = new AsyncRtlSimulator(uartLoopDesign, compiled: true);
        sim.AddClock("tx_dom", periodPs: 10_000); // 100.0 MHz
        sim.AddClock("rx_dom", periodPs: 10_200); //  98.04 MHz (+2% period drift!)

        byte[] txBytes = [0x55, 0xA3, 0x7E];
        var rxBytes = new List<byte>();

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(tx.BaudDiv, 16);
            ctx.Set(rx.BaudDiv, 16);
            await ctx.Tick("tx_dom");
            foreach (byte b in txBytes)
            {
                while (ctx.Get(tx.Ready) == 0) await ctx.Tick("tx_dom");
                ctx.Set(tx.Data, b);
                ctx.Set(tx.Valid, true);
                await ctx.Tick("tx_dom");
                ctx.Set(tx.Valid, false);
                for (int gap = 0; gap < 200; gap++) await ctx.Tick("tx_dom");
            }
        });

        sim.AddTestbench(async ctx =>
        {
            for (int c = 0; c < 900 && rxBytes.Count < txBytes.Length; c++)
            {
                await ctx.Tick("rx_dom");
                Assert.Equal(0, ctx.Get(rx.FramingError));
                if (ctx.Get(rx.Valid) != 0)
                    rxBytes.Add((byte)ctx.Get(rx.Data));
            }
        });
        sim.Run();
        Assert.Equal(txBytes, rxBytes);

        // 2. SpiMaster full-duplex loopback (MOSI -> MISO).
        var spi = new SpiMaster(clockDivider: 2);
        var spiDesign = RtlDesign.Elaborate(new LambdaElaboratable(() =>
        {
            var m = new RtlModule();
            m.Submodules["spi"] = spi;
            m.Comb.Drive(spi.Miso, spi.Mosi);
            return m;
        }), ports: [spi.TxData, spi.Start, spi.Busy, spi.Done, spi.RxData, spi.CsN], name: "SpiLoop");

        var spiSim = new AsyncRtlSimulator(spiDesign, compiled: true);
        spiSim.AddClock("sync", periodPs: 10_000);
        byte spiGot = 0;
        spiSim.AddTestbench(async ctx =>
        {
            ctx.Set(spi.TxData, 0xA5);
            ctx.Set(spi.Start, true);
            await ctx.Tick("sync");
            ctx.Set(spi.Start, false);
            for (int i = 0; i < 100 && ctx.Get(spi.Done) == 0; i++)
                await ctx.Tick("sync");
            Assert.Equal(1, ctx.Get(spi.Done));
            spiGot = (byte)ctx.Get(spi.RxData);
        });
        spiSim.Run();
        Assert.Equal(0xA5, spiGot);

        // 3. Ws2812Driver emits pulses and completes reset back to Ready.
        var ws = new Ws2812Driver(t0HighCycles: 2, t1HighCycles: 4, bitCycles: 6, resetCycles: 8);
        var wsDesign = RtlDesign.Elaborate(ws, name: "Ws2812Test");
        var wsSim = new AsyncRtlSimulator(wsDesign, compiled: true);
        wsSim.AddClock("sync", periodPs: 10_000);
        int highCount = 0;
        wsSim.AddTestbench(async ctx =>
        {
            ctx.Set(ws.GrbColor, 0xFF0000); // 8 ones (8*4=32 high) + 16 zeros (16*2=32 high)
            ctx.Set(ws.Send, true);
            await ctx.Tick("sync");
            ctx.Set(ws.Send, false);
            for (int c = 0; c < 200; c++)
            {
                if (ctx.Get(ws.DataOut) != 0) highCount++;
                await ctx.Tick("sync");
                if (c > 10 && ctx.Get(ws.Ready) != 0) break;
            }
            Assert.Equal(1, ctx.Get(ws.Ready));
        });
        wsSim.Run();
        Assert.True(highCount > 50);

        // 4. GowinRpll emits valid Gowin rPLL blackbox in RTLIL and Verilog!
        var clkIn = RtlSignal.Bit("osc_27m");
        var clk54 = RtlSignal.Bit("clk_54m");
        var pllLock = RtlSignal.Bit("pll_lock");
        var pllDesign = RtlDesign.Elaborate(new GowinRpll(clkIn, clk54, pllLock), ports: [clkIn, clk54, pllLock], name: "Tang20KPll");
        string pllRtlil = RtlilEmitter.Emit(pllDesign);
        string pllVerilog = MultiDomainVerilogEmitter.Emit(pllDesign);
        Assert.Contains("cell \\rPLL \\u_gowin_rpll", pllRtlil);
        Assert.Contains("parameter \\FCLKIN \"27\"", pllRtlil);
        Assert.Contains("rPLL #(", pllVerilog);
        Assert.Contains(".DEVICE(\"GW2A-18C\")", pllVerilog);
    }

    private sealed class LambdaElaboratable(Func<RtlModule> build) : IElaboratable
    {
        public RtlModule Elaborate(IPlatform? platform) => build();
    }
}
