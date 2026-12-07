using System.Numerics;

namespace SharpHDL.Core.Rtl;

public enum SharedFloatOp
{
    Add = 0,
    Sub = 1,
    Mul = 2
}

/// <summary>
/// Clock-scheduled multi-cycle IEEE-754 binary32 (<c>float</c>) unit supporting
/// normals, subnormals, signed zero, infinities, quiet NaN, and round-to-nearest-even (RNE).
/// Uses at most 48-bit internal significands so both the interpreter and 64-bit JIT execute natively.
/// </summary>
public sealed class SharedIeee754Unit : Component
{
    public string DomainName { get; }

    public RtlSignal InValid => Port("in_valid");
    public RtlSignal InReady => Port("in_ready");
    public RtlSignal Op => Port("op");
    public RtlSignal A => Port("a");
    public RtlSignal B => Port("b");
    public RtlSignal OutValid => Port("out_valid");
    public RtlSignal OutReady => Port("out_ready");
    public RtlSignal Result => Port("result");

    public SharedIeee754Unit(string domain = "sync", string? prefix = null)
        : base(new Signature([
            Signature.In("in_valid", Shape.Bit),
            Signature.Out("in_ready", Shape.Bit),
            Signature.In("op", Shape.Unsigned(2)),
            Signature.In("a", Shape.Unsigned(32)),
            Signature.In("b", Shape.Unsigned(32)),
            Signature.Out("out_valid", Shape.Bit),
            Signature.In("out_ready", Shape.Bit),
            Signature.Out("result", Shape.Unsigned(32))
        ]), prefix)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("SharedIeee754Unit requires a clocked domain.", nameof(domain));
        DomainName = domain;
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        // Latched inputs.
        var opReg = RtlSignal.Unsigned(2, "fpu_op");
        var aReg = RtlSignal.Unsigned(32, "fpu_a");
        var bReg = RtlSignal.Unsigned(32, "fpu_b");

        // Unpacked fields.
        var sA = RtlSignal.Bit("sa");
        var sB = RtlSignal.Bit("sb");
        var expA = RtlSignal.SignedOf(10, "exp_a");
        var expB = RtlSignal.SignedOf(10, "exp_b");
        var sigA = RtlSignal.Unsigned(28, "sig_a"); // normalized 1.23 << 3 (guard/round/sticky room) or 24-bit mant
        var sigB = RtlSignal.Unsigned(28, "sig_b");
        var isNanA = RtlSignal.Bit("nan_a");
        var isNanB = RtlSignal.Bit("nan_b");
        var isInfA = RtlSignal.Bit("inf_a");
        var isInfB = RtlSignal.Bit("inf_b");
        var isZeroA = RtlSignal.Bit("zero_a");
        var isZeroB = RtlSignal.Bit("zero_b");

        // Execution stage registers (for EXEC -> NORM_ROUND).
        var workSign = RtlSignal.Bit("work_sign");
        var workExp = RtlSignal.SignedOf(10, "work_exp");
        var workSig = RtlSignal.Unsigned(48, "work_sig");
        var specialValid = RtlSignal.Bit("special_valid");
        var specialResult = RtlSignal.Unsigned(32, "special_res");
        var resReg = RtlSignal.Unsigned(32, "fpu_res");

        m.Comb.Drive(Result, resReg);

        // Input decode combinational helper signals from aReg/bReg.
        var rawSignA = aReg[31];
        var rawExpA = aReg[23..31];
        var rawFracA = aReg[0..23];
        var rawSignB = bReg[31];
        var rawExpB = bReg[23..31];
        var rawFracB = bReg[0..23];
        var effSignB = Value.Mux(opReg.Eq((int)SharedFloatOp.Sub), ~rawSignB, rawSignB);

        var decExpAll1A = rawExpA.Eq(0xFF);
        var decExpAll1B = rawExpB.Eq(0xFF);
        var decExpZeroA = rawExpA.Eq(0);
        var decExpZeroB = rawExpB.Eq(0);
        var decFracZeroA = rawFracA.Eq(0);
        var decFracZeroB = rawFracB.Eq(0);

