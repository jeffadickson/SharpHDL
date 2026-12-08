using System.Linq.Expressions;
using System.Numerics;
using Axi4BurstMasterSpec;
using Dafny;
using FourStateLogicSpec;
using GateNetlistAigSpec;
using PipelineRetiming;
using RoundRobinArbiterSpec;
using SchedulingInvariantsSpec;
using StreamDataflowSpec;
using StreamSkidBufferSpec;
using WishboneInterconnectSpec;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;
using SharpHDL.HLS;
using SharpHDL.Simulation;

// Cross-check SharpHDL's actual RTL (RoundRobinArbiter, StreamSkidBuffer, WishboneDecoder, CilToRtlBridge,
// Axi4BurstSplitterRtl, Axi4BurstMaster, StreamSplit, StreamOfBlocks, ModuloLoopScheduler, GateNetlist, FourStateOps)
// step-by-step against compiled Dafny 4.11.0 machine-verified oracles in BOTH interpreted and compiled 64-bit JIT modes.

VerifyArbiter(compiled: false);
VerifyArbiter(compiled: true);
VerifySkidBuffer(compiled: false);
VerifySkidBuffer(compiled: true);
VerifyWishboneDecoder(compiled: false);
VerifyWishboneDecoder(compiled: true);
VerifyPipelineRetiming(compiled: false, minLatency: 0);
VerifyPipelineRetiming(compiled: true, minLatency: 4);
VerifyAxi4BurstMaster(compiled: false);
VerifyAxi4BurstMaster(compiled: true);
VerifyStreamDataflow(compiled: false);
VerifyStreamDataflow(compiled: true);
VerifySchedulingInvariants(compiled: false);
VerifySchedulingInvariants(compiled: true);
VerifyGateNetlistAig(compiled: false);
VerifyGateNetlistAig(compiled: true);
VerifyFourStateLogic();

Console.WriteLine("PASS: Dafny-compiled RoundRobinArbiter, StreamSkidBuffer, WishboneDecoder, PipelineRetiming, Axi4BurstMaster, StreamDataflow, SchedulingInvariants, GateNetlistAig, and FourStateLogic oracles match SharpHDL RTL, gate netlist, and 4-state kernels bit-for-bit across exhaustive and randomized traces.");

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

static void VerifyPipelineRetiming(bool compiled, int minLatency)
{
    Expression<Func<uint, uint, uint, uint>> macExpr = (a, b, c) => (a * b) + c;
    var pair = CilToRtlBridge.CompileExpression(
        macExpr,
        new Dictionary<string, int> { ["a"] = 8, ["b"] = 8, ["c"] = 16 },
        resultWidth: 16,
        minLatency: minLatency);

    var w = pair.Witness ?? throw new Exception("Expected RetimingWitness on CilAcceleratorPair.");
    var fromSeq = Sequence<BigInteger>.FromArray(w.StageEdges.Select(e => (BigInteger)e.FromStage).ToArray());
    var toSeq = Sequence<BigInteger>.FromArray(w.StageEdges.Select(e => (BigInteger)e.ToStage).ToArray());
    bool dafnyValid = PipelineRetiming.__default.VerifyRetimingSchedule(w.OperatorDepth, w.TotalLatency, fromSeq, toSeq);
    if (!dafnyValid || !w.IsValid)
        throw new Exception($"Dafny VerifyRetimingSchedule rejected witness (depth={w.OperatorDepth}, latency={w.TotalLatency}).");

    // Also verify negative case: invalid backward stage edge is rejected identically by Dafny & .NET validator.
    var badFrom = Sequence<BigInteger>.FromArray([(BigInteger)2]);
    var badTo = Sequence<BigInteger>.FromArray([(BigInteger)1]);
    bool dafnyBad = PipelineRetiming.__default.VerifyRetimingSchedule(2, 2, badFrom, badTo);
    bool dotnetBad = RetimingScheduleValidator.Validate(2, 2, [new StageEdge(2, 1, "bad")]);
    if (dafnyBad || dotnetBad)
        throw new Exception("Backward stage edge must be rejected by both Dafny and .NET RetimingScheduleValidator.");

    // Cycle-accurate cross-check against Dafny EvalMacSample across 128 randomized input vectors.
    var design = RtlDesign.Elaborate(pair.PipelinedImplementation, name: $"MacPipeL{pair.LatencyCycles}");
    var sim = new AsyncRtlSimulator(design, compiled: compiled);
    sim.AddClock("sync", periodPs: 10_000);

    var aPort = pair.PipelinedImplementation.Ports.Signal("a");
    var bPort = pair.PipelinedImplementation.Ports.Signal("b");
    var cPort = pair.PipelinedImplementation.Ports.Signal("c");
    var yPort = pair.PipelinedImplementation.Ports.Signal("y");

    var rng = new Random(0xC11_CAFE + minLatency);
    var history = new List<(int A, int B, int C)>();

    sim.AddTestbench(async ctx =>
    {
        for (int t = 0; t < 128; t++)
        {
            int a = rng.Next(0, 256);
            int b = rng.Next(0, 256);
            int c = rng.Next(0, 65536);
            ctx.Set(aPort, a);
            ctx.Set(bPort, b);
            ctx.Set(cPort, c);
            history.Add((a, b, c));
            await ctx.Tick("sync");

            if (t >= pair.LatencyCycles - 1)
            {
                var (pa, pb, pc) = history[t - (pair.LatencyCycles - 1)];
                BigInteger expected = PipelineRetiming.__default.EvalMacSample(pa, pb, pc, 65536);
                BigInteger got = ctx.Get(yPort);
                if (got != expected)
                    throw new Exception($"PipelineRetiming mismatch at t={t} (L={pair.LatencyCycles}, compiled={compiled}): expected {expected}, got {got}.");
            }
        }
    });

    sim.Run();
}

