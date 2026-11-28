// Machine-verified proof of SharpHDL's StreamSkidBuffer:
// Proves exact 0..2 slot elastic FIFO refinement, zero drops, zero duplications,
// and registered-ready safety across all combinations of (inValid, outReady).
module StreamSkidBufferSpec {

  datatype SkidState = SkidState(
    mainValid: bool,
    mainData: nat,
    skidValid: bool,
    skidData: nat
  )

  predicate ValidSkid(s: SkidState) {
    s.skidValid ==> s.mainValid
  }

  function Queue(s: SkidState): seq<nat>
    requires ValidSkid(s)
  {
    if !s.mainValid then []
    else if !s.skidValid then [s.mainData]
    else [s.mainData, s.skidData]
  }

  function Init(): SkidState
    ensures ValidSkid(Init())
    ensures Queue(Init()) == []
  {
    SkidState(false, 0, false, 0)
  }

  function InReady(s: SkidState): bool {
    !s.skidValid
  }

  function OutValid(s: SkidState): bool {
    s.mainValid
  }

  function OutPayload(s: SkidState): nat {
    s.mainData
  }

  /// Exact mirror of SharpHDL.Core.Rtl.StreamSkidBuffer.Elaborate next-state logic.
  function Step(s: SkidState, inValid: bool, inPayload: nat, outReady: bool): SkidState
    requires ValidSkid(s)
    ensures ValidSkid(Step(s, inValid, inPayload, outReady))
  {
    var acceptIn := inValid && InReady(s);
    var retireOut := s.mainValid && outReady;
    if s.skidValid then
      if outReady then
        SkidState(true, s.skidData, false, s.skidData)
      else
        s
    else
      if acceptIn then
        if !s.mainValid || outReady then
          SkidState(true, inPayload, false, s.skidData)
        else
          SkidState(s.mainValid, s.mainData, true, inPayload)
      else if retireOut then
        SkidState(false, s.mainData, false, s.skidData)
      else
        s
  }

  /// Theorem: Every clock edge refines an exact lossless FIFO queue with capacity 2.
  lemma StepRefinesFifoQueue(s: SkidState, inValid: bool, inPayload: nat, outReady: bool)
    requires ValidSkid(s)
    ensures var next := Step(s, inValid, inPayload, outReady);
            var fireIn := inValid && InReady(s);
            var fireOut := OutValid(s) && outReady;
            var afterPop := if fireOut then Queue(s)[1..] else Queue(s);
            var expected := if fireIn then afterPop + [inPayload] else afterPop;
            ValidSkid(next) &&
            Queue(next) == expected &&
            (fireOut ==> |Queue(s)| >= 1 && OutPayload(s) == Queue(s)[0])
  {
  }

  /// Theorem: Full-throughput II=1 streaming when downstream is ready.
  lemma FullThroughputWhenReady(s: SkidState, inPayload: nat)
    requires ValidSkid(s) && !s.skidValid
    ensures InReady(s)
    ensures !Step(s, true, inPayload, true).skidValid
    ensures InReady(Step(s, true, inPayload, true))
  {
  }

  /// Theorem: Backpressure stability (matches VeloFormal Skid8Contract invariant):
  /// if downstream stalls (!outReady) while output is valid, outValid stays true and outPayload stays unchanged.
  lemma BackpressureStability(s: SkidState, inValid: bool, inPayload: nat)
    requires ValidSkid(s) && OutValid(s)
    ensures var next := Step(s, inValid, inPayload, false);
            OutValid(next) && OutPayload(next) == OutPayload(s)
  {
  }
}
