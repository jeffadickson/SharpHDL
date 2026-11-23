// Machine-verified Gray-coded AsyncFIFO hardware AST emitter and CDC safety proof.
// Parametric over every pointer width W >= 2 (FIFO depth N = 2^(W-1) >= 2).
module AsyncFifoSpec {

  // =========================================================================
  // 1. Elementary base-2 bit-vector arithmetic on natural numbers
  // =========================================================================

  function Pow2(k: nat): nat
    ensures Pow2(k) >= 1
  {
    if k == 0 then 1 else 2 * Pow2(k - 1)
  }

  function BitXor(a: nat, b: nat): nat
    decreases a + b
  {
    if a == 0 && b == 0 then 0
    else (if (a % 2) != (b % 2) then 1 else 0) + 2 * BitXor(a / 2, b / 2)
  }

  function PopCount(x: nat): nat
    decreases x
  {
    if x == 0 then 0 else (x % 2) + PopCount(x / 2)
  }

  lemma BitXorZeroRight(a: nat)
    ensures BitXor(a, 0) == a
  {
    if a > 0 { BitXorZeroRight(a / 2); }
  }

  lemma BitXorComm(a: nat, b: nat)
    ensures BitXor(a, b) == BitXor(b, a)
  {
    if a > 0 || b > 0 { BitXorComm(a / 2, b / 2); }
  }

  lemma BitXorSelf(a: nat)
    ensures BitXor(a, a) == 0
  {
    if a > 0 { BitXorSelf(a / 2); }
  }

  lemma BitXorAssoc(a: nat, b: nat, c: nat)
    ensures BitXor(BitXor(a, b), c) == BitXor(a, BitXor(b, c))
  {
    if a > 0 || b > 0 || c > 0 {
      BitXorAssoc(a / 2, b / 2, c / 2);
    }
  }

  lemma BitXorDiv2(a: nat, b: nat)
    ensures BitXor(a, b) / 2 == BitXor(a / 2, b / 2)
  {
  }

  lemma BitXorMod2(a: nat, b: nat)
    ensures BitXor(a, b) % 2 == (if (a % 2) != (b % 2) then 1 else 0)
  {
  }

  lemma BitXorBound(a: nat, b: nat, w: nat)
    requires a < Pow2(w) && b < Pow2(w)
    ensures BitXor(a, b) < Pow2(w)
    decreases w
  {
    if w > 0 {
      BitXorBound(a / 2, b / 2, w - 1);
    }
  }

  lemma PopCountPow2(k: nat)
    ensures PopCount(Pow2(k)) == 1
  {
    if k > 0 {
      PopCountPow2(k - 1);
    }
  }

  lemma ModSmall(a: nat, m: nat)
    requires m > 0 && a < m
    ensures a % m == a
  {
  }

  lemma ModWrapOnce(a: nat, m: nat)
    requires m > 0 && m <= a < 2 * m
    ensures a % m == a - m
  {
    assert a == 1 * m + (a - m);
  }

  lemma BitXorFlipTopBit(x: nat, w: nat)
    requires w >= 1 && x < Pow2(w)
    ensures BitXor(x, Pow2(w - 1)) == (if x < Pow2(w - 1) then x + Pow2(w - 1) else x - Pow2(w - 1))
    ensures BitXor(x, Pow2(w - 1)) == (x + Pow2(w - 1)) % Pow2(w)
    decreases w
  {
    var p := Pow2(w - 1);
    var m := Pow2(w);
    assert m == 2 * p;
    if w == 1 {
      // p == 1, m == 2, x in {0, 1}
    } else {
      var q := Pow2(w - 2);
      assert p == 2 * q;
      assert p % 2 == 0 && p / 2 == q;
      BitXorFlipTopBit(x / 2, w - 1);
      assert BitXor(x, p) == (x % 2) + 2 * BitXor(x / 2, q);
      if x < p {
        assert x / 2 < q;
        assert BitXor(x / 2, q) == x / 2 + q;
        assert BitXor(x, p) == x + p;
        ModSmall(x + p, m);
      } else {
        assert x / 2 >= q;
        assert BitXor(x / 2, q) == x / 2 - q;
        assert BitXor(x, p) == x - p;
        ModWrapOnce(x + p, m);
      }
    }
  }

