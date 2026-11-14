#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// The FS-1 instrument's least-squares engine, ported line for line so FS Studio follows the same iteration path:
/// lmfit's lmmin2 as built into the firmware (FS-1_Win\lmmin.c, including its local change to the initial step
/// bound) and the firmware's fit() wrapper (LeastSquares.cpp: parameter bounds through an arcsine transform,
/// grid-search starts, Fit Diff = fnorm/√ndat, 90 % error bars and the correlation matrix).
/// </summary>
public static class Fs1Lmmin
{
    private const double LM_MACHEP = 1.2e-16;
    private const double LM_DWARF = 1.0e-38;
    private const double LM_SQRT_DWARF = 3.834e-20;
    private const double LM_SQRT_GIANT = 1.304e19;

    /// <summary>One fitted quantity, as the firmware's fitaddb(): Min = Max = 0 is unbounded; GridStep &gt; 0 searches
    /// Min..Max on a grid first, 0 starts a bounded parameter at mid-range, &lt; 0 keeps the current value.</summary>
    public sealed class Variable
    {
        public string Name { get; init; } = "";
        public Func<double> Get { get; init; } = () => 0;
        public Action<double> Set { get; init; } = _ => { };
        public double Min { get; init; }
        public double Max { get; init; }
        public double GridStep { get; init; }
        public bool Bounded => Min != 0 || Max != 0;
    }

    public sealed class Result
    {
        /// <summary>sqrt(Σ(w·(data − model))² / ndat).</summary>
        public double FitDiff { get; init; }

        /// <summary>90 % error bars, or null when not requested / not available.</summary>
        public double[]? Errors { get; init; }

        /// <summary>Correlation matrix, or null when not requested / not available.</summary>
        public double[,]? Correlation { get; init; }

        public int Evaluations { get; init; }
        public int Outcome { get; init; }
        public bool Cancelled { get; init; }
    }

