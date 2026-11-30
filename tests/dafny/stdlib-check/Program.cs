using System.Numerics;
using Dafny;
using RoundRobinArbiterSpec;
using StreamSkidBufferSpec;
using WishboneInterconnectSpec;
using SharpHDL.Core.Rtl;
using SharpHDL.Simulation;

// Cross-check SharpHDL's actual RTL (RoundRobinArbiter, StreamSkidBuffer, WishboneDecoder) step-by-step
// against compiled Dafny 4.11.0 machine-verified oracles in BOTH interpreted and compiled 64-bit JIT modes.

VerifyArbiter(compiled: false);
VerifyArbiter(compiled: true);
VerifySkidBuffer(compiled: false);
VerifySkidBuffer(compiled: true);
VerifyWishboneDecoder(compiled: false);
VerifyWishboneDecoder(compiled: true);

Console.WriteLine("PASS: Dafny-compiled RoundRobinArbiter, StreamSkidBuffer, and WishboneDecoder oracles match SharpHDL RTL bit-for-bit across exhaustive and randomized traces (interpreted + 64-bit JIT).");

static void VerifyArbiter(bool compiled)
{
    const int n = 4;
    var arb = new RoundRobinArbiter(n);
    var design = RtlDesign.Elaborate(arb, name: "Arb4Oracle");
    var sim = new AsyncRtlSimulator(design, compiled: compiled);
    sim.AddClock("sync", periodPs: 10_000);

    BigInteger dafnyPtr = 0;
    var rng = new Random(0x2026_20C0);

    sim.AddTestbench(async ctx =>
    {
        // Exhaustive sweep of all 16 request masks across multiple pointer rotations + 512 random cycles.
        var reqs = new List<int>();
        for (int round = 0; round < 8; round++)
            for (int m = 0; m < 16; m++)
                reqs.Add(m);
        for (int i = 0; i < 512; i++)
            reqs.Add(rng.Next(0, 16));

        foreach (int reqMask in reqs)
        {
            ctx.Set(arb.Req, reqMask);
            var expected = RoundRobinArbiterSpec.__default.ArbitrateMask(reqMask, dafnyPtr, n);
            BigInteger expGrant = expected.dtor__0;
            bool expValid = expected.dtor__1;
            BigInteger expIdx = expected.dtor__2;
            BigInteger expNextPtr = expected.dtor__3;

            BigInteger gotGrant = ctx.Get(arb.Grant);
            bool gotValid = ctx.Get(arb.GrantValid) != 0;
            BigInteger gotIdx = ctx.Get(arb.GrantIndex);

            if (gotGrant != expGrant || gotValid != expValid || (expValid && gotIdx != expIdx))
            {
                throw new Exception(
                    $"Arbiter mismatch (compiled={compiled}, ptr={dafnyPtr}, req=0x{reqMask:X}): " +
                    $"expected (grant=0x{expGrant:X}, valid={expValid}, idx={expIdx}), " +
                    $"got (grant=0x{gotGrant:X}, valid={gotValid}, idx={gotIdx}).");
            }

            await ctx.Tick("sync");
            dafnyPtr = expNextPtr;
        }
    });

    sim.Run();
}

