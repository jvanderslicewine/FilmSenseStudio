#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;

namespace FilmSenseStudio.Data;

/// <summary>
/// Which lineshape SHAPE parameters the calibration fit varies vs holds FIXED, and the values to hold.
/// Defaults fit everything (the historical behavior). The two Gaussian/exponential mixing exponents
/// (E_L2, E_R2) are held together; the symmetry term S is held on its own.
/// </summary>
public sealed record LedFitOptions(
    bool FitMixing = true, double MixingFix = 1.5,
    bool FitSymmetry = true, double SymmetryFix = 0.0)
{
    public static readonly LedFitOptions Default = new();

    /// <summary>The PRODUCTION fit method: mixing terms E_L2/E_R2 held at 1.5, symmetry S fitted
    /// (with the standard two-stage start). Recorded spectra loaded for simulation are always fit this
    /// way, whatever the Fit Settings panel shows, so they compare with the production history.</summary>
    public static readonly LedFitOptions Production = new(FitMixing: false, MixingFix: 1.5, FitSymmetry: true, SymmetryFix: 0.0);
}

/// <summary>Result of fitting one LED's lineshape to a measured spectrum: the fitted shape
/// parameters plus the amplitude/baseline nuisance parameters (the lineshape itself has fixed
/// unit amplitude). <see cref="Warning"/> is non-null when the fit converged to physically
/// suspect values (nothing is silently clamped).</summary>
public sealed record LedFitResult(
    LedLineshape Shape, double Amplitude, double Baseline, bool Ok, string? Warning,
    double ErrOverAmp = 0)
{
    /// <summary>Fit quality on the app-wide Fit Diff scale (RMS residual × 1000, matching
    /// Optimize.ComputeMSE): the legacy err metric <see cref="ErrOverAmp"/> (RMS residual over
    /// the fit window / fitted amplitude) × 1000. 0 when the fit never ran.</summary>
    public double FitDiff => 1000.0 * ErrOverAmp;
}