    /// <summary>
    /// Fits <paramref name="vars"/> so that <paramref name="model"/> (which fills its argument with the model values
    /// for the variables' current values) matches <paramref name="data"/>. Mirrors LeastSquares.cpp fit().
    /// </summary>
    public static Result Fit(IReadOnlyList<Variable> vars, Action<double[]> model, double[] data, double[]? weights,
        bool calcErrors, CancellationToken ct = default, int maxFitIter = 0)
    {
        int nfit = vars.Count, ndat = data.Length;
        var calc = new double[ndat];

        // Starting values: bounded GI==0 parameters start at mid-range; all bounded ones are kept inside the range.
        var grid = new List<int>();
        for (int i = 0; i < nfit; i++)
        {
            var v = vars[i];
            if (v.GridStep > 0) grid.Add(i);
            else if (v.GridStep == 0 && v.Bounded) v.Set(0.5 * (v.Min + v.Max));
            if (v.Bounded)
            {
                double tweak = 5e-4 * (v.Max - v.Min);
                if (v.Get() < v.Min + tweak) v.Set(v.Min + tweak);
                if (v.Get() > v.Max - tweak) v.Set(v.Max - tweak);
            }
        }

        if (grid.Count > 0)
        {
            double best = 1e30;
            var bestP = new double[nfit];
            for (int i = 0; i < nfit; i++) bestP[i] = vars[i].Get();
            void Recurse(int g)
            {
                if (ct.IsCancellationRequested) return;
                var v = vars[grid[g]];
                int n = (int)((v.Max - v.Min) / v.GridStep + 1.0);
                double incr = (v.Max - v.Min) / n, start = v.Min + 0.5 * incr;
                for (int i0 = 0; i0 < n; i0++)
                {
                    v.Set(start + incr * i0);
                    if (g == grid.Count - 1)
                    {
                        model(calc);
                        double err = 0;
                        for (int k = 0; k < ndat; k++)
                        {
                            double t = calc[k] - data[k];
                            if (weights != null) t *= weights[k];
                            err += t * t;
                        }
                        if (err < best) { best = err; for (int j = 0; j < nfit; j++) bestP[j] = vars[j].Get(); }
                    }
                    else
                    {
                        Recurse(g + 1);
                    }
                }
            }
            Recurse(0);
            for (int j = 0; j < nfit; j++) vars[j].Set(bestP[j]);
            if (ct.IsCancellationRequested) return new Result { FitDiff = 999, Cancelled = true };
        }

        var pvalue = new double[nfit];
        for (int i = 0; i < nfit; i++)
        {
            var v = vars[i];
            pvalue[i] = v.Bounded ? Math.Asin(2 * (v.Get() - v.Min) / (v.Max - v.Min) - 1.0) : v.Get();
        }

        void SetFrom(double[] par)
        {
            for (int i = 0; i < nfit; i++)
            {
                var v = vars[i];
                v.Set(v.Bounded ? v.Min + (Math.Sin(par[i]) + 1) * 0.5 * (v.Max - v.Min) : par[i]);
            }
        }

        void Evaluate(double[] par, double[] fvec)
        {
            SetFrom(par);
            model(calc);
            for (int i = 0; i < ndat; i++)
                fvec[i] = weights != null ? (data[i] - calc[i]) * weights[i] : data[i] - calc[i];
        }

        var control = new Control { Patience = maxFitIter > 0 ? maxFitIter : 50 };
        var dx = calcErrors ? new double[nfit] : null;
        var covar = calcErrors ? new double[nfit * nfit] : null;
        var status = Lmmin2(nfit, pvalue, dx, covar, ndat, Evaluate, control, ct);
        double fitDiff = status.Fnorm / Math.Sqrt(ndat);
        SetFrom(pvalue);
        if (status.Cancelled) return new Result { FitDiff = 999, Cancelled = true, Evaluations = status.Nfev };

        double[]? errors = null;
        double[,]? corr = null;
        if (calcErrors && dx![0] >= 0)
        {
            corr = new double[nfit, nfit];
            for (int i = 0; i < nfit; i++)
                for (int j = 0; j < nfit; j++)
                    corr[i, j] = i == j ? 1 : covar![i * nfit + j] / Math.Sqrt(covar[i * nfit + i] * covar[j * nfit + j]);
            errors = new double[nfit];
            for (int i = 0; i < nfit; i++)
            {
                var v = vars[i];
                errors[i] = v.Bounded ? dx[i] * Math.Abs(Math.Cos(pvalue[i]) * 0.5 * (v.Max - v.Min)) : dx[i];
            }
        }
        return new Result { FitDiff = fitDiff, Errors = errors, Correlation = corr, Evaluations = status.Nfev, Outcome = status.Outcome };
    }

    // ---- lmmin2 (lmmin.c) --------------------------------------------------------------------------------

    private sealed class Control
    {
        public double Ftol = 1e-8, Xtol = 1e-8, Gtol = 1e-8, Epsilon = 5e-8, StepBound = 100.0;
        public int Patience = 50;
        public bool ScaleDiag = true;
    }

    private struct Status
    {
        public double Fnorm;
        public int Nfev, Outcome;
        public bool Cancelled;
    }

