using System.Collections.Immutable;
using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpHDL.Core.Rtl;
using SharpHDL.Generators;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

[RtlStruct]
[RtlField("Header", 8)]
[RtlField("Payload", 12, Signed = true)]
[RtlField("Flags", 4)]
public partial class TelemetryPacketStruct;

[RtlSignature]
[RtlPort("cmd", PortDirection.In, 18)]
[RtlPort("a", PortDirection.In, 16)]
[RtlPort("b", PortDirection.In, 16)]
[RtlPort("result", PortDirection.Out, 16)]
[RtlPort("is_add", PortDirection.Out, 1)]
public partial class AluBusSignature;

[RtlUnion]
[RtlVariant("Zero")]
[RtlVariant("PassA", 16)]
[RtlVariant("AddSigned", 8, Signed = true)]
[RtlVariant("XorInputs", 16)]
public partial class AluOpUnion;

[RtlCsrBank(AddressWidth = 8)]
[RtlCsrField("CTRL", 0x00, 0x0000_0001u, CsrAccess.RW, 0x0000_00FFu)]
[RtlCsrField("STATUS", 0x04, 0x1234_5678u, CsrAccess.RO)]
[RtlCsrField("IRQ", 0x08, 0x0000_000Fu, CsrAccess.W1C, 0x0000_000Fu)]
[RtlCsrField("KICK", 0x0C, 0x0000_0000u, CsrAccess.WO, 0x0000_0001u)]
public partial class PeripheralCsrBank;

public sealed class AttributedFrontendAndAnalyzerTests
{
    [Fact]
    public void SourceGenerator_emits_reversible_FieldDescriptors_and_VariantDescriptors_metadata()
    {
        Assert.Equal(24, TelemetryPacketStruct.TotalWidth);
        Assert.Equal(24, TelemetryPacketStruct.Shape.Width);
        Assert.Collection(
            TelemetryPacketStruct.FieldDescriptors,
            f0 => Assert.Equal(("Header", 0, 8, false), f0),
            f1 => Assert.Equal(("Payload", 8, 12, true), f1),
            f2 => Assert.Equal(("Flags", 20, 4, false), f2));

        Assert.Equal(2, AluOpUnion.TagWidth);
        Assert.Equal(16, AluOpUnion.PayloadWidth);
        Assert.Equal(18, AluOpUnion.TotalWidth);
        Assert.Collection(
            AluOpUnion.VariantDescriptors,
            v0 => Assert.Equal(("Zero", 0, 0, false), v0),
            v1 => Assert.Equal(("PassA", 1, 16, false), v1),
            v2 => Assert.Equal(("AddSigned", 2, 8, true), v2),
            v3 => Assert.Equal(("XorInputs", 3, 16, false), v3));

        string filter = AluOpUnion.EmitWaveformEnumFilter();
        Assert.Contains("00 Zero", filter);
        Assert.Contains("01 PassA", filter);
        Assert.Contains("10 AddSigned", filter);
        Assert.Contains("11 XorInputs", filter);
    }

    [Fact]
    public void SourceGenerator_reports_all_four_diagnostics_SHDL001_through_SHDL004()
    {
        const string source = """
            using SharpHDL.Core.Rtl;
            namespace BadGen;

            [RtlStruct]
            [RtlField("A", 8)]
            public class NonPartialStruct { }

            [RtlSignature]
            [RtlPort("p", PortDirection.In, 8)]
            [RtlPort("p", PortDirection.Out, 8)]
            public partial class DupPortSignature { }

            [RtlUnion]
            [RtlVariant("TooWide", 5000)]
            public partial class BadWidthUnion { }

            [RtlCsrBank]
            [RtlCsrField("R0", 0x04, 0u, CsrAccess.RW)]
            [RtlCsrField("R1", 0x04, 1u, CsrAccess.RO)]
            public partial class DupCsrAddrBank { }
            """;

        var comp = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RtlSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(comp, out _, out var genDiags);

        Assert.Contains(genDiags, d => d.Id == "SHDL001");
        Assert.Contains(genDiags, d => d.Id == "SHDL002");
        Assert.Contains(genDiags, d => d.Id == "SHDL003");
        Assert.Contains(genDiags, d => d.Id == "SHDL004");
    }

