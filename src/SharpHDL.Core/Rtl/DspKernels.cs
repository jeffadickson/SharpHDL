using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>Cycle-independent fixed-point FIR reference matching <see cref="RateDrivenFir"/>.</summary>
public static class FirReference
{
    public static List<BigInteger> Filter(
        IReadOnlyList<long> inputs,
        IReadOnlyList<long> coefficients,
        int inputWidth = 16,
        int coeffWidth = 16,
        int outputWidth = 32,
        int decimation = 1,
        int interpolation = 1)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(coefficients);
        if (coefficients.Count == 0) throw new ArgumentException("Coefficients required.");
        if (decimation < 1 || interpolation < 1) throw new ArgumentOutOfRangeException(nameof(decimation));
        if (decimation > 1 && interpolation > 1) throw new NotSupportedException("Only integer decimation or interpolation.");

        var inShape = Shape.SignedOf(inputWidth);
        var coeffShape = Shape.SignedOf(coeffWidth);
        var outShape = Shape.SignedOf(outputWidth);

        int n = coefficients.Count;
        var coeffs = coefficients.Select(c => coeffShape.Interpret(coeffShape.NormalizeBits(c))).ToArray();
        var outputs = new List<BigInteger>();

        if (interpolation == 1)
        {
            var delay = new BigInteger[n];
            int phase = 0;
            foreach (long rawIn in inputs)
            {
                for (int k = n - 1; k >= 1; k--)
                    delay[k] = delay[k - 1];
                delay[0] = inShape.Interpret(inShape.NormalizeBits(rawIn));

                if (phase == decimation - 1)
                {
                    BigInteger sum = BigInteger.Zero;
                    for (int k = 0; k < n; k++)
                        sum += delay[k] * coeffs[k];
                    outputs.Add(outShape.NormalizeBits(sum));
                    phase = 0;
                }
                else
                {
                    phase++;
                }
            }
        }
        else
        {
            int phaseTaps = (n + interpolation - 1) / interpolation;
            var delay = new BigInteger[phaseTaps];
            foreach (long rawIn in inputs)
            {
                for (int k = phaseTaps - 1; k >= 1; k--)
                    delay[k] = delay[k - 1];
                delay[0] = inShape.Interpret(inShape.NormalizeBits(rawIn));

                for (int p = 0; p < interpolation; p++)
                {
                    BigInteger sum = BigInteger.Zero;
                    for (int k = 0; k < phaseTaps; k++)
                    {
                        int cIdx = p + (k * interpolation);
                        if (cIdx < n)
                            sum += delay[k] * coeffs[cIdx];
                    }
                    outputs.Add(outShape.NormalizeBits(sum));
                }
            }
        }

        return outputs;
    }
}