    private static Status Lmmin2(int n, double[] x, double[]? dx, double[]? covar, int m,
        Action<double[], double[]> evaluate, Control C, CancellationToken ct)
    {
        const double p1 = 0.1, p0001 = 1.0e-4;
        var S = new Status();
        int maxfev = C.Patience * (n + 1);
        double lmpar = 0, delta = 0, xnorm = 0;
        double eps = Math.Sqrt(Math.Max(C.Epsilon, LM_MACHEP));
        double actred, dirder, fnorm, fnorm1, gnorm = 0, pnorm, prered, ratio, step, sum, temp, temp1, temp2, temp3;
        int i, j;

        var fvec = new double[m];
        var diag = new double[n];
        var qtf = new double[n];
        var fjac = new double[n * m];
        var wa1 = new double[n];
        var wa2 = new double[n];
        var wa3 = new double[n];
        var wf = new double[Math.Max(m, n)];
        var ipvt = new int[n];

        if (n < 0 || m < n) { S.Outcome = 10; return S; }

        if (!C.ScaleDiag)
            for (j = 0; j < n; j++) diag[j] = 1.0;

        evaluate(x, fvec);
        S.Nfev = 1;
        if (n == 0) { S.Outcome = 13; goto terminate; }
        fnorm = Enorm(m, fvec, 0);
        if (!double.IsFinite(fnorm)) { S.Outcome = 12; goto terminate; }
        if (fnorm <= LM_DWARF) { S.Outcome = 0; goto terminate; }

        for (int outer = 0; ; ++outer)
        {
            if (ct.IsCancellationRequested) { S.Cancelled = true; goto terminate; }

            // Jacobian (forward differences)
            for (j = 0; j < n; j++)
            {
                temp = x[j];
                step = Math.Max(eps * eps, eps * Math.Abs(temp));
                x[j] += step;
                evaluate(x, wf);
                ++S.Nfev;
                for (i = 0; i < m; i++) fjac[j * m + i] = (wf[i] - fvec[i]) / step;
                x[j] = temp;
            }

            // QR factorization of the Jacobian
            QrFac(m, n, fjac, ipvt, wa1, wa2, wa3);

            // Q^T * fvec, first n components in qtf
            for (i = 0; i < m; i++) wf[i] = fvec[i];
            for (j = 0; j < n; j++)
            {
                temp3 = fjac[j * m + j];
                if (temp3 != 0)
                {
                    sum = 0;
                    for (i = j; i < m; i++) sum += fjac[j * m + i] * wf[i];
                    temp = -sum / temp3;
                    for (i = j; i < m; i++) wf[i] += fjac[j * m + i] * temp;
                }
                fjac[j * m + j] = wa1[j];
                qtf[j] = wf[j];
            }

            // norm of the scaled gradient, degeneracy
            gnorm = 0;
            for (j = 0; j < n; j++)
            {
                if (wa2[ipvt[j]] == 0) continue;
                sum = 0;
                for (i = 0; i <= j; i++) sum += fjac[j * m + i] * qtf[i];
                gnorm = Math.Max(gnorm, Math.Abs(sum / wa2[ipvt[j]] / fnorm));
            }
            if (gnorm <= C.Gtol) { S.Outcome = 4; goto terminate; }

            // diag and delta
            if (outer == 0)
            {
                if (C.ScaleDiag)
                {
                    for (j = 0; j < n; j++) diag[j] = wa2[j] != 0 ? wa2[j] : 1;
                    for (j = 0; j < n; j++) wa3[j] = diag[j] * x[j];
                    xnorm = Enorm(n, wa3, 0);
                }
                else
                {
                    xnorm = Enorm(n, x, 0);
                }
                if (!double.IsFinite(xnorm)) { S.Outcome = 12; goto terminate; }
                // FS-1 change (B. Johs 12/18/24): was "if (xnorm)" - prevents convergence failures when bounded
                // parameters sit near mid-range.
                delta = xnorm > C.Epsilon ? C.StepBound * xnorm : C.StepBound;
            }
            else if (C.ScaleDiag)
            {
                for (j = 0; j < n; j++) diag[j] = Math.Max(diag[j], wa2[j]);
            }

            int inner = 0;
            bool innerSuccess;
            do
            {
                LmPar(n, fjac, m, ipvt, diag, qtf, delta, ref lmpar, wa1, wa2, wf, wa3);

                pnorm = Enorm(n, wa3, 0);
                if (!double.IsFinite(pnorm)) { S.Outcome = 12; goto terminate; }
                temp2 = lmpar * Sqr(pnorm / fnorm);
                for (j = 0; j < n; j++)
                {
                    wa3[j] = 0;
                    for (i = 0; i <= j; i++) wa3[i] -= fjac[j * m + i] * wa1[ipvt[j]];
                }
                temp1 = Sqr(Enorm(n, wa3, 0) / fnorm);
                if (!double.IsFinite(temp1)) { S.Outcome = 12; goto terminate; }
                prered = temp1 + 2 * temp2;
                dirder = -temp1 - temp2;

                if (outer == 0 && inner == 0 && pnorm < delta) delta = pnorm;

                for (j = 0; j < n; j++) wa2[j] = x[j] - wa1[j];
                evaluate(wa2, wf);
                ++S.Nfev;
                if (ct.IsCancellationRequested) { S.Cancelled = true; goto terminate; }
                fnorm1 = Enorm(m, wf, 0);

                actred = p1 * fnorm1 < fnorm ? 1 - Sqr(fnorm1 / fnorm) : -1;
                ratio = prered != 0 ? actred / prered : 0;

                if (ratio <= 0.25)
                {
                    temp = actred >= 0 ? 0.5 : 0.5 * dirder / (dirder + 0.5 * actred);
                    if (p1 * fnorm1 >= fnorm || temp < p1) temp = p1;
                    delta = temp * Math.Min(delta, pnorm / p1);
                    lmpar /= temp;
                }
                else if (lmpar == 0 || ratio >= 0.75)
                {
                    delta = 2 * pnorm;
                    lmpar *= 0.5;
                }

                innerSuccess = ratio >= p0001;
                if (innerSuccess)
                {
                    if (C.ScaleDiag)
                    {
                        for (j = 0; j < n; j++) { x[j] = wa2[j]; wa2[j] = diag[j] * x[j]; }
                    }
                    else
                    {
                        for (j = 0; j < n; j++) x[j] = wa2[j];
                    }
                    for (i = 0; i < m; i++) fvec[i] = wf[i];
                    xnorm = Enorm(n, wa2, 0);
                    if (!double.IsFinite(xnorm)) { S.Outcome = 12; goto terminate; }
                    fnorm = fnorm1;
                }

                S.Outcome = 0;
                if (fnorm <= LM_DWARF) goto terminate;
                if (Math.Abs(actred) <= C.Ftol && prered <= C.Ftol && ratio <= 2) S.Outcome = 1;
                if (delta <= C.Xtol * xnorm) S.Outcome += 2;
                if (S.Outcome != 0) goto terminate;

                if (S.Nfev >= maxfev) { S.Outcome = 5; goto terminate; }
                if (Math.Abs(actred) <= LM_MACHEP && prered <= LM_MACHEP && ratio <= 2) { S.Outcome = 6; goto terminate; }
                if (delta <= LM_MACHEP * xnorm) { S.Outcome = 7; goto terminate; }
                if (gnorm <= LM_MACHEP) { S.Outcome = 8; goto terminate; }

                ++inner;
            } while (!innerSuccess);
        }

    terminate:
        S.Fnorm = Enorm(m, fvec, 0);

        // Error estimates (covariance from the Jacobian at the solution)
        if ((dx != null || covar != null) && !S.Cancelled)
        {
            var hesse = new double[n * n];
            var wh1 = new double[n * n];
            var wh2 = new double[n * n];
            for (j = 0; j < n; j++)
            {
                temp = x[j];
                step = Math.Max(eps * eps, eps * Math.Abs(temp));
                x[j] += step;
                evaluate(x, wf);
                for (i = 0; i < m; i++) fjac[j * m + i] = (wf[i] - fvec[i]) / step;
                x[j] = temp;
            }
            for (j = 0; j < n; j++)
                for (int k = 0; k <= j; k++)
                {
                    sum = 0;
                    for (i = 0; i < m; i++) sum += fjac[j * m + i] * fjac[k * m + i];
                    hesse[j * n + k] = sum;
                }
            for (j = 0; j < n; j++)
                for (int k = j + 1; k < n; k++) hesse[j * n + k] = hesse[k * n + j];

            if (!Invert(hesse, n, ipvt, wh1, wh2))
            {
                if (dx != null) for (j = 0; j < n; j++) dx[j] = -1;
                if (covar != null) Array.Clear(covar);
            }
            else
            {
                if (dx != null)
                {
                    double norm = S.Fnorm;
                    if (norm < 0.0001) norm = .001;
                    norm *= norm;
                    if (m - n > 1) norm /= m - n;
                    for (j = 0; j < n; j++) dx[j] = 1.65 * Math.Sqrt(wh2[j * n + j] * norm);
                }
                if (covar != null) Array.Copy(wh2, covar, n * n);
            }
        }
        return S;
    }