    [Fact]
    public async Task StaticAnalyzer_reports_all_five_diagnostics_SHDL101_through_SHDL105_without_false_positives()
    {
        const string badSource = """
            using SharpHDL.Core.Rtl;
            namespace BadAnalyzer;

            public sealed class BadModule
            {
                [ClockDomain("fast")]
                private readonly RtlSignal fastReg = RtlSignal.Unsigned(8, "fast_r");

                [ClockDomain("slow")]
                private readonly RtlSignal slowReg = RtlSignal.Unsigned(8, "slow_r");

                public void Build(RtlModule m)
                {
                    var wide = RtlSignal.Unsigned(16, "wide");
                    var narrow = RtlSignal.Unsigned(8, "narrow");
                    var multi = RtlSignal.Unsigned(8, "multi");

                    // SHDL101: cross-domain read/write without CDC synchronizer
                    m.Domain("slow").Next(slowReg, fastReg);

                    // SHDL102: silent truncation (16 -> 8) without Resize
                    m.Comb.Drive(narrow, wide);

                    // Clean Resize + valid Const.Unsigned(0, 8) must NOT trigger SHDL102 or SHDL105
                    m.Comb.Drive(narrow, Const.Unsigned(0, 8));

                    // SHDL103: same signal driven in multiple domains
                    m.Comb.Drive(multi, narrow);
                    m.Sync.Next(multi, narrow);

                    // SHDL104: unchecked cross-domain escape hatch
                    var fastTyped = DomainSignal<FastDomain>.Unsigned(4, "fast_t");
                    var escaped = fastTyped.UnsafeCrossUnchecked<SlowDomain>();

                    // SHDL105: invalid widths (0, negative, > 4096) on RtlSignal, Shape, DomainSignal, Const
                    var bad0 = RtlSignal.Unsigned(0, "bad0");
                    var badShape = Shape.SignedOf(4097);
                    var badDomain = DomainSignal<FastDomain>.Unsigned(-1, "bad_dom");
                    var badConst = Const.Unsigned(0, 0);
                }
            }
            """;

        var comp = CreateCompilation(badSource);
        var withAnalyzers = comp.WithAnalyzers([new RtlStaticAnalyzer()]);
        var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync();

        Assert.Contains(diags, d => d.Id == "SHDL101");
        Assert.Contains(diags, d => d.Id == "SHDL102");
        Assert.Contains(diags, d => d.Id == "SHDL103");
        Assert.Contains(diags, d => d.Id == "SHDL104");
        Assert.Equal(4, diags.Count(d => d.Id == "SHDL105"));
    }

    [Fact]
    public void Attributed_struct_signature_union_and_csr_modules_elaborate_and_simulate_parity()
    {
        // 1. TelemetryPacketStruct processor
        var pktDut = new TelemetryPacketComponent();
        var pktDesign = RtlDesign.Elaborate(pktDut, name: "TelemetryPacketProcessor");
        Assert.Contains("module TelemetryPacketProcessor", MultiDomainVerilogEmitter.Emit(pktDesign));
        Assert.Contains("module \\TelemetryPacketProcessor", RtlilEmitter.Emit(pktDesign));

        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(pktDesign, compiled: compiled);
            sim.Set(pktDut.InHdr, 0x5A);
            sim.Set(pktDut.InSignedPayload, unchecked((BigInteger)(-42L) & 0xFFFL));
            sim.Set(pktDut.InFlags, 0x9);

            // Unsigned packet = (flags << 20) | ((-42 & 0xFFF) << 8) | 0x5A
            Assert.Equal((BigInteger)0x5A, sim.Get(pktDut.OutHdr));
            Assert.Equal((BigInteger)0x9, sim.Get(pktDut.OutFlags));
            // Sum = (-42) + 10 -> -32 masked to signed 13 bits
            long gotSum = (long)Shape.SignedOf(13).Interpret(sim.Get(pktDut.OutPayloadPlus10));
            Assert.Equal(-32L, gotSum);
        }