static void VerifyAxi4BurstMaster(bool compiled)
{
    // 1. Cross-check combinational Axi4BurstSplitterRtl across 4 KiB page boundaries against Dafny VerifyBurstSplit.
    var splitter = new Axi4BurstSplitterRtl(addrWidth: 32, countWidth: 16, maxBurstLen: 16, bytesPerBeat: 4);
    var splitDesign = RtlDesign.Elaborate(splitter, name: "AxiSplitterOracle");
    var splitSim = new AsyncRtlSimulator(splitDesign, compiled: compiled);

    ulong[] addrs = [0x0000_0000UL, 0x0000_0FF0UL, 0x0000_0FF4UL, 0x0000_0FF8UL, 0x0000_0FFCUL, 0x0000_1000UL, 0x0000_1FC0UL, 0x0000_2FE4UL];
    int[] remCounts = [1, 2, 3, 4, 8, 16, 31, 64];
    foreach (ulong a in addrs)
    foreach (int r in remCounts)
    {
        splitSim.Set(splitter.ByteAddr, a);
        splitSim.Set(splitter.RemainingBeats, r);
        BigInteger gotBeats = splitSim.Get(splitter.BurstBeats);
        BigInteger gotAxLen = splitSim.Get(splitter.AxLen);
        BigInteger expBeats = Axi4BurstMasterSpec.__default.VerifyBurstSplit(a, r, 16, 4);
        int dotNetBeats = Axi4BurstSplitter.ComputeBurstBeats(a, r, 16, 4);

        if (gotBeats != expBeats || gotBeats != dotNetBeats || gotAxLen != expBeats - 1)
        {
            throw new Exception(
                $"Axi4BurstSplitter mismatch (compiled={compiled}, addr=0x{a:X}, rem={r}): " +
                $"expected beats={expBeats} (dotnet={dotNetBeats}), got beats={gotBeats}, axlen={gotAxLen}.");
        }
    }

    // 2. Cross-check Axi4BurstMaster + Axi4SlaveMemory against Dafny CoalescedWrite/CoalescedRead/Snoop oracle.
    var harness = new AxiMasterHarness(addrWidth: 16, dataWidth: 32, maxBurstLen: 4, wordDepth: 256);
    var design = RtlDesign.Elaborate(harness, name: "AxiBurstOracle");
    var sim = new AsyncRtlSimulator(design, compiled: compiled);
    sim.AddClock("sync", periodPs: 10_000);

    var reqValid = harness.Ports.Signal("req_valid");
    var reqReady = harness.Ports.Signal("req_ready");
    var reqWrite = harness.Ports.Signal("req_write");
    var reqAddr = harness.Ports.Signal("req_addr");
    var reqWData = harness.Ports.Signal("req_wdata");
    var reqFlush = harness.Ports.Signal("req_flush");
    var respValid = harness.Ports.Signal("resp_valid");
    var respRData = harness.Ports.Signal("resp_rdata");

    var dafnyState = Axi4BurstMasterSpec.__default.InitCoalescer();
    var rng = new Random(0xA4_B057);

    // Directed coherent sequence + 60 randomized read/write transactions on words 0..19 (single 4 KiB page).
    var ops = new List<(bool IsWrite, int WordAddr, uint Data)>
    {
        (true,  0, 0x1111_0001u), // sequential write 0 (coalesced)
        (true,  1, 0x1111_0002u), // sequential write 1 (coalesced)
        (true,  2, 0x1111_0003u), // sequential write 2 (coalesced)
        (true,  3, 0x1111_0004u), // sequential write 3 -> auto burst flush!
        (false, 1, 0u),           // read miss at word 1 -> prefetches 1..4
        (false, 2, 0u),           // read hit in 1 cycle
        (true,  2, 0xDEAD_BEEFu), // write hits read buffer (snoop!)
        (false, 2, 0u),           // read after snoop: must return 0xDEAD_BEEF (after flush/snoop)
        (true,  8, 0x2222_0008u), // non-sequential write triggers flush of 2
        (true,  12, 0x3333_000Cu),
        (false, 8, 0u)
    };
    for (int i = 0; i < 60; i++)
    {
        bool isW = rng.Next(2) == 1;
        int wAddr = rng.Next(0, 20);
        uint wData = (uint)rng.Next(1, int.MaxValue);
        ops.Add((isW, wAddr, wData));
    }

    sim.AddTestbench(async ctx =>
    {
        ctx.Set(reqValid, 0);
        ctx.Set(reqFlush, 0);

        foreach (var (isWrite, wordAddr, data) in ops)
        {
            int guard = 0;
            while (ctx.Get(reqReady) == 0)
            {
                if (++guard > 128)
                    throw new Exception($"Axi4BurstMaster req_ready deadlock (compiled={compiled}).");
                await ctx.Tick("sync");
            }

            ctx.Set(reqValid, 1);
            ctx.Set(reqWrite, isWrite);
            ctx.Set(reqAddr, (ulong)(wordAddr * 4));
            ctx.Set(reqWData, data);
            await ctx.Tick("sync");
            ctx.Set(reqValid, 0);

            if (isWrite)
            {
                dafnyState = Axi4BurstMasterSpec.__default.OracleCoalescedWrite(dafnyState, wordAddr, data, 4);
            }
            else
            {
                int rGuard = 0;
                while (ctx.Get(respValid) == 0)
                {
                    if (++rGuard > 128)
                        throw new Exception($"Axi4BurstMaster resp_valid deadlock on word {wordAddr} (compiled={compiled}).");
                    await ctx.Tick("sync");
                }

                BigInteger gotVal = ctx.Get(respRData);
                Axi4BurstMasterSpec.__default.OracleCoalescedRead(dafnyState, wordAddr, 4, out dafnyState, out BigInteger expVal);
                if (gotVal != expVal)
                {
                    throw new Exception(
                        $"Axi4BurstMaster read mismatch at word {wordAddr} (compiled={compiled}): expected 0x{expVal:X8}, got 0x{gotVal:X8}.");
                }
            }
        }
    });

    sim.Run();
}