    private static double Sqr(double v) => v * v;

    // ---- lm_lmpar --------------------------------------------------------------------------------------

    private static void LmPar(int n, double[] r, int ldr, int[] ipvt, double[] diag, double[] qtb, double delta, ref double par,
        double[] x, double[] sdiag, double[] aux, double[] xdi)
    {
        const double p1 = 0.1;
        int i, iter, j, nsing;
        double dxnorm, fp, fpOld, gnorm, parc, parl, paru, sum, temp;

        nsing = n;
        for (j = 0; j < n; j++)
        {
            aux[j] = qtb[j];
            if (r[j * ldr + j] == 0 && nsing == n) nsing = j;
            if (nsing < n) aux[j] = 0;
        }
        for (j = nsing - 1; j >= 0; j--)
        {
            aux[j] = aux[j] / r[j + ldr * j];
            temp = aux[j];
            for (i = 0; i < j; i++) aux[i] -= r[j * ldr + i] * temp;
        }
        for (j = 0; j < n; j++) x[ipvt[j]] = aux[j];

        for (j = 0; j < n; j++) xdi[j] = diag[j] * x[j];
        dxnorm = Enorm(n, xdi, 0);
        fp = dxnorm - delta;
        if (fp <= p1 * delta)
        {
            par = 0;
            return;
        }

        parl = 0;
        if (nsing >= n)
        {
            for (j = 0; j < n; j++) aux[j] = diag[ipvt[j]] * xdi[ipvt[j]] / dxnorm;
            for (j = 0; j < n; j++)
            {
                sum = 0;
                for (i = 0; i < j; i++) sum += r[j * ldr + i] * aux[i];
                aux[j] = (aux[j] - sum) / r[j + ldr * j];
            }
            temp = Enorm(n, aux, 0);
            parl = fp / delta / temp / temp;
        }

        for (j = 0; j < n; j++)
        {
            sum = 0;
            for (i = 0; i <= j; i++) sum += r[j * ldr + i] * qtb[i];
            aux[j] = sum / diag[ipvt[j]];
        }
        gnorm = Enorm(n, aux, 0);
        paru = gnorm / delta;
        if (paru == 0) paru = LM_DWARF / Math.Min(delta, p1);

        par = Math.Max(par, parl);
        par = Math.Min(par, paru);
        if (par == 0) par = gnorm / dxnorm;

        for (iter = 0; ; iter++)
        {
            if (par == 0) par = Math.Max(LM_DWARF, 0.001 * paru);
            temp = Math.Sqrt(par);
            for (j = 0; j < n; j++) aux[j] = temp * diag[j];

            QrSolv(n, r, ldr, ipvt, aux, qtb, x, sdiag, xdi);

            for (j = 0; j < n; j++) xdi[j] = diag[j] * x[j];
            dxnorm = Enorm(n, xdi, 0);
            fpOld = fp;
            fp = dxnorm - delta;

            if (Math.Abs(fp) <= p1 * delta || (parl == 0 && fp <= fpOld && fpOld < 0) || iter == 10)
                break;

            for (j = 0; j < n; j++) aux[j] = diag[ipvt[j]] * xdi[ipvt[j]] / dxnorm;
            for (j = 0; j < n; j++)
            {
                aux[j] = aux[j] / sdiag[j];
                for (i = j + 1; i < n; i++) aux[i] -= r[j * ldr + i] * aux[j];
            }
            temp = Enorm(n, aux, 0);
            parc = fp / delta / temp / temp;

            if (fp > 0) parl = Math.Max(parl, par);
            else if (fp < 0) paru = Math.Min(paru, par);

            par = Math.Max(parl, par + parc);
        }
    }