        // Normalize subnormal inputs during UNPACK using priority CLZ (up to 23 steps) so
        // both normals and subnormals enter EXEC with exact unbiased exponent & leading bit in bit 23.
        (Value NormExp, Value NormMant24) NormalizeUnpack(Value rawExp, Value rawFrac)
        {
            var normalExp = (rawExp.Resize(Shape.SignedOf(10)) - Const.SignedOf(127, 10)).Resize(Shape.SignedOf(10));
            var normalMant = Value.Cat(rawFrac, Const.Bit(true)); // 24 bits, bit 23 = 1

            // Subnormal: rawExp == 0 and rawFrac != 0. Find leading 1 bit index msb in 22..0.
            Value subShift = Const.Unsigned(1, 5);
            Value subMant = Const.Unsigned(0, 24);
            for (int msb = 0; msb < 23; msb++)
            {
                int sh = 23 - msb;
                var hit = rawFrac[msb];
                subShift = Value.Mux(hit, Const.Unsigned(sh, 5), subShift);
                subMant = Value.Mux(hit, (rawFrac.Resize(Shape.Unsigned(24)) << sh).Resize(Shape.Unsigned(24)), subMant);
            }
            var subExp = (Const.SignedOf(-126, 10) - subShift.Resize(Shape.SignedOf(10))).Resize(Shape.SignedOf(10));

            var isSub = rawExp.Eq(0) & ~rawFrac.Eq(0);
            var isZ = rawExp.Eq(0) & rawFrac.Eq(0);
            var finalExp = Value.Mux(isZ, Const.SignedOf(0, 10), Value.Mux(isSub, subExp, normalExp)).Resize(Shape.SignedOf(10));
            var finalMant = Value.Mux(isZ, Const.Unsigned(0, 24), Value.Mux(isSub, subMant, normalMant)).Resize(Shape.Unsigned(24));
            return (finalExp, finalMant);
        }

        // Helper: 24-bit mantissa + sticky right shift by up to 27 bits (gives 27-bit aligned significand [26:3]=24b, [2]=G, [1]=R, [0]=S).
        Value ShiftRightSticky27(Value mant24, Value shiftAmt)
        {
            var base27 = Value.Cat(Const.Unsigned(0, 3), mant24); // bit 26 = implicit 1, [2:0] = 0
            Value res = Const.Unsigned(0, 27);
            var anyInput = mant24.Any();
            var clamped = Value.Mux(shiftAmt.Ge(27), Const.Unsigned(27, 6), shiftAmt.Resize(Shape.Unsigned(6)));
            // Compute exact shifted value + sticky OR of all bits shifted past bit 0.
            res = Value.Mux(clamped.Eq(27), Value.Mux(anyInput, Const.Unsigned(1, 27), Const.Unsigned(0, 27)), res);
            for (int k = 0; k < 27; k++)
            {
                var shifted = (base27 >> k).Resize(Shape.Unsigned(27));
                Value sticky = Const.Bit(false);
                if (k > 3)
                {
                    int droppedBits = Math.Min(24, k - 3);
                    sticky = mant24[0..droppedBits].Any();
                }
                var combined = (shifted | sticky.Resize(Shape.Unsigned(27))).Resize(Shape.Unsigned(27));
                res = Value.Mux(clamped.Eq(k), combined, res);
            }
            return res;
        }

