// Machine-verified proof of SharpHDL's AXI4 4 KiB page-boundary burst splitter
// and write-combining / read-prefetch / snoop-coherent coalescer (DMA01 / DMA02).
module Axi4BurstMasterSpec {

  const PAGE_BYTES: nat := 4096

  predicate ValidBeatBytes(b: nat) {
    b == 1 || b == 2 || b == 4 || b == 8 || b == 16 || b == 32 || b == 64
  }

  lemma PageDivisibleByBeatBytes(b: nat)
    requires ValidBeatBytes(b)
    ensures PAGE_BYTES % b == 0
  {
  }

  function ComputeBurstBeats(byteAddr: nat, remainingBeats: nat, maxBurstLen: nat, bytesPerBeat: nat): nat
    requires remainingBeats >= 1
    requires 1 <= maxBurstLen <= 256
    requires ValidBeatBytes(bytesPerBeat)
    requires byteAddr % bytesPerBeat == 0
  {
    var offsetInPage := byteAddr % PAGE_BYTES;
    var bytesToPageEnd := PAGE_BYTES - offsetInPage;
    var beatsToPageEnd := bytesToPageEnd / bytesPerBeat;
    var cap := if maxBurstLen <= beatsToPageEnd then maxBurstLen else beatsToPageEnd;
    if remainingBeats <= cap then remainingBeats else cap
  }

  /// Theorem 1: ComputeBurstBeats always stays strictly within a single 4 KiB page,
  /// returns at least 1 beat, respects maxBurstLen and the 256-beat AXI4 INCR limit,
  /// and is maximal subject to those bounds.
  lemma BurstNeverCrosses4KiB(byteAddr: nat, remainingBeats: nat, maxBurstLen: nat, bytesPerBeat: nat)
    requires remainingBeats >= 1
    requires 1 <= maxBurstLen <= 256
    requires ValidBeatBytes(bytesPerBeat)
    requires byteAddr % bytesPerBeat == 0
    ensures var beats := ComputeBurstBeats(byteAddr, remainingBeats, maxBurstLen, bytesPerBeat);
            1 <= beats <= remainingBeats &&
            beats <= maxBurstLen &&
            beats <= 256 &&
            (byteAddr + beats * bytesPerBeat - 1) / PAGE_BYTES == byteAddr / PAGE_BYTES &&
            (beats == remainingBeats || beats == maxBurstLen ||
             (byteAddr + (beats + 1) * bytesPerBeat - 1) / PAGE_BYTES > byteAddr / PAGE_BYTES)
  {
    PageDivisibleByBeatBytes(bytesPerBeat);
    var offsetInPage := byteAddr % PAGE_BYTES;
    var pageIdx := byteAddr / PAGE_BYTES;
    assert byteAddr == pageIdx * PAGE_BYTES + offsetInPage;
    assert (pageIdx * PAGE_BYTES) % bytesPerBeat == 0;
    assert offsetInPage % bytesPerBeat == 0;

    var bytesToPageEnd := PAGE_BYTES - offsetInPage;
    assert bytesToPageEnd >= bytesPerBeat;
    assert bytesToPageEnd % bytesPerBeat == 0;
    var beatsToPageEnd := bytesToPageEnd / bytesPerBeat;
    assert beatsToPageEnd >= 1;
    assert beatsToPageEnd * bytesPerBeat == bytesToPageEnd;

    var beats := ComputeBurstBeats(byteAddr, remainingBeats, maxBurstLen, bytesPerBeat);
    assert beats <= beatsToPageEnd;
    assert beats * bytesPerBeat <= bytesToPageEnd;
    assert 0 <= offsetInPage + beats * bytesPerBeat - 1 < PAGE_BYTES;
    assert byteAddr + beats * bytesPerBeat - 1 == pageIdx * PAGE_BYTES + (offsetInPage + beats * bytesPerBeat - 1);

    if beats < remainingBeats && beats < maxBurstLen {
      assert beats == beatsToPageEnd;
      assert offsetInPage + (beats + 1) * bytesPerBeat - 1 >= PAGE_BYTES;
      assert byteAddr + (beats + 1) * bytesPerBeat - 1 >= (pageIdx + 1) * PAGE_BYTES;
    }
  }

  /// Executable boundary method exported to C# for cross-checking Axi4BurstSplitter.
  method VerifyBurstSplit(byteAddr: nat, remainingBeats: nat, maxBurstLen: nat, bytesPerBeat: nat) returns (beats: nat)
    requires remainingBeats >= 1
    requires 1 <= maxBurstLen <= 256
    requires ValidBeatBytes(bytesPerBeat)
    requires byteAddr % bytesPerBeat == 0
    ensures beats == ComputeBurstBeats(byteAddr, remainingBeats, maxBurstLen, bytesPerBeat)
    ensures 1 <= beats <= remainingBeats && beats <= maxBurstLen
    ensures (byteAddr + beats * bytesPerBeat - 1) / PAGE_BYTES == byteAddr / PAGE_BYTES
  {
    BurstNeverCrosses4KiB(byteAddr, remainingBeats, maxBurstLen, bytesPerBeat);
    beats := ComputeBurstBeats(byteAddr, remainingBeats, maxBurstLen, bytesPerBeat);
  }

