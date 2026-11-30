// Machine-verified proof of SharpHDL's multi-stage elastic pipeline (composed StreamSkidBuffers /
// CilToRtlBridge ElasticAcceleratorComponent):
// Proves that chaining two lossless FIFO-refining elastic stages preserves exact end-to-end
// FIFO token stream conservation (zero drops, zero duplicates, exact ordering) under arbitrary stalls.
module ElasticPipelineSpec {

  datatype TwoStagePipe = TwoStagePipe(
    stage1: seq<nat>,
    stage2: seq<nat>,
    cap1: nat,
    cap2: nat
  )

  predicate ValidPipe(p: TwoStagePipe) {
    p.cap1 >= 1 && p.cap2 >= 1 &&
    |p.stage1| <= p.cap1 &&
    |p.stage2| <= p.cap2
  }

  /// End-to-end logical queue (oldest token at index 0, newest at end).
  function TotalQueue(p: TwoStagePipe): seq<nat> {
    p.stage2 + p.stage1
  }

  function InitPipe(cap1: nat, cap2: nat): TwoStagePipe
    requires cap1 >= 1 && cap2 >= 1
    ensures ValidPipe(InitPipe(cap1, cap2))
    ensures TotalQueue(InitPipe(cap1, cap2)) == []
  {
    TwoStagePipe([], [], cap1, cap2)
  }

  function PipeInReady(p: TwoStagePipe): bool {
    |p.stage1| < p.cap1
  }

  function PipeOutValid(p: TwoStagePipe): bool {
    |p.stage2| > 0
  }

  /// One simultaneous clock edge across both stages with ready/valid handshakes:
  /// - Stage 2 drains to downstream when |stage2| > 0 && outReady
  /// - Stage 1 transfers its oldest token into Stage 2 when |stage1| > 0 && |stage2| < cap2
  /// - Upstream pushes into Stage 1 when inValid && |stage1| < cap1
  function StepPipe(p: TwoStagePipe, inValid: bool, inData: nat, outReady: bool): TwoStagePipe
    requires ValidPipe(p)
    ensures ValidPipe(StepPipe(p, inValid, inData, outReady))
  {
    var fireOut := |p.stage2| > 0 && outReady;
    var fireMid := |p.stage1| > 0 && |p.stage2| < p.cap2;
    var fireIn  := inValid && |p.stage1| < p.cap1;

    var s2AfterPop := if fireOut then p.stage2[1..] else p.stage2;
    var s2Next := if fireMid then s2AfterPop + [p.stage1[0]] else s2AfterPop;

    var s1AfterPop := if fireMid then p.stage1[1..] else p.stage1;
    var s1Next := if fireIn then s1AfterPop + [inData] else s1AfterPop;

    TwoStagePipe(s1Next, s2Next, p.cap1, p.cap2)
  }

  /// Theorem: Composing two backpressure-coupled elastic stages preserves exact lossless
  /// end-to-end FIFO queue refinement across ALL combinations of (inValid, outReady, fill levels).
  lemma TwoStageRefinesEndToEndFifo(p: TwoStagePipe, inValid: bool, inData: nat, outReady: bool)
    requires ValidPipe(p)
    ensures var next := StepPipe(p, inValid, inData, outReady);
            var fireOut := PipeOutValid(p) && outReady;
            var fireIn  := inValid && PipeInReady(p);
            var afterPop := if fireOut then TotalQueue(p)[1..] else TotalQueue(p);
            var expected := if fireIn then afterPop + [inData] else afterPop;
            ValidPipe(next) &&
            TotalQueue(next) == expected &&
            (fireOut ==> |TotalQueue(p)| >= 1 && p.stage2[0] == TotalQueue(p)[0])
  {
    var fireOut := |p.stage2| > 0 && outReady;
    var fireMid := |p.stage1| > 0 && |p.stage2| < p.cap2;
    if fireOut {
      assert (p.stage2 + p.stage1)[1..] == p.stage2[1..] + p.stage1;
    }
    if fireMid {
      assert p.stage1 == [p.stage1[0]] + p.stage1[1..];
    }
  }
}
