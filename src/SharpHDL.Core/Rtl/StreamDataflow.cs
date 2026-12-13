using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// 1-to-N round-robin ready/valid stream splitter (<c>hls::split::round_robin</c>).
/// Routes successive accepted tokens to <c>out_0 .. out_{N-1}</c> while preserving
/// exact backpressure and lossless token conservation (proven in <c>tests/dafny/StreamDataflow.dfy</c>).
/// </summary>
public sealed class StreamSplit : Component
{
    public Shape PayloadShape { get; }
    public int OutputCount { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output(int index) => SubPort($"out_{index}");
    public RtlSignal Lane => Port("lane");

    public StreamSplit(
        Shape payloadShape,
        int outputCount,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(payloadShape, outputCount), prefix)
    {
        if (outputCount is < 2 or > 16)
            throw new ArgumentOutOfRangeException(nameof(outputCount), "OutputCount must be in 2..16.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("StreamSplit requires a clocked domain.", nameof(domain));

        PayloadShape = payloadShape;
        OutputCount = outputCount;
        DomainName = domain;
    }

    private static Signature BuildSignature(Shape payloadShape, int outputCount)
    {
        var members = new List<SignatureMember>
        {
            Signature.In("in", StreamSignature.Of(payloadShape)),
            Signature.Out("lane", Shape.Range(outputCount))
        };
        for (int i = 0; i < outputCount; i++)
            members.Add(Signature.Out($"out_{i}", StreamSignature.Of(payloadShape)));
        return new Signature(members);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);
        int ptrW = Shape.Range(OutputCount).Width;
        var ptr = RtlSignal.Unsigned(ptrW, "split_ptr");

        var inValid = Input.Signal("valid");
        var inPayload = Input.Signal("payload");
        var inReady = Input.Signal("ready");

        Value activeReady = Const.Bit(false);
        for (int i = 0; i < OutputCount; i++)
        {
            var isLane = ptr.Eq(i);
            var outPort = Output(i);
            m.Comb.Drive(outPort.Signal("payload"), inPayload);
            m.Comb.Drive(outPort.Signal("valid"), isLane & inValid);
            activeReady = Value.Mux(isLane, outPort.Signal("ready"), activeReady);
        }

        m.Comb.Drive(inReady, activeReady);
        m.Comb.Drive(Lane, ptr);

        var nextPtr = Value.Mux(
            ptr.Eq(OutputCount - 1),
            Const.Unsigned(0, ptrW),
            (ptr + 1).Resize(Shape.Unsigned(ptrW)));
        m.If(inValid & activeReady, () => dom.Next(ptr, nextPtr));

        return m;
    }
}

/// <summary>
/// N-to-1 round-robin ready/valid stream merger (<c>hls::merge::round_robin</c>).
/// Supports strict round-robin turn-taking (<c>strictRoundRobin: true</c>) or work-conserving
/// round-robin arbitration (<c>strictRoundRobin: false</c>), preserving lossless conservation.
/// </summary>
public sealed class StreamMerge : Component
{
    public Shape PayloadShape { get; }
    public int InputCount { get; }
    public bool StrictRoundRobin { get; }
    public string DomainName { get; }

    public InterfaceObject Input(int index) => SubPort($"in_{index}");
    public InterfaceObject Output => SubPort("out");
    public RtlSignal Lane => Port("lane");