/// <summary>
/// Streaming multi-MAC, decimation/interpolation, optional symmetric/antisymmetric pre-adder
/// FIR filter component with AXI4-Stream style ready/valid handshakes.
/// </summary>
public sealed class RateDrivenFir : Component
{
    public IReadOnlyList<long> Coefficients { get; }
    public int InputWidth { get; }
    public int CoeffWidth { get; }
    public int OutputWidth { get; }
    public int Decimation { get; }
    public int Interpolation { get; }
    public bool UsePreAdder { get; }
    public bool AntiSymmetric { get; }
    public int MacCount { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");

    public RateDrivenFir(
        IReadOnlyList<long> coefficients,
        int inputWidth = 16,
        int coeffWidth = 16,
        int outputWidth = 32,
        int decimation = 1,
        int interpolation = 1,
        bool usePreAdder = false,
        int macCount = 1,
        string domain = "sync",
        string? prefix = null)
        : base(new Signature([
            Signature.In("in", StreamSignature.SignedOf(inputWidth)),
            Signature.Out("out", StreamSignature.SignedOf(outputWidth))
        ]), prefix)
    {
        ArgumentNullException.ThrowIfNull(coefficients);
        if (coefficients.Count is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(coefficients), "Tap count must be in 1..256.");
        if (inputWidth is < 2 or > 32 || coeffWidth is < 2 or > 32 || outputWidth is < 2 or > 64)
            throw new ArgumentOutOfRangeException(nameof(inputWidth), "Unsupported FIR widths.");
        if (decimation < 1 || interpolation < 1 || macCount < 1)
            throw new ArgumentOutOfRangeException(nameof(macCount));
        if (decimation > 1 && interpolation > 1)
            throw new NotSupportedException("Simultaneous non-unit decimation and interpolation is not supported.");
        if (usePreAdder && interpolation > 1)
            throw new NotSupportedException("Pre-adder symmetry folding requires Interpolation == 1.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("RateDrivenFir requires a clocked domain.", nameof(domain));

        bool antiSym = false;
        if (usePreAdder && coefficients.Count >= 2)
        {
            bool isSym = true;
            bool isAnti = true;
            for (int i = 0; i <= coefficients.Count / 2; i++)
            {
                if (coefficients[i] != coefficients[coefficients.Count - 1 - i]) isSym = false;
                if (coefficients[i] != -coefficients[coefficients.Count - 1 - i]) isAnti = false;
            }
            if (!isSym && !isAnti)
                throw new ArgumentException("UsePreAdder=true requires symmetric or antisymmetric coefficients.", nameof(coefficients));
            antiSym = !isSym && isAnti;
        }

        Coefficients = coefficients.ToArray();
        InputWidth = inputWidth;
        CoeffWidth = coeffWidth;
        OutputWidth = outputWidth;
        Decimation = decimation;
        Interpolation = interpolation;
        UsePreAdder = usePreAdder && coefficients.Count >= 2;
        AntiSymmetric = antiSym;
        MacCount = Math.Min(macCount, UsePreAdder ? (coefficients.Count + 1) / 2 :
            (interpolation > 1 ? (coefficients.Count + interpolation - 1) / interpolation : coefficients.Count));
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        int n = Coefficients.Count;
        int delayLen = Interpolation == 1 ? n : (n + Interpolation - 1) / Interpolation;
        int effTaps = Interpolation == 1 ? (UsePreAdder ? (n + 1) / 2 : n) : delayLen;
        int cyclesPerOut = (effTaps + MacCount - 1) / MacCount;

        int headW = delayLen <= 1 ? 1 : (int)((BigInteger)(delayLen - 1)).GetBitLength();
        int stepW = cyclesPerOut <= 1 ? 1 : (int)((BigInteger)(cyclesPerOut - 1)).GetBitLength();
        int decimW = Decimation <= 1 ? 1 : (int)((BigInteger)(Decimation - 1)).GetBitLength();
        int interpW = Interpolation <= 1 ? 1 : (int)((BigInteger)(Interpolation - 1)).GetBitLength();

        int accumWidth = Math.Max(OutputWidth, Math.Min(64, InputWidth + CoeffWidth + 8));
        var accumShape = Shape.SignedOf(accumWidth);
        var inShape = Shape.SignedOf(InputWidth);
        var coeffShape = Shape.SignedOf(CoeffWidth);
        var outShape = Shape.SignedOf(OutputWidth);
        var headShape = Shape.Unsigned(headW);
        var stepShape = Shape.Unsigned(stepW);

        var delayMem = new RtlMemory(inShape, delayLen, "fir_delay");
        var wp = delayMem.AddWritePort(DomainName);
        int portsPerMac = UsePreAdder ? 2 : 1;
        var readPorts = Enumerable.Range(0, MacCount * portsPerMac)
            .Select(_ => delayMem.AddReadPort("comb"))
            .ToArray();
        m.AddMemory(delayMem);

        var head = RtlSignal.Unsigned(headW, "fir_head");
        var curHead = RtlSignal.Unsigned(headW, "fir_cur_head");
        var stepIdx = RtlSignal.Unsigned(stepW, "fir_step");
        var decimPhase = RtlSignal.Unsigned(decimW, "fir_decim_phase");
        var interpPhase = RtlSignal.Unsigned(interpW, "fir_interp_phase");
        var accum = RtlSignal.SignedOf(accumWidth, "fir_accum");
        var outReg = RtlSignal.SignedOf(OutputWidth, "fir_out_reg");

        var inValid = Input.Signal("valid");
        var inPayload = Input.Signal("payload");
        var inReady = Input.Signal("ready");
        var outValid = Output.Signal("valid");
        var outPayload = Output.Signal("payload");
        var outReady = Output.Signal("ready");

        m.Comb.Drive(outPayload, outReg);
        m.Comb.Drive(wp.Addr, head);
        m.Comb.Drive(wp.Data, inPayload);

        Value CircularBack(Value baseHead, int tapOffset)
        {
            if (delayLen == 1 || tapOffset == 0) return baseHead;
            int off = tapOffset % delayLen;
            var offConst = Const.Unsigned(off, headW);
            var wrapped = (baseHead.AsUnsigned() + Const.Unsigned(delayLen - off, headW + 1)).Resize(headShape);
            var normal = (baseHead.AsUnsigned() - offConst).Resize(headShape);
            return Value.Mux(baseHead.Ge(offConst), normal, wrapped);
        }

        // Compute per-step MAC sum from active taps for current stepIdx (and interpPhase).
        var macProducts = new Value[MacCount];
        for (int mac = 0; mac < MacCount; mac++)
        {
            var addrA = RtlSignal.Unsigned(headW, $"fir_raddr_a_{mac}");
            m.Comb.Drive(readPorts[mac * portsPerMac].Addr, addrA);
            RtlSignal? addrB = null;
            if (UsePreAdder)
            {
                addrB = RtlSignal.Unsigned(headW, $"fir_raddr_b_{mac}");
                m.Comb.Drive(readPorts[mac * portsPerMac + 1].Addr, addrB);
            }

            Value selAddrA = Const.Unsigned(0, headW);
            Value selAddrB = Const.Unsigned(0, headW);
            Value selCoeff = Const.SignedOf(0, CoeffWidth);
            Value selActive = Const.Bit(false);
            Value selCenter = Const.Bit(false);

            for (int step = 0; step < cyclesPerOut; step++)
            {
                int tap = (step * MacCount) + mac;
                if (tap >= effTaps) continue;

                var isStep = cyclesPerOut == 1 ? Const.Bit(true) : stepIdx.Eq(step);
                var cAddrA = CircularBack(curHead, tap);
                selAddrA = Value.Mux(isStep, cAddrA, selAddrA);

                if (UsePreAdder)
                {
                    int mirrorTap = n - 1 - tap;
                    var cAddrB = CircularBack(curHead, mirrorTap);
                    selAddrB = Value.Mux(isStep, cAddrB, selAddrB);
                    if (tap == mirrorTap)
                        selCenter = Value.Mux(isStep, Const.Bit(true), selCenter);
                }

                if (Interpolation == 1)
                {
                    long cVal = coeffShape.Interpret(coeffShape.NormalizeBits(Coefficients[tap])).IsZero
                        ? 0
                        : Coefficients[tap];
                    selCoeff = Value.Mux(isStep, Const.Of(cVal, coeffShape), selCoeff);
                    selActive = Value.Mux(isStep, Const.Bit(true), selActive);
                }
                else
                {
                    for (int p = 0; p < Interpolation; p++)
                    {
                        int cIdx = p + (tap * Interpolation);
                        var isPhase = interpPhase.Eq(p) & isStep;
                        if (cIdx < n)
                        {
                            selCoeff = Value.Mux(isPhase, Const.Of(Coefficients[cIdx], coeffShape), selCoeff);
                            selActive = Value.Mux(isPhase, Const.Bit(true), selActive);
                        }
                    }
                }
            }

            m.Comb.Drive(addrA, selAddrA);
            if (UsePreAdder && addrB is not null)
                m.Comb.Drive(addrB, selAddrB);

            Value operandA;
            if (UsePreAdder)
            {
                int preW = InputWidth + 1;
                var aExt = readPorts[mac * portsPerMac].Data.AsSigned().Resize(Shape.SignedOf(preW));
                var bExt = readPorts[mac * portsPerMac + 1].Data.AsSigned().Resize(Shape.SignedOf(preW));
                var folded = AntiSymmetric ? (aExt - bExt) : (aExt + bExt);
                operandA = Value.Mux(selCenter, aExt, folded.Resize(Shape.SignedOf(preW)));
            }
            else
            {
                operandA = readPorts[mac * portsPerMac].Data.AsSigned();
            }

            var prod = (operandA * selCoeff).Resize(accumShape);
            macProducts[mac] = Value.Mux(selActive, prod, Const.SignedOf(0, accumWidth));
        }

        Value stepSum = macProducts[0];
        for (int mac = 1; mac < MacCount; mac++)
            stepSum = (stepSum + macProducts[mac]).Resize(accumShape);

        var nextAccum = (accum + stepSum).Resize(accumShape);

        m.Fsm("fir_ctrl", fsm =>
        {
            fsm.State("ACCEPT", () =>
            {
                m.Comb.Drive(inReady, 1);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(wp.En, inValid);

                m.If(inValid, () =>
                {
                    dom.Next(curHead, head);
                    if (delayLen > 1)
                    {
                        var nextH = Value.Mux(
                            head.Eq(delayLen - 1),
                            Const.Unsigned(0, headW),
                            (head + 1).Resize(headShape));
                        dom.Next(head, nextH);
                    }

                    if (Decimation > 1)
                    {
                        m.If(decimPhase.Eq(Decimation - 1), () =>
                        {
                            dom.Next(decimPhase, 0);
                            dom.Next(stepIdx, 0);
                            dom.Next(accum, 0);
                            fsm.Next = "COMPUTE";
                        }).Else(() =>
                        {
                            dom.Next(decimPhase, (decimPhase + 1).Resize(Shape.Unsigned(decimW)));
                        });
                    }
                    else
                    {
                        dom.Next(stepIdx, 0);
                        dom.Next(accum, 0);
                        fsm.Next = "COMPUTE";
                    }
                });
            });

            fsm.State("COMPUTE", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(wp.En, 0);

                var lastStep = cyclesPerOut == 1 ? Const.Bit(true) : stepIdx.Eq(cyclesPerOut - 1);
                m.If(lastStep, () =>
                {
                    dom.Next(outReg, nextAccum.Resize(outShape));
                    fsm.Next = "OUTPUT";
                }).Else(() =>
                {
                    dom.Next(accum, nextAccum);
                    dom.Next(stepIdx, (stepIdx + 1).Resize(stepShape));
                });
            });

            fsm.State("OUTPUT", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 1);
                m.Comb.Drive(wp.En, 0);

                m.If(outReady, () =>
                {
                    if (Interpolation > 1)
                    {
                        m.If(interpPhase.Eq(Interpolation - 1), () =>
                        {
                            dom.Next(interpPhase, 0);
                            fsm.Next = "ACCEPT";
                        }).Else(() =>
                        {
                            dom.Next(interpPhase, (interpPhase + 1).Resize(Shape.Unsigned(interpW)));
                            dom.Next(stepIdx, 0);
                            dom.Next(accum, 0);
                            fsm.Next = "COMPUTE";
                        });
                    }
                    else
                    {
                        fsm.Next = "ACCEPT";
                    }
                });
            });
        });

