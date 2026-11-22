#nullable enable
using System;
using System.Threading.Tasks;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// A camera frame prepared for click-to-move's checks (<see cref="CameraStageServo"/>). It is binned to about 480
/// rows, which bounds the cost; the tolerance is a share of the image, so it stays in reach. The light that is fixed
/// to the camera on a specular sample is taken out. Each pixel becomes its value minus the mean of the unclipped
/// pixels in a box around it, because shading, the lamp's out-of-focus reflection and exposure offsets are smooth on
/// the scale of the box, while marks on the sample (specks, scratches, letters, edges) are not. Clipped pixels
/// (saturated glare, black) show nothing of the sample: they are 0, and left out of the means so glare leaves no ring.
/// </summary>
internal sealed class DetailFrame
{
    /// <summary>At or above this (or at or below <see cref="ClipLow"/>) a pixel is clipped.</summary>
    public const byte ClipHigh = 250, ClipLow = 2;

    private readonly double[] _v, _sum, _sq;
    private readonly bool[] _ok;
    private readonly int[] _bad;   // integral image of the clipped pixels

    private DetailFrame(double[] v, bool[] ok, int width, int height)
    {
        _v = v;
        _ok = ok;
        Width = width;
        Height = height;
        int w1 = width + 1;
        _sum = new double[w1 * (height + 1)];
        _sq = new double[w1 * (height + 1)];
        _bad = new int[w1 * (height + 1)];
        for (int y = 0; y < height; y++)
        {
            double rs = 0, rq = 0;
            int rb = 0;
            for (int x = 0; x < width; x++)
            {
                double a = v[y * width + x];
                rs += a;
                rq += a * a;
                if (!ok[y * width + x]) rb++;
                _sum[(y + 1) * w1 + x + 1] = _sum[y * w1 + x + 1] + rs;
                _sq[(y + 1) * w1 + x + 1] = _sq[y * w1 + x + 1] + rq;
                _bad[(y + 1) * w1 + x + 1] = _bad[y * w1 + x + 1] + rb;
            }
        }
    }

    /// <summary>Working pixels (after binning).</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>Camera pixels per working pixel, for a frame of this size: its short side brought to about 480.</summary>
    public static int BinFor(int width, int height) =>
        Math.Max(1, (int)Math.Round(Math.Min(width, height) / 480.0, MidpointRounding.AwayFromZero));

    /// <summary>The frame binned by <paramref name="bin"/> and high-passed with a <paramref name="box"/>-pixel box (odd, working pixels).</summary>
    public static DetailFrame From(GrayFrame f, int bin, int box)
    {
        int w = f.Width / bin, h = f.Height / bin;
        var g = new double[w * h];
        var ok = new bool[w * h];
        double norm = 1.0 / (bin * bin);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double s = 0;
                bool clipped = false;
                for (int j = 0; j < bin; j++)
                {
                    int row = (y * bin + j) * f.Width + x * bin;
                    for (int i = 0; i < bin; i++)
                    {
                        byte p = f.Pixels[row + i];
                        s += p;
                        clipped |= p >= ClipHigh || p <= ClipLow;
                    }
                }
                g[y * w + x] = s * norm;
                ok[y * w + x] = !clipped;
            }