    public StreamMerge(
        Shape payloadShape,
        int inputCount,
        bool strictRoundRobin = true,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(payloadShape, inputCount), prefix)
    {
        if (inputCount is < 2 or > 16)
            throw new ArgumentOutOfRangeException(nameof(inputCount), "InputCount must be in 2..16.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("StreamMerge requires a clocked domain.", nameof(domain));

        PayloadShape = payloadShape;
        InputCount = inputCount;
        StrictRoundRobin = strictRoundRobin;
        DomainName = domain;
    }

    private static Signature BuildSignature(Shape payloadShape, int inputCount)
    {
        var members = new List<SignatureMember>
        {
            Signature.Out("out", StreamSignature.Of(payloadShape)),
            Signature.Out("lane", Shape.Range(inputCount))
        };
        for (int i = 0; i < inputCount; i++)
            members.Add(Signature.In($"in_{i}", StreamSignature.Of(payloadShape)));
        return new Signature(members);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);
        int ptrW = Shape.Range(InputCount).Width;
        var ptr = RtlSignal.Unsigned(ptrW, "merge_ptr");

        var outValid = Output.Signal("valid");
        var outPayload = Output.Signal("payload");
        var outReady = Output.Signal("ready");

        Value selectedLane;
        Value selectedValid;
        Value selectedPayload;

        if (StrictRoundRobin)
        {
            selectedLane = ptr;
            selectedValid = Const.Bit(false);
            selectedPayload = Const.Of(0, PayloadShape);
            for (int i = 0; i < InputCount; i++)
            {
                var isLane = ptr.Eq(i);
                selectedValid = Value.Mux(isLane, Input(i).Signal("valid"), selectedValid);
                selectedPayload = Value.Mux(isLane, Input(i).Signal("payload"), selectedPayload);
            }
        }
        else
        {
            selectedLane = Const.Unsigned(0, ptrW);
            selectedValid = Const.Bit(false);
            selectedPayload = Const.Of(0, PayloadShape);

            for (int p = 0; p < InputCount; p++)
            {
                Value laneForP = Const.Unsigned(0, ptrW);
                Value validForP = Const.Bit(false);
                Value payloadForP = Const.Of(0, PayloadShape);

                for (int offset = InputCount - 1; offset >= 0; offset--)
                {
                    int cand = (p + offset) % InputCount;
                    var v = Input(cand).Signal("valid");
                    laneForP = Value.Mux(v, Const.Unsigned(cand, ptrW), laneForP);
                    validForP = Value.Mux(v, Const.Bit(true), validForP);
                    payloadForP = Value.Mux(v, Input(cand).Signal("payload"), payloadForP);
                }

                var isP = ptr.Eq(p);
                selectedLane = Value.Mux(isP, laneForP, selectedLane);
                selectedValid = Value.Mux(isP, validForP, selectedValid);
                selectedPayload = Value.Mux(isP, payloadForP, selectedPayload);
            }
        }

        m.Comb.Drive(outValid, selectedValid);
        m.Comb.Drive(outPayload, selectedPayload);
        m.Comb.Drive(Lane, selectedLane);

        for (int i = 0; i < InputCount; i++)
        {
            var laneMatch = StrictRoundRobin
                ? ptr.Eq(i)
                : Value.Mux(selectedValid, selectedLane.Eq(i), ptr.Eq(i));
            m.Comb.Drive(Input(i).Signal("ready"), outReady & laneMatch);
        }

        var nextPtr = Value.Mux(
            selectedLane.Eq(InputCount - 1),
            Const.Unsigned(0, ptrW),
            (selectedLane + 1).Resize(Shape.Unsigned(ptrW)));
        m.If(selectedValid & outReady, () => dom.Next(ptr, nextPtr));

        return m;
    }
}

/// <summary>
/// Double-buffered ping-pong block channel (<c>hls::stream_of_blocks</c>).
/// Producer fills one physical bank and commits via <c>wr_commit</c> while consumer simultaneously
/// drains the other committed bank and frees it via <c>rd_release</c>, enforcing strict mutual exclusion.
/// </summary>
public sealed class StreamOfBlocks : Component
{
    public Shape ElementShape { get; }
    public int BlockDepth { get; }
    public string DomainName { get; }

    public RtlSignal WrAcquireReady => Port("wr_acquire_ready");
    public RtlSignal WrAddr => Port("wr_addr");
    public RtlSignal WrData => Port("wr_data");
    public RtlSignal WrEn => Port("wr_en");
    public RtlSignal WrCommit => Port("wr_commit");

    public RtlSignal RdAvailable => Port("rd_available");
    public RtlSignal RdAddr => Port("rd_addr");
    public RtlSignal RdData => Port("rd_data");
    public RtlSignal RdRelease => Port("rd_release");

    public RtlSignal WrBank => Port("wr_bank");
    public RtlSignal RdBank => Port("rd_bank");
    public RtlSignal FullCount => Port("full_count");