        // Helper: pack and round-to-nearest-even from normalized/unnormalized magnitude & exponent.
        // For Mul: workSig[47:0] = mantA[23:0] * mantB[23:0] (product in [2^46, 2^48 - 1]); workExp = expA + expB.
        // For Add/Sub: workSig[27:0] = sum/diff (in [0, 2^28 - 1]) aligned to 27-bit GRS format (bit 26 = 1.0); workExp = maxExp.
        (Value Sign, Value ExpAdj, Value NormMant27, Value ForceZero) PrepareAddSubNorm()
        {
            var mag = workSig[0..28]; // [27] carry out, [26:3] 24-bit mant, [2] G, [1] R, [0] S
            // Determine leading 1 bit position in mag[27:0] (27 down to 0).
            Value leadIdx = Const.Unsigned(0, 5);
            for (int b = 0; b < 28; b++)
                leadIdx = Value.Mux(mag[b], Const.Unsigned(b, 5), leadIdx);

            // Exact zero magnitude case.
            var isZeroMag = ~mag.Any();

            // Normalize so bit 26 is leading 1 (if leadIdx == 27 -> shift right 1, exp + 1; if leadIdx < 26 -> shift left (26 - leadIdx), exp - (26 - leadIdx)).
            var expAdj = (workExp + leadIdx.Resize(Shape.SignedOf(10)) - Const.SignedOf(26, 10)).Resize(Shape.SignedOf(10));

            Value normMant = Const.Unsigned(0, 27);
            // Case leadIdx == 27: right shift 1 preserving sticky bit 0.
            var rsh1 = (mag[1..28] | (mag[0] & Const.Bit(true)).Resize(Shape.Unsigned(27))).Resize(Shape.Unsigned(27));
            normMant = Value.Mux(leadIdx.Eq(27), rsh1, normMant);
            for (int b = 0; b <= 26; b++)
            {
                int lsh = 26 - b;
                var lshVal = lsh == 0
                    ? mag[0..27]
                    : (mag[0..27].Resize(Shape.Unsigned(27)) << lsh).Resize(Shape.Unsigned(27));
                normMant = Value.Mux(leadIdx.Eq(b), lshVal, normMant);
            }

            return (workSign, expAdj, normMant, isZeroMag);
        }

        (Value Sign, Value ExpAdj, Value NormMant27, Value ForceZero) PrepareMulNorm()
        {
            var prod = workSig; // 48 bits: product of two normalized 24-bit [1.23] numbers -> bit 47 or 46 is 1.
            var ovfBit = prod[47];
            var expAdj = Value.Mux(ovfBit, (workExp + 1).Resize(Shape.SignedOf(10)), workExp).Resize(Shape.SignedOf(10));
            // Extract top 26 bits + sticky OR of lower bits into 27-bit GRS format [26:3]=24b, [2]=G, [1]=R, [0]=S.
            var stickyHi = prod[0..21].Any();
            var mantHi = (prod[21..48] | stickyHi.Resize(Shape.Unsigned(27))).Resize(Shape.Unsigned(27));
            var stickyLo = prod[0..20].Any();
            var mantLo = (prod[20..47] | stickyLo.Resize(Shape.Unsigned(27))).Resize(Shape.Unsigned(27));
            var normMant = Value.Mux(ovfBit, mantHi, mantLo);

            return (workSign, expAdj, normMant, Const.Bit(false));
        }

        // Convert (sign, unbiasedExp, normMant27 with bit 26 == 1) to IEEE-754 binary32 with RNE + subnormals.
        Value PackNormalized27(Value signBit, Value unbiasedExp, Value normMant27, Value forceZero)
        {
            // Subnormal threshold: unbiasedExp < -126 -> right shift by (-126 - unbiasedExp).
            var isSub = unbiasedExp.Lt(Const.SignedOf(-126, 10));
            var subShiftRaw = (Const.SignedOf(-126, 10) - unbiasedExp).Resize(Shape.SignedOf(10));
            var underflowTotal = subShiftRaw.Gt(Const.SignedOf(26, 10));

            Value shiftedSub = Const.Unsigned(0, 27);
            for (int k = 1; k <= 26; k++)
            {
                var sh = (normMant27 >> k).Resize(Shape.Unsigned(27));
                var sticky = normMant27[0..k].Any();
                var combined = (sh | sticky.Resize(Shape.Unsigned(27))).Resize(Shape.Unsigned(27));
                shiftedSub = Value.Mux(subShiftRaw.Eq(k), combined, shiftedSub);
            }

            var targetMant27 = Value.Mux(isSub, shiftedSub, normMant27);
            var preExp = Value.Mux(isSub, Const.SignedOf(0, 10), (unbiasedExp + 127).Resize(Shape.SignedOf(10)));

            // Round to nearest even on [26:3] using G=bit[2], R=bit[1], S=bit[0], LSB=bit[3].
            var lsb = targetMant27[3];
            var guard = targetMant27[2];
            var round = targetMant27[1];
            var stickyBit = targetMant27[0];
            var roundUp = guard & (round | stickyBit | lsb);

            var mant24 = targetMant27[3..27].Resize(Shape.Unsigned(25));
            var rounded = (mant24 + roundUp.Resize(Shape.Unsigned(25))).Resize(Shape.Unsigned(25));
            var carryOut = rounded[24];
            var expPostCarry = Value.Mux(carryOut, (preExp + 1).Resize(Shape.SignedOf(10)), preExp);
            // Note: for subnormal rounding up to 2^23 (implicit normal bit), preExp=0 becomes 1 cleanly!
            var subCarryToNormal = isSub & rounded[23] & ~carryOut;
            var finalExpSigned = Value.Mux(subCarryToNormal, Const.SignedOf(1, 10), expPostCarry);
            var finalFrac = Value.Mux(carryOut, rounded[1..24], rounded[0..23]);

            var overflowInf = finalExpSigned.Ge(Const.SignedOf(255, 10));
            var zeroPacked = Value.Cat(Const.Unsigned(0, 31), signBit);
            var infPacked = Value.Cat(Const.Unsigned(0, 23), Const.Unsigned(0xFF, 8), signBit);
            var normalPacked = Value.Cat(finalFrac, finalExpSigned[0..8], signBit);

            return Value.Mux(
                forceZero | underflowTotal,
                zeroPacked,
                Value.Mux(overflowInf, infPacked, normalPacked));
        }

