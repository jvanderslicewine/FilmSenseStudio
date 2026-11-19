using System.Collections.Generic;

namespace FilmSenseStudio.Data;

/// <summary>
/// Canonical convention for the ellipsometric phase Delta used across the application: the
/// half-open range [-90, 270) degrees. The forward model, parsed measurements, and plots all use
/// this branch so measured and generated curves overlay correctly (no 360-degree seam mismatch).
/// Data files that store Delta in the [-180, 180) branch are re-wrapped into this range on open.
/// </summary>
public static class DeltaConvention
{
    public const double Min = -90.0;
    public const double Max = 270.0;

    /// <summary>Wraps a Delta value (degrees) into the canonical [-90, 270) range.</summary>
    public static double Canonical(double deltaDeg)
    {
        double d = deltaDeg % 360.0;
        while (d < Min) d += 360.0;
        while (d >= Max) d -= 360.0;
        return d;
    }

    /// <summary>
    /// True if any value lies below the canonical minimum (i.e. the data was stored in a
    /// -180..180 branch and should be re-wrapped to match the model).
    /// </summary>
    public static bool NeedsRewrap(IEnumerable<double> deltas)
    {
        if (deltas == null) return false;
        foreach (var d in deltas)
            if (!double.IsNaN(d) && !double.IsInfinity(d) && d < Min) return true;
        return false;
    }
}
