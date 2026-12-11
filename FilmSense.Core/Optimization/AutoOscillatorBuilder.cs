#nullable disable
using System;
using System.Collections.Generic;
using System.Threading;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Progressive Gaussian-oscillator placement that reproduces a reference eps-2 curve, marching from
/// the transparent (Cauchy) region toward the UV. The goal is the *minimum* number of oscillators:
/// the engine mimics a human fitter who finds a "bump", places one broadened oscillator on it, only
/// splits a bump into two when it is genuinely asymmetric, and refuses oscillators that merely chase
/// measurement noise.
///
/// Pipeline per feature:
///   1. Find the next bump: the residual (reference - committed model) is lightly smoothed and the
///      next local maximum above the noise floor - marching toward the UV - is taken as the feature
///      centre. Its flanking valleys bound the feature window [eL, eR]; the half-height points seed
///      the broadening. (Seeding at the bump *centre* - not at its rising edge - is what lets a single
///      broad Gaussian cover a whole symmetric peak instead of being split across several.)
///   2. Fit one oscillator: a variable-projection Levenberg-Marquardt over (energy, broadening), with
///      the optimal amplitude solved in closed form at every trial, is fit over the local window. The
///      LM is the same damping discipline as OpticalConstantExtractor.FitNkAtWavelength.
///   3. Keep/drop gate: the oscillator is committed only if it lowers the windowed SSE more than its
///      three free parameters "cost" (a BIC ratio test) AND its amplitude rises above the estimated
///      noise floor. This is the quantitative form of "add a complication, keep it only if it reduces
///      the error enough to be worth it" - there is no hand-tuned error threshold.
///   4. Asymmetry: with the primary committed, further oscillators are seeded at the largest remaining
///      residual inside the same window and kept only while they too pass the BIC gate. A symmetric
///      bump fails this test immediately (one Gaussian already fits it), so it stays a single
///      oscillator; a genuinely asymmetric bump gets a second (or third) only as far as it earns it.
/// After the march, a final prune removes any placed oscillator whose deletion does not worsen the BIC
/// over the full range - collapsing any accidental over-splitting across features.
///
/// The transparent region - where the reference eps-2 is ~0 - is left empty because no bump rises
/// above the noise floor there.
///
/// Used by the nk-refinement pipeline (the dispersion editor's Auto Osc button runs on
/// <see cref="DispersionFitter.AutoBuild"/>); it operates purely on arrays (the supplied background is left
/// untouched - eps-2 depends only on the oscillators).
/// </summary>
internal static class AutoOscillatorBuilder
{
    private const int MaxOscillators = 300;
    private const int MaxPerFeature = 4;        // hard cap on oscillators grown out of one bump
    private const double NoiseSigmaFloor = 2.0; // a kept oscillator's amplitude must exceed this * noise
    private const int ParamsPerOsc = 3;         // amp, energy, broadening

    private const double TaucLorentzPreferFactor = 1.25;

    /// <summary>Minimum physically-meaningful oscillator broadening (FWHM, eV) for an electronic transition
    /// in the visible/UV. Oscillators narrower than this are fitting noise, not a real band. It also sets
    /// the scale at which two absorptions stop being separately resolvable, which is what mode-counting
    /// uses to cap the oscillator count.</summary>
    private const double MinBroadeningEv = 0.05;

    /// <summary>
    /// Places oscillators to reproduce <paramref name="refEps2"/>. First tries a single Tauc-Lorentz
    /// (a genuine gapped semiconductor band - e.g. a-Si - is ONE oscillator with a hard gap that
    /// Gaussians cannot reproduce); it is kept only when it fits about as well as the Gaussian
    /// placement (far fewer parameters), otherwise the Gaussian placement is used unchanged.
    /// Returns the number of oscillators added.
    /// </summary>
    public static int Build(
        OscillatorParameters genParams, double[] energiesAsc, double[] refEps2,
        double fitLowEv, double marchStartEv, double marchMaxEv, double brEv,
        Action<string> progress = null, CancellationToken ct = default)
    {
        if (genParams == null || energiesAsc == null || refEps2 == null) return 0;
        int baseCount = genParams.Oscillators.Count;

        if (progress != null)
        {
            var humps = FindHumps(energiesAsc, refEps2, fitLowEv, marchMaxEv);
            progress.Invoke($"Reference eps2: {humps.Count} hump(s) at [{string.Join(", ", humps.Select(h => $"{h.En:F2} eV (e2 {h.Amp:F2})"))}]");
        }

        // Candidate 1: a single Tauc-Lorentz seeded from the eps2 curve (Eg pinned to the transparent
        // Cauchy edge = marchStartEv).
        var tl = TrySeedAndFitTaucLorentz(energiesAsc, refEps2, fitLowEv, marchStartEv, marchMaxEv, ct);

        // Hard-band-gap detection: the candidates are compared in eps2-CURVE space, but what the
        // downstream DATA fit punishes hardest is absorption leaking below a hard gap - a Gaussian's
        // symmetric tail leaks there while barely moving the plain curve RMS (measured: a Gaussian
        // picked over a Tauc-Lorentz on a gapped reference cost ~2x in ellipsometry RMSE). When
        // the reference has a hard gap (eps2 essentially zero over a meaningful span below the
        // onset), sub-gap residuals are weighted heavily so the comparison reflects the physics.
        var (hasHardGap, gapOnsetEv) = DetectHardGap(energiesAsc, refEps2, fitLowEv, marchMaxEv);
        double subGapHi = hasHardGap ? gapOnsetEv - 0.05 : double.NegativeInfinity;

        double tlRms = tl == null ? double.PositiveInfinity
            : WeightedEps2Rms(energiesAsc, refEps2, fitLowEv, marchMaxEv, subGapHi, e => tl.EvaluateEpsilon(e).de2);

        // Candidate 2: the Gaussian placement (existing behaviour).
        int placed = BuildGaussians(genParams, energiesAsc, refEps2, fitLowEv, marchStartEv, marchMaxEv, brEv, progress, ct);
        double gRms = WeightedEps2Rms(energiesAsc, refEps2, fitLowEv, marchMaxEv, subGapHi, e => SumAddedEps2(genParams, baseCount, e));

        // A single Tauc-Lorentz is ONE band; when the reference resolves two or more distinct bands
        // (humps separated by >= 0.5 eV - electronic transitions, not one band's fine structure), it
        // cannot represent the material no matter how close the whole-curve RMS looks (an organic's
        // weak vibronic humps barely move the RMS, so the parameter-count tolerance below would
        // collapse three real oscillators into one - the measured "Tauc-Lorentz confusion").
        var humpList = FindHumps(energiesAsc, refEps2, fitLowEv, marchMaxEv);
        bool multiBand = humpList.Count >= 2 && humpList[^1].En - humpList[0].En >= 0.5;

        // Prefer the Tauc-Lorentz when competitive: far fewer parameters and a hard band gap.
        if (tl != null && !multiBand && double.IsFinite(tlRms) && tlRms <= TaucLorentzPreferFactor * gRms)
        {
            genParams.Oscillators.RemoveRange(baseCount, genParams.Oscillators.Count - baseCount);
            genParams.Oscillators.Add(tl);
            progress?.Invoke($"Tauc-Lorentz preferred ({(hasHardGap ? "hard gap, " : "")}eps2 RMS {tlRms:G3} vs {gRms:G3} for {placed} Gaussians)");
            return 1;
        }

        // The Gaussian set is kept, but the IR-most (lowest-energy) oscillator is usually the band edge,
        // which is asymmetric (hard gap below, Lorentzian tail above). Try modelling JUST that one as a
        // Tauc-Lorentz and keep it if it fits the band-edge portion at least as well - a hybrid T-L edge +
        // Gaussian peaks. (A symmetric discrete peak fails this test, so a true multi-Gaussian material is
        // untouched.)
        TrySwapIrMostForTaucLorentz(genParams, baseCount, energiesAsc, refEps2, fitLowEv, marchStartEv, marchMaxEv, ct, progress);
        return placed;
    }