  // --- Write-Combining / Read-Prefetch / Snoop-Coherent Buffer Model ---

  function ReadWordMap(m: map<nat, nat>, wordAddr: nat): nat {
    if wordAddr in m then m[wordAddr] else 0
  }

  datatype CoalescerState = CoalescerState(
    mem: map<nat, nat>,
    wBase: nat,
    wBuf: seq<nat>,
    rValid: bool,
    rBase: nat,
    rBuf: seq<nat>
  )

  predicate InWBuf(c: CoalescerState, wordAddr: nat) {
    |c.wBuf| > 0 && c.wBase <= wordAddr < c.wBase + |c.wBuf|
  }

  predicate InRBuf(c: CoalescerState, wordAddr: nat) {
    c.rValid && c.rBase <= wordAddr < c.rBase + |c.rBuf|
  }

  ghost predicate CoalescerRefinesMem(c: CoalescerState, refMem: map<nat, nat>) {
    (forall a: nat ::
      (InWBuf(c, a) ==> c.wBuf[a - c.wBase] == ReadWordMap(refMem, a)) &&
      (!InWBuf(c, a) ==> ReadWordMap(c.mem, a) == ReadWordMap(refMem, a))) &&
    (forall a: nat ::
      InRBuf(c, a) ==> c.rBuf[a - c.rBase] == ReadWordMap(refMem, a))
  }

  function InitCoalescer(): CoalescerState {
    CoalescerState(map[], 0, [], false, 0, [])
  }

  function CommitWriteRange(m: map<nat, nat>, baseAddr: nat, buf: seq<nat>): map<nat, nat>
    decreases |buf|
  {
    if |buf| == 0 then m
    else CommitWriteRange(m[baseAddr := buf[0]], baseAddr + 1, buf[1..])
  }

  lemma CommitWriteRangeSpec(m: map<nat, nat>, baseAddr: nat, buf: seq<nat>, a: nat)
    ensures baseAddr <= a < baseAddr + |buf| ==> ReadWordMap(CommitWriteRange(m, baseAddr, buf), a) == buf[a - baseAddr]
    ensures !(baseAddr <= a < baseAddr + |buf|) ==> ReadWordMap(CommitWriteRange(m, baseAddr, buf), a) == ReadWordMap(m, a)
    decreases |buf|
  {
    if |buf| > 0 {
      CommitWriteRangeSpec(m[baseAddr := buf[0]], baseAddr + 1, buf[1..], a);
    }
  }

  function FlushWriteBuffer(c: CoalescerState): CoalescerState {
    if |c.wBuf| == 0 then c
    else CoalescerState(CommitWriteRange(c.mem, c.wBase, c.wBuf), 0, [], c.rValid, c.rBase, c.rBuf)
  }