        // 2. AluBusSignature + AluOpUnion decoder/executor
        var aluSigInst = AluBusSignature.Create("bus");
        Assert.Equal("bus_cmd", aluSigInst.cmd.Name);
        Assert.Equal(5, AluBusSignature.Signature.Members.Count);

        var aluDut = new AttributedAluComponent();
        var aluDesign = RtlDesign.Elaborate(aluDut, name: "AttributedAlu");
        Assert.Contains("module AttributedAlu", MultiDomainVerilogEmitter.Emit(aluDesign));

        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(aluDesign, compiled: compiled);
            sim.Set(aluDut.A, 100);
            sim.Set(aluDut.B, 0x00FF);

            // Variant 0: Zero -> 0
            sim.Set(aluDut.Cmd, PackUnion(tag: 0, payload: 0));
            Assert.Equal(0, sim.Get(aluDut.Result));
            Assert.Equal(0, sim.Get(aluDut.IsAdd));

            // Variant 1: PassA -> a (100)
            sim.Set(aluDut.Cmd, PackUnion(tag: 1, payload: 0));
            Assert.Equal(100, sim.Get(aluDut.Result));

            // Variant 2: AddSigned (-5 to a = 95), is_add = 1
            BigInteger neg5 = Shape.SignedOf(8).NormalizeBits(-5);
            sim.Set(aluDut.Cmd, PackUnion(tag: 2, payload: neg5));
            Assert.Equal(95, sim.Get(aluDut.Result));
            Assert.Equal(1, sim.Get(aluDut.IsAdd));

