#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// The points of a mapping profile, in sample coordinates (mm, +Y away from the operator, the flat at −Y).
/// A port of the instrument's <c>FSapp::PatRedrawClick</c> (FS-1 <c>Trans.cpp</c>), kept literal — the same loops,
/// truncations, tolerances and point order — so FS Studio measures exactly the points the instrument would.
/// FS Studio's own patterns follow the port: the grids set by a number of points, and the sunflower.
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
        if (!(p.EdgeExclusion >= 0) || !double.IsFinite(p.SizeX + p.SizeY + p.EdgeExclusion + p.Spacing + p.Spacing2 + p.FlatWidth + p.HoleDiameter))
            return "Enter a number in every field.";
        if (p.Pattern == MapPatternType.Sunflower && !double.IsFinite(p.SunflowerEdge + p.SunflowerRotation))
            return "Enter a number in every field.";
        if (ByTotal(p, out int total))
        {
            if (total < 1) return "Enter at least 1 point.";
            if (total > MaxPoints) return $"The instrument stops at {MaxPoints:N0} points.";
            if (total > 1 && !(UsableRadius(p) > 0))
                return p.Pattern == MapPatternType.Sunflower ? "The edge exclusion leaves no room for the points." : "The edge exclusion leaves no room for the grid.";
            if (total > 1 && HoleRadius(p) is double r0 && !(UsableRadius(p) >= r0)) return "The center left out leaves no room for the grid.";
            return null;
        }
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
        if (ByTotal(p, out _)) return SolveTotal(p).Points;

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

    // ---------------- Patterns set by the number of points (FS Studio's own) ----------------

    /// <summary>
    /// A pattern set by its number of points: the points; the spacing that gives them (mm; the sunflower's is the
    /// mean distance from a point to its nearest neighbor); and how many of a sunflower's points are on its edge ring.
    /// </summary>
    public sealed record TotalGrid(List<MapPatternPoint> Points, double Spacing, int EdgePoints = 0);

    /// <summary>
    /// True for a pattern set by its number of points (<see cref="MapRecipe.TotalPoints"/>): the sunflower always,
    /// a square, rectangular or polar grid when it has one.
    /// </summary>
    public static bool ByTotal(MapRecipe p, out int total)
    {
        total = p.TotalPoints ?? 0;
        return p.Pattern == MapPatternType.Sunflower
            || p.TotalPoints is not null && p.Pattern is MapPatternType.SquareGrid or MapPatternType.RectangularGrid or MapPatternType.PolarGrid;
    }

    /// <summary>
    /// The pattern type as the instrument knows it, for its pattern files and map files: the sunflower is not one of
    /// its types, so there its points are discrete points.
    /// </summary>
    public static MapPatternType InstrumentPattern(MapRecipe p) =>
        p.Pattern == MapPatternType.Sunflower ? MapPatternType.DiscretePoints : p.Pattern;

    /// <summary>
    /// The layout that comes closest to the number of points:
    /// <list type="bullet">
    /// <item>Square and rectangular grids: one spacing in X and Y, the lattice centered on a point or half a step off.</item>
    /// <item>Polar grid: evenly spaced rings, the outer one on the edge exclusion; each ring's points about one ring
    /// spacing apart (scaled a little, the same on every ring, to land on the number), so the density is even.</item>
    /// <item>Sunflower: exactly the number of points (<see cref="SolveSunflower"/>).</item>
    /// </list>
    /// </summary>
    public static TotalGrid SolveTotal(MapRecipe p)
    {
        ByTotal(p, out int n);
        if (n <= 1) return new TotalGrid(new List<MapPatternPoint> { new(0, 0) }, 0);
        return p.Pattern switch
        {
            MapPatternType.Sunflower => SolveSunflower(p, n),
            MapPatternType.PolarGrid => SolvePolar(p, n),
            _ => SolveCartesian(p, n),
        };
    }

    /// <summary>The usable half-size (mm): a circle's radius inside the edge exclusion, or a rectangle's shorter half side.</summary>
    private static double UsableRadius(MapRecipe p) =>
        (p.Substrate == MapSubstrate.Rectangle ? .5 * Math.Min(p.SizeX, p.SizeY) : .5 * p.SizeX) - p.EdgeExclusion;

    /// <summary>A polar grid's innermost ring radius when its center is left out (mm), else null.</summary>
    private static double? HoleRadius(MapRecipe p) =>
        p.Pattern == MapPatternType.PolarGrid && p.Substrate == MapSubstrate.Circle && p.HoleDiameter > 0 && p.HoleDiameter < p.SizeX
            ? .5 * p.HoleDiameter + p.EdgeExclusion
            : null;

    private static bool AboveFlat(MapRecipe p, double y) =>
        !(p.Substrate == MapSubstrate.Circle && p.HasFlat) || y >= -(.5 * p.SizeX - p.EdgeExclusion - p.FlatWidth);

    private static TotalGrid SolveCartesian(MapRecipe p, int n)
    {
        bool circle = p.Substrate == MapSubstrate.Circle;
        double r = .5 * p.SizeX - p.EdgeExclusion, hw = .5 * p.SizeX - p.EdgeExclusion, hh = .5 * p.SizeY - p.EdgeExclusion;
        double area = circle ? Math.PI * r * r : 4 * hw * Math.Max(hh, 0);
        double s0 = Math.Sqrt(Math.Max(area, 1e-9) / n);

        bool Inside(double x, double y) =>
            (circle ? Math.Sqrt(x * x + y * y) <= r + .0001 : Math.Abs(x) <= hw + .0001 && Math.Abs(y) <= hh + .0001) && AboveFlat(p, y);

        // Serpentine rows from the top, as the instrument's grids run: the count (rows stop once past cap), and the
        // points into pts when given (the search below only counts, so it builds no lists).
        int Points(double s, double half, int cap, List<MapPatternPoint>? pts)
        {
            int count = 0;
            int m = (int)(Math.Max(r, Math.Max(hw, hh)) / s) + 1, dir = 1;
            for (int j = m; j >= -m - 1 && count <= cap; j--)
            {
                for (int k = -m - 1; k <= m; k++)
                {
                    double x = (k + half) * dir * s, y = (j + half) * s;
                    if (Inside(x, y)) { count++; pts?.Add(new MapPatternPoint(x, y)); }
                }
                dir = -dir;
            }
            return count;
        }

        // The count only falls as the spacing grows, a step at a time: scan the spacings around the even-area guess.
        double bestS = s0, bestHalf = 0;
        int bestErr = int.MaxValue;
        double bestLog = double.MaxValue;
        for (int i = 0; i <= 1200; i++)
        {
            double s = s0 * Math.Exp(Math.Log(0.3) + i * Math.Log(10.0) / 1200);   // 0.3 s0 to 3 s0
            foreach (double half in new[] { 0.0, 0.5 })
            {
                int count = Points(s, half, 2 * n + 10, null);
                int err = Math.Abs(count - n);
                double lg = Math.Abs(Math.Log(s / s0)) + half * 1e-6;   // ties: nearest the even-area guess, a center point first
                if (err < bestErr || err == bestErr && lg < bestLog) { bestErr = err; bestLog = lg; bestS = s; bestHalf = half; }
            }
        }
        var grid = new List<MapPatternPoint>();
        Points(bestS, bestHalf, MaxPoints, grid);
        return new TotalGrid(grid, bestS);
    }

    private static TotalGrid SolvePolar(MapRecipe p, int n)
    {
        double rOut = UsableRadius(p);
        double? hole = HoleRadius(p);
        double rIn = hole ?? 0;
        if (hole is not null && rOut - rIn < 1e-3)
        {
            // No room for more than one ring: all the points on it.
            var ring = new List<MapPatternPoint>();
            for (int t = 0; t < n; t++)
            {
                double a = 2 * Math.PI * t / n, y = rIn * Math.Cos(a);
                if (AboveFlat(p, y)) ring.Add(new MapPatternPoint(rIn * Math.Sin(a), y));
            }
            return new TotalGrid(ring, 0);
        }

        // Ring radii: K rings out to the edge exclusion (from the hole's edge when there is one).
        double[] Rings(int k) => hole is null
            ? Enumerable.Range(1, k).Select(i => rOut * i / k).ToArray()
            : k == 1 ? new[] { rIn } : Enumerable.Range(0, k).Select(i => rIn + (rOut - rIn) * i / (k - 1)).ToArray();
        double Step(double[] rings) => rings.Length > 1 ? rings[1] - rings[0] : hole is null ? rOut : Math.Max(rOut - rIn, 1e-9);
        int OnRing(double ringR, double step, double c) => Math.Max(1, (int)Math.Round(2 * Math.PI * ringR * c / step));

        int Count(double[] rings, double c)
        {
            double step = Step(rings);
            int count = hole is null && AboveFlat(p, 0) ? 1 : 0;
            foreach (double ringR in rings)
            {
                int m = OnRing(ringR, step, c);
                if (!(p.Substrate == MapSubstrate.Circle && p.HasFlat)) { count += m; continue; }
                for (int t = 0; t < m; t++) if (AboveFlat(p, ringR * Math.Cos(2 * Math.PI * t / m))) count++;
            }
            return count;
        }

        // Rings near the even-density guess, each with the point density along the rings scaled to land on n.
        // About π·K² points for K rings; with the density scaled 0.6 to 1.6, K stays within about ±35 % of that guess.
        int k0 = Math.Max(1, (int)Math.Round(Math.Sqrt(n / Math.PI)));
        int bestK = k0, bestErr = int.MaxValue;
        double bestC = 1, bestLog = double.MaxValue;
        for (int k = Math.Max(1, (int)(0.7 * k0) - 1); k <= (int)Math.Ceiling(1.35 * k0) + 1; k++)
        {
            var rings = Rings(k);
            for (int i = 0; i <= 300; i++)
            {
                double c = Math.Exp(Math.Log(0.6) + i * Math.Log(1.6 / 0.6) / 300);   // 0.6 to 1.6
                int err = Math.Abs(Count(rings, c) - n);
                double lg = Math.Abs(Math.Log(c));
                if (err < bestErr || err == bestErr && lg < bestLog) { bestErr = err; bestLog = lg; bestK = k; bestC = c; }
            }
        }

        var best = Rings(bestK);
        double bestStep = Step(best);
        var pts = new List<MapPatternPoint>();
        if (hole is null && AboveFlat(p, 0)) pts.Add(new MapPatternPoint(0, 0));
        foreach (double ringR in best)
        {
            int m = OnRing(ringR, bestStep, bestC);
            for (int t = 0; t < m; t++)
            {
                double a = 2 * Math.PI * t / m, x = ringR * Math.Sin(a), y = ringR * Math.Cos(a);
                if (AboveFlat(p, y)) pts.Add(new MapPatternPoint(x, y));
            }
        }
        return new TotalGrid(pts, bestStep);
    }

    // ---------------- Sunflower (FS Studio's own) ----------------

    /// <summary>The golden angle, π(3 − √5) = 137.508°.</summary>
    private static readonly double GoldenAngle = Math.PI * (3 - Math.Sqrt(5));

    /// <summary>
    /// The width of the ring bands a sunflower is measured in, in mean point spacings (√ of the area per point).
    /// Over 5 to 3,000 points a width of 1.3 to 1.5 gives the least stage travel: 1.06 spacings a move on average
    /// (1.12 with an edge ring), where the shortest tour a 2-opt search found takes about 1.03 (1.09). In the
    /// spiral's own order a move averages 4.9 spacings at 49 points and 22 at 1,000.
    /// </summary>
    private const double SunflowerBand = 1.4;

    /// <summary>
    /// The sunflower pattern: Vogel's golden-angle spiral, point for point as the Python script the pattern was
    /// requested with gives it (wafer_vogel.py: the same x and y for the same number of points, edge ring and rotation).
    /// <list type="bullet">
    /// <item>Point i of m sits at radius R·√((i + ½)/m), R the usable radius, so every point has the same share of the
    /// area; each is turned the golden angle from the one before, so none line up in rows or spokes.</item>
    /// <item>With an edge ring (<see cref="MapRecipe.SunflowerEdge"/>, Rogers' sunflower with a boundary) the outermost
    /// round(α·√m) points sit on the edge exclusion itself and the others close up to it.</item>
    /// <item>With a wafer flat the points below its line are left out, and more are laid out until the number asked
    /// for remain.</item>
    /// </list>
    /// The measuring order is FS Studio's own. In the spiral's order every move swings 137.5° around the wafer, so the
    /// points are taken in ring bands outward from the center, each band clockwise, starting with the point nearest
    /// the center and each band from that point's direction.
    /// </summary>
    private static TotalGrid SolveSunflower(MapRecipe p, int n)
    {
        n = Math.Min(n, MaxPoints);

        // A wafer flat: the share of the points it leaves says how many more to lay out for n to remain. Each step
        // adds a little less than that, so the count comes up to n from below; when the last point added brings
        // one too many, the lowest point, the one nearest the flat, goes.
        int m = n, most = 20 * n + 100;
        var pts = SunflowerPoints(p, m);
        while (pts.Count > 0 && pts.Count < n && m < most)
        {
            m = (int)Math.Min(most, m + Math.Max(1L, (long)(0.9 * (n - pts.Count) * m / pts.Count)));
            pts = SunflowerPoints(p, m);
        }
        if (pts.Count > n) pts = pts.OrderByDescending(q => q.Y).Take(n).ToList();
        if (pts.Count == 0) return new TotalGrid(pts, 0);

        // Ring bands: the mean spacing is R·√(π/m), so the usable radius is √(m/π) spacings.
        double radius = UsableRadius(p);
        int bands = Math.Max(1, (int)Math.Round(Math.Sqrt(m / Math.PI) / SunflowerBand));
        double width = radius / bands;
        var first = pts.MinBy(q => q.X * q.X + q.Y * q.Y)!;
        double start = Math.Atan2(first.X, first.Y);   // from +Y toward +X: clockwise on the wafer as it is drawn
        var ordered = pts
            .Select(q =>
            {
                double turn = Math.Atan2(q.X, q.Y) - start;
                if (turn < 0) turn += 2 * Math.PI;
                int band = Math.Min(bands - 1, (int)(Math.Sqrt(q.X * q.X + q.Y * q.Y) / width));
                return (Point: q, Band: band, Turn: turn);
            })
            .OrderBy(t => t.Band).ThenBy(t => t.Turn)
            .Select(t => t.Point)
            .ToList();

        // On the edge ring: at the usable radius itself (the others stay at least half a point's area inside it).
        int onEdge = p.SunflowerEdge > 0 ? ordered.Count(q => q.X * q.X + q.Y * q.Y >= radius * radius * (1 - 1e-9)) : 0;
        return new TotalGrid(ordered, MeanNeighborDistance(ordered), onEdge);
    }

    /// <summary>A sunflower of <paramref name="m"/> points in the spiral's own order, without those below a wafer flat.</summary>
    private static List<MapPatternPoint> SunflowerPoints(MapRecipe p, int m)
    {
        double radius = UsableRadius(p), rot = p.SunflowerRotation * ToRad;
        // On the edge exclusion: round(α·√m) points, at most all but one.
        int b = p.SunflowerEdge > 0 ? (int)Math.Min(Math.Round(p.SunflowerEdge * Math.Sqrt(m)), m - 1) : 0;
        var pts = new List<MapPatternPoint>(m);
        for (int i = 0; i < m; i++)
        {
            double r = b == 0 ? radius * Math.Sqrt((i + 0.5) / m)
                : i >= m - b ? radius
                : radius * Math.Sqrt(i + 0.5) / Math.Sqrt(m - (b + 1) / 2.0);
            double t = i * GoldenAngle + rot;
            double x = r * Math.Cos(t), y = r * Math.Sin(t);
            if (AboveFlat(p, y)) pts.Add(new MapPatternPoint(x, y));
        }
        return pts;
    }

    /// <summary>The mean distance from a point to its nearest neighbor (mm).</summary>
    private static double MeanNeighborDistance(List<MapPatternPoint> pts)
    {
        int n = pts.Count;
        if (n < 2) return 0;
        var x = new double[n];
        var y = new double[n];
        var nearest = new double[n];
        for (int i = 0; i < n; i++) { x[i] = pts[i].X; y[i] = pts[i].Y; nearest[i] = double.MaxValue; }
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                double dx = x[i] - x[j], dy = y[i] - y[j], d = dx * dx + dy * dy;
                if (d < nearest[i]) nearest[i] = d;
                if (d < nearest[j]) nearest[j] = d;
            }
        double sum = 0;
        foreach (double d in nearest) sum += Math.Sqrt(d);
        return sum / n;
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