  // =========================================================================
  // 2. Gray code bijection, unit-distance CDC safety, and Cummings full test
  // =========================================================================

  function BinToGray(p: nat): nat {
    BitXor(p, p / 2)
  }

  function GrayToBin(g: nat): nat
    decreases g
  {
    if g == 0 then 0 else BitXor(g, GrayToBin(g / 2))
  }

  lemma BinToGrayBound(p: nat, w: nat)
    requires p < Pow2(w)
    ensures BinToGray(p) < Pow2(w)
  {
    BitXorBound(p, p / 2, w);
  }

  lemma GrayToBinInverse(p: nat)
    ensures GrayToBin(BinToGray(p)) == p
    decreases p
  {
    if p == 0 {
    } else {
      var g := BinToGray(p);
      assert g / 2 == BinToGray(p / 2);
      assert g > 0 by {
        if g == 0 {
          // If BitXor(p, p/2) == 0 then p == p/2, impossible for p > 0.
          BitXorAssoc(p, p / 2, p / 2);
          BitXorSelf(p / 2);
          BitXorZeroRight(p);
          BitXorComm(0, p / 2);
          BitXorZeroRight(p / 2);
        }
      }
      GrayToBinInverse(p / 2);
      calc {
        GrayToBin(g);
        == BitXor(g, GrayToBin(g / 2));
        == BitXor(BitXor(p, p / 2), p / 2);
        == { BitXorAssoc(p, p / 2, p / 2); }
           BitXor(p, BitXor(p / 2, p / 2));
        == { BitXorSelf(p / 2); }
           BitXor(p, 0);
        == { BitXorZeroRight(p); }
           p;
      }
    }
  }

  lemma BinToGrayInjective(a: nat, b: nat)
    requires BinToGray(a) == BinToGray(b)
    ensures a == b
  {
    GrayToBinInverse(a);
    GrayToBinInverse(b);
  }

  lemma BinToGrayAllOnes(w: nat)
    requires w >= 1
    ensures BinToGray(Pow2(w) - 1) == Pow2(w - 1)
    decreases w
  {
    if w == 1 {
    } else {
      BinToGrayAllOnes(w - 1);
      var x := Pow2(w) - 1;
      assert x % 2 == 1;
      assert x / 2 == Pow2(w - 1) - 1;
      assert (x / 2) % 2 == 1;
      assert (x / 2) / 2 == Pow2(w - 2) - 1;
      assert BitXor(x, x / 2) == 0 + 2 * BitXor(x / 2, (x / 2) / 2);
    }
  }

  lemma BinToGrayStepNoWrap(p: nat)
    ensures PopCount(BitXor(BinToGray(p), BinToGray(p + 1))) == 1
    decreases p
  {
    if p % 2 == 0 {
      var q := p / 2;
      assert (p + 1) / 2 == q;
      assert BitXor(p, p + 1) == 1 by {
        BitXorSelf(q);
      }
      calc {
        BitXor(BinToGray(p), BinToGray(p + 1));
        == BitXor(BitXor(p, q), BitXor(p + 1, q));
        == { BitXorAssoc(p, q, BitXor(p + 1, q)); }
           BitXor(p, BitXor(q, BitXor(p + 1, q)));
        == { BitXorComm(p + 1, q); BitXorAssoc(q, q, p + 1); BitXorSelf(q); BitXorComm(0, p + 1); BitXorZeroRight(p + 1); }
           BitXor(p, p + 1);
        == 1;
      }
    } else {
      var q := p / 2;
      assert p == 2 * q + 1;
      assert p + 1 == 2 * (q + 1);
      assert (p + 1) / 2 == q + 1;
      var ga := BinToGray(p);
      var gb := BinToGray(p + 1);
      assert ga % 2 == (if 1 != q % 2 then 1 else 0);
      assert gb % 2 == (if 0 != (q + 1) % 2 then 1 else 0);
      assert ga % 2 == gb % 2;
      assert ga / 2 == BinToGray(q);
      assert gb / 2 == BinToGray(q + 1);
      assert BitXor(ga, gb) % 2 == 0;
      assert BitXor(ga, gb) / 2 == BitXor(BinToGray(q), BinToGray(q + 1));
      BinToGrayStepNoWrap(q);
    }
  }