            // Variant 3: XorInputs (a ^ payload) = 100 ^ 0x55 = 49
            sim.Set(aluDut.Cmd, PackUnion(tag: 3, payload: 0x55));
            Assert.Equal(100 ^ 0x55, sim.Get(aluDut.Result));
        }

        // 3. PeripheralCsrBank synchronous wrapper
        var csrDut = new PeripheralCsrComponent();
        var csrDesign = RtlDesign.Elaborate(csrDut, name: "PeripheralCsrTop");
        Assert.Contains("module PeripheralCsrTop", MultiDomainVerilogEmitter.Emit(csrDesign));

        var bank = new PeripheralCsrBank();
        Assert.Contains("CTRL", bank.EmitRegCheckCsv());
        Assert.Contains("PeripheralCsrBank", bank.EmitSystemRdl());
        Assert.Contains("STATUS", bank.EmitCHeader());

        foreach (bool compiled in new[] { false, true })
        {
            var sim = new AsyncRtlSimulator(csrDesign, compiled: compiled);
            sim.AddClock("sync", periodPs: 10_000);
            sim.AddTestbench(async ctx =>
            {
                // Write CTRL = 0xAA (mask 0xFF), verify RO STATUS ignores write
                ctx.Set(csrDut.Addr, 0x00);
                ctx.Set(csrDut.WData, 0x12AA);
                ctx.Set(csrDut.WrEn, 1);
                await ctx.Tick("sync");

                ctx.Set(csrDut.WrEn, 0);
                ctx.Set(csrDut.RdEn, 1);
                await ctx.Tick("sync");
                Assert.Equal(0xAA, ctx.Get(csrDut.RData));

                // Write IRQ W1C 0x05 clears bits 0 & 2 from reset 0xF -> 0xA
                ctx.Set(csrDut.Addr, 0x08);
                ctx.Set(csrDut.WData, 0x05);
                ctx.Set(csrDut.WrEn, 1);
                ctx.Set(csrDut.RdEn, 0);
                await ctx.Tick("sync");

                ctx.Set(csrDut.WrEn, 0);
                ctx.Set(csrDut.RdEn, 1);
                await ctx.Tick("sync");
                Assert.Equal(0x0A, ctx.Get(csrDut.RData));
            });
            sim.Run();
        }
    }

    private static BigInteger PackUnion(int tag, BigInteger payload) =>
        (payload << AluOpUnion.TagWidth) | (uint)tag;

    private static CSharpCompilation CreateCompilation(string source)
    {
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(RtlModule).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(BigInteger).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Core.dll" })
        {
            string full = Path.Combine(runtimeDir, dll);
            if (File.Exists(full)) refs.Add(MetadataReference.CreateFromFile(full));
        }

        return CSharpCompilation.Create(
            "AttributedAnalyzerTestAsm",
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    public sealed class TelemetryPacketComponent : Component
    {
        public RtlSignal InHdr => Port("in_hdr");
        public RtlSignal InSignedPayload => Port("in_payload");
        public RtlSignal InFlags => Port("in_flags");
        public RtlSignal OutHdr => Port("out_hdr");
        public RtlSignal OutFlags => Port("out_flags");
        public RtlSignal OutPayloadPlus10 => Port("out_payload_plus10");

        public TelemetryPacketComponent() : base(new Signature([
            Signature.In("in_hdr", Shape.Unsigned(8)),
            Signature.In("in_payload", Shape.SignedOf(12)),
            Signature.In("in_flags", Shape.Unsigned(4)),
            Signature.Out("out_hdr", Shape.Unsigned(8)),
            Signature.Out("out_flags", Shape.Unsigned(4)),
            Signature.Out("out_payload_plus10", Shape.SignedOf(13))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var packed = TelemetryPacketStruct.Pack(InHdr, InSignedPayload, InFlags);
            var view = TelemetryPacketStruct.View(packed);
            m.Comb.Drive(OutHdr, view.Header);
            m.Comb.Drive(OutFlags, view.Flags);
            m.Comb.Drive(OutPayloadPlus10, (view.Payload + Const.From(10)).Resize(Shape.SignedOf(13)));
            return m;
        }
    }

    public sealed class AttributedAluComponent : Component
    {
        public RtlSignal Cmd => Port("cmd");
        public RtlSignal A => Port("a");
        public RtlSignal B => Port("b");
        public RtlSignal Result => Port("result");
        public RtlSignal IsAdd => Port("is_add");

        public AttributedAluComponent() : base(AluBusSignature.Signature) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var u = AluOpUnion.View(Cmd);
            m.Comb.Drive(IsAdd, u.IsAddSigned);

            u.Match(
                m,
                onZero: () => m.Comb.Drive(Result, Const.Unsigned(0, 16)),
                onPassA: _ => m.Comb.Drive(Result, A),
                onAddSigned: imm => m.Comb.Drive(Result, (A.AsSigned() + imm).Resize(Shape.Unsigned(16))),
                onXorInputs: imm => m.Comb.Drive(Result, (A ^ imm).Resize(Shape.Unsigned(16))));

            return m;
        }
    }

    public sealed class PeripheralCsrComponent : Component
    {
        public RtlSignal WrEn => Port("wr_en");
        public RtlSignal RdEn => Port("rd_en");
        public RtlSignal Addr => Port("addr");
        public RtlSignal WData => Port("wdata");
        public RtlSignal RData => Port("rdata");

        public PeripheralCsrComponent() : base(new Signature([
            Signature.In("wr_en", Shape.Bit),
            Signature.In("rd_en", Shape.Bit),
            Signature.In("addr", Shape.Unsigned(8)),
            Signature.In("wdata", Shape.Unsigned(32)),
            Signature.Out("rdata", Shape.Unsigned(32))
        ])) { }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var bank = new PeripheralCsrBank();
            m.Submodules["csr"] = bank.Bank;
            m.Comb.Drive(bank.Bank.WrEn, WrEn);
            m.Comb.Drive(bank.Bank.RdEn, RdEn);
            m.Comb.Drive(bank.Bank.Addr, Addr);
            m.Comb.Drive(bank.Bank.WData, WData);
            m.Comb.Drive(RData, bank.Bank.RData);
            return m;
        }
    }
}
