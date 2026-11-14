#nullable disable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Wafer-map surface through scattered measurement points: natural-neighbour (Sibson) interpolation on the
/// Delaunay triangulation of the points.
///
/// Each location is a weighted average of its natural neighbours, the weights being the areas their Voronoi cells
/// would lose to the location. So the surface passes exactly through every measured value, never leaves the range
/// of its neighbours (no overshoot or RBF "waffle"), and is smooth everywhere except at the measured points
/// themselves (no triangle creases, unlike linear interpolation; no inverse-distance cusps). Between the outer points
/// and the substrate edge (outside the triangulated hull) a location takes the value of the nearest point on the hull
/// boundary, which is where the interpolation meets the hull. Evaluation is safe from several threads once built.
///
/// Very dense maps (more than <see cref="MaxTriangulatedPoints"/>) and degenerate sets (all points on a line) use a
/// Gaussian-weighted local average instead (sigma 1.5 point spacings), which at that density is only a fine blur.
/// Returns null for fewer than two finite points or more than <see cref="MaxPoints"/>.
/// </summary>
public sealed class MapSurfaceInterpolator
{
    /// <summary>Beyond this the O(n) per-query average gets slow; callers fall back to a simpler method.</summary>
    public const int MaxPoints = 20000;

    /// <summary>Largest map triangulated (the straightforward triangulation is O(n²)).</summary>
    public const int MaxTriangulatedPoints = 5000;

    private const double SigmaSpacings = 1.5;
    private const int MaxCavity = 128;

    // Points (coincident points merged, values averaged).
    private readonly double[] _px, _py, _pv;
    private readonly int _m;

    // Delaunay triangles (counter-clockwise), their circumcircles, the neighbour across the edge opposite each corner
    // (-1 on the hull), a uniform grid of candidate triangles per cell, and the hull boundary edges.
    private readonly int[] _tv;              // 3 per triangle
    private readonly int[] _tn;              // 3 per triangle
    private readonly double[] _ccx, _ccy, _cr2;
    private readonly List<int>[] _cells;
    private readonly double _gx0, _gy0, _gcw, _gch;
    private readonly int _gn;
    private readonly (int A, int B)[] _hull;
    private readonly double _snap2;          // squared distance at which a location is "at" a measured point
    private readonly double _nudge;          // offset used where the natural-neighbour weights are degenerate

    // Gaussian fallback.
    private readonly double _invTwoSigma2, _meanV;