  /// Theorem: Advancing any W-bit pointer modulo 2^W changes EXACTLY ONE bit in Gray code.
  lemma BinToGrayUnitDistance(w: nat, p: nat)
    requires w >= 2 && p < Pow2(w)
    ensures PopCount(BitXor(BinToGray(p), BinToGray((p + 1) % Pow2(w)))) == 1
  {
    var m := Pow2(w);
    if p + 1 < m {
      ModSmall(p + 1, m);
      BinToGrayStepNoWrap(p);
    } else {
      assert p == m - 1;
      ModWrapOnce(p + 1, m);
      assert (p + 1) % m == 0;
      BinToGrayAllOnes(w);
      assert BinToGray(0) == 0;
      BitXorZeroRight(Pow2(w - 1));
      PopCountPow2(w - 1);
    }
  }

  function TopTwoMask(w: nat): nat
    requires w >= 2
  {
    Pow2(w - 1) + Pow2(w - 2)
  }

  lemma TopTwoMaskIsXor(w: nat)
    requires w >= 2
    ensures BitXor(Pow2(w - 1), Pow2(w - 2)) == TopTwoMask(w)
    decreases w
  {
    if w == 2 {
    } else {
      TopTwoMaskIsXor(w - 1);
      assert Pow2(w - 1) == 2 * Pow2(w - 2);
      assert Pow2(w - 2) == 2 * Pow2(w - 3);
    }
  }

  function InvertTopTwo(w: nat, g: nat): nat
    requires w >= 2
  {
    BitXor(g, TopTwoMask(w))
  }

  lemma BinToGrayHalfWrap(w: nat, r: nat)
    requires w >= 2 && r < Pow2(w)
    ensures BinToGray((r + Pow2(w - 1)) % Pow2(w)) == InvertTopTwo(w, BinToGray(r))
  {
    var m := Pow2(w);
    var n := Pow2(w - 1);
    var q := Pow2(w - 2);
    var y := (r + n) % m;
    BitXorFlipTopBit(r, w);
    assert y == BitXor(r, n);
    assert n / 2 == q;
    assert y / 2 == BitXor(r / 2, q);
    TopTwoMaskIsXor(w);
    calc {
      BinToGray(y);
      == BitXor(BitXor(r, n), BitXor(r / 2, q));
      == { BitXorAssoc(r, n, BitXor(r / 2, q)); }
         BitXor(r, BitXor(n, BitXor(r / 2, q)));
      == { BitXorAssoc(n, r / 2, q); BitXorComm(n, r / 2); BitXorAssoc(r / 2, n, q); }
         BitXor(r, BitXor(r / 2, BitXor(n, q)));
      == { BitXorAssoc(r, r / 2, BitXor(n, q)); }
         BitXor(BitXor(r, r / 2), BitXor(n, q));
      == InvertTopTwo(w, BinToGray(r));
    }
  }

  // =========================================================================
  // 3. Verified Hardware AST Emitter (Option A: Dafny emits the RTL expressions)
  // =========================================================================

  datatype HwExpr =
    | Var(name: string)
    | Lit(val: nat)
    | Xor(left: HwExpr, right: HwExpr)
    | Shr1(src: HwExpr)
    | Eq(left: HwExpr, right: HwExpr)

  function EmitBinToGray(binVar: string): HwExpr {
    Xor(Var(binVar), Shr1(Var(binVar)))
  }

  function EmitEmptyExpr(rGrayVar: string, wGraySyncVar: string): HwExpr {
    Eq(Var(rGrayVar), Var(wGraySyncVar))
  }

