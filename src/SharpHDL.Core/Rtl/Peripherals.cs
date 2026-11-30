using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// 16x-oversampled 8N1 UART receiver with start-bit edge detection, mid-bit sampling,
/// stop-bit framing check, and deadlock-free FSM.
/// Pair with <see cref="UartTx"/> or cross clock domains via <see cref="AsyncFifo"/>.
/// </summary>
public sealed class UartRx : Component
{
    public int DefaultBaudDivisor { get; }
    public string DomainName { get; }

    public RtlSignal RxPin => Port("rx_pin");
    public RtlSignal BaudDiv => Port("baud_div");
    public RtlSignal Data => Port("rx_data");
    public RtlSignal Valid => Port("rx_valid");
    public RtlSignal FramingError => Port("framing_error");

    public UartRx(int defaultBaudDivisor = 234, string domain = "sync", string? prefix = null)
        : base(BuildSignature(defaultBaudDivisor), prefix)
    {
        if (defaultBaudDivisor < 4)
            throw new ArgumentOutOfRangeException(nameof(defaultBaudDivisor), "UartRx requires baud divisor >= 4.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("UartRx requires a clocked domain.", nameof(domain));
        DefaultBaudDivisor = defaultBaudDivisor;
        DomainName = domain;
    }

    private static Signature BuildSignature(int defaultDiv) => new([
        Signature.In("rx_pin", Shape.Bit, init: 1),
        Signature.In("baud_div", Shape.Unsigned(16), init: defaultDiv),
        Signature.Out("rx_data", Shape.Unsigned(8)),
        Signature.Out("rx_valid", Shape.Bit),
        Signature.Out("framing_error", Shape.Bit)
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        // 2-stage synchronizer on external asynchronous RX pin (initialized high = idle).
        var rxSync0 = RtlSignal.Bit("rx_sync0", init: true);
        var rxSync1 = RtlSignal.Bit("rx_sync1", init: true);
        dom.Next(rxSync0, RxPin);
        dom.Next(rxSync1, rxSync0);

        var shift = RtlSignal.Unsigned(8, "rx_shift");
        var bitIdx = RtlSignal.Unsigned(3, "rx_bit_idx");
        var cnt = RtlSignal.Unsigned(16, "rx_cnt");
        var dataReg = RtlSignal.Unsigned(8, "rx_data_reg");
        var validPulse = RtlSignal.Bit("rx_valid_reg");
        var errPulse = RtlSignal.Bit("rx_err_reg");

        // Clamp baud divisor >= 4; half-bit sample occurs at (div >> 1) - 1, full-bit at div - 1.
        var clampedDiv = Value.Mux(BaudDiv.Ge(4), BaudDiv, new Const(4, Shape.Unsigned(16)));
        var halfLimit = ((clampedDiv >> 1) - 1).Resize(Shape.Unsigned(16));
        var fullLimit = (clampedDiv - 1).Resize(Shape.Unsigned(16));

        m.Comb.Drive(Data, dataReg);
        m.Comb.Drive(Valid, validPulse);
        m.Comb.Drive(FramingError, errPulse);

        // Default single-cycle pulses low.
        dom.Next(validPulse, 0);
        dom.Next(errPulse, 0);

        m.Fsm("uart_rx", fsm =>
        {
            fsm.State("IDLE", () =>
            {
                dom.Next(cnt, 0);
                m.If(~rxSync1, () =>
                {
                    dom.Next(cnt, 0);
                    fsm.Next = "START";
                });
            });

            fsm.State("START", () =>
            {
                m.If(cnt.Ge(halfLimit), () =>
                {
                    dom.Next(cnt, 0);
                    // Confirm start bit is still low at mid-bit; otherwise reject glitch.
                    m.If(~rxSync1, () =>
                    {
                        dom.Next(bitIdx, 0);
                        fsm.Next = "DATA";
                    }).Else(() =>
                    {
                        fsm.Next = "IDLE";
                    });
                }).Else(() =>
                {
                    dom.Next(cnt, cnt + 1);
                });
            });

            fsm.State("DATA", () =>
            {
                m.If(cnt.Ge(fullLimit), () =>
                {
                    dom.Next(cnt, 0);
                    // Shift in LSB-first: new bit enters MSB while prior bits shift right.
                    var nextShift = Value.Cat(shift[1..8], rxSync1);
                    dom.Next(shift, nextShift);
                    m.If(bitIdx.Eq(7), () =>
                    {
                        dom.Next(dataReg, nextShift);
                        fsm.Next = "STOP";
                    }).Else(() =>
                    {
                        dom.Next(bitIdx, bitIdx + 1);
                    });
                }).Else(() =>
                {
                    dom.Next(cnt, cnt + 1);
                });
            });

            fsm.State("STOP", () =>
            {
                m.If(cnt.Ge(fullLimit), () =>
                {
                    dom.Next(cnt, 0);
                    m.If(rxSync1, () => dom.Next(validPulse, 1))
                     .Else(() => dom.Next(errPulse, 1));
                    fsm.Next = "IDLE";
                }).Else(() =>
                {
                    dom.Next(cnt, cnt + 1);
                });
            });
        }, DomainName);

        // Built-in formal invariant: valid and framing_error are mutually exclusive.
        m.Comb.Assert((Valid & FramingError).Eq(0), "uart rx valid and framing error mutually exclusive");
        return m;
    }
}

/// <summary>
/// Synthesizable SPI Mode-0 (CPOL=0, CPHA=0) 8-bit full-duplex master for Tang 20K onboard SD card / SPI flash.
/// </summary>
public sealed class SpiMaster : Component
{
    public int ClockDivider { get; }
    public string DomainName { get; }

    public RtlSignal TxData => Port("tx_data");
    public RtlSignal Start => Port("start");
    public RtlSignal Busy => Port("busy");
    public RtlSignal Done => Port("done");
    public RtlSignal RxData => Port("rx_data");
    public RtlSignal Sclk => Port("sclk");
    public RtlSignal Mosi => Port("mosi");
    public RtlSignal Miso => Port("miso");
    public RtlSignal CsN => Port("cs_n");

    public SpiMaster(int clockDivider = 4, string domain = "sync", string? prefix = null)
        : base(BuildSignature(), prefix)
    {
        if (clockDivider < 1)
            throw new ArgumentOutOfRangeException(nameof(clockDivider));
        ClockDivider = clockDivider;
        DomainName = domain;
    }

    private static Signature BuildSignature() => new([
        Signature.In("tx_data", Shape.Unsigned(8)),
        Signature.In("start", Shape.Bit),
        Signature.Out("busy", Shape.Bit),
        Signature.Out("done", Shape.Bit),
        Signature.Out("rx_data", Shape.Unsigned(8)),
        Signature.Out("sclk", Shape.Bit),
        Signature.Out("mosi", Shape.Bit),
        Signature.In("miso", Shape.Bit),
        Signature.Out("cs_n", Shape.Bit, init: 1)
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var txShift = RtlSignal.Unsigned(8, "spi_tx_shift");
        var rxShift = RtlSignal.Unsigned(8, "spi_rx_shift");
        var bitCnt = RtlSignal.Unsigned(3, "spi_bit_cnt");
        var divCnt = RtlSignal.Unsigned(8, "spi_div_cnt");
        var sclkReg = RtlSignal.Bit("spi_sclk_reg");
        var csReg = RtlSignal.Bit("spi_cs_n_reg", init: true);
        var doneReg = RtlSignal.Bit("spi_done_reg");

        int divLimit = Math.Max(0, ClockDivider - 1);
        var divTick = divCnt.Ge(divLimit);

        m.Comb.Drive(Sclk, sclkReg);
        m.Comb.Drive(Mosi, txShift[7]);
        m.Comb.Drive(CsN, csReg);
        m.Comb.Drive(RxData, rxShift);
        m.Comb.Drive(Done, doneReg);

        dom.Next(doneReg, 0);

        m.Fsm("spi_master", fsm =>
        {
            fsm.State("IDLE", () =>
            {
                m.Comb.Drive(Busy, 0);
                dom.Next(sclkReg, 0);
                dom.Next(csReg, 1);
                dom.Next(divCnt, 0);
                m.If(Start, () =>
                {
                    dom.Next(txShift, TxData);
                    dom.Next(rxShift, 0);
                    dom.Next(bitCnt, 0);
                    dom.Next(csReg, 0);
                    fsm.Next = "LEAD";
                });
            });

            fsm.State("LEAD", () =>
            {
                m.Comb.Drive(Busy, 1);
                m.If(divTick, () =>
                {
                    dom.Next(divCnt, 0);
                    dom.Next(sclkReg, 1); // Rising edge: sample MISO
                    dom.Next(rxShift, Value.Cat(Miso, rxShift[0..7]));
                    fsm.Next = "TRAIL";
                }).Else(() => dom.Next(divCnt, divCnt + 1));
            });

            fsm.State("TRAIL", () =>
            {
                m.Comb.Drive(Busy, 1);
                m.If(divTick, () =>
                {
                    dom.Next(divCnt, 0);
                    dom.Next(sclkReg, 0); // Falling edge: shift out next MOSI bit
                    m.If(bitCnt.Eq(7), () =>
                    {
                        dom.Next(csReg, 1);
                        dom.Next(doneReg, 1);
                        fsm.Next = "IDLE";
                    }).Else(() =>
                    {
                        dom.Next(txShift, Value.Cat(new Const(0, Shape.Bit), txShift[0..7]));
                        dom.Next(bitCnt, bitCnt + 1);
                        fsm.Next = "LEAD";
                    });
                }).Else(() => dom.Next(divCnt, divCnt + 1));
            });
        }, DomainName);

        m.Comb.Assert((Busy & Done).Eq(0), "spi busy and done mutually exclusive");
        return m;
    }
}

/// <summary>
/// WS2812B single-wire RGB LED driver tuned for the Tang Nano 20K 27 MHz clock (onboard RGB LED on pin 79).
/// Encodes 24-bit GRB color payloads with deterministic T0H / T1H / Tbit / Reset timing.
/// </summary>
public sealed class Ws2812Driver : Component
{
    public int T0HighCycles { get; }
    public int T1HighCycles { get; }
    public int BitCycles { get; }
    public int ResetCycles { get; }
    public string DomainName { get; }

    public RtlSignal GrbColor => Port("grb_color");
    public RtlSignal Send => Port("send");
    public RtlSignal Ready => Port("ready");
    public RtlSignal DataOut => Port("data_out");

    public Ws2812Driver(
        int t0HighCycles = 10,   // ~370 ns @ 27 MHz
        int t1HighCycles = 22,   // ~815 ns @ 27 MHz
        int bitCycles = 34,      // ~1259 ns @ 27 MHz
        int resetCycles = 2048,  // ~75.8 us @ 27 MHz (>50 us spec)
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(), prefix)
    {
        if (t0HighCycles < 1 || t1HighCycles <= t0HighCycles || bitCycles <= t1HighCycles)
            throw new ArgumentException("WS2812 timing must satisfy 1 <= T0H < T1H < BitCycles.");
        T0HighCycles = t0HighCycles;
        T1HighCycles = t1HighCycles;
        BitCycles = bitCycles;
        ResetCycles = resetCycles;
        DomainName = domain;
    }

    private static Signature BuildSignature() => new([
        Signature.In("grb_color", Shape.Unsigned(24)),
        Signature.In("send", Shape.Bit),
        Signature.Out("ready", Shape.Bit),
        Signature.Out("data_out", Shape.Bit)
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var shift = RtlSignal.Unsigned(24, "ws_shift");
        var bitIdx = RtlSignal.Unsigned(5, "ws_bit_idx");
        var cycCnt = RtlSignal.Unsigned(12, "ws_cyc_cnt");
        var dout = RtlSignal.Bit("ws_dout");

        m.Comb.Drive(DataOut, dout);

        m.Fsm("ws2812", fsm =>
        {
            fsm.State("IDLE", () =>
            {
                m.Comb.Drive(Ready, 1);
                dom.Next(dout, 0);
                dom.Next(cycCnt, 0);
                m.If(Send, () =>
                {
                    dom.Next(shift, GrbColor);
                    dom.Next(bitIdx, 0);
                    dom.Next(cycCnt, 0);
                    dom.Next(dout, 1);
                    fsm.Next = "SEND";
                });
            });

            fsm.State("SEND", () =>
            {
                m.Comb.Drive(Ready, 0);
                var highLimit = Value.Mux(shift[23], new Const(T1HighCycles, Shape.Unsigned(12)), new Const(T0HighCycles, Shape.Unsigned(12)));
                dom.Next(dout, cycCnt.Lt(highLimit));
                m.If(cycCnt.Ge(BitCycles - 1), () =>
                {
                    dom.Next(cycCnt, 0);
                    m.If(bitIdx.Eq(23), () =>
                    {
                        dom.Next(dout, 0);
                        fsm.Next = "RESET";
                    }).Else(() =>
                    {
                        dom.Next(shift, Value.Cat(new Const(0, Shape.Bit), shift[0..23]));
                        dom.Next(bitIdx, bitIdx + 1);
                    });
                }).Else(() => dom.Next(cycCnt, cycCnt + 1));
            });

            fsm.State("RESET", () =>
            {
                m.Comb.Drive(Ready, 0);
                dom.Next(dout, 0);
                m.If(cycCnt.Ge(ResetCycles - 1), () =>
                {
                    dom.Next(cycCnt, 0);
                    fsm.Next = "IDLE";
                }).Else(() => dom.Next(cycCnt, cycCnt + 1));
            });
        }, DomainName);

        return m;
    }
}

/// <summary>
/// Gowin GW2A/GW2AR <c>rPLL</c> hardware primitive blackbox wrapper for Tang 20K multi-clock designs
/// (e.g., 27 MHz board oscillator -&gt; 54 MHz or 81 MHz core clock + LOCK indicator).
/// </summary>
public sealed class GowinRpll : IElaboratable
{
    public Value ClkIn { get; }
    public RtlSignal ClkOut { get; }
    public RtlSignal Lock { get; }
    public string InputFreqMHz { get; }
    public int IdivSel { get; }
    public int FbdivSel { get; }
    public int OdivSel { get; }

    /// <summary>
    /// Create a Gowin <c>rPLL</c> primitive. Defaults synthesize 54 MHz from the Tang 20K 27 MHz oscillator
    /// (<c>IDIV_SEL=0</c>, <c>FBDIV_SEL=1</c>, <c>ODIV_SEL=16</c>).
    /// </summary>
    public GowinRpll(
        Value clkIn,
        RtlSignal clkOut,
        RtlSignal lockOut,
        string inputFreqMHz = "27",
        int idivSel = 0,
        int fbdivSel = 1,
        int odivSel = 16)
    {
        ClkIn = clkIn ?? throw new ArgumentNullException(nameof(clkIn));
        ClkOut = clkOut ?? throw new ArgumentNullException(nameof(clkOut));
        Lock = lockOut ?? throw new ArgumentNullException(nameof(lockOut));
        InputFreqMHz = inputFreqMHz;
        IdivSel = idivSel;
        FbdivSel = fbdivSel;
        OdivSel = odivSel;
    }

    public RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var gnd = new Const(0, Shape.Bit);
        var gnd4 = new Const(0, Shape.Unsigned(4));
        var gnd6 = new Const(0, Shape.Unsigned(6));

        var clkOutP = RtlSignal.Bit("rpll_clkoutp");
        var clkOutD = RtlSignal.Bit("rpll_clkoutd");
        var clkOutD3 = RtlSignal.Bit("rpll_clkoutd3");

        m.AddInstance(new BlackboxInstance(
            cellType: "rPLL",
            name: "u_gowin_rpll",
            ports:
            [
                new InstancePortBinding("CLKIN", InstancePortDirection.Input, ClkIn),
                new InstancePortBinding("CLKFB", InstancePortDirection.Input, gnd),
                new InstancePortBinding("RESET", InstancePortDirection.Input, gnd),
                new InstancePortBinding("RESET_P", InstancePortDirection.Input, gnd),
                new InstancePortBinding("FBDSEL", InstancePortDirection.Input, gnd6),
                new InstancePortBinding("IDSEL", InstancePortDirection.Input, gnd6),
                new InstancePortBinding("ODSEL", InstancePortDirection.Input, gnd6),
                new InstancePortBinding("PSDA", InstancePortDirection.Input, gnd4),
                new InstancePortBinding("DUTYDA", InstancePortDirection.Input, gnd4),
                new InstancePortBinding("FDLY", InstancePortDirection.Input, gnd4),
                new InstancePortBinding("CLKOUT", InstancePortDirection.Output, ClkOut),
                new InstancePortBinding("LOCK", InstancePortDirection.Output, Lock),
                new InstancePortBinding("CLKOUTP", InstancePortDirection.Output, clkOutP),
                new InstancePortBinding("CLKOUTD", InstancePortDirection.Output, clkOutD),
                new InstancePortBinding("CLKOUTD3", InstancePortDirection.Output, clkOutD3)
            ],
            parameters: new Dictionary<string, object>
            {
                ["FCLKIN"] = InputFreqMHz,
                ["DYN_IDIV_SEL"] = "false",
                ["IDIV_SEL"] = IdivSel,
                ["DYN_FBDIV_SEL"] = "false",
                ["FBDIV_SEL"] = FbdivSel,
                ["DYN_ODIV_SEL"] = "false",
                ["ODIV_SEL"] = OdivSel,
                ["PSDA_SEL"] = "0000",
                ["DYN_DA_EN"] = "false",
                ["DUTYDA_SEL"] = "1000",
                ["CLKOUT_FT_DIR"] = 1,
                ["CLKOUTP_FT_DIR"] = 1,
                ["CLKOUT_DLY_STEP"] = 0,
                ["CLKOUTP_DLY_STEP"] = 0,
                ["CLKFB_SEL"] = "internal",
                ["CLKOUT_BYPASS"] = "false",
                ["CLKOUTP_BYPASS"] = "false",
                ["CLKOUTD_BYPASS"] = "false",
                ["DYN_SDIV_SEL"] = 2,
                ["CLKOUTD_SRC"] = "CLKOUT",
                ["CLKOUTD3_SRC"] = "CLKOUT",
                ["DEVICE"] = "GW2A-18C"
            }));

        return m;
    }
}
