#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>A box around a feature in a camera frame: its center and size, in pixels.</summary>
public readonly record struct FeatureBox(double X, double Y, double Width, double Height);

/// <summary>
/// A boxed feature of a camera frame, for <see cref="TemplateMatcher.Find"/>. It keeps the frame it came from, so
/// <see cref="Rotated"/> can turn it with the sample (an R-θ stage turns the chuck as it moves).
/// </summary>
public sealed class FeatureTemplate
{
    private readonly GrayFrame? _source;
    private readonly double _cx, _cy;

    internal FeatureTemplate(byte[] pixels, int width, int height, GrayFrame? source = null, double cx = 0, double cy = 0)
    {
        Pixels = pixels;
        Width = width;
        Height = height;
        _source = source;
        _cx = cx;
        _cy = cy;
        double mean = 0;
        foreach (byte b in pixels) mean += b;
        mean /= pixels.Length;
        double var = 0;
        foreach (byte b in pixels) var += (b - mean) * (b - mean);
        StdDev = Math.Sqrt(var / pixels.Length);
    }

    internal byte[] Pixels { get; }

    /// <summary>Size (camera pixels; odd).</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>Contrast of the patch (gray levels): a featureless patch cannot be found again.</summary>
    public double StdDev { get; }

    /// <summary>
    /// The feature as it looks turned by <paramref name="angle"/> (radians, in the image), resampled from its frame:
    /// the box's corners take in what surrounds the feature there, which turns with it.
    /// </summary>
    public FeatureTemplate Rotated(double angle)
    {
        if (_source is not { } f || Math.Abs(angle) < 1e-6) return this;
        double c = Math.Cos(angle), s = Math.Sin(angle), hx = (Width - 1) / 2.0, hy = (Height - 1) / 2.0;
        var px = new byte[Width * Height];
        for (int j = 0; j < Height; j++)
            for (int i = 0; i < Width; i++)
            {
                // The turned picture at offset o shows what the frame had at R(−angle)·o.
                double dx = i - hx, dy = j - hy;
                px[j * Width + i] = Sample(f, _cx + c * dx + s * dy, _cy - s * dx + c * dy);
            }
        return new FeatureTemplate(px, Width, Height);
    }

    /// <summary>
    /// The feature as it looks after the image map <paramref name="a"/> (row by row, 2×2), resampled from its frame:
    /// the picture at offset o shows the frame at A⁻¹·o. A chuck turn seen by a camera that looks at an angle is a
    /// turn with a shear (M·R·M⁻¹), which <see cref="Rotated"/> can't show.
    /// </summary>
    public FeatureTemplate Warped(double[] a)
    {
        if (_source is not { } f) return this;
        double det = a[0] * a[3] - a[1] * a[2];
        if (Math.Abs(det) < 1e-9) return this;
        double i00 = a[3] / det, i01 = -a[1] / det, i10 = -a[2] / det, i11 = a[0] / det;
        double hx = (Width - 1) / 2.0, hy = (Height - 1) / 2.0;
        var px = new byte[Width * Height];
        for (int j = 0; j < Height; j++)
            for (int i = 0; i < Width; i++)
            {
                double dx = i - hx, dy = j - hy;
                px[j * Width + i] = Sample(f, _cx + i00 * dx + i01 * dy, _cy + i10 * dx + i11 * dy);
            }
        return new FeatureTemplate(px, Width, Height);
    }

    private static byte Sample(GrayFrame f, double x, double y)
    {
        x = Math.Clamp(x, 0, f.Width - 1.001);
        y = Math.Clamp(y, 0, f.Height - 1.001);
        int x0 = (int)x, y0 = (int)y;
        double ax = x - x0, ay = y - y0;
        int i = y0 * f.Width + x0;
        double top = f.Pixels[i] * (1 - ax) + f.Pixels[i + 1] * ax;
        double bottom = f.Pixels[i + f.Width] * (1 - ax) + f.Pixels[i + f.Width + 1] * ax;
        return (byte)Math.Round(top * (1 - ay) + bottom * ay);
    }
}

/// <summary>
/// Finds a boxed feature again after the stage moves: normalized cross-correlation, a coarse pass on a reduced
/// image over the search area, refined at full resolution with a sub-pixel peak.
/// </summary>
public static class TemplateMatcher
{
    /// <summary>The smallest box side worth matching (pixels).</summary>
    public const int MinBoxSide = 9;

    /// <summary>The box a plain click makes (pixels): a square about an eighth of the frame's short side.</summary>
    public static int SuggestedHalfSize(int width, int height) => Math.Clamp(Math.Min(width, height) / 16, 12, 48);

    public static int SuggestedHalfSize(GrayFrame f) => SuggestedHalfSize(f.Width, f.Height);

    /// <summary>The square patch centered on (x, y) (pixels), or null when it does not fit inside the frame.</summary>
    public static FeatureTemplate? Extract(GrayFrame f, double x, double y, int half) =>
        Extract(f, new FeatureBox(x, y, 2 * half + 1, 2 * half + 1));

