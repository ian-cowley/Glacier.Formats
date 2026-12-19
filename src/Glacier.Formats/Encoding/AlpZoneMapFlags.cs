namespace Glacier.Formats.Encoding;

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

#pragma warning disable SYSLIB5003

/// <summary>
/// Zone-map summary for ALP-encoded floating-point blocks that explicitly tracks finite bounds
/// alongside <see cref="HasNaN"/> and <see cref="HasNonFinite"/> flags to prevent false pruning.
/// </summary>
public readonly record struct AlpZoneMapSummary(
    double Min,
    double Max,
    bool HasAnyFinite,
    bool HasNaN,
    bool HasNonFinite)
{
    private const byte Avx10MinPropagateNaN = 0x04; // minimum1, sign from cmp outcome
    private const byte Avx10MaxPropagateNaN = 0x05; // maximum1, sign from cmp outcome

    /// <summary>
    /// Returns <see langword="true"/> only when the block is provably disjoint from [<paramref name="queryMin"/>, <paramref name="queryMax"/>].
    /// Always returns <see langword="false"/> when <see cref="HasNonFinite"/> is set or no finite values exist.
    /// </summary>
    public bool CanPruneRange(double queryMin, double queryMax)
    {
        if (HasNonFinite || !HasAnyFinite || double.IsNaN(queryMin) || double.IsNaN(queryMax))
        {
            return false;
        }
        return Max < queryMin || Min > queryMax;
    }

    /// <summary>
    /// Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="float"/> values
    /// using <see cref="Avx10v2"/>, Arm <see cref="Sve"/>, or <see cref="Vector256"/> acceleration when available.
    /// </summary>
    /// <param name="values">Input single-precision floating-point values.</param>
    /// <returns>Exact zone-map summary including signed-zero bounds and non-finite flags.</returns>
    public static AlpZoneMapSummary ComputeSummary(ReadOnlySpan<float> values)
    {
        if (values.Length < Vector256<float>.Count)
        {
            if (Sve.IsSupported && values.Length >= (int)Sve.Count32BitElements(SveMaskPattern.All))
            {
                return ComputeSummarySve(values);
            }
            return ComputeSummaryScalar(values);
        }

        if (Avx10v2.IsSupported)
        {
            return ComputeSummaryAvx10v2(values);
        }

        if (Sve.IsSupported)
        {
            return ComputeSummarySve(values);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            return ComputeSummaryVector256(values);
        }

        return ComputeSummaryScalar(values);
    }

    /// <summary>
    /// Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="float"/> values using the scalar reference path.
    /// </summary>
    /// <param name="values">Input single-precision floating-point values.</param>
    /// <returns>Exact zone-map summary including signed-zero bounds and non-finite flags.</returns>
    public static AlpZoneMapSummary ComputeSummaryScalar(ReadOnlySpan<float> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        for (int i = 0; i < values.Length; i++)
        {
            AccumulateFloat(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    /// <summary>
    /// Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="double"/> values
    /// using <see cref="Avx10v2"/>, Arm <see cref="Sve"/>, or <see cref="Vector256"/> acceleration when available.
    /// </summary>
    /// <param name="values">Input double-precision floating-point values.</param>
    /// <returns>Exact zone-map summary including signed-zero bounds and non-finite flags.</returns>
    public static AlpZoneMapSummary ComputeSummary(ReadOnlySpan<double> values)
    {
        if (values.Length < Vector256<double>.Count)
        {
            if (Sve.IsSupported && values.Length >= (int)Sve.Count64BitElements(SveMaskPattern.All))
            {
                return ComputeSummarySve(values);
            }
            return ComputeSummaryScalar(values);
        }

        if (Avx10v2.IsSupported)
        {
            return ComputeSummaryAvx10v2(values);
        }

        if (Sve.IsSupported)
        {
            return ComputeSummarySve(values);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            return ComputeSummaryVector256(values);
        }

        return ComputeSummaryScalar(values);
    }

    /// <summary>
    /// Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="double"/> values using the scalar reference path.
    /// </summary>
    /// <param name="values">Input double-precision floating-point values.</param>
    /// <returns>Exact zone-map summary including signed-zero bounds and non-finite flags.</returns>
    public static AlpZoneMapSummary ComputeSummaryScalar(ReadOnlySpan<double> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        for (int i = 0; i < values.Length; i++)
        {
            AccumulateDouble(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static AlpZoneMapSummary ComputeSummaryAvx10v2(ReadOnlySpan<float> values)
    {
        if (!Avx10v2.IsSupported) return ComputeSummaryScalar(values);

        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        Vector256<uint> expMask = Vector256.Create(0x7F800000u);
        Vector256<float> vMin = Vector256.Create(float.PositiveInfinity);
        Vector256<float> vMax = Vector256.Create(float.NegativeInfinity);
        bool vecHasFinite = false;

        ref float rSrc = ref MemoryMarshal.GetReference(values);
        int i = 0;
        int limit = values.Length - Vector256<float>.Count;
        for (; i <= limit; i += Vector256<float>.Count)
        {
            Vector256<float> v = Vector256.LoadUnsafe(ref rSrc, (nuint)i);
            Vector256<uint> nonFin = Vector256.Equals(Vector256.BitwiseAnd(v.AsUInt32(), expMask), expMask);
            if (nonFin == Vector256<uint>.Zero)
            {
                vMin = Avx10v2.MinMax(vMin, v, Avx10MinPropagateNaN);
                vMax = Avx10v2.MinMax(vMax, v, Avx10MaxPropagateNaN);
                vecHasFinite = true;
            }
            else
            {
                for (int lane = 0; lane < Vector256<float>.Count; lane++)
                {
                    AccumulateFloat(v.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                }
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < Vector256<float>.Count; lane++)
            {
                AccumulateFloat(vMin.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateFloat(vMax.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < values.Length; i++)
        {
            AccumulateFloat(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static AlpZoneMapSummary ComputeSummaryVector256(ReadOnlySpan<float> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        Vector256<uint> expMask = Vector256.Create(0x7F800000u);
        Vector256<float> vMin = Vector256.Create(float.PositiveInfinity);
        Vector256<float> vMax = Vector256.Create(float.NegativeInfinity);
        bool vecHasFinite = false;

        ref float rSrc = ref MemoryMarshal.GetReference(values);
        int i = 0;
        int limit = values.Length - Vector256<float>.Count;
        for (; i <= limit; i += Vector256<float>.Count)
        {
            Vector256<float> v = Vector256.LoadUnsafe(ref rSrc, (nuint)i);
            Vector256<uint> nonFin = Vector256.Equals(Vector256.BitwiseAnd(v.AsUInt32(), expMask), expMask);
            if (nonFin == Vector256<uint>.Zero)
            {
                vMin = Vector256.ConditionalSelect(Vector256.Equals(vMin, v), Vector256.BitwiseOr(vMin, v), Vector256.Min(vMin, v));
                vMax = Vector256.ConditionalSelect(Vector256.Equals(vMax, v), Vector256.BitwiseAnd(vMax, v), Vector256.Max(vMax, v));
                vecHasFinite = true;
            }
            else
            {
                for (int lane = 0; lane < Vector256<float>.Count; lane++)
                {
                    AccumulateFloat(v.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                }
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < Vector256<float>.Count; lane++)
            {
                AccumulateFloat(vMin.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateFloat(vMax.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < values.Length; i++)
        {
            AccumulateFloat(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe AlpZoneMapSummary ComputeSummarySve(ReadOnlySpan<float> values)
    {
        if (!Sve.IsSupported) return ComputeSummaryScalar(values);

        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        int n = values.Length;
        int step = (int)Sve.Count32BitElements(SveMaskPattern.All);
        Vector<uint> expMask = new(0x7F800000u);
        Vector<float> vMin = new(float.PositiveInfinity);
        Vector<float> vMax = new(float.NegativeInfinity);
        bool vecHasFinite = false;
        int i = 0;

        fixed (float* pSrc = values)
        {
            while (i + step <= n)
            {
                Vector<uint> pred = Sve.CreateTrueMaskUInt32(SveMaskPattern.All);
                Vector<float> v = Sve.LoadVector(Vector.AsVectorSingle(pred), pSrc + i);
                Vector<uint> nonFin = Sve.CompareEqual(Vector.AsVectorUInt32(v) & expMask, expMask);
                if (!Sve.TestAnyTrue(pred, nonFin))
                {
                    vMin = Sve.ConditionalSelect(Sve.CompareEqual(vMin, v), Vector.BitwiseOr(vMin, v), Sve.Min(vMin, v));
                    vMax = Sve.ConditionalSelect(Sve.CompareEqual(vMax, v), Vector.BitwiseAnd(vMax, v), Sve.Max(vMax, v));
                    vecHasFinite = true;
                }
                else
                {
                    for (int lane = 0; lane < step; lane++)
                    {
                        AccumulateFloat(pSrc[i + lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                    }
                }
                i += step;
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < step; lane++)
            {
                AccumulateFloat(vMin[lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateFloat(vMax[lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < n; i++)
        {
            AccumulateFloat(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static AlpZoneMapSummary ComputeSummaryAvx10v2(ReadOnlySpan<double> values)
    {
        if (!Avx10v2.IsSupported) return ComputeSummaryScalar(values);

        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        Vector256<ulong> expMask = Vector256.Create(0x7FF0000000000000UL);
        Vector256<double> vMin = Vector256.Create(double.PositiveInfinity);
        Vector256<double> vMax = Vector256.Create(double.NegativeInfinity);
        bool vecHasFinite = false;

        ref double rSrc = ref MemoryMarshal.GetReference(values);
        int i = 0;
        int limit = values.Length - Vector256<double>.Count;
        for (; i <= limit; i += Vector256<double>.Count)
        {
            Vector256<double> v = Vector256.LoadUnsafe(ref rSrc, (nuint)i);
            Vector256<ulong> nonFin = Vector256.Equals(Vector256.BitwiseAnd(v.AsUInt64(), expMask), expMask);
            if (nonFin == Vector256<ulong>.Zero)
            {
                vMin = Avx10v2.MinMax(vMin, v, Avx10MinPropagateNaN);
                vMax = Avx10v2.MinMax(vMax, v, Avx10MaxPropagateNaN);
                vecHasFinite = true;
            }
            else
            {
                for (int lane = 0; lane < Vector256<double>.Count; lane++)
                {
                    AccumulateDouble(v.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                }
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < Vector256<double>.Count; lane++)
            {
                AccumulateDouble(vMin.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateDouble(vMax.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < values.Length; i++)
        {
            AccumulateDouble(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static AlpZoneMapSummary ComputeSummaryVector256(ReadOnlySpan<double> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        Vector256<ulong> expMask = Vector256.Create(0x7FF0000000000000UL);
        Vector256<double> vMin = Vector256.Create(double.PositiveInfinity);
        Vector256<double> vMax = Vector256.Create(double.NegativeInfinity);
        bool vecHasFinite = false;

        ref double rSrc = ref MemoryMarshal.GetReference(values);
        int i = 0;
        int limit = values.Length - Vector256<double>.Count;
        for (; i <= limit; i += Vector256<double>.Count)
        {
            Vector256<double> v = Vector256.LoadUnsafe(ref rSrc, (nuint)i);
            Vector256<ulong> nonFin = Vector256.Equals(Vector256.BitwiseAnd(v.AsUInt64(), expMask), expMask);
            if (nonFin == Vector256<ulong>.Zero)
            {
                vMin = Vector256.ConditionalSelect(Vector256.Equals(vMin, v), Vector256.BitwiseOr(vMin, v), Vector256.Min(vMin, v));
                vMax = Vector256.ConditionalSelect(Vector256.Equals(vMax, v), Vector256.BitwiseAnd(vMax, v), Vector256.Max(vMax, v));
                vecHasFinite = true;
            }
            else
            {
                for (int lane = 0; lane < Vector256<double>.Count; lane++)
                {
                    AccumulateDouble(v.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                }
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < Vector256<double>.Count; lane++)
            {
                AccumulateDouble(vMin.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateDouble(vMax.GetElement(lane), ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < values.Length; i++)
        {
            AccumulateDouble(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe AlpZoneMapSummary ComputeSummarySve(ReadOnlySpan<double> values)
    {
        if (!Sve.IsSupported) return ComputeSummaryScalar(values);

        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        int n = values.Length;
        int step = (int)Sve.Count64BitElements(SveMaskPattern.All);
        Vector<ulong> expMask = new(0x7FF0000000000000UL);
        Vector<double> vMin = new(double.PositiveInfinity);
        Vector<double> vMax = new(double.NegativeInfinity);
        bool vecHasFinite = false;
        int i = 0;

        fixed (double* pSrc = values)
        {
            while (i + step <= n)
            {
                Vector<ulong> pred = Sve.CreateTrueMaskUInt64(SveMaskPattern.All);
                Vector<double> v = Sve.LoadVector(Vector.AsVectorDouble(pred), pSrc + i);
                Vector<ulong> nonFin = Sve.CompareEqual(Vector.AsVectorUInt64(v) & expMask, expMask);
                if (!Sve.TestAnyTrue(pred, nonFin))
                {
                    vMin = Sve.ConditionalSelect(Sve.CompareEqual(vMin, v), Vector.BitwiseOr(vMin, v), Sve.Min(vMin, v));
                    vMax = Sve.ConditionalSelect(Sve.CompareEqual(vMax, v), Vector.BitwiseAnd(vMax, v), Sve.Max(vMax, v));
                    vecHasFinite = true;
                }
                else
                {
                    for (int lane = 0; lane < step; lane++)
                    {
                        AccumulateDouble(pSrc[i + lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                    }
                }
                i += step;
            }
        }

        if (vecHasFinite)
        {
            for (int lane = 0; lane < step; lane++)
            {
                AccumulateDouble(vMin[lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
                AccumulateDouble(vMax[lane], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
            }
        }

        for (; i < n; i++)
        {
            AccumulateDouble(values[i], ref min, ref max, ref hasAnyFinite, ref hasNaN, ref hasNonFinite);
        }

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateFloat(
        float v,
        ref double min,
        ref double max,
        ref bool hasAnyFinite,
        ref bool hasNaN,
        ref bool hasNonFinite)
    {
        if (float.IsNaN(v))
        {
            hasNaN = true;
            hasNonFinite = true;
            return;
        }
        if (!float.IsFinite(v))
        {
            hasNonFinite = true;
            return;
        }

        double d = v;
        if (!hasAnyFinite)
        {
            min = d;
            max = d;
            hasAnyFinite = true;
        }
        else
        {
            if (d < min || (d == 0.0 && min == 0.0 && double.IsNegative(d) && !double.IsNegative(min)))
                min = d;
            if (d > max || (d == 0.0 && max == 0.0 && !double.IsNegative(d) && double.IsNegative(max)))
                max = d;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateDouble(
        double v,
        ref double min,
        ref double max,
        ref bool hasAnyFinite,
        ref bool hasNaN,
        ref bool hasNonFinite)
    {
        if (double.IsNaN(v))
        {
            hasNaN = true;
            hasNonFinite = true;
            return;
        }
        if (!double.IsFinite(v))
        {
            hasNonFinite = true;
            return;
        }

        if (!hasAnyFinite)
        {
            min = v;
            max = v;
            hasAnyFinite = true;
        }
        else
        {
            if (v < min || (v == 0.0 && min == 0.0 && double.IsNegative(v) && !double.IsNegative(min)))
                min = v;
            if (v > max || (v == 0.0 && max == 0.0 && !double.IsNegative(v) && double.IsNegative(max)))
                max = v;
        }
    }
}

#pragma warning restore SYSLIB5003
