// Machine-verified proof of SharpHDL gate-level AIG synthesis, ripple-carry bit-blasting,
// Tseitin CNF encoding, and SAT miter soundness (zero axioms / zero assumptions).
module GateNetlistAigSpec {

  function LitVar(l: nat): nat {
    l / 2
  }

  predicate LitInv(l: nat) {
    l % 2 == 1
  }

  const LitFalse: nat := 0
  const LitTrue: nat := 1

  function NotLit(l: nat): nat {
    if l % 2 == 0 then l + 1 else l - 1
  }

  predicate ValidEnv(env: seq<bool>) {
    |env| > 0 && env[0] == false
  }

  function EvalLit(l: nat, env: seq<bool>): bool
    requires LitVar(l) < |env|
  {
    var v := env[LitVar(l)];
    if LitInv(l) then !v else v
  }

  lemma NotLitInvolution(l: nat)
    ensures NotLit(NotLit(l)) == l
  {
    if l % 2 == 0 {
      assert (l + 1) % 2 == 1;
    } else {
      assert (l - 1) % 2 == 0;
    }
  }

  lemma EvalNotLit(l: nat, env: seq<bool>)
    requires LitVar(l) < |env|
    ensures LitVar(NotLit(l)) == LitVar(l)
    ensures EvalLit(NotLit(l), env) == !EvalLit(l, env)
  {
    if l % 2 == 0 {
      assert (l + 1) / 2 == l / 2;
      assert (l + 1) % 2 == 1;
    } else {
      assert (l - 1) / 2 == l / 2;
      assert (l - 1) % 2 == 0;
    }
  }

  datatype AndReduce =
    | Reduced(lit: nat)
    | Gate(left: nat, right: nat)

  function StrashAndNormalize(a: nat, b: nat): AndReduce {
    if a == LitFalse || b == LitFalse || a == NotLit(b) then
      Reduced(LitFalse)
    else if a == LitTrue then
      Reduced(b)
    else if b == LitTrue then
      Reduced(a)
    else if a == b then
      Reduced(a)
    else if a > b then
      Gate(b, a)
    else
      Gate(a, b)
  }

  lemma StrashAndSound(a: nat, b: nat, env: seq<bool>)
    requires ValidEnv(env)
    requires LitVar(a) < |env| && LitVar(b) < |env|
    ensures var r := StrashAndNormalize(a, b);
      (r.Reduced? ==> LitVar(r.lit) < |env| && EvalLit(r.lit, env) == (EvalLit(a, env) && EvalLit(b, env))) &&
      (r.Gate? ==> LitVar(r.left) < |env| && LitVar(r.right) < |env| &&
                   (EvalLit(r.left, env) && EvalLit(r.right, env)) == (EvalLit(a, env) && EvalLit(b, env)))
  {
    assert EvalLit(LitFalse, env) == false;
    assert EvalLit(LitTrue, env) == true;
    if a == NotLit(b) {
      EvalNotLit(b, env);
    }
  }

  function Pow2(k: nat): nat
    ensures Pow2(k) >= 1
    decreases k
  {
    if k == 0 then 1 else 2 * Pow2(k - 1)
  }

  // LSB-first bit-vector unsigned value matching AigLit[] ordering in SharpHDL GateNetlist.
  function BitsToNat(bits: seq<bool>): nat
    decreases |bits|
  {
    if |bits| == 0 then 0
    else (if bits[0] then 1 else 0) + 2 * BitsToNat(bits[1..])
  }

  lemma BitsToNatBound(bits: seq<bool>)
    ensures BitsToNat(bits) < Pow2(|bits|)
    decreases |bits|
  {
    if |bits| > 0 {
      BitsToNatBound(bits[1..]);
    }
  }

  function FullAdderSum(a: bool, b: bool, cin: bool): bool {
    (a != b) != cin
  }

  function FullAdderCarry(a: bool, b: bool, cin: bool): bool {
    (a && b) || (cin && (a != b))
  }

  lemma FullAdderSpec(a: bool, b: bool, cin: bool)
    ensures (if FullAdderSum(a, b, cin) then 1 else 0) +
            2 * (if FullAdderCarry(a, b, cin) then 1 else 0) ==
            (if a then 1 else 0) + (if b then 1 else 0) + (if cin then 1 else 0)
  {
  }

