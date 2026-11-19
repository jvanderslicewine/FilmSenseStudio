#nullable enable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// The points of a mapping profile, in sample coordinates (mm, +Y away from the operator, the flat at −Y).
/// A port of the instrument's <c>FSapp::PatRedrawClick</c> (FS-1 <c>Trans.cpp</c>), kept literal — the same loops,
/// truncations, tolerances and point order — so FS Studio measures exactly the points the instrument would.
/// </summary>
public static class ScanPatternGenerator
{
    /// <summary>The instrument's <c>MaxScanPts</c>.</summary>
    public const int MaxPoints = 10000;

    private const double ToRad = Math.PI / 180;

    /// <summary>Why the profile cannot make points, or null.</summary>
    public static string? Validate(MapRecipe p)
    {
        if (p.Pattern == MapPatternType.DiscretePoints)
            return p.Points.Count == 0 ? "Add at least one point." : null;
        if (!(p.SizeX > 0)) return p.Substrate == MapSubstrate.Circle ? "Enter the diameter." : "Enter the width.";
        if (p.Substrate == MapSubstrate.Rectangle && !(p.SizeY > 0)) return "Enter the height.";
        if (!(p.EdgeExclusion >= 0) || !double.IsFinite(p.SizeX + p.SizeY + p.EdgeExclusion + p.Spacing + p.Spacing2 + p.FlatWidth))
            return "Enter a number in every field.";
        if (ByPointsAcross(p, out int across))
        {
            if (across < 1) return "Enter at least 1 point across.";
            if (across > 1 && !(p.SizeX - 2 * p.EdgeExclusion > 0)) return "The edge exclusion leaves no room for the grid.";
        }
        else if (p.Pattern < MapPatternType.Points25 && !(p.Spacing > 0)) return "The point spacing must be more than 0.";
        if (p.Pattern == MapPatternType.RectangularGrid && !(p.Spacing2 > 0)) return "The Y spacing must be more than 0.";
        // A negative increment is the instrument's "−incr.count" half-ring form, which only rings around a hole use.
        if (p.Pattern == MapPatternType.PolarGrid && !(p.Spacing2 > 0 || p.Spacing2 < 0 && SubY(p) > 0 && p.Substrate == MapSubstrate.Circle))
            return "The θ increment must be more than 0.";
        return null;
    }