        // Box means over the unclipped pixels only: integral images of their values and of their count.
        int w1 = w + 1;
        var sum = new double[w1 * (h + 1)];
        var cnt = new int[w1 * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            double rs = 0;
            int rc = 0;
            for (int x = 0; x < w; x++)
            {
                if (ok[y * w + x]) { rs += g[y * w + x]; rc++; }
                sum[(y + 1) * w1 + x + 1] = sum[y * w1 + x + 1] + rs;
                cnt[(y + 1) * w1 + x + 1] = cnt[y * w1 + x + 1] + rc;
            }
        }
        // The band of half a box along the frame's edge is left out: there the box is one-sided, and a slope of light
        // would leave a false edge that pulls matches.
        int hb = box / 2;
        var v = new double[w * h];
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - hb), y1 = Math.Min(h, y + hb + 1);
            for (int x = 0; x < w; x++)
            {
                if (x < hb || y < hb || x >= w - hb || y >= h - hb) ok[y * w + x] = false;
                if (!ok[y * w + x]) continue;
                int x0 = Math.Max(0, x - hb), x1 = Math.Min(w, x + hb + 1);
                double s = sum[y1 * w1 + x1] - sum[y0 * w1 + x1] - sum[y1 * w1 + x0] + sum[y0 * w1 + x0];
                int n = cnt[y1 * w1 + x1] - cnt[y0 * w1 + x1] - cnt[y1 * w1 + x0] + cnt[y0 * w1 + x0];
                v[y * w + x] = g[y * w + x] - s / n;
            }
        }
        return new DetailFrame(v, ok, w, h);
    }

    /// <summary>The value at (x, y) (working pixels), interpolated, and whether it shows the sample (no clipped pixel in reach, inside the frame).</summary>
    public (double Value, bool Ok) Sample(double x, double y)
    {
        if (x < 0 || y < 0 || x > Width - 1 || y > Height - 1) return (0, false);
        int x0 = Math.Min((int)x, Width - 2), y0 = Math.Min((int)y, Height - 2);
        double ax = x - x0, ay = y - y0;
        int i = y0 * Width + x0;
        double top = _v[i] * (1 - ax) + _v[i + 1] * ax;
        double bottom = _v[i + Width] * (1 - ax) + _v[i + Width + 1] * ax;
        return (top * (1 - ay) + bottom * ay, _ok[i] && _ok[i + 1] && _ok[i + Width] && _ok[i + Width + 1]);
    }

    /// <summary>
    /// Zero-mean normalized correlation with the template centered on (cx, cy), over the pixels that show the sample
    /// in both: glare that covers part of the spot lowers nothing and pulls the peak nowhere. NaN where the template
    /// doesn't fit, or where less than three quarters of it can be compared.
    /// </summary>
    public double Ncc(DetailTemplate t, int cx, int cy)
    {
        int side = t.Side, x0 = cx - t.Half, y0 = cy - t.Half;
        if (x0 < 0 || y0 < 0 || x0 + side > Width || y0 + side > Height) return double.NaN;
        int w1 = Width + 1;
        var tp = t.Values;
        int bad = _bad[(y0 + side) * w1 + x0 + side] - _bad[y0 * w1 + x0 + side] - _bad[(y0 + side) * w1 + x0] + _bad[y0 * w1 + x0];
        if (bad == 0 && t.Ok is null)
        {
            // Nothing clipped under it: window sums from the integral images.
            double s = _sum[(y0 + side) * w1 + x0 + side] - _sum[y0 * w1 + x0 + side] - _sum[(y0 + side) * w1 + x0] + _sum[y0 * w1 + x0];
            double q = _sq[(y0 + side) * w1 + x0 + side] - _sq[y0 * w1 + x0 + side] - _sq[(y0 + side) * w1 + x0] + _sq[y0 * w1 + x0];
            double var = q - s * s / (side * side);
            if (var <= 1e-9 || t.Norm <= 1e-9) return 0;
            double c = 0;
            for (int j = 0; j < side; j++)
            {
                int row = (y0 + j) * Width + x0, trow = j * side;
                for (int i = 0; i < side; i++) c += tp[trow + i] * _v[row + i];
            }
            return c / (t.Norm * Math.Sqrt(var));
        }

        // Some clipped: every sum over the pixels valid in both.
        var tok = t.Ok;
        int n = 0;
        double st = 0, stt = 0, sg = 0, sgg = 0, stg = 0;
        for (int j = 0; j < side; j++)
        {
            int row = (y0 + j) * Width + x0, trow = j * side;
            for (int i = 0; i < side; i++)
            {
                if (!_ok[row + i] || (tok is not null && !tok[trow + i])) continue;
                double a = tp[trow + i], g = _v[row + i];
                n++;
                st += a; stt += a * a; sg += g; sgg += g * g; stg += a * g;
            }
        }
        if (4 * n < 3 * side * side) return double.NaN;   // fewer pixels correlate higher by chance
        double vt = stt - st * st / n, vg = sgg - sg * sg / n;
        if (vt <= 1e-9 || vg <= 1e-9) return 0;
        return (stg - st * sg / n) / Math.Sqrt(vt * vg);
    }
}