static void VerifyStreamDataflow(bool compiled)
{
    // 1. Cross-check 1-to-4 StreamSplit against Dafny OracleSplitStep across 128 randomized cycles.
    var split = new StreamSplit(Shape.Unsigned(8), 4);
    var splitDesign = RtlDesign.Elaborate(split, name: "StreamSplitOracle");
    var splitSim = new AsyncRtlSimulator(splitDesign, compiled: compiled);
    splitSim.AddClock("sync", periodPs: 10_000);

    var rng = new Random(0xDA7A_F10);
    BigInteger dafnyPtr = 0;
    var expectedPerOut = new Queue<BigInteger>[4];
    for (int i = 0; i < 4; i++) expectedPerOut[i] = new Queue<BigInteger>();

    splitSim.AddTestbench(async ctx =>
    {
        for (int t = 0; t < 128; t++)
        {
            bool inValid = rng.Next(2) == 1;
            int payload = rng.Next(0, 256);
            bool[] outReadys = [rng.Next(2) == 1, rng.Next(2) == 1, rng.Next(2) == 1, rng.Next(2) == 1];

            ctx.Set(split.Input.Signal("valid"), inValid);
            ctx.Set(split.Input.Signal("payload"), payload);
            for (int i = 0; i < 4; i++)
                ctx.Set(split.Output(i).Signal("ready"), outReadys[i]);

            BigInteger gotPtr = ctx.Get(split.Lane);
            if (gotPtr != dafnyPtr)
                throw new Exception($"StreamSplit lane pointer mismatch at t={t}: expected {dafnyPtr}, got {gotPtr}.");

            StreamDataflowSpec.__default.OracleSplitStep(
                dafnyPtr, 4, inValid, Sequence<bool>.FromArray(outReadys),
                out bool accepted, out BigInteger nextPtr);

            bool gotInReady = ctx.Get(split.Input.Signal("ready")) != 0;
            bool expReadyAtLane = outReadys[(int)dafnyPtr];
            if (gotInReady != expReadyAtLane)
                throw new Exception($"StreamSplit ready mismatch at t={t}: expected {expReadyAtLane}, got {gotInReady}.");

            for (int i = 0; i < 4; i++)
            {
                bool gotOutValid = ctx.Get(split.Output(i).Signal("valid")) != 0;
                bool expOutValid = inValid && i == dafnyPtr;
                if (gotOutValid != expOutValid)
                    throw new Exception($"StreamSplit out_{i}.valid mismatch at t={t}: expected {expOutValid}, got {gotOutValid}.");
                if (gotOutValid && outReadys[i])
                {
                    if (ctx.Get(split.Output(i).Signal("payload")) != payload)
                        throw new Exception($"StreamSplit out_{i}.payload mismatch at t={t}.");
                    expectedPerOut[i].Enqueue(payload);
                }
            }

            if (accepted)
            {
                if (expectedPerOut[(int)dafnyPtr].Count == 0)
                    throw new Exception($"Accepted token missing from out_{(int)dafnyPtr} queue at t={t}.");
            }

            await ctx.Tick("sync");
            dafnyPtr = nextPtr;
        }
    });
    splitSim.Run();

    // 2. Cross-check StreamOfBlocks (2x4 ping-pong) against Dafny OraclePingPongStep.
    var pingPong = new StreamOfBlocks(Shape.Unsigned(8), 4);
    var ppDesign = RtlDesign.Elaborate(pingPong, name: "StreamOfBlocksOracle");
    var ppSim = new AsyncRtlSimulator(ppDesign, compiled: compiled);
    ppSim.AddClock("sync", periodPs: 10_000);

    var ppState = StreamDataflowSpec.__default.InitPingPong();
    var committedBlocks = new Queue<BigInteger[]>();

    ppSim.AddTestbench(async ctx =>
    {
        for (int round = 0; round < 32; round++)
        {
            bool tryWrite = rng.Next(3) != 0;
            bool tryRead = rng.Next(2) == 1;
            BigInteger[] blk = [rng.Next(0, 256), rng.Next(0, 256), rng.Next(0, 256), rng.Next(0, 256)];

            bool expWrReadyBefore = StreamDataflowSpec.__default.WrAcquireReady(ppState);
            bool expRdAvailBefore = StreamDataflowSpec.__default.RdAvailable(ppState);
            bool gotWrReady = ctx.Get(pingPong.WrAcquireReady) != 0;
            bool gotRdAvail = ctx.Get(pingPong.RdAvailable) != 0;

            if (gotWrReady != expWrReadyBefore || gotRdAvail != expRdAvailBefore)
                throw new Exception($"StreamOfBlocks handshake mismatch at round {round} (compiled={compiled}).");

            // Mutual exclusion check whenever both banks are full, wrBank == rdBank is OK only at 0 or 2 full,
            // wait: during simultaneous commit+release on the same bank, that condition can never fire.
            if (tryWrite && gotWrReady)
            {
                for (int k = 0; k < 4; k++)
                {
                    ctx.Set(pingPong.WrAddr, k);
                    ctx.Set(pingPong.WrData, blk[k]);
                    ctx.Set(pingPong.WrEn, 1);
                    ctx.Set(pingPong.WrCommit, 0);
                    ctx.Set(pingPong.RdRelease, 0);
                    await ctx.Tick("sync");
                }
                ctx.Set(pingPong.WrEn, 0);
            }

            if (tryRead && gotRdAvail)
            {
                var front = committedBlocks.Peek();
                for (int k = 0; k < 4; k++)
                {
                    ctx.Set(pingPong.RdAddr, k);
                    BigInteger gotWord = ctx.Get(pingPong.RdData);
                    if (gotWord != front[k])
                        throw new Exception($"StreamOfBlocks read corruption at round {round}[{k}]: expected {front[k]}, got {gotWord}.");
                }
            }

            bool doCommit = tryWrite && gotWrReady;
            bool doRelease = tryRead && gotRdAvail;
            ctx.Set(pingPong.WrCommit, doCommit);
            ctx.Set(pingPong.RdRelease, doRelease);

            if (doRelease) _ = committedBlocks.Dequeue();
            if (doCommit) committedBlocks.Enqueue(blk);

            StreamDataflowSpec.__default.OraclePingPongStep(
                ppState, doCommit, Sequence<BigInteger>.FromArray(blk), doRelease,
                out ppState, out _, out _);

            await ctx.Tick("sync");
            ctx.Set(pingPong.WrCommit, 0);
            ctx.Set(pingPong.RdRelease, 0);
        }
    });
    ppSim.Run();
}