        return m;
    }
}

/// <summary>
/// Bit-exact fixed-point reference for <see cref="InPlaceRadix2Fft"/>:
/// Q1.(W-1) signed arithmetic, symmetric clamped twiddles, and 1/2 per-stage scaling.
/// </summary>
public static class FixedPointFftReference
{
    public static (long[] Real, long[] Imag, bool Overflow) Compute(
        IReadOnlyList<long> inputReal,
        IReadOnlyList<long> inputImag,
        int dataWidth = 16)
    {
        ArgumentNullException.ThrowIfNull(inputReal);
        ArgumentNullException.ThrowIfNull(inputImag);
        int n = inputReal.Count;
        if (n < 8 || n > 1024 || (n & (n - 1)) != 0 || inputImag.Count != n)
            throw new ArgumentException("FFT size must be a power of two in 8..1024 with matching real/imag arrays.");
        if (dataWidth is < 8 or > 24)
            throw new ArgumentOutOfRangeException(nameof(dataWidth));

        int logN = BitOperations.Log2((uint)n);
        var shape = Shape.SignedOf(dataWidth);
        long mask = (1L << dataWidth) - 1;
        long minSigned = -(1L << (dataWidth - 1));
        long maxSigned = (1L << (dataWidth - 1)) - 1;

        static long TruncSigned(long val, int w)
        {
            long m = (1L << w) - 1;
            long bits = val & m;
            long signBit = 1L << (w - 1);
            return (bits & signBit) != 0 ? bits - (1L << w) : bits;
        }

        // Bit-reversed load into working arrays.
        var re = new long[n];
        var im = new long[n];
        for (int i = 0; i < n; i++)
        {
            int rev = BitReverse(i, logN);
            re[rev] = (long)shape.Interpret(shape.NormalizeBits(inputReal[i]));
            im[rev] = (long)shape.Interpret(shape.NormalizeBits(inputImag[i]));
        }

        // Precompute quantized twiddles W_N^k = cos(2*pi*k/N) - j*sin(2*pi*k/N).
        var twCos = new long[n / 2];
        var twSin = new long[n / 2];
        double scale = Math.Pow(2.0, dataWidth - 1);
        for (int k = 0; k < n / 2; k++)
        {
            double angle = -2.0 * Math.PI * k / n;
            long c = (long)Math.Round(Math.Cos(angle) * scale, MidpointRounding.ToEven);
            long s = (long)Math.Round(Math.Sin(angle) * scale, MidpointRounding.ToEven);
            twCos[k] = Math.Clamp(c, -maxSigned, maxSigned);
            twSin[k] = Math.Clamp(s, -maxSigned, maxSigned);
        }

        bool overflow = false;
        int shift = dataWidth - 1;

        for (int stage = 0; stage < logN; stage++)
        {
            int half = 1 << stage;
            int step = half << 1;
            for (int bf = 0; bf < n / 2; bf++)
            {
                int low = bf & (half - 1);
                int high = bf >> stage;
                int idxA = (high << (stage + 1)) | low;
                int idxB = idxA | half;
                int twIdx = low << (logN - 1 - stage);

                long ar = re[idxA];
                long ai = im[idxA];
                long br = re[idxB];
                long bi = im[idxB];
                long wr = twCos[twIdx];
                long wi = twSin[twIdx];

                long tr = ((br * wr) - (bi * wi)) >> shift;
                long ti = ((br * wi) + (bi * wr)) >> shift;

                long rawNewAr = (ar + tr) >> 1;
                long rawNewAi = (ai + ti) >> 1;
                long rawNewBr = (ar - tr) >> 1;
                long rawNewBi = (ai - ti) >> 1;

                if (rawNewAr < minSigned || rawNewAr > maxSigned ||
                    rawNewAi < minSigned || rawNewAi > maxSigned ||
                    rawNewBr < minSigned || rawNewBr > maxSigned ||
                    rawNewBi < minSigned || rawNewBi > maxSigned)
                {
                    overflow = true;
                }

                re[idxA] = TruncSigned(rawNewAr, dataWidth);
                im[idxA] = TruncSigned(rawNewAi, dataWidth);
                re[idxB] = TruncSigned(rawNewBr, dataWidth);
                im[idxB] = TruncSigned(rawNewBi, dataWidth);
            }
        }

        return (re, im, overflow);
    }

