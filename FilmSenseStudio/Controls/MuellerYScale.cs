#nullable enable
using System;
using System.Globalization;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The y range of one of the Mueller matrix grid's plots (<see cref="MuellerMatrixView"/>), the values its two axis labels
/// sit at, and the decimals they are written with. Without Auto scale every plot is on one scale (−1 to 1, or in Difference
/// mode ± a tidy step), labelled at its ends; with Auto scale each plot's range is the plotted values' own (<see cref="Fit"/>).
/// </summary>
internal readonly record struct MuellerYScale(double Lo, double Hi, int Decimals, double LabelLo, double LabelHi)
{
    /// <summary>−1 to 1: every element on one scale.</summary>
    public static readonly MuellerYScale Unit = new(-1, 1, 0, -1, 1);

    /// <summary>Auto scale: the labels mark the plotted values' true minimum and maximum (not the ends of the axis).</summary>
    public bool MarksValues => LabelLo > Lo || LabelHi < Hi;

    /// <summary><paramref name="v"/> with <see cref="Decimals"/> decimals; 0 as "0" (never "−0.000").</summary>
    public string Text(double v)
    {
        double r = Math.Round(v, Decimals);
        return r == 0 ? "0" : r.ToString("F" + Decimals, CultureInfo.CurrentCulture);
    }

    /// <summary>± the tidy step at or above <paramref name="half"/> (Difference mode, about the model's 0).</summary>
    public static MuellerYScale Symmetric(double half)
    {
        double s = TidyStep(half);
        int decimals = DecimalsOf(s);
        return new MuellerYScale(-s, s, decimals, -s, s);
    }

    /// <summary>The most decimals a label is written with: the measurement's own precision (its file and Copy write six).</summary>
    public const int MaxDecimals = 6;

    /// <summary>
    /// Auto scale: the plotted values from <paramref name="min"/> to <paramref name="max"/>, padded by 6 % of their span each
    /// way so no marker sits on the plot's edge, labelled at the true minimum and maximum with the decimals that show the span
    /// to about three significant digits (at most <see cref="MaxDecimals"/>). All values the same to that precision (m11, a
    /// lone point in the zoom, or a model element constant to rounding, such as a polarizer model's m44 on air at 1 − 7e-8):
    /// ±1 % around the value (at least ±0.01), labelled once, so a ripple below what the labels can show isn't stretched to
    /// the plot's full height and its long labels don't widen every plot's label margin.
    /// </summary>
    public static MuellerYScale Fit(double min, double max)
    {
        double span = max - min, size = Math.Max(Math.Abs(min), Math.Abs(max));
        double resolution = Math.Pow(10, -MaxDecimals) * Math.Max(1, size);
        if (!(span >= resolution))
        {
            double v = (min + max) / 2, pad = 0.01 * Math.Max(1, Math.Abs(v));
            int digits = 0;
            if (Math.Abs(v) >= resolution)
            {
                // The decimals that write v to three significant digits as it rounds (0.99999997 is "1.00", as m11's 1).
                int e = (int)Math.Floor(Math.Log10(Math.Abs(v)));
                if (Math.Round(Math.Abs(v) / Math.Pow(10, e), 2) >= 10) e++;
                digits = Math.Clamp(2 - e, 0, MaxDecimals);
            }
            return new MuellerYScale(v - pad, v + pad, digits, v, v);
        }
        int decimals = Math.Clamp(2 - (int)Math.Floor(Math.Log10(span)), 0, MaxDecimals);
        return new MuellerYScale(min - 0.06 * span, max + 0.06 * span, decimals, min, max);
    }

    private static double TidyStep(double x)
    {
        if (!(x > 0) || !double.IsFinite(x)) return 1;
        double p = Math.Pow(10, Math.Floor(Math.Log10(x)));
        foreach (double f in new[] { 1, 2, 2.5, 5 })
            if (f * p >= x * (1 - 1e-9)) return f * p;
        return 10 * p;
    }

    private static int DecimalsOf(double step)
    {
        double e = Math.Floor(Math.Log10(step) + 1e-9), mantissa = step / Math.Pow(10, e);
        int decimals = Math.Max(0, -(int)e) + (Math.Abs(mantissa - 2.5) < 1e-6 && e <= 0 ? 1 : 0);
        return Math.Min(decimals, 12);
    }
}
