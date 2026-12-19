namespace Glacier.Formats.Encoding;

using System;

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

    /// <summary>Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="float"/> values.</summary>
    public static AlpZoneMapSummary ComputeSummary(ReadOnlySpan<float> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        for (int i = 0; i < values.Length; i++)
        {
            float v = values[i];
            if (float.IsNaN(v))
            {
                hasNaN = true;
                hasNonFinite = true;
                continue;
            }
            if (!float.IsFinite(v))
            {
                hasNonFinite = true;
                continue;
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

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }

    /// <summary>Computes an exact <see cref="AlpZoneMapSummary"/> over a span of <see cref="double"/> values.</summary>
    public static AlpZoneMapSummary ComputeSummary(ReadOnlySpan<double> values)
    {
        bool hasAnyFinite = false;
        bool hasNaN = false;
        bool hasNonFinite = false;
        double min = double.NaN;
        double max = double.NaN;

        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            if (double.IsNaN(v))
            {
                hasNaN = true;
                hasNonFinite = true;
                continue;
            }
            if (!double.IsFinite(v))
            {
                hasNonFinite = true;
                continue;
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

        return new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite);
    }
}
