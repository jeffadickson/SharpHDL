namespace SharpHDL.Core.Rtl;

/// <summary>
/// Ready/valid stream signature factory modeled after Amaranth's <c>lib.stream.Signature</c>.
/// Producer direction: <c>payload</c> (Out), <c>valid</c> (Out), <c>ready</c> (In).
/// Use <see cref="Signature.In(string, Signature)"/> or <see cref="Signature.Flip"/> for consumers.
/// </summary>
public static class StreamSignature
{
    public static Signature Of(Shape payloadShape) => new([
        Signature.Out("payload", payloadShape),
        Signature.Out("valid", Shape.Bit),
        Signature.In("ready", Shape.Bit)
    ]);

    public static Signature Unsigned(int width) => Of(Shape.Unsigned(width));
    public static Signature SignedOf(int width) => Of(Shape.SignedOf(width));
}

/// <summary>
/// Full-throughput (II=1) elastic skid buffer that registers both forward (<c>payload</c>/<c>valid</c>)
/// and backward (<c>ready</c>) paths, breaking combinational timing chains across pipeline stages.
/// </summary>
public sealed class StreamSkidBuffer : Component
{
    public Shape PayloadShape { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");

    public StreamSkidBuffer(Shape payloadShape, string domain = "sync", string? prefix = null)
        : base(new Signature([
            Signature.In("in", StreamSignature.Of(payloadShape)),
            Signature.Out("out", StreamSignature.Of(payloadShape))
        ]), prefix)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("StreamSkidBuffer requires a clocked domain.", nameof(domain));
        PayloadShape = payloadShape;
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var mainValid = RtlSignal.Bit("main_valid");
        var mainData = new RtlSignal(PayloadShape, "main_data");
        var skidValid = RtlSignal.Bit("skid_valid");
        var skidData = new RtlSignal(PayloadShape, "skid_data");

        var inValid = Input.Signal("valid");
        var inPayload = Input.Signal("payload");
        var inReady = Input.Signal("ready");
        var outValid = Output.Signal("valid");
        var outPayload = Output.Signal("payload");
        var outReady = Output.Signal("ready");

        // Registered ready: high whenever the skid slot is empty.
        m.Comb.Drive(inReady, ~skidValid);
        m.Comb.Drive(outValid, mainValid);
        m.Comb.Drive(outPayload, mainData);

        var acceptIn = inValid & inReady;
        var retireOut = mainValid & outReady;

        m.If(skidValid, () =>
        {
            // Skid slot holds the next beat; advance it into main when downstream accepts.
            m.If(outReady, () =>
            {
                dom.Next(mainData, skidData);
                dom.Next(mainValid, 1);
                dom.Next(skidValid, 0);
            });
        }).Else(() =>
        {
            // Skid slot is empty: accept directly into main if main is empty or draining,
            // otherwise spill incoming beat into the skid slot while main stalls.
            m.If(acceptIn, () =>
            {
                m.If(~mainValid | outReady, () =>
                {
                    dom.Next(mainData, inPayload);
                    dom.Next(mainValid, 1);
                }).Else(() =>
                {
                    dom.Next(skidData, inPayload);
                    dom.Next(skidValid, 1);
                });
            }).Elif(retireOut, () =>
            {
                dom.Next(mainValid, 0);
            });
        });

        return m;
    }
}

/// <summary>
/// Wraps <see cref="SyncFifo"/> with Amaranth-style <see cref="StreamSignature"/> <c>in</c>/<c>out</c> ports
/// for direct composition via <see cref="Wiring.Connect"/>.
/// </summary>
public sealed class StreamSyncFifo : Component
{
    public int DataWidth { get; }
    public int Depth { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");
    public RtlSignal Level => Port("level");

    public StreamSyncFifo(int width, int depth, string domain = "sync", string? prefix = null)
        : base(new Signature([
            Signature.In("in", StreamSignature.Unsigned(width)),
            Signature.Out("out", StreamSignature.Unsigned(width)),
            Signature.Out("level", Shape.Range(depth + 1))
        ]), prefix)
    {
        DataWidth = width;
        Depth = depth;
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var fifo = new SyncFifo(DataWidth, Depth, DomainName, "core");
        m.Submodules["fifo"] = fifo;

        m.Comb.Drive(fifo.WData, Input.Signal("payload"));
        m.Comb.Drive(fifo.WEn, Input.Signal("valid"));
        m.Comb.Drive(Input.Signal("ready"), fifo.WRdy);

        m.Comb.Drive(Output.Signal("payload"), fifo.RData);
        m.Comb.Drive(Output.Signal("valid"), fifo.RRdy);
        m.Comb.Drive(fifo.REn, Output.Signal("ready"));
        m.Comb.Drive(Level, fifo.Level);
        return m;
    }
}

/// <summary>
/// Wraps <see cref="AsyncFifo"/> (optionally with Dafny-verified <see cref="AsyncFifoEquations"/>)
/// with Amaranth-style <see cref="StreamSignature"/> <c>in</c>/<c>out</c> ports across two clock domains.
/// </summary>
public sealed class StreamAsyncFifo : Component
{
    public int DataWidth { get; }
    public int Depth { get; }
    public string WriteDomain { get; }
    public string ReadDomain { get; }
    public int SyncStages { get; }
    public AsyncFifoEquations? Equations { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");

    public StreamAsyncFifo(
        int width,
        int depth,
        string wDomain = "write",
        string rDomain = "read",
        int syncStages = 2,
        AsyncFifoEquations? equations = null,
        string? prefix = null)
        : base(new Signature([
            Signature.In("in", StreamSignature.Unsigned(width)),
            Signature.Out("out", StreamSignature.Unsigned(width))
        ]), prefix)
    {
        DataWidth = width;
        Depth = depth;
        WriteDomain = wDomain;
        ReadDomain = rDomain;
        SyncStages = syncStages;
        Equations = equations;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var fifo = new AsyncFifo(DataWidth, Depth, WriteDomain, ReadDomain, SyncStages, Equations, "core");
        m.Submodules["fifo"] = fifo;

        m.Comb.Drive(fifo.WData, Input.Signal("payload"));
        m.Comb.Drive(fifo.WEn, Input.Signal("valid"));
        m.Comb.Drive(Input.Signal("ready"), fifo.WRdy);

        m.Comb.Drive(Output.Signal("payload"), fifo.RData);
        m.Comb.Drive(Output.Signal("valid"), fifo.RRdy);
        m.Comb.Drive(fifo.REn, Output.Signal("ready"));
        return m;
    }
}