    public StreamOfBlocks(
        Shape elementShape,
        int blockDepth,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(elementShape, blockDepth), prefix)
    {
        if (blockDepth is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(blockDepth), "BlockDepth must be in 1..65536.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("StreamOfBlocks requires a clocked domain.", nameof(domain));

        ElementShape = elementShape;
        BlockDepth = blockDepth;
        DomainName = domain;
    }

    private static Signature BuildSignature(Shape elementShape, int blockDepth)
    {
        int addrW = blockDepth <= 1 ? 1 : (int)((BigInteger)(blockDepth - 1)).GetBitLength();
        return new Signature([
            Signature.Out("wr_acquire_ready", Shape.Bit),
            Signature.In("wr_addr", Shape.Unsigned(addrW)),
            Signature.In("wr_data", elementShape),
            Signature.In("wr_en", Shape.Bit),
            Signature.In("wr_commit", Shape.Bit),

            Signature.Out("rd_available", Shape.Bit),
            Signature.In("rd_addr", Shape.Unsigned(addrW)),
            Signature.Out("rd_data", elementShape),
            Signature.In("rd_release", Shape.Bit),

            Signature.Out("wr_bank", Shape.Bit),
            Signature.Out("rd_bank", Shape.Bit),
            Signature.Out("full_count", Shape.Unsigned(2))
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var bank0 = new RtlMemory(ElementShape, BlockDepth, "blk_bank0");
        var w0 = bank0.AddWritePort(DomainName);
        var r0 = bank0.AddReadPort("comb");
        m.AddMemory(bank0);

        var bank1 = new RtlMemory(ElementShape, BlockDepth, "blk_bank1");
        var w1 = bank1.AddWritePort(DomainName);
        var r1 = bank1.AddReadPort("comb");
        m.AddMemory(bank1);

        var wrBank = RtlSignal.Bit("wr_bank_reg");
        var rdBank = RtlSignal.Bit("rd_bank_reg");
        var b0Full = RtlSignal.Bit("bank0_full");
        var b1Full = RtlSignal.Bit("bank1_full");

        var wrReady = ~Value.Mux(wrBank, b1Full, b0Full);
        var rdAvail = Value.Mux(rdBank, b1Full, b0Full);

        m.Comb.Drive(WrAcquireReady, wrReady);
        m.Comb.Drive(RdAvailable, rdAvail);
        m.Comb.Drive(WrBank, wrBank);
        m.Comb.Drive(RdBank, rdBank);
        m.Comb.Drive(FullCount, (b0Full.Resize(Shape.Unsigned(2)) + b1Full.Resize(Shape.Unsigned(2))).Resize(Shape.Unsigned(2)));

        m.Comb.Drive(w0.Addr, WrAddr);
        m.Comb.Drive(w0.Data, WrData);
        m.Comb.Drive(w0.En, WrEn & wrReady & ~wrBank);

        m.Comb.Drive(w1.Addr, WrAddr);
        m.Comb.Drive(w1.Data, WrData);
        m.Comb.Drive(w1.En, WrEn & wrReady & wrBank);

        m.Comb.Drive(r0.Addr, RdAddr);
        m.Comb.Drive(r1.Addr, RdAddr);
        m.Comb.Drive(RdData, Value.Mux(rdBank, r1.Data, r0.Data));

        var doCommit = WrCommit & wrReady;
        var doRelease = RdRelease & rdAvail;

        m.If(doCommit & ~wrBank, () => dom.Next(b0Full, 1))
         .Elif(doRelease & ~rdBank, () => dom.Next(b0Full, 0));

        m.If(doCommit & wrBank, () => dom.Next(b1Full, 1))
         .Elif(doRelease & rdBank, () => dom.Next(b1Full, 0));

        m.If(doCommit, () => dom.Next(wrBank, ~wrBank));
        m.If(doRelease, () => dom.Next(rdBank, ~rdBank));

        // Mutual exclusion invariant: active write and read banks never collide.
        m.Comb.Assert(~(doCommit & doRelease & wrBank.Eq(rdBank)), "ping-pong mutual exclusion");

        return m;
    }
}
