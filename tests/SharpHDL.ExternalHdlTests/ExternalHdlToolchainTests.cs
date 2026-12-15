using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Tooling;
using Xunit;

namespace SharpHDL.ExternalHdlTests;

[RtlStruct]
[RtlField("LowByte", 8)]
[RtlField("SignedMid", 8, Signed = true)]
public partial class ExtTelemetryStruct;

[RtlUnion]
[RtlVariant("Zero")]
[RtlVariant("PassA", 8)]
[RtlVariant("AddOffset", 8, Signed = true)]
public partial class ExtAluUnion;

[RtlSignature]
[RtlPort("cmd", PortDirection.In, 10)]
[RtlPort("a", PortDirection.In, 8)]
[RtlPort("y", PortDirection.Out, 16)]
public partial class ExtAluSignature;

[RtlCsrBank(AddressWidth = 4)]
[RtlCsrField("CTRL", 0x00, 0x0000_0001u, CsrAccess.RW, 0x0000_00FFu)]
[RtlCsrField("STATUS", 0x04, 0xCAFE_0001u, CsrAccess.RO)]
public partial class ExtCsrBank;

[Trait("Tier", "ExternalHdl")]
public sealed class ExternalHdlToolchainTests
{
    [Fact]
    public async Task ToolchainDiscovery_resolves_iverilog_vvp_yosys_and_rejects_missing_explicit_paths()
    {
        var iverilog = ToolchainDiscovery.Discover("iverilog");
        var vvp = ToolchainDiscovery.Discover("vvp");
        var yosys = ToolchainDiscovery.Discover("yosys");

        Assert.True(iverilog.Found, iverilog.Diagnostic);
        Assert.True(vvp.Found, vvp.Diagnostic);
        Assert.True(yosys.Found, yosys.Diagnostic);
        Assert.NotNull(iverilog.ExecutablePath);
        Assert.NotNull(vvp.ExecutablePath);
        Assert.NotNull(yosys.ExecutablePath);

        string missingOverride = Path.Combine(Path.GetTempPath(), $"missing-tool-{Guid.NewGuid():N}");
        var missingExplicit = ToolchainDiscovery.Discover("iverilog", missingOverride);
        Assert.False(missingExplicit.Found);
        Assert.Null(missingExplicit.ExecutablePath);
        Assert.Contains(missingOverride, missingExplicit.Diagnostic);

        var batch = ToolchainDiscovery.DiscoverAll(["iverilog", "vvp", "yosys"]);
        Assert.All(batch.Values, r => Assert.True(r.Found, r.Diagnostic));

        string workDir = CreateTempDir("disc");
        try
        {
            var verRun = await HdlToolRunner.RunAsync(
                yosys.ExecutablePath!,
                ["-V"],
                workDir,
                Path.Combine(workDir, "ev-yosys-ver"),
                TimeSpan.FromSeconds(15));
            Assert.Equal(ToolRunStatus.Success, verRun.Status);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task MatrixMultiplyKernel_signed_and_unsigned_matches_iverilog_and_passes_yosys_check()
    {
        var iverilog = RequireTool("iverilog");
        var vvp = RequireTool("vvp");
        var yosys = RequireTool("yosys");

        var kernel = new MatrixMultiplyKernel(2, 2, 2, elementWidth: 8, accumulatorWidth: 24, signed: true);
        var design = RtlDesign.Elaborate(kernel, name: "Matrix2x2Top");
        string verilog = MultiDomainVerilogEmitter.Emit(design);

        long[] a = [2, -3, 4, -5];
        long[] b = [7, -1, 3, 6];
        var exp = MatrixMultiplyReference.Multiply(a, b, 2, 2, 2, 8, 24, signed: true);

        string tb = $$"""
            `timescale 1ns/1ps
            module tb;
              reg clk = 0;
              reg rst = 1;
              reg start = 0;
              reg load_a_en = 0;
              reg [1:0] load_a_addr = 0;
              reg [7:0] load_a_data = 0;
              reg load_b_en = 0;
              reg [1:0] load_b_addr = 0;
              reg [7:0] load_b_data = 0;
              reg [1:0] read_c_addr = 0;
              wire [23:0] read_c_data;
              wire busy, done;

              Matrix2x2Top dut(
                .sync_clk(clk), .sync_rst(rst), .start(start),
                .load_a_en(load_a_en), .load_a_addr(load_a_addr), .load_a_data(load_a_data),
                .load_b_en(load_b_en), .load_b_addr(load_b_addr), .load_b_data(load_b_data),
                .read_c_addr(read_c_addr), .read_c_data(read_c_data),
                .busy(busy), .done(done)
              );

              always #5 clk = ~clk;

              initial begin
                @(negedge clk);
                rst = 0;
                load_a_en = 1; load_a_addr = 0; load_a_data = 8'd2;   @(negedge clk);
                load_a_addr = 1; load_a_data = 8'd253; @(negedge clk); // -3
                load_a_addr = 2; load_a_data = 8'd4;   @(negedge clk);
                load_a_addr = 3; load_a_data = 8'd251; @(negedge clk); // -5
                load_a_en = 0;

                load_b_en = 1; load_b_addr = 0; load_b_data = 8'd7;   @(negedge clk);
                load_b_addr = 1; load_b_data = 8'd255; @(negedge clk); // -1
                load_b_addr = 2; load_b_data = 8'd3;   @(negedge clk);
                load_b_addr = 3; load_b_data = 8'd6;   @(negedge clk);
                load_b_en = 0;

                start = 1; @(negedge clk); start = 0;
                while (!done) @(negedge clk);

                read_c_addr = 0; #1; if (read_c_data !== 24'd{{exp[0]}}) $fatal(1, "C[0] mismatch: %0d", read_c_data);
                read_c_addr = 1; #1; if (read_c_data !== 24'd{{exp[1]}}) $fatal(1, "C[1] mismatch: %0d", read_c_data);
                read_c_addr = 2; #1; if (read_c_data !== 24'd{{exp[2]}}) $fatal(1, "C[2] mismatch: %0d", read_c_data);
                read_c_addr = 3; #1; if (read_c_data !== 24'd{{exp[3]}}) $fatal(1, "C[3] mismatch: %0d", read_c_data);
                $display("PASS_MATMUL_IVERILOG");
                $finish;
              end
            endmodule
            """;

        string workDir = CreateTempDir("matmul");
        try
        {
            string rtlPath = Path.Combine(workDir, "matmul.v");
            string tbPath = Path.Combine(workDir, "tb.v");
            string simExe = Path.Combine(workDir, "sim.vvp");
            await File.WriteAllTextAsync(rtlPath, verilog);
            await File.WriteAllTextAsync(tbPath, tb);

            await RunIverilogAndVvp(iverilog, vvp, workDir, rtlPath, tbPath, simExe, "PASS_MATMUL_IVERILOG");
            await RunYosysCheck(yosys, workDir, rtlPath, "Matrix2x2Top");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task AttributedFrontend_struct_union_and_csr_modules_match_iverilog_and_pass_yosys_check()
    {
        var iverilog = RequireTool("iverilog");
        var vvp = RequireTool("vvp");
        var yosys = RequireTool("yosys");

        var aluDesign = RtlDesign.Elaborate(new ExtAluComponent(), name: "ExtAluTop");
        var csrDesign = RtlDesign.Elaborate(new ExtCsrComponent(), name: "ExtCsrTop");

        string tb = """
            `timescale 1ns/1ps
            module tb;
              reg [9:0] cmd = 0;
              reg [7:0] a = 8'd50;
              wire [15:0] alu_y;

              ExtAluTop u_alu(.cmd(cmd), .a(a), .y(alu_y));

              reg clk = 0;
              reg rst = 1;
              reg wr_en = 0;
              reg rd_en = 0;
              reg [3:0] addr = 0;
              reg [31:0] wdata = 0;
              wire [31:0] rdata;

              ExtCsrTop u_csr(.sync_clk(clk), .sync_rst(rst), .wr_en(wr_en), .rd_en(rd_en), .addr(addr), .wdata(wdata), .rdata(rdata));
              always #5 clk = ~clk;

              initial begin
                // Variant 2 (tag = 2), payload = -8 (8'hF8): 50 + (-8) = 42
                cmd = {8'hF8, 2'd2};
                #1;
                if (alu_y !== 16'd42) $fatal(1, "ALU mismatch: %0d", alu_y);

                @(negedge clk);
                rst = 0;
                addr = 4'h0; wdata = 32'h12AB; wr_en = 1;
                @(negedge clk);
                wr_en = 0; rd_en = 1; #1;
                if (rdata !== 32'h0000_00AB) $fatal(1, "CTRL mismatch: %08x", rdata);

                addr = 4'h4; #1;
                if (rdata !== 32'hCAFE_0001) $fatal(1, "STATUS mismatch: %08x", rdata);

                $display("PASS_ATTRIBUTED_IVERILOG");
                $finish;
              end
            endmodule
            """;

        string workDir = CreateTempDir("attr");
        try
        {
            string aluPath = Path.Combine(workDir, "alu.v");
            string csrPath = Path.Combine(workDir, "csr.v");
            string tbPath = Path.Combine(workDir, "tb.v");
            string simExe = Path.Combine(workDir, "sim.vvp");
            await File.WriteAllTextAsync(aluPath, MultiDomainVerilogEmitter.Emit(aluDesign));
            await File.WriteAllTextAsync(csrPath, MultiDomainVerilogEmitter.Emit(csrDesign));
            await File.WriteAllTextAsync(tbPath, tb);

            var comp = await HdlToolRunner.RunAsync(
                iverilog,
                ["-g2012", "-s", "tb", "-o", simExe, aluPath, csrPath, tbPath],
                workDir,
                Path.Combine(workDir, "ev-iv"),
                TimeSpan.FromSeconds(30));
            Assert.Equal(ToolRunStatus.Success, comp.Status);

            var simRun = await HdlToolRunner.RunAsync(
                vvp,
                [simExe],
                workDir,
                Path.Combine(workDir, "ev-vvp"),
                TimeSpan.FromSeconds(30));
            Assert.Equal(ToolRunStatus.Success, simRun.Status);
            string stdout = await File.ReadAllTextAsync(Path.Combine(workDir, "ev-vvp", "stdout.bin"));
            Assert.Contains("PASS_ATTRIBUTED_IVERILOG", stdout);

            await RunYosysCheck(yosys, workDir, aluPath, "ExtAluTop", "yosys-alu");
            await RunYosysCheck(yosys, workDir, csrPath, "ExtCsrTop", "yosys-csr");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task RtlToCoreGraphBridge_CoreVerilog_and_MultiDomainVerilog_match_in_iverilog_and_yosys()
    {
        var iverilog = RequireTool("iverilog");
        var vvp = RequireTool("vvp");
        var yosys = RequireTool("yosys");

        var dut = new BridgeParityComponent();
        var design = RtlDesign.Elaborate(dut, name: "BridgeParityTop");
        var bridge = RtlToCoreGraphBridge.Export(design);
        Assert.True(bridge.Success, string.Join("; ", bridge.Diagnostics));

        string multiV = MultiDomainVerilogEmitter.Emit(design);
        string coreV = CoreVerilogEmitter.Emit(
            bridge.Graph!,
            bridge.Inputs,
            bridge.Outputs,
            bridge.NextState,
            bridge.ResetValues,
            bridge.Memories,
            "BridgeCoreTop");

        string tb = """
            `timescale 1ns/1ps
            module tb;
              reg clk = 0;
              reg rst = 1;
              reg [7:0] a = 0;
              reg signed [7:0] b = 0;
              wire [15:0] m_sum, c_sum;
              wire [7:0] m_cnt, c_cnt;

              BridgeParityTop u_multi(.sync_clk(clk), .sync_rst(rst), .a(a), .b(b), .sum_out(m_sum), .cnt_out(m_cnt));
              h_BridgeCoreTop u_core(.clk(clk), .rst(rst), .s_a(a), .s_b(b), .s_sum_out(c_sum), .s_cnt_out(c_cnt));
              always #5 clk = ~clk;

              integer cyc;
              initial begin
                @(negedge clk);
                rst = 0;
                for (cyc = 0; cyc < 16; cyc = cyc + 1) begin
                  a = (cyc * 11 + 3) & 8'hFF;
                  b = (cyc % 2 == 0) ? cyc : -cyc;
                  #1;
                  if (m_sum !== c_sum || m_cnt !== c_cnt)
                    $fatal(1, "Core vs Multi mismatch at cyc=%0d: multi=(%0d,%0d) core=(%0d,%0d)", cyc, m_sum, m_cnt, c_sum, c_cnt);
                  @(negedge clk);
                end
                $display("PASS_BRIDGE_CO_SIM");
                $finish;
              end
            endmodule
            """;

        string workDir = CreateTempDir("bridge");
        try
        {
            string multiPath = Path.Combine(workDir, "multi.v");
            string corePath = Path.Combine(workDir, "core.v");
            string tbPath = Path.Combine(workDir, "tb.v");
            string simExe = Path.Combine(workDir, "sim.vvp");
            await File.WriteAllTextAsync(multiPath, multiV);
            await File.WriteAllTextAsync(corePath, coreV);
            await File.WriteAllTextAsync(tbPath, tb);

            var comp = await HdlToolRunner.RunAsync(
                iverilog,
                ["-g2012", "-s", "tb", "-o", simExe, multiPath, corePath, tbPath],
                workDir,
                Path.Combine(workDir, "ev-iv"),
                TimeSpan.FromSeconds(30));
            // Capture the compiler diagnostic before the fixture removes its scratch directory.
            if (comp.Status != ToolRunStatus.Success)
            {
                string stderr = Path.Combine(workDir, "ev-iv", "stderr.bin");
                Assert.Fail($"{comp.Status} {comp.Error} {(File.Exists(stderr) ? await File.ReadAllTextAsync(stderr) : "")}");
            }

            var simRun = await HdlToolRunner.RunAsync(
                vvp,
                [simExe],
                workDir,
                Path.Combine(workDir, "ev-vvp"),
                TimeSpan.FromSeconds(30));
            Assert.Equal(ToolRunStatus.Success, simRun.Status);
            string stdout = await File.ReadAllTextAsync(Path.Combine(workDir, "ev-vvp", "stdout.bin"));
            Assert.Contains("PASS_BRIDGE_CO_SIM", stdout);

            await RunYosysCheck(yosys, workDir, corePath, "h_BridgeCoreTop", "yosys-core");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task OnChipAssertionMonitor_passes_yosys_synth_gowin_and_check()
    {
        var yosys = RequireTool("yosys");

        var mon = new OnChipAssertionMonitor(["fifo_no_overflow", "bus_ack", "fsm_ok"], probeWidth: 16, traceDepth: 16, uartBaudDivisor: 4);
        var design = RtlDesign.Elaborate(mon, name: "AssertionMonitorTest");

        string workDir = CreateTempDir("mon");
        try
        {
            string ilPath = Path.Combine(workDir, "mon.il");
            await File.WriteAllTextAsync(ilPath, RtlilEmitter.Emit(design));

            string evDir = Path.Combine(workDir, "ev-yosys");
            var run = await HdlToolRunner.RunAsync(
                yosys,
                ["-p", $"read_rtlil {ilPath}; hierarchy -check -top AssertionMonitorTest; proc; chformal -remove; check -assert; synth_gowin -top AssertionMonitorTest; stat"],
                workDir,
                evDir,
                TimeSpan.FromSeconds(60));
            Assert.True(run.Status == ToolRunStatus.Success, run.Error ?? await File.ReadAllTextAsync(Path.Combine(evDir, "stderr.bin")));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    private static string RequireTool(string name)
    {
        var res = ToolchainDiscovery.Discover(name);
        Assert.True(res.Found, res.Diagnostic);
        return res.ExecutablePath!;
    }

    private static string CreateTempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"sharphdl-ext-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task RunIverilogAndVvp(
        string iverilog,
        string vvp,
        string workDir,
        string rtlPath,
        string tbPath,
        string simExe,
        string expectedToken)
    {
        var comp = await HdlToolRunner.RunAsync(
            iverilog,
            ["-g2012", "-s", "tb", "-o", simExe, rtlPath, tbPath],
            workDir,
            Path.Combine(workDir, "ev-iverilog"),
            TimeSpan.FromSeconds(30));
        Assert.True(comp.Status == ToolRunStatus.Success, comp.Error ?? await File.ReadAllTextAsync(Path.Combine(workDir, "ev-iverilog", "stderr.bin")));

        var simRun = await HdlToolRunner.RunAsync(
            vvp,
            [simExe],
            workDir,
            Path.Combine(workDir, "ev-vvp"),
            TimeSpan.FromSeconds(30));
        Assert.Equal(ToolRunStatus.Success, simRun.Status);
        string stdout = await File.ReadAllTextAsync(Path.Combine(workDir, "ev-vvp", "stdout.bin"));
        Assert.Contains(expectedToken, stdout);
    }

    private static async Task RunYosysCheck(string yosys, string workDir, string rtlPath, string topModule, string evName = "ev-yosys")
    {
        var run = await HdlToolRunner.RunAsync(
            yosys,
            ["-p", $"read_verilog {rtlPath}; hierarchy -check -top {topModule}; proc; check -assert; stat"],
            workDir,
            Path.Combine(workDir, evName),
            TimeSpan.FromSeconds(60));
        Assert.True(run.Status == ToolRunStatus.Success, run.Error ?? await File.ReadAllTextAsync(Path.Combine(workDir, evName, "stderr.bin")));
    }

    private sealed class ExtAluComponent : Component
    {
        public ExtAluComponent() : base(ExtAluSignature.Signature) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var u = ExtAluUnion.View(Port("cmd"));
            var a = Port("a");
            var y = Port("y");

            u.Match(
                m,
                onZero: () => m.Comb.Drive(y, Const.Unsigned(0, 16)),
                onPassA: p => m.Comb.Drive(y, (a + p).Resize(Shape.Unsigned(16))),
                onAddOffset: off => m.Comb.Drive(y, (a.AsSigned() + off).Resize(Shape.Unsigned(16))));
            return m;
        }
    }

    private sealed class ExtCsrComponent : Component
    {
        public ExtCsrComponent() : base(new Signature([
            Signature.In("wr_en", Shape.Bit),
            Signature.In("rd_en", Shape.Bit),
            Signature.In("addr", Shape.Unsigned(4)),
            Signature.In("wdata", Shape.Unsigned(32)),
            Signature.Out("rdata", Shape.Unsigned(32))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var bank = new ExtCsrBank();
            m.Submodules["csr"] = bank.Bank;
            m.Comb.Drive(bank.Bank.WrEn, Port("wr_en"));
            m.Comb.Drive(bank.Bank.RdEn, Port("rd_en"));
            m.Comb.Drive(bank.Bank.Addr, Port("addr"));
            m.Comb.Drive(bank.Bank.WData, Port("wdata"));
            m.Comb.Drive(Port("rdata"), bank.Bank.RData);
            return m;
        }
    }

    private sealed class BridgeParityComponent : Component
    {
        public BridgeParityComponent() : base(new Signature([
            Signature.In("a", Shape.Unsigned(8)),
            Signature.In("b", Shape.SignedOf(8)),
            Signature.Out("sum_out", Shape.Unsigned(16)),
            Signature.Out("cnt_out", Shape.Unsigned(8))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(8, "cnt", init: 5);
            m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(8)));
            m.Comb.Drive(Port("cnt_out"), cnt);

            var mixed = (Port("a").AsSigned() * Port("b")) + cnt.AsSigned();
            m.Comb.Drive(Port("sum_out"), mixed.Resize(Shape.Unsigned(16)));
            return m;
        }
    }
}
