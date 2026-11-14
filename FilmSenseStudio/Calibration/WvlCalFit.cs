#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Production;
using MathNet.Numerics.LinearAlgebra.Double;

namespace FilmSenseStudio.Calibration;

/// <summary>One LED lineshape value the wavelength-cal fit may vary: LED index (ascending wavelength) and
/// field (<see cref="ProductionCheck.FEn"/>, FBr, FExpL, FExpR, FMixL, FMixR, FAsym).</summary>
public sealed record LineshapeTerm(int Led, int Field)
{
    public string Label => $"LED{Led + 1} {ProductionCheck.FieldName(Field)}";
}

/// <summary>Outcome of <see cref="WvlCalFit.Run"/>. Fit Diffs are ×1000 (the analysis scale).</summary>
public sealed class WvlCalFitResult
{
    public double PlainFitDiff { get; init; } = double.NaN;
    public double LineshapeFitDiff { get; init; } = double.NaN;
    /// <summary>Per pad, after the plain fit and after the lineshape fit (nm).</summary>
    public double[] PlainThickness { get; init; } = Array.Empty<double>();
    public double[] FinalThickness { get; init; } = Array.Empty<double>();
    /// <summary>The lineshapes the pads were measured with (from the data files) and the fitted ones.</summary>
    public List<LedLineshape> BaseLineshapes { get; init; } = new();
    public List<LedLineshape> FinalLineshapes { get; init; } = new();
    /// <summary>Each free term's change (final − base).</summary>
    public List<(LineshapeTerm Term, double Change)> Changes { get; init; } = new();
}

/// <summary>
/// The factory WAVELENGTH-CAL FIT: the thermal-oxide pads (1–5 µm) measured on the instrument are fit to the
/// wavelength-cal model, first with only each pad's thickness free (the plain Fit Diff), then also with the
/// selected LED lineshape values free (the final lineshapes). It replaces the FS-1 web UI's "Use Wvl Offset"
/// fit: those offsets start at 0 on every fit and add to the current lineshape — the same as fitting the
/// lineshape values from their current values, which this does directly.
///
/// The LED convolution is the FS-1's own ("Auto" / FS-1 1001 integration, <see cref="LedQuadratureDensity.FilmSense"/>)
/// whatever the app setting, and — as on the FS-1 while offsets are fit — it is rebuilt on every model
/// evaluation (new lineshapes; the node count follows the current film thickness). Both fits use the same
/// convolution and the same Fit Diff: the RMS of all pads' N, C and S residuals, ×1000.
/// </summary>
public static class WvlCalFit
{
    private const LedQuadratureDensity Convolution = LedQuadratureDensity.FilmSense;

    /// <summary>The FS-1 Cal/Test page's default "Use Wvl Offset" terms (CalTest.cpp): E_L and E_R on every LED;
    /// on an 8-LED system also P on LEDs 1, 2, 6, 7, 8, E_R2 on LEDs 1 and 2, and W on LED 3.</summary>
    public static List<LineshapeTerm> DefaultTerms(int ledCount)
    {
        var t = new List<LineshapeTerm>();
        for (int i = 0; i < ledCount; i++)
        {
            t.Add(new(i, ProductionCheck.FExpL));
            t.Add(new(i, ProductionCheck.FExpR));
        }
        if (ledCount == 8)
        {
            foreach (int i in new[] { 0, 1, 5, 6, 7 }) t.Add(new(i, ProductionCheck.FEn));
            foreach (int i in new[] { 0, 1 }) t.Add(new(i, ProductionCheck.FMixR));
            t.Add(new(2, ProductionCheck.FBr));
        }
        return t.OrderBy(x => x.Led).ThenBy(x => x.Field).ToList();
    }