        m.Fsm("fpu_fsm", fsm =>
        {
            fsm.State("IDLE", () =>
            {
                m.Comb.Drive(InReady, 1);
                m.Comb.Drive(OutValid, 0);
                m.If(InValid, () =>
                {
                    dom.Next(opReg, Op);
                    dom.Next(aReg, A);
                    dom.Next(bReg, B);
                    fsm.Next = "UNPACK";
                });
            });

            fsm.State("UNPACK", () =>
            {
                m.Comb.Drive(InReady, 0);
                m.Comb.Drive(OutValid, 0);

                var (neA, nmA) = NormalizeUnpack(rawExpA, rawFracA);
                var (neB, nmB) = NormalizeUnpack(rawExpB, rawFracB);

                dom.Next(sA, rawSignA);
                dom.Next(sB, effSignB);
                dom.Next(expA, neA);
                dom.Next(expB, neB);
                dom.Next(sigA, Value.Cat(Const.Unsigned(0, 3), nmA).Resize(Shape.Unsigned(28)));
                dom.Next(sigB, Value.Cat(Const.Unsigned(0, 3), nmB).Resize(Shape.Unsigned(28)));
                dom.Next(isNanA, decExpAll1A & ~decFracZeroA);
                dom.Next(isNanB, decExpAll1B & ~decFracZeroB);
                dom.Next(isInfA, decExpAll1A & decFracZeroA);
                dom.Next(isInfB, decExpAll1B & decFracZeroB);
                dom.Next(isZeroA, decExpZeroA & decFracZeroA);
                dom.Next(isZeroB, decExpZeroB & decFracZeroB);
                fsm.Next = "EXEC";
            });

            fsm.State("EXEC", () =>
            {
                m.Comb.Drive(InReady, 0);
                m.Comb.Drive(OutValid, 0);

                var isMul = opReg.Eq((int)SharedFloatOp.Mul);
                var qNan = Const.Unsigned(0x7FC0_0000u, 32);
                var anyNan = isNanA | isNanB;
                var mulInfZero = isMul & ((isInfA & isZeroB) | (isZeroA & isInfB));
                var addInfOpp = ~isMul & isInfA & isInfB & (sA ^ sB);
                var makeNan = anyNan | mulInfZero | addInfOpp;

                var mulZero = isMul & (isZeroA | isZeroB);
                var mulInf = isMul & (isInfA | isInfB) & ~mulInfZero;
                var addInf = ~isMul & (isInfA | isInfB) & ~addInfOpp;
                var addBothZero = ~isMul & isZeroA & isZeroB;

                var mulSign = sA ^ sB;
                var addInfSign = Value.Mux(isInfA, sA, sB);
                var addZeroSign = sA & sB; // +0 + -0 => +0, only -0 + -0 => -0 under RNE

                var infResMul = Value.Cat(Const.Unsigned(0, 23), Const.Unsigned(0xFF, 8), mulSign);
                var infResAdd = Value.Cat(Const.Unsigned(0, 23), Const.Unsigned(0xFF, 8), addInfSign);
                var zeroResMul = Value.Cat(Const.Unsigned(0, 31), mulSign);
                var zeroResAdd = Value.Cat(Const.Unsigned(0, 31), addZeroSign);

                var isSpecial = makeNan | mulZero | mulInf | addInf | addBothZero;
                var spVal = Value.Mux(makeNan, qNan,
                    Value.Mux(mulInf, infResMul,
                    Value.Mux(addInf, infResAdd,
                    Value.Mux(mulZero, zeroResMul, zeroResAdd))));

                dom.Next(specialValid, isSpecial);
                dom.Next(specialResult, spVal);

                // Compute Add/Sub alignment or Mul 24x24 product.
                m.If(isMul, () =>
                {
                    var mantA24 = sigA[3..27];
                    var mantB24 = sigB[3..27];
                    dom.Next(workSign, mulSign);
                    dom.Next(workExp, (expA + expB).Resize(Shape.SignedOf(10)));
                    dom.Next(workSig, (mantA24 * mantB24).Resize(Shape.Unsigned(48)));
                }).Else(() =>
                {
                    var aSmaller = isZeroA | (~isZeroB & (expA.Lt(expB) | (expA.Eq(expB) & sigA.Lt(sigB))));
                    var bigExp = Value.Mux(aSmaller, expB, expA).Resize(Shape.SignedOf(10));
                    var smallExp = Value.Mux(aSmaller, expA, expB).Resize(Shape.SignedOf(10));
                    var bigMant = Value.Mux(aSmaller, sigB[3..27], sigA[3..27]);
                    var smallMant = Value.Mux(aSmaller, sigA[3..27], sigB[3..27]);
                    var bigSign = Value.Mux(aSmaller, sB, sA);
                    var bigZero = Value.Mux(aSmaller, isZeroB, isZeroA);
                    var smallZero = Value.Mux(aSmaller, isZeroA, isZeroB);

                    var expDiff = (bigExp - smallExp).AsUnsigned();
                    var big27 = Value.Mux(bigZero, Const.Unsigned(0, 27), Value.Cat(Const.Unsigned(0, 3), bigMant));
                    var alignedSmall27 = Value.Mux(smallZero, Const.Unsigned(0, 27), ShiftRightSticky27(smallMant, expDiff));

                    var sameSign = sA.Eq(sB);
                    var big28 = big27.Resize(Shape.Unsigned(28));
                    var small28 = alignedSmall27.Resize(Shape.Unsigned(28));
                    var sum28 = Value.Mux(sameSign, (big28 + small28).Resize(Shape.Unsigned(28)), (big28 - small28).Resize(Shape.Unsigned(28)));
                    // On exact cancellation (sum28 == 0), IEEE-754 RNE yields +0.
                    var outSign = Value.Mux(sum28.Eq(0), Const.Bit(false), bigSign);

                    dom.Next(workSign, outSign);
                    dom.Next(workExp, bigExp);
                    dom.Next(workSig, sum28.Resize(Shape.Unsigned(48)));
                });

                fsm.Next = "NORM_ROUND";
            });

            fsm.State("NORM_ROUND", () =>
            {
                m.Comb.Drive(InReady, 0);
                m.Comb.Drive(OutValid, 0);

                var isMul = opReg.Eq((int)SharedFloatOp.Mul);
                var mulNorm = PrepareMulNorm();
                var addNorm = PrepareAddSubNorm();
                var normSign = Value.Mux(isMul, mulNorm.Sign, addNorm.Sign);
                var normExp = Value.Mux(isMul, mulNorm.ExpAdj, addNorm.ExpAdj).Resize(Shape.SignedOf(10));
                var normMant = Value.Mux(isMul, mulNorm.NormMant27, addNorm.NormMant27);
                var normZero = Value.Mux(isMul, mulNorm.ForceZero, addNorm.ForceZero);
                var computed = PackNormalized27(normSign, normExp, normMant, normZero);
                dom.Next(resReg, Value.Mux(specialValid, specialResult, computed));
                fsm.Next = "DONE";
            });

            fsm.State("DONE", () =>
            {
                m.Comb.Drive(InReady, 0);
                m.Comb.Drive(OutValid, 1);
                m.If(OutReady, () => fsm.Next = "IDLE");
            });
        });