    /// <summary>
    /// Local maxima of the reference eps2 inside [lo, hi], for the diagnostic hump report: peaks above
    /// 5% of the global maximum, separated by at least 0.15 eV (the closer of two merged maxima is
    /// dropped). Purely informational - placement itself is residual-driven, not peak-driven.
    /// </summary>
    private static List<(double En, double Amp)> FindHumps(double[] e, double[] eps2, double lo, double hi)
    {
        var peaks = new List<(double En, double Amp)>();
        double gMax = 0;
        for (int i = 0; i < e.Length; i++)
            if (e[i] >= lo && e[i] <= hi && eps2[i] > gMax) gMax = eps2[i];
        if (gMax <= 0) return peaks;

        for (int i = 1; i < e.Length - 1; i++)
        {
            if (e[i] < lo || e[i] > hi) continue;
            if (eps2[i] < 0.05 * gMax) continue;
            if (eps2[i] >= eps2[i - 1] && eps2[i] > eps2[i + 1])
            {
                if (peaks.Count > 0 && e[i] - peaks[^1].En < 0.15)
                {
                    if (eps2[i] > peaks[^1].Amp) peaks[^1] = (e[i], eps2[i]);
                }
                else peaks.Add((e[i], eps2[i]));
            }
        }
        return peaks;
    }

    /// <summary>Centre energy (eV) of any supported oscillator type.</summary>
    private static double OscEnergyEv(OscillatorBase o) => o switch
    {
        GaussianOscillator g => g.En.Value,
        TaucLorentzOscillator t => t.En.Value,
        CodyLorentzOscillator c => c.En.Value,
        _ => double.NaN,
    };

    /// <summary>
    /// Tries to replace the IR-most (lowest-energy) added Gaussian with a Tauc-Lorentz. The lowest-energy
    /// absorption is normally the band edge; a T-L captures its hard gap and asymmetric tail with the same
    /// parameter count where a symmetric Gaussian cannot (the user measured T-L MSE 5.6 vs Gaussian 7 on
    /// such an edge). The swap is judged on the band-edge window alone (up to the midpoint to the next
    /// oscillator), against the reference eps2 with the OTHER oscillators subtracted, and is kept only if
    /// the T-L RMS is no worse than the Gaussian's - so a genuinely symmetric peak is left as a Gaussian.
    /// </summary>
    private static void TrySwapIrMostForTaucLorentz(
        OscillatorParameters genParams, int baseCount, double[] e, double[] eps2,
        double fitLowEv, double marchStartEv, double marchMaxEv, CancellationToken ct, Action<string> progress)
    {
        int added = genParams.Oscillators.Count - baseCount;
        if (added < 2) return;   // a single oscillator was already covered by the whole-curve T-L test

        // IR-most added oscillator and the energy of the next one up (bounds the band-edge window).
        int irIdx = -1; double irEn = double.PositiveInfinity, nextEn = double.PositiveInfinity;
        for (int i = baseCount; i < genParams.Oscillators.Count; i++)
        {
            double en = OscEnergyEv(genParams.Oscillators[i]);
            if (!double.IsFinite(en)) continue;
            if (en < irEn) { nextEn = irEn; irEn = en; irIdx = i; }
            else if (en < nextEn) nextEn = en;
        }
        if (irIdx < 0 || genParams.Oscillators[irIdx] is not GaussianOscillator irGauss) return;

        double winHi = double.IsFinite(nextEn) ? Math.Min(marchMaxEv, 0.5 * (irEn + nextEn)) : marchMaxEv;
        if (!(winHi > fitLowEv)) return;

        // Reference for the band-edge oscillator = eps2 minus every OTHER added oscillator.
        int M = Math.Min(e.Length, eps2.Length);
        var localRef = new double[M];
        for (int i = 0; i < M; i++)
        {
            double others = 0;
            for (int k = baseCount; k < genParams.Oscillators.Count; k++)
                if (k != irIdx && genParams.Oscillators[k].Enabled) others += genParams.Oscillators[k].EvaluateEpsilon(e[i]).de2;
            localRef[i] = eps2[i] - others;
        }

        double gRms = Eps2Rms(e, localRef, fitLowEv, winHi, E => irGauss.EvaluateEpsilon(E).de2);
        var tl = TrySeedAndFitTaucLorentz(e, localRef, fitLowEv, marchStartEv, winHi, ct);
        if (tl == null) return;
        double tlRms = Eps2Rms(e, localRef, fitLowEv, winHi, E => tl.EvaluateEpsilon(E).de2);

        if (double.IsFinite(tlRms) && tlRms <= gRms)
        {
            genParams.Oscillators[irIdx] = tl;
            progress?.Invoke($"IR-most oscillator -> Tauc-Lorentz (band-edge eps2 RMS {tlRms:G3} vs Gaussian {gRms:G3})");
        }
    }

    /// <summary>Weight applied to sub-gap eps2 residuals when the reference has a hard band gap.</summary>
    private const double SubGapWeight = 8.0;

    /// <summary>
    /// Detects a hard band gap in the reference eps2: the onset is the lowest energy where eps2
    /// reaches 5% of the peak, and the gap is "hard" when the span below it is at least 0.4 eV wide
    /// with essentially zero absorption (median &lt; 2% of the peak). Returns (false, NaN) otherwise.
    /// </summary>
    private static (bool HasGap, double OnsetEv) DetectHardGap(double[] e, double[] refEps2, double lo, double hi)
    {
        int M = Math.Min(e.Length, refEps2.Length);
        double peak = 0;
        for (int i = 0; i < M; i++) { if (e[i] < lo || e[i] > hi) continue; if (refEps2[i] > peak) peak = refEps2[i]; }
        if (peak <= 1e-9) return (false, double.NaN);

        double onset = double.NaN;
        for (int i = 0; i < M; i++)
        {
            if (e[i] < lo || e[i] > hi) continue;
            if (refEps2[i] >= 0.05 * peak) { onset = e[i]; break; }
        }
        if (!double.IsFinite(onset) || onset - lo < 0.4) return (false, double.NaN);

        var below = new List<double>();
        for (int i = 0; i < M; i++)
            if (e[i] >= lo && e[i] <= onset - 0.1) below.Add(refEps2[i]);
        if (below.Count < 4) return (false, double.NaN);
        below.Sort();
        double median = below[below.Count / 2];
        return median < 0.02 * peak ? (true, onset) : (false, double.NaN);
    }

    /// <summary>RMS of (model eps2 - reference) over [lo, hi] in energy.</summary>
    private static double Eps2Rms(double[] e, double[] refEps2, double lo, double hi, Func<double, double> model)
        => WeightedEps2Rms(e, refEps2, lo, hi, double.NegativeInfinity, model);

    /// <summary>RMS of (model eps2 - reference) over [lo, hi], weighting points below
    /// <paramref name="subGapHi"/> by <see cref="SubGapWeight"/> (hard-gap physics: absorption
    /// leaking into the transparent region is far worse for the data fit than a peak-shape error).</summary>
    private static double WeightedEps2Rms(double[] e, double[] refEps2, double lo, double hi, double subGapHi, Func<double, double> model)
    {
        double s = 0, wSum = 0; int M = Math.Min(e.Length, refEps2.Length);
        for (int i = 0; i < M; i++)
        {
            if (e[i] < lo || e[i] > hi) continue;
            double w = e[i] < subGapHi ? SubGapWeight : 1.0;
            double d = model(e[i]) - refEps2[i];
            s += w * d * d;
            wSum += w;
        }

        return wSum > 0 ? Math.Sqrt(s / wSum) : double.PositiveInfinity;
    }