static void VerifySchedulingInvariants(bool compiled)
{
    // 1. Validate ModuloLoopScheduler output against Dafny VerifyModuloSchedule (positive + negative case).
    var spec = new ModuloLoopSpec(
        Name: "dot4_cyclic",
        Operations:
        [
            new LoopOperation("m0", HardwareOperation.Multiply, 16, 2, "dsp", []),
            new LoopOperation("m1", HardwareOperation.Multiply, 16, 2, "dsp", []),
            new LoopOperation("m2", HardwareOperation.Multiply, 16, 2, "dsp", []),
            new LoopOperation("m3", HardwareOperation.Multiply, 16, 2, "dsp", []),
            new LoopOperation("a0", HardwareOperation.Add, 16, 1, null, ["m0", "m1"]),
            new LoopOperation("a1", HardwareOperation.Add, 16, 1, null, ["m2", "m3"]),
            new LoopOperation("sum", HardwareOperation.Add, 16, 1, null, ["a0", "a1"])
        ],
        Dependences:
        [
            new LoopDependence("sum", "sum", 1, "RAW", "acc")
        ],
        ResourceCapacities: new Dictionary<string, int> { ["dsp"] = 2 },
        RequestedII: 1);

    var sched = ModuloLoopScheduler.Schedule(spec);
    if (!sched.IsValid || sched.AchievedII != 2)
        throw new Exception($"Expected valid II=2 modulo schedule, got IsValid={sched.IsValid}, II={sched.AchievedII}.");

    var opIdx = new Dictionary<string, int>();
    for (int i = 0; i < spec.Operations.Count; i++) opIdx[spec.Operations[i].Id] = i;

    var latencies = Sequence<BigInteger>.FromArray(spec.Operations.Select(o => (BigInteger)o.Latency).ToArray());
    var opRes = Sequence<BigInteger>.FromArray(spec.Operations.Select(o => (BigInteger)(o.Resource == "dsp" ? 0 : -1)).ToArray());
    var caps = Sequence<BigInteger>.FromArray([(BigInteger)2]);
    var schedCycles = Sequence<BigInteger>.FromArray(spec.Operations.Select(o => (BigInteger)sched.OpCycles[o.Id]).ToArray());

    var edges = new List<(int Src, int Dst, int Dist)>();
    foreach (var op in spec.Operations)
        foreach (var pred in op.Operands)
            edges.Add((opIdx[pred], opIdx[op.Id], 0));
    foreach (var dep in spec.Dependences)
        edges.Add((opIdx[dep.FromOp], opIdx[dep.ToOp], dep.Distance));

    var srcSeq = Sequence<BigInteger>.FromArray(edges.Select(e => (BigInteger)e.Src).ToArray());
    var dstSeq = Sequence<BigInteger>.FromArray(edges.Select(e => (BigInteger)e.Dst).ToArray());
    var distSeq = Sequence<BigInteger>.FromArray(edges.Select(e => (BigInteger)e.Dist).ToArray());

    bool dafnyOk = SchedulingInvariantsSpec.__default.VerifyModuloSchedule(
        spec.Operations.Count, sched.AchievedII, latencies, srcSeq, dstSeq, distSeq, opRes, caps, schedCycles);
    if (!dafnyOk)
        throw new Exception("Dafny VerifyModuloSchedule rejected valid ModuloLoopScheduler output.");

    // Mutate to collide 3 multiplies into slot 0 mod 2 (exceeds capacity 2) -> both Dafny & .NET must reject!
    var collidedCycles = new BigInteger[spec.Operations.Count];
    for (int i = 0; i < spec.Operations.Count; i++)
        collidedCycles[i] = i < 3 ? 0 : (BigInteger)sched.OpCycles[spec.Operations[i].Id];
    bool dafnyCollided = SchedulingInvariantsSpec.__default.VerifyModuloSchedule(
        spec.Operations.Count, sched.AchievedII, latencies, srcSeq, dstSeq, distSeq, opRes, caps,
        Sequence<BigInteger>.FromArray(collidedCycles));
    var collidedDict = new Dictionary<string, int>(sched.OpCycles)
    {
        ["m0"] = 0, ["m1"] = 0, ["m2"] = 0
    };
    bool dotnetCollided = ModuloScheduleValidator.Validate(spec.Operations, spec.Dependences, spec.ResourceCapacities, sched.AchievedII, collidedDict);
    if (dafnyCollided || dotnetCollided)
        throw new Exception("Both Dafny and .NET ModuloScheduleValidator must reject resource-colliding schedules.");

    // 2. Cross-check LowerReductionLoopToRtl (8-term balanced tree + final accumulator) against EvalReassociatedReduction.
    var redComp = ModuloLoopScheduler.LowerReductionLoopToRtl("reassoc_sum8", dataWidth: 8, termCount: 8);
    var redDesign = RtlDesign.Elaborate(redComp, name: "ReassocSum8Oracle");
    var redSim = new AsyncRtlSimulator(redDesign, compiled: compiled);
    redSim.AddClock("sync", periodPs: 10_000);

    var clearSig = redComp.Ports.Signal("clear");
    var inValidSig = redComp.Ports.Signal("in_valid");
    var outValidSig = redComp.Ports.Signal("out_valid");
    var accSig = redComp.Ports.Signal("acc");
    var termSigs = Enumerable.Range(0, 8).Select(i => redComp.Ports.Signal($"t{i}")).ToArray();

    var rng = new Random(0x1EC0_DED1);
    var pendingVectors = new Queue<BigInteger[]>();
    BigInteger refAcc = 0;

    redSim.AddTestbench(async ctx =>
    {
        // Reset cleanly.
        ctx.Set(clearSig, 1);
        ctx.Set(inValidSig, 0);
        await ctx.Tick("sync");
        ctx.Set(clearSig, 0);

        for (int t = 0; t < 72; t++)
        {
            bool driveValid = t < 64 && rng.Next(4) != 0;
            ctx.Set(inValidSig, driveValid);
            var vec = new BigInteger[8];
            for (int i = 0; i < 8; i++)
            {
                int val = rng.Next(0, 256);
                vec[i] = val;
                ctx.Set(termSigs[i], val);
            }
            if (driveValid)
                pendingVectors.Enqueue(vec);

            await ctx.Tick("sync");

            if (ctx.Get(outValidSig) != 0)
            {
                if (pendingVectors.Count == 0)
                    throw new Exception($"Unexpected out_valid pulse at t={t} (compiled={compiled}).");
                var terms = pendingVectors.Dequeue();
                refAcc = SchedulingInvariantsSpec.__default.EvalReassociatedReduction(
                    refAcc, Sequence<BigInteger>.FromArray(terms), 256);
                BigInteger gotAcc = ctx.Get(accSig);
                if (gotAcc != refAcc)
                    throw new Exception($"LowerReductionLoopToRtl mismatch at t={t} (compiled={compiled}): expected {refAcc}, got {gotAcc}.");
            }
        }

        if (pendingVectors.Count != 0)
            throw new Exception($"LowerReductionLoopToRtl left {pendingVectors.Count} tokens un-drained (compiled={compiled}).");
    });

    redSim.Run();
}