    /// <summary>
    /// Fits <paramref name="pads"/> (one measurement per pad, same LED set) to <paramref name="model"/> (the film
    /// whose thickness differs per pad is <paramref name="filmLayer"/>), starting from <paramref name="startNm"/>.
    /// </summary>
    public static WvlCalFitResult Run(IReadOnlyList<EllipsometryData> pads, ModelObject model, int filmLayer,
        IReadOnlyList<double> startNm, IReadOnlyList<LineshapeTerm> terms, IProgress<string>? progress, CancellationToken ct)
    {
        if (pads.Count == 0 || pads.Count != startNm.Count) throw new ArgumentException("One starting thickness per pad is needed.");
        var baseLs = pads[0].LedLineshapes?.Select(Copy).ToList();
        if (baseLs is not { Count: > 0 } || baseLs.Count != pads[0].Wavelengths.Length)
            throw new InvalidOperationException("The measurements carry no LED lineshapes (not Film Sense LED data).");
        if (pads.Any(p => p.Wavelengths.Length != baseLs.Count))
            throw new InvalidOperationException("The pad measurements do not all have the same LEDs.");
        if (terms.Any(t => t.Led < 0 || t.Led >= baseLs.Count))
            throw new InvalidOperationException("A lineshape term refers to an LED this system does not have.");

        // One model per pad (its own thickness), LED correction on, depolarization off (N, C, S only).
        var models = pads.Select(_ =>
        {
            var m = ModelClone.DeepClone(model);
            m.LedCorrectionEnabled = true;
            m.IncludeDepolarization = false;
            return m;
        }).ToList();
        Parameter Thick(int pad) => models[pad].Layers[filmLayer].Thickness;
        int nPads = pads.Count;

        double[] Residuals(double[] thick, List<LedLineshape> ls)
        {
            var all = new List<double>();
            for (int i = 0; i < nPads; i++)
            {
                ct.ThrowIfCancellationRequested();
                Thick(i).SetValueSilently(thick[i]);
                pads[i].LedLineshapes = ls;
                all.AddRange(new Optimize(pads[i], models[i], maxIter: 1, ledQuadrature: Convolution).ResidualVector());
            }
            return all.ToArray();
        }
        static double FitDiff(double[] r) => r.Length == 0 ? double.NaN : Math.Sqrt(r.Sum(v => v * v) / r.Length) * 1000.0;

        // 1) Each pad's thickness: scan ±15 % around the start (thick oxides have many local minima), then refine.
        var thick = startNm.ToArray();
        for (int i = 0; i < nPads; i++)
        {
            progress?.Report($"Finding the {i + 1}. pad's thickness…");
            double best = double.PositiveInfinity, bestT = thick[i];
            for (double t = startNm[i] * 0.85; t <= startNm[i] * 1.15; t += 4.0)
            {
                Thick(i).SetValueSilently(t);
                pads[i].LedLineshapes = baseLs;
                var r = new Optimize(pads[i], models[i], maxIter: 1, ledQuadrature: Convolution).ResidualVector();
                double c = r.Sum(v => v * v);
                if (c < best) { best = c; bestT = t; }
            }
            thick[i] = bestT;
        }

        // 2) Plain fit: the pads' thicknesses only.
        progress?.Report("Fitting the pads to the wavelength-cal model…");
        var lo = startNm.Select(t => t * 0.5).ToArray();
        var hi = startNm.Select(t => t * 1.5).ToArray();
        var steps = Enumerable.Repeat(0.01, nPads).ToArray();
        var (plain, _) = Lm(p => Residuals(p, baseLs), thick, lo, hi, steps, 60, ct,
            it => progress?.Report($"Fitting the pads to the wavelength-cal model (iteration {it})…"));
        double plainFd = FitDiff(Residuals(plain, baseLs));

        // 3) Lineshape fit: the thicknesses and the selected lineshape values, from the plain solution.
        progress?.Report("Fitting the LED lineshapes…");
        List<LedLineshape> Apply(double[] p)
        {
            var ls = baseLs.Select(Copy).ToList();
            for (int k = 0; k < terms.Count; k++) Set(ls[terms[k].Led], terms[k].Field, p[nPads + k]);
            return ls;
        }
        var p0 = plain.Concat(terms.Select(t => Get(baseLs[t.Led], t.Field))).ToArray();
        var lo2 = lo.Concat(terms.Select(t => LowerBound(baseLs[t.Led], t.Field))).ToArray();
        var hi2 = hi.Concat(terms.Select(t => UpperBound(baseLs[t.Led], t.Field))).ToArray();
        var steps2 = steps.Concat(terms.Select(t => Step(t.Field))).ToArray();
        var (final, _) = Lm(p => Residuals(p[..nPads], Apply(p)), p0, lo2, hi2, steps2, 100, ct,
            it => progress?.Report($"Fitting the LED lineshapes (iteration {it})…"));
        var finalLs = Apply(final);
        double lineshapeFd = FitDiff(Residuals(final[..nPads], finalLs));

        // Leave the pad data on the final lineshapes (what the instrument will use from now on).
        foreach (var pad in pads) pad.LedLineshapes = finalLs;

        return new WvlCalFitResult
        {
            PlainFitDiff = plainFd,
            LineshapeFitDiff = lineshapeFd,
            PlainThickness = plain,
            FinalThickness = final[..nPads],
            BaseLineshapes = baseLs,
            FinalLineshapes = finalLs,
            Changes = terms.Select((t, k) => (t, final[nPads + k] - Get(baseLs[t.Led], t.Field))).ToList(),
        };
    }