    public static int BitReverse(int value, int bits)
    {
        int rev = 0;
        for (int i = 0; i < bits; i++)
        {
            rev = (rev << 1) | ((value >> i) & 1);
        }
        return rev;
    }
}

/// <summary>
/// Area-first in-place fixed-point radix-2 DIT complex FFT (<c>hls::fft</c>, <c>SCHED-007</c>):
/// two data memories (real/imag), precomputed twiddle ROMs, and one shared complex butterfly datapath
/// executing across explicit FSM phases with bit-exact <see cref="FixedPointFftReference"/> parity.
/// </summary>
public sealed class InPlaceRadix2Fft : Component
{
    public int Size { get; }
    public int DataWidth { get; }
    public string DomainName { get; }

    public InterfaceObject Input => SubPort("in");
    public InterfaceObject Output => SubPort("out");
    public RtlSignal Overflow => Port("overflow");

    public InPlaceRadix2Fft(
        int size = 16,
        int dataWidth = 16,
        string domain = "sync",
        string? prefix = null)
        : base(new Signature([
            Signature.In("in", StreamSignature.Unsigned(dataWidth * 2)),
            Signature.Out("out", StreamSignature.Unsigned(dataWidth * 2)),
            Signature.Out("overflow", Shape.Bit)
        ]), prefix)
    {
        if (size is < 8 or > 1024 || (size & (size - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(size), "FFT size must be a power of two in 8..1024.");
        if (dataWidth is < 8 or > 24)
            throw new ArgumentOutOfRangeException(nameof(dataWidth), "DataWidth must be in 8..24.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("InPlaceRadix2Fft requires a clocked domain.", nameof(domain));

        Size = size;
        DataWidth = dataWidth;
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        int logN = BitOperations.Log2((uint)Size);
        int addrW = logN;
        int stageW = logN <= 1 ? 1 : (int)((BigInteger)(logN - 1)).GetBitLength();
        int bfW = logN - 1;
        int twAddrW = logN - 1;

        var dataShape = Shape.SignedOf(DataWidth);
        var addrShape = Shape.Unsigned(addrW);
        var stageShape = Shape.Unsigned(stageW);
        var bfShape = Shape.Unsigned(bfW);
        var twAddrShape = Shape.Unsigned(twAddrW);

        // Precompute quantized twiddle ROMs matching FixedPointFftReference.
        long maxSigned = (1L << (DataWidth - 1)) - 1;
        double scale = Math.Pow(2.0, DataWidth - 1);
        var cosInit = new BigInteger[Size / 2];
        var sinInit = new BigInteger[Size / 2];
        for (int k = 0; k < Size / 2; k++)
        {
            double angle = -2.0 * Math.PI * k / Size;
            long c = Math.Clamp((long)Math.Round(Math.Cos(angle) * scale, MidpointRounding.ToEven), -maxSigned, maxSigned);
            long s = Math.Clamp((long)Math.Round(Math.Sin(angle) * scale, MidpointRounding.ToEven), -maxSigned, maxSigned);
            cosInit[k] = dataShape.NormalizeBits(c);
            sinInit[k] = dataShape.NormalizeBits(s);
        }

        var memRe = new RtlMemory(dataShape, Size, "fft_re");
        var wpRe = memRe.AddWritePort(DomainName);
        var rpARe = memRe.AddReadPort("comb");
        var rpBRe = memRe.AddReadPort("comb");
        m.AddMemory(memRe);

        var memIm = new RtlMemory(dataShape, Size, "fft_im");
        var wpIm = memIm.AddWritePort(DomainName);
        var rpAIm = memIm.AddReadPort("comb");
        var rpBIm = memIm.AddReadPort("comb");
        m.AddMemory(memIm);

        var romCos = new RtlMemory(dataShape, Size / 2, "fft_tw_cos", cosInit);
        var rpCos = romCos.AddReadPort("comb");
        m.AddMemory(romCos);

        var romSin = new RtlMemory(dataShape, Size / 2, "fft_tw_sin", sinInit);
        var rpSin = romSin.AddReadPort("comb");
        m.AddMemory(romSin);

        var idx = RtlSignal.Unsigned(addrW, "fft_idx");
        var stage = RtlSignal.Unsigned(stageW, "fft_stage");
        var bf = RtlSignal.Unsigned(bfW, "fft_bf");
        var overflowReg = RtlSignal.Bit("fft_overflow");

        var regAr = RtlSignal.SignedOf(DataWidth, "reg_ar");
        var regAi = RtlSignal.SignedOf(DataWidth, "reg_ai");
        var regBr = RtlSignal.SignedOf(DataWidth, "reg_br");
        var regBi = RtlSignal.SignedOf(DataWidth, "reg_bi");
        var regWr = RtlSignal.SignedOf(DataWidth, "reg_wr");
        var regWi = RtlSignal.SignedOf(DataWidth, "reg_wi");
        var regBOutR = RtlSignal.SignedOf(DataWidth, "reg_bout_r");
        var regBOutI = RtlSignal.SignedOf(DataWidth, "reg_bout_i");

        var inValid = Input.Signal("valid");
        var inPayload = Input.Signal("payload");
        var inReady = Input.Signal("ready");
        var outValid = Output.Signal("valid");
        var outPayload = Output.Signal("payload");
        var outReady = Output.Signal("ready");

        m.Comb.Drive(Overflow, overflowReg);

        // Bit-reversed load address by wire permutation.
        var revBits = Enumerable.Range(0, logN).Select(b => idx[logN - 1 - b]).ToArray();
        var loadAddr = Value.Cat(revBits);

        // Stage-dependent butterfly address & twiddle generation.
        Value addrAExpr = Const.Unsigned(0, addrW);
        Value addrBExpr = Const.Unsigned(0, addrW);
        Value twIdxExpr = Const.Unsigned(0, twAddrW);

        for (int s = 0; s < logN; s++)
        {
            Value aExpr;
            Value twExpr;
            if (s == 0)
            {
                aExpr = Value.Cat(Const.Bit(false), bf);
                twExpr = Const.Unsigned(0, twAddrW);
            }
            else if (s == logN - 1)
            {
                aExpr = Value.Cat(bf, Const.Bit(false));
                twExpr = bf;
            }
            else
            {
                // low = bf[0..s], high = bf[s..bfW] -> {high, 1'b0, low}
                aExpr = Value.Cat(bf[0..s], Const.Bit(false), bf[s..bfW]);
                twExpr = (bf[0..s].Resize(twAddrShape) << (logN - 1 - s)).Resize(twAddrShape);
            }
            var bExpr = (aExpr | Const.Unsigned(1 << s, addrW)).Resize(addrShape);
            var isS = stage.Eq(s);
            addrAExpr = Value.Mux(isS, aExpr, addrAExpr);
            addrBExpr = Value.Mux(isS, bExpr, addrBExpr);
            twIdxExpr = Value.Mux(isS, twExpr, twIdxExpr);
        }

        // Registered complex butterfly arithmetic (matches FixedPointFftReference exactly).
        int prodW = (2 * DataWidth) + 2;
        var prodShape = Shape.SignedOf(prodW);
        int calcW = DataWidth + 3;
        var calcShape = Shape.SignedOf(calcW);

        var arExt = regAr.Resize(calcShape);
        var aiExt = regAi.Resize(calcShape);
        var brExt = regBr.Resize(prodShape);
        var biExt = regBi.Resize(prodShape);
        var wrExt = regWr.Resize(prodShape);
        var wiExt = regWi.Resize(prodShape);

        var pr1 = (brExt * wrExt).Resize(prodShape);
        var pr2 = (biExt * wiExt).Resize(prodShape);
        var pi1 = (brExt * wiExt).Resize(prodShape);
        var pi2 = (biExt * wrExt).Resize(prodShape);

        var tr = ((pr1 - pr2) >> (DataWidth - 1)).Resize(calcShape);
        var ti = ((pi1 + pi2) >> (DataWidth - 1)).Resize(calcShape);

        var rawNewAr = ((arExt + tr) >> 1).Resize(calcShape);
        var rawNewAi = ((aiExt + ti) >> 1).Resize(calcShape);
        var rawNewBr = ((arExt - tr) >> 1).Resize(calcShape);
        var rawNewBi = ((aiExt - ti) >> 1).Resize(calcShape);

        var newAr = rawNewAr.Resize(dataShape);
        var newAi = rawNewAi.Resize(dataShape);
        var newBr = rawNewBr.Resize(dataShape);
        var newBi = rawNewBi.Resize(dataShape);

        var minS = Const.SignedOf(-(1L << (DataWidth - 1)), calcW);
        var maxS = Const.SignedOf((1L << (DataWidth - 1)) - 1, calcW);
        var ovfNow = rawNewAr.Lt(minS) | rawNewAr.Gt(maxS) |
                     rawNewAi.Lt(minS) | rawNewAi.Gt(maxS) |
                     rawNewBr.Lt(minS) | rawNewBr.Gt(maxS) |
                     rawNewBi.Lt(minS) | rawNewBi.Gt(maxS);

        // Combinational read port wiring (driven by state).
        m.Comb.Drive(rpBRe.Addr, addrBExpr);
        m.Comb.Drive(rpBIm.Addr, addrBExpr);
        m.Comb.Drive(rpCos.Addr, twIdxExpr);
        m.Comb.Drive(rpSin.Addr, twIdxExpr);
        m.Comb.Drive(outPayload, Value.Cat(rpARe.Data.AsUnsigned(), rpAIm.Data.AsUnsigned()));

        m.Fsm("fft_ctrl", fsm =>
        {
            fsm.State("LOAD", () =>
            {
                m.Comb.Drive(inReady, 1);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(rpARe.Addr, idx);
                m.Comb.Drive(rpAIm.Addr, idx);
                m.Comb.Drive(wpRe.Addr, loadAddr);
                m.Comb.Drive(wpIm.Addr, loadAddr);
                m.Comb.Drive(wpRe.Data, inPayload[0..DataWidth].AsSigned());
                m.Comb.Drive(wpIm.Data, inPayload[DataWidth..(2 * DataWidth)].AsSigned());
                m.Comb.Drive(wpRe.En, inValid);
                m.Comb.Drive(wpIm.En, inValid);

                m.If(inValid, () =>
                {
                    m.If(idx.Eq(0), () => dom.Next(overflowReg, 0));
                    m.If(idx.Eq(Size - 1), () =>
                    {
                        dom.Next(idx, 0);
                        dom.Next(stage, 0);
                        dom.Next(bf, 0);
                        fsm.Next = "COMP_READ";
                    }).Else(() =>
                    {
                        dom.Next(idx, (idx + 1).Resize(addrShape));
                    });
                });
            });

            fsm.State("COMP_READ", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(rpARe.Addr, addrAExpr);
                m.Comb.Drive(rpAIm.Addr, addrAExpr);
                m.Comb.Drive(wpRe.Addr, 0);
                m.Comb.Drive(wpIm.Addr, 0);
                m.Comb.Drive(wpRe.Data, 0);
                m.Comb.Drive(wpIm.Data, 0);
                m.Comb.Drive(wpRe.En, 0);
                m.Comb.Drive(wpIm.En, 0);

                dom.Next(regAr, rpARe.Data.AsSigned());
                dom.Next(regAi, rpAIm.Data.AsSigned());
                dom.Next(regBr, rpBRe.Data.AsSigned());
                dom.Next(regBi, rpBIm.Data.AsSigned());
                dom.Next(regWr, rpCos.Data.AsSigned());
                dom.Next(regWi, rpSin.Data.AsSigned());
                fsm.Next = "COMP_WRITE_A";
            });

            fsm.State("COMP_WRITE_A", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(rpARe.Addr, addrAExpr);
                m.Comb.Drive(rpAIm.Addr, addrAExpr);
                m.Comb.Drive(wpRe.Addr, addrAExpr);
                m.Comb.Drive(wpIm.Addr, addrAExpr);
                m.Comb.Drive(wpRe.Data, newAr);
                m.Comb.Drive(wpIm.Data, newAi);
                m.Comb.Drive(wpRe.En, 1);
                m.Comb.Drive(wpIm.En, 1);

                dom.Next(regBOutR, newBr);
                dom.Next(regBOutI, newBi);
                m.If(ovfNow, () => dom.Next(overflowReg, 1));
                fsm.Next = "COMP_WRITE_B";
            });

            fsm.State("COMP_WRITE_B", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 0);
                m.Comb.Drive(rpARe.Addr, addrAExpr);
                m.Comb.Drive(rpAIm.Addr, addrAExpr);
                m.Comb.Drive(wpRe.Addr, addrBExpr);
                m.Comb.Drive(wpIm.Addr, addrBExpr);
                m.Comb.Drive(wpRe.Data, regBOutR);
                m.Comb.Drive(wpIm.Data, regBOutI);
                m.Comb.Drive(wpRe.En, 1);
                m.Comb.Drive(wpIm.En, 1);

                m.If(bf.Eq((Size / 2) - 1), () =>
                {
                    dom.Next(bf, 0);
                    m.If(stage.Eq(logN - 1), () =>
                    {
                        dom.Next(idx, 0);
                        fsm.Next = "UNLOAD";
                    }).Else(() =>
                    {
                        dom.Next(stage, (stage + 1).Resize(stageShape));
                        fsm.Next = "COMP_READ";
                    });
                }).Else(() =>
                {
                    dom.Next(bf, (bf + 1).Resize(bfShape));
                    fsm.Next = "COMP_READ";
                });
            });

            fsm.State("UNLOAD", () =>
            {
                m.Comb.Drive(inReady, 0);
                m.Comb.Drive(outValid, 1);
                m.Comb.Drive(rpARe.Addr, idx);
                m.Comb.Drive(rpAIm.Addr, idx);
                m.Comb.Drive(wpRe.Addr, 0);
                m.Comb.Drive(wpIm.Addr, 0);
                m.Comb.Drive(wpRe.Data, 0);
                m.Comb.Drive(wpIm.Data, 0);
                m.Comb.Drive(wpRe.En, 0);
                m.Comb.Drive(wpIm.En, 0);

                m.If(outReady, () =>
                {
                    m.If(idx.Eq(Size - 1), () =>
                    {
                        dom.Next(idx, 0);
                        fsm.Next = "LOAD";
                    }).Else(() =>
                    {
                        dom.Next(idx, (idx + 1).Resize(addrShape));
                    });
                });
            });
        });

        return m;
    }
}