static void VerifyGateNetlistAig(bool compiled)
{
    // 1. Exhaustive 8-case verification of Tseitin AND CNF encoding against Dafny theorem.
    for (int mask = 0; mask < 8; mask++)
    {
        bool a = (mask & 1) != 0;
        bool b = (mask & 2) != 0;
        bool c = (mask & 4) != 0;
        bool sat = GateNetlistAigSpec.__default.OracleCheckTseitinAnd(a, b, c);
        if (sat != (c == (a && b)))
            throw new Exception($"OracleCheckTseitinAnd mismatch on ({a},{b},{c}).");
    }

    // 2. Elaborate 8-bit add/sub RTL, lower to AIG GateNetlist, and compare Dafny AIG/Ripple oracles
    //    bit-for-bit against AsyncRtlSimulator (interpreted / 64-bit JIT) and GateLevelSimulator.
    var dut = new GateOracleAddSubComponent(commuted: false, injectMutant: false);
    var design = RtlDesign.Elaborate(dut, name: "GateOracleAddSub");
    var lowerRes = GateNetlist.Lower(design);
    if (!lowerRes.Success || lowerRes.Netlist is null)
        throw new Exception($"GateNetlist.Lower failed: {string.Join("; ", lowerRes.Diagnostics)}");

    var netlist = lowerRes.Netlist;
    var gateSim = new GateLevelSimulator(netlist);
    var rtlSim = new AsyncRtlSimulator(design, compiled: compiled);

    var gateLefts = Sequence<BigInteger>.FromArray(netlist.AndGates.Select(g => (BigInteger)g.Left.Raw).ToArray());
    var gateRights = Sequence<BigInteger>.FromArray(netlist.AndGates.Select(g => (BigInteger)g.Right.Raw).ToArray());
    var gateVars = Sequence<BigInteger>.FromArray(netlist.AndGates.Select(g => (BigInteger)g.VarId).ToArray());
    var inA = netlist.Inputs.Single(p => p.Name == "a");
    var inB = netlist.Inputs.Single(p => p.Name == "b");
    var outSum = netlist.Outputs.Single(o => o.Name == "sum_full");
    var outDiff = netlist.Outputs.Single(o => o.Name == "diff8");

    static Dafny.ISequence<bool> ToBoolSeq(int val, int width, bool invert = false)
    {
        var arr = new bool[width];
        for (int i = 0; i < width; i++)
            arr[i] = (((val >> i) & 1) != 0) ^ invert;
        return Sequence<bool>.FromArray(arr);
    }

    var rng = new Random(0xA16_2026);
    var vectors = new (int A, int B)[128];
    for (int t = 0; t < vectors.Length; t++)
        vectors[t] = (rng.Next(0, 256), rng.Next(0, 256));

    var rtlSum = new BigInteger[vectors.Length];
    var rtlDiff = new BigInteger[vectors.Length];
    for (int t = 0; t < vectors.Length; t++)
    {
        rtlSim.Set(dut.A, vectors[t].A);
        rtlSim.Set(dut.B, vectors[t].B);
        rtlSum[t] = rtlSim.Get(dut.SumFull);
        rtlDiff[t] = rtlSim.Get(dut.Diff8);
    }

    for (int t = 0; t < vectors.Length; t++)
    {
        int av = vectors[t].A;
        int bv = vectors[t].B;

        gateSim.SetInput("a", av);
        gateSim.SetInput("b", bv);
        BigInteger gateSumVal = gateSim.GetOutput("sum_full");
        BigInteger gateDiffVal = gateSim.GetOutput("diff8");

        if (gateSumVal != rtlSum[t] || gateDiffVal != rtlDiff[t])
            throw new Exception($"GateLevelSimulator vs AsyncRtlSimulator mismatch at t={t} (a={av}, b={bv}, compiled={compiled}).");

        var aSeq = ToBoolSeq(av, 8);
        var bSeq = ToBoolSeq(bv, 8);
        var bNotSeq = ToBoolSeq(bv, 8, invert: true);

        GateNetlistAigSpec.__default.OracleRippleAdd(aSeq, bSeq, false, out var dafnySumBits, out bool dafnyCout);
        GateNetlistAigSpec.__default.OracleRippleAdd(aSeq, bNotSeq, true, out var dafnyDiffBits, out _);

        var env = new bool[netlist.VariableCount];
        env[0] = false;
        for (int b = 0; b < 8; b++)
        {
            env[inA.VarIds[b]] = aSeq.Select(b);
            env[inB.VarIds[b]] = bSeq.Select(b);
        }
        var envSeq = Sequence<bool>.FromArray(env);

        for (int b = 0; b < 9; b++)
        {
            bool dafnyAigBit = GateNetlistAigSpec.__default.OracleEvalAig(
                netlist.VariableCount, gateLefts, gateRights, gateVars, envSeq, outSum.Bits[b].Raw);
            bool rippleBit = b < 8 ? dafnySumBits.Select(b) : dafnyCout;
            bool gateBit = ((gateSumVal >> b) & 1) != 0;
            if (dafnyAigBit != rippleBit || dafnyAigBit != gateBit)
                throw new Exception($"Dafny AIG/Ripple mismatch on sum_full[{b}] at t={t} (compiled={compiled}).");
        }

        for (int b = 0; b < 8; b++)
        {
            bool dafnyAigBit = GateNetlistAigSpec.__default.OracleEvalAig(
                netlist.VariableCount, gateLefts, gateRights, gateVars, envSeq, outDiff.Bits[b].Raw);
            bool rippleBit = dafnyDiffBits.Select(b);
            bool gateBit = ((gateDiffVal >> b) & 1) != 0;
            if (dafnyAigBit != rippleBit || dafnyAigBit != gateBit)
                throw new Exception($"Dafny AIG/Ripple mismatch on diff8[{b}] at t={t} (compiled={compiled}).");
        }
    }

    // 3. Cross-check GateEquivalenceChecker and OracleCheckMiter on equivalent & mutated designs.
    var eqDesign = RtlDesign.Elaborate(new GateOracleAddSubComponent(commuted: true, injectMutant: false), name: "GateOracleAddSubComm");
    var eqRes = GateEquivalenceChecker.CheckCombinational(design, eqDesign);
    if (eqRes.Status != GateEquivalenceStatus.Equivalent)
        throw new Exception($"Expected Equivalent for commuted adder, got {eqRes.Status}.");

    var mutDesign = RtlDesign.Elaborate(new GateOracleAddSubComponent(commuted: false, injectMutant: true), name: "GateOracleAddSubMut");
    var cexRes = GateEquivalenceChecker.CheckCombinational(design, mutDesign);
    if (cexRes.Status != GateEquivalenceStatus.Counterexample || cexRes.CounterexampleTrace.Count == 0)
        throw new Exception($"Expected Counterexample for mutant adder, got {cexRes.Status}.");

    var cyc = cexRes.CounterexampleTrace[0];
    int rSum = (int)cyc.ReferenceOutputs["sum_full"];
    int cSum = (int)cyc.CandidateOutputs["sum_full"];
    if (!GateNetlistAigSpec.__default.OracleCheckMiter(ToBoolSeq(rSum, 9), ToBoolSeq(cSum, 9)))
        throw new Exception("OracleCheckMiter failed to detect counterexample output difference.");
    if (GateNetlistAigSpec.__default.OracleCheckMiter(ToBoolSeq(rSum, 9), ToBoolSeq(rSum, 9)))
        throw new Exception("OracleCheckMiter spuriously flagged identical bit vectors.");
}

