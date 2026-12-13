// Machine-verified proof of SharpHDL.HLS scheduling & expression optimization invariants:
//   1. Balanced associative modular addition tree equals left-to-right modular fold (0 assumptions).
//   2. Balanced tree depth satisfies 2^BalancedDepth(n) >= n (logarithmic depth bound).
//   3. Recurrence reassociation (moving loop-carried accumulator to outer add) preserves modular semantics.
//   4. Executable modulo schedule validator exported to C# and cross-checked with ModuloLoopScheduler.
module SchedulingInvariantsSpec {

  function Max2(a: nat, b: nat): nat {
    if a >= b then a else b
  }

  function Pow2(k: nat): nat
    ensures Pow2(k) >= 1
    decreases k
  {
    if k == 0 then 1 else 2 * Pow2(k - 1)
  }

  function ModM(x: int, modulus: nat): int
    requires modulus > 0
  {
    x % (modulus as int)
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

  lemma ModAddCongruence(a: int, b: int, m: nat)
    requires m > 0
    ensures ModM(ModM(a, m) + b, m) == ModM(a + b, m)
    ensures ModM(a + ModM(b, m), m) == ModM(a + b, m)
    ensures ModM(ModM(a, m) + ModM(b, m), m) == ModM(a + b, m)
  {
    var mi := m as int;
    var qa := a / mi;
    var ra := a % mi;
    var qb := b / mi;
    var rb := b % mi;
    var rSum := ra + rb;
    if rSum < mi {
      assert (a + b) == (qa + qb) * mi + rSum;
      DivModUnique(a + b, qa + qb, rSum, mi);
      assert (ra + b) == qb * mi + rSum;
      DivModUnique(ra + b, qb, rSum, mi);
      assert (a + rb) == qa * mi + rSum;
      DivModUnique(a + rb, qa, rSum, mi);
      DivModUnique(ra + rb, 0, rSum, mi);
    } else {
      var rMod := rSum - mi;
      assert (a + b) == (qa + qb + 1) * mi + rMod;
      DivModUnique(a + b, qa + qb + 1, rMod, mi);
      assert (ra + b) == (qb + 1) * mi + rMod;
      DivModUnique(ra + b, qb + 1, rMod, mi);
      assert (a + rb) == (qa + 1) * mi + rMod;
      DivModUnique(a + rb, qa + 1, rMod, mi);
      DivModUnique(ra + rb, 1, rMod, mi);
    }
  }

  function FoldLeftMod(xs: seq<int>, modulus: nat): int
    requires |xs| >= 1 && modulus > 0
    decreases |xs|
  {
    if |xs| == 1 then ModM(xs[0], modulus)
    else ModM(FoldLeftMod(xs[..|xs| - 1], modulus) + xs[|xs| - 1], modulus)
  }

  function FoldBalancedMod(xs: seq<int>, modulus: nat): int
    requires |xs| >= 1 && modulus > 0
    decreases |xs|
  {
    if |xs| == 1 then
      ModM(xs[0], modulus)
    else
      var mid := |xs| / 2;
      ModM(FoldBalancedMod(xs[..mid], modulus) + FoldBalancedMod(xs[mid..], modulus), modulus)
  }

  function BalancedDepth(n: nat): nat
    decreases n
  {
    if n <= 1 then 0
    else
      var mid := n / 2;
      1 + Max2(BalancedDepth(mid), BalancedDepth(n - mid))
  }

  lemma BalancedDepthExponentialBound(n: nat)
    requires n >= 1
    ensures Pow2(BalancedDepth(n)) >= n
    decreases n
  {
    if n > 1 {
      var mid := n / 2;
      BalancedDepthExponentialBound(mid);
      BalancedDepthExponentialBound(n - mid);
      var d := BalancedDepth(n);
      assert d >= 1 + BalancedDepth(mid) && d >= 1 + BalancedDepth(n - mid);
      LemmaPow2Mono(BalancedDepth(mid), d - 1);
      LemmaPow2Mono(BalancedDepth(n - mid), d - 1);
    }
  }

  lemma LemmaPow2Mono(a: nat, b: nat)
    requires a <= b
    ensures Pow2(a) <= Pow2(b)
    decreases b - a
  {
    if a < b {
      LemmaPow2Mono(a, b - 1);
    }
  }

  lemma FoldLeftConcat(a: seq<int>, b: seq<int>, modulus: nat)
    requires |a| >= 1 && |b| >= 1 && modulus > 0
    ensures FoldLeftMod(a + b, modulus) == ModM(FoldLeftMod(a, modulus) + FoldLeftMod(b, modulus), modulus)
    decreases |b|
  {
    if |b| == 1 {
      assert (a + b)[..|a + b| - 1] == a;
      assert (a + b)[|a + b| - 1] == b[0];
      ModAddCongruence(FoldLeftMod(a, modulus), b[0], modulus);
    } else {
      var bInit := b[..|b| - 1];
      var last := b[|b| - 1];
      assert (a + b) == (a + bInit) + [last];
      assert (a + b)[..|a + b| - 1] == a + bInit;
      assert (a + b)[|a + b| - 1] == last;
      FoldLeftConcat(a, bInit, modulus);
      var fa := FoldLeftMod(a, modulus);
      var fbi := FoldLeftMod(bInit, modulus);
      assert FoldLeftMod(a + b, modulus) == ModM(ModM(fa + fbi, modulus) + last, modulus);
      ModAddCongruence(fa + fbi, last, modulus);
      ModAddCongruence(fa, fbi + last, modulus);
      ModAddCongruence(fbi, last, modulus);
    }
  }

  /// Theorem 1: Balanced associative binary tree equals sequential left-to-right fold modulo 2^W.
  lemma BalancedFoldEqualsLeftFold(xs: seq<int>, modulus: nat)
    requires |xs| >= 1 && modulus > 0
    ensures FoldBalancedMod(xs, modulus) == FoldLeftMod(xs, modulus)
    decreases |xs|
  {
    if |xs| > 1 {
      var mid := |xs| / 2;
      var left := xs[..mid];
      var right := xs[mid..];
      assert xs == left + right;
      BalancedFoldEqualsLeftFold(left, modulus);
      BalancedFoldEqualsLeftFold(right, modulus);
      FoldLeftConcat(left, right, modulus);
    }
  }

  /// Theorem 2: Reassociating a recurrence accumulator `acc` to the outer/last add preserves exact modular value.
  lemma ReductionReassociationEquivalence(acc: int, terms: seq<int>, modulus: nat)
    requires |terms| >= 1 && modulus > 0
    ensures FoldLeftMod([acc] + terms, modulus) == ModM(ModM(acc, modulus) + FoldBalancedMod(terms, modulus), modulus)
  {
    FoldLeftConcat([acc], terms, modulus);
    BalancedFoldEqualsLeftFold(terms, modulus);
    ModAddCongruence(acc, FoldLeftMod(terms, modulus), modulus);
  }

  // --- Modulo Loop Schedule Verification ---

  function CountUsesInSlot(opResources: seq<int>, schedule: seq<nat>, ii: nat, slot: nat, res: nat, idx: nat): nat
    requires ii >= 1 && |opResources| == |schedule| && idx <= |opResources|
    decreases |opResources| - idx
  {
    if idx == |opResources| then 0
    else
      var here := if opResources[idx] == (res as int) && (schedule[idx] % ii) == slot then 1 else 0;
      here + CountUsesInSlot(opResources, schedule, ii, slot, res, idx + 1)
  }

  predicate ValidModuloSchedule(
    opCount: nat,
    ii: nat,
    latencies: seq<nat>,
    srcOps: seq<nat>,
    dstOps: seq<nat>,
    distances: seq<nat>,
    opResources: seq<int>,
    capacities: seq<nat>,
    schedule: seq<nat>
  ) {
    ii >= 1 &&
    |latencies| == opCount &&
    |opResources| == opCount &&
    |schedule| == opCount &&
    |srcOps| == |dstOps| &&
    |srcOps| == |distances| &&
    (forall i :: 0 <= i < opCount ==> latencies[i] >= 1) &&
    (forall i :: 0 <= i < opCount ==> -1 <= opResources[i] < |capacities|) &&
    (forall r :: 0 <= r < |capacities| ==> capacities[r] >= 1) &&
    (forall e :: 0 <= e < |srcOps| ==>
      srcOps[e] < opCount && dstOps[e] < opCount &&
      (schedule[dstOps[e]] as int) - (schedule[srcOps[e]] as int) >= (latencies[srcOps[e]] as int) - (distances[e] as int) * (ii as int)) &&
    (forall slot: nat, r: nat :: slot < ii && r < |capacities| ==>
      CountUsesInSlot(opResources, schedule, ii, slot, r, 0) <= capacities[r])
  }

  method VerifyModuloSchedule(
    opCount: nat,
    ii: nat,
    latencies: seq<nat>,
    srcOps: seq<nat>,
    dstOps: seq<nat>,
    distances: seq<nat>,
    opResources: seq<int>,
    capacities: seq<nat>,
    schedule: seq<nat>
  ) returns (ok: bool)
    ensures ok <==> ValidModuloSchedule(opCount, ii, latencies, srcOps, dstOps, distances, opResources, capacities, schedule)
  {
    if ii < 1 || |latencies| != opCount || |opResources| != opCount || |schedule| != opCount ||
       |srcOps| != |dstOps| || |srcOps| != |distances| {
      return false;
    }

    var i := 0;
    while i < opCount
      invariant 0 <= i <= opCount
      invariant forall k :: 0 <= k < i ==> latencies[k] >= 1 && -1 <= opResources[k] < |capacities|
    {
      if latencies[i] < 1 || opResources[i] < -1 || opResources[i] >= |capacities| {
        return false;
      }
      i := i + 1;
    }

    var r := 0;
    while r < |capacities|
      invariant 0 <= r <= |capacities|
      invariant forall k :: 0 <= k < r ==> capacities[k] >= 1
    {
      if capacities[r] < 1 {
        return false;
      }
      r := r + 1;
    }

    var e := 0;
    while e < |srcOps|
      invariant 0 <= e <= |srcOps|
      invariant forall k :: 0 <= k < e ==>
        srcOps[k] < opCount && dstOps[k] < opCount &&
        (schedule[dstOps[k]] as int) - (schedule[srcOps[k]] as int) >= (latencies[srcOps[k]] as int) - (distances[k] as int) * (ii as int)
    {
      if srcOps[e] >= opCount || dstOps[e] >= opCount {
        return false;
      }
      var lhs := (schedule[dstOps[e]] as int) - (schedule[srcOps[e]] as int);
      var rhs := (latencies[srcOps[e]] as int) - (distances[e] as int) * (ii as int);
      if lhs < rhs {
        return false;
      }
      e := e + 1;
    }

    var slot := 0;
    while slot < ii
      invariant 0 <= slot <= ii
      invariant forall s0: nat, r0: nat :: s0 < slot && r0 < |capacities| ==>
        CountUsesInSlot(opResources, schedule, ii, s0, r0, 0) <= capacities[r0]
    {
      var res := 0;
      while res < |capacities|
        invariant 0 <= res <= |capacities|
        invariant forall s0: nat, r0: nat :: s0 < slot && r0 < |capacities| ==>
          CountUsesInSlot(opResources, schedule, ii, s0, r0, 0) <= capacities[r0]
        invariant forall r0: nat :: r0 < res ==>
          CountUsesInSlot(opResources, schedule, ii, slot, r0, 0) <= capacities[r0]
      {
        if CountUsesInSlot(opResources, schedule, ii, slot, res, 0) > capacities[res] {
          return false;
        }
        res := res + 1;
      }
      slot := slot + 1;
    }

    return true;
  }

  /// Executable balanced-reduction oracle exported to C#.
  method EvalReassociatedReduction(acc: int, terms: seq<int>, modulus: nat) returns (res: int)
    requires |terms| >= 1 && modulus > 0
    ensures res == FoldLeftMod([acc] + terms, modulus)
  {
    ReductionReassociationEquivalence(acc, terms, modulus);
    res := ModM(ModM(acc, modulus) + FoldBalancedMod(terms, modulus), modulus);
  }
}