static void VerifySkidBuffer(bool compiled)
{
    var skid = new StreamSkidBuffer(Shape.Unsigned(8));
    var design = RtlDesign.Elaborate(skid, name: "Skid8Oracle");
    var sim = new AsyncRtlSimulator(design, compiled: compiled);
    sim.AddClock("sync", periodPs: 10_000);

    var dafnyState = StreamSkidBufferSpec.__default.Init();
    var rng = new Random(0x51D_B0FF);

    var inValidSig = skid.Input.Signal("valid");
    var inPayloadSig = skid.Input.Signal("payload");
    var inReadySig = skid.Input.Signal("ready");
    var outValidSig = skid.Output.Signal("valid");
    var outPayloadSig = skid.Output.Signal("payload");
    var outReadySig = skid.Output.Signal("ready");

    sim.AddTestbench(async ctx =>
    {
        // Directed corner-case matrix (fill, backpressure stall, drain, bubble, simultaneous fire) + 512 random cycles.
        (bool inV, int payload, bool outR)[] directed =
        [
            (true,  0x11, false), // fill main
            (true,  0x22, false), // spill into skid (backpressure!)
            (true,  0x33, false), // skid full -> in_ready must be 0, payload stays 0x11
            (false, 0x00, false), // idle stall -> payload still 0x11
            (true,  0x44, true),  // drain main (0x11), advance skid (0x22) -> main
            (true,  0x55, true),  // simultaneous fire at II=1
            (false, 0x00, true),  // drain to empty
            (false, 0x00, true),  // stay empty
        ];

        var stimuli = new List<(bool inV, int payload, bool outR)>(directed);
        for (int i = 0; i < 512; i++)
            stimuli.Add((rng.Next(2) == 1, rng.Next(0, 256), rng.Next(2) == 1));

        foreach (var (inV, payload, outR) in stimuli)
        {
            ctx.Set(inValidSig, inV);
            ctx.Set(inPayloadSig, payload);
            ctx.Set(outReadySig, outR);

            bool expInReady = StreamSkidBufferSpec.__default.InReady(dafnyState);
            bool expOutValid = StreamSkidBufferSpec.__default.OutValid(dafnyState);
            BigInteger expOutPayload = StreamSkidBufferSpec.__default.OutPayload(dafnyState);

            bool gotInReady = ctx.Get(inReadySig) != 0;
            bool gotOutValid = ctx.Get(outValidSig) != 0;
            BigInteger gotOutPayload = ctx.Get(outPayloadSig);

            if (gotInReady != expInReady || gotOutValid != expOutValid || (expOutValid && gotOutPayload != expOutPayload))
            {
                throw new Exception(
                    $"StreamSkidBuffer mismatch (compiled={compiled}): " +
                    $"expected (inReady={expInReady}, outValid={expOutValid}, outPayload=0x{expOutPayload:X2}), " +
                    $"got (inReady={gotInReady}, outValid={gotOutValid}, outPayload=0x{gotOutPayload:X2}).");
            }

            await ctx.Tick("sync");
            dafnyState = StreamSkidBufferSpec.__default.Step(dafnyState, inV, payload, outR);
        }
    });

    sim.Run();
}

static void VerifyWishboneDecoder(bool compiled)
{
    var windows = new WishboneAddressWindow[]
    {
        new("sram",  0x0000_0000u, 0xFFFF_FC00u),
        new("csr",   0x1000_0000u, 0xFFFF_FF00u),
        new("timer", 0x2000_0000u, 0xFFFF_FF00u)
    };
    var dec = new WishboneDecoder(windows);
    var design = RtlDesign.Elaborate(dec, name: "WbDecOracle");
    var sim = new AsyncRtlSimulator(design, compiled: compiled);

    var dafnyWindows = Sequence<_IWindow>.FromArray(
        windows.Select(w => Window.create_Window(w.BaseAddress, w.Mask)).ToArray());

    uint[] testAddrs =
    [
        0x0000_0000u, 0x0000_01FCu, 0x0000_03FCu, 0x0000_0400u,
        0x1000_0000u, 0x1000_0014u, 0x1000_00FCu, 0x1000_0100u,
        0x2000_0000u, 0x2000_00FFu, 0x3000_0000u, 0xFFFF_FFFCu
    ];

    foreach (bool cyc in new[] { false, true })
    foreach (bool stb in new[] { false, true })
    foreach (uint adr in testAddrs)
    {
        sim.Set(dec.Master.Signal("cyc"), cyc);
        sim.Set(dec.Master.Signal("stb"), stb);
        sim.Set(dec.Master.Signal("adr"), adr);
        sim.Set(dec.Slave(0).Signal("ack"), true);
        sim.Set(dec.Slave(1).Signal("ack"), true);
        sim.Set(dec.Slave(2).Signal("ack"), false); // Slave 2 deliberately stalls

        bool active = cyc && stb;
        BigInteger expHit = WishboneInterconnectSpec.__default.FindMatchingSlave(dafnyWindows, active, adr, 0);
        var acks = Sequence<bool>.FromArray([true, true, false]);
        bool expAck = WishboneInterconnectSpec.__default.RouteAck(dafnyWindows, active, adr, acks);

        BigInteger expectedSel = expHit >= 0 ? (BigInteger.One << (int)expHit) : BigInteger.Zero;
        BigInteger gotSel = sim.Get(dec.SlaveSelectMask);
        bool gotAck = sim.Get(dec.Master.Signal("ack")) != 0;

        if (gotSel != expectedSel || gotAck != expAck)
        {
            throw new Exception(
                $"WishboneDecoder mismatch (compiled={compiled}, cyc={cyc}, stb={stb}, adr=0x{adr:X8}): " +
                $"expected (sel=0x{expectedSel:X}, ack={expAck}), got (sel=0x{gotSel:X}, ack={gotAck}).");
        }
    }
}
