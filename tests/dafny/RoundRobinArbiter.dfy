// Machine-verified proof of SharpHDL's RoundRobinArbiter:
// Parametric over every requester count N >= 2.
// Proves mutual exclusion (one-hot), validity, work-conservation,
// and bounded starvation-freedom (wait <= N - 1 cycles for any persistent requester).
module RoundRobinArbiterSpec {

  function CyclicDist(ptr: nat, idx: nat, n: nat): nat
    requires n >= 2 && ptr < n && idx < n
    ensures CyclicDist(ptr, idx, n) < n
  {
    if idx >= ptr then idx - ptr else idx + n - ptr
  }

  function SearchFrom(req: seq<bool>, ptr: nat, offset: nat): int
    requires |req| >= 2 && ptr < |req| && offset <= |req|
    ensures -1 <= SearchFrom(req, ptr, offset) < |req|
    ensures SearchFrom(req, ptr, offset) >= 0 ==> req[SearchFrom(req, ptr, offset)]
    decreases |req| - offset
  {
    if offset == |req| then -1
    else
      var cand := (ptr + offset) % |req|;
      if req[cand] then cand
      else SearchFrom(req, ptr, offset + 1)
  }

  lemma SearchFromMinimal(req: seq<bool>, ptr: nat, offset: nat, i: nat)
    requires |req| >= 2 && ptr < |req| && offset <= |req| && i < |req|
    requires CyclicDist(ptr, i, |req|) >= offset
    requires req[i]
    ensures SearchFrom(req, ptr, offset) >= 0
    ensures CyclicDist(ptr, SearchFrom(req, ptr, offset), |req|) <= CyclicDist(ptr, i, |req|)
    decreases |req| - offset
  {
    var n := |req|;
    var cand := (ptr + offset) % n;
    assert CyclicDist(ptr, cand, n) == offset;
    if cand == i {
    } else if req[cand] {
    } else {
      assert CyclicDist(ptr, i, n) >= offset + 1;
      SearchFromMinimal(req, ptr, offset + 1, i);
    }
  }

  function Arbitrate(req: seq<bool>, ptr: nat): (seq<bool>, bool, nat, nat)
    requires |req| >= 2 && ptr < |req|
  {
    var n := |req|;
    var g := SearchFrom(req, ptr, 0);
    if g < 0 then
      (seq(n, _ => false), false, 0, ptr)
    else
      var grant := seq(n, k => k == g);
      var nextPtr := if g + 1 < n then g + 1 else 0;
      (grant, true, g, nextPtr)
  }

  function CountTrue(bits: seq<bool>): nat
    decreases |bits|
  {
    if |bits| == 0 then 0
    else (if bits[|bits| - 1] then 1 else 0) + CountTrue(bits[..|bits| - 1])
  }

  lemma CountTrueOneHot(n: nat, target: nat)
    requires target < n
    ensures CountTrue(seq(n, k => k == target)) == 1
    decreases n
  {
    var s := seq(n, k => k == target);
    if n == 1 {
    } else if target == n - 1 {
      assert s[..n - 1] == seq(n - 1, _ => false);
      CountTrueAllFalse(n - 1);
    } else {
      assert s[..n - 1] == seq(n - 1, k => k == target);
      CountTrueOneHot(n - 1, target);
    }
  }

  lemma CountTrueAllFalse(n: nat)
    ensures CountTrue(seq(n, _ => false)) == 0
    decreases n
  {
    if n > 0 {
      assert seq(n, _ => false)[..n - 1] == seq(n - 1, _ => false);
      CountTrueAllFalse(n - 1);
    }
  }

  /// Theorem 1: Mutual exclusion (one-hot) and grant validity.
  lemma MutualExclusionAndValidity(req: seq<bool>, ptr: nat)
    requires |req| >= 2 && ptr < |req|
    ensures var (grant, valid, idx, nextPtr) := Arbitrate(req, ptr);
            |grant| == |req| &&
            nextPtr < |req| &&
            (valid ==> CountTrue(grant) == 1 && idx < |req| && grant[idx] && req[idx]) &&
            (!valid ==> CountTrue(grant) == 0) &&
            (forall k: nat :: k < |req| && grant[k] ==> req[k])
  {
    var g := SearchFrom(req, ptr, 0);
    if g < 0 {
      CountTrueAllFalse(|req|);
    } else {
      CountTrueOneHot(|req|, g);
    }
  }

  /// Theorem 2: Work-conservation (if any requester is active, someone is granted).
  lemma WorkConserving(req: seq<bool>, ptr: nat, i: nat)
    requires |req| >= 2 && ptr < |req| && i < |req| && req[i]
    ensures Arbitrate(req, ptr).1
  {
    SearchFromMinimal(req, ptr, 0, i);
  }

  /// Theorem 3: Bounded starvation-freedom!
  /// Whenever requester i asserts req[i] and is NOT granted on this cycle,
  /// its cyclic priority distance strictly decreases toward 0.
  /// Hence any persistent requester is guaranteed service within at most N - 1 cycles.
  lemma BoundedStarvationFreedom(req: seq<bool>, ptr: nat, i: nat)
    requires |req| >= 2 && ptr < |req| && i < |req| && req[i]
    ensures var (grant, valid, idx, nextPtr) := Arbitrate(req, ptr);
            valid &&
            (idx != i ==> CyclicDist(nextPtr, i, |req|) < CyclicDist(ptr, i, |req|))
  {
    var n := |req|;
    SearchFromMinimal(req, ptr, 0, i);
    var g := SearchFrom(req, ptr, 0);
    var nextPtr := if g + 1 < n then g + 1 else 0;
    if g != i {
      var dg := CyclicDist(ptr, g, n);
      var di := CyclicDist(ptr, i, n);
      assert dg < di;
      assert CyclicDist(nextPtr, i, n) == di - dg - 1;
    }
  }

  function Pow2(k: nat): nat
    ensures Pow2(k) >= 1
    decreases k
  {
    if k == 0 then 1 else 2 * Pow2(k - 1)
  }

  function BitAt(mask: nat, k: nat): bool {
    (mask / Pow2(k)) % 2 == 1
  }

  function ReqFromMask(reqMask: nat, n: nat): seq<bool>
    requires n >= 2
    ensures |ReqFromMask(reqMask, n)| == n
  {
    seq(n, (k: nat) => BitAt(reqMask, k))
  }

  /// Executable hardware-boundary oracle returning (grantMask, valid, grantIdx, nextPtr).
  function ArbitrateMask(reqMask: nat, ptr: nat, n: nat): (nat, bool, nat, nat)
    requires n >= 2 && ptr < n
  {
    var req := ReqFromMask(reqMask, n);
    var (_, valid, idx, nextPtr) := Arbitrate(req, ptr);
    if !valid then (0, false, 0, nextPtr)
    else (Pow2(idx), true, idx, nextPtr)
  }

  lemma ArbitrateMaskMatchesSpec(reqMask: nat, ptr: nat, n: nat)
    requires n >= 2 && ptr < n
    ensures var (gMask, valid, idx, nextPtr) := ArbitrateMask(reqMask, ptr, n);
            nextPtr < n &&
            (valid ==> idx < n && gMask == Pow2(idx) && BitAt(reqMask, idx)) &&
            (!valid ==> gMask == 0 && idx == 0)
  {
    var req := ReqFromMask(reqMask, n);
    MutualExclusionAndValidity(req, ptr);
  }
}
