#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The "best" legend spot inside a plot frame (like matplotlib's loc="best"): 25 candidate spots — the corners first
/// (upper right, upper left, lower right, lower left), then along the edges, then the interior — each scored by what it
/// would cover: the curve length, the markers and the in-plot labels under it. The first clear spot in that order
/// wins; when none is clear, the least-covered spot. Pure geometry, in the plot's pixel coordinates (y down).
/// </summary>
public static class LegendPlacement
{
    public readonly record struct Box(double X, double Y, double Width, double Height)
    {
        public double Right => X + Width;
        public double Bottom => Y + Height;
    }

    public sealed record Result(double X, double Y, double Cover);

    /// <param name="frame">The plot frame.</param>
    /// <param name="width">Legend width.</param>
    /// <param name="height">Legend height.</param>
    /// <param name="inset">Distance kept from the frame.</param>
    /// <param name="gap">Clearance kept between the legend and the data.</param>
    /// <param name="lines">Polylines with their half stroke width.</param>
    /// <param name="dots">Marker centers and radii.</param>
    /// <param name="labels">In-plot text boxes (annotations, reference-line labels).</param>
    /// <returns>Null when the legend does not fit inside the frame.</returns>
    public static Result? Best(Box frame, double width, double height, double inset, double gap,
        IReadOnlyList<((double X, double Y)[] Points, double Pad)> lines,
        IReadOnlyList<(double X, double Y, double Radius)> dots,
        IReadOnlyList<Box> labels)
    {
        if (width <= 0 || height <= 0 || width > frame.Width - 2 * inset || height > frame.Height - 2 * inset) return null;

        double[] fx = { 1, 0, 0.5, 0.75, 0.25 };
        double[] fy = { 0, 1, 0.5, 0.25, 0.75 };
        var candidates = new List<(double Fx, double Fy, int Rank)>();
        foreach (double y in fy)
            foreach (double x in fx)
            {
                bool xEdge = x is 0 or 1, yEdge = y is 0 or 1;
                candidates.Add((x, y, xEdge && yEdge ? 0 : xEdge || yEdge ? 1 : 2));
            }

        Result? best = null;
        foreach (var (cx, cy, _) in candidates.OrderBy(c => c.Rank))   // stable: preference order within a rank
        {
            double x0 = frame.X + inset + cx * (frame.Width - 2 * inset - width);
            double y0 = frame.Y + inset + cy * (frame.Height - 2 * inset - height);
            double cover = Cover(x0 - gap, y0 - gap, x0 + width + gap, y0 + height + gap, lines, dots, labels);
            if (best == null || cover < best.Cover - 1e-9)
            {
                best = new Result(x0, y0, cover);
                if (cover <= 0) break;
            }
        }

        return best;
    }

    private static double Cover(double bx0, double by0, double bx1, double by1,
        IReadOnlyList<((double X, double Y)[] Points, double Pad)> lines,
        IReadOnlyList<(double X, double Y, double Radius)> dots,
        IReadOnlyList<Box> labels)
    {
        double cover = 0;
        foreach (var (pts, pad) in lines)
        {
            double ax0 = bx0 - pad, ay0 = by0 - pad, ax1 = bx1 + pad, ay1 = by1 + pad;
            for (int i = 1; i < pts.Length; i++)
            {
                var a = pts[i - 1];
                var b = pts[i];
                if (Math.Max(a.X, b.X) < ax0 || Math.Min(a.X, b.X) > ax1 || Math.Max(a.Y, b.Y) < ay0 || Math.Min(a.Y, b.Y) > ay1)
                    continue;
                cover += ClippedLength(a, b, ax0, ay0, ax1, ay1);
            }
        }

        foreach (var (x, y, r) in dots)
            if (x + r > bx0 && x - r < bx1 && y + r > by0 && y - r < by1)
                cover += 2 * r + 1;

        foreach (var l in labels)
        {
            double w = Math.Min(l.Right, bx1) - Math.Max(l.X, bx0);
            double h = Math.Min(l.Bottom, by1) - Math.Max(l.Y, by0);
            if (w > 0 && h > 0) cover += w * h / Math.Max(1, l.Height);   // as a length, like the curves
        }

        return cover;
    }

    /// <summary>Length of segment a–b inside the rectangle [x0, x1] × [y0, y1] (Liang–Barsky).</summary>
    public static double ClippedLength((double X, double Y) a, (double X, double Y) b, double x0, double y0, double x1, double y1)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double t0 = 0, t1 = 1;

        bool Clip(double p, double q)
        {
            if (p == 0) return q >= 0;
            double t = q / p;
            if (p < 0)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }

            return true;
        }

        if (!Clip(-dx, a.X - x0) || !Clip(dx, x1 - a.X) || !Clip(-dy, a.Y - y0) || !Clip(dy, y1 - a.Y)) return 0;
        return (t1 - t0) * Math.Sqrt(dx * dx + dy * dy);
    }
}