    // ---- lm_qrfac --------------------------------------------------------------------------------------

    private static void QrFac(int m, int n, double[] A, int[] pivot, double[] rdiag, double[] acnorm, double[] w)
    {
        int i, j, k, kmax;
        double ajnorm, sum, temp;

        for (j = 0; j < n; j++)
        {
            w[j] = rdiag[j] = acnorm[j] = Enorm(m, A, j * m);
            pivot[j] = j;
        }

        for (j = 0; j < n; j++)
        {
            kmax = j;
            for (k = j + 1; k < n; k++)
                if (rdiag[k] > rdiag[kmax]) kmax = k;

            if (kmax != j)
            {
                k = pivot[j]; pivot[j] = pivot[kmax]; pivot[kmax] = k;
                for (i = 0; i < m; i++)
                {
                    temp = A[j * m + i];
                    A[j * m + i] = A[kmax * m + i];
                    A[kmax * m + i] = temp;
                }
                rdiag[kmax] = rdiag[j];
                w[kmax] = w[j];
            }

            ajnorm = Enorm(m - j, A, j * m + j);
            if (ajnorm == 0)
            {
                rdiag[j] = 0;
                continue;
            }

            if (A[j * m + j] < 0) ajnorm = -ajnorm;
            for (i = j; i < m; i++) A[j * m + i] /= ajnorm;
            A[j * m + j] += 1;

            for (k = j + 1; k < n; k++)
            {
                sum = 0;
                for (i = j; i < m; i++) sum += A[j * m + i] * A[k * m + i];
                temp = sum / A[j * m + j];
                if (temp != 0)
                    for (i = j; i < m; i++) A[k * m + i] -= temp * A[j * m + i];

                if (rdiag[k] != 0)
                {
                    temp = A[m * k + j] / rdiag[k];
                    if (Math.Abs(temp) < 1)
                    {
                        rdiag[k] *= Math.Sqrt(1 - Sqr(temp));
                        temp = rdiag[k] / w[k];
                    }
                    else
                    {
                        temp = 0;
                    }
                    if (temp == 0 || 0.05 * Sqr(temp) <= LM_MACHEP)
                    {
                        rdiag[k] = Enorm(m - j - 1, A, m * k + j + 1);
                        w[k] = rdiag[k];
                    }
                }
            }

            rdiag[j] = -ajnorm;
        }
    }

