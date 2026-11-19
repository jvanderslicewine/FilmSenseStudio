using System;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// General Levenberg–Marquardt least-squares fit of an arbitrary model y = f(x; p) to (x, y)
/// data, with a forward-difference numeric Jacobian. Extracted from <see cref="CurveFitter"/>
/// (which now wraps it for Plot Studio's formula fits) so non-formula models — e.g. the LED
/// lineshape used by the Factory Setup wavelength calibration — can be fit with the same engine.
/// Lives in Optimization\ so the fwdtest harness picks it up via its folder glob; the namespace
/// stays FilmSenseStudio.Analysis to match its original home in PlotFormula.cs.
/// </summary>
public static class LmCurveFit
{
    /// <param name="model">y = model(x, p). Non-finite model values are treated as a huge residual.</param>
    public static (double[] P, double R2, bool Ok) Fit(
        Func<double, double[], double> model, double[] x, double[] y, double[] p0, int maxIter = 300)
    {
        int n = x.Length, m = p0.Length;
        var p = (double[])p0.Clone();
        if (n < m + 1) return (p, 0, false);

        double[] Residuals(double[] pars)
        {
            var r = new double[n];
            for (int i = 0; i < n; i++)
            {
                double v = model(x[i], pars);
                r[i] = double.IsFinite(v) ? y[i] - v : 1e6;
            }

            return r;
        }

        double Cost(double[] r) => r.Sum(v => v * v);

        var res = Residuals(p);
        double cost = Cost(res);
        double lambda = 1e-3;

        for (int iter = 0; iter < maxIter; iter++)
        {
            // Numeric Jacobian.
            var jac = new double[n, m];
            for (int j = 0; j < m; j++)
            {
                double save = p[j];
                double h = Math.Max(1e-9, Math.Abs(save) * 1e-6);
                p[j] = save + h;
                var rp = Residuals(p);
                p[j] = save;
                for (int i = 0; i < n; i++)
                    jac[i, j] = (rp[i] - res[i]) / h;   // d(residual)/dp
            }

            // Normal equations (JtJ + lambda*diag) * delta = -Jt r.
            var a = new double[m, m + 1];
            for (int r0 = 0; r0 < m; r0++)
            {
                for (int c = 0; c < m; c++)
                {
                    double s = 0;
                    for (int i = 0; i < n; i++) s += jac[i, r0] * jac[i, c];
                    a[r0, c] = s;
                }

                double g = 0;
                for (int i = 0; i < n; i++) g += jac[i, r0] * res[i];
                a[r0, m] = -g;
            }

            bool improved = false;
            for (int attempt = 0; attempt < 8 && !improved; attempt++)
            {
                var aa = (double[,])a.Clone();
                for (int d = 0; d < m; d++)
                    aa[d, d] += lambda * Math.Max(1e-12, a[d, d]);

                var delta = Solve(aa, m);
                if (delta is null)
                {
                    lambda *= 10;
                    continue;
                }

                var pTry = new double[m];
                for (int j = 0; j < m; j++) pTry[j] = p[j] + delta[j];
                var rTry = Residuals(pTry);
                double cTry = Cost(rTry);
                if (double.IsFinite(cTry) && cTry < cost)
                {
                    p = pTry;
                    res = rTry;
                    double drop = cost - cTry;
                    cost = cTry;
                    lambda = Math.Max(1e-12, lambda / 3);
                    improved = true;
                    if (drop < 1e-12 * (1 + cost)) iter = maxIter;   // converged
                }
                else
                {
                    lambda *= 10;
                }
            }

            if (!improved) break;
        }

        double mean = y.Average();
        double ssTot = y.Sum(v => (v - mean) * (v - mean));
        double r2 = ssTot > 0 ? 1 - cost / ssTot : 1;
        return (p, r2, double.IsFinite(cost));
    }

    /// <summary>Gaussian elimination with partial pivoting on an m x (m+1) augmented matrix.</summary>
    private static double[]? Solve(double[,] a, int m)
    {
        for (int col = 0; col < m; col++)
        {
            int piv = col;
            for (int r = col + 1; r < m; r++)
                if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col]))
                    piv = r;
            if (Math.Abs(a[piv, col]) < 1e-300) return null;
            if (piv != col)
            {
                for (int c = 0; c <= m; c++)
                    (a[col, c], a[piv, c]) = (a[piv, c], a[col, c]);
            }

            for (int r = 0; r < m; r++)
            {
                if (r == col) continue;
                double f = a[r, col] / a[col, col];
                for (int c = col; c <= m; c++) a[r, c] -= f * a[col, c];
            }
        }

        var sol = new double[m];
        for (int r = 0; r < m; r++) sol[r] = a[r, m] / a[r, r];
        return sol.All(double.IsFinite) ? sol : null;
    }
}
