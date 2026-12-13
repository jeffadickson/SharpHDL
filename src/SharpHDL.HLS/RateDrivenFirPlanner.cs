using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;

namespace SharpHDL.HLS;

public enum FirSymmetry
{
    None,
    Symmetric,
    AntiSymmetric
}

/// <summary>Specification for rate-driven FIR MAC sizing, symmetry folding, and cyclic tap partitioning.</summary>
public sealed record RateDrivenFirSpec(
    IReadOnlyList<long> Coefficients,
    int InputWidth = 16,
    int CoeffWidth = 16,
    int OutputWidth = 32,
    int SamplePeriod = 1,
    int Decimation = 1,
    int Interpolation = 1,
    int MaxMacs = 28,
    int DspOperandLimit = 18,
    bool AllowPreAdder = true);

public sealed record FirMacPartition(
    int MacIndex,
    IReadOnlyList<int> EffectiveTapIndices,
    IReadOnlyList<long> Coefficients);

public sealed class RateDrivenFirPlan
{
    public int TapCount { get; }
    public int EffectiveTapCount { get; }
    public FirSymmetry Symmetry { get; }
    public bool UsePreAdder { get; }
    public int RequiredMacs { get; }
    public int AllocatedMacs { get; }
    public int Decimation { get; }
    public int Interpolation { get; }
    public int SamplePeriod { get; }
    public int AccumulatorWidth { get; }
    public IReadOnlyList<FirMacPartition> Partitions { get; }
    public IReadOnlyList<string> Warnings { get; }

    internal RateDrivenFirPlan(
        int tapCount,
        int effectiveTapCount,
        FirSymmetry symmetry,
        bool usePreAdder,
        int requiredMacs,
        int allocatedMacs,
        int decimation,
        int interpolation,
        int samplePeriod,
        int accumulatorWidth,
        IReadOnlyList<FirMacPartition> partitions,
        IReadOnlyList<string> warnings)
    {
        TapCount = tapCount;
        EffectiveTapCount = effectiveTapCount;
        Symmetry = symmetry;
        UsePreAdder = usePreAdder;
        RequiredMacs = requiredMacs;
        AllocatedMacs = allocatedMacs;
        Decimation = decimation;
        Interpolation = interpolation;
        SamplePeriod = samplePeriod;
        AccumulatorWidth = accumulatorWidth;
        Partitions = partitions;
        Warnings = warnings;
    }
}

/// <summary>
/// Clean-room rate-driven FIR planner modeled after DSP FIR Compiler sizing:
/// detects symmetric/antisymmetric tap mirroring for DSP pre-adders, computes
/// <c>MACs = ceil(effectiveTaps * L / (clocks * D))</c>, cyclically partitions taps
/// oldest-first across MACs, and sizes full-precision accumulators from <c>sum(|h|)</c>.
/// </summary>
public static class RateDrivenFirPlanner
{
    public static RateDrivenFirPlan Plan(RateDrivenFirSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Coefficients is null || spec.Coefficients.Count == 0)
            throw new ArgumentException("At least one FIR coefficient is required.", nameof(spec));
        if (spec.InputWidth is < 1 or > 64 || spec.CoeffWidth is < 1 or > 64 || spec.OutputWidth is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(spec), "Invalid FIR bit widths.");
        if (spec.SamplePeriod < 1 || spec.Decimation < 1 || spec.Interpolation < 1 ||
            spec.MaxMacs < 1 || spec.DspOperandLimit < 2)
            throw new ArgumentOutOfRangeException(nameof(spec), "FIR rates, MaxMacs, and DspOperandLimit must be positive.");
        if (spec.Decimation > 1 && spec.Interpolation > 1)
            throw new NotSupportedException("Simultaneous non-unit decimation and interpolation is outside this integer-rate FIR planner.");

        int n = spec.Coefficients.Count;
        var coeffs = spec.Coefficients;

        // 1. Detect symmetric or antisymmetric mirroring.
        var symmetry = DetectSymmetry(coeffs);
        var warnings = new List<string>();