    private MapSurfaceInterpolator(double[] px, double[] py, double[] pv, int m, int[] tv, (int, int)[] hull, double span)
    {
        _px = px; _py = py; _pv = pv; _m = m;
        _tv = tv; _hull = hull;
        int nt = tv.Length / 3;
        _snap2 = Math.Pow(1e-9 * span, 2);
        _nudge = 1e-7 * span;

        _ccx = new double[nt]; _ccy = new double[nt]; _cr2 = new double[nt];
        for (int t = 0; t < nt; t++)
        {
            Circumcenter(px[tv[3 * t]], py[tv[3 * t]], px[tv[3 * t + 1]], py[tv[3 * t + 1]], px[tv[3 * t + 2]], py[tv[3 * t + 2]], out double ux, out double uy);
            _ccx[t] = ux; _ccy[t] = uy;
            _cr2[t] = (px[tv[3 * t]] - ux) * (px[tv[3 * t]] - ux) + (py[tv[3 * t]] - uy) * (py[tv[3 * t]] - uy);
        }

        // Neighbours across each edge.
        _tn = new int[3 * nt];
        var owner = new Dictionary<(int, int), int>();
        for (int t = 0; t < nt; t++)
            for (int j = 0; j < 3; j++)
            {
                int a = tv[3 * t + (j + 1) % 3], b = tv[3 * t + (j + 2) % 3];
                var key = a < b ? (a, b) : (b, a);
                _tn[3 * t + j] = -1;
                if (owner.TryGetValue(key, out int slot))
                {
                    _tn[3 * t + j] = slot / 3;
                    _tn[slot] = t;
                }
                else owner[key] = 3 * t + j;
            }

        // Candidate triangles per grid cell (by bounding box).
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < m; i++)
        {
            minX = Math.Min(minX, px[i]); maxX = Math.Max(maxX, px[i]);
            minY = Math.Min(minY, py[i]); maxY = Math.Max(maxY, py[i]);
        }
        _gn = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(nt / 2.0)));
        _gx0 = minX; _gy0 = minY;
        _gcw = Math.Max(1e-12, (maxX - minX) / _gn);
        _gch = Math.Max(1e-12, (maxY - minY) / _gn);
        _cells = new List<int>[_gn * _gn];
        for (int t = 0; t < nt; t++)
        {
            int a = tv[3 * t], b = tv[3 * t + 1], c = tv[3 * t + 2];
            int cx0 = Cell(Math.Min(px[a], Math.Min(px[b], px[c])), _gx0, _gcw), cx1 = Cell(Math.Max(px[a], Math.Max(px[b], px[c])), _gx0, _gcw);
            int cy0 = Cell(Math.Min(py[a], Math.Min(py[b], py[c])), _gy0, _gch), cy1 = Cell(Math.Max(py[a], Math.Max(py[b], py[c])), _gy0, _gch);
            for (int cy = cy0; cy <= cy1; cy++)
                for (int cx = cx0; cx <= cx1; cx++)
                    (_cells[cy * _gn + cx] ??= new List<int>()).Add(t);
        }
    }

    private MapSurfaceInterpolator(double[] px, double[] py, double[] pv, int m, double sigma, double meanV)
    {
        _px = px; _py = py; _pv = pv; _m = m;
        _invTwoSigma2 = 1.0 / (2.0 * sigma * sigma);
        _meanV = meanV;
    }

    private int Cell(double v, double v0, double w) => Math.Clamp((int)((v - v0) / w), 0, _gn - 1);

    /// <summary>
    /// Builds the surface for the given point locations/values (non-finite values are ignored). Returns null when
    /// there are fewer than two usable points (constant surfaces are handled by the caller) or more than
    /// <see cref="MaxPoints"/>.
    /// </summary>
    public static MapSurfaceInterpolator Build(IReadOnlyList<(double X, double Y)> points, double[] values)
    {
        if (points == null || values == null || points.Count != values.Length) return null;

        // Finite values; points at the same location (within 1e-9 of the span) merged with their mean.
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity, minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            minX = Math.Min(minX, points[i].X); maxX = Math.Max(maxX, points[i].X);
            minY = Math.Min(minY, points[i].Y); maxY = Math.Max(maxY, points[i].Y);
        }
        double span = Math.Max(maxX - minX, maxY - minY);
        double tol = Math.Max(1e-12, 1e-9 * span);
        var index = new Dictionary<(long, long), int>();
        var px = new List<double>(); var py = new List<double>(); var sum = new List<double>(); var cnt = new List<int>();
        for (int i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            var key = ((long)Math.Round(points[i].X / tol), (long)Math.Round(points[i].Y / tol));
            if (index.TryGetValue(key, out int k)) { sum[k] += values[i]; cnt[k]++; continue; }
            index[key] = px.Count;
            px.Add(points[i].X); py.Add(points[i].Y); sum.Add(values[i]); cnt.Add(1);
        }
        int m = px.Count;
        if (m < 2 || m > MaxPoints) return null;
        var ax = px.ToArray(); var ay = py.ToArray();
        var av = new double[m];
        double mean = 0;
        for (int i = 0; i < m; i++) { av[i] = sum[i] / cnt[i]; mean += av[i]; }
        mean /= m;

        if (m >= 3 && m <= MaxTriangulatedPoints && Triangulate(ax, ay, out var tv, out var hull))
            return new MapSurfaceInterpolator(ax, ay, av, m, tv, hull, span);

        double spanX = Math.Max(1e-9, maxX - minX), spanY = Math.Max(1e-9, maxY - minY);
        double sigma = SigmaSpacings * Math.Sqrt(spanX * spanY / m);
        if (!(sigma > 0) || !double.IsFinite(sigma)) sigma = 1.0;
        return new MapSurfaceInterpolator(ax, ay, av, m, sigma, mean);
    }

    /// <summary>The surface at (x, y).</summary>
    public double Evaluate(double x, double y)
    {
        if (_tv == null) return Gaussian(x, y);

        int t0 = Locate(x, y);
        if (t0 < 0) return HullValue(x, y);
        for (int j = 0; j < 3; j++)
        {
            int v = _tv[3 * t0 + j];
            double dx = x - _px[v], dy = y - _py[v];
            if (dx * dx + dy * dy <= _snap2) return _pv[v];
        }
        if (Sibson(t0, x, y, out double value)) return value;

        // Degenerate only exactly on a line through two neighbours (e.g. a pixel on a diagonal of a pattern with
        // points on that diagonal): the surface is continuous, so evaluate a hair's breadth away instead.
        double d = _nudge;
        if (Sibson(t0, x + d, y + 0.5 * d, out value) || Sibson(t0, x - 0.5 * d, y + d, out value)) return value;
        return Linear(t0, x, y);
    }

    /// <summary>A triangle containing (x, y), or -1 outside the triangulation.</summary>
    private int Locate(double x, double y)
    {
        int cx = (int)Math.Floor((x - _gx0) / _gcw), cy = (int)Math.Floor((y - _gy0) / _gch);
        if (cx < 0 || cx >= _gn || cy < 0 || cy >= _gn || _cells[cy * _gn + cx] is not { } list) return -1;
        foreach (int t in list)
        {
            Barycentric(t, x, y, out double l1, out double l2, out double l3);
            const double e = -1e-9;
            if (l1 >= e && l2 >= e && l3 >= e) return t;
        }
        return -1;
    }

    private void Barycentric(int t, double x, double y, out double l1, out double l2, out double l3)
    {
        int a = _tv[3 * t], b = _tv[3 * t + 1], c = _tv[3 * t + 2];
        double det = (_py[b] - _py[c]) * (_px[a] - _px[c]) + (_px[c] - _px[b]) * (_py[a] - _py[c]);
        l1 = ((_py[b] - _py[c]) * (x - _px[c]) + (_px[c] - _px[b]) * (y - _py[c])) / det;
        l2 = ((_py[c] - _py[a]) * (x - _px[c]) + (_px[a] - _px[c]) * (y - _py[c])) / det;
        l3 = 1 - l1 - l2;
    }

    private double Linear(int t, double x, double y)
    {
        Barycentric(t, x, y, out double l1, out double l2, out double l3);
        return l1 * _pv[_tv[3 * t]] + l2 * _pv[_tv[3 * t + 1]] + l3 * _pv[_tv[3 * t + 2]];
    }

    /// <summary>
    /// Sibson's natural-neighbour value at q = (x, y) inside triangle <paramref name="t0"/>. The triangles whose
    /// circumcircle contains q (the cavity q's insertion would open) are found by walking neighbours from t0. For each
    /// cavity triangle with circumcentre c and corners v0..v2, let g_j be the circumcentre of q and the two corners
    /// other than v_j; corner v_j then gains cross(g_{j+1} - c, g_{j+2} - c), and these sums are the areas its
    /// Voronoi cell loses to q (Watson's formulation). False when the cavity is degenerate (the caller falls back to
    /// linear interpolation on t0).
    /// </summary>
    private bool Sibson(int t0, double x, double y, out double value)
    {
        value = 0;
        Span<int> cavity = stackalloc int[MaxCavity];
        Span<int> ids = stackalloc int[MaxCavity];
        Span<double> w = stackalloc double[MaxCavity];
        int nc = 0, nv = 0;
        cavity[nc++] = t0;
        for (int k = 0; k < nc; k++)
        {
            int t = cavity[k];
            for (int j = 0; j < 3; j++)
            {
                int u = _tn[3 * t + j];
                if (u < 0 || cavity[..nc].Contains(u)) continue;
                double dx = x - _ccx[u], dy = y - _ccy[u];
                if (dx * dx + dy * dy >= _cr2[u]) continue;
                if (nc == MaxCavity) return false;
                cavity[nc++] = u;
            }
        }

        Span<double> gx = stackalloc double[3], gy = stackalloc double[3];
        for (int k = 0; k < nc; k++)
        {
            int t = cavity[k];
            for (int j = 0; j < 3; j++)
            {
                int a = _tv[3 * t + (j + 1) % 3], b = _tv[3 * t + (j + 2) % 3];
                if (!Circumcenter(_px[a], _py[a], _px[b], _py[b], x, y, out gx[j], out gy[j])) return false;
            }
            double cx = _ccx[t], cy = _ccy[t];
            for (int j = 0; j < 3; j++)
            {
                int j1 = (j + 1) % 3, j2 = (j + 2) % 3;
                double area = (gx[j1] - cx) * (gy[j2] - cy) - (gx[j2] - cx) * (gy[j1] - cy);
                int v = _tv[3 * t + j];
                int slot = ids[..nv].IndexOf(v);
                if (slot < 0)
                {
                    if (nv == MaxCavity) return false;
                    slot = nv++;
                    ids[slot] = v;
                    w[slot] = 0;
                }
                w[slot] += area;
            }
        }

        double sw = 0, swv = 0;
        for (int i = 0; i < nv; i++) { sw += w[i]; swv += w[i] * _pv[ids[i]]; }
        if (!(sw > 0) || !double.IsFinite(swv)) return false;
        value = swv / sw;
        return true;
    }

    /// <summary>Outside the triangulated hull: the value at the nearest point on its boundary.</summary>
    private double HullValue(double x, double y)
    {
        double best = double.MaxValue, value = _pv[0];
        foreach (var (a, b) in _hull)
        {
            double ex = _px[b] - _px[a], ey = _py[b] - _py[a];
            double len2 = ex * ex + ey * ey;
            double s = len2 > 0 ? Math.Clamp(((x - _px[a]) * ex + (y - _py[a]) * ey) / len2, 0, 1) : 0;
            double dx = _px[a] + s * ex - x, dy = _py[a] + s * ey - y;
            double d2 = dx * dx + dy * dy;
            if (d2 < best) { best = d2; value = _pv[a] + s * (_pv[b] - _pv[a]); }
        }
        return value;
    }

    private double Gaussian(double x, double y)
    {
        double sumW = 0, sumWV = 0;
        for (int k = 0; k < _m; k++)
        {
            double dx = x - _px[k], dy = y - _py[k];
            double w = Math.Exp(-(dx * dx + dy * dy) * _invTwoSigma2);
            sumW += w;
            sumWV += w * _pv[k];
        }
        // Far from every point (weights underflow) fall back to the global mean rather than divide by 0.
        return sumW > 1e-300 ? sumWV / sumW : _meanV;
    }

    /// <summary>Circumcentre of three points; false when they are (nearly) collinear.</summary>
    private static bool Circumcenter(double ax, double ay, double bx, double by, double cx, double cy, out double ux, out double uy)
    {
        double bxr = bx - ax, byr = by - ay, cxr = cx - ax, cyr = cy - ay;
        double den = 2 * (bxr * cyr - byr * cxr);
        double scale = Math.Max(bxr * bxr + byr * byr, cxr * cxr + cyr * cyr);
        if (Math.Abs(den) <= 1e-14 * scale) { ux = uy = double.NaN; return false; }
        double b2 = bxr * bxr + byr * byr, c2 = cxr * cxr + cyr * cyr;
        ux = ax + (cyr * b2 - byr * c2) / den;
        uy = ay + (bxr * c2 - cxr * b2) / den;
        return true;
    }

    /// <summary>
    /// Delaunay triangulation (Bowyer-Watson: insert each point, remove the triangles whose circumcircle contains it,
    /// re-fan the cavity), corners counter-clockwise. False when no triangle remains (all points on a line).
    /// </summary>
    private static bool Triangulate(double[] x, double[] y, out int[] tv, out (int, int)[] hull)
    {
        int n = x.Length;
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            minX = Math.Min(minX, x[i]); maxX = Math.Max(maxX, x[i]);
            minY = Math.Min(minY, y[i]); maxY = Math.Max(maxY, y[i]);
        }
        double d = Math.Max(maxX - minX, maxY - minY), mx = (minX + maxX) / 2, my = (minY + maxY) / 2;

        // Working arrays: the points followed by a super-triangle far outside them.
        var vx = new double[n + 3]; var vy = new double[n + 3];
        Array.Copy(x, vx, n); Array.Copy(y, vy, n);
        vx[n] = mx - 100 * d; vy[n] = my - 100 * d;
        vx[n + 1] = mx + 100 * d; vy[n + 1] = my - 100 * d;
        vx[n + 2] = mx; vy[n + 2] = my + 100 * d;

        var tris = new List<(int A, int B, int C, double Cx, double Cy, double R2)> { Make(n, n + 1, n + 2) };
        var edges = new Dictionary<(int, int), int>();
        for (int p = 0; p < n; p++)
        {
            edges.Clear();
            for (int t = tris.Count - 1; t >= 0; t--)
            {
                var tr = tris[t];
                double dx = vx[p] - tr.Cx, dy = vy[p] - tr.Cy;
                if (dx * dx + dy * dy > tr.R2 * (1 + 1e-12)) continue;
                AddEdge(edges, tr.A, tr.B); AddEdge(edges, tr.B, tr.C); AddEdge(edges, tr.C, tr.A);
                tris[t] = tris[^1];
                tris.RemoveAt(tris.Count - 1);
            }
            foreach (var (e, c) in edges)
                if (c == 1) tris.Add(Make(e.Item1, e.Item2, p));
        }

        var keep = new List<int>();
        foreach (var t in tris)
        {
            if (t.A >= n || t.B >= n || t.C >= n) continue;
            double cross = (vx[t.B] - vx[t.A]) * (vy[t.C] - vy[t.A]) - (vy[t.B] - vy[t.A]) * (vx[t.C] - vx[t.A]);
            if (cross == 0) continue;
            keep.Add(t.A);
            if (cross > 0) { keep.Add(t.B); keep.Add(t.C); } else { keep.Add(t.C); keep.Add(t.B); }
        }
        tv = keep.ToArray();

        // Hull boundary: edges used by exactly one remaining triangle.
        edges.Clear();
        for (int t = 0; t < tv.Length; t += 3) { AddEdge(edges, tv[t], tv[t + 1]); AddEdge(edges, tv[t + 1], tv[t + 2]); AddEdge(edges, tv[t + 2], tv[t]); }
        var h = new List<(int, int)>();
        foreach (var (e, c) in edges) if (c == 1) h.Add(e);
        hull = h.ToArray();
        return tv.Length > 0;

        (int, int, int, double, double, double) Make(int a, int b, int c)
        {
            if (!Circumcenter(vx[a], vy[a], vx[b], vy[b], vx[c], vy[c], out double ux, out double uy))
                return (a, b, c, vx[a], vy[a], double.PositiveInfinity);   // degenerate: always "contains"
            return (a, b, c, ux, uy, (vx[a] - ux) * (vx[a] - ux) + (vy[a] - uy) * (vy[a] - uy));
        }

        static void AddEdge(Dictionary<(int, int), int> e, int a, int b)
        {
            var key = a < b ? (a, b) : (b, a);
            e[key] = e.TryGetValue(key, out int c) ? c + 1 : 1;
        }
    }
}