  function EmitFullExpr(w: nat, wGrayVar: string, rGraySyncVar: string): HwExpr
    requires w >= 2
  {
    Eq(Var(wGrayVar), Xor(Var(rGraySyncVar), Lit(TopTwoMask(w))))
  }

  function EvalHw(e: HwExpr, env: map<string, nat>): nat
    decreases e
  {
    match e
    case Var(name) => if name in env then env[name] else 0
    case Lit(v) => v
    case Xor(a, b) => BitXor(EvalHw(a, env), EvalHw(b, env))
    case Shr1(s) => EvalHw(s, env) / 2
    case Eq(a, b) => if EvalHw(a, env) == EvalHw(b, env) then 1 else 0
  }

  function Dist(a: nat, b: nat, m: nat): nat
    requires m > 0 && a < m && b < m
    ensures Dist(a, b, m) < m
  {
    if b >= a then b - a else b + m - a
  }

  lemma DistIsMod(a: nat, b: nat, m: nat)
    requires m > 0 && a < m && b < m
    ensures Dist(a, b, m) == (b + m - a) % m
  {
    if b >= a {
      ModWrapOnce(b + m - a, m);
    } else {
      ModSmall(b + m - a, m);
    }
  }

  function StepMod(p: nat, m: nat): nat
    requires m > 0 && p < m
    ensures StepMod(p, m) < m
  {
    if p + 1 < m then p + 1 else 0
  }

  function SlotOf(p: nat, n: nat): nat
    requires n > 0 && p < 2 * n
    ensures SlotOf(p, n) < n
  {
    if p < n then p else p - n
  }

  function SlotOffset(p: nat, i: nat, n: nat): nat
    requires n > 0 && p < 2 * n && i <= n
    ensures SlotOffset(p, i, n) < n
  {
    var s := SlotOf(p, n) + i;
    if s < n then s else if s < 2 * n then s - n else s - 2 * n
  }

  /// Theorem: The emitted Gray-code AST equals BinToGray.
  lemma EmitBinToGrayCorrect(binVar: string, p: nat)
    ensures EvalHw(EmitBinToGray(binVar), map[binVar := p]) == BinToGray(p)
  {
  }

  /// Theorem: The emitted Empty AST is 1 iff r == wSync.
  lemma EmitEmptyCorrect(w: nat, r: nat, wSync: nat)
    requires w >= 2 && r < Pow2(w) && wSync < Pow2(w)
    ensures (EvalHw(EmitEmptyExpr("r_gray", "w_gray_sync"),
                    map["r_gray" := BinToGray(r), "w_gray_sync" := BinToGray(wSync)]) == 1)
            <==> (r == wSync)
  {
    if BinToGray(r) == BinToGray(wSync) {
      BinToGrayInjective(r, wSync);
    }
  }

  /// Theorem: The emitted Cummings Full AST is 1 iff Dist(rPtrSync, wPtr, 2^W) == 2^(W-1).
  lemma EmitFullCorrect(w: nat, wPtr: nat, rPtrSync: nat)
    requires w >= 2 && wPtr < Pow2(w) && rPtrSync < Pow2(w)
    ensures (EvalHw(EmitFullExpr(w, "w_gray", "r_gray_sync"),
                    map["w_gray" := BinToGray(wPtr), "r_gray_sync" := BinToGray(rPtrSync)]) == 1)
            <==> (Dist(rPtrSync, wPtr, Pow2(w)) == Pow2(w - 1))
  {
    var m := Pow2(w);
    var n := Pow2(w - 1);
    assert m == 2 * n;
    var env := map["w_gray" := BinToGray(wPtr), "r_gray_sync" := BinToGray(rPtrSync)];
    var rhs := Xor(Var("r_gray_sync"), Lit(TopTwoMask(w)));
    assert EvalHw(Var("w_gray"), env) == BinToGray(wPtr);
    assert EvalHw(rhs, env) == InvertTopTwo(w, BinToGray(rPtrSync));
    var fullTarget := if rPtrSync < n then rPtrSync + n else rPtrSync - n;
    if rPtrSync < n { ModSmall(rPtrSync + n, m); } else { ModWrapOnce(rPtrSync + n, m); }
    assert fullTarget == (rPtrSync + n) % m;
    BinToGrayHalfWrap(w, rPtrSync);
    assert InvertTopTwo(w, BinToGray(rPtrSync)) == BinToGray(fullTarget);
    if BinToGray(wPtr) == BinToGray(fullTarget) {
      BinToGrayInjective(wPtr, fullTarget);
    }
    assert (wPtr == fullTarget) <==> (Dist(rPtrSync, wPtr, m) == n);
  }