    /// <summary>The boxed patch (odd sides, at least <see cref="MinBoxSide"/>), or null when it does not fit inside the frame.</summary>
    public static FeatureTemplate? Extract(GrayFrame f, FeatureBox box)
    {
        int hw = Math.Max(MinBoxSide / 2, (int)Math.Round(box.Width / 2)), hh = Math.Max(MinBoxSide / 2, (int)Math.Round(box.Height / 2));
        int cx = (int)Math.Round(box.X), cy = (int)Math.Round(box.Y), w = 2 * hw + 1, h = 2 * hh + 1;
        if (cx - hw < 0 || cy - hh < 0 || cx + hw >= f.Width || cy + hh >= f.Height) return null;
        var px = new byte[w * h];
        for (int j = 0; j < h; j++)
            Buffer.BlockCopy(f.Pixels, (cy - hh + j) * f.Width + cx - hw, px, j * w, w);
        return new FeatureTemplate(px, w, h, f, cx, cy);
    }

    /// <summary>
    /// The template's center in the frame, searched within <paramref name="radius"/> pixels of (cx, cy):
    /// position (pixels) and correlation (1 = identical); null when the area is too small to search.
    /// </summary>
    public static (double X, double Y, double Score)? Find(GrayFrame f, FeatureTemplate t, double cx, double cy, double radius)
    {
        int tw = t.Width, th = t.Height, hw = tw / 2, hh = th / 2;
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius) - hw), x1 = Math.Min(f.Width - tw, (int)Math.Ceiling(cx + radius) - hw);
        int y0 = Math.Max(0, (int)Math.Floor(cy - radius) - hh), y1 = Math.Min(f.Height - th, (int)Math.Ceiling(cy + radius) - hh);
        if (x1 < x0 || y1 < y0) return null;

        int d = Reduction(t);
        var coarse = Coarse(f, t, d, out int rtw, out int rth, out int fw, out int fh);
        int bx = -1, by = -1;
        double best = double.NegativeInfinity;
        for (int y = y0 / d; y <= Math.Min(fh - rth, y1 / d); y++)
            for (int x = x0 / d; x <= Math.Min(fw - rtw, x1 / d); x++)
            {
                double s = coarse.At(x, y);
                if (s > best) { best = s; bx = x; by = y; }
            }
        if (bx < 0) return null;
        return Refine(f, t, bx * d, by * d, d);
    }

    /// <summary>
    /// How well the feature matches anywhere else in the frame: the best correlation at places whose box doesn't
    /// overlap its own (centered on (x, y)). Near 1 means the frame holds a copy, so following it can jump to the copy.
    /// </summary>
    public static double RepeatScore(GrayFrame f, FeatureTemplate t, double x, double y)
    {
        int tw = t.Width, th = t.Height;
        int d = Reduction(t);
        var coarse = Coarse(f, t, d, out int rtw, out int rth, out int fw, out int fh);
        double ox = x - tw / 2, oy = y - th / 2;   // the feature's own top-left (pixels)
        var candidates = new List<(double Score, int X, int Y)>();
        for (int j = 0; j <= fh - rth; j++)
            for (int i = 0; i <= fw - rtw; i++)
            {
                if (Math.Abs(i * d - ox) < tw && Math.Abs(j * d - oy) < th) continue;
                double s = coarse.At(i, j);
                if (s > 0.4) candidates.Add((s, i, j));
            }
        double worst = 0;
        foreach (var (_, i, j) in candidates.OrderByDescending(c => c.Score).Take(5))
            if (Refine(f, t, i * d, j * d, d) is { } hit && (Math.Abs(hit.X - x) >= tw || Math.Abs(hit.Y - y) >= th))
                worst = Math.Max(worst, hit.Score);
        return worst;
    }

    private static int Reduction(FeatureTemplate t)
    {
        int side = Math.Min(t.Width, t.Height);
        return side >= 40 ? 4 : side >= 16 ? 2 : 1;
    }

    private static Ncc Coarse(GrayFrame f, FeatureTemplate t, int d, out int rtw, out int rth, out int fw, out int fh)
    {
        var fs = Reduce(f.Pixels, f.Width, f.Height, d, out fw, out fh);
        var ts = Reduce(t.Pixels, t.Width, t.Height, d, out rtw, out rth);
        return new Ncc(fs, fw, fh, ts, rtw, rth);
    }

    /// <summary>Full resolution around a coarse hit (top-left, pixels), with a sub-pixel peak: the center and score.</summary>
    private static (double X, double Y, double Score)? Refine(GrayFrame f, FeatureTemplate t, int x, int y, int d)
    {
        int tw = t.Width, th = t.Height;
        int fx0 = Math.Max(0, x - d - 1), fx1 = Math.Min(f.Width - tw, x + d + 1);
        int fy0 = Math.Max(0, y - d - 1), fy1 = Math.Min(f.Height - th, y + d + 1);
        if (fx1 < fx0 || fy1 < fy0) return null;
        // Only the frame around the search, and the peak's neighbours, goes into the correlation: the whole of a large
        // frame (in doubles, with its integral images) would be over 100 MB on every call.
        int cx0 = Math.Max(0, fx0 - 1), cx1 = Math.Min(f.Width - tw, fx1 + 1);
        int cy0 = Math.Max(0, fy0 - 1), cy1 = Math.Min(f.Height - th, fy1 + 1);
        int cw = cx1 - cx0 + tw, ch = cy1 - cy0 + th;
        var crop = new double[cw * ch];
        for (int j = 0; j < ch; j++)
        {
            int src = (cy0 + j) * f.Width + cx0, dst = j * cw;
            for (int i = 0; i < cw; i++) crop[dst + i] = f.Pixels[src + i];
        }
        var fine = new Ncc(crop, cw, ch, ToDoubles(t.Pixels), tw, th);
        double At(int i, int j) => fine.At(i - cx0, j - cy0);   // frame positions
        int px = fx0, py = fy0;
        double best = double.NegativeInfinity;
        for (int j = fy0; j <= fy1; j++)
            for (int i = fx0; i <= fx1; i++)
            {
                double s = At(i, j);
                if (s > best) { best = s; px = i; py = j; }
            }

        // Sub-pixel: a parabola through the peak and its neighbours, in each direction.
        double sx = 0, sy = 0;
        if (px > 0 && px < f.Width - tw) sx = Vertex(At(px - 1, py), best, At(px + 1, py));
        if (py > 0 && py < f.Height - th) sy = Vertex(At(px, py - 1), best, At(px, py + 1));
        return (px + tw / 2 + sx, py + th / 2 + sy, best);
    }

    private static double Vertex(double a, double b, double c)
    {
        double den = a - 2 * b + c;
        return den < 0 ? Math.Clamp(0.5 * (a - c) / den, -0.5, 0.5) : 0;
    }

    private static double[] ToDoubles(byte[] b)
    {
        var d = new double[b.Length];
        for (int i = 0; i < b.Length; i++) d[i] = b[i];
        return d;
    }

    private static double[] Reduce(byte[] src, int w, int h, int d, out int rw, out int rh)
    {
        rw = w / d;
        rh = h / d;
        var r = new double[rw * rh];
        double norm = 1.0 / (d * d);
        for (int y = 0; y < rh; y++)
            for (int x = 0; x < rw; x++)
            {
                double s = 0;
                for (int j = 0; j < d; j++)
                {
                    int row = (y * d + j) * w + x * d;
                    for (int i = 0; i < d; i++) s += src[row + i];
                }
                r[y * rw + x] = s * norm;
            }
        return r;
    }

    /// <summary>Normalized cross-correlation of a template at any position, window sums from integral images.</summary>
    private sealed class Ncc
    {
        private readonly double[] _img, _tpl, _sum, _sq;
        private readonly int _w, _h, _tw, _th;
        private readonly double _tNorm;

        public Ncc(double[] img, int w, int h, double[] tpl, int tw, int th)
        {
            _img = img; _w = w; _h = h; _tw = tw; _th = th;
            double mean = 0;
            foreach (double v in tpl) mean += v;
            mean /= tpl.Length;
            _tpl = new double[tpl.Length];
            double ss = 0;
            for (int i = 0; i < tpl.Length; i++) { _tpl[i] = tpl[i] - mean; ss += _tpl[i] * _tpl[i]; }
            _tNorm = Math.Sqrt(ss);

            _sum = new double[(w + 1) * (h + 1)];
            _sq = new double[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                double rs = 0, rq = 0;
                for (int x = 0; x < w; x++)
                {
                    double v = img[y * w + x];
                    rs += v; rq += v * v;
                    _sum[(y + 1) * (w + 1) + x + 1] = _sum[y * (w + 1) + x + 1] + rs;
                    _sq[(y + 1) * (w + 1) + x + 1] = _sq[y * (w + 1) + x + 1] + rq;
                }
            }
        }

        private double Box(double[] a, int x, int y)
        {
            int w1 = _w + 1;
            return a[(y + _th) * w1 + x + _tw] - a[y * w1 + x + _tw] - a[(y + _th) * w1 + x] + a[y * w1 + x];
        }

        public double At(int x, int y)
        {
            double s = Box(_sum, x, y), q = Box(_sq, x, y);
            double var = q - s * s / (_tw * _th);
            if (var <= 1e-9 || _tNorm <= 1e-9) return 0;
            double c = 0;
            for (int j = 0; j < _th; j++)
            {
                int row = (y + j) * _w + x, trow = j * _tw;
                for (int i = 0; i < _tw; i++) c += _tpl[trow + i] * _img[row + i];
            }
            return c / (_tNorm * Math.Sqrt(var));
        }
    }
}