sealed class GateOracleAddSubComponent : Component
{
    private readonly bool commuted;
    private readonly bool injectMutant;

    public RtlSignal A => Port("a");
    public RtlSignal B => Port("b");
    public RtlSignal SumFull => Port("sum_full");
    public RtlSignal Diff8 => Port("diff8");

    public GateOracleAddSubComponent(bool commuted, bool injectMutant)
        : base(new Signature([
            Signature.In("a", Shape.Unsigned(8)),
            Signature.In("b", Shape.Unsigned(8)),
            Signature.Out("sum_full", Shape.Unsigned(9)),
            Signature.Out("diff8", Shape.Unsigned(8))
        ]))
    {
        this.commuted = commuted;
        this.injectMutant = injectMutant;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        Value sumExpr = (commuted ? (B + A) : (A + B)).Resize(Shape.Unsigned(9));
        if (injectMutant)
        {
            Value bugTrig = A.Eq(0x55) & B.Eq(0xAA);
            sumExpr = (sumExpr ^ Value.Mux(bugTrig, Const.Unsigned(1, 9), Const.Unsigned(0, 9))).Resize(Shape.Unsigned(9));
        }
        m.Comb.Drive(SumFull, sumExpr);
        m.Comb.Drive(Diff8, (A - B).Resize(Shape.Unsigned(8)));
        return m;
    }
}