    /// <summary>Summed eps2 of the oscillators added at or after index <paramref name="from"/>.</summary>
    private static double SumAddedEps2(OscillatorParameters genParams, int from, double e)
    {
        double s = 0;
        for (int i = from; i < genParams.Oscillators.Count; i++)
            if (genParams.Oscillators[i].Enabled) s += genParams.Oscillators[i].EvaluateEpsilon(e).de2;
        return s;
    }

    /// <summary>
    /// Seeds a Tauc-Lorentz from the eps2 curve and refines it. Eg is pinned to the transparent Cauchy
    /// edge (<paramref name="marchStartEv"/>): a shared-gap material has one bandgap, and letting Eg
    /// float collapses it. E0 from the eps2 peak, C from its FWHM, A from the peak height.
    /// </summary>
    private static TaucLorentzOscillator TrySeedAndFitTaucLorentz(
        double[] e, double[] eps2, double fitLowEv, double marchStartEv, double marchMaxEv, CancellationToken ct)
    {
        int M = Math.Min(e.Length, eps2.Length);
        if (M < 8 || !(marchMaxEv > fitLowEv)) return null;

        // Peak over the WHOLE fit range, NOT gated by the transparent-edge estimate (marchStartEv). That
        // edge comes from the UI visible-range and is frequently wrong; gating the peak search by it can
        // miss the band entirely (e.g. when the range is left at the full data span, the edge lands at the
        // deep-UV data limit and the search window is empty).
        int ip = -1; double peak = 0;
        for (int i = 0; i < M; i++) { if (e[i] < fitLowEv || e[i] > marchMaxEv) continue; if (eps2[i] > peak) { peak = eps2[i]; ip = i; } }
        if (ip < 0 || peak <= 1e-9) return null;
        double Ep = e[ip];

        // Band gap from the eps2 ONSET (lowest energy where it rises above a small fraction of the peak),
        // NOT the passed-in transparent edge. The Eg pin is tight (a shared-gap material has ONE gap), so a
        // ~0.5 eV error in the edge makes the T-L unfittable and the auto-osc falls back to Gaussians even
        // for a clean semiconductor/dielectric band (this is exactly why SiON did not get a Tauc-Lorentz).
        // Detecting Eg from the curve itself makes the recognition independent of the visible-range setting.
        double onset = 0.05 * peak, eg = marchStartEv;
        for (int i = 0; i <= ip; i++) { if (e[i] < fitLowEv) continue; if (eps2[i] >= onset) { eg = Math.Max(0.05, e[i] - 0.15); break; } }
        eg = Math.Clamp(eg, 0.05, Ep - 0.1);

        double half = 0.5 * peak, eLo = e[0], eHi = e[M - 1];
        for (int i = ip; i >= 0; i--) { if (eps2[i] < half) { eLo = e[i]; break; } }
        for (int i = ip; i < M; i++) { if (eps2[i] < half) { eHi = e[i]; break; } }
        double C = Math.Clamp(eHi - eLo, 0.2, 8.0);
        double E0 = Ep;
        double unit = new TaucLorentzOscillator(1.0, C, E0, eg, true).EvaluateEpsilon(Ep).de2;
        double A = unit > 1e-9 ? peak / unit : 50.0;

        var tl = new TaucLorentzOscillator(A, C, E0, eg, true);
        tl.Eg.Min = Math.Max(0.05, eg - 0.3); tl.Eg.Max = eg + 0.3;   // pin near the DETECTED eps2 onset
        FitParamsEps2(new[] { tl.Amp, tl.Br, tl.En, tl.Eg }, e, eps2, fitLowEv, marchMaxEv, E => tl.EvaluateEpsilon(E).de2, ct);
        return tl;
    }

    /// <summary>Damped least-squares fit of a parameter set against a reference eps2 over [lo, hi].</summary>
    private static void FitParamsEps2(
        Parameter[] ps, double[] e, double[] eps2, double lo, double hi, Func<double, double> eval, CancellationToken ct)
    {
        int P = ps.Length, MM = Math.Min(e.Length, eps2.Length);
        var idx = new List<int>(); for (int i = 0; i < MM; i++) if (e[i] >= lo && e[i] <= hi) idx.Add(i);
        int M = idx.Count; if (M < P + 1) return;

        double Cost() { double s = 0; foreach (int i in idx) { double d = eval(e[i]) - eps2[i]; s += d * d; } return s; }
        double lambda = 1e-3, cost = Cost();
        for (int iter = 0; iter < 200 && !ct.IsCancellationRequested; iter++)
        {
            var r0 = new double[M]; for (int t = 0; t < M; t++) r0[t] = eval(e[idx[t]]);
            var J = new double[M, P];
            for (int j = 0; j < P; j++)
            {
                double x = ps[j].Value, h = Math.Max(1e-6, Math.Abs(x) * 1e-3);
                double xp = Math.Min(ps[j].Max, x + h); ps[j].SetValueSilently(xp); double hh = xp - x;
                if (hh <= 0) { double xm = Math.Max(ps[j].Min, x - h); ps[j].SetValueSilently(xm); hh = x - xm; for (int t = 0; t < M; t++) J[t, j] = hh > 0 ? (r0[t] - eval(e[idx[t]])) / hh : 0; }
                else for (int t = 0; t < M; t++) J[t, j] = (eval(e[idx[t]]) - r0[t]) / hh;
                ps[j].SetValueSilently(x);
            }
            var A = new double[P, P]; var b = new double[P];
            for (int t = 0; t < M; t++) { double res = eps2[idx[t]] - r0[t]; for (int a = 0; a < P; a++) { b[a] += J[t, a] * res; for (int c = 0; c < P; c++) A[a, c] += J[t, a] * J[t, c]; } }
            bool step = false;
            for (int tries = 0; tries < 12 && !step; tries++)
            {
                var H = new double[P, P]; for (int a = 0; a < P; a++) for (int c = 0; c < P; c++) H[a, c] = A[a, c]; for (int a = 0; a < P; a++) H[a, a] *= (1 + lambda);
                var dx = SolveLinear(H, b); if (dx == null) { lambda *= 10; continue; }
                var saved = new double[P]; for (int a = 0; a < P; a++) saved[a] = ps[a].Value;
                for (int a = 0; a < P; a++) ps[a].SetValueSilently(Math.Clamp(saved[a] + dx[a], ps[a].Min, ps[a].Max));
                double c2 = Cost();
                if (c2 < cost && !double.IsNaN(c2)) { cost = c2; lambda = Math.Max(lambda / 3, 1e-9); step = true; }
                else { for (int a = 0; a < P; a++) ps[a].SetValueSilently(saved[a]); lambda = Math.Min(lambda * 5, 1e12); }
            }
            if (!step) break;
            if (cost < 1e-12) break;
        }
    }

