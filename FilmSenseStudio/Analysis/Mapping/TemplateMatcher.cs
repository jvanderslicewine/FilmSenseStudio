#nullable enable
using System;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>A square patch of a camera frame around a picked feature, for <see cref="TemplateMatcher.Find"/>.</summary>
public sealed class FeatureTemplate
{
    internal FeatureTemplate(byte[] pixels, int size)
    {
        Pixels = pixels;
        Size = size;
        double mean = 0;
        foreach (byte b in pixels) mean += b;
        mean /= pixels.Length;
        double var = 0;
        foreach (byte b in pixels) var += (b - mean) * (b - mean);
        StdDev = Math.Sqrt(var / pixels.Length);
    }

    internal byte[] Pixels { get; }

    /// <summary>Side length (camera pixels; odd).</summary>
    public int Size { get; }

    /// <summary>Contrast of the patch (gray levels): a featureless patch cannot be found again.</summary>
    public double StdDev { get; }
}

/// <summary>
/// Finds a picked feature again after the stage moves: normalized cross-correlation, a coarse pass on a
/// 4×-reduced image over the search area, refined at full resolution with a sub-pixel peak.
/// </summary>
public static class TemplateMatcher
{
    /// <summary>A patch size that suits the frame: about a sixteenth of its short side.</summary>
    public static int SuggestedHalfSize(GrayFrame f) => Math.Clamp(Math.Min(f.Width, f.Height) / 16, 12, 48);

    /// <summary>The patch centered on (x, y) (pixels), or null when it does not fit inside the frame.</summary>
    public static FeatureTemplate? Extract(GrayFrame f, double x, double y, int half)
    {
        int cx = (int)Math.Round(x), cy = (int)Math.Round(y), size = 2 * half + 1;
        if (cx - half < 0 || cy - half < 0 || cx + half >= f.Width || cy + half >= f.Height) return null;
        var px = new byte[size * size];
        for (int j = 0; j < size; j++)
            Buffer.BlockCopy(f.Pixels, (cy - half + j) * f.Width + cx - half, px, j * size, size);
        return new FeatureTemplate(px, size);
    }

    /// <summary>
    /// The template's center in the frame, searched within <paramref name="radius"/> pixels of (cx, cy):
    /// position (pixels) and correlation (1 = identical); null when the area is too small to search.
    /// </summary>
    public static (double X, double Y, double Score)? Find(GrayFrame f, FeatureTemplate t, double cx, double cy, double radius)
    {
        int size = t.Size, half = size / 2;
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius) - half), x1 = Math.Min(f.Width - size, (int)Math.Ceiling(cx + radius) - half);
        int y0 = Math.Max(0, (int)Math.Floor(cy - radius) - half), y1 = Math.Min(f.Height - size, (int)Math.Ceiling(cy + radius) - half);
        if (x1 < x0 || y1 < y0) return null;

        // Coarse: both reduced 4× (2× for a small template).
        int d = size >= 40 ? 4 : 2;
        var fs = Reduce(f.Pixels, f.Width, f.Height, d, out int fw, out int fh);
        var ts = Reduce(t.Pixels, size, size, d, out int tw, out _);
        var coarse = new Ncc(fs, fw, fh, ts, tw);
        int bx = -1, by = -1;
        double best = double.NegativeInfinity;
        for (int y = y0 / d; y <= Math.Min(fh - tw, y1 / d); y++)
            for (int x = x0 / d; x <= Math.Min(fw - tw, x1 / d); x++)
            {
                double s = coarse.At(x, y);
                if (s > best) { best = s; bx = x; by = y; }
            }
        if (bx < 0) return null;

        // Fine: full resolution around the coarse peak.
        var fine = new Ncc(ToDoubles(f.Pixels), f.Width, f.Height, ToDoubles(t.Pixels), size);
        int fx0 = Math.Max(0, bx * d - d - 1), fx1 = Math.Min(f.Width - size, bx * d + d + 1);
        int fy0 = Math.Max(0, by * d - d - 1), fy1 = Math.Min(f.Height - size, by * d + d + 1);
        int px = fx0, py = fy0;
        best = double.NegativeInfinity;
        for (int y = fy0; y <= fy1; y++)
            for (int x = fx0; x <= fx1; x++)
            {
                double s = fine.At(x, y);
                if (s > best) { best = s; px = x; py = y; }
            }

        // Sub-pixel: a parabola through the peak and its neighbours, in each direction.
        double sx = 0, sy = 0;
        if (px > 0 && px < f.Width - size) sx = Vertex(fine.At(px - 1, py), best, fine.At(px + 1, py));
        if (py > 0 && py < f.Height - size) sy = Vertex(fine.At(px, py - 1), best, fine.At(px, py + 1));
        return (px + half + sx, py + half + sy, best);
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

    /// <summary>Normalized cross-correlation of a square template at any position, window sums from integral images.</summary>
    private sealed class Ncc
    {
        private readonly double[] _img, _tpl, _sum, _sq;
        private readonly int _w, _h, _n;
        private readonly double _tNorm;

        public Ncc(double[] img, int w, int h, double[] tpl, int n)
        {
            _img = img; _w = w; _h = h; _n = n;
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
            return a[(y + _n) * w1 + x + _n] - a[y * w1 + x + _n] - a[(y + _n) * w1 + x] + a[y * w1 + x];
        }

        public double At(int x, int y)
        {
            double s = Box(_sum, x, y), q = Box(_sq, x, y);
            double var = q - s * s / (_n * _n);
            if (var <= 1e-9 || _tNorm <= 1e-9) return 0;
            double c = 0;
            for (int j = 0; j < _n; j++)
            {
                int row = (y + j) * _w + x, trow = j * _n;
                for (int i = 0; i < _n; i++) c += _tpl[trow + i] * _img[row + i];
            }
            return c / (_tNorm * Math.Sqrt(var));
        }
    }
}