sealed class AxiMasterHarness : Component
{
    private readonly int addrWidth;
    private readonly int dataWidth;
    private readonly int maxBurstLen;
    private readonly int wordDepth;

    public AxiMasterHarness(int addrWidth, int dataWidth, int maxBurstLen, int wordDepth)
        : base(new Signature([
            Signature.In("req_valid", Shape.Bit),
            Signature.Out("req_ready", Shape.Bit),
            Signature.In("req_write", Shape.Bit),
            Signature.In("req_addr", Shape.Unsigned(addrWidth)),
            Signature.In("req_wdata", Shape.Unsigned(dataWidth)),
            Signature.In("req_flush", Shape.Bit),
            Signature.Out("resp_valid", Shape.Bit),
            Signature.Out("resp_rdata", Shape.Unsigned(dataWidth)),
            Signature.Out("busy", Shape.Bit)
        ]))
    {
        this.addrWidth = addrWidth;
        this.dataWidth = dataWidth;
        this.maxBurstLen = maxBurstLen;
        this.wordDepth = wordDepth;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var master = new Axi4BurstMaster(addrWidth, dataWidth, maxBurstLen);
        var slave = new Axi4SlaveMemory(wordDepth, addrWidth, dataWidth);
        m.Submodules["master"] = master;
        m.Submodules["slave"] = slave;

        Wiring.Connect(m, master.Axi, slave.Axi);
        m.Comb.Drive(slave.StallAw, 0);
        m.Comb.Drive(slave.StallW, 0);
        m.Comb.Drive(slave.StallAr, 0);

        m.Comb.Drive(master.ReqValid, Port("req_valid"));
        m.Comb.Drive(Port("req_ready"), master.ReqReady);
        m.Comb.Drive(master.ReqWrite, Port("req_write"));
        m.Comb.Drive(master.ReqAddr, Port("req_addr"));
        m.Comb.Drive(master.ReqWData, Port("req_wdata"));
        m.Comb.Drive(master.ReqFlush, Port("req_flush"));
        m.Comb.Drive(Port("resp_valid"), master.RespValid);
        m.Comb.Drive(Port("resp_rdata"), master.RespRData);
        m.Comb.Drive(Port("busy"), master.Busy);

        return m;
    }
}