        // Pre-adder computes x[k] +/- x[N-1-k] (width InputWidth + 1); enable only if it stays within DSP operand width
        // and interpolation == 1 (polyphase interpolation phases split across taps).
        bool usePreAdder = spec.AllowPreAdder &&
                           symmetry != FirSymmetry.None &&
                           spec.Interpolation == 1 &&
                           n >= 2 &&
                           spec.InputWidth < spec.DspOperandLimit;

        if (spec.AllowPreAdder && symmetry != FirSymmetry.None && spec.Interpolation == 1 && spec.InputWidth >= spec.DspOperandLimit)
        {
            warnings.Add(
                $"Pre-adder folding skipped because InputWidth ({spec.InputWidth}) + 1 exceeds DspOperandLimit ({spec.DspOperandLimit}).");
        }

        int effectiveTaps = usePreAdder ? (n + 1) / 2 : n;

        // 2. MAC count formula: ceil(effectiveTaps * L / (samplePeriod * D)).
        long numerator = (long)effectiveTaps * spec.Interpolation;
        long denominator = (long)spec.SamplePeriod * spec.Decimation;
        int requiredMacs = (int)Math.Max(1, (numerator + denominator - 1) / denominator);
        requiredMacs = Math.Min(requiredMacs, effectiveTaps);

        int allocatedMacs = Math.Min(requiredMacs, spec.MaxMacs);
        if (requiredMacs > spec.MaxMacs)
        {
            warnings.Add(
                $"Target rate requires {requiredMacs} MACs, capped at MaxMacs={spec.MaxMacs}; increase SamplePeriod to avoid stalling.");
        }

        // 3. Cyclic oldest-tap-first partitioning across allocated MACs.
        var buckets = Enumerable.Range(0, allocatedMacs).Select(_ => new List<int>()).ToArray();
        var coeffBuckets = Enumerable.Range(0, allocatedMacs).Select(_ => new List<long>()).ToArray();

        // Assign oldest taps first (effectiveTap = effectiveTaps - 1 down to 0) so oldest reads complete before overwrite.
        for (int t = effectiveTaps - 1; t >= 0; t--)
        {
            int mac = t % allocatedMacs;
            buckets[mac].Add(t);
            coeffBuckets[mac].Add(coeffs[t]);
        }

        var partitions = Enumerable.Range(0, allocatedMacs)
            .Select(m => new FirMacPartition(
                m,
                new ReadOnlyCollection<int>(buckets[m]),
                new ReadOnlyCollection<long>(coeffBuckets[m])))
            .ToArray();

        // 4. Full-precision accumulator width from sum(|h|).
        BigInteger absSum = BigInteger.Zero;
        foreach (long c in coeffs)
            absSum += BigInteger.Abs(c);
        int gainBits = absSum <= 1 ? 1 : (int)(absSum - 1).GetBitLength() + 1;
        int accumWidth = Math.Max(spec.InputWidth + spec.CoeffWidth + 1, spec.InputWidth + gainBits);

        return new RateDrivenFirPlan(
            n,
            effectiveTaps,
            symmetry,
            usePreAdder,
            requiredMacs,
            allocatedMacs,
            spec.Decimation,
            spec.Interpolation,
            spec.SamplePeriod,
            accumWidth,
            Array.AsReadOnly(partitions),
            Array.AsReadOnly(warnings.ToArray()));
    }

    public static FirSymmetry DetectSymmetry(IReadOnlyList<long> coeffs)
    {
        if (coeffs.Count < 2) return FirSymmetry.None;
        bool sym = true;
        bool anti = true;
        int n = coeffs.Count;
        for (int i = 0; i <= n / 2; i++)
        {
            long a = coeffs[i];
            long b = coeffs[n - 1 - i];
            if (a != b) sym = false;
            if (a != -b) anti = false;
        }
        if (sym) return FirSymmetry.Symmetric;
        if (anti) return FirSymmetry.AntiSymmetric;
        return FirSymmetry.None;
    }
}
