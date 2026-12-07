using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// AXI4 4 KiB page-boundary burst splitter (<c>DMA02</c>).
/// Exact .NET boundary mirror of <c>Axi4BurstMasterSpec.ComputeBurstBeats</c> in
/// <c>tests/dafny/Axi4BurstMaster.dfy</c>.
/// </summary>
public static class Axi4BurstSplitter
{
    public const int PageBytes = 4096;
    public const int MaxAxi4IncrBeats = 256;

    /// <summary>
    /// Compute the maximum legal AXI4 <c>INCR</c> burst beat count starting at <paramref name="byteAddress"/>
    /// that fits within <paramref name="remainingBeats"/>, <paramref name="maxBurstLen"/>,
    /// the AXI4 256-beat limit, and the current 4 KiB page.
    /// </summary>
    public static int ComputeBurstBeats(
        ulong byteAddress,
        int remainingBeats,
        int maxBurstLen,
        int bytesPerBeat = 4)
    {
        if (remainingBeats < 1)
            throw new ArgumentOutOfRangeException(nameof(remainingBeats), "remainingBeats must be >= 1.");
        if (maxBurstLen is < 1 or > MaxAxi4IncrBeats)
            throw new ArgumentOutOfRangeException(nameof(maxBurstLen), "maxBurstLen must be in 1..256.");
        if (bytesPerBeat is < 1 or > 64 || (bytesPerBeat & (bytesPerBeat - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerBeat), "bytesPerBeat must be a power of two in 1..64.");
        if ((byteAddress % (ulong)bytesPerBeat) != 0)
            throw new ArgumentException($"byteAddress 0x{byteAddress:X} must be aligned to {bytesPerBeat} bytes.", nameof(byteAddress));

        ulong offsetInPage = byteAddress & 0xFFFu;
        ulong bytesToPageEnd = (ulong)PageBytes - offsetInPage;
        int beatsToPageEnd = (int)(bytesToPageEnd / (ulong)bytesPerBeat);
        int limit = Math.Min(maxBurstLen, Math.Min(MaxAxi4IncrBeats, beatsToPageEnd));
        return Math.Min(remainingBeats, limit);
    }
}

/// <summary>
/// Pure combinational RTL component computing <see cref="Axi4BurstSplitter.ComputeBurstBeats"/>
/// and corresponding AXI4 <c>AxLEN = beats - 1</c> in hardware.
/// </summary>
public sealed class Axi4BurstSplitterRtl : Component
{
    public int AddrWidth { get; }
    public int CountWidth { get; }
    public int MaxBurstLen { get; }
    public int BytesPerBeat { get; }

    public RtlSignal ByteAddr => Port("byte_addr");
    public RtlSignal RemainingBeats => Port("remaining_beats");
    public RtlSignal BurstBeats => Port("burst_beats");
    public RtlSignal AxLen => Port("axlen");

