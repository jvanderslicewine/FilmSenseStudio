#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// FS-1 "Film_Sense_Layer LIB" layer: n,k tables measured at several values of one parameter (composition or
/// temperature, e.g. Si_Temp, SiGe, AlGaAs), interpolated in that parameter the way the instrument does
/// (WtApp.cpp LAYER::readFile / SetupLib / nk). Order 0 interpolates linearly between the two bracketing tables,
/// 1-3 fit a polynomial of that order through all tables at each wavelength, 4 uses a natural cubic spline;
/// order 5 (b-spline) is not supported.
/// </summary>
public sealed class FsLibLayer
{
    public string ParmName { get; private set; } = "";
    public double DefaultValue { get; private set; }
    public int Order { get; private set; }
    public double[] Values { get; private set; } = Array.Empty<double>();
    private readonly List<(double[] Wvl, double[] N, double[] K)> _sets = new();

    public static FsLibLayer? Read(string[] lines)
    {
        if (lines.Length < 4 || !lines[0].Contains("LIB")) return null;
        var lib = new FsLibLayer();
        var head = Tokens(lines[2]);
        if (head.Length > 0) lib.ParmName = head[0];
        if (head.Length > 1 && TryD(head[1], out double def)) lib.DefaultValue = def;
        if (head.Length > 2 && TryD(head[2], out double ord)) lib.Order = (int)ord;

        var v = Tokens(lines[3]);
        int count = v.Length > 0 && TryD(v[0], out double c) ? (int)c : 0;
        lib.Values = v.Skip(1).Take(count).Select(s => TryD(s, out double x) ? x : 0).ToArray();
        if (lib.Values.Length == 0 || lib.Order == 5) return lib;

        // Each table runs until the first line that is not "wavelength n k"; that line is consumed (as on the instrument).
        int at = 4;
        for (int s = 0; s < lib.Values.Length; s++)
        {
            var wl = new List<double>(); var n = new List<double>(); var k = new List<double>();
            while (at < lines.Length)
            {
                var t = Tokens(lines[at++]);
                if (t.Length < 3 || !TryD(t[0], out double w) || !TryD(t[1], out double nn) || !TryD(t[2], out double kk)) break;
                wl.Add(w); n.Add(nn); k.Add(kk);
            }
            lib._sets.Add((wl.ToArray(), n.ToArray(), k.ToArray()));
        }
        return lib;
    }

    /// <summary>The n,k table at parameter value <paramref name="x"/>, or null for an unsupported order or empty library.
    /// Linear interpolation of the result in wavelength reproduces the instrument exactly.</summary>
    public TabulatedParameters? Tabulate(double x)
    {
        if (Order == 5 || _sets.Count == 0 || _sets.Count != Values.Length || _sets[0].Wvl.Length < 2) return null;
        var p = new TabulatedParameters { Units = "nm" };

        if (_sets.Count < 2)
        {
            p.Wavelengths.AddRange(_sets[0].Wvl); p.N.AddRange(_sets[0].N); p.K.AddRange(_sets[0].K);
            return p;
        }

        if (Order <= 0)
        {
            int il = 1;
            for (; il < Values.Length - 1; il++) if (x < Values[il]) break;
            var a = _sets[il - 1]; var b = _sets[il];
            double t = (x - Values[il - 1]) / (Values[il] - Values[il - 1]);
            foreach (double w in a.Wvl.Concat(b.Wvl).Distinct().OrderBy(w => w))
            {
                var (n1, k1) = Linear(a, w);
                var (n2, k2) = Linear(b, w);
                p.Wavelengths.Add(w); p.N.Add(n1 + (n2 - n1) * t); p.K.Add(k1 + (k2 - k1) * t);
            }
            return p;
        }

        // Orders 1-4 share the first table's wavelength grid (as the instrument assumes).
        var grid = _sets[0].Wvl;
        for (int i = 0; i < grid.Length; i++)
        {
            if (_sets.Any(s => s.N.Length <= i)) break;
            var yn = _sets.Select(s => s.N[i]).ToArray();
            var yk = _sets.Select(s => s.K[i]).ToArray();
            p.Wavelengths.Add(grid[i]);
            p.N.Add(Order == 4 ? Spline(Values, yn, x) : Poly(Values, yn, Order, x));
            p.K.Add(Order == 4 ? Spline(Values, yk, x) : Poly(Values, yk, Order, x));
        }
        return p.Wavelengths.Count >= 2 ? p : null;
    }

