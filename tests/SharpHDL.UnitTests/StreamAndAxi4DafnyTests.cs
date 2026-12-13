using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class StreamAndAxi4DafnyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Axi4BurstSplitter_and_Rtl_clamp_at_4KiB_page_boundaries_and_256_beat_limit(bool compiled)
    {
        var splitter = new Axi4BurstSplitterRtl(addrWidth: 32, countWidth: 16, maxBurstLen: 16, bytesPerBeat: 4);
        var design = RtlDesign.Elaborate(splitter, name: "AxiSplitter4KTest");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);

        (ulong Addr, int Rem, int ExpectedBeats)[] cases =
        [
            (0x0000_0FF0UL, 16, 4),  // 16 bytes left in page 0 -> 4 beats max
            (0x0000_0FF4UL, 8,  3),  // 12 bytes left -> 3 beats
            (0x0000_0FF8UL, 8,  2),  // 8 bytes left -> 2 beats
            (0x0000_0FFCUL, 8,  1),  // 4 bytes left -> 1 beat
            (0x0000_1000UL, 32, 16), // page aligned -> capped at maxBurstLen=16
            (0x0000_1FE0UL, 32, 8),  // 32 bytes left in page 1 -> 8 beats
            (0x0000_1FFCUL, 1,  1),  // remaining=1 dominates
            (0x0000_2000UL, 5,  5),  // remaining=5 dominates
        ];

        foreach (var (addr, rem, exp) in cases)
        {
            Assert.Equal(exp, Axi4BurstSplitter.ComputeBurstBeats(addr, rem, maxBurstLen: 16, bytesPerBeat: 4));

            sim.Set(splitter.ByteAddr, addr);
            sim.Set(splitter.RemainingBeats, rem);
            Assert.Equal(exp, (int)sim.Get(splitter.BurstBeats));
            Assert.Equal(exp - 1, (int)sim.Get(splitter.AxLen));
        }

        // Also check 256-beat AXI4 cap on aligned 4-byte beats starting at page offset 0.
        Assert.Equal(256, Axi4BurstSplitter.ComputeBurstBeats(0x0000_4000UL, 512, maxBurstLen: 256, bytesPerBeat: 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Tier", "ExternalHdl")]
    public void Axi4BurstMaster_coalesces_writes_splits_4KiB_prefetches_snoops_and_passes_iverilog_yosys(bool compiled)
    {
        // Word depth 2048 spans 8192 bytes (2 x 4 KiB pages) so 0xFF4..0x100C crosses the 4 KiB boundary!
        var harness = new Axi4SystemHarness(addrWidth: 16, dataWidth: 32, maxBurstLen: 4, wordDepth: 2048);
        var design = RtlDesign.Elaborate(harness, name: "Axi4MasterSlaveSystem");

        // Verify Verilog compiles cleanly in Icarus Verilog -g2012 -Wall and Yosys hierarchy/proc/check.
        if (!compiled)
        {
            string verilog = MultiDomainVerilogEmitter.Emit(design);
            RunIverilogAndYosysCheck(verilog, "Axi4MasterSlaveSystem");
        }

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
        var busy = harness.Ports.Signal("busy");

        var awFire = harness.Ports.Signal("aw_fire");
        var awAddr = harness.Ports.Signal("aw_addr");
        var awLen = harness.Ports.Signal("aw_len");
        var arFire = harness.Ports.Signal("ar_fire");
        var arAddr = harness.Ports.Signal("ar_addr");
        var arLen = harness.Ports.Signal("ar_len");

        var awBursts = new List<(ulong Addr, int Beats)>();
        var arBursts = new List<(ulong Addr, int Beats)>();

        void RecordBusEvents(SimContext ctx)
        {
            if (ctx.Get(awFire) != 0)
            {
                ulong a = (ulong)ctx.Get(awAddr);
                int beats = (int)ctx.Get(awLen) + 1;
                Assert.True((a & 0xFFFu) + (ulong)beats * 4 <= 4096, $"AW crossed 4 KiB boundary at 0x{a:X} ({beats} beats).");
                awBursts.Add((a, beats));
            }
            if (ctx.Get(arFire) != 0)
            {
                ulong a = (ulong)ctx.Get(arAddr);
                int beats = (int)ctx.Get(arLen) + 1;
                Assert.True((a & 0xFFFu) + (ulong)beats * 4 <= 4096, $"AR crossed 4 KiB boundary at 0x{a:X} ({beats} beats).");
                arBursts.Add((a, beats));
            }
        }

        async System.Threading.Tasks.Task WriteWord(SimContext ctx, ulong byteAddr, uint val)
        {
            int guard = 0;
            while (ctx.Get(reqReady) == 0)
            {
                Assert.True(++guard < 128);
                RecordBusEvents(ctx);
                await ctx.Tick("sync");
            }
            ctx.Set(reqValid, 1);
            ctx.Set(reqWrite, 1);
            ctx.Set(reqAddr, byteAddr);
            ctx.Set(reqWData, val);
            RecordBusEvents(ctx);
            await ctx.Tick("sync");
            ctx.Set(reqValid, 0);
        }

        async System.Threading.Tasks.Task<(uint Value, int Cycles)> ReadWord(SimContext ctx, ulong byteAddr)
        {
            int guard = 0;
            while (ctx.Get(reqReady) == 0)
            {
                Assert.True(++guard < 128);
                RecordBusEvents(ctx);
                await ctx.Tick("sync");
            }
            ctx.Set(reqValid, 1);
            ctx.Set(reqWrite, 0);
            ctx.Set(reqAddr, byteAddr);
            RecordBusEvents(ctx);
            await ctx.Tick("sync");
            ctx.Set(reqValid, 0);

            int cycles = 1;
            while (ctx.Get(respValid) == 0)
            {
                Assert.True(++cycles < 128);
                RecordBusEvents(ctx);
                await ctx.Tick("sync");
            }
            return ((uint)ctx.Get(respRData), cycles);
        }

        sim.AddTestbench(async ctx =>
        {
            ctx.Set(reqValid, 0);
            ctx.Set(reqFlush, 0);

            // 1. Sequential 4-write coalescing at 0x0040..0x004C -> single 4-beat AW burst!
            await WriteWord(ctx, 0x0040, 0xA001u);
            await WriteWord(ctx, 0x0044, 0xA002u);
            await WriteWord(ctx, 0x0048, 0xA003u);
            await WriteWord(ctx, 0x004C, 0xA004u);

            // Wait for flush idle so we inspect awBursts.
            for (int i = 0; i < 16 && ctx.Get(busy) != 0; i++)
            {
                RecordBusEvents(ctx);
                await ctx.Tick("sync");
            }
            Assert.Contains(awBursts, b => b.Addr == 0x0040 && b.Beats == 4);

            // 2. Read miss at 0x0040 prefetches 0x0040..0x004C; read at 0x0044 & 0x004C must be 1-cycle cache hits!
            int arBefore = arBursts.Count;
            var (r0, _) = await ReadWord(ctx, 0x0040);
            Assert.Equal(0xA001u, r0);
            int arAfterMiss = arBursts.Count;
            Assert.Equal(arBefore + 1, arAfterMiss);

            var (r1, c1) = await ReadWord(ctx, 0x0044);
            var (r3, c3) = await ReadWord(ctx, 0x004C);
            Assert.Equal(0xA002u, r1);
            Assert.Equal(0xA004u, r3);
            Assert.Equal(1, c1);
            Assert.Equal(1, c3);
            Assert.Equal(arAfterMiss, arBursts.Count); // zero extra AR transactions on read hit!

            // 3. Write-to-read snoop coherence: write 0x0048 (non-sequential), read 0x0048 returns updated value.
            await WriteWord(ctx, 0x0048, 0xBEEF_CAFEu);
            var (r2Snoop, _) = await ReadWord(ctx, 0x0048);
            Assert.Equal(0xBEEF_CAFEu, r2Snoop);

            // 4. Write across 4 KiB boundary: 0x0FF4, 0x0FF8, 0x0FFC, 0x1000, 0x1004, 0x1008.
            int awBefore4K = awBursts.Count;
            await WriteWord(ctx, 0x0FF4, 0x4B01u);
            await WriteWord(ctx, 0x0FF8, 0x4B02u);
            await WriteWord(ctx, 0x0FFC, 0x4B03u);
            await WriteWord(ctx, 0x1000, 0x4B04u); // page switch must split previous burst at 3 beats!
            await WriteWord(ctx, 0x1004, 0x4B05u);
            await WriteWord(ctx, 0x1008, 0x4B06u);

            // Flush trailing dirty burst.
            ctx.Set(reqFlush, 1);
            for (int i = 0; i < 20; i++)
            {
                RecordBusEvents(ctx);
                await ctx.Tick("sync");
                ctx.Set(reqFlush, 0);
                if (ctx.Get(busy) == 0 && ctx.Get(reqReady) != 0 && i > 4) break;
            }

            Assert.Contains(awBursts.Skip(awBefore4K), b => b.Addr == 0x0FF4 && b.Beats == 3);

            Assert.Equal(0x4B01u, (await ReadWord(ctx, 0x0FF4)).Value);
            Assert.Equal(0x4B03u, (await ReadWord(ctx, 0x0FFC)).Value);
            Assert.Equal(0x4B04u, (await ReadWord(ctx, 0x1000)).Value);
            Assert.Equal(0x4B06u, (await ReadWord(ctx, 0x1008)).Value);
        });

        sim.Run();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void StreamSplit_and_StreamMerge_conserve_tokens_without_loss_or_duplication(bool compiled, bool strictRoundRobin)
    {
        var splitMerge = new SplitMergeRoundTrip(strictRoundRobin);
        var design = RtlDesign.Elaborate(splitMerge, name: strictRoundRobin ? "SplitMergeStrict" : "SplitMergeWork");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        var inValid = splitMerge.Ports.Signal("in_valid");
        var inReady = splitMerge.Ports.Signal("in_ready");
        var inData = splitMerge.Ports.Signal("in_data");
        var outValid = splitMerge.Ports.Signal("out_valid");
        var outReady = splitMerge.Ports.Signal("out_ready");
        var outData = splitMerge.Ports.Signal("out_data");

        var rng = new Random(0x57E4_1234 + (strictRoundRobin ? 1 : 2));
        var sentPerLane = new Queue<int>[4];
        for (int i = 0; i < 4; i++) sentPerLane[i] = new Queue<int>();
        var receivedSet = new HashSet<int>();
        int sentCount = 0, receivedCount = 0;

        sim.AddTestbench(async ctx =>
        {
            for (int t = 0; t < 240; t++)
            {
                bool draining = t >= 180;
                bool v = !draining && rng.Next(4) != 0;
                bool r = draining || rng.Next(3) != 0;
                int payload = t + 1; // unique token id (fits in 16-bit)

                ctx.Set(inValid, v);
                ctx.Set(inData, payload);
                ctx.Set(outReady, r);

                if (v && ctx.Get(inReady) != 0)
                {
                    sentPerLane[sentCount % 4].Enqueue(payload);
                    sentCount++;
                }

                if (ctx.Get(outValid) != 0 && r)
                {
                    int got = (int)ctx.Get(outData);
                    Assert.True(receivedSet.Add(got), $"Duplicate output token {got} at cycle {t}.");
                    receivedCount++;
                }

                await ctx.Tick("sync");
            }

            Assert.Equal(sentCount, receivedCount);
            Assert.True(sentCount > 60);
        });

        sim.Run();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamOfBlocks_double_buffered_ping_pong_transfers_blocks_without_tearing(bool compiled)
    {
        var sob = new StreamOfBlocks(Shape.Unsigned(16), blockDepth: 8);
        var design = RtlDesign.Elaborate(sob, name: "PingPong8");
        var sim = new AsyncRtlSimulator(design, compiled: compiled);
        sim.AddClock("sync", periodPs: 10_000);

        sim.AddTestbench(async ctx =>
        {
            var expectedBlocks = new Queue<ushort[]>();
            var rng = new Random(0x310C_4321);

            for (int b = 0; b < 6; b++)
            {
                Assert.NotEqual(BigInteger.Zero, ctx.Get(sob.WrAcquireReady));
                var block = new ushort[8];
                for (int k = 0; k < 8; k++)
                {
                    block[k] = (ushort)((b << 8) | rng.Next(1, 255));
                    ctx.Set(sob.WrAddr, k);
                    ctx.Set(sob.WrData, block[k]);
                    ctx.Set(sob.WrEn, 1);
                    ctx.Set(sob.WrCommit, 0);
                    ctx.Set(sob.RdRelease, 0);
                    await ctx.Tick("sync");
                }
                ctx.Set(sob.WrEn, 0);

                // Verify previously committed block while committing current write bank (banks must never match).
                bool rdAvail = ctx.Get(sob.RdAvailable) != 0;
                if (rdAvail)
                    Assert.NotEqual(ctx.Get(sob.WrBank), ctx.Get(sob.RdBank));

                var readFront = expectedBlocks.Count > 0 ? expectedBlocks.Peek() : null;
                if (readFront is not null)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        ctx.Set(sob.RdAddr, k);
                        Assert.Equal(readFront[k], (ushort)ctx.Get(sob.RdData));
                    }
                }

                ctx.Set(sob.WrCommit, 1);
                ctx.Set(sob.RdRelease, readFront is not null);
                if (readFront is not null) _ = expectedBlocks.Dequeue();
                expectedBlocks.Enqueue(block);
                await ctx.Tick("sync");
                ctx.Set(sob.WrCommit, 0);
                ctx.Set(sob.RdRelease, 0);
            }

            // Drain final block.
            while (expectedBlocks.Count > 0)
            {
                Assert.NotEqual(BigInteger.Zero, ctx.Get(sob.RdAvailable));
                var front = expectedBlocks.Dequeue();
                for (int k = 0; k < 8; k++)
                {
                    ctx.Set(sob.RdAddr, k);
                    Assert.Equal(front[k], (ushort)ctx.Get(sob.RdData));
                }
                ctx.Set(sob.RdRelease, 1);
                await ctx.Tick("sync");
                ctx.Set(sob.RdRelease, 0);
            }
            Assert.Equal(BigInteger.Zero, ctx.Get(sob.FullCount));
        });

        sim.Run();
    }

    [Theory]
    [InlineData(2, true)]   // Shallow bypass FIFO (depth 2 < frame size 4) deadlocks and is attributed!
    [InlineData(4, false)]  // Sized bypass FIFO (depth 4 >= frame size 4) completes cleanly!
    public void DataflowDeadlockAnalyzer_detects_and_attributes_shallow_diamond_bypass_channel(
        int bypassDepth,
        bool expectDeadlock)
    {
        const int FrameSize = 4;
        var diamond = new DiamondDataflowSystem(bypassDepth, FrameSize);
        var design = RtlDesign.Elaborate(diamond, name: $"DiamondD{bypassDepth}");
        var sim = new AsyncRtlSimulator(design, compiled: true);
        sim.AddClock("sync", periodPs: 10_000);

        var analyzer = new DataflowDeadlockAnalyzer(
        [
            new MonitoredStreamChannel(
                "bypass_fifo_in",
                diamond.Ports.Signal("bypass_in_valid"),
                diamond.Ports.Signal("bypass_in_ready"),
                diamond.Ports.Signal("bypass_level"),
                Capacity: bypassDepth,
                ProducerActor: "fork",
                ConsumerActor: "bypass_fifo"),
            new MonitoredStreamChannel(
                "frame_to_join",
                diamond.Ports.Signal("frame_out_valid"),
                diamond.Ports.Signal("join_ready"),
                Level: null,
                Capacity: FrameSize,
                ProducerActor: "frame_collector",
                ConsumerActor: "join")
        ], stallWindow: 8);

        int emittedFrames = 0;
        sim.AddTestbench(async ctx =>
        {
            ctx.Set(diamond.Ports.Signal("src_valid"), 1);
            for (int t = 0; t < 48; t++)
            {
                bool deadlocked = analyzer.ObserveCycle(ctx);
                if (ctx.Get(diamond.Ports.Signal("out_fire")) != 0)
                    emittedFrames++;
                if (deadlocked) break;
                await ctx.Tick("sync");
            }
        });

        sim.Run();

        var report = analyzer.BuildReport();
        Assert.Equal(expectDeadlock, report.DeadlockDetected);
        if (expectDeadlock)
        {
            Assert.True(report.StalledCycles >= 8);
            Assert.Contains(report.SuspectShallowChannels, s => s.ChannelName == "bypass_fifo_in" && s.IsFull);
            Assert.Equal(0, emittedFrames);
        }
        else
        {
            Assert.True(emittedFrames >= 1);
        }
    }

    private static void RunIverilogAndYosysCheck(string verilog, string topModule)
    {
        string tmp = Path.Combine("/tmp", "sharphdl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string vPath = Path.Combine(tmp, "design.v");
            File.WriteAllText(vPath, verilog);

            RunTool("iverilog", $"-g2012 -Wall -s {topModule} -o \"{Path.Combine(tmp, "sim.vvp")}\" \"{vPath}\"");
            RunTool("yosys", $"-q -p \"read_verilog -sv \\\"{vPath}\\\"; hierarchy -check -top {topModule}; proc; check -assert\"");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static void RunTool(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException($"Failed to launch '{fileName}'.");

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"{fileName} failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
    }

    private sealed class Axi4SystemHarness : Component
    {
        private readonly int addrWidth, dataWidth, maxBurstLen, wordDepth;

        public Axi4SystemHarness(int addrWidth, int dataWidth, int maxBurstLen, int wordDepth)
            : base(new Signature([
                Signature.In("req_valid", Shape.Bit),
                Signature.Out("req_ready", Shape.Bit),
                Signature.In("req_write", Shape.Bit),
                Signature.In("req_addr", Shape.Unsigned(addrWidth)),
                Signature.In("req_wdata", Shape.Unsigned(dataWidth)),
                Signature.In("req_flush", Shape.Bit),
                Signature.Out("resp_valid", Shape.Bit),
                Signature.Out("resp_rdata", Shape.Unsigned(dataWidth)),
                Signature.Out("busy", Shape.Bit),
                Signature.Out("aw_fire", Shape.Bit),
                Signature.Out("aw_addr", Shape.Unsigned(addrWidth)),
                Signature.Out("aw_len", Shape.Unsigned(8)),
                Signature.Out("ar_fire", Shape.Bit),
                Signature.Out("ar_addr", Shape.Unsigned(addrWidth)),
                Signature.Out("ar_len", Shape.Unsigned(8))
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

            m.Comb.Drive(Port("aw_fire"), master.Axi.Signal("awvalid") & slave.Axi.Signal("awready"));
            m.Comb.Drive(Port("aw_addr"), master.Axi.Signal("awaddr"));
            m.Comb.Drive(Port("aw_len"), master.Axi.Signal("awlen"));
            m.Comb.Drive(Port("ar_fire"), master.Axi.Signal("arvalid") & slave.Axi.Signal("arready"));
            m.Comb.Drive(Port("ar_addr"), master.Axi.Signal("araddr"));
            m.Comb.Drive(Port("ar_len"), master.Axi.Signal("arlen"));
            return m;
        }
    }

    private sealed class SplitMergeRoundTrip : Component
    {
        private readonly bool strict;

        public SplitMergeRoundTrip(bool strict)
            : base(new Signature([
                Signature.In("in_valid", Shape.Bit),
                Signature.Out("in_ready", Shape.Bit),
                Signature.In("in_data", Shape.Unsigned(16)),
                Signature.Out("out_valid", Shape.Bit),
                Signature.In("out_ready", Shape.Bit),
                Signature.Out("out_data", Shape.Unsigned(16))
            ]))
        {
            this.strict = strict;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var split = new StreamSplit(Shape.Unsigned(16), 4);
            var merge = new StreamMerge(Shape.Unsigned(16), 4, strictRoundRobin: strict);
            m.Submodules["split"] = split;
            m.Submodules["merge"] = merge;

            // Place 4-deep SyncFifo per lane between split and merge to model buffered parallel lanes.
            for (int i = 0; i < 4; i++)
            {
                var fifo = new SyncFifo(16, 4);
                m.Submodules[$"lane_fifo_{i}"] = fifo;
                var sp = split.Output(i);
                var mp = merge.Input(i);

                m.Comb.Drive(fifo.WData, sp.Signal("payload"));
                m.Comb.Drive(fifo.WEn, sp.Signal("valid") & fifo.WRdy);
                m.Comb.Drive(sp.Signal("ready"), fifo.WRdy);

                m.Comb.Drive(mp.Signal("payload"), fifo.RData);
                m.Comb.Drive(mp.Signal("valid"), fifo.RRdy);
                m.Comb.Drive(fifo.REn, fifo.RRdy & mp.Signal("ready"));
            }

            m.Comb.Drive(split.Input.Signal("valid"), Port("in_valid"));
            m.Comb.Drive(split.Input.Signal("payload"), Port("in_data"));
            m.Comb.Drive(Port("in_ready"), split.Input.Signal("ready"));

            m.Comb.Drive(Port("out_valid"), merge.Output.Signal("valid"));
            m.Comb.Drive(Port("out_data"), merge.Output.Signal("payload"));
            m.Comb.Drive(merge.Output.Signal("ready"), Port("out_ready"));
            return m;
        }
    }

    private sealed class DiamondDataflowSystem : Component
    {
        private readonly int bypassDepth;
        private readonly int frameSize;

        public DiamondDataflowSystem(int bypassDepth, int frameSize)
            : base(new Signature([
                Signature.In("src_valid", Shape.Bit),
                Signature.Out("bypass_in_valid", Shape.Bit),
                Signature.Out("bypass_in_ready", Shape.Bit),
                Signature.Out("bypass_level", Shape.Range(bypassDepth + 1)),
                Signature.Out("frame_out_valid", Shape.Bit),
                Signature.Out("join_ready", Shape.Bit),
                Signature.Out("out_fire", Shape.Bit)
            ]))
        {
            this.bypassDepth = bypassDepth;
            this.frameSize = frameSize;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var bypass = new SyncFifo(8, bypassDepth);
            m.Submodules["bypass"] = bypass;

            var draining = RtlSignal.Bit("frame_draining");
            var frameCount = RtlSignal.Range(frameSize + 1, "frame_cnt");

            var collecting = ~draining;
            var frameInReady = collecting & frameCount.Lt(frameSize);
            var forkFire = Port("src_valid") & bypass.WRdy & frameInReady;
            m.Comb.Drive(bypass.WData, Const.Unsigned(0x42, 8));
            m.Comb.Drive(bypass.WEn, forkFire);

            var joinFire = draining & bypass.RRdy;
            m.Comb.Drive(bypass.REn, joinFire);

            m.If(collecting & forkFire, () =>
            {
                m.If(frameCount.Eq(frameSize - 1), () =>
                {
                    m.Sync.Next(draining, 1);
                    m.Sync.Next(frameCount, frameSize);
                }).Else(() =>
                {
                    m.Sync.Next(frameCount, (frameCount + 1).Resize(Shape.Range(frameSize + 1)));
                });
            }).Elif(draining & joinFire, () =>
            {
                m.If(frameCount.Eq(1), () =>
                {
                    m.Sync.Next(draining, 0);
                    m.Sync.Next(frameCount, 0);
                }).Else(() =>
                {
                    m.Sync.Next(frameCount, (frameCount - 1).Resize(Shape.Range(frameSize + 1)));
                });
            });

            m.Comb.Drive(Port("bypass_in_valid"), Port("src_valid") & frameInReady);
            m.Comb.Drive(Port("bypass_in_ready"), bypass.WRdy);
            m.Comb.Drive(Port("bypass_level"), bypass.Level);
            m.Comb.Drive(Port("frame_out_valid"), draining);
            m.Comb.Drive(Port("join_ready"), bypass.RRdy);
            m.Comb.Drive(Port("out_fire"), joinFire & frameCount.Eq(1));
            return m;
        }
    }
}