    public Axi4BurstSplitterRtl(
        int addrWidth = 32,
        int countWidth = 16,
        int maxBurstLen = 16,
        int bytesPerBeat = 4,
        string? prefix = null)
        : base(new Signature([
            Signature.In("byte_addr", Shape.Unsigned(addrWidth)),
            Signature.In("remaining_beats", Shape.Unsigned(countWidth)),
            Signature.Out("burst_beats", Shape.Unsigned(9)),
            Signature.Out("axlen", Shape.Unsigned(8))
        ]), prefix)
    {
        if (addrWidth is < 13 or > 64) throw new ArgumentOutOfRangeException(nameof(addrWidth));
        if (countWidth is < 9 or > 32) throw new ArgumentOutOfRangeException(nameof(countWidth));
        if (maxBurstLen is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxBurstLen));
        if (bytesPerBeat is < 1 or > 64 || (bytesPerBeat & (bytesPerBeat - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerBeat));

        AddrWidth = addrWidth;
        CountWidth = countWidth;
        MaxBurstLen = maxBurstLen;
        BytesPerBeat = bytesPerBeat;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        int shift = BitOperations.Log2((uint)BytesPerBeat);

        var offsetInPage = ByteAddr[0..12].Resize(Shape.Unsigned(13));
        var bytesToEnd = (Const.Unsigned(4096, 13) - offsetInPage).Resize(Shape.Unsigned(13));
        var beatsToEnd = (bytesToEnd >> shift).Resize(Shape.Unsigned(13));

        var maxCap = Const.Unsigned(MaxBurstLen, 13);
        var pageCapped = Value.Mux(beatsToEnd.Lt(maxCap), beatsToEnd, maxCap).Resize(Shape.Unsigned(13));

        int cmpW = Math.Max(13, CountWidth);
        var remExt = RemainingBeats.Resize(Shape.Unsigned(cmpW));
        var capExt = pageCapped.Resize(Shape.Unsigned(cmpW));
        var beats = Value.Mux(remExt.Lt(capExt), remExt, capExt).Resize(Shape.Unsigned(9));
        var clamped = Value.Mux(beats.Eq(0), Const.Unsigned(1, 9), beats);

        m.Comb.Drive(BurstBeats, clamped);
        m.Comb.Drive(AxLen, (clamped - Const.Unsigned(1, 9)).Resize(Shape.Unsigned(8)));
        return m;
    }
}

/// <summary>AXI4 full burst master port bundle signature (master perspective).</summary>
public static class Axi4MasterSignature
{
    public static Signature Create(int addrWidth = 32, int dataWidth = 32)
    {
        if (addrWidth is < 13 or > 64) throw new ArgumentOutOfRangeException(nameof(addrWidth));
        if (dataWidth is < 8 or > 64 || (dataWidth & (dataWidth - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "Data width must be a power of two in 8..64.");
        int strbWidth = dataWidth / 8;

        return new Signature([
            Signature.Out("awaddr", Shape.Unsigned(addrWidth)),
            Signature.Out("awlen", Shape.Unsigned(8)),
            Signature.Out("awsize", Shape.Unsigned(3)),
            Signature.Out("awburst", Shape.Unsigned(2)),
            Signature.Out("awvalid", Shape.Bit),
            Signature.In("awready", Shape.Bit),

            Signature.Out("wdata", Shape.Unsigned(dataWidth)),
            Signature.Out("wstrb", Shape.Unsigned(strbWidth)),
            Signature.Out("wlast", Shape.Bit),
            Signature.Out("wvalid", Shape.Bit),
            Signature.In("wready", Shape.Bit),

            Signature.In("bresp", Shape.Unsigned(2)),
            Signature.In("bvalid", Shape.Bit),
            Signature.Out("bready", Shape.Bit),

            Signature.Out("araddr", Shape.Unsigned(addrWidth)),
            Signature.Out("arlen", Shape.Unsigned(8)),
            Signature.Out("arsize", Shape.Unsigned(3)),
            Signature.Out("arburst", Shape.Unsigned(2)),
            Signature.Out("arvalid", Shape.Bit),
            Signature.In("arready", Shape.Bit),

            Signature.In("rdata", Shape.Unsigned(dataWidth)),
            Signature.In("rresp", Shape.Unsigned(2)),
            Signature.In("rlast", Shape.Bit),
            Signature.In("rvalid", Shape.Bit),
            Signature.Out("rready", Shape.Bit)
        ]);
    }
}

/// <summary>
/// Coalescing AXI4 burst master with sequential write-combining burst buffer,
/// read-miss burst prefetch buffer, write-to-read-buffer coherence snooping,
/// and 4 KiB page-boundary splitting (<c>DMA01</c>/<c>DMA02</c>).
/// </summary>
public sealed class Axi4BurstMaster : Component
{
    public int AddrWidth { get; }
    public int DataWidth { get; }
    public int MaxBurstLen { get; }
    public string DomainName { get; }

    public RtlSignal ReqValid => Port("req_valid");
    public RtlSignal ReqReady => Port("req_ready");
    public RtlSignal ReqWrite => Port("req_write");
    public RtlSignal ReqAddr => Port("req_addr");
    public RtlSignal ReqWData => Port("req_wdata");
    public RtlSignal ReqFlush => Port("req_flush");
    public RtlSignal RespValid => Port("resp_valid");
    public RtlSignal RespRData => Port("resp_rdata");
    public RtlSignal Busy => Port("busy");
    public InterfaceObject Axi => SubPort("axi");

    public Axi4BurstMaster(
        int addrWidth = 32,
        int dataWidth = 32,
        int maxBurstLen = 4,
        string domain = "sync",
        string? prefix = null)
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
            Signature.Out("axi", Axi4MasterSignature.Create(addrWidth, dataWidth))
        ]), prefix)
    {
        if (addrWidth is < 13 or > 64) throw new ArgumentOutOfRangeException(nameof(addrWidth));
        if (dataWidth is < 8 or > 64 || (dataWidth & (dataWidth - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataWidth));
        if (maxBurstLen is < 2 or > 16 || (maxBurstLen & (maxBurstLen - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(maxBurstLen), "MaxBurstLen must be a power of two in 2..16.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("Axi4BurstMaster requires a clocked domain.", nameof(domain));

        AddrWidth = addrWidth;
        DataWidth = dataWidth;
        MaxBurstLen = maxBurstLen;
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        int bytesPerBeat = DataWidth / 8;
        int sizeCode = BitOperations.Log2((uint)bytesPerBeat);
        int idxBits = BitOperations.Log2((uint)MaxBurstLen);
        int cntBits = idxBits + 1;
        var addrShape = Shape.Unsigned(AddrWidth);
        var dataShape = Shape.Unsigned(DataWidth);
        var cntShape = Shape.Unsigned(cntBits);
        var idxShape = Shape.Unsigned(idxBits);
        var allStrb = Const.Unsigned((BigInteger.One << (DataWidth / 8)) - 1, DataWidth / 8);

        // Write-combining buffer.
        var wBufData = Enumerable.Range(0, MaxBurstLen).Select(i => RtlSignal.Unsigned(DataWidth, $"wbuf_d{i}")).ToArray();
        var wBufBase = RtlSignal.Unsigned(AddrWidth, "wbuf_base");
        var wBufCount = RtlSignal.Unsigned(cntBits, "wbuf_count");
        var wBeatIdx = RtlSignal.Unsigned(idxBits, "w_beat_idx");

        // Read-prefetch buffer.
        var rBufData = Enumerable.Range(0, MaxBurstLen).Select(i => RtlSignal.Unsigned(DataWidth, $"rbuf_d{i}")).ToArray();
        var rBufValid = RtlSignal.Bit("rbuf_valid");
        var rBufBase = RtlSignal.Unsigned(AddrWidth, "rbuf_base");
        var rBufLen = RtlSignal.Unsigned(cntBits, "rbuf_len");
        var rBeatIdx = RtlSignal.Unsigned(idxBits, "r_beat_idx");
        var rTargetLen = RtlSignal.Unsigned(cntBits, "r_target_len");

        // Pending request latch (for non-coalescing write or read miss after write flush).
        var hasPending = RtlSignal.Bit("has_pending");
        var pendingWrite = RtlSignal.Bit("pending_write");
        var pendingAddr = RtlSignal.Unsigned(AddrWidth, "pending_addr");
        var pendingWData = RtlSignal.Unsigned(DataWidth, "pending_wdata");

        var respValidReg = RtlSignal.Bit("resp_valid_reg");
        var respDataReg = RtlSignal.Unsigned(DataWidth, "resp_data_reg");
        dom.Next(respValidReg, 0);
        m.Comb.Drive(RespValid, respValidReg);
        m.Comb.Drive(RespRData, respDataReg);

        // Next sequential byte address in write buffer and same-4KB-page check.
        var wBufBytes = (wBufCount.Resize(addrShape) << sizeCode).Resize(addrShape);
        var wBufNextAddr = (wBufBase + wBufBytes).Resize(addrShape);
        var sameWritePage = ReqAddr[12..AddrWidth].Eq(wBufBase[12..AddrWidth]);
        var canCoalesce = wBufCount.Eq(0) |
            (wBufCount.Lt(MaxBurstLen) & ReqAddr.Eq(wBufNextAddr) & sameWritePage);

        // Read buffer hit check for ReqAddr.
        var rBufEndAddr = (rBufBase + (rBufLen.Resize(addrShape) << sizeCode)).Resize(addrShape);
        var rBufHit = rBufValid & ReqAddr.Ge(rBufBase) & ReqAddr.Lt(rBufEndAddr);
        var rHitOffset = ((ReqAddr - rBufBase).AsUnsigned() >> sizeCode).Resize(idxShape);

        Value MuxArray(RtlSignal[] arr, Value index)
        {
            Value cur = arr[0];
            for (int i = 1; i < arr.Length; i++)
                cur = Value.Mux(index.Eq(i), arr[i], cur);
            return cur;
        }

        // Write-to-read-buffer coherence snooping helper.
        void SnoopWriteToReadBuf(Value targetAddr, Value writeVal)
        {
            var snoopHit = rBufValid & targetAddr.Ge(rBufBase) & targetAddr.Lt(rBufEndAddr);
            var snoopSlot = ((targetAddr - rBufBase).AsUnsigned() >> sizeCode).Resize(idxShape);
            m.If(snoopHit, () =>
            {
                for (int i = 0; i < MaxBurstLen; i++)
                    m.If(snoopSlot.Eq(i), () => dom.Next(rBufData[i], writeVal));
            });
        }

        // 4 KiB page burst limit for pendingAddr (used by AR_SEND).
        var arPageOffset = pendingAddr[0..12].Resize(Shape.Unsigned(13));
        var arBytesToEnd = (Const.Unsigned(4096, 13) - arPageOffset).Resize(Shape.Unsigned(13));
        var arBeatsToEnd = (arBytesToEnd >> sizeCode).Resize(Shape.Unsigned(13));
        var maxBurstConst13 = Const.Unsigned(MaxBurstLen, 13);
        var arBurstBeats = Value.Mux(arBeatsToEnd.Lt(maxBurstConst13), arBeatsToEnd, maxBurstConst13).Resize(cntShape);

        // Static AXI constant fields.
        m.Comb.Drive(Axi.Signal("awsize"), Const.Unsigned(sizeCode, 3));
        m.Comb.Drive(Axi.Signal("awburst"), Const.Unsigned(1, 2)); // INCR
        m.Comb.Drive(Axi.Signal("wstrb"), allStrb);
        m.Comb.Drive(Axi.Signal("arsize"), Const.Unsigned(sizeCode, 3));
        m.Comb.Drive(Axi.Signal("arburst"), Const.Unsigned(1, 2)); // INCR

        m.Fsm("axi_master", fsm =>
        {
            fsm.State("IDLE", () =>
            {
                m.Comb.Drive(ReqReady, ~ReqFlush);
                m.Comb.Drive(Busy, ~wBufCount.Eq(0));

                m.If(ReqFlush & ~wBufCount.Eq(0), () =>
                {
                    dom.Next(hasPending, 0);
                    fsm.Next = "AW_SEND";
                }).Elif(ReqValid & ~ReqFlush, () =>
                {
                    m.If(ReqWrite, () =>
                    {
                        SnoopWriteToReadBuf(ReqAddr, ReqWData);
                        m.If(canCoalesce, () =>
                        {
                            m.If(wBufCount.Eq(0), () => dom.Next(wBufBase, ReqAddr));
                            for (int i = 0; i < MaxBurstLen; i++)
                                m.If(wBufCount.Eq(i), () => dom.Next(wBufData[i], ReqWData));
                            dom.Next(wBufCount, (wBufCount + 1).Resize(cntShape));
                            // Auto-flush as soon as the burst buffer fills to MaxBurstLen.
                            m.If(wBufCount.Eq(MaxBurstLen - 1), () =>
                            {
                                dom.Next(hasPending, 0);
                                fsm.Next = "AW_SEND";
                            });
                        }).Else(() =>
                        {
                            dom.Next(hasPending, 1);
                            dom.Next(pendingWrite, 1);
                            dom.Next(pendingAddr, ReqAddr);
                            dom.Next(pendingWData, ReqWData);
                            fsm.Next = "AW_SEND";
                        });
                    }).Else(() =>
                    {
                        m.If(rBufHit, () =>
                        {
                            dom.Next(respValidReg, 1);
                            dom.Next(respDataReg, MuxArray(rBufData, rHitOffset));
                        }).Else(() =>
                        {
                            dom.Next(hasPending, 1);
                            dom.Next(pendingWrite, 0);
                            dom.Next(pendingAddr, ReqAddr);
                            m.If(~wBufCount.Eq(0), () =>
                            {
                                fsm.Next = "AW_SEND";
                            }).Else(() =>
                            {
                                fsm.Next = "AR_SEND";
                            });
                        });
                    });
                });
            });

            fsm.State("AW_SEND", () =>
            {
                m.Comb.Drive(ReqReady, 0);
                m.Comb.Drive(Busy, 1);
                m.Comb.Drive(Axi.Signal("awvalid"), 1);
                m.Comb.Drive(Axi.Signal("awaddr"), wBufBase);
                m.Comb.Drive(Axi.Signal("awlen"), (wBufCount - 1).Resize(Shape.Unsigned(8)));
                m.If(Axi.Signal("awready"), () =>
                {
                    dom.Next(wBeatIdx, 0);
                    fsm.Next = "W_SEND";
                });
            });

            fsm.State("W_SEND", () =>
            {
                m.Comb.Drive(ReqReady, 0);
                m.Comb.Drive(Busy, 1);
                var isLast = wBeatIdx.Eq((wBufCount - 1).Resize(idxShape));
                m.Comb.Drive(Axi.Signal("wvalid"), 1);
                m.Comb.Drive(Axi.Signal("wdata"), MuxArray(wBufData, wBeatIdx));
                m.Comb.Drive(Axi.Signal("wlast"), isLast);
                m.If(Axi.Signal("wready"), () =>
                {
                    m.If(isLast, () =>
                    {
                        fsm.Next = "B_WAIT";
                    }).Else(() =>
                    {
                        dom.Next(wBeatIdx, (wBeatIdx + 1).Resize(idxShape));
                    });
                });
            });

            fsm.State("B_WAIT", () =>
            {
                m.Comb.Drive(ReqReady, 0);
                m.Comb.Drive(Busy, 1);
                m.Comb.Drive(Axi.Signal("bready"), 1);
                m.If(Axi.Signal("bvalid"), () =>
                {
                    dom.Next(wBufCount, 0);
                    m.If(hasPending, () =>
                    {
                        m.If(pendingWrite, () =>
                        {
                            dom.Next(wBufBase, pendingAddr);
                            dom.Next(wBufData[0], pendingWData);
                            dom.Next(wBufCount, 1);
                            SnoopWriteToReadBuf(pendingAddr, pendingWData);
                            dom.Next(hasPending, 0);
                            fsm.Next = "IDLE";
                        }).Else(() =>
                        {
                            fsm.Next = "AR_SEND";
                        });
                    }).Else(() =>
                    {
                        fsm.Next = "IDLE";
                    });
                });
            });

            fsm.State("AR_SEND", () =>
            {
                m.Comb.Drive(ReqReady, 0);
                m.Comb.Drive(Busy, 1);
                m.Comb.Drive(Axi.Signal("arvalid"), 1);
                m.Comb.Drive(Axi.Signal("araddr"), pendingAddr);
                m.Comb.Drive(Axi.Signal("arlen"), (arBurstBeats - 1).Resize(Shape.Unsigned(8)));
                m.If(Axi.Signal("arready"), () =>
                {
                    dom.Next(rBeatIdx, 0);
                    dom.Next(rTargetLen, arBurstBeats);
                    dom.Next(rBufValid, 0);
                    dom.Next(rBufBase, pendingAddr);
                    fsm.Next = "R_RECV";
                });
            });

            fsm.State("R_RECV", () =>
            {
                m.Comb.Drive(ReqReady, 0);
                m.Comb.Drive(Busy, 1);
                m.Comb.Drive(Axi.Signal("rready"), 1);
                m.If(Axi.Signal("rvalid"), () =>
                {
                    var rdata = Axi.Signal("rdata");
                    for (int i = 0; i < MaxBurstLen; i++)
                        m.If(rBeatIdx.Eq(i), () => dom.Next(rBufData[i], rdata));
                    m.If(rBeatIdx.Eq(0), () => dom.Next(respDataReg, rdata));

                    var isLastBeat = Axi.Signal("rlast") | rBeatIdx.Eq((rTargetLen - 1).Resize(idxShape));
                    m.If(isLastBeat, () =>
                    {
                        dom.Next(rBufLen, (rBeatIdx.Resize(cntShape) + 1).Resize(cntShape));
                        dom.Next(rBufValid, 1);
                        dom.Next(respValidReg, 1);
                        dom.Next(hasPending, 0);
                        fsm.Next = "IDLE";
                    }).Else(() =>
                    {
                        dom.Next(rBeatIdx, (rBeatIdx + 1).Resize(idxShape));
                    });
                });
            });
        });

        return m;
    }
}

/// <summary>
/// Multi-beat AXI4 <c>INCR</c> slave RAM with independent read/write burst FSMs
/// and configurable backpressure inputs for verification of <see cref="Axi4BurstMaster"/>.
/// </summary>
public sealed class Axi4SlaveMemory : Component
{
    public int AddrWidth { get; }
    public int DataWidth { get; }
    public int WordDepth { get; }
    public string DomainName { get; }

    public InterfaceObject Axi => SubPort("axi");
    public RtlSignal StallAw => Port("stall_aw");
    public RtlSignal StallW => Port("stall_w");
    public RtlSignal StallAr => Port("stall_ar");

    public Axi4SlaveMemory(
        int wordDepth = 2048,
        int addrWidth = 32,
        int dataWidth = 32,
        string domain = "sync",
        string? prefix = null)
        : base(new Signature([
            Signature.In("axi", Axi4MasterSignature.Create(addrWidth, dataWidth)),
            Signature.In("stall_aw", Shape.Bit),
            Signature.In("stall_w", Shape.Bit),
            Signature.In("stall_ar", Shape.Bit)
        ]), prefix)
    {
        if (wordDepth is < 4 or > 65536 || (wordDepth & (wordDepth - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(wordDepth), "WordDepth must be a power of two in 4..65536.");
        if (addrWidth is < 13 or > 64) throw new ArgumentOutOfRangeException(nameof(addrWidth));
        if (dataWidth is < 8 or > 64 || (dataWidth & (dataWidth - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(dataWidth));
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("Axi4SlaveMemory requires a clocked domain.", nameof(domain));

        WordDepth = wordDepth;
        AddrWidth = addrWidth;
        DataWidth = dataWidth;
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        int wordAddrBits = BitOperations.Log2((uint)WordDepth);
        int byteShift = BitOperations.Log2((uint)(DataWidth / 8));

        var mem = new RtlMemory(Shape.Unsigned(DataWidth), WordDepth, "axi_mem");
        var wp = mem.AddWritePort(DomainName);
        var rp = mem.AddReadPort("comb");
        m.AddMemory(mem);

        var wCurWord = RtlSignal.Unsigned(wordAddrBits, "w_cur_word");
        var wBeatsLeft = RtlSignal.Unsigned(8, "w_beats_left");

        var rCurWord = RtlSignal.Unsigned(wordAddrBits, "r_cur_word");
        var rBeatsLeft = RtlSignal.Unsigned(8, "r_beats_left");

        m.Comb.Drive(Axi.Signal("bresp"), Const.Unsigned(0, 2)); // OKAY
        m.Comb.Drive(Axi.Signal("rresp"), Const.Unsigned(0, 2)); // OKAY
        m.Comb.Drive(rp.Addr, rCurWord);
        m.Comb.Drive(Axi.Signal("rdata"), rp.Data);

        m.Fsm("axi_slave_w", fsm =>
        {
            fsm.State("W_IDLE", () =>
            {
                m.Comb.Drive(Axi.Signal("awready"), ~StallAw);
                m.If(Axi.Signal("awvalid") & ~StallAw, () =>
                {
                    dom.Next(wCurWord, (Axi.Signal("awaddr") >> byteShift).Resize(Shape.Unsigned(wordAddrBits)));
                    dom.Next(wBeatsLeft, Axi.Signal("awlen"));
                    fsm.Next = "W_DATA";
                });
            });

            fsm.State("W_DATA", () =>
            {
                var ready = ~StallW;
                m.Comb.Drive(Axi.Signal("wready"), ready);
                var beatFire = Axi.Signal("wvalid") & ready;
                m.Comb.Drive(wp.Addr, wCurWord);
                m.Comb.Drive(wp.Data, Axi.Signal("wdata"));
                m.Comb.Drive(wp.En, beatFire);

                m.If(beatFire, () =>
                {
                    m.If(Axi.Signal("wlast") | wBeatsLeft.Eq(0), () =>
                    {
                        fsm.Next = "B_RESP";
                    }).Else(() =>
                    {
                        dom.Next(wCurWord, (wCurWord + 1).Resize(Shape.Unsigned(wordAddrBits)));
                        dom.Next(wBeatsLeft, (wBeatsLeft - 1).Resize(Shape.Unsigned(8)));
                    });
                });
            });

            fsm.State("B_RESP", () =>
            {
                m.Comb.Drive(Axi.Signal("bvalid"), 1);
                m.If(Axi.Signal("bready"), () => fsm.Next = "W_IDLE");
            });
        });

        m.Fsm("axi_slave_r", fsm =>
        {
            fsm.State("R_IDLE", () =>
            {
                m.Comb.Drive(Axi.Signal("arready"), ~StallAr);
                m.If(Axi.Signal("arvalid") & ~StallAr, () =>
                {
                    dom.Next(rCurWord, (Axi.Signal("araddr") >> byteShift).Resize(Shape.Unsigned(wordAddrBits)));
                    dom.Next(rBeatsLeft, Axi.Signal("arlen"));
                    fsm.Next = "R_DATA";
                });
            });

            fsm.State("R_DATA", () =>
            {
                var isLast = rBeatsLeft.Eq(0);
                m.Comb.Drive(Axi.Signal("rvalid"), 1);
                m.Comb.Drive(Axi.Signal("rlast"), isLast);
                m.If(Axi.Signal("rready"), () =>
                {
                    m.If(isLast, () =>
                    {
                        fsm.Next = "R_IDLE";
                    }).Else(() =>
                    {
                        dom.Next(rCurWord, (rCurWord + 1).Resize(Shape.Unsigned(wordAddrBits)));
                        dom.Next(rBeatsLeft, (rBeatsLeft - 1).Resize(Shape.Unsigned(8)));
                    });
                });
            });
        });

        return m;
    }
}