    /// <summary>The instrument's table lookup: bisection, then linear inter/extrapolation on that segment.</summary>
    private static (double n, double k) Linear((double[] Wvl, double[] N, double[] K) s, double w)
    {
        int lo = 0, hi = s.Wvl.Length - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (s.Wvl[mid] > w) hi = mid; else lo = mid; }
        double f = (w - s.Wvl[lo]) / (s.Wvl[hi] - s.Wvl[lo]);
        return (s.N[lo] + f * (s.N[hi] - s.N[lo]), s.K[lo] + f * (s.K[hi] - s.K[lo]));
    }

    /// <summary>Least-squares polynomial of the given order through (xs, ys), evaluated at x.</summary>
    private static double Poly(double[] xs, double[] ys, int order, double x)
    {
        int m = Math.Min(order, xs.Length - 1) + 1;
        var a = new double[m, m + 1];
        for (int r = 0; r < m; r++)
        {
            for (int c = 0; c < m; c++) a[r, c] = xs.Sum(v => Math.Pow(v, r + c));
            a[r, m] = xs.Select((v, i) => Math.Pow(v, r) * ys[i]).Sum();
        }
        for (int c = 0; c < m; c++)   // Gauss-Jordan with partial pivoting
        {
            int piv = c;
            for (int r = c + 1; r < m; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
            for (int k = 0; k <= m; k++) (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
            for (int r = 0; r < m; r++)
            {
                if (r == c || a[c, c] == 0) continue;
                double f = a[r, c] / a[c, c];
                for (int k = c; k <= m; k++) a[r, k] -= f * a[c, k];
            }
        }
        double y = 0, pw = 1;
        for (int c = 0; c < m; c++) { y += a[c, m] / a[c, c] * pw; pw *= x; }
        return y;
    }

    /// <summary>Natural cubic spline (Numerical Recipes spline/splint, as the instrument), evaluated at x.</summary>
    private static double Spline(double[] xs, double[] ys, double x)
    {
        int n = xs.Length;
        var y2 = new double[n]; var u = new double[n];
        for (int i = 1; i <= n - 2; i++)
        {
            double sig = (xs[i] - xs[i - 1]) / (xs[i + 1] - xs[i - 1]);
            double p = sig * y2[i - 1] + 2;
            y2[i] = (sig - 1) / p;
            u[i] = (ys[i + 1] - ys[i]) / (xs[i + 1] - xs[i]) - (ys[i] - ys[i - 1]) / (xs[i] - xs[i - 1]);
            u[i] = (6 * u[i] / (xs[i + 1] - xs[i - 1]) - sig * u[i - 1]) / p;
        }
        y2[n - 1] = 0;
        for (int k = n - 2; k >= 0; k--) y2[k] = y2[k] * y2[k + 1] + u[k];

        int klo = 0, khi = n - 1;
        while (khi - klo > 1) { int kk = (khi + klo) / 2; if (xs[kk] > x) khi = kk; else klo = kk; }
        double h = xs[khi] - xs[klo];
        double a = (xs[khi] - x) / h, b = (x - xs[klo]) / h;
        return a * ys[klo] + b * ys[khi] + ((a * a * a - a) * y2[klo] + (b * b * b - b) * y2[khi]) * h * h / 6;
    }

    private static string[] Tokens(string line) => line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    private static bool TryD(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}
