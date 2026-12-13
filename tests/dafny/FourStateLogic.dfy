// Bounded Dafny verification of IEEE 1364 / IEEE 1800 4-state logic (0/1/X/Z),
// multi-driver bus resolution (wire / tri0 / tri1), tri-state buffers,
// controlling-value gate propagation, and 2-state subalgebra preservation.
// Zero axioms and zero unproved hypotheses.
module FourStateLogicSpec {

  datatype Logic4 = L0 | L1 | LX | LZ

  predicate IsTwoState(a: Logic4) {
    a == L0 || a == L1
  }

  function Encode(a: Logic4): int {
    match a
    case L0 => 0
    case L1 => 1
    case LX => 2
    case LZ => 3
  }

  function Decode(code: int): Logic4
    requires 0 <= code < 4
  {
    if code == 0 then L0
    else if code == 1 then L1
    else if code == 2 then LX
    else LZ
  }

  lemma DecodeEncodeRoundTrip(a: Logic4)
    ensures 0 <= Encode(a) < 4
    ensures Decode(Encode(a)) == a
  {
  }

  lemma EncodeDecodeRoundTrip(code: int)
    requires 0 <= code < 4
    ensures Encode(Decode(code)) == code
  {
  }

  // IEEE 1364 wire resolution across two 4-state drivers.
  function Resolve(a: Logic4, b: Logic4): Logic4 {
    match (a, b)
    case (LZ, _) => b
    case (_, LZ) => a
    case (L0, L0) => L0
    case (L1, L1) => L1
    case (_, _) => LX
  }

  function ResolveTri0(a: Logic4, b: Logic4): Logic4 {
    var r := Resolve(a, b);
    if r == LZ then L0 else r
  }

  function ResolveTri1(a: Logic4, b: Logic4): Logic4 {
    var r := Resolve(a, b);
    if r == LZ then L1 else r
  }

  function Not4(a: Logic4): Logic4 {
    match a
    case L0 => L1
    case L1 => L0
    case LX => LX
    case LZ => LX
  }

  function And4(a: Logic4, b: Logic4): Logic4 {
    if a == L0 || b == L0 then L0
    else if a == L1 && b == L1 then L1
    else LX
  }

  function Or4(a: Logic4, b: Logic4): Logic4 {
    if a == L1 || b == L1 then L1
    else if a == L0 && b == L0 then L0
    else LX
  }

  function Xor4(a: Logic4, b: Logic4): Logic4 {
    if IsTwoState(a) && IsTwoState(b) then
      (if a == b then L0 else L1)
    else
      LX
  }

  function Mux4(c: Logic4, t: Logic4, f: Logic4): Logic4 {
    if c == L1 then t
    else if c == L0 then f
    else if t == L1 && f == L1 then L1
    else if t == L0 && f == L0 then L0
    else LX
  }

  function TriBuf(en: Logic4, d: Logic4): Logic4 {
    if en == L1 then d
    else if en == L0 then LZ
    else LX
  }

  lemma ResolveCommutative(a: Logic4, b: Logic4)
    ensures Resolve(a, b) == Resolve(b, a)
  {
  }

  lemma ResolveAssociative(a: Logic4, b: Logic4, c: Logic4)
    ensures Resolve(Resolve(a, b), c) == Resolve(a, Resolve(b, c))
  {
  }

  lemma ResolveIdempotent(a: Logic4)
    ensures Resolve(a, a) == a
  {
  }

  lemma ResolveZIdentity(a: Logic4)
    ensures Resolve(a, LZ) == a
    ensures Resolve(LZ, a) == a
  {
  }

  lemma ResolveXAbsorbing(a: Logic4)
    ensures Resolve(a, LX) == LX
    ensures Resolve(LX, a) == LX
  {
  }

  lemma ResolveContentionIsX()
    ensures Resolve(L0, L1) == LX
    ensures Resolve(L1, L0) == LX
  {
  }

  lemma ResolveTri0Tri1EliminateZ(a: Logic4, b: Logic4)
    ensures ResolveTri0(a, b) != LZ
    ensures ResolveTri1(a, b) != LZ
    ensures ResolveTri0(LZ, LZ) == L0
    ensures ResolveTri1(LZ, LZ) == L1
  {
  }

  lemma And4ControllingZero(a: Logic4)
    ensures And4(L0, a) == L0
    ensures And4(a, L0) == L0
  {
  }

  lemma Or4ControllingOne(a: Logic4)
    ensures Or4(L1, a) == L1
    ensures Or4(a, L1) == L1
  {
  }

  lemma Mux4AgreeingBranches(c: Logic4)
    ensures Mux4(c, L0, L0) == L0
    ensures Mux4(c, L1, L1) == L1
  {
  }

  lemma TriBufSpec(en: Logic4, d: Logic4)
    ensures en == L1 ==> TriBuf(en, d) == d
    ensures en == L0 ==> TriBuf(en, d) == LZ
    ensures (en == LX || en == LZ) ==> TriBuf(en, d) == LX
  {
  }

  lemma TwoStateSubalgebraExact(a: Logic4, b: Logic4)
    requires IsTwoState(a) && IsTwoState(b)
    ensures IsTwoState(Not4(a))
    ensures IsTwoState(And4(a, b))
    ensures IsTwoState(Or4(a, b))
    ensures IsTwoState(Xor4(a, b))
    ensures Not4(And4(a, b)) == Or4(Not4(a), Not4(b))
    ensures Not4(Or4(a, b)) == And4(Not4(a), Not4(b))
    ensures IsTwoState(Mux4(a, b, Not4(b)))
    ensures a == b ==> Resolve(a, b) == a
    ensures a != b ==> Resolve(a, b) == LX
  {
  }

  // Executable integer-encoded C# oracles (0=L0, 1=L1, 2=LX, 3=LZ).
  function OracleResolve(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(Resolve(Decode(a), Decode(b)))
  }

  function OracleResolveTri0(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(ResolveTri0(Decode(a), Decode(b)))
  }

  function OracleResolveTri1(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(ResolveTri1(Decode(a), Decode(b)))
  }

  function OracleNot4(a: int): int
    requires 0 <= a < 4
  {
    Encode(Not4(Decode(a)))
  }

  function OracleAnd4(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(And4(Decode(a), Decode(b)))
  }

  function OracleOr4(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(Or4(Decode(a), Decode(b)))
  }

  function OracleXor4(a: int, b: int): int
    requires 0 <= a < 4 && 0 <= b < 4
  {
    Encode(Xor4(Decode(a), Decode(b)))
  }

  function OracleMux4(c: int, t: int, f: int): int
    requires 0 <= c < 4 && 0 <= t < 4 && 0 <= f < 4
  {
    Encode(Mux4(Decode(c), Decode(t), Decode(f)))
  }

  function OracleTriBuf(en: int, d: int): int
    requires 0 <= en < 4 && 0 <= d < 4
  {
    Encode(TriBuf(Decode(en), Decode(d)))
  }
}