    /// <summary>
    /// Appends Gaussian oscillators to <paramref name="genParams"/> so the model eps-2 matches
    /// <paramref name="refEps2"/> over the absorbing region. Returns the number of oscillators added.
    /// </summary>
    /// <param name="energiesAsc">Ascending photon-energy grid (eV).</param>
    /// <param name="refEps2">Reference eps-2 sampled on that grid.</param>
    /// <param name="fitLowEv">Pinned low-energy edge of the fit range (= EvNm / transparentMaxWl).</param>
    /// <param name="marchStartEv">First candidate energy (= EvNm / transparentMinWl, the transparent short-wavelength edge).</param>
    /// <param name="marchMaxEv">Highest candidate energy / UV end (= EvNm / dataMinWl).</param>
    /// <param name="brEv">User broadening / resolution (eV): initial broadening, search step base, and inter-feature spacing.</param>
    private static int BuildGaussians(
        OscillatorParameters genParams, double[] energiesAsc, double[] refEps2,
        double fitLowEv, double marchStartEv, double marchMaxEv, double brEv,
        Action<string> progress = null, CancellationToken ct = default)
    {
        if (genParams == null || energiesAsc == null || refEps2 == null) return 0;
        int m = Math.Min(energiesAsc.Length, refEps2.Length);
        if (m == 0) return 0;
        if (!(brEv > 0)) brEv = 0.3;
        if (!(marchMaxEv > marchStartEv)) return 0;

        double res = brEv;

        // Running model eps-2 from committed oscillators (background contributes only eps-1).
        var modelEps2 = new double[m];
        foreach (var osc in genParams.Oscillators)
            if (osc.Enabled)
                for (int i = 0; i < m; i++) modelEps2[i] += osc.EvaluateEpsilon(energiesAsc[i]).de2;

        // Noise floor: robust point-noise estimate from the second differences of the reference over the
        // active range. For white noise Var(2nd diff) = 6 sigma^2, so sigma ~ 1.4826 * MAD / sqrt(6).
        double sigmaNoise = EstimateNoise(energiesAsc, refEps2, fitLowEv, marchMaxEv);
        double ampFloor = NoiseSigmaFloor * sigmaNoise;

        // Light smoothing window (in points) for bump finding. Kept short and capped so a coarse
        // user resolution does not pre-merge fine structure the data itself can resolve; noise
        // robustness still comes from the amplitude/BIC gates below, not from heavy pre-smoothing.
        double medSpacing = MedianSpacing(energiesAsc);
        int dpts = Math.Clamp((int)Math.Round(0.25 * res / Math.Max(1e-9, medSpacing)), 1, 3);
        int swin = 2 * dpts + 1;

        // ---------- local helpers ----------

        // Unit-amplitude Gaussian eps-2 shape (matches GaussianOscillator.EvaluateEpsilon de2).
        double[] MakeShape(double en, double br)
        {
            double fwhm = Math.Max(br, 1e-12);
            double sigma = fwhm / (2.0 * Math.Sqrt(Math.Log(2.0)));
            var s = new double[m];
            for (int i = 0; i < m; i++)
            {
                double e = energiesAsc[i];
                double zMinus = (e - en) / sigma;
                double zPlus = (e + en) / sigma;
                s[i] = Math.Exp(-zMinus * zMinus) - Math.Exp(-zPlus * zPlus);
            }

            return s;
        }

        // Windowed sum of squared error and point count for "others (+ amp*shape)" vs reference.
        (double sse, int n) Sse(double[] others, double[] shape, double amp, double lo, double hi)
        {
            double sum = 0; int n = 0;
            for (int i = 0; i < m; i++)
            {
                double e = energiesAsc[i];
                if (e < lo || e > hi) continue;
                double mod = others[i] + (shape != null ? amp * shape[i] : 0.0);
                double d = mod - refEps2[i];
                sum += d * d; n++;
            }

            return (sum, n);
        }

        // Closed-form non-negative amplitude best fitting the residual (refEps2 - others) over [lo, hi].
        double FitAmp(double[] others, double[] shape, double lo, double hi)
        {
            double num = 0, den = 0;
            for (int i = 0; i < m; i++)
            {
                double e = energiesAsc[i];
                if (e < lo || e > hi) continue;
                num += (refEps2[i] - others[i]) * shape[i];
                den += shape[i] * shape[i];
            }

            return den > 1e-30 ? Math.Max(0.0, num / den) : 0.0;
        }

        // Variable-projection Levenberg-Marquardt for ONE oscillator over [lo, hi]: it optimises
        // (energy, broadening) by Gauss-Newton with damping, solving the optimal amplitude in closed
        // form at every trial.
        (double amp, double en, double br, double[] shape, double sse) FitOscLM(
            double[] others, double lo, double hi, double enSeed, double brSeed)
        {
            // Allow an oscillator as narrow as the data grid supports (not just half the user resolution),
            // so fine structure can be fit even when res is set coarse - but never narrower than a real
            // electronic transition (MinBroadeningEv); below that it would be fitting noise.
            double brLo = Math.Max(0.5 * MinBroadeningEv, Math.Min(0.5 * res, 2.0 * medSpacing));
            double brHi = Math.Min(5.0, Math.Max(2.0 * res, hi - lo));
            double enLo = Math.Max(1e-3, lo);
            double enHi = hi;

            double en = Math.Clamp(enSeed, enLo, enHi);
            double br = Math.Clamp(brSeed, brLo, brHi);

            double[] shape = MakeShape(en, br);
            double amp = FitAmp(others, shape, lo, hi);
            double cost = Sse(others, shape, amp, lo, hi).sse;

            double lambda = 1e-3;

            for (int iter = 0; iter < 25; iter++)
            {
                double hEn = Math.Max(1e-4, Math.Abs(en) * 1e-3);
                double hBr = Math.Max(1e-4, Math.Abs(br) * 1e-3);

                var sEn = MakeShape(en + hEn, br); double aEn = FitAmp(others, sEn, lo, hi);
                var sBr = MakeShape(en, br + hBr); double aBr = FitAmp(others, sBr, lo, hi);

                double g00 = 0, g01 = 0, g11 = 0, b0 = 0, b1 = 0;
                for (int i = 0; i < m; i++)
                {
                    double e = energiesAsc[i];
                    if (e < lo || e > hi) continue;
                    double model = others[i] + amp * shape[i];
                    double r = refEps2[i] - model;
                    double jEn = (others[i] + aEn * sEn[i] - model) / hEn;
                    double jBr = (others[i] + aBr * sBr[i] - model) / hBr;
                    g00 += jEn * jEn; g01 += jEn * jBr; g11 += jBr * jBr;
                    b0 += jEn * r; b1 += jBr * r;
                }

                bool stepTaken = false;
                for (int tries = 0; tries < 8 && !stepTaken; tries++)
                {
                    double d00 = g00 * (1 + lambda);
                    double d11 = g11 * (1 + lambda);
                    double det = d00 * d11 - g01 * g01;
                    if (Math.Abs(det) < 1e-30) { lambda *= 10; continue; }

                    double dEn = (b0 * d11 - b1 * g01) / det;
                    double dBr = (b1 * d00 - b0 * g01) / det;

                    double enT = Math.Clamp(en + dEn, enLo, enHi);
                    double brT = Math.Clamp(br + dBr, brLo, brHi);
                    var shT = MakeShape(enT, brT);
                    double aT = FitAmp(others, shT, lo, hi);
                    double cT = Sse(others, shT, aT, lo, hi).sse;

                    if (cT < cost && double.IsFinite(cT))
                    {
                        en = enT; br = brT; amp = aT; shape = shT; cost = cT;
                        lambda = Math.Max(lambda / 3.0, 1e-9);
                        stepTaken = true;
                    }
                    else
                    {
                        lambda = Math.Min(lambda * 5.0, 1e9);
                    }
                }

                if (!stepTaken) break;
            }

            return (amp, en, br, shape, cost);
        }

        // BIC ratio test: is the SSE reduction worth ParamsPerOsc extra parameters over n points?
        bool BicJustifiesAdding(double sseBefore, double sseAfter, int n)
        {
            if (n <= ParamsPerOsc + 1) return sseAfter < sseBefore;
            if (!(sseBefore > 1e-30)) return false;
            double ratio = sseAfter / sseBefore;
            double threshold = Math.Exp(-ParamsPerOsc * Math.Log(n) / n);
            return ratio < threshold;
        }

        int baseCount = genParams.Oscillators.Count; // only prune oscillators we add below
        int placed = 0;
        double startE = marchStartEv;

        // The number of RESOLVABLE absorption modes the curve supports. We place freely below and then
        // force the count down to this physical cap (step 6b): capping the placement loop itself lets
        // spurious asymmetry oscillators consume the budget and crowd out real, separate bumps.
        int modeCap = CountResolvableModes(energiesAsc, refEps2, fitLowEv, marchMaxEv, out var modeCenters);
        progress?.Invoke($"Resolvable modes: {modeCap}, centers [{string.Join(", ", modeCenters.Select(cc => cc.ToString("F2")))}]");

        while (placed < MaxOscillators)
        {
            if (ct.IsCancellationRequested) break;

            // ---- 1) Find the next bump in the smoothed residual ----
            var residual = new double[m];
            for (int i = 0; i < m; i++) residual[i] = refEps2[i] - modelEps2[i];
            var rs = Smooth(residual, swin);

            if (!NextFeature(rs, energiesAsc, startE, ampFloor, marchMaxEv,
                             out int p, out double eL, out double eR, out double peak))
                break; // no remaining bump above the noise floor

            double enC = energiesAsc[p];

            // Half-height width seed.
            double half = 0.5 * peak;
            double erh = enC, elh = enC;
            for (int i = p; i < m; i++) { if (energiesAsc[i] > eR || rs[i] < half) { erh = energiesAsc[i]; break; } }
            for (int i = p; i >= 0; i--) { if (energiesAsc[i] < eL || rs[i] < half) { elh = energiesAsc[i]; break; } }
            double brSeed = Math.Min(5.0, Math.Max(0.5 * res, erh - elh));

            // Local fit/eval window (keeps the BIC point count meaningful; tails into transparent are ~0).
            double loW = Math.Max(fitLowEv, eL - res);
            double hiW = Math.Min(marchMaxEv, eR + res);

            // ---- 2) Fit one oscillator over the local window ----
            var (amp, en, br, shape, _) = FitOscLM(modelEps2, loW, hiW, enC, brSeed);

            // ---- 3) Keep/drop gate (BIC + noise floor) ----
            var (sseBare, nWin) = Sse(modelEps2, null, 0, loW, hiW);
            var (sseWith, _) = Sse(modelEps2, shape, amp, loW, hiW);
            double advanceTo = Math.Max(en, enC) + res;

            bool accepted = amp >= ampFloor && BicJustifiesAdding(sseBare, sseWith, nWin);
            if (!accepted)
            {
                startE = advanceTo > startE ? advanceTo : eR + 0.5 * res;
                if (startE > marchMaxEv) break;
                continue;
            }

            // Commit primary.
            for (int i = 0; i < m; i++) modelEps2[i] += amp * shape[i];
            AddOscillator(genParams, amp, br, en);
            placed++;
            progress?.Invoke($"Auto oscillator {placed} @ {en:G4} eV (br {br:G3})");

            // ---- 4) Asymmetry: add further oscillators in THIS bump only while BIC justifies ----
            for (int extra = 1; extra < MaxPerFeature && placed < MaxOscillators; extra++)
            {
                if (ct.IsCancellationRequested) break;

                double seedEn = double.NaN, worst = 0;
                for (int i = 0; i < m; i++)
                {
                    double e = energiesAsc[i];
                    if (e < loW || e > hiW) continue;
                    double r = refEps2[i] - modelEps2[i];
                    if (r > worst) { worst = r; seedEn = e; }
                }

                if (double.IsNaN(seedEn) || worst < ampFloor) break;

                var f2 = FitOscLM(modelEps2, loW, hiW, seedEn, res);
                var (sseBefore2, n2) = Sse(modelEps2, null, 0, loW, hiW);
                var (sseAfter2, _) = Sse(modelEps2, f2.shape, f2.amp, loW, hiW);
                if (!(f2.amp >= ampFloor && BicJustifiesAdding(sseBefore2, sseAfter2, n2))) break;

                for (int i = 0; i < m; i++) modelEps2[i] += f2.amp * f2.shape[i];
                AddOscillator(genParams, f2.amp, f2.br, f2.en);
                placed++;
                progress?.Invoke($"Auto oscillator {placed} @ {f2.en:G4} eV (br {f2.br:G3}, asymmetry)");
            }

            // Next bump: resume just past this feature.
            startE = Math.Max(advanceTo, eR + 0.5 * res);
            if (startE > marchMaxEv) break;
        }

        // ---- 5) Joint refine: re-optimise ALL placed oscillators (amp, en, br) together against the
        // reference eps-2. Greedy seeds are good starting points but only become an expert-quality fit
        // once the overlapping oscillators are optimised jointly. ----
        progress?.Invoke("Joint refine of placed oscillators...");
        JointRefineEps2(genParams, baseCount, energiesAsc, refEps2, fitLowEv, marchMaxEv, ct);
        RebuildModel(genParams, energiesAsc, modelEps2);

        // ---- 6) Final prune: drop any added oscillator whose removal does not worsen the BIC ----
        placed -= PruneRedundant(genParams, baseCount, energiesAsc, refEps2, modelEps2,
                                 fitLowEv, marchMaxEv, BicJustifiesAdding, progress);

        // ---- 6b) Enforce the resolvable-mode cap. The BIC prune leaves over-split oscillators in place on
        // a smooth curve (they DO lower the eps-2 SSE, so statistical parsimony cannot remove them); this
        // physical cap finally does, greedily dropping whichever added oscillator least increases the SSE
        // until the count is within the number of modes the curve actually resolves. ----
        while (genParams.Oscillators.Count - baseCount > modeCap)
        {
            // Mode-AWARE dropping: only an oscillator whose nearest mode is shared with another is a
            // drop candidate. A purely SSE-greedy drop allocates the survivors to wherever eps2 is
            // largest - on a weakly-absorbing multi-band film it kept TWO oscillators on the strong
            // UV-edge band and none on a real visible band, and the final refine then stretched one
            // survivor across two bands into a shape the data fit rejected outright. Keeping one
            // oscillator per resolvable mode is the cap's actual physical meaning.
            var droppable = new List<int>();
            if (modeCenters.Count > 0)
            {
                int added = genParams.Oscillators.Count - baseCount;
                var assign = new int[added];
                var mult = new int[modeCenters.Count];
                for (int k = 0; k < added; k++)
                {
                    double en = OscEnergyEv(genParams.Oscillators[baseCount + k]);
                    int best = 0;
                    for (int q = 1; q < modeCenters.Count; q++)
                        if (Math.Abs(en - modeCenters[q]) < Math.Abs(en - modeCenters[best])) best = q;
                    assign[k] = best; mult[best]++;
                }
                for (int k = 0; k < added; k++)
                    if (mult[assign[k]] >= 2) droppable.Add(baseCount + k);
            }
            if (droppable.Count == 0)
                droppable.AddRange(Enumerable.Range(baseCount, genParams.Oscillators.Count - baseCount));

            int drop = -1; double bestSse = double.PositiveInfinity;
            foreach (int k in droppable)
            {
                var saved = genParams.Oscillators[k];
                genParams.Oscillators.RemoveAt(k);
                double s = 0;
                for (int i = 0; i < m; i++)
                {
                    double ee = energiesAsc[i];
                    if (ee < fitLowEv || ee > marchMaxEv) continue;
                    double mod = 0;
                    foreach (var o in genParams.Oscillators) if (o.Enabled) mod += o.EvaluateEpsilon(ee).de2;
                    double d = mod - refEps2[i]; s += d * d;
                }

                genParams.Oscillators.Insert(k, saved);
                if (s < bestSse) { bestSse = s; drop = k; }
            }

            if (drop < 0) break;
            genParams.Oscillators.RemoveAt(drop);
            placed--;
            progress?.Invoke($"Mode cap: dropped an over-split oscillator (curve resolves {modeCap} mode(s))");
        }

        RebuildModel(genParams, energiesAsc, modelEps2);

        // ---- 7) One more joint refine now that the set is final. ----
        JointRefineEps2(genParams, baseCount, energiesAsc, refEps2, fitLowEv, marchMaxEv, ct);

        return placed;
    }