    // ---- lm_qrsolv -------------------------------------------------------------------------------------

    private static void QrSolv(int n, double[] r, int ldr, int[] ipvt, double[] diag, double[] qtb, double[] x, double[] sdiag, double[] wa)
    {
        int i, kk, j, k, nsing;
        double qtbpj, sum, temp, sin, cos, tan, cot;

        for (j = 0; j < n; j++)
        {
            for (i = j; i < n; i++) r[j * ldr + i] = r[i * ldr + j];
            x[j] = r[j * ldr + j];
            wa[j] = qtb[j];
        }

        for (j = 0; j < n; j++)
        {
            if (diag[ipvt[j]] != 0)
            {
                for (k = j; k < n; k++) sdiag[k] = 0;
                sdiag[j] = diag[ipvt[j]];

                qtbpj = 0;
                for (k = j; k < n; k++)
                {
                    if (sdiag[k] == 0) continue;
                    kk = k + ldr * k;
                    if (Math.Abs(r[kk]) < Math.Abs(sdiag[k]))
                    {
                        cot = r[kk] / sdiag[k];
                        sin = 1 / Math.Sqrt(1 + Sqr(cot));
                        cos = sin * cot;
                    }
                    else
                    {
                        tan = sdiag[k] / r[kk];
                        cos = 1 / Math.Sqrt(1 + Sqr(tan));
                        sin = cos * tan;
                    }

                    r[kk] = cos * r[kk] + sin * sdiag[k];
                    temp = cos * wa[k] + sin * qtbpj;
                    qtbpj = -sin * wa[k] + cos * qtbpj;
                    wa[k] = temp;

                    for (i = k + 1; i < n; i++)
                    {
                        temp = cos * r[k * ldr + i] + sin * sdiag[i];
                        sdiag[i] = -sin * r[k * ldr + i] + cos * sdiag[i];
                        r[k * ldr + i] = temp;
                    }
                }
            }

            sdiag[j] = r[j * ldr + j];
            r[j * ldr + j] = x[j];
        }

        nsing = n;
        for (j = 0; j < n; j++)
        {
            if (sdiag[j] == 0 && nsing == n) nsing = j;
            if (nsing < n) wa[j] = 0;
        }

        for (j = nsing - 1; j >= 0; j--)
        {
            sum = 0;
            for (i = j + 1; i < nsing; i++) sum += r[j * ldr + i] * wa[i];
            wa[j] = (wa[j] - sum) / sdiag[j];
        }

        for (j = 0; j < n; j++) x[ipvt[j]] = wa[j];
    }