  function RippleAdd(a: seq<bool>, b: seq<bool>, cin: bool): (res: (seq<bool>, bool))
    requires |a| == |b|
    ensures |res.0| == |a|
    decreases |a|
  {
    if |a| == 0 then
      ([], cin)
    else
      var s0 := FullAdderSum(a[0], b[0], cin);
      var c1 := FullAdderCarry(a[0], b[0], cin);
      var (tail, cout) := RippleAdd(a[1..], b[1..], c1);
      ([s0] + tail, cout)
  }

  lemma RippleAddCorrect(a: seq<bool>, b: seq<bool>, cin: bool)
    requires |a| == |b|
    ensures var res := RippleAdd(a, b, cin);
      BitsToNat(res.0) + (if res.1 then Pow2(|a|) else 0) ==
      BitsToNat(a) + BitsToNat(b) + (if cin then 1 else 0)
    decreases |a|
  {
    if |a| == 0 {
      assert Pow2(0) == 1;
    } else {
      var s0 := FullAdderSum(a[0], b[0], cin);
      var c1 := FullAdderCarry(a[0], b[0], cin);
      FullAdderSpec(a[0], b[0], cin);
      RippleAddCorrect(a[1..], b[1..], c1);
      var tailRes := RippleAdd(a[1..], b[1..], c1);
      var fullSum := [s0] + tailRes.0;
      assert fullSum[0] == s0;
      assert fullSum[1..] == tailRes.0;
      assert BitsToNat(fullSum) == (if s0 then 1 else 0) + 2 * BitsToNat(tailRes.0);
      assert Pow2(|a|) == 2 * Pow2(|a| - 1);
    }
  }

  function BitNot(xs: seq<bool>): (res: seq<bool>)
    ensures |res| == |xs|
    decreases |xs|
  {
    if |xs| == 0 then []
    else [!xs[0]] + BitNot(xs[1..])
  }

  lemma BitNotSum(xs: seq<bool>)
    ensures BitsToNat(BitNot(xs)) + BitsToNat(xs) + 1 == Pow2(|xs|)
    decreases |xs|
  {
    if |xs| > 0 {
      BitNotSum(xs[1..]);
      var bn := BitNot(xs);
      assert bn[0] == !xs[0];
      assert bn[1..] == BitNot(xs[1..]);
    }
  }

  lemma MulMonoNonNeg(d: int, m: int)
    requires d >= 0 && m > 0
    ensures d * m >= 0
    decreases d
  {
    if d > 0 {
      MulMonoNonNeg(d - 1, m);
    }
  }