    /// <summary>
    /// Number of oscillators the eps-2 curve actually supports = its resolvable absorption modes. Two
    /// oscillators closer than the minimum physical broadening are NOT separately resolvable, so they read
    /// as one mode. This caps the placement so a smooth single band is not fit by several oscillators
    /// chasing its exact curvature - which the BIC-on-eps2 gate cannot prevent, because on a smooth,
    /// densely-sampled curve the extra oscillators genuinely DO lower the SSE (more points than the penalty
    /// can offset), so statistical parsimony fails and only a physical mode count protects against it.
    /// Modes = prominent interior local maxima of eps-2 smoothed at the minimum-broadening scale, plus one
    /// edge mode when the peak sits at a measurement boundary (a band whose peak lies outside the measured
    /// range, i.e. a monotonic flank - the case that was being over-fit).
    /// </summary>
    private static int CountResolvableModes(double[] e, double[] eps2, double loEv, double hiEv, out List<double> centers)
    {
        centers = new List<double>();
        int M = Math.Min(e.Length, eps2.Length);
        var idx = new List<int>();
        for (int i = 0; i < M; i++) if (e[i] >= loEv && e[i] <= hiEv) idx.Add(i);
        int n = idx.Count;
        if (n < 5) return 1;

        // Box-smooth at the minimum-broadening scale so noise finer than a real oscillator (and two
        // oscillators closer than it) cannot create separate modes.
        var s = new double[n];
        for (int a = 0; a < n; a++)
        {
            double ec = e[idx[a]], sum = 0; int cnt = 0;
            for (int b = 0; b < n; b++)
            {
                if (Math.Abs(e[idx[b]] - ec) > 0.5 * MinBroadeningEv) continue;
                sum += eps2[idx[b]]; cnt++;
            }
            s[a] = cnt > 0 ? sum / cnt : eps2[idx[a]];
        }

        double peak = 0; int ipk = 0;
        for (int a = 0; a < n; a++) if (s[a] > peak) { peak = s[a]; ipk = a; }
        if (peak <= 1e-12) return 1;
        double prom = 0.04 * peak;   // a real feature rises >~4% of the peak above its flanking valleys

        int modes = 0;
        var maxima = new List<double>();
        for (int a = 1; a < n - 1; a++)
        {
            if (!(s[a] >= s[a - 1] && s[a] > s[a + 1])) continue;   // local maximum (plateau-tolerant)
            double lv = s[a]; for (int b = a - 1; b >= 0 && s[b] <= s[a]; b--) lv = Math.Min(lv, s[b]);
            double rv = s[a]; for (int b = a + 1; b < n && s[b] <= s[a]; b++) rv = Math.Min(rv, s[b]);
            if (s[a] - Math.Max(lv, rv) >= prom) { modes++; maxima.Add(e[idx[a]]); }  // prominence above the key col
        }

        // Edge mode: the peak sits within one broadening of a boundary => its true peak is at/beyond the
        // measured range (a monotonic flank), which one oscillator represents.
        if (e[idx[ipk]] >= hiEv - MinBroadeningEv || e[idx[ipk]] <= loEv + MinBroadeningEv)
        {
            modes++;
            maxima.Add(e[idx[ipk]]);
        }

        // Shoulder modes: a weak band overlapped by a stronger neighbour's flank need not create a
        // local maximum at all - it reads as a plateau/shoulder (the 37nm organic: its 2.5-3 eV band
        // sits on the 4.2 eV band's rising flank; ground truth has an oscillator there, and the
        // maxima count above can never see it). A shoulder is a region of NEGATIVE curvature (its own
        // bump bends the curve down) with meaningful amplitude, well away from every counted maximum
        // (>= 0.5 eV - anything closer is that band's own shape or node ripple, which this rule
        // deliberately does not count). Each such connected region is one extra resolvable mode.
        modes += CountShoulderRegions(e, idx, s, peak, maxima);

        centers = maxima;
        return Math.Max(1, modes);
    }

