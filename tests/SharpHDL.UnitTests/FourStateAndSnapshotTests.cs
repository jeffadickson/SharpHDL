using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class FourStateAndSnapshotTests
{
    private sealed class WideFourStateComponent : Component
    {
        public RtlSignal A => Port("a");
        public RtlSignal B => Port("b");
        public RtlSignal Sel => Port("sel");
        public RtlSignal TriEn => Port("tri_en");
        public RtlSignal YAnd => Port("y_and");
        public RtlSignal YOr => Port("y_or");
        public RtlSignal YMux => Port("y_mux");
        public RtlSignal QReg => Port("q_reg");
        public RtlSignal ResetLessReg => Port("rl_reg");

        public WideFourStateComponent()
            : base(new Signature([
                Signature.In("a", Shape.Unsigned(128)),
                Signature.In("b", Shape.Unsigned(128)),
                Signature.In("sel", Shape.Bit),
                Signature.In("tri_en", Shape.Bit),
                Signature.Out("y_and", Shape.Unsigned(128)),
                Signature.Out("y_or", Shape.Unsigned(128)),
                Signature.Out("y_mux", Shape.Unsigned(128)),
                Signature.Out("q_reg", Shape.Unsigned(128)),
                Signature.Out("rl_reg", Shape.Unsigned(128))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var reg = RtlSignal.Unsigned(128, "wide_reg", init: 0xAA);
            var rl = RtlSignal.Unsigned(128, "wide_rl", resetLess: true);

            m.Comb.Drive(YAnd, (A & B).Resize(Shape.Unsigned(128)));
            m.Comb.Drive(YOr, (A | B).Resize(Shape.Unsigned(128)));
            m.Comb.Drive(YMux, Value.Mux(Sel, A, B).Resize(Shape.Unsigned(128)));

            m.Sync.Next(reg, (A ^ B).Resize(Shape.Unsigned(128)));
            m.Sync.Next(rl, A);

            m.Comb.Drive(QReg, reg);
            m.Comb.Drive(ResetLessReg, rl);
            return m;
        }
    }

    private sealed class SnapshotRamComponent : Component
    {
        public RtlSignal Din => Port("din");
        public RtlSignal WrEn => Port("wr_en");
        public RtlSignal Addr => Port("addr");
        public RtlSignal Dout => Port("dout");
        public RtlSignal Acc => Port("acc");
        public RtlMemory? Mem { get; private set; }

        public SnapshotRamComponent()
            : base(new Signature([
                Signature.In("din", Shape.Unsigned(16)),
                Signature.In("wr_en", Shape.Bit),
                Signature.In("addr", Shape.Unsigned(3)),
                Signature.Out("dout", Shape.Unsigned(16)),
                Signature.Out("acc", Shape.Unsigned(16))
            ]))
        {
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var mem = new RtlMemory(Shape.Unsigned(16), 8, "snap_mem", [10, 20, 30, 40, 50, 60, 70, 80]);
            Mem = mem;
            var rp = mem.AddReadPort("comb");
            var wp = mem.AddWritePort("sync");
            m.AddMemory(mem);

            var acc = RtlSignal.Unsigned(16, "acc_reg", init: 0);
            m.Comb.Drive(rp.Addr, Addr);
            m.Comb.Drive(Dout, rp.Data);

            m.Comb.Drive(wp.En, WrEn);
            m.Comb.Drive(wp.Addr, Addr);
            m.Comb.Drive(wp.Data, Din);

            m.Sync.Next(acc, (acc + Din + rp.Data).Resize(Shape.Unsigned(16)));
            m.Comb.Drive(Acc, acc);
            return m;
        }
    }

    [Fact]
    public void FourStateWord_and_BigWord_preserve_IEEE1364_resolution_tri_pull_and_canonical_invariants()
    {
        // Parse 0/1/x/z literals cleanly
        var w1 = FourStateWord.Parse("10xz");
        Assert.Equal("4'b10xz", w1.FormatVerilog(4));
        Assert.Equal(0b1000UL, w1.Value);
        Assert.Equal(0b0010UL, w1.UnknownMask);
        Assert.Equal(0b0001UL, w1.HighZMask);
        Assert.True(w1.HasUnknown);
        Assert.True(w1.HasHighZ);

        // Multi-driver IEEE 1364 resolution: 1 vs Z = 1, 0 vs Z = 0, 1 vs 0 = X, Z vs Z = Z
        var dA = FourStateWord.Parse("10zz10");
        var dB = FourStateWord.Parse("zz1001");
        var resWire = FourStateOps.ResolveWire(dA, dB, 6);
        Assert.Equal("6'b1010xx", resWire.FormatVerilog(6));

        // Z-vs-Z resolves to Z for wire, 0 for tri0, 1 for tri1; 1 vs Z resolves to 1
        var floatA = FourStateWord.Parse("z10z");
        var floatB = FourStateWord.Parse("zz0z");
        Assert.Equal("4'bz10z", FourStateOps.ResolveMany(new[] { floatA, floatB }, 4).FormatVerilog(4));
        Assert.Equal("4'b0100", FourStateOps.ResolveTri0(new[] { floatA, floatB }, 4).FormatVerilog(4));
        Assert.Equal("4'b1101", FourStateOps.ResolveTri1(new[] { floatA, floatB }, 4).FormatVerilog(4));

        // Tri-state buffer: Z/X enable -> all X; 0 -> all Z; 1 -> passes data (preserving any Z)
        Assert.Equal("4'bzzzz", FourStateOps.TriStateBuffer(FourStateWord.Known(0, 1), dA, 4).FormatVerilog(4));
        Assert.Equal("4'bxxxx", FourStateOps.TriStateBuffer(FourStateWord.HighZ(1), dA, 4).FormatVerilog(4));
        Assert.Equal("4'b10xz", FourStateOps.TriStateBuffer(FourStateWord.Known(1, 1), w1, 4).FormatVerilog(4));

        // Arbitrary-width 128-bit ResolveWire & TriStateBuffer parity
        var bigHighBit = new FourStateBigWord(
            BigInteger.One << 100,
            BigInteger.Zero,
            128,
            BigInteger.One << 120);
        var bigFloat = FourStateBigWord.HighZ(128);
        var bigResolved = FourStateBigOps.ResolveWire(bigHighBit, bigFloat, 128);
        Assert.Equal(bigHighBit.Value, bigResolved.Value);
        Assert.Equal(bigHighBit.HighZMask, bigResolved.HighZMask);
    }

    [Fact]
    public async Task ArbitraryWidthFourState_policy_rejects_over64_by_default_and_propagates_X_Z_when_enabled()
    {
        var comp = new WideFourStateComponent();
        var design = RtlDesign.Elaborate(comp, name: "WideFourState");

        Assert.Throws<NotSupportedException>(() =>
            new AsyncRtlSimulator(design, fourState: true, widthPolicy: FourStateWidthPolicy.RejectOver64));

        var sim = new AsyncRtlSimulator(
            design,
            fourState: true,
            initResetLessAsX: true,
            widthPolicy: FourStateWidthPolicy.ArbitraryWidthFallback);
        sim.AddClock("sync", periodPs: 10_000);
        sim.EnableVcd();

        // Reset-less 128-bit register starts all X; synchronous resettable reg starts initialized
        Assert.Equal(BigInteger.Zero, sim.GetFourStateBig(comp.QReg).UnknownMask);
        Assert.True(sim.HasUnknown(comp.ResetLessReg));
        Assert.Equal((BigInteger.One << 128) - 1, sim.GetFourStateBig(comp.ResetLessReg).UnknownMask);

        await using (var _ = new AsyncDisposableNoOp())
        {
            sim.AddTestbench(async ctx =>
            {
                // Controlling-0 masks Z/X at bit 96; non-controlling 1 preserves X at bit 96
                var aVal = new FourStateBigWord(BigInteger.One << 96, BigInteger.Zero, 128);
                var bHz = new FourStateBigWord(BigInteger.Zero, BigInteger.Zero, 128, BigInteger.One << 96);
                ctx.SetFourStateBig(comp.A, aVal);
                ctx.SetFourStateBig(comp.B, bHz);
                ctx.Set(comp.Sel, true);

                var yAnd = sim.GetFourStateBig(comp.YAnd);
                Assert.True(yAnd.UnknownMask == (BigInteger.One << 96)); // 1 & z -> x
                Assert.Equal(BigInteger.Zero, yAnd.HighZMask);

                var yOr = sim.GetFourStateBig(comp.YOr);
                Assert.Equal(BigInteger.One << 96, yOr.Value); // 1 | z -> 1
                Assert.Equal(BigInteger.Zero, yOr.UnknownMask);

                // Drive A=0 at bit 96, B=z -> 0 & z = 0 (known!)
                ctx.SetFourStateBig(comp.A, FourStateBigWord.Known(BigInteger.Zero, 128));
                Assert.Equal(BigInteger.Zero, sim.GetFourStateBig(comp.YAnd).UnknownMask);

                // Drive Sel=Z and matching A/B at bit 80 -> agree to 1, disagree bits become X
                ctx.SetHighZ(comp.Sel);
                ctx.SetFourStateBig(comp.A, FourStateBigWord.Known((BigInteger.One << 80) | (BigInteger.One << 10), 128));
                ctx.SetFourStateBig(comp.B, FourStateBigWord.Known(BigInteger.One << 80, 128));
                var yMux = sim.GetFourStateBig(comp.YMux);
                Assert.Equal(BigInteger.One << 80, yMux.Value);
                Assert.Equal(BigInteger.One << 10, yMux.UnknownMask);

                // Clock edge captures A^B and clears reset-less X
                ctx.Set(comp.Sel, true);
                ctx.SetFourStateBig(comp.A, FourStateBigWord.Known(BigInteger.One << 127, 128));
                ctx.SetFourStateBig(comp.B, bHz);
                await ctx.Tick("sync");

                Assert.False(sim.HasUnknown(comp.ResetLessReg));
                Assert.Equal(BigInteger.One << 127, sim.Get(comp.ResetLessReg));
                Assert.Equal(BigInteger.One << 96, sim.GetFourStateBig(comp.QReg).UnknownMask);
            });
            sim.Run();
        }

        string vcd = sim.ExportVcd();
        Assert.Contains("x", vcd, StringComparison.Ordinal);
        Assert.Contains("z", vcd, StringComparison.Ordinal);
    }

    [Fact]
    public void PortableSnapshot_supports_cross_backend_restore_RAM_edits_and_atomic_rejection()
    {
        var comp = new SnapshotRamComponent();
        var design = RtlDesign.Elaborate(comp, name: "SnapRam");

        var interp = new AsyncRtlSimulator(design, compiled: false, fourState: false);
        interp.AddClock("sync", periodPs: 10_000);
        int snapTime = 0;
        PortableSimulatorSnapshot? captured = null;

        interp.AddTestbench(async ctx =>
        {
            ctx.Set(comp.Addr, 2);
            ctx.Set(comp.Din, 0x1234);
            ctx.Set(comp.WrEn, true);
            await ctx.Tick("sync");

            ctx.Set(comp.Addr, 5);
            ctx.Set(comp.Din, 0x0011);
            ctx.Set(comp.WrEn, false);
            await ctx.Tick("sync");

            captured = interp.CapturePortableSnapshot();
            snapTime = (int)interp.TimePs;

            // Continue stepping interpreter after checkpoint
            ctx.Set(comp.Addr, 2);
            await ctx.Tick("sync");
        });
        interp.Run();

        Assert.NotNull(captured);
        string json = captured!.ToJson();
        var parsed = PortableSimulatorSnapshot.FromJson(json);
        Assert.True(parsed.Success, string.Join("; ", parsed.Diagnostics));

        // Restore into Compiled64 backend and verify exact state + continued stepping parity
        var jit = new AsyncRtlSimulator(design, compiled: true, fourState: false);
        jit.AddClock("sync", periodPs: 10_000);
        var resJit = jit.RestorePortableSnapshot(parsed.Snapshot!);
        Assert.True(resJit.Success, string.Join("; ", resJit.Diagnostics));
        Assert.Equal(snapTime, jit.TimePs);
        Assert.Equal(0x1234, (int)jit.ReadMemoryWord(design.AllMemories[0], 2));
        Assert.Equal(interp.Get(comp.Acc), ReadAccAfterOneMoreStep(comp, design, parsed.Snapshot!));

        static BigInteger ReadAccAfterOneMoreStep(SnapshotRamComponent c, RtlDesign d, PortableSimulatorSnapshot s)
        {
            var sim2 = new AsyncRtlSimulator(d, compiled: true);
            sim2.AddClock("sync", periodPs: 10_000);
            Assert.True(sim2.RestorePortableSnapshot(s).Success);
            sim2.AddTestbench(async ctx =>
            {
                ctx.Set(c.Addr, 2);
                await ctx.Tick("sync");
            });
            sim2.Run();
            return sim2.Get(c.Acc);
        }

        // Interactive RAM edit reflects in comb Dout and captures into snapshot
        jit.WriteMemoryWord(design.AllMemories[0], 5, 0xCAFE);
        jit.Set(comp.Addr, 5);
        Assert.Equal(0xCAFE, (int)jit.Get(comp.Dout));

        // Bad schemaVersion and SHA-256 mismatch fail without mutating existing state
        long beforeTime = jit.TimePs;
        BigInteger beforeAcc = jit.Get(comp.Acc);
        var badSchema = parsed.Snapshot! with { SchemaVersion = 42 };
        var badSchemaRes = jit.RestorePortableSnapshot(badSchema);
        Assert.False(badSchemaRes.Success);
        Assert.Contains("schemaVersion", badSchemaRes.Diagnostics[0], StringComparison.OrdinalIgnoreCase);

        var badSha = parsed.Snapshot! with { DesignSha256 = new string('0', 64) };
        var badShaRes = jit.RestorePortableSnapshot(badSha);
        Assert.False(badShaRes.Success);
        Assert.Contains("SHA-256", badShaRes.Diagnostics[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeTime, jit.TimePs);
        Assert.Equal(beforeAcc, jit.Get(comp.Acc));

        // 4-state snapshot containing X/Z restores into FourState64 but is cleanly rejected by Compiled64
        var sim4 = new AsyncRtlSimulator(design, fourState: true);
        var rest4 = sim4.RestorePortableSnapshot(parsed.Snapshot!);
        Assert.True(rest4.Success);
        sim4.SetHighZ(comp.Din);
        var snapWithZ = sim4.CapturePortableSnapshot();
        Assert.False(jit.RestorePortableSnapshot(snapWithZ).Success);
    }

    [Fact]
    public void GateLevelSimulator_PortableSnapshot_roundtrips_and_rejects_mismatched_netlist()
    {
        var compA = new SnapshotRamComponent();
        var designA = RtlDesign.Elaborate(compA, name: "SnapGateA");
        var netA = GateNetlist.Lower(designA).Netlist!;
        var gateSimA = new GateLevelSimulator(netA);

        gateSimA.SetInput("wr_en", true);
        gateSimA.SetInput("addr", 1);
        gateSimA.SetInput("din", 0x55);
        gateSimA.StepDomain("sync");
        gateSimA.SetInput("wr_en", false);
        gateSimA.StepDomain("sync");

        var snap = gateSimA.CapturePortableSnapshot();
        var jsonParsed = PortableSimulatorSnapshot.FromJson(snap.ToJson());
        Assert.True(jsonParsed.Success);

        var gateSimA2 = new GateLevelSimulator(netA);
        var restoreOk = gateSimA2.RestorePortableSnapshot(jsonParsed.Snapshot!);
        Assert.True(restoreOk.Success, string.Join("; ", restoreOk.Diagnostics));
        Assert.Equal(gateSimA.GetOutput("acc"), gateSimA2.GetOutput("acc"));
        Assert.Equal(gateSimA.GetOutput("dout"), gateSimA2.GetOutput("dout"));

        // Different netlist rejects snapshot atomically
        var netB = GateNetlist.Lower(RtlDesign.Elaborate(new WideFourStateComponent(), name: "Wide")).Netlist!;
        var gateSimB = new GateLevelSimulator(netB);
        var restoreMismatch = gateSimB.RestorePortableSnapshot(jsonParsed.Snapshot!);
        Assert.False(restoreMismatch.Success);
    }

    private sealed class AsyncDisposableNoOp : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
