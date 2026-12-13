using System.Linq.Expressions;
using System.Text.Json;
using SharpHDL.Core.Rtl;
using SharpHDL.HLS;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using SharpHDL.Tooling;
using Xunit;

namespace SharpHDL.ExternalHdlTests;

[Trait("Tier", "ExternalOptional")]
public sealed class ExternalFormalAndPnrTests
{
    [Fact]
    public async Task VeloFormal_proves_retiming_equiv_and_mines_cover_and_xcheck_witnesses()
    {
        var vf = ToolchainDiscovery.Discover("veloformal");
        Assert.True(vf.Found, vf.Diagnostic);

        Expression<Func<uint, uint, uint, uint>> expr = (a, b, c) => (a * b) + c;
        var pair = CilToRtlBridge.CompileExpression(
            expr,
            new Dictionary<string, int> { ["a"] = 8, ["b"] = 8, ["c"] = 16 },
            resultWidth: 16,
            minLatency: 4);

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-ext-vf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string goldV = Path.Combine(workDir, "gold.v");
            string gateV = Path.Combine(workDir, "gate.v");
            string witnessJson = Path.Combine(workDir, "retiming-witness.json");
            await File.WriteAllTextAsync(goldV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.GoldReference, name: "MacGold")));
            await File.WriteAllTextAsync(gateV, MultiDomainVerilogEmitter.Emit(RtlDesign.Elaborate(pair.PipelinedImplementation, name: "MacGate")));
            await File.WriteAllTextAsync(witnessJson, JsonSerializer.Serialize(pair.Witness));

            var res = await CertifyingBuildRunner.RunAsync(new CertifyEquivRequest(
                GoldRtlPath: goldV,
                GateRtlPath: gateV,
                LatencyGold: pair.LatencyCycles,
                EvidenceDirectory: Path.Combine(workDir, "cert-ok"),
                GoldTopModule: "MacGold",
                GateTopModule: "MacGate",
                Depth: 12,
                Engine: "kind",
                RetimingWitnessJsonPath: witnessJson,
                VeloFormalExecutablePath: vf.ExecutablePath!));

            Assert.Equal(CampaignStatus.Success, res.Campaign.Status);
            Assert.True(res.Equivalent);
            Assert.NotNull(res.BundlePath);
            Assert.True(File.Exists(res.BundlePath));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task GowinBitstreamRunner_and_TimingAttributionRunner_map_nextpnr_critical_path_to_csharp()
    {
        var nextpnr = ToolchainDiscovery.Discover("nextpnr-himbaechel");
        Assert.True(nextpnr.Found, nextpnr.Diagnostic);
        var yosys = ToolchainDiscovery.Discover("yosys");
        Assert.True(yosys.Found, yosys.Diagnostic);
        string toolchainDir = Path.GetDirectoryName(nextpnr.ExecutablePath!)!;

        var top = new ExtTangMacTop();
        var design = RtlDesign.Elaborate(top, name: "ExtTangMac");

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-ext-pnr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string ilPath = Path.Combine(workDir, "mac.il");
            string cstPath = Path.Combine(workDir, "mac.cst");
            string srcMapPath = Path.Combine(workDir, "mac.srcmap.json");
            await File.WriteAllTextAsync(ilPath, RtlilEmitter.Emit(design));
            await File.WriteAllTextAsync(srcMapPath, SourceMapEmitter.EmitJson(design));

            var plat = new TangNano20KPlatform();
            await File.WriteAllTextAsync(cstPath, string.Join("\n", [
                $"IO_LOC \"sync_clk\" {plat.DefaultClockPin};",
                "IO_PORT \"sync_clk\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"sync_rst\" 88;",
                "IO_PORT \"sync_rst\" IO_TYPE=LVCMOS33 PULL_MODE=DOWN;",
                "IO_LOC \"led_out[0]\" 15;", "IO_PORT \"led_out[0]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[1]\" 16;", "IO_PORT \"led_out[1]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[2]\" 17;", "IO_PORT \"led_out[2]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[3]\" 18;", "IO_PORT \"led_out[3]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[4]\" 19;", "IO_PORT \"led_out[4]\" IO_TYPE=LVCMOS33;",
                "IO_LOC \"led_out[5]\" 20;", "IO_PORT \"led_out[5]\" IO_TYPE=LVCMOS33;"
            ]) + "\n");

            string buildEv = Path.Combine(workDir, "gowin-build");
            var build = await GowinBitstreamRunner.RunAsync(new GowinBuildRequest(
                RtlilPath: ilPath,
                CstPath: cstPath,
                TopModule: "ExtTangMac",
                Device: plat.Device,
                Family: plat.Family!,
                FrequencyMHz: 27.0,
                EvidenceDirectory: buildEv,
                ToolchainBinDirectory: toolchainDir));

            Assert.Equal(CampaignStatus.Success, build.Campaign.Status);
            string pnrLog = Path.Combine(buildEv, "stage-nextpnr-himbaechel", "stderr.bin");
            var attr = await TimingAttributionRunner.RunAsync(new TimingAttributionRequest(
                PnrLogPath: pnrLog,
                EvidenceDirectory: Path.Combine(workDir, "timing-attr"),
                SynthJsonPath: build.SynthJsonPath,
                SourceMapPath: srcMapPath));

            Assert.Equal(CampaignStatus.Success, attr.Campaign.Status);
            Assert.Contains(attr.CriticalPath, h => h.SourceFile == "ExternalFormalAndPnrTests.cs" && h.SourceLine > 0);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    private sealed class ExtTangMacTop : Component
    {
        public ExtTangMacTop() : base(new Signature([Signature.Out("led_out", Shape.Unsigned(6))])) { }
        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var cnt = RtlSignal.Unsigned(16, "mac_cnt");
            var acc = RtlSignal.Unsigned(16, "mac_acc");
            m.Sync.Next(cnt, (cnt + 1).Resize(Shape.Unsigned(16)));
            var prod = (cnt[0..8] * cnt[8..16]).Resize(Shape.Unsigned(16));
            m.Sync.Next(acc, (acc + prod).Resize(Shape.Unsigned(16)));
            m.Comb.Drive(Port("led_out"), ~acc[10..16]);
            return m;
        }
    }
}
