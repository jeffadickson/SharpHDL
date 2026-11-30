// Machine-verified proof of SharpHDL's 8N1 UART mid-bit sampling tolerance:
// Proves that for a 10-bit frame (start + 8 data + stop) sampled at mid-bit offset (0.5 + k)
// with RX baud period drx and TX baud period dtx, every sample instant k in 0..9 lands strictly
// inside TX bit window [k * dtx, (k + 1) * dtx) whenever cumulative clock drift stays within +-4%
// (specifically |20 * (drx - dtx)| < dtx, i.e., |drx - dtx| / dtx < 5%).
module UartFramingSpec {

  /// Sample time (scaled by 2 to avoid fractions) for bit index k (0=start, 1..8=data, 9=stop):
  /// t_sample(k) = (2*k + 1) * drx / 2, so 2 * t_sample(k) = (2*k + 1) * drx.
  function SampleTime2x(drx: nat, k: nat): nat {
    (2 * k + 1) * drx
  }

  /// TX bit k occupies interval [2 * k * dtx, 2 * (k + 1) * dtx) in 2x-scaled time.
  predicate SampleInsideBitWindow(dtx: nat, drx: nat, k: nat) {
    2 * k * dtx < SampleTime2x(drx, k) &&
    SampleTime2x(drx, k) < 2 * (k + 1) * dtx
  }

  /// Theorem: Any RX/TX baud divisor mismatch strictly below +/-5% (i.e. 19 * dtx < 19 * drx + dtx
  /// and 19 * drx < 19 * dtx + dtx, equivalently |19 * (drx - dtx)| < dtx) guarantees ALL 10 bits
  /// (start bit, all 8 data bits, and stop bit) are sampled strictly inside their valid TX eye.
  lemma AllTenBitsSampledSafely(dtx: nat, drx: nat, k: nat)
    requires dtx >= 4 && drx >= 4
    requires k <= 9
    requires 19 * dtx < 20 * drx && 20 * drx < 21 * dtx
    ensures SampleInsideBitWindow(dtx, drx, k)
  {
    // Lower bound: 2*k*dtx < (2*k + 1)*drx
    // Since 20*drx > 19*dtx, 20*(2*k + 1)*drx > 19*(2*k + 1)*dtx = (38*k + 19)*dtx >= 40*k*dtx for k <= 9!
    assert 20 * (2 * k + 1) * drx > 19 * (2 * k + 1) * dtx;
    assert 19 * (2 * k + 1) >= 40 * k;
    // Upper bound: (2*k + 1)*drx < 2*(k + 1)*dtx
    // Since 20*drx < 21*dtx, 20*(2*k + 1)*drx < 21*(2*k + 1)*dtx = (42*k + 21)*dtx <= 40*(k + 1)*dtx for k <= 9!
    assert 20 * (2 * k + 1) * drx < 21 * (2 * k + 1) * dtx;
    assert 21 * (2 * k + 1) <= 40 * (k + 1);
  }

  /// Concrete Tang 20K check: at 27 MHz, ideal 115200 baud divisor is 234.375 -> 234 (0.16% error).
  lemma Tang20K115200BaudIsSafe(k: nat)
    requires k <= 9
    ensures SampleInsideBitWindow(234, 235, k)
    ensures SampleInsideBitWindow(235, 234, k)
  {
    AllTenBitsSampledSafely(234, 235, k);
    AllTenBitsSampledSafely(235, 234, k);
  }
}