    public static List<MapPatternPoint> Generate(MapRecipe p)
    {
        if (p.Pattern == MapPatternType.DiscretePoints) return new List<MapPatternPoint>(p.Points);
        if (Validate(p) is not null) return new List<MapPatternPoint>();

        int subType = (int)p.Substrate, patType = (int)p.Pattern;
        double subX = p.SizeX, subY = SubY(p), excl = p.EdgeExclusion;
        double ptSpace = GridSpacing(p), ptSpace2 = p.Spacing2;
        var pts = new List<MapPatternPoint>();
        void Add(double x, double y) => pts.Add(new MapPatternPoint(x, y));
        bool Full() => pts.Count >= MaxPoints;

        double s = .5 * subX; if (subType == 1 && subY > subX) s = .5 * subY;
        s -= excl;
        int n, n2;

        // Square grid by points across (FS Studio's own): an even count is the same lattice shifted half a step,
        // so the grid stays centered with no point at the center; one point is just the center.
        bool across = ByPointsAcross(p, out int nAcross);
        double half = across && nAcross % 2 == 0 ? 0.5 : 0;

        if (across && nAcross == 1)
        {
            Add(0, 0);
        }
        else if (patType == 0 || patType == 1)
        {
            n2 = n = (int)(s / ptSpace + 1); if (patType == 1) n = (int)(s / ptSpace2 + 1);
            int dir = 1;
            for (int j = n; j >= -n; j--)
            {
                for (int i = -n2; i <= n2; i++)
                {
                    double x = (i + half) * dir * ptSpace;
                    double y = patType == 0 ? (j + half) * ptSpace : j * ptSpace2;
                    if (subType == 0)
                    {
                        if (Math.Sqrt(x * x + y * y) <= s + .0001) Add(x, y);
                    }
                    else if (Math.Abs(x) <= .5 * subX - excl + .0001 && Math.Abs(y) <= .5 * subY - excl + .0001)
                    {
                        Add(x, y);
                    }
                    if (Full()) break;
                }
                if (Full()) break;
                dir *= -1;
            }
        }
        else if (patType == 2)
        {
            if (subType == 0 && subY > 0)
            {
                // Rings outward from the hole's edge, alternating direction when the increment is "−incr.count"
                // (−30.07 = seven points 30° apart, 0…180°).
                double sr = .5 * subX - excl;
                bool dir = true;
                for (double r = .5 * subY + excl; r <= sr + .0001; r += ptSpace)
                {
                    if (ptSpace2 < 0)
                    {
                        double incr = (int)(-ptSpace2);
                        int count = (int)((-ptSpace2 - incr) * 100 + .1);
                        for (int i = 0; i < count; i++)
                        {
                            double t = dir ? i * incr : (count - 1) * incr - i * incr;
                            Add(r * Math.Sin(t * ToRad), r * Math.Cos(t * ToRad));
                            if (Full()) break;
                        }
                    }
                    else
                    {
                        for (double t = 0; t < 360 - .0001; t += ptSpace2)
                        {
                            Add(r * Math.Sin(t * ToRad), r * Math.Cos(t * ToRad));
                            if (Full()) break;
                        }
                    }
                    dir = !dir;
                    if (Full()) break;
                }
            }
            else
            {
                Add(0, 0);
                double sr = .5 * subX - excl;
                if (subType == 1 && subY < subX) sr = .5 * subY - excl;
                for (double r = ptSpace; r <= sr + .0001; r += ptSpace)
                {
                    for (double t = 0; t < 360 - .0001; t += ptSpace2)
                    {
                        Add(r * Math.Sin(t * ToRad), r * Math.Cos(t * ToRad));
                        if (Full()) break;
                    }
                    if (Full()) break;
                }
            }
        }
        else if (patType == 3)
        {
            // Both lines pass through the center, so the instrument measures it twice.
            n = (int)((subType == 0 ? .5 * subX - excl : .5 * subY - excl) / ptSpace);
            for (int i = n; i >= -n; i--) Add(0, i * ptSpace);
            if (subType == 1) n = (int)((.5 * subX - excl) / ptSpace);
            for (int i = n; i >= -n; i--) Add(i * ptSpace, 0);
        }
        else if (patType == 4)
        {
            n = (int)((subType == 0 ? .5 * subX - excl : .5 * subY - excl) / ptSpace);
            for (int i = n; i >= -n; i--) Add(0, i * ptSpace);
        }
        else if (patType == 5)
        {
            n = (int)((.5 * subX - excl) / ptSpace);
            for (int i = n; i >= -n; i--) Add(i * ptSpace, 0);
        }
        else if (patType >= 6)
        {
            double sr = .5 * subX - excl;
            if (subType == 1 && subY < subX) sr = .5 * subY - excl;
            int nRings = 3 + (patType - 6);
            sr /= nRings - 1.0;
            Add(0, 0);
            for (int r = 1; r < nRings; r++)
                for (int t = 1; t <= 8 * r; t++)
                    Add(r * sr * Math.Sin(2 * Math.PI * t / (8.0 * r)), r * sr * Math.Cos(2 * Math.PI * t / (8.0 * r)));
        }

        if (subType == 0 && p.HasFlat)
        {
            double flatExcl = .5 * subX - excl - p.FlatWidth;
            pts.RemoveAll(q => q.Y < -flatExcl);
        }
        return pts;
    }

    /// <summary>True for a square grid set by points across (<see cref="MapRecipe.GridPointsAcross"/>).</summary>
    public static bool ByPointsAcross(MapRecipe p, out int across)
    {
        across = p.GridPointsAcross ?? 0;
        return p.Pattern == MapPatternType.SquareGrid && p.GridPointsAcross is not null;
    }

    /// <summary>
    /// The grid step (mm): the spacing, or for points across, the step that puts that many points in the widest
    /// row. That row spans the usable width; on a circle with an even count the widest rows sit half a step off
    /// center, so their end points are on the edge-exclusion circle instead.
    /// </summary>
    public static double GridSpacing(MapRecipe p)
    {
        if (!ByPointsAcross(p, out int n) || n < 2) return p.Spacing;
        double usable = p.SizeX - 2 * p.EdgeExclusion;
        return p.Substrate == MapSubstrate.Circle && n % 2 == 0
            ? usable / Math.Sqrt((n - 1.0) * (n - 1.0) + 1)
            : usable / (n - 1);
    }

    /// <summary>
    /// The instrument's SubY: a rectangle's height, or the hole of a polar grid on a circle
    /// (SetWaferPattParms drops a hole as big as the wafer).
    /// </summary>
    public static double SubY(MapRecipe p) =>
        p.Substrate == MapSubstrate.Rectangle ? p.SizeY
        : p.Pattern == MapPatternType.PolarGrid && p.HoleDiameter < p.SizeX ? Math.Max(0, p.HoleDiameter)
        : 0;

    /// <summary>
    /// Where the pattern's origin goes on the stage, as TransScanThread works it out from the stage position when
    /// the map starts.
    /// </summary>
    public static (double X, double Y) Origin(MapRecipe p, IReadOnlyList<MapPatternPoint> points, double stageX, double stageY) =>
        p.Offset switch
        {
            MapPatternOffset.CenterAtCurrentPosition => (stageX, stageY),
            MapPatternOffset.FirstPointAtCurrentPosition when points.Count > 0 => (stageX - points[0].X, stageY - points[0].Y),
            MapPatternOffset.Custom => (p.OffsetX, p.OffsetY),
            _ => (0, 0),
        };
}