    // ---- lineshape fields ----

    public static LedLineshape Copy(LedLineshape s) => new()
    {
        P = s.P, W = s.W, E_L = s.E_L, E_R = s.E_R, E_L2 = s.E_L2, E_R2 = s.E_R2, S = s.S,
    };

    public static double Get(LedLineshape s, int field) => field switch
    {
        ProductionCheck.FEn => s.P, ProductionCheck.FBr => s.W, ProductionCheck.FExpL => s.E_L,
        ProductionCheck.FExpR => s.E_R, ProductionCheck.FMixL => s.E_L2, ProductionCheck.FMixR => s.E_R2,
        ProductionCheck.FAsym => s.S, _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static void Set(LedLineshape s, int field, double v)
    {
        switch (field)
        {
            case ProductionCheck.FEn: s.P = v; break;
            case ProductionCheck.FBr: s.W = v; break;
            case ProductionCheck.FExpL: s.E_L = v; break;
            case ProductionCheck.FExpR: s.E_R = v; break;
            case ProductionCheck.FMixL: s.E_L2 = v; break;
            case ProductionCheck.FMixR: s.E_R2 = v; break;
            case ProductionCheck.FAsym: s.S = v; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    // Generous physical bounds (the FS-1's offsets are unbounded); they only stop a fit running away.
    private static double LowerBound(LedLineshape s, int f) => f switch
    {
        ProductionCheck.FEn => s.P - 15, ProductionCheck.FBr => 1, ProductionCheck.FExpL or ProductionCheck.FExpR => 0.05,
        ProductionCheck.FMixL or ProductionCheck.FMixR => 0.3, ProductionCheck.FAsym => -0.95, _ => double.NegativeInfinity,
    };

    private static double UpperBound(LedLineshape s, int f) => f switch
    {
        ProductionCheck.FEn => s.P + 15, ProductionCheck.FBr => 4 * s.W + 20, ProductionCheck.FExpL or ProductionCheck.FExpR => 200,
        ProductionCheck.FMixL or ProductionCheck.FMixR => 5, ProductionCheck.FAsym => 0.95, _ => double.PositiveInfinity,
    };

    private static double Step(int f) => f switch
    {
        ProductionCheck.FMixL or ProductionCheck.FMixR => 1e-3,
        ProductionCheck.FAsym => 5e-4,
        _ => 1e-2,
    };

    // ---- Levenberg–Marquardt on a residual vector (forward-difference Jacobian, box bounds) ----

    private static (double[] P, double Cost) Lm(Func<double[], double[]> residuals, double[] p0, double[] lo, double[] hi,
        double[] steps, int maxIter, CancellationToken ct, Action<int>? iteration)
    {
        int m = p0.Length;
        var p = p0.Select((v, j) => Math.Clamp(v, lo[j], hi[j])).ToArray();
        var r = residuals(p);
        double cost = r.Sum(v => v * v);
        double lambda = 1e-3;

        for (int iter = 1; iter <= maxIter; iter++)
        {
            ct.ThrowIfCancellationRequested();
            iteration?.Invoke(iter);
            int n = r.Length;
            var jac = new DenseMatrix(n, m);
            for (int j = 0; j < m; j++)
            {
                double h = p[j] + steps[j] <= hi[j] ? steps[j] : -steps[j];
                var pj = (double[])p.Clone();
                pj[j] += h;
                var rj = residuals(pj);
                for (int i = 0; i < n; i++) jac[i, j] = (rj[i] - r[i]) / h;
            }
            var jt = jac.Transpose();
            var a = jt * jac;
            var g = jt * DenseVector.OfArray(r);

            bool improved = false;
            for (int tries = 0; tries < 12; tries++)
            {
                var aa = a.Clone();
                for (int j = 0; j < m; j++) aa[j, j] += lambda * Math.Max(a[j, j], 1e-12);
                double[] delta;
                try { delta = aa.Solve(-g).ToArray(); }
                catch { lambda *= 10; continue; }
                var pn = p.Select((v, j) => Math.Clamp(v + delta[j], lo[j], hi[j])).ToArray();
                var rn = residuals(pn);
                double cn = rn.Sum(v => v * v);
                if (double.IsFinite(cn) && cn < cost)
                {
                    bool converged = (cost - cn) <= 1e-10 * cost;
                    p = pn; r = rn; cost = cn;
                    lambda = Math.Max(lambda / 10, 1e-12);
                    improved = true;
                    if (converged) return (p, cost);
                    break;
                }
                lambda *= 10;
            }
            if (!improved) break;   // no step reduces the cost: converged (or stuck)
        }
        return (p, cost);
    }
}