/// <summary>A square patch of a <see cref="DetailFrame"/>, zero-mean, for <see cref="DetailFrame.Ncc"/>.</summary>
internal sealed class DetailTemplate
{
    private DetailTemplate(double[] values, bool[] ok, int half)
    {
        Half = half;
        int n = 0;
        double mean = 0;
        for (int i = 0; i < values.Length; i++)
            if (ok[i]) { mean += values[i]; n++; }
        mean = n > 0 ? mean / n : 0;
        double ss = 0;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = ok[i] ? values[i] - mean : 0;
            ss += values[i] * values[i];
        }
        Values = values;
        Ok = n == values.Length ? null : ok;
        Norm = Math.Sqrt(ss);
        Rms = n > 0 ? Math.Sqrt(ss / n) : 0;
        Usable = 4 * n >= 3 * values.Length;
    }

    public int Half { get; }

    public int Side => 2 * Half + 1;

    internal double[] Values { get; }

    /// <summary>Which pixels show the sample (not glare, not past the frame's edge); null = all.</summary>
    internal bool[]? Ok { get; }

    internal double Norm { get; }

    /// <summary>Contrast: the rms detail of the pixels that show the sample (gray levels).</summary>
    public double Rms { get; }

    /// <summary>At least three quarters of it show the sample (what a match needs).</summary>
    public bool Usable { get; }

    /// <summary>
    /// The patch centered on (cx, cy) (working pixels, sub-pixel) as it appears after the image map A: its pixel at
    /// offset o shows the frame at c + A⁻¹·o. <paramref name="aInv"/> is A⁻¹ row by row; null = no change.
    /// </summary>
    public static DetailTemplate Cut(DetailFrame d, double cx, double cy, int half, double[]? aInv)
    {
        int side = 2 * half + 1;
        var v = new double[side * side];
        var ok = new bool[side * side];
        for (int j = 0; j < side; j++)
            for (int i = 0; i < side; i++)
            {
                double ox = i - half, oy = j - half;
                (v[j * side + i], ok[j * side + i]) = aInv is null ? d.Sample(cx + ox, cy + oy)
                    : d.Sample(cx + aInv[0] * ox + aInv[1] * oy, cy + aInv[2] * ox + aInv[3] * oy);
            }
        return new DetailTemplate(v, ok, half);
    }
}

/// <summary>
/// The best place for a template near a point: where (sub-pixel) and its score; the best score at least a few pixels
/// from it (<see cref="Near"/>: how sharply it can be placed) and farther (<see cref="Second"/>: how much it stands out).
/// </summary>
internal readonly record struct LocalPeak(double X, double Y, double Score, double Second, double Near);

/// <summary>Local searches for <see cref="CameraStageServo"/>: only the places where the spot can be are scored.</summary>
internal static class DetailMatcher
{
    /// <summary>
    /// The template scored at every place within the square of half-side <paramref name="reach"/> around (cx, cy)
    /// (working pixels): the best, with a sub-pixel peak; the best at least <paramref name="near"/> from it and the
    /// best at least <paramref name="sep"/> from it (−1 when none). Null when the template fits nowhere there.
    /// </summary>
    public static LocalPeak? Best(DetailFrame d, DetailTemplate t, double cx, double cy, int reach, int sep, double near)
    {
        int x0 = (int)Math.Round(cx) - reach, y0 = (int)Math.Round(cy) - reach, n = 2 * reach + 1;
        var map = new double[n * n];
        Parallel.For(0, n, j =>
        {
            for (int i = 0; i < n; i++) map[j * n + i] = d.Ncc(t, x0 + i, y0 + j);
        });
        int bi = -1, bj = -1;
        double best = double.NegativeInfinity;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                if (map[j * n + i] > best) { best = map[j * n + i]; bi = i; bj = j; }
        if (bi < 0) return null;

        double second = -1, close = -1;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                int d2 = (i - bi) * (i - bi) + (j - bj) * (j - bj);
                double s = map[j * n + i];
                if (d2 >= sep * sep && s > second) second = s;
                if (d2 >= near * near && s > close) close = s;
            }

        // Sub-pixel: a parabola through the peak and its neighbours, in each direction.
        double At(int i, int j) => i >= 0 && j >= 0 && i < n && j < n ? map[j * n + i] : d.Ncc(t, x0 + i, y0 + j);
        double sx = Vertex(At(bi - 1, bj), best, At(bi + 1, bj)), sy = Vertex(At(bi, bj - 1), best, At(bi, bj + 1));
        return new LocalPeak(x0 + bi + sx, y0 + bj + sy, best, second, close);
    }

    /// <summary>The best score at places from <paramref name="inner"/> to <paramref name="outer"/> pixels from (cx, cy); −1 when none.</summary>
    public static double BestAround(DetailFrame d, DetailTemplate t, double cx, double cy, double inner, double outer)
    {
        int r = (int)Math.Ceiling(outer), x0 = (int)Math.Round(cx) - r, y0 = (int)Math.Round(cy) - r, n = 2 * r + 1;
        var rows = new double[n];
        Parallel.For(0, n, j =>
        {
            double m = -1;
            for (int i = 0; i < n; i++)
            {
                double dx = x0 + i - cx, dy = y0 + j - cy, d2 = dx * dx + dy * dy;
                if (d2 < inner * inner || d2 > outer * outer) continue;
                double s = d.Ncc(t, x0 + i, y0 + j);
                if (s > m) m = s;
            }
            rows[j] = m;
        });
        double best = -1;
        foreach (double m in rows) best = Math.Max(best, m);
        return best;
    }

    private static double Vertex(double a, double b, double c)
    {
        if (double.IsNaN(a) || double.IsNaN(c)) return 0;
        double den = a - 2 * b + c;
        return den < 0 ? Math.Clamp(0.5 * (a - c) / den, -0.5, 0.5) : 0;
    }
}