  lemma FlushPreservesRefinement(c: CoalescerState, refMem: map<nat, nat>)
    requires CoalescerRefinesMem(c, refMem)
    ensures var c' := FlushWriteBuffer(c);
            |c'.wBuf| == 0 && CoalescerRefinesMem(c', refMem)
  {
    var c' := FlushWriteBuffer(c);
    forall a: nat
      ensures !InWBuf(c', a) && ReadWordMap(c'.mem, a) == ReadWordMap(refMem, a)
    {
      if |c.wBuf| > 0 {
        CommitWriteRangeSpec(c.mem, c.wBase, c.wBuf, a);
      }
    }
  }

  function SnoopReadBuffer(rValid: bool, rBase: nat, rBuf: seq<nat>, wordAddr: nat, data: nat): seq<nat> {
    if rValid && rBase <= wordAddr < rBase + |rBuf| then
      rBuf[wordAddr - rBase := data]
    else
      rBuf
  }

  /// Write with burst coalescing + flush on non-sequential/full + write-to-read-buffer coherence snoop.
  function CoalescedWrite(c: CoalescerState, wordAddr: nat, data: nat, maxBurst: nat): CoalescerState
    requires maxBurst >= 1
  {
    var snoopedR := SnoopReadBuffer(c.rValid, c.rBase, c.rBuf, wordAddr, data);
    var cSnoop := c.(rBuf := snoopedR);
    if |cSnoop.wBuf| == 0 then
      cSnoop.(wBase := wordAddr, wBuf := [data])
    else if |cSnoop.wBuf| < maxBurst && wordAddr == cSnoop.wBase + |cSnoop.wBuf| then
      cSnoop.(wBuf := cSnoop.wBuf + [data])
    else
      var flushed := FlushWriteBuffer(cSnoop);
      flushed.(wBase := wordAddr, wBuf := [data])
  }

  /// Theorem 2: CoalescedWrite (with snoop update and auto-flush) preserves exact memory refinement!
  lemma WritePreservesCoherence(c: CoalescerState, refMem: map<nat, nat>, wordAddr: nat, data: nat, maxBurst: nat)
    requires maxBurst >= 1
    requires CoalescerRefinesMem(c, refMem)
    ensures CoalescerRefinesMem(CoalescedWrite(c, wordAddr, data, maxBurst), refMem[wordAddr := data])
  {
    var snoopedR := SnoopReadBuffer(c.rValid, c.rBase, c.rBuf, wordAddr, data);
    var cSnoop := c.(rBuf := snoopedR);
    var c' := CoalescedWrite(c, wordAddr, data, maxBurst);
    var refMem' := refMem[wordAddr := data];
    if |cSnoop.wBuf| == 0 || (|cSnoop.wBuf| < maxBurst && wordAddr == cSnoop.wBase + |cSnoop.wBuf|) {
      forall a: nat
        ensures InWBuf(c', a) ==> c'.wBuf[a - c'.wBase] == ReadWordMap(refMem', a)
        ensures !InWBuf(c', a) ==> ReadWordMap(c'.mem, a) == ReadWordMap(refMem', a)
        ensures InRBuf(c', a) ==> c'.rBuf[a - c'.rBase] == ReadWordMap(refMem', a)
      {
        assert InWBuf(c, a) || !InWBuf(c, a);
        assert InRBuf(c, a) || !InRBuf(c, a);
      }
    } else {
      FlushPreservesRefinement(c, refMem);
      var flushedC := FlushWriteBuffer(c);
      var flushed := FlushWriteBuffer(cSnoop);
      assert flushed.mem == flushedC.mem;
      forall a: nat
        ensures InWBuf(c', a) ==> c'.wBuf[a - c'.wBase] == ReadWordMap(refMem', a)
        ensures !InWBuf(c', a) ==> ReadWordMap(c'.mem, a) == ReadWordMap(refMem', a)
        ensures InRBuf(c', a) ==> c'.rBuf[a - c'.rBase] == ReadWordMap(refMem', a)
      {
        assert !InWBuf(flushedC, a);
        assert InRBuf(c, a) || !InRBuf(c, a);
      }
    }
  }

  function FetchSlice(m: map<nat, nat>, baseAddr: nat, len: nat): seq<nat>
    decreases len
  {
    if len == 0 then []
    else [ReadWordMap(m, baseAddr)] + FetchSlice(m, baseAddr + 1, len - 1)
  }

  lemma FetchSliceSpec(m: map<nat, nat>, baseAddr: nat, len: nat, offset: nat)
    requires offset < len
    ensures |FetchSlice(m, baseAddr, len)| == len
    ensures FetchSlice(m, baseAddr, len)[offset] == ReadWordMap(m, baseAddr + offset)
    decreases len
  {
    if offset > 0 {
      FetchSliceSpec(m, baseAddr + 1, len - 1, offset - 1);
    }
  }

  /// Read: hit from snooped read buffer in 0 bus transactions, or flush dirty writes + burst-prefetch.
  function CoalescedRead(c: CoalescerState, wordAddr: nat, burstLen: nat): (CoalescerState, nat)
    requires burstLen >= 1
  {
    if InRBuf(c, wordAddr) then
      (c, c.rBuf[wordAddr - c.rBase])
    else
      var flushed := FlushWriteBuffer(c);
      var fetched := FetchSlice(flushed.mem, wordAddr, burstLen);
      var c' := flushed.(rValid := true, rBase := wordAddr, rBuf := fetched);
      (c', fetched[0])
  }

  /// Theorem 3: CoalescedRead always returns the exact abstract memory value and preserves coherence!
  lemma ReadReturnsExactRefValue(c: CoalescerState, refMem: map<nat, nat>, wordAddr: nat, burstLen: nat)
    requires burstLen >= 1
    requires CoalescerRefinesMem(c, refMem)
    ensures var (c', val) := CoalescedRead(c, wordAddr, burstLen);
            val == ReadWordMap(refMem, wordAddr) && CoalescerRefinesMem(c', refMem)
  {
    if !InRBuf(c, wordAddr) {
      FlushPreservesRefinement(c, refMem);
      var flushed := FlushWriteBuffer(c);
      forall k: nat | k < burstLen
        ensures |FetchSlice(flushed.mem, wordAddr, burstLen)| == burstLen &&
                FetchSlice(flushed.mem, wordAddr, burstLen)[k] == ReadWordMap(refMem, wordAddr + k)
      {
        FetchSliceSpec(flushed.mem, wordAddr, burstLen, k);
      }
    }
  }

  /// Executable step wrapper for C# differential testing of Axi4BurstMaster.
  method OracleCoalescedWrite(c: CoalescerState, wordAddr: nat, data: nat, maxBurst: nat) returns (cNext: CoalescerState)
    requires maxBurst >= 1
    ensures cNext == CoalescedWrite(c, wordAddr, data, maxBurst)
  {
    return CoalescedWrite(c, wordAddr, data, maxBurst);
  }

  method OracleCoalescedRead(c: CoalescerState, wordAddr: nat, burstLen: nat) returns (cNext: CoalescerState, val: nat)
    requires burstLen >= 1
    ensures (cNext, val) == CoalescedRead(c, wordAddr, burstLen)
  {
    var pair := CoalescedRead(c, wordAddr, burstLen);
    return pair.0, pair.1;
  }
}