    /// <summary>Connected regions of negative curvature (box-smoothed at 0.2 eV) with eps2 >= 6% of
    /// the peak, every point >= 0.5 eV from all counted maxima, spanning >= 0.1 eV. See the caller.</summary>
    private static int CountShoulderRegions(double[] e, List<int> idx, double[] s, double peak, List<double> maxima)
    {
        int n = idx.Count;
        if (n < 7 || peak <= 1e-12) return 0;

        // Coarser smoothing for the curvature (the mode-count smoothing at MinBroadeningEv is too
        // fine - per-point noise would dominate the second derivative).
        const double ShoulderScaleEv = 0.2;
        var c = new double[n];
        for (int a = 0; a < n; a++)
        {
            double ec = e[idx[a]], sum = 0; int cnt = 0;
            for (int b = 0; b < n; b++)
            {
                if (Math.Abs(e[idx[b]] - ec) > 0.5 * ShoulderScaleEv) continue;
                sum += s[b]; cnt++;
            }
            c[a] = cnt > 0 ? sum / cnt : s[a];
        }

        // Second derivative (non-uniform 3-point).
        var d2 = new double[n];
        bool anyNeg = false;
        for (int a = 1; a < n - 1; a++)
        {
            double h1 = e[idx[a]] - e[idx[a - 1]], h2 = e[idx[a + 1]] - e[idx[a]];
            if (h1 <= 0 || h2 <= 0) continue;
            d2[a] = 2.0 * (c[a - 1] / (h1 * (h1 + h2)) - c[a] / (h1 * h2) + c[a + 1] / (h2 * (h1 + h2)));
            if (d2[a] < 0) anyNeg = true;
        }
        if (!anyNeg) return 0;

        // The curvature gate is LOCAL: a lobe qualifies when its downward bend is a meaningful
        // fraction of what a band of the shoulder's own height would produce (~2*s/W^2 with W ~ 1 eV,
        // i.e. -d2 >= 0.4*s). Gating against the global maximum curvature instead silently rejects
        // every weak shoulder next to a sharp strong band (the strong band's curvature scales with
        // ITS amplitude - the 37nm organic's 2.7 eV band was 1.5% of the UV band's curvature and
        // real).
        bool Qualifies(int a) =>
            a >= 1 && a < n - 1
            && -d2[a] >= 0.4 * s[a]
            && s[a] >= 0.06 * peak
            && maxima.All(m => Math.Abs(e[idx[a]] - m) >= 0.5);

        int regions = 0;
        int runStart = -1;
        for (int a = 1; a <= n - 1; a++)
        {
            bool q = a < n - 1 && Qualifies(a);
            if (q && runStart < 0) runStart = a;
            if (!q && runStart >= 0)
            {
                if (Math.Abs(e[idx[a - 1]] - e[idx[runStart]]) >= 0.1)
                {
                    regions++;
                    // The region's centre joins the mode centers so the cap's mode-aware dropping
                    // protects an oscillator sitting on this shoulder band.
                    maxima.Add(0.5 * (e[idx[runStart]] + e[idx[a - 1]]));
                }
                runStart = -1;
            }
        }

        return regions;
    }