/// <summary>
/// Fits the Film Sense LED lineshape ("New Fit" — the model in <see cref="LedLineshape"/>) to a
/// spectrometer spectrum, and synthesizes spectra from known parameters (used by the Factory
/// Setup calibration's simulated path and by the fwdtest regression).
/// Model: counts(λ) = A · GE(λ; P, W, E_L, E_R, E_L2, E_R2, S) — 8 free parameters; the input
/// must be dark-subtracted (no baseline term, matching the legacy factory tool).
/// </summary>
public static class LedLineshapeFitter
{
    /// <summary>
    /// Fit the lineshape to (wavelengths, counts). The <paramref name="seed"/> (typically the
    /// factory-table row for this LED) bounds the peak search (±6·seed.W); the fit window itself
    /// is the legacy factory tool's rule (CDemo.cpp fitspectra): from the peak, walk out to the
    /// 25%-of-peak crossings, then widen by that width on each side. Two start strategies:
    /// <paramref name="legacyStart"/> true (DEFAULT) = the legacy tool's two-stage cold start,
    /// which reproduces historical calibrations bit-for-bit; false = single pass from the factory
    /// seed, which can settle marginally deeper in the tail-parameter valley on dim LEDs (the two
    /// differ only there; see fwdtest wvlcal / wvlcaldiag). Validated against a recorded factory
    /// cal (fwdtest wvlcal).
    /// </summary>
    public static LedFitResult Fit(double[] wavelengths, double[] counts, LedLineshape seed,
        bool legacyStart = true, LedFitOptions? options = null)
    {
        var opt = options ?? LedFitOptions.Default;
        if (wavelengths.Length != counts.Length || wavelengths.Length < 12 || seed.W <= 0)
            return new LedFitResult(FsLedDefaults.Clone(seed), 0, 0, false, "not enough data");

        double lo = seed.P - 6 * seed.W, hi = seed.P + 6 * seed.W;
        int iPeak = -1;
        for (int i = 0; i < wavelengths.Length; i++)
        {
            if (wavelengths[i] < lo || wavelengths[i] > hi) continue;
            if (iPeak < 0 || counts[i] > counts[iPeak]) iPeak = i;
        }
        if (iPeak < 0)
            return new LedFitResult(FsLedDefaults.Clone(seed), 0, 0, false, "LED window not covered by the spectrometer axis");

        double quarter = 0.25 * counts[iPeak];
        int st = iPeak, end = iPeak;
        while (st > 0 && counts[st] >= quarter) st--;
        while (end < counts.Length - 1 && counts[end] >= quarter) end++;
        int width = end - st;
        st = Math.Max(0, st - width);
        end = Math.Min(counts.Length - 1, end + width);
        if (end - st + 1 < 12)
            return new LedFitResult(FsLedDefaults.Clone(seed), 0, 0, false, "LED window not covered by the spectrometer axis");

        double[] x = wavelengths[st..(end + 1)];
        double[] y = counts[st..(end + 1)];

        // No baseline parameter — the input is dark-subtracted (the legacy tool's model is
        // amp·GE only; a free baseline is degenerate with the tails in the narrow fit window).
        var scratch = new LedLineshape();
        double Model(double wl, double[] p)
        {
            scratch.P = p[0];
            scratch.W = p[1];
            scratch.E_L = p[2];
            scratch.E_R = p[3];
            scratch.E_L2 = p[4];
            scratch.E_R2 = p[5];
            scratch.S = p[6];
            return p[7] * scratch.Evaluate(wl);
        }

        double Cost(double[] pp)
        {
            double s = 0;
            for (int i = 0; i < x.Length; i++)
            {
                double d = y[i] - Model(x[i], pp);
                s += d * d;
            }

            return s;
        }

        // Free-parameter set: always P/W/E_L/E_R/A (0,1,2,3,7); the mixing exponents E_L2/E_R2 (4,5)
        // and the symmetry term S (6) are free only when the user chose to fit them — otherwise they
        // are held at the fixed value. When everything is free (the default) the original all-free
        // steady-state fit runs unchanged, so historical calibrations still reproduce bit-for-bit.
        var freeList = new List<int> { 0, 1, 2, 3, 7 };
        if (opt.FitMixing) { freeList.Add(4); freeList.Add(5); }
        if (opt.FitSymmetry) freeList.Add(6);
        freeList.Sort();
        int[] free = freeList.ToArray();
        bool allFree = free.Length == 8;

        double[] p;
        bool ok;
        if (legacyStart)
        {
            // Legacy factory procedure : stage 1 fits P, W, E_L, E_R, A
            // from generic inits (W=15, tails 10, exponents 1, symmetric; P/A from the peak),
            // stage 2 frees the tail exponents + S. Each stage runs TO STEADY STATE (LM passes
            // repeated from their own result until the cost stops dropping): a fully converged
            // minimum is the fixed point the legacy tool's optimizer also reached, so replayed
            // historical cals reproduce their recorded numbers — a single LM pass can stall a
            // hair short on shallow (poorly-modeled) LEDs and land visibly off theirs.
            int ip = 0;
            for (int i = 1; i < y.Length; i++)
                if (y[i] > y[ip]) ip = i;
            var p1 = new[]
            {
                x[ip], 15.0, 10.0, 10.0,
                opt.FitMixing ? 1.0 : opt.MixingFix,       // E_L2 (fixed value when not fit)
                opt.FitMixing ? 1.0 : opt.MixingFix,       // E_R2
                opt.FitSymmetry ? 0.0 : opt.SymmetryFix,   // S
                y[ip],
            };
            FitSubsetSteady(p1, new[] { 0, 1, 2, 3, 7 });
            if (allFree) { (p, ok) = FitSteady(p1); }
            else { FitSubsetSteady(p1, free); p = p1; ok = true; }
        }
        else
        {
            // Seeded start from the factory table, same steady-state convergence.
            double a0 = Math.Max(1e-6, y.Max());
            double[] p0 =
            {
                seed.P, seed.W, seed.E_L, seed.E_R,
                opt.FitMixing ? seed.E_L2 : opt.MixingFix,
                opt.FitMixing ? seed.E_R2 : opt.MixingFix,
                opt.FitSymmetry ? seed.S : opt.SymmetryFix,
                a0,
            };
            if (allFree) { (p, ok) = FitSteady(p0); }
            else { FitSubsetSteady(p0, free); p = p0; ok = true; }
        }

        (double[] P, bool Ok) FitSteady(double[] p0)
        {
            var (pc, _, okc) = LmCurveFit.Fit(Model, x, y, p0);
            double prev = Cost(pc);
            for (int pass = 0; pass < 24; pass++)
            {
                var (pn, _, okn) = LmCurveFit.Fit(Model, x, y, pc);
                double cost = Cost(pn);
                if (cost < prev) { pc = pn; okc = okn; }
                if (prev - cost <= 1e-10 * (1 + cost)) break;
                prev = cost;
            }

            return (pc, okc);
        }

        void FitSubsetSteady(double[] pFull, int[] free)
        {
            double SubModel(double wl, double[] q)
            {
                var pp = (double[])pFull.Clone();
                for (int k = 0; k < free.Length; k++) pp[free[k]] = q[k];
                return Model(wl, pp);
            }

            double prev = double.MaxValue;
            for (int pass = 0; pass < 25; pass++)
            {
                var (q1, _, _) = LmCurveFit.Fit(SubModel, x, y, free.Select(k => pFull[k]).ToArray());
                var trial = (double[])pFull.Clone();
                for (int k = 0; k < free.Length; k++) trial[free[k]] = q1[k];
                double cost = Cost(trial);
                if (cost < prev)
                {
                    for (int k = 0; k < free.Length; k++) pFull[free[k]] = q1[k];
                }

                if (prev - cost <= 1e-10 * (1 + cost)) break;
                prev = cost;
            }
        }

        var shape = new LedLineshape
        {
            P = p[0], W = p[1], E_L = p[2], E_R = p[3], E_L2 = p[4], E_R2 = p[5], S = p[6],
        };

        // The legacy tool's quality metric (and part of the cmd-12 instrument payload):
        // RMS residual over the fit window, normalized by the fitted amplitude.
        double sumSq = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double d = y[i] - Model(x[i], p);
            sumSq += d * d;
        }
        double errOverAmp = p[7] > 0 ? Math.Sqrt(sumSq / x.Length) / p[7] : 0;