        return m;
    }
}

/// <summary>
/// Arbitrated wrapper multiplexing <see cref="ClientCount"/> independent requesters onto
/// one shared <see cref="SharedIeee754Unit"/> via <see cref="RoundRobinArbiter"/> (<c>ALLOCATION limit=1</c>).
/// </summary>
public sealed class SharedFloatArbiter : Component
{
    public int ClientCount { get; }
    public string DomainName { get; }

    public RtlSignal ReqValid(int idx) => Port($"req_{idx}_valid");
    public RtlSignal ReqReady(int idx) => Port($"req_{idx}_ready");
    public RtlSignal ReqOp(int idx) => Port($"req_{idx}_op");
    public RtlSignal ReqA(int idx) => Port($"req_{idx}_a");
    public RtlSignal ReqB(int idx) => Port($"req_{idx}_b");
    public RtlSignal RespValid(int idx) => Port($"resp_{idx}_valid");
    public RtlSignal RespResult => Port("resp_result");

    public SharedFloatArbiter(int clientCount = 3, string domain = "sync", string? prefix = null)
        : base(BuildSignature(clientCount), prefix)
    {
        if (clientCount is < 2 or > 16)
            throw new ArgumentOutOfRangeException(nameof(clientCount), "ClientCount must be in 2..16.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("SharedFloatArbiter requires a clocked domain.", nameof(domain));
        ClientCount = clientCount;
        DomainName = domain;
    }

    private static Signature BuildSignature(int clientCount)
    {
        var members = new List<SignatureMember>();
        for (int i = 0; i < clientCount; i++)
        {
            members.Add(Signature.In($"req_{i}_valid", Shape.Bit));
            members.Add(Signature.Out($"req_{i}_ready", Shape.Bit));
            members.Add(Signature.In($"req_{i}_op", Shape.Unsigned(2)));
            members.Add(Signature.In($"req_{i}_a", Shape.Unsigned(32)));
            members.Add(Signature.In($"req_{i}_b", Shape.Unsigned(32)));
            members.Add(Signature.Out($"resp_{i}_valid", Shape.Bit));
        }
        members.Add(Signature.Out("resp_result", Shape.Unsigned(32)));
        return new Signature(members);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);
        int idxW = Shape.Range(ClientCount).Width;

        var arb = new RoundRobinArbiter(ClientCount, DomainName, "arb");
        var fpu = new SharedIeee754Unit(DomainName, "fpu");
        m.Submodules["arb"] = arb;
        m.Submodules["fpu"] = fpu;

        var ownerReg = RtlSignal.Unsigned(idxW, "active_owner");
        var busyReg = RtlSignal.Bit("fpu_busy");

        // Gate requests to arbiter only when FPU is idle and ready.
        var canDispatch = ~busyReg & fpu.InReady;
        var reqParts = Enumerable.Range(0, ClientCount)
            .Select(i => (Value)(ReqValid(i) & canDispatch))
            .ToArray();
        m.Comb.Drive(arb.Req, Value.Cat(reqParts));

        Value selOp = Const.Unsigned(0, 2);
        Value selA = Const.Unsigned(0, 32);
        Value selB = Const.Unsigned(0, 32);
        for (int i = 0; i < ClientCount; i++)
        {
            var g = arb.Grant[i];
            selOp = Value.Mux(g, ReqOp(i), selOp);
            selA = Value.Mux(g, ReqA(i), selA);
            selB = Value.Mux(g, ReqB(i), selB);
            m.Comb.Drive(ReqReady(i), g & fpu.InReady & canDispatch);
            m.Comb.Drive(RespValid(i), busyReg & fpu.OutValid & ownerReg.Eq(i));
        }

        m.Comb.Drive(fpu.InValid, canDispatch & arb.GrantValid);
        m.Comb.Drive(fpu.Op, selOp);
        m.Comb.Drive(fpu.A, selA);
        m.Comb.Drive(fpu.B, selB);
        m.Comb.Drive(fpu.OutReady, 1);
        m.Comb.Drive(RespResult, fpu.Result);

        m.If(~busyReg & canDispatch & arb.GrantValid, () =>
        {
            dom.Next(busyReg, 1);
            dom.Next(ownerReg, arb.GrantIndex);
        }).Elif(busyReg & fpu.OutValid, () =>
        {
            dom.Next(busyReg, 0);
        });

        return m;
    }
}
