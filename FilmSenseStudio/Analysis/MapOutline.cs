#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Auto-detects a sample outline from a map's measurement locations: the convex hull of the
/// points, expanded outward by a small edge margin (a fraction of the typical point spacing).
/// A hull that is circular within tolerance becomes an exact least-squares circle (round wafers
/// render as true circles); anything else becomes the offset hull with rounded corners
/// (Chaikin smoothing), which handles rectangular and irregular rasters. The result is a closed
/// polygon in data coordinates used by the 2D map heatmap mask/perimeter and the 3D surface mask.
/// </summary>
public static class MapOutline
{
    /// <summary>Fraction of the median nearest-neighbor spacing added around the outermost points.</summary>
    private const double EdgeMarginFraction = 0.6;

    /// <summary>Max relative radius deviation of hull vertices for the hull to count as a circle.</summary>
    private const double CircleTolerance = 0.07;

    /// <summary>
    /// Computes the outline polygon, or (null, null) for degenerate point sets (&lt; 3 points or
    /// collinear). When the outline is a circle, <paramref name="circleCx"/>/<paramref name="circleCy"/>/
    /// <paramref name="circleR"/> carry its exact expanded center/radius (radius &lt;= 0 otherwise),
    /// so renderers can draw an analytic circle instead of the sampled polygon.
    /// </summary>
    public static (double[] X, double[] Y) Compute(IReadOnlyList<MapPoint> points,
        out double circleCx, out double circleCy, out double circleR)
    {
        circleCx = circleCy = 0;
        circleR = -1;

        if (points == null || points.Count < 3) return (null, null);

        var pts = points.Select(p => (p.X, p.Y)).Distinct().ToList();
        if (pts.Count < 3) return (null, null);

        var hull = ConvexHull(pts);
        if (hull.Count < 3) return (null, null);

        double margin = EdgeMarginFraction * MedianNearestNeighbor(pts);
        if (margin <= 0)
        {
            double ext = Math.Max(pts.Max(p => Math.Abs(p.Item1)), pts.Max(p => Math.Abs(p.Item2)));
            margin = Math.Max(1e-6, 0.02 * ext);
        }

        // Round sample: hull vertices sit on a common circle -> exact expanded circle.
        var (cx, cy, r) = FitCircle(hull);
        if (hull.Count >= 6 && r > 0 &&
            hull.Max(p => Math.Abs(Dist(p, (cx, cy)) - r)) <= CircleTolerance * r)
        {
            circleCx = cx;
            circleCy = cy;
            circleR = r + margin;

            const int segments = 72;
            var xs = new double[segments];
            var ys = new double[segments];
            for (int i = 0; i < segments; i++)
            {
                double a = 2.0 * Math.PI * i / segments;
                xs[i] = cx + (r + margin) * Math.Cos(a);
                ys[i] = cy + (r + margin) * Math.Sin(a);
            }

            return (xs, ys);
        }

        // General sample: hull edges pushed outward by the margin, corners rounded.
        var offset = OffsetConvex(hull, margin);
        var smooth = Chaikin(Chaikin(offset));
        return (smooth.Select(p => p.Item1).ToArray(), smooth.Select(p => p.Item2).ToArray());
    }

    /// <summary>Point-in-closed-polygon test (ray casting); the polygon is the (X, Y) vertex arrays.</summary>
    public static bool Contains(double[] xs, double[] ys, double x, double y)
    {
        int n = xs.Length;
        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            if ((ys[i] > y) != (ys[j] > y) &&
                x < (xs[j] - xs[i]) * (y - ys[i]) / (ys[j] - ys[i]) + xs[i])
                inside = !inside;
        }