        return new LedFitResult(shape, p[7], 0, ok, SanityWarning(shape, p[7], seed), errOverAmp);
    }

    /// <summary>Physical sanity — reported, never silently clamped. Shared by the single-LED
    /// and simultaneous fits.</summary>
    private static string? SanityWarning(LedLineshape shape, double amplitude, LedLineshape seed)
    {
        if (shape.W <= 0) return "FWHM ≤ 0";
        if (Math.Abs(shape.S) >= 1) return "|S| ≥ 1";
        if (shape.E_L <= 0 || shape.E_R <= 0) return "tail decay ≤ 0";
        if (shape.E_L2 is <= 0.3 or >= 3 || shape.E_R2 is <= 0.3 or >= 3) return "tail exponent outside 0.3–3";
        if (amplitude <= 0) return "amplitude ≤ 0";
        if (Math.Abs(shape.P - seed.P) > 3 * seed.W) return "peak moved > 3 FWHM from seed";
        return null;
    }

    /// <summary>
    /// Fits EVERY LED simultaneously to one combined all-LEDs-on spectrum (the Continuous
    /// calibration mode): counts(λ) = Σᵢ Aᵢ·GE(λ; pᵢ), 8 free parameters per LED, seeded from
    /// the factory table. Identification is by construction — each component STARTS on its own
    /// LED's band, and because the joint model must explain every band at once, no component is
    /// left with a neighbor's light to wander onto. (Fitting the same combined spectrum one LED
    /// at a time instead mislabels LEDs: each window's peak search grabs the brightest nearby
    /// band.) Always seeded — the legacy generic cold start cannot identify components in a
    /// combined spectrum. Two stages like the legacy tool: peaks/widths/amplitudes first with
    /// the tail parameters frozen at their factory seeds, then all parameters, each run to
    /// steady state. Results come back in seed order, so LED numbering is stable.
    /// Per-LED err = RMS of the FULL-model residual over the component's support (where the
    /// component exceeds 1% of its amplitude) / Aᵢ.
    /// </summary>
    public static LedFitResult[] FitAll(double[] wavelengths, double[] counts,
        IReadOnlyList<LedLineshape> seeds, LedFitOptions? options = null)
    {
        var opt = options ?? LedFitOptions.Default;
        int n = seeds.Count;
        if (n == 0) return Array.Empty<LedFitResult>();

        LedFitResult[] FailAll(string why) =>
            seeds.Select(s => new LedFitResult(FsLedDefaults.Clone(s), 0, 0, false, why)).ToArray();

        if (wavelengths.Length != counts.Length || wavelengths.Length < 12 || seeds.Any(s => s.W <= 0))
            return FailAll("not enough data");

        // Fit range: the union of every LED's neighborhood (±8 FWHM spans the tails; the
        // near-zero valleys between bands stay in — they are what pins the tails down).
        double lo = double.MaxValue, hi = double.MinValue;
        foreach (var s in seeds)
        {
            lo = Math.Min(lo, s.P - 8 * s.W);
            hi = Math.Max(hi, s.P + 8 * s.W);
        }

        int st = 0;
        while (st < wavelengths.Length && wavelengths[st] < lo) st++;
        int end = wavelengths.Length - 1;
        while (end >= 0 && wavelengths[end] > hi) end--;
        if (end - st + 1 < 8 * n + 1)
            return FailAll("LED range not covered by the spectrometer axis");

        double[] x = wavelengths[st..(end + 1)];
        double[] y = counts[st..(end + 1)];

        // Parameter layout: 8 per LED — P, W, E_L, E_R, E_L2, E_R2, S, A (same order as Fit).
        var scratch = new LedLineshape();
        double Component(double wl, double[] p, int i)
        {
            int b = 8 * i;
            scratch.P = p[b];
            scratch.W = p[b + 1];
            scratch.E_L = p[b + 2];
            scratch.E_R = p[b + 3];
            scratch.E_L2 = p[b + 4];
            scratch.E_R2 = p[b + 5];
            scratch.S = p[b + 6];
            return p[b + 7] * scratch.Evaluate(wl);
        }

        double Model(double wl, double[] p)
        {
            double sum = 0;
            for (int i = 0; i < n; i++) sum += Component(wl, p, i);
            return sum;
        }

        double Cost(double[] pp)
        {
            double s = 0;
            for (int i = 0; i < x.Length; i++)
            {
                double d = y[i] - Model(x[i], pp);
                s += d * d;
            }

            return s;
        }

        // Seed start; amplitude ≈ tallest measured point within ±1 FWHM of the seed peak (each
        // LED dominates at its own peak even in the combined spectrum).
        var p0 = new double[8 * n];
        for (int i = 0; i < n; i++)
        {
            var s = seeds[i];
            double a0 = 0;
            for (int px = 0; px < x.Length; px++)
                if (Math.Abs(x[px] - s.P) <= s.W) a0 = Math.Max(a0, y[px]);
            int b = 8 * i;
            p0[b] = s.P;
            p0[b + 1] = s.W;
            p0[b + 2] = s.E_L;
            p0[b + 3] = s.E_R;
            // Held at the fixed value when the user chose not to fit that term (else the factory seed).
            p0[b + 4] = opt.FitMixing ? s.E_L2 : opt.MixingFix;
            p0[b + 5] = opt.FitMixing ? s.E_R2 : opt.MixingFix;
            p0[b + 6] = opt.FitSymmetry ? s.S : opt.SymmetryFix;
            p0[b + 7] = Math.Max(1e-6, a0);
        }

        (double[] P, bool Ok) FitSteady(double[] pp0)
        {
            var (pc, _, okc) = LmCurveFit.Fit(Model, x, y, pp0);
            double prev = Cost(pc);
            for (int pass = 0; pass < 24; pass++)
            {
                var (pn, _, okn) = LmCurveFit.Fit(Model, x, y, pc);
                double cost = Cost(pn);
                if (cost < prev) { pc = pn; okc = okn; }
                if (prev - cost <= 1e-10 * (1 + cost)) break;
                prev = cost;
            }

            return (pc, okc);
        }

        void FitSubsetSteady(double[] pFull, int[] free)
        {
            double SubModel(double wl, double[] q)
            {
                var pp = (double[])pFull.Clone();
                for (int k = 0; k < free.Length; k++) pp[free[k]] = q[k];
                return Model(wl, pp);
            }

            double prev = double.MaxValue;
            for (int pass = 0; pass < 25; pass++)
            {
                var (q1, _, _) = LmCurveFit.Fit(SubModel, x, y, free.Select(k => pFull[k]).ToArray());
                var trial = (double[])pFull.Clone();
                for (int k = 0; k < free.Length; k++) trial[free[k]] = q1[k];
                double cost = Cost(trial);
                if (cost < prev)
                {
                    for (int k = 0; k < free.Length; k++) pFull[free[k]] = q1[k];
                }

                if (prev - cost <= 1e-10 * (1 + cost)) break;
                prev = cost;
            }
        }

        // Stage 1 — free P/W/A only (tails frozen at their factory seeds): every component
        // locks onto its own band before the flexible tail parameters open up.
        var free1 = new int[3 * n];
        for (int i = 0; i < n; i++)
        {
            free1[3 * i] = 8 * i;
            free1[3 * i + 1] = 8 * i + 1;
            free1[3 * i + 2] = 8 * i + 7;
        }

        FitSubsetSteady(p0, free1);

        // Stage 2 — free every shape parameter EXCEPT the mixing exponents (E_L2/E_R2) and/or symmetry
        // (S) the user chose to hold fixed (those stay at the values seeded above). All-free (the
        // default) runs the original steady-state fit unchanged.
        bool allFree = opt.FitMixing && opt.FitSymmetry;
        double[] p;
        bool ok;
        if (allFree)
        {
            (p, ok) = FitSteady(p0);
        }
        else
        {
            var freeList = new List<int>();
            for (int i = 0; i < n; i++)
            {
                int bb = 8 * i;
                freeList.Add(bb); freeList.Add(bb + 1); freeList.Add(bb + 2); freeList.Add(bb + 3);
                if (opt.FitMixing) { freeList.Add(bb + 4); freeList.Add(bb + 5); }
                if (opt.FitSymmetry) freeList.Add(bb + 6);
                freeList.Add(bb + 7);
            }

            FitSubsetSteady(p0, freeList.ToArray());
            p = p0;
            ok = true;
        }

        // Per-LED results, in seed order (stable LED numbering).
        var results = new LedFitResult[n];
        for (int i = 0; i < n; i++)
        {
            int b = 8 * i;
            var shape = new LedLineshape
            {
                P = p[b], W = p[b + 1], E_L = p[b + 2], E_R = p[b + 3],
                E_L2 = p[b + 4], E_R2 = p[b + 5], S = p[b + 6],
            };
            double amp = p[b + 7];

            double sumSq = 0;
            int cnt = 0;
            for (int px = 0; px < x.Length; px++)
            {
                if (Component(x[px], p, i) < 0.01 * amp) continue;
                double d = y[px] - Model(x[px], p);
                sumSq += d * d;
                cnt++;
            }

            double errOverAmp = amp > 0 && cnt > 0 ? Math.Sqrt(sumSq / cnt) / amp : 0;
            results[i] = new LedFitResult(shape, amp, 0, ok, SanityWarning(shape, amp, seeds[i]), errOverAmp);
        }

        return results;
    }


    /// <summary>Synthesize a spectrum A·GE(λ)+B with additive Gaussian noise (Box–Muller).</summary>
    public static double[] Synthesize(double[] wavelengths, LedLineshape shape,
        double amplitude, double baseline, double noiseSigma, Random rng)
    {
        var y = new double[wavelengths.Length];
        for (int i = 0; i < y.Length; i++)
        {
            double noise = 0;
            if (noiseSigma > 0)
            {
                double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
                noise = noiseSigma * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            }

            y[i] = amplitude * shape.Evaluate(wavelengths[i]) + baseline + noise;
        }

        return y;
    }
}