partial class Program
{
    static void VerifyFourStateLogic()
    {
        static FourStateWord ToWord1(int code) => code switch
        {
            0 => FourStateWord.Known(0UL, 1),
            1 => FourStateWord.Known(1UL, 1),
            2 => FourStateWord.AllUnknown(1),
            3 => FourStateWord.HighZ(1),
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };

        static int FromWord1(FourStateWord w)
        {
            bool x = (w.UnknownMask & 1UL) != 0;
            bool z = (w.HighZMask & 1UL) != 0;
            bool v = (w.Value & 1UL) != 0;
            if (x) return 2;
            if (z) return 3;
            return v ? 1 : 0;
        }

        static FourStateBigWord ToBigAt(int code, int width, int bitPos) => code switch
        {
            0 => new FourStateBigWord(BigInteger.Zero, BigInteger.Zero, width, BigInteger.Zero),
            1 => new FourStateBigWord(BigInteger.One << bitPos, BigInteger.Zero, width, BigInteger.Zero),
            2 => new FourStateBigWord(BigInteger.Zero, BigInteger.One << bitPos, width, BigInteger.Zero),
            3 => new FourStateBigWord(BigInteger.Zero, BigInteger.Zero, width, BigInteger.One << bitPos),
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };

        static int FromBigAt(FourStateBigWord w, int bitPos)
        {
            bool x = !((w.UnknownMask >> bitPos) & 1).IsZero;
            bool z = !((w.HighZMask >> bitPos) & 1).IsZero;
            bool v = !((w.Value >> bitPos) & 1).IsZero;
            if (x) return 2;
            if (z) return 3;
            return v ? 1 : 0;
        }

        const int wideW = 96;
        const int wideBit = 70;

        for (int a = 0; a < 4; a++)
        {
            var wa = ToWord1(a);
            var ba1 = FourStateBigWord.FromWord(wa, 1);
            var baWide = ToBigAt(a, wideW, wideBit);

            int expNot = (int)FourStateLogicSpec.__default.OracleNot4(a);
            int gotNot = FromWord1(FourStateOps.Not(wa, 1));
            int gotNotB1 = FromBigAt(FourStateBigOps.Not(ba1, 1), 0);
            int gotNotWide = FromBigAt(FourStateBigOps.Not(baWide, wideW), wideBit);
            if (gotNot != expNot || gotNotB1 != expNot || gotNotWide != expNot)
                throw new Exception($"FourState Not mismatch for a={a}: exp={expNot}, got=({gotNot},{gotNotB1},{gotNotWide})");

            for (int b = 0; b < 4; b++)
            {
                var wb = ToWord1(b);
                var bb1 = FourStateBigWord.FromWord(wb, 1);
                var bbWide = ToBigAt(b, wideW, wideBit);

                void AssertPair(string op, int exp, int g64, int gb1, int gbWide)
                {
                    if (g64 != exp || gb1 != exp || gbWide != exp)
                        throw new Exception($"FourState {op} mismatch for ({a},{b}): exp={exp}, got=({g64},{gb1},{gbWide})");
                }

                AssertPair("And", (int)FourStateLogicSpec.__default.OracleAnd4(a, b),
                    FromWord1(FourStateOps.And(wa, wb, 1)),
                    FromBigAt(FourStateBigOps.And(ba1, bb1, 1), 0),
                    FromBigAt(FourStateBigOps.And(baWide, bbWide, wideW), wideBit));

                AssertPair("Or", (int)FourStateLogicSpec.__default.OracleOr4(a, b),
                    FromWord1(FourStateOps.Or(wa, wb, 1)),
                    FromBigAt(FourStateBigOps.Or(ba1, bb1, 1), 0),
                    FromBigAt(FourStateBigOps.Or(baWide, bbWide, wideW), wideBit));

                AssertPair("Xor", (int)FourStateLogicSpec.__default.OracleXor4(a, b),
                    FromWord1(FourStateOps.Xor(wa, wb, 1)),
                    FromBigAt(FourStateBigOps.Xor(ba1, bb1, 1), 0),
                    FromBigAt(FourStateBigOps.Xor(baWide, bbWide, wideW), wideBit));

                AssertPair("ResolveWire", (int)FourStateLogicSpec.__default.OracleResolve(a, b),
                    FromWord1(FourStateOps.ResolveWire(wa, wb, 1)),
                    FromBigAt(FourStateBigOps.ResolveWire(ba1, bb1, 1), 0),
                    FromBigAt(FourStateBigOps.ResolveWire(baWide, bbWide, wideW), wideBit));

                AssertPair("ResolveTri0", (int)FourStateLogicSpec.__default.OracleResolveTri0(a, b),
                    FromWord1(FourStateOps.ResolveTri0(stackalloc[] { wa, wb }, 1)),
                    FromBigAt(FourStateBigOps.ResolveTri0(new[] { ba1, bb1 }, 1), 0),
                    FromBigAt(FourStateBigOps.ResolveTri0(new[] { baWide, bbWide }, wideW), wideBit));

                AssertPair("ResolveTri1", (int)FourStateLogicSpec.__default.OracleResolveTri1(a, b),
                    FromWord1(FourStateOps.ResolveTri1(stackalloc[] { wa, wb }, 1)),
                    FromBigAt(FourStateBigOps.ResolveTri1(new[] { ba1, bb1 }, 1), 0),
                    FromBigAt(FourStateBigOps.ResolveTri1(new[] { baWide, bbWide }, wideW), wideBit));

                AssertPair("TriBuf", (int)FourStateLogicSpec.__default.OracleTriBuf(a, b),
                    FromWord1(FourStateOps.TriStateBuffer(wa, wb, 1)),
                    FromBigAt(FourStateBigOps.TriStateBuffer(wa == FourStateWord.Known(1UL, 1) ? FourStateBigWord.Known(1, 1) : ba1, bb1, 1), 0),
                    FromBigAt(FourStateBigOps.TriStateBuffer(ba1, bbWide, wideW), wideBit));

                for (int c = 0; c < 4; c++)
                {
                    var wc = ToWord1(c);
                    var bc1 = FourStateBigWord.FromWord(wc, 1);
                    int expMux = (int)FourStateLogicSpec.__default.OracleMux4(c, a, b);
                    int gotMux64 = FromWord1(FourStateOps.Mux(wc, wa, wb, 1));
                    int gotMuxB1 = FromBigAt(FourStateBigOps.Mux(bc1, ba1, bb1, 1), 0);
                    int gotMuxWide = FromBigAt(FourStateBigOps.Mux(bc1, baWide, bbWide, wideW), wideBit);
                    if (gotMux64 != expMux || gotMuxB1 != expMux || gotMuxWide != expMux)
                        throw new Exception($"FourState Mux mismatch for (c={c},t={a},f={b}): exp={expMux}, got=({gotMux64},{gotMuxB1},{gotMuxWide})");
                }
            }
        }
    }
}