    // ---- lm_enorm --------------------------------------------------------------------------------------

    private static double Enorm(int n, double[] x, int offset)
    {
        double s1 = 0, s2 = 0, s3 = 0, x1max = 0, x3max = 0, temp;
        double agiant = LM_SQRT_GIANT / n;

        for (int i = 0; i < n; i++)
        {
            double xabs = Math.Abs(x[offset + i]);
            if (xabs > LM_SQRT_DWARF)
            {
                if (xabs < agiant)
                {
                    s2 += xabs * xabs;
                }
                else if (xabs > x1max)
                {
                    temp = x1max / xabs;
                    s1 = 1 + s1 * Sqr(temp);
                    x1max = xabs;
                }
                else
                {
                    temp = xabs / x1max;
                    s1 += Sqr(temp);
                }
            }
            else if (xabs > x3max)
            {
                temp = x3max / xabs;
                s3 = 1 + s3 * Sqr(temp);
                x3max = xabs;
            }
            else if (xabs != 0)
            {
                temp = xabs / x3max;
                s3 += Sqr(temp);
            }
        }

        if (s1 != 0) return x1max * Math.Sqrt(s1 + (s2 / x1max) / x1max);
        if (s2 != 0)
            return s2 >= x3max
                ? Math.Sqrt(s2 * (1 + (x3max / s2) * (x3max * s3)))
                : Math.Sqrt(x3max * ((s2 / x3max) + (x3max * s3)));
        return x3max * Math.Sqrt(s3);
    }

    // ---- lm_invert (LUP) -------------------------------------------------------------------------------

    private static bool Invert(double[] A, int n, int[] P, double[] ws, double[] IA)
    {
        Array.Copy(A, ws, n * n);
        for (int i = 0; i < n; i++) P[i] = i;
        for (int i = 0; i < n; i++)
        {
            double maxA = 0.0;
            int imax = i;
            for (int k = i; k < n; k++)
            {
                double absA = Math.Abs(ws[k * n + i]);
                if (absA > maxA) { maxA = absA; imax = k; }
            }
            if (maxA < 1e-30) return false;
            if (imax != i)
            {
                (P[i], P[imax]) = (P[imax], P[i]);
                for (int k = 0; k < n; ++k) (ws[i * n + k], ws[imax * n + k]) = (ws[imax * n + k], ws[i * n + k]);
            }
            for (int j = i + 1; j < n; j++)
            {
                ws[j * n + i] /= ws[i * n + i];
                for (int k = i + 1; k < n; k++) ws[j * n + k] -= ws[j * n + i] * ws[i * n + k];
            }
        }

        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                IA[i * n + j] = P[i] == j ? 1.0 : 0.0;
                for (int k = 0; k < i; k++) IA[i * n + j] -= ws[i * n + k] * IA[k * n + j];
            }
            for (int i = n - 1; i >= 0; i--)
            {
                for (int k = i + 1; k < n; k++) IA[i * n + j] -= ws[i * n + k] * IA[k * n + j];
                IA[i * n + j] = IA[i * n + j] / ws[i * n + i];
            }
        }
        return true;
    }
}