  // =========================================================================
  // 4. Verified AsyncFIFO CDC Model & Abstract Queue Refinement (Option B)
  // =========================================================================

  datatype AsyncFifoState = AsyncFifoState(
    ptrWidth: nat,
    wPtr: nat,
    rPtr: nat,
    wPtrSync: nat,
    rPtrSync: nat,
    mem: seq<nat>,
    queue: seq<nat>
  )

  predicate ValidFifo(s: AsyncFifoState) {
    s.ptrWidth >= 2 &&
    var m := Pow2(s.ptrWidth);
    var n := Pow2(s.ptrWidth - 1);
    m == 2 * n &&
    s.wPtr < m &&
    s.rPtr < m &&
    s.wPtrSync < m &&
    s.rPtrSync < m &&
    |s.mem| == n &&
    // Live occupancy is within [0, N].
    Dist(s.rPtr, s.wPtr, m) <= n &&
    // Synchronized read pointer lags behind live read pointer without lapping wPtr.
    Dist(s.rPtrSync, s.rPtr, m) + Dist(s.rPtr, s.wPtr, m) <= n &&
    Dist(s.rPtrSync, s.wPtr, m) == Dist(s.rPtrSync, s.rPtr, m) + Dist(s.rPtr, s.wPtr, m) &&
    // Synchronized write pointer lags behind live write pointer, ahead of or equal to rPtr.
    Dist(s.rPtr, s.wPtr, m) == Dist(s.rPtr, s.wPtrSync, m) + Dist(s.wPtrSync, s.wPtr, m) &&
    // Exact circular-buffer refinement against the abstract mathematical queue!
    |s.queue| == Dist(s.rPtr, s.wPtr, m) &&
    (forall i: nat :: i < |s.queue| ==> s.mem[SlotOffset(s.rPtr, i, n)] == s.queue[i])
  }

  function InitFifo(ptrWidth: nat): AsyncFifoState
    requires ptrWidth >= 2
    ensures ValidFifo(InitFifo(ptrWidth))
  {
    var n := Pow2(ptrWidth - 1);
    AsyncFifoState(ptrWidth, 0, 0, 0, 0, seq(n, _ => 0), [])
  }

  function IsFull(s: AsyncFifoState): bool
    requires ValidFifo(s)
  {
    EvalHw(EmitFullExpr(s.ptrWidth, "w_gray", "r_gray_sync"),
           map["w_gray" := BinToGray(s.wPtr), "r_gray_sync" := BinToGray(s.rPtrSync)]) == 1
  }

  function IsEmpty(s: AsyncFifoState): bool
    requires ValidFifo(s)
  {
    EvalHw(EmitEmptyExpr("r_gray", "w_gray_sync"),
           map["r_gray" := BinToGray(s.rPtr), "w_gray_sync" := BinToGray(s.wPtrSync)]) == 1
  }