    private static void RebuildModel(OscillatorParameters genParams, double[] energies, double[] modelEps2)
    {
        int m = modelEps2.Length;
        Array.Clear(modelEps2, 0, m);
        foreach (var osc in genParams.Oscillators)
            if (osc.Enabled)
                for (int i = 0; i < m; i++) modelEps2[i] += osc.EvaluateEpsilon(energies[i]).de2;
    }

    private static double GaussDe2(double e, double amp, double en, double br) => GaussianOscillator.Absorption(e, amp, en, br);

    /// <summary>
    /// Multi-oscillator Levenberg-Marquardt that jointly optimises (amp, en, br) of every oscillator
    /// added during this build (index >= <paramref name="baseCount"/>) against the reference eps-2 over
    /// [<paramref name="lowEv"/>, <paramref name="hiEv"/>]. Pre-existing oscillators contribute a fixed
    /// baseline. Uses a numeric Jacobian and damped normal equations (Gaussian elimination with partial
    /// pivoting), the same LM discipline as the single-oscillator fit.
    /// </summary>
    private static void JointRefineEps2(
        OscillatorParameters genParams, int baseCount, double[] energies, double[] refEps2,
        double lowEv, double hiEv, CancellationToken ct)
    {
        int m = Math.Min(energies.Length, refEps2.Length);

        var oscs = new List<GaussianOscillator>();
        for (int i = baseCount; i < genParams.Oscillators.Count; i++)
            if (genParams.Oscillators[i] is GaussianOscillator g && g.Enabled)
                oscs.Add(g);
        int k = oscs.Count;
        if (k == 0) return;
        int P = 3 * k;

        // Active sample indices and the fixed baseline from any pre-existing oscillators.
        var idx = new List<int>(m);
        for (int i = 0; i < m; i++) { double e = energies[i]; if (e >= lowEv && e <= hiEv) idx.Add(i); }
        int N = idx.Count;
        if (N < P + 1) return;

        // Pre-build oscillators (index < baseCount) form a fixed baseline.
        var baseline = new double[m];
        for (int oi = 0; oi < baseCount; oi++)
        {
            var osc = genParams.Oscillators[oi];
            if (!osc.Enabled) continue;
            foreach (int i in idx) baseline[i] += osc.EvaluateEpsilon(energies[i]).de2;
        }

        // Parameter vector and bounds: amp in [0, 1e4], en within +/-1.5 eV of seed (clamped 0.1..15),
        // br in [0.05, 5].
        var x = new double[P];
        var lb = new double[P];
        var ub = new double[P];
        for (int j = 0; j < k; j++)
        {
            double a = oscs[j].Amp.Value, en = oscs[j].En.Value, br = oscs[j].Br.Value;
            x[3 * j] = a; lb[3 * j] = 0.0; ub[3 * j] = 1e4;
            x[3 * j + 1] = en; lb[3 * j + 1] = Math.Max(0.1, en - 1.5); ub[3 * j + 1] = Math.Min(15.0, en + 1.5);
            x[3 * j + 2] = br; lb[3 * j + 2] = 0.05; ub[3 * j + 2] = 5.0;
        }

        void Clamp(double[] v)
        {
            for (int j = 0; j < P; j++) v[j] = Math.Clamp(v[j], lb[j], ub[j]);
        }

        Clamp(x);

        double[] ModelResidual(double[] v)
        {
            var r = new double[N];
            for (int t = 0; t < N; t++)
            {
                int i = idx[t];
                double e = energies[i];
                double mod = baseline[i];
                for (int j = 0; j < k; j++) mod += GaussDe2(e, v[3 * j], v[3 * j + 1], v[3 * j + 2]);
                r[t] = mod - refEps2[i];
            }

            return r;
        }

        double Cost(double[] v) { double s = 0; var r = ModelResidual(v); foreach (var d in r) s += d * d; return s; }

        double cost = Cost(x);
        double lambda = 1e-3;

        for (int iter = 0; iter < 60; iter++)
        {
            if (ct.IsCancellationRequested) break;

            var r = ModelResidual(x);

            // Numeric Jacobian J[N,P].
            var J = new double[N][];
            for (int t = 0; t < N; t++) J[t] = new double[P];
            for (int j = 0; j < P; j++)
            {
                double h = Math.Max(1e-6, Math.Abs(x[j]) * 1e-5);
                var xj = (double[])x.Clone(); xj[j] += h;
                var rj = ModelResidual(xj);
                for (int t = 0; t < N; t++) J[t][j] = (rj[t] - r[t]) / h;
            }

            // Normal equations A = J^T J, g = -J^T r.
            var A = new double[P, P];
            var grad = new double[P];
            for (int t = 0; t < N; t++)
            {
                var Jt = J[t]; double rt = r[t];
                for (int a = 0; a < P; a++)
                {
                    grad[a] -= Jt[a] * rt;
                    double jta = Jt[a];
                    for (int b = a; b < P; b++) A[a, b] += jta * Jt[b];
                }
            }

            for (int a = 0; a < P; a++)
                for (int b = a + 1; b < P; b++) A[b, a] = A[a, b];

            bool stepTaken = false;
            for (int tries = 0; tries < 12 && !stepTaken; tries++)
            {
                var H = new double[P, P];
                for (int a = 0; a < P; a++)
                {
                    for (int b = 0; b < P; b++) H[a, b] = A[a, b];
                    H[a, a] += lambda * (A[a, a] + 1e-12);
                }

                var dx = SolveLinear(H, grad);
                if (dx == null) { lambda = Math.Min(lambda * 10, 1e12); continue; }

                var xt = (double[])x.Clone();
                for (int j = 0; j < P; j++) xt[j] += dx[j];
                Clamp(xt);
                double ct2 = Cost(xt);

                if (ct2 < cost && double.IsFinite(ct2))
                {
                    x = xt; cost = ct2; lambda = Math.Max(lambda / 3.0, 1e-12); stepTaken = true;
                }
                else
                {
                    lambda = Math.Min(lambda * 7.0, 1e12);
                }
            }

            if (!stepTaken) break;
        }

        // Write the refined parameters back.
        for (int j = 0; j < k; j++)
        {
            oscs[j].Amp.Value = x[3 * j];
            oscs[j].En.Value = x[3 * j + 1];
            oscs[j].Br.Value = x[3 * j + 2];
        }
    }