  lemma DivModUnique(z: int, q: int, r: int, mi: int)
    requires mi > 0 && 0 <= r < mi && z == q * mi + r
    ensures z / mi == q && z % mi == r
  {
    var q' := z / mi;
    var r' := z % mi;
    assert q' * mi + r' == q * mi + r;
    assert (q' - q) * mi == r - r';
    if q' > q {
      MulMonoNonNeg(q' - q - 1, mi);
      assert (q' - q) * mi == mi + (q' - q - 1) * mi >= mi;
    } else if q' < q {
      MulMonoNonNeg(q - q' - 1, mi);
      assert (q - q') * mi == mi + (q - q' - 1) * mi >= mi;
    }
  }

  lemma RippleSubModCorrect(a: seq<bool>, b: seq<bool>)
    requires |a| == |b|
    ensures var res := RippleAdd(a, BitNot(b), true);
      var m := Pow2(|a|) as int;
      BitsToNat(res.0) == ((BitsToNat(a) as int) - (BitsToNat(b) as int)) % m
  {
    var res := RippleAdd(a, BitNot(b), true);
    var m := Pow2(|a|) as int;
    RippleAddCorrect(a, BitNot(b), true);
    BitNotSum(b);
    BitsToNatBound(res.0);
    BitsToNatBound(a);
    BitsToNatBound(b);

    var va := BitsToNat(a) as int;
    var vb := BitsToNat(b) as int;
    var vr := BitsToNat(res.0) as int;
    assert vr + (if res.1 then m else 0) == va + m - vb;

    if va >= vb {
      assert vr + (if res.1 then m else 0) >= m;
      assert res.1;
      assert vr == va - vb;
      assert 0 <= vr < m;
      DivModUnique(va - vb, 0, vr, m);
    } else {
      assert va + m - vb < m;
      assert !res.1;
      assert vr == va - vb + m;
      assert 0 <= vr < m;
      assert (va - vb) == (-1) * m + vr;
      DivModUnique(va - vb, -1, vr, m);
    }
  }

  // Tseitin CNF clauses for c <=> (a & b): (~a | ~b | c) & (a | ~c) & (b | ~c)
  predicate TseitinAndSat(a: bool, b: bool, c: bool) {
    (!a || !b || c) && (a || !c) && (b || !c)
  }

  lemma TseitinAndEquisatisfiable(a: bool, b: bool, c: bool)
    ensures TseitinAndSat(a, b, c) <==> (c == (a && b))
  {
  }

  predicate MiterBit(r: bool, c: bool) {
    r != c
  }

  predicate MiterOr(rs: seq<bool>, cs: seq<bool>)
    requires |rs| == |cs|
  {
    exists i :: 0 <= i < |rs| && MiterBit(rs[i], cs[i])
  }

  lemma MiterUnsatIffEqual(rs: seq<bool>, cs: seq<bool>)
    requires |rs| == |cs|
    ensures (!MiterOr(rs, cs)) <==> (rs == cs)
  {
    if rs == cs {
      assert forall i :: 0 <= i < |rs| ==> rs[i] == cs[i];
    }
    if !MiterOr(rs, cs) {
      assert forall i :: 0 <= i < |rs| ==> rs[i] == cs[i];
      assert rs == cs;
    }
  }

  // Executable oracle methods compiled to C# via `dafny translate cs` for .NET boundary verification.

  method OracleEvalAig(
    numVars: nat,
    gateLefts: seq<nat>,
    gateRights: seq<nat>,
    gateVars: seq<nat>,
    initEnv: seq<bool>,
    outLit: nat
  ) returns (res: bool)
    requires numVars > 0
    requires |initEnv| == numVars
    requires !initEnv[0]
    requires |gateLefts| == |gateRights| && |gateRights| == |gateVars|
    requires forall i :: 0 <= i < |gateVars| ==>
      1 <= gateVars[i] < numVars &&
      LitVar(gateLefts[i]) < gateVars[i] &&
      LitVar(gateRights[i]) < gateVars[i]
    requires LitVar(outLit) < numVars
  {
    var env := new bool[numVars](i requires 0 <= i < numVars => initEnv[i]);
    var k := 0;
    while k < |gateVars|
      invariant 0 <= k <= |gateVars|
      invariant !env[0]
    {
      var gv := gateVars[k];
      var lLit := gateLefts[k];
      var rLit := gateRights[k];
      var lv := if LitInv(lLit) then !env[LitVar(lLit)] else env[LitVar(lLit)];
      var rv := if LitInv(rLit) then !env[LitVar(rLit)] else env[LitVar(rLit)];
      env[gv] := lv && rv;
      k := k + 1;
    }
    res := if LitInv(outLit) then !env[LitVar(outLit)] else env[LitVar(outLit)];
  }

  method OracleRippleAdd(a: seq<bool>, b: seq<bool>, cin: bool)
    returns (sum: seq<bool>, cout: bool)
    requires |a| == |b|
    ensures (sum, cout) == RippleAdd(a, b, cin)
    ensures BitsToNat(sum) + (if cout then Pow2(|a|) else 0) ==
            BitsToNat(a) + BitsToNat(b) + (if cin then 1 else 0)
  {
    var r := RippleAdd(a, b, cin);
    sum := r.0;
    cout := r.1;
    RippleAddCorrect(a, b, cin);
  }

  method OracleCheckTseitinAnd(a: bool, b: bool, c: bool) returns (ok: bool)
    ensures ok == (c == (a && b))
  {
    TseitinAndEquisatisfiable(a, b, c);
    ok := TseitinAndSat(a, b, c);
  }

  method OracleCheckMiter(rs: seq<bool>, cs: seq<bool>) returns (disagrees: bool)
    requires |rs| == |cs|
    ensures disagrees <==> MiterOr(rs, cs)
    ensures (!disagrees) <==> (rs == cs)
  {
    disagrees := false;
    var i := 0;
    while i < |rs|
      invariant 0 <= i <= |rs|
      invariant disagrees <==> (exists j :: 0 <= j < i && MiterBit(rs[j], cs[j]))
    {
      if rs[i] != cs[i] {
        disagrees := true;
      }
      i := i + 1;
    }
    MiterUnsatIffEqual(rs, cs);
  }
}