  /// Theorem: Write domain NEVER overflows even when rPtrSync is stale!
  function WriteStep(s: AsyncFifoState, we: bool, data: nat): AsyncFifoState
    requires ValidFifo(s)
    ensures ValidFifo(WriteStep(s, we, data))
    ensures (!we || IsFull(s)) ==> WriteStep(s, we, data).queue == s.queue
    ensures (we && !IsFull(s)) ==> WriteStep(s, we, data).queue == s.queue + [data]
  {
    EmitFullCorrect(s.ptrWidth, s.wPtr, s.rPtrSync);
    if !we || IsFull(s) then s
    else
      var m := Pow2(s.ptrWidth);
      var n := Pow2(s.ptrWidth - 1);
      var wAddr := SlotOf(s.wPtr, n);
      var nextW := StepMod(s.wPtr, m);
      var newMem := s.mem[wAddr := data];
      assert Dist(s.rPtrSync, s.wPtr, m) < n;
      assert Dist(s.rPtr, s.wPtr, m) < n;
      assert SlotOffset(s.rPtr, |s.queue|, n) == wAddr;
      assert forall i: nat :: i < |s.queue| ==> newMem[SlotOffset(s.rPtr, i, n)] == s.queue[i] by {
        forall i: nat | i < |s.queue|
          ensures newMem[SlotOffset(s.rPtr, i, n)] == s.queue[i]
        {
          assert SlotOffset(s.rPtr, i, n) != wAddr;
        }
      }
      s.(wPtr := nextW, mem := newMem, queue := s.queue + [data])
  }

  /// Theorem: Read domain NEVER underflows and ALWAYS returns queue[0] even when wPtrSync is stale!
  function ReadStep(s: AsyncFifoState, re: bool): (AsyncFifoState, nat)
    requires ValidFifo(s)
    ensures ValidFifo(ReadStep(s, re).0)
    ensures (!re || IsEmpty(s)) ==> ReadStep(s, re).0.queue == s.queue
    ensures (re && !IsEmpty(s)) ==> |s.queue| >= 1 && ReadStep(s, re).1 == s.queue[0] && ReadStep(s, re).0.queue == s.queue[1..]
  {
    EmitEmptyCorrect(s.ptrWidth, s.rPtr, s.wPtrSync);
    var m := Pow2(s.ptrWidth);
    var n := Pow2(s.ptrWidth - 1);
    var rAddr := SlotOf(s.rPtr, n);
    var rData := s.mem[rAddr];
    if !re || IsEmpty(s) then (s, rData)
    else
      assert Dist(s.rPtr, s.wPtrSync, m) >= 1;
      assert Dist(s.rPtr, s.wPtr, m) >= 1;
      assert SlotOffset(s.rPtr, 0, n) == rAddr;
      assert rData == s.queue[0];
      var nextR := StepMod(s.rPtr, m);
      var nextS := s.(rPtr := nextR, queue := s.queue[1..]);
      assert forall i: nat :: i < |nextS.queue| ==> nextS.mem[SlotOffset(nextR, i, n)] == nextS.queue[i] by {
        forall i: nat | i < |nextS.queue|
          ensures nextS.mem[SlotOffset(nextR, i, n)] == nextS.queue[i]
        {
          assert SlotOffset(nextR, i, n) == SlotOffset(s.rPtr, i + 1, n);
        }
      }
      (nextS, rData)
  }

  /// Theorem: Advancing the read-pointer CDC synchronizer preserves ValidFifo.
  function AdvanceRSyncStep(s: AsyncFifoState, newRSync: nat): AsyncFifoState
    requires ValidFifo(s)
    requires newRSync < Pow2(s.ptrWidth)
    requires var m := Pow2(s.ptrWidth);
             Dist(s.rPtrSync, newRSync, m) + Dist(newRSync, s.rPtr, m) == Dist(s.rPtrSync, s.rPtr, m)
    ensures ValidFifo(AdvanceRSyncStep(s, newRSync))
    ensures AdvanceRSyncStep(s, newRSync).queue == s.queue
  {
    s.(rPtrSync := newRSync)
  }

  /// Theorem: Advancing the write-pointer CDC synchronizer preserves ValidFifo.
  function AdvanceWSyncStep(s: AsyncFifoState, newWSync: nat): AsyncFifoState
    requires ValidFifo(s)
    requires newWSync < Pow2(s.ptrWidth)
    requires var m := Pow2(s.ptrWidth);
             Dist(s.wPtrSync, newWSync, m) + Dist(newWSync, s.wPtr, m) == Dist(s.wPtrSync, s.wPtr, m)
    ensures ValidFifo(AdvanceWSyncStep(s, newWSync))
    ensures AdvanceWSyncStep(s, newWSync).queue == s.queue
  {
    s.(wPtrSync := newWSync)
  }
}