    /// <summary>Solves A x = b for a square matrix via Gaussian elimination with partial pivoting.
    /// Returns null if the matrix is singular.</summary>
    private static double[] SolveLinear(double[,] A, double[] b)
    {
        int n = b.Length;
        var M = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) M[i, j] = A[i, j];
            M[i, n] = b[i];
        }

        for (int col = 0; col < n; col++)
        {
            int piv = col; double best = Math.Abs(M[col, col]);
            for (int r = col + 1; r < n; r++) { double v = Math.Abs(M[r, col]); if (v > best) { best = v; piv = r; } }
            if (best < 1e-30) return null;
            if (piv != col) for (int j = col; j <= n; j++) { (M[col, j], M[piv, j]) = (M[piv, j], M[col, j]); }

            double d = M[col, col];
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double f = M[r, col] / d;
                if (f == 0) continue;
                for (int j = col; j <= n; j++) M[r, j] -= f * M[col, j];
            }
        }

        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = M[i, n] / M[i, i];
        return x;
    }

    private static void AddOscillator(OscillatorParameters genParams, double amp, double br, double en)
    {
        var g = new GaussianOscillator(amp, br, en, enabled: true);
        // Float all three so the joint refine below - and any downstream combined data fit - can move
        // energy and broadening, not just amplitude. Freezing Br/En caps the achievable fit quality.
        g.Amp.Fit = true; g.Br.Fit = true; g.En.Fit = true;
        genParams.Oscillators.Add(g);
    }

    /// <summary>Centred moving-average smoother (matches numpy convolve 'same' with a box kernel).</summary>
    private static double[] Smooth(double[] y, int win)
    {
        int n = y.Length;
        if (win < 3 || n == 0) return (double[])y.Clone();
        if ((win & 1) == 0) win++;
        int half = win / 2;
        var outp = new double[n];
        for (int i = 0; i < n; i++)
        {
            double sum = 0;
            for (int k = -half; k <= half; k++)
            {
                int j = i + k;
                if (j >= 0 && j < n) sum += y[j];
            }

            outp[i] = sum / win; // edge samples are attenuated, as in convolve 'same'
        }

        return outp;
    }

    /// <summary>
    /// Leftmost local-maximum bump above <paramref name="ampFloor"/> at/after <paramref name="startE"/>,
    /// bounded by its flanking valleys. Returns false when no qualifying bump remains.
    /// </summary>
    private static bool NextFeature(
        double[] rs, double[] energies, double startE, double ampFloor, double marchMax,
        out int peakIdx, out double eL, out double eR, out double peak)
    {
        peakIdx = -1; eL = eR = peak = 0;
        int n = energies.Length;
        int p = -1;
        for (int i = 1; i < n - 1; i++)
        {
            if (energies[i] < startE || energies[i] > marchMax) continue;
            if (rs[i] > ampFloor && rs[i] >= rs[i - 1] && rs[i] > rs[i + 1]) { p = i; break; }
        }

        if (p < 0) return false;

        peak = rs[p];
        double edge = Math.Max(ampFloor, 0.15 * peak);

        int r = p;
        while (r + 1 < n && energies[r + 1] <= marchMax)
        {
            if (rs[r + 1] > rs[r]) break; // rising again -> valley between bumps
            r++;
            if (rs[r] < edge) break;
        }

        int l = p;
        while (l - 1 >= 0)
        {
            if (rs[l - 1] > rs[l]) break;
            l--;
            if (rs[l] < edge) break;
        }

        peakIdx = p; eL = energies[l]; eR = energies[r];
        return true;
    }

    private static double MedianSpacing(double[] energies)
    {
        int n = energies.Length;
        if (n < 2) return 1e-3;
        var diffs = new List<double>(n - 1);
        for (int i = 1; i < n; i++) diffs.Add(Math.Abs(energies[i] - energies[i - 1]));
        return Median(diffs);
    }

    /// <summary>
    /// Robust point-noise estimate (std-dev) of the reference eps-2 over [lowEv, hiEv] from its second
    /// differences. Returns 0 when the curve is too short or perfectly smooth.
    /// </summary>
    private static double EstimateNoise(double[] energies, double[] refEps2, double lowEv, double hiEv)
    {
        int m = Math.Min(energies.Length, refEps2.Length);
        var d2 = new List<double>(m);
        for (int i = 1; i < m - 1; i++)
        {
            double e = energies[i];
            if (e < lowEv || e > hiEv) continue;
            d2.Add(refEps2[i + 1] - 2.0 * refEps2[i] + refEps2[i - 1]);
        }

        if (d2.Count < 8) return 0.0;
        double med = Median(d2);
        var absdev = new List<double>(d2.Count);
        foreach (var v in d2) absdev.Add(Math.Abs(v - med));
        double mad = Median(absdev);
        // 1.4826 -> robust sigma of the 2nd-difference series; /sqrt(6) -> per-point noise.
        return 1.4826 * mad / Math.Sqrt(6.0);
    }

    private static double Median(List<double> xs)
    {
        if (xs.Count == 0) return 0.0;
        var copy = new List<double>(xs);
        copy.Sort();
        int n = copy.Count;
        return (n & 1) == 1 ? copy[n / 2] : 0.5 * (copy[n / 2 - 1] + copy[n / 2]);
    }

    /// <summary>
    /// Iteratively removes any oscillator added during this build (index >= <paramref name="baseCount"/>)
    /// when deleting it does not worsen the BIC over the full range - i.e. its three parameters are not
    /// paying for themselves. Returns the number removed. <paramref name="modelEps2"/> is kept in sync.
    /// </summary>
    private static int PruneRedundant(
        OscillatorParameters genParams, int baseCount, double[] energies, double[] refEps2, double[] modelEps2,
        double lowEv, double hiEv, Func<double, double, int, bool> bicJustifiesAdding, Action<string> progress)
    {
        int m = Math.Min(energies.Length, refEps2.Length);
        int removed = 0;

        bool changed = true;
        while (changed)
        {
            changed = false;
            // finest feature the reference grid can resolve — a narrower oscillator is a needle
            // that can only chase single-point noise (its BIC score can even look good when the
            // spike lands on a grid point), never physics
            double medianDe = 0;
            if (energies.Length > 2)
            {
                var des = new double[energies.Length - 1];
                for (int i = 1; i < energies.Length; i++) des[i - 1] = Math.Abs(energies[i] - energies[i - 1]);
                Array.Sort(des);
                medianDe = des[des.Length / 2];
            }

            for (int idx = genParams.Oscillators.Count - 1; idx >= baseCount; idx--)
            {
                var osc = genParams.Oscillators[idx];
                if (!osc.Enabled) continue;

                double oscBr = osc switch
                {
                    GaussianOscillator ga => ga.Br.Value,
                    LorentzOscillator lo => lo.Br.Value,
                    TaucLorentzOscillator tl => tl.Br.Value,
                    _ => double.MaxValue,
                };
                if (medianDe > 0 && oscBr < medianDe)
                {
                    for (int i = 0; i < Math.Min(energies.Length, refEps2.Length); i++)
                        modelEps2[i] -= osc.EvaluateEpsilon(energies[i]).de2;
                    genParams.Oscillators.RemoveAt(idx);
                    removed++;
                    changed = true;
                    progress?.Invoke("Pruned 1 unresolvable oscillator (narrower than the data grid)");
                    continue;
                }

                double sseWith = 0, sseWithout = 0; int n = 0;
                for (int i = 0; i < m; i++)
                {
                    double e = energies[i];
                    if (e < lowEv || e > hiEv) continue;
                    double contrib = osc.EvaluateEpsilon(e).de2;
                    double dWith = modelEps2[i] - refEps2[i];
                    double dWithout = (modelEps2[i] - contrib) - refEps2[i];
                    sseWith += dWith * dWith;
                    sseWithout += dWithout * dWithout;
                    n++;
                }

                // Keep only if ADDING it back (vs the reduced model) is BIC-justified.
                bool worthKeeping = bicJustifiesAdding(sseWithout, sseWith, n);
                if (!worthKeeping)
                {
                    for (int i = 0; i < m; i++)
                        modelEps2[i] -= osc.EvaluateEpsilon(energies[i]).de2;
                    genParams.Oscillators.RemoveAt(idx);
                    removed++;
                    changed = true;
                    progress?.Invoke("Pruned 1 redundant oscillator");
                }
            }
        }

        return removed;
    }
}