        return inside;
    }

    // ---- Geometry helpers -------------------------------------------------

    /// <summary>Convex hull (Andrew monotone chain), counter-clockwise, no collinear vertices.</summary>
    private static List<(double, double)> ConvexHull(List<(double, double)> pts)
    {
        var sorted = pts.OrderBy(p => p.Item1).ThenBy(p => p.Item2).ToList();
        int n = sorted.Count;
        var hull = new List<(double, double)>(2 * n);

        for (int i = 0; i < n; i++) // lower
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], sorted[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(sorted[i]);
        }

        int lower = hull.Count + 1;
        for (int i = n - 2; i >= 0; i--) // upper
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], sorted[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(sorted[i]);
        }

        hull.RemoveAt(hull.Count - 1); // last == first
        return hull;
    }

    private static double Cross((double, double) o, (double, double) a, (double, double) b)
        => (a.Item1 - o.Item1) * (b.Item2 - o.Item2) - (a.Item2 - o.Item2) * (b.Item1 - o.Item1);

    private static double Dist((double, double) a, (double, double) b)
        => Math.Sqrt((a.Item1 - b.Item1) * (a.Item1 - b.Item1) + (a.Item2 - b.Item2) * (a.Item2 - b.Item2));

    private static double MedianNearestNeighbor(List<(double, double)> pts)
    {
        var nn = new List<double>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            double best = double.PositiveInfinity;
            for (int j = 0; j < pts.Count; j++)
            {
                if (j == i) continue;
                double d = Dist(pts[i], pts[j]);
                if (d < best) best = d;
            }

            if (double.IsFinite(best)) nn.Add(best);
        }

        if (nn.Count == 0) return 0;
        nn.Sort();
        return nn[nn.Count / 2];
    }

    /// <summary>Least-squares (Kåsa) circle fit: x² + y² + D·x + E·y + F = 0.</summary>
    private static (double cx, double cy, double r) FitCircle(List<(double, double)> pts)
    {
        double sxx = 0, sxy = 0, syy = 0, sx = 0, sy = 0;
        double sxz = 0, syz = 0, sz = 0;
        int n = pts.Count;
        foreach (var (x, y) in pts)
        {
            double z = x * x + y * y;
            sxx += x * x; sxy += x * y; syy += y * y;
            sx += x; sy += y;
            sxz += x * z; syz += y * z; sz += z;
        }

        // Solve [sxx sxy sx; sxy syy sy; sx sy n] · [D E F]ᵀ = -[sxz syz sz]ᵀ.
        double[,] a = { { sxx, sxy, sx }, { sxy, syy, sy }, { sx, sy, n } };
        double[] b = { -sxz, -syz, -sz };
        if (!Solve3(a, b, out double D, out double E, out double F)) return (0, 0, -1);

        double cx = -D / 2.0, cy = -E / 2.0;
        double r2 = cx * cx + cy * cy - F;
        return r2 > 0 ? (cx, cy, Math.Sqrt(r2)) : (0, 0, -1);
    }

    private static bool Solve3(double[,] a, double[] b, out double x0, out double x1, out double x2)
    {
        x0 = x1 = x2 = 0;
        for (int c = 0; c < 3; c++)
        {
            int piv = c;
            for (int r = c + 1; r < 3; r++)
                if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
            if (Math.Abs(a[piv, c]) < 1e-12) return false;
            if (piv != c)
            {
                for (int k = c; k < 3; k++) (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
                (b[c], b[piv]) = (b[piv], b[c]);
            }

            for (int r = 0; r < 3; r++)
            {
                if (r == c) continue;
                double f = a[r, c] / a[c, c];
                for (int k = c; k < 3; k++) a[r, k] -= f * a[c, k];
                b[r] -= f * b[c];
            }
        }

        x0 = b[0] / a[0, 0];
        x1 = b[1] / a[1, 1];
        x2 = b[2] / a[2, 2];
        return true;
    }

    /// <summary>Each edge of the CCW convex polygon moved outward by the margin, vertices re-intersected.</summary>
    private static List<(double, double)> OffsetConvex(List<(double, double)> poly, double margin)
    {
        int n = poly.Count;
        var result = new List<(double, double)>(n);
        for (int i = 0; i < n; i++)
        {
            var pPrev = poly[(i - 1 + n) % n];
            var p = poly[i];
            var pNext = poly[(i + 1) % n];

            // Offset lines of the two edges meeting at p (outward normal of a CCW edge = (dy, -dx)).
            var (a1, d1) = OffsetEdge(pPrev, p, margin);
            var (a2, d2) = OffsetEdge(p, pNext, margin);

            double det = d1.Item1 * d2.Item2 - d1.Item2 * d2.Item1;
            if (Math.Abs(det) < 1e-12)
            {
                // Near-collinear edges: shift the vertex along the shared normal.
                double len = Dist(pPrev, pNext);
                double nx = (pNext.Item2 - pPrev.Item2) / len, ny = -(pNext.Item1 - pPrev.Item1) / len;
                result.Add((p.Item1 + margin * nx, p.Item2 + margin * ny));
                continue;
            }

            double t = ((a2.Item1 - a1.Item1) * d2.Item2 - (a2.Item2 - a1.Item2) * d2.Item1) / det;
            result.Add((a1.Item1 + t * d1.Item1, a1.Item2 + t * d1.Item2));
        }

        return result;
    }

    private static ((double, double) origin, (double, double) dir) OffsetEdge(
        (double, double) p, (double, double) q, double margin)
    {
        double dx = q.Item1 - p.Item1, dy = q.Item2 - p.Item2;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-12) return (p, (1, 0));
        double nx = dy / len, ny = -dx / len; // outward for CCW winding
        return ((p.Item1 + margin * nx, p.Item2 + margin * ny), (dx / len, dy / len));
    }

    /// <summary>One round of closed-polygon Chaikin corner cutting (each edge → its 1/4 and 3/4 points).</summary>
    private static List<(double, double)> Chaikin(List<(double, double)> poly)
    {
        int n = poly.Count;
        var result = new List<(double, double)>(2 * n);
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            result.Add((0.75 * a.Item1 + 0.25 * b.Item1, 0.75 * a.Item2 + 0.25 * b.Item2));
            result.Add((0.25 * a.Item1 + 0.75 * b.Item1, 0.25 * a.Item2 + 0.75 * b.Item2));
        }

        return result;
    }
}
