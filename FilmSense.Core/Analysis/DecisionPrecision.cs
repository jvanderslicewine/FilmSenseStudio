using System.Globalization;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Automated choices (which parameter to make per sample, which starting model wins, whether a gate is passed) compare
/// RMSEs at <see cref="SignificantFigures"/> significant figures, never at full precision. The last digits of a fit
/// depend on the runtime's math library and the processor (they differ between .NET versions and between Windows and
/// macOS) and must not decide anything. RMSEs that agree at this precision are a tie, which goes to the earlier
/// candidate.
/// </summary>
public static class DecisionPrecision
{
    public const int SignificantFigures = 3;

    private static readonly string Format = "G" + SignificantFigures;

    /// <summary>The RMSE as decisions see it: rounded to <see cref="SignificantFigures"/> significant figures (by
    /// .NET's own number formatting, which gives the same result on every platform).</summary>
    public static double Round(double fitDiff) =>
        double.IsFinite(fitDiff) && fitDiff != 0
            ? double.Parse(fitDiff.ToString(Format, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
            : fitDiff;

    /// <summary>True when <paramref name="fitDiff"/> is lower than <paramref name="than"/> at decision precision.</summary>
    public static bool Better(double fitDiff, double than) => Round(fitDiff) < Round(than);
}
