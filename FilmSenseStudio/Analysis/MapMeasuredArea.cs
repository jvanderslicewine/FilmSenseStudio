#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The part of a substrate a map being measured already covers: the convex hull of the measured points, widened
/// by half the point spacing (a lone point is a small disc, two points a band). A live map is colored only there.
/// </summary>
public sealed class MapMeasuredArea
{
    private readonly double[] _hx, _hy;   // hull, counterclockwise (1 or 2 points when degenerate)
    private readonly double _pad;

    private MapMeasuredArea(double[] hx, double[] hy, double pad)
    {
        _hx = hx;
        _hy = hy;
        _pad = pad;
    }

    /// <summary>How far beyond the hull the colors reach (mm).</summary>
    public double Pad => _pad;

    /// <param name="n">Points used from the front of <paramref name="x"/> and <paramref name="y"/>.</param>
    /// <param name="substrateSize">The diameter (or width), which bounds the margin: 1–10 % of it.</param>
    public static MapMeasuredArea? From(double[] x, double[] y, int n, double substrateSize)
    {
        if (n <= 0) return null;
        var pts = new List<(double X, double Y)>(n);
        for (int i = 0; i < n; i++) pts.Add((x[i], y[i]));
        var hull = Hull(pts);

        // Typical spacing: from the hull's area per point, or along a line of points.
        double area = 0, perimeter = 0;
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            area += a.X * b.Y - b.X * a.Y;
            perimeter += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        }
        area = Math.Abs(area) / 2;
        double size = substrateSize > 0 ? substrateSize : 1;
        double spacing = n < 2 ? 0.06 * size
            : area > 1e-9 * size * size ? Math.Sqrt(area / n)
            : perimeter / 2 / (n - 1);
        double pad = Math.Clamp(0.5 * spacing, 0.01 * size, 0.1 * size);
        return new MapMeasuredArea(hull.Select(p => p.X).ToArray(), hull.Select(p => p.Y).ToArray(), pad);
    }

    /// <summary>0 outside the area, 1 inside, fading over <paramref name="feather"/> at its edge.</summary>
    public double Coverage(double x, double y, double feather) =>
        Math.Clamp((_pad - Distance(x, y)) / Math.Max(feather, 1e-12) + 0.5, 0.0, 1.0);

    /// <summary>Distance from the hull (0 inside it).</summary>
    public double Distance(double x, double y)
    {
        int h = _hx.Length;
        if (h == 1) return Math.Sqrt((x - _hx[0]) * (x - _hx[0]) + (y - _hy[0]) * (y - _hy[0]));

        bool inside = h >= 3;
        double best = double.PositiveInfinity;
        for (int i = 0; i < h; i++)
        {
            int j = (i + 1) % h;
            if (h == 2 && i == 1) break;   // a segment has one edge
            double ex = _hx[j] - _hx[i], ey = _hy[j] - _hy[i];
            if (inside && ex * (y - _hy[i]) - ey * (x - _hx[i]) < 0) inside = false;   // right of a counterclockwise edge
            double len2 = ex * ex + ey * ey;
            double t = len2 > 0 ? Math.Clamp(((x - _hx[i]) * ex + (y - _hy[i]) * ey) / len2, 0, 1) : 0;
            double dx = x - (_hx[i] + t * ex), dy = y - (_hy[i] + t * ey);
            best = Math.Min(best, dx * dx + dy * dy);
        }
        return inside ? 0 : Math.Sqrt(best);
    }

    /// <summary>Andrew's monotone chain, counterclockwise; collinear points leave just the two ends.</summary>
    private static List<(double X, double Y)> Hull(List<(double X, double Y)> p)
    {
        var s = p.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (s.Count < 3) return s;
        static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(double X, double Y)>();
        foreach (var q in s)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], q) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(q);
        }
        int lower = hull.Count + 1;
        for (int i = s.Count - 2; i >= 0; i--)
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], s[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(s[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }
}
