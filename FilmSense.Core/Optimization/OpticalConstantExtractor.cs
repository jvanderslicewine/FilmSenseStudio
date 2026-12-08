#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Extracts a layer's optical constants directly from data, replacing a parameterized starting
/// material (e.g. Cauchy) with either:
///   - a point-by-point tabulated n,k dispersion (ellipsometry only, thickness fixed), fit one
///     wavelength at a time from longest to shortest, each seeded from the previous wavelength; or
///   - a Oscillator model built from equally-spaced Gaussians (works with combined reflectance +
///     ellipsometry; thickness stays fixed until extrapolation completes), added from longest
///     wavelength to shortest.
/// Only the pure per-wavelength inversion and Gaussian-grid helpers live here; the Gaussian fit
/// loop is driven by <see cref="FilmSenseStudio.Analysis.AnalysisSession"/> (it needs the joint /
/// multi-sample fit orchestration and UI-thread structure sync).
/// </summary>
internal static class OpticalConstantExtractor
{
    private const double EvNm = 1239.84193; // E(eV) = EvNm / lambda(nm)
    private const int MaxGaussians = 200;

    // ---- Point-by-point (nk) -------------------------------------------------

    /// <summary>
    /// Fits n,k at every measured wavelength (within range) for the given layer, longest wavelength
    /// first, holding thickness and all other layers fixed. Returns a tabulated material.
    /// </summary>
    public static TabulatedModel ExtractPointByPoint(
        ModelObject model, EllipsometryData data, int layerIndex,
        double rangeMin, double rangeMax, Action<string> progress)
    {
        if (model == null || data == null || layerIndex < 0 || layerIndex >= model.Layers.Count)
            return null;

        bool useRange = double.IsFinite(rangeMin) && double.IsFinite(rangeMax) && rangeMax > rangeMin;
        var angles = data.SelectedAngles.Count > 0 ? data.SelectedAngles : data.AnglesOfIncidence;

        // Wavelength indices within range, sorted by descending wavelength (longest first).
        var order = new List<int>();
        for (int i = 0; i < data.Wavelengths.Length; i++)
        {
            double w = data.Wavelengths[i];
            if (!double.IsFinite(w) || w <= 0) continue;
            if (useRange && (w < rangeMin || w > rangeMax)) continue;
            order.Add(i);
        }

        order.Sort((a, b) => data.Wavelengths[b].CompareTo(data.Wavelengths[a]));
        if (order.Count == 0) return null;

        // Seed from the layer's current material (the Cauchy starting guess).
        var (seedN, seedK, _) = model.Layers[layerIndex].Material.CalculateOpticalConstants(data.Wavelengths);

        var results = new (double Wl, double N, double K)[order.Count];
        double prevN = double.NaN, prevK = double.NaN;

        for (int step = 0; step < order.Count; step++)
        {
            int wi = order[step];
            double wl = data.Wavelengths[wi];

            double n0 = double.IsFinite(prevN) ? prevN : (double.IsFinite(seedN[wi]) ? seedN[wi] : 1.5);
            double k0 = double.IsFinite(prevK) ? prevK : (double.IsFinite(seedK[wi]) ? Math.Max(0, seedK[wi]) : 0.0);

            var (n, k) = FitNkAtWavelength(model, layerIndex, wl, wi, data, angles, n0, k0);
            results[step] = (wl, n, k);
            prevN = n;
            prevK = k;

            progress?.Invoke($"nk fit {step + 1}/{order.Count}");
        }

        // Tabulated material expects wavelengths sorted ascending for interpolation.
        var ordered = results.OrderBy(r => r.Wl).ToList();
        var tab = new TabulatedParameters { Units = "nm" };
        foreach (var r in ordered)
        {
            tab.Wavelengths.Add(r.Wl);
            tab.N.Add(r.N);
            tab.K.Add(r.K);
        }

        return new TabulatedModel(tab);
    }

    /// <summary>
    /// Point-by-point (n,k) extraction over the UNION of the ellipsometry and reflectance
    /// wavelength grids, fitting (n,k) of the target layer against whatever data exist at each
    /// wavelength (N/C/S and/or R), holding thickness and every other parameter fixed.
    ///
    /// Seeding follows the selected wavelength range [<paramref name="selMin"/>,
    /// <paramref name="selMax"/>]: inside the range each wavelength is seeded from the existing
    /// model's optical constants (a "normal fit" that refines the current dispersion); outside the
    /// range the fit extrapolates outward from the range edge, seeding each new wavelength from the
    /// nearest already-fit value (the model's extrapolation - e.g. Cauchy with k=0 - is unreliable
    /// there, so continuity from the trusted edge is the better starting point). When no range is
    /// selected, every wavelength is seeded from the model.
    /// <para><paramref name="holdKZeroWls"/> (when non-null) lists wavelengths in the film's transparent
    /// (Cauchy) range over which k is PINNED to exactly 0: there only n is fit, so a residual thickness
    /// error cannot leak into spurious visible absorption. This is DISTINCT from the trusted-seed range
    /// [<paramref name="selMin"/>, <paramref name="selMax"/>]; membership is tolerance-based (1e-6 nm) since
    /// it is built from the same union grid but the exact doubles are not guaranteed identical.</para>
    /// </summary>
    public static TabulatedModel ExtractPointByPointCombined(
        ModelObject model, EllipsometryData ell, IReadOnlyList<IntensityData> reflectances, int layerIndex,
        double selMin, double selMax, Action<string> progress, System.Threading.CancellationToken ct = default,
        IReadOnlyCollection<double> holdKZeroWls = null,
        IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll = null)
    {
        if (model == null || layerIndex < 0 || layerIndex >= model.Layers.Count) return null;
        reflectances ??= Array.Empty<IntensityData>();

        // ALL ellipsometry datasets fit jointly: the primary (ell, model) plus any additional open
        // samples, each evaluated through its OWN model (per-sample thickness etc.). The extracted
        // layer's (n,k) is shared across all of them (no per-sample n,k).
        var ellUnits = BuildEllUnits(model, ell, extraEll, layerIndex);

        // Union of every measured wavelength (ellipsometry + reflectance), ascending.
        var wlSet = new SortedSet<double>();
        foreach (var u in ellUnits)
            foreach (var w in u.Data.Wavelengths) if (double.IsFinite(w) && w > 0) wlSet.Add(w);
        foreach (var rd in reflectances)
            if (rd?.Wavelengths != null) foreach (var w in rd.Wavelengths) if (double.IsFinite(w) && w > 0) wlSet.Add(w);
        if (wlSet.Count == 0) return null;

        var union = wlSet.ToArray();
        int L = model.Layers.Count;
        var material = model.Layers[layerIndex].Material;

        // Transparent-range membership: hold k=0 (fit n only) at these wavelengths. Tolerance-based
        // (1e-6 nm) because the set is built from the same union grid but the exact doubles are not
        // guaranteed bit-identical across the two list builds.
        bool HoldKZero(double wl) => holdKZeroWls != null && holdKZeroWls.Any(w => Math.Abs(w - wl) < 1e-6);

        // Fits (n,k) at one wavelength from the given seed; returns the fit plus its residual sum of
        // squares (cost), or null if no data exist there. The cost lets the caller multi-start a
        // wavelength from several seeds and keep whichever reaches the lowest residual.
        (double n, double k, double cost)? FitAt(double wl, double nSeed, double kSeed)
        {
            var one = new[] { wl };

            // Base optical constants at wl for every distinct model (primary + each ell unit's own).
            // A coupled material (EMA roughness, Coupled) reads the layer it refers to (LayersAt).
            // (A roughness EMA over the layer being extracted reads the seed n,k here; the subsequent
            // oscillator fit recomputes it exactly.)
            var baseCache = new Dictionary<ModelObject, (Complex[] BaseN, Complex[] LayerNe)>();
            (Complex[] BaseN, Complex[] LayerNe) BaseFor(ModelObject m)
            {
                if (baseCache.TryGetValue(m, out var hit)) return hit;
                var entry = LayersAt(m, one[0]);
                baseCache[m] = entry;
                return entry;
            }

            var (baseN, layerNe) = BaseFor(model);   // primary model (drives the reflectance forwards)

            // Which ell units have this wavelength, with each unit's own wavelength index.
            var ellHere = new List<(EllipsometryData Data, ModelObject Model, List<double> Angles, int Wi)>();
            foreach (var u in ellUnits)
            {
                int wi = IndexOfWavelength(u.Data.Wavelengths, wl);
                if (wi >= 0) ellHere.Add((u.Data, u.Model, u.Angles, wi));
            }

            var reflHere = new List<(IntensityData Data, int Wi, List<double> Angles)>();
            foreach (var rd in reflectances)
            {
                int wi = IndexOfWavelength(rd?.Wavelengths, wl);
                if (wi >= 0)
                {
                    var ang = rd.SelectedAngles.Count > 0 ? rd.SelectedAngles : rd.AnglesOfIncidence;
                    reflHere.Add((rd, wi, new List<double>(ang)));
                }
            }

            if (ellHere.Count == 0 && reflHere.Count == 0) return null;

            var meas = new List<double>();
            foreach (var (d, _, angles, wi) in ellHere)
                for (int a = 0; a < angles.Count; a++)
                {
                    int ai = d.AnglesOfIncidence.IndexOf(angles[a]);
                    if (ai < 0) ai = 0;
                    meas.Add(Get(d.N, ai, wi));
                    meas.Add(Get(d.C, ai, wi));
                    meas.Add(Get(d.S, ai, wi));
                }

            foreach (var (rd, wi, ang) in reflHere)
                for (int a = 0; a < ang.Count; a++)
                {
                    int ai = rd.AnglesOfIncidence.IndexOf(ang[a]);
                    if (ai < 0) ai = 0;
                    meas.Add(ai < rd.Values.Count && wi < rd.Values[ai].Length ? rd.Values[ai][wi] : double.NaN);
                }

            var measArr = meas.ToArray();

            double[] Forward(double n, double k)
            {
                var c = new List<double>(measArr.Length);
                foreach (var (_, m, angles, _) in ellHere)
                {
                    var (bn, ne) = BaseFor(m);
                    var (cN, cC, cS) = OpticalConstantExtractor.Forward(m, layerIndex, wl, n, k, angles, bn, ne, m.Layers.Count);
                    for (int a = 0; a < angles.Count; a++) { c.Add(cN[a]); c.Add(cC[a]); c.Add(cS[a]); }
                }

                foreach (var (rd, wi, ang) in reflHere)
                    for (int a = 0; a < ang.Count; a++)
                        c.Add(ForwardR(model, layerIndex, wl, n, k, ang[a], baseN, layerNe, L));

                return c.ToArray();
            }

            // In the transparent (Cauchy) range pin k=0 and fit only n (SolveNFixedKZero); a residual
            // thickness error then cannot leak into spurious visible absorption. Elsewhere solve (n,k).
            double fn, fk;
            if (HoldKZero(wl)) { fn = SolveNFixedKZero(measArr, Forward, nSeed); fk = 0.0; }
            else (fn, fk) = SolveNk(measArr, Forward, nSeed, kSeed);
            var fwd = Forward(fn, fk);
            double cost = 0;
            for (int i = 0; i < measArr.Length && i < fwd.Length; i++)
            {
                double d = measArr[i] - fwd[i];
                if (double.IsFinite(d)) cost += d * d;
            }

            return (fn, fk, cost);
        }

        // Fit a wavelength from the model-dispersion seed and (when available) the previous fit, and
        // keep whichever start reaches the lower residual. A reflectance-only wavelength is rank
        // deficient (one R datum, two unknowns), so the 2-D solve is seed-sensitive and a poor model
        // seed - e.g. a transparent Cauchy in the absorbing UV - can stall before matching the data.
        (double n, double k)? FitBest(double wl, double nSeed, double kSeed, (double n, double k)? warm)
        {
            var rm = FitAt(wl, nSeed, kSeed);                 // model-dispersion seed
            if (!warm.HasValue)
                return rm.HasValue ? (rm.Value.n, rm.Value.k) : null;

            var rw = FitAt(wl, warm.Value.n, warm.Value.k);   // continuity ("unzip") seed
            if (!rw.HasValue) return rm.HasValue ? (rm.Value.n, rm.Value.k) : null;
            if (!rm.HasValue) return (rw.Value.n, rw.Value.k);

            // A reflectance-only wavelength is rank deficient (one R datum, two unknowns n,k): a whole
            // valley of (n,k) fits R, so the lone solver can land on a wildly different branch at one
            // wavelength (a spike) or, seeded only by continuity, lock onto a wrong high-k branch. Keep
            // the lower-residual fit, but when the two seeds fit comparably prefer the one closer to the
            // previous wavelength (continuity) - the model seed re-anchors every wavelength (k=0 in the
            // transparent region), so this smooths isolated spikes without letting a wrong branch persist.
            var lo = rm.Value.cost <= rw.Value.cost ? rm.Value : rw.Value;
            if (Math.Max(rm.Value.cost, rw.Value.cost) <= 4.0 * Math.Max(Math.Min(rm.Value.cost, rw.Value.cost), 1e-12))
            {
                double jm = Math.Abs(rm.Value.k - warm.Value.k), jw = Math.Abs(rw.Value.k - warm.Value.k);
                var pick = jw <= jm ? rw.Value : rm.Value;
                return (pick.n, pick.k);
            }

            return (lo.n, lo.k);
        }

        bool haveSel = double.IsFinite(selMin) && double.IsFinite(selMax) && selMax > selMin;
        var fitted = new Dictionary<double, (double n, double k)>();
        int total = union.Length, done = 0;

        // Phase 1: in-range wavelengths (all of them when no range is selected). March from the long
        // wavelength (transparent, reliably fit) end toward the UV, warm-starting each wavelength from
        // the previous fit as well as the model dispersion and keeping the better of the two (FitBest)
        // so a poor model seed in the absorbing UV cannot strand a reflectance-only point at k~0.
        var inRange = haveSel ? union.Where(w => w >= selMin && w <= selMax).ToArray() : union;
        if (inRange.Length == 0) inRange = union; // selection excluded everything; treat all as in-range
        var march = inRange.OrderByDescending(w => w).ToArray();
        var (seedN, seedK, _) = material.CalculateOpticalConstants(march);
        (double n, double k)? warmIn = null;
        for (int i = 0; i < march.Length; i++)
        {
            if (ct.IsCancellationRequested) break;
            double wl = march[i];
            double n0 = double.IsFinite(seedN[i]) ? seedN[i] : 1.5;
            double k0 = double.IsFinite(seedK[i]) ? Math.Max(0, seedK[i]) : 0.0;
            var r = FitBest(wl, n0, k0, warmIn);
            if (r.HasValue) { fitted[wl] = r.Value; warmIn = r.Value; }
            progress?.Invoke($"nk fit {++done}/{total}  {wl:0.#} nm");
        }

        if (haveSel && !ct.IsCancellationRequested)
        {
            // Phase 2: extrapolate below the range (toward the UV), marching from the edge outward
            // and seeding each wavelength from the nearest already-fit neighbor.
            var below = union.Where(w => w < selMin).OrderByDescending(w => w).ToArray();
            var seedDown = NearestInRangeSeed(fitted, selMin, selMax, fromLow: true, material);
            foreach (double wl in below)
            {
                if (ct.IsCancellationRequested) break;
                var r = FitAt(wl, seedDown.n, seedDown.k);
                if (r.HasValue) { fitted[wl] = (r.Value.n, r.Value.k); seedDown = (r.Value.n, r.Value.k); }
                progress?.Invoke($"nk fit {++done}/{total}  {wl:0.#} nm");
            }

            // Phase 3: extrapolate above the range (toward the IR), same continuity rule.
            var above = union.Where(w => w > selMax).OrderBy(w => w).ToArray();
            var seedUp = NearestInRangeSeed(fitted, selMin, selMax, fromLow: false, material);
            foreach (double wl in above)
            {
                if (ct.IsCancellationRequested) break;
                var r = FitAt(wl, seedUp.n, seedUp.k);
                if (r.HasValue) { fitted[wl] = (r.Value.n, r.Value.k); seedUp = (r.Value.n, r.Value.k); }
                progress?.Invoke($"nk fit {++done}/{total}  {wl:0.#} nm");
            }
        }

        if (fitted.Count == 0) return null;

        var tab = new TabulatedParameters { Units = "nm" };
        foreach (var wl in fitted.Keys.OrderBy(w => w))
        {
            tab.Wavelengths.Add(wl);
            tab.N.Add(fitted[wl].n);
            tab.K.Add(fitted[wl].k);
        }

        return new TabulatedModel(tab);
    }

    /// <summary>
    /// FS Studio's Raw NK Fit of one layer (n and k fitted at the measured wavelengths, the thickness and everything else
    /// held): the per-wavelength inversion over the ellipsometry and reflectance grids, then, with LED data, the joint
    /// refinement at the LED bands (<see cref="RefineAtLedBands"/>). <paramref name="model"/> has its depolarizing options
    /// switched off (the per-wavelength inversion is monochromatic); <paramref name="options"/> are the ones the user has
    /// on, for the refinement. Returns the fitted table, or null when nothing could be fitted; the model is not changed.
    /// The app (AnalysisSession.ExtractOpticalConstantsAsync) and the SDK (Fitting.FitNk) both run it.
    /// </summary>
    public static TabulatedModel RawNkFit(
        ModelObject model, EllipsometryData ell, IReadOnlyList<IntensityData> reflectances,
        IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll, int layerIndex, double selMin, double selMax,
        (bool NonUniformity, bool AngleSpread, bool Backside, bool Depolarization) options,
        Action<string> progress, System.Threading.CancellationToken ct = default)
    {
        reflectances ??= Array.Empty<IntensityData>();
        var pointwise = ExtractPointByPointCombined(model, ell, reflectances, layerIndex, selMin, selMax, progress, ct, null, extraEll);
        // With LED data the n,k at the measured wavelengths are then fitted together against the band-averaged data
        // (reflectance data keep the per-wavelength result: its forward is monochromatic).
        return pointwise != null && reflectances.Count == 0 && ell != null && !ct.IsCancellationRequested
            ? RefineAtLedBands(model, ell, extraEll, layerIndex, pointwise, model.Layers[layerIndex].Material, options, progress, ct)
            : pointwise;
    }

    /// <summary>
    /// The Raw NK Fit with LED data: refines the n,k at the measured wavelengths jointly, with the forward model the
    /// analysis itself scores the result with. With the LED bandwidth correction on, a measured value is an average over
    /// the LED's band, so the per-wavelength inversion above (monochromatic at each LED's peak) lands off the solution.
    /// Here the unknowns are only the n,k at the measured wavelengths, started from the layer's own values there
    /// (<paramref name="layerSeed"/>). Between them the curve is the natural cubic spline through the fitted values,
    /// the smoothest curve through them (run on at its end slope for a short way beyond the first and last). A finely
    /// tabulated layer (reference n,k, or an earlier result of this fit) keeps its own shape instead: the fit then moves
    /// its n and k at each measured wavelength and the spline carries those moves between them, so a table that already
    /// describes the film stays as it is.
    /// <para>Why: a band-averaged value is m = s(λ̄) + ½σ²·s″(λ̄) + …, with λ̄ the band's centroid and σ² its variance
    /// (both known from the LED's lineshape), so the value fitted at an LED is off by ½σ² times the error of the
    /// curvature assumed inside its band, and by ½·Δslope·⟨|λ − λ̄|⟩ for a kink of Δslope at its centre. A curve read
    /// linearly between the LEDs has such a kink at every LED's centre; the spline has none, and its curvature at an
    /// LED follows the neighbouring LEDs. A dispersion model's curvature there is the model's assumption, which is why
    /// only its values are used. Curvature narrower than a band is not in the data, whatever the method. The measured
    /// depolarization is the one further piece: D = ½σ²·|ds/dλ|² to leading order, the slope across the band, used when
    /// the depolarization is fitted.</para>
    /// The fit runs with the model options the user has on
    /// (<paramref name="options"/>: non-uniformity, angle spread, backside light, and the depolarization as a fourth
    /// channel with N, C and S), against every ellipsometry dataset through its own model, as the analysis scores it.
    /// It starts from no correction (the layer's own n,k) and from the per-wavelength result; the lower residual is kept.
    /// The result is the corrected layer on the 1 nm grid. Returns <paramref name="table"/> as it is when no dataset has
    /// the LED correction applied (spectroscopic data: the per-wavelength inversion is then already the analysis' own
    /// model), or when the layer's n,k cannot be read.
    /// </summary>
    public static TabulatedModel RefineAtLedBands(
        ModelObject model, EllipsometryData ell, IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll,
        int layerIndex, TabulatedModel table, IMaterialModel layerSeed,
        (bool NonUniformity, bool AngleSpread, bool Backside, bool Depolarization) options,
        Action<string> progress, System.Threading.CancellationToken ct = default)
    {
        const int MaxUnknowns = 128;   // 64 wavelengths: an LED set, never a dense spectrum
        const double Margin = 100;     // nm of the layer's own n,k kept beyond the first and last measured wavelength
        const double EdgeNm = 40;      // nm the correction runs on at its end slope beyond the first and last (held after)
        if (table?.Params?.Wavelengths is not { Count: > 0 } nodeList || model == null || layerSeed == null) return table;
        double[] nodes = nodeList.ToArray();
        int W = nodes.Length, P = 2 * W;
        if (P > MaxUnknowns) return table;
        for (int i = 1; i < W; i++) if (!(nodes[i] > nodes[i - 1])) return table;

        // The layer's own n,k on a 1 nm grid that covers every LED band, with the measured wavelengths among its points.
        double lo = Math.Max(100, Math.Floor(nodes[0]) - Margin), hi = Math.Ceiling(nodes[W - 1]) + Margin;
        double[] grid = Enumerable.Range(0, (int)(hi - lo) + 1).Select(i => lo + i).Concat(nodes).Distinct().OrderBy(w => w).ToArray();
        double[] baseN, baseK;
        try
        {
            var own = layerSeed.CalculateOpticalConstants(grid);
            baseN = own.n;
            baseK = own.k.Select(v => Math.Max(0, v)).ToArray();
        }
        catch
        {
            return table;
        }
        if (baseN.Any(v => !double.IsFinite(v)) || baseK.Any(v => !double.IsFinite(v))) return table;
        int[] at = nodes.Select(w => Array.IndexOf(grid, w)).ToArray();

        // A finely tabulated layer (reference n,k, or an earlier fit of this kind) keeps its shape between the measured
        // wavelengths: the fit corrects it. Any other layer only gives the starting values there. The curvature a
        // dispersion model has inside an LED's band is the model's assumption, and a table coarser than a band has
        // kinks; the fitted value is off by ½σ² times the curvature's error, so the curve between the measured
        // wavelengths is then the spline through the fitted values themselves.
        bool keepShape = IsFineTable(layerSeed, nodes);
        double[] startN = at.Select(g => baseN[g]).ToArray(), startK = at.Select(g => baseK[g]).ToArray();
        if (!keepShape)
        {
            baseN = new double[grid.Length];
            baseK = new double[grid.Length];
        }

        // How each grid point reads the correction: a weight per measured wavelength (the natural cubic spline through
        // the corrections is linear in them).
        int G = grid.Length;
        double[][] weight = SplineWeights(nodes, grid, EdgeNm);

        var refined = new TabulatedModel(new TabulatedParameters
        {
            Units = "nm",
            Wavelengths = new List<double>(grid),
            N = new List<double>(baseN),
            K = new List<double>(baseK),
        });
        var p = refined.Params;
        void Apply(double[] x)
        {
            for (int g = 0; g < G; g++)
            {
                double dn = 0, dk = 0;
                var wg = weight[g];
                for (int i = 0; i < W; i++) { dn += wg[i] * x[i]; dk += wg[i] * x[W + i]; }
                p.N[g] = Math.Max(0.05, baseN[g] + dn);
                p.K[g] = Math.Max(0.0, baseK[g] + dk);
            }
        }

        // One forward per ellipsometry dataset, each through its own model clone, with the user's model options on.
        var units = new List<(Optimize Opt, EllipsometryData Data, List<double> Angles)>();
        foreach (var (d, m, unitAngles) in BuildEllUnits(model, ell, extraEll, layerIndex))
        {
            if (d.HasDelta == false) continue;
            var clone = ModelClone.DeepClone(m);
            clone.ThicknessNonUniformityEnabled = options.NonUniformity;
            clone.AngleSpreadEnabled = options.AngleSpread;
            clone.IncludeBacksideReflection = options.Backside;
            clone.IncludeDepolarization = options.Depolarization;
            clone.Layers[layerIndex].Material = refined;
            var opt = new Optimize(d, clone, maxIter: 1, forwardOnly: true);
            if (!opt.DoLedCorrection(clone)) continue;
            units.Add((opt, d, unitAngles));
        }
        if (units.Count == 0) return table;

        double[] Residuals(double[] x)
        {
            Apply(x);
            var r = new List<double>();
            foreach (var (opt, d, angles) in units)
            {
                var calc = opt.ComputeModel();
                foreach (double angle in angles)
                {
                    if (!calc.TryGetValue(angle, out var c)) continue;
                    int ai = d.AnglesOfIncidence.IndexOf(angle);
                    if (ai < 0) continue;
                    for (int w = 0; w < d.Wavelengths.Length; w++)
                    {
                        double mN = Get(d.N, ai, w), mC = Get(d.C, ai, w), mS = Get(d.S, ai, w);
                        if (!double.IsFinite(mN) || !double.IsFinite(mC) || !double.IsFinite(mS)) continue;
                        r.Add(mN - c.Nmod[w]); r.Add(mC - c.Cmod[w]); r.Add(mS - c.Smod[w]);
                        if (options.Depolarization)
                        {
                            double mD = Get(d.Depolarization, ai, w);
                            if (double.IsFinite(mD)) r.Add(mD - c.Dmod[w]);
                        }
                    }
                }
            }
            return r.ToArray();
        }
        static double Cost(double[] r)
        {
            double s = 0;
            foreach (double v in r) s += double.IsFinite(v) ? v * v : 1.0;
            return s;
        }
        // n stays within 0.05 to 12 and k within 0 to 12 at every measured wavelength
        double[] Clamp(double[] x)
        {
            var y = (double[])x.Clone();
            for (int i = 0; i < W; i++)
            {
                y[i] = Math.Clamp(y[i], 0.05 - baseN[at[i]], 12.0 - baseN[at[i]]);
                y[W + i] = Math.Clamp(y[W + i], -baseK[at[i]], 12.0 - baseK[at[i]]);
            }
            return y;
        }

        // Damped Gauss-Newton (Levenberg-Marquardt) on the 2W corrections, forward-difference Jacobian.
        (double[] X, double Cost) Solve(double[] start)
        {
            var x = Clamp(start);
            var r0 = Residuals(x);
            double cost = Cost(r0), lambda = 1e-3;
            for (int iter = 0; iter < 200 && !ct.IsCancellationRequested; iter++)
            {
                int m = r0.Length;
                var J = new double[m, P];
                for (int j = 0; j < P; j++)
                {
                    const double h = 1e-6;
                    var xh = (double[])x.Clone();
                    xh[j] += h;
                    var rh = Residuals(xh);
                    for (int i = 0; i < m && i < rh.Length; i++) J[i, j] = -(rh[i] - r0[i]) / h;   // d(model)/dx
                }
                var A = new double[P, P];
                var g = new double[P];
                for (int a = 0; a < P; a++)
                {
                    for (int i = 0; i < m; i++) g[a] += J[i, a] * r0[i];
                    for (int b = a; b < P; b++)
                    {
                        double s = 0;
                        for (int i = 0; i < m; i++) s += J[i, a] * J[i, b];
                        A[a, b] = A[b, a] = s;
                    }
                }

                bool improved = false, settled = false;
                for (int tries = 0; tries < 10 && !improved; tries++)
                {
                    var D = (double[,])A.Clone();
                    for (int a = 0; a < P; a++) D[a, a] = A[a, a] * (1 + lambda) + 1e-15;
                    var dx = SolveDense(D, g);
                    if (dx == null) { lambda *= 10; continue; }
                    var trial = Clamp(x.Select((v, i) => v + dx[i]).ToArray());
                    var rt = Residuals(trial);
                    double trialCost = Cost(rt);
                    if (trialCost < cost)
                    {
                        settled = cost - trialCost <= 1e-12 * cost;
                        x = trial; r0 = rt; cost = trialCost; lambda = Math.Max(lambda / 3, 1e-12);
                        improved = true;
                    }
                    else lambda = Math.Min(lambda * 5, 1e12);
                }
                if (!improved || settled || cost < 1e-20) break;
                progress?.Invoke($"nk fit at the LED bands: {iter + 1}");
            }
            return (x, cost);
        }

        // Start 1: the layer's own n,k at the measured wavelengths. Start 2: the per-wavelength result there.
        var fromLayer = new double[P];
        var fromPoints = new double[P];
        for (int i = 0; i < W; i++)
        {
            fromLayer[i] = startN[i] - baseN[at[i]];
            fromLayer[W + i] = startK[i] - baseK[at[i]];
            fromPoints[i] = table.Params.N[i] - baseN[at[i]];
            fromPoints[W + i] = table.Params.K[i] - baseK[at[i]];
        }

        // The layer's own values decide which solution is found: a thin film has more than one (n, k) that fits one
        // wavelength, and the per-wavelength result can sit on another one that fits as well or slightly better. It
        // replaces the fit from the layer only when that fit is poor (an RMSE above PoorRmse) and the other one fits
        // far better (under half its RMSE), which rescues a layer that started far off.
        const double PoorRmse = 2.0;
        var best = Solve(fromLayer);
        int rows = Residuals(best.X).Length;
        double bestRmse = rows > 0 ? 1000 * Math.Sqrt(best.Cost / rows) : 0;
        if (!ct.IsCancellationRequested && bestRmse > PoorRmse)
        {
            var other = Solve(fromPoints);
            if (other.Cost < 0.25 * best.Cost) best = other;
        }
        Apply(best.X);   // leaves the best corrected n,k in the table
        return refined;
    }

    /// <summary>True for a tabulated material whose points are closer together than an LED's band across the measured
    /// wavelengths (10 nm or less apart on average; for a table not in nm, eight points or more per measured
    /// wavelength): a table with a shape of its own to keep.</summary>
    private static bool IsFineTable(IMaterialModel material, double[] nodes)
    {
        if (material is not TabulatedModel { Params.Wavelengths: { Count: > 1 } points } table) return false;
        if (!string.Equals(table.Params.Units, "nm", StringComparison.OrdinalIgnoreCase)) return points.Count >= 8 * nodes.Length;
        double from = nodes[0], to = nodes[^1];
        if (!(to > from)) return points.Count >= 8;
        int inside = points.Count(w => w >= from && w <= to);
        return inside >= 2 && (to - from) / (inside - 1) <= 10.0;
    }

    /// <summary>
    /// The weights by which each grid wavelength reads values given at the nodes, for the natural cubic spline through
    /// the nodes (zero second derivative at the two ends): value(grid[g]) = Σᵢ weight[g][i] · y[i]. The spline is linear
    /// in the node values, so its weights are the splines of the unit vectors. Beyond the first and last node the curve
    /// runs on at its end slope for <paramref name="edge"/> nm and is held after that, so the end LEDs' bands see no
    /// kink at their centres. Two nodes give a straight line, one a constant.
    /// </summary>
    internal static double[][] SplineWeights(double[] nodes, double[] grid, double edge)
    {
        int W = nodes.Length, G = grid.Length;
        var weight = new double[G][];
        for (int g = 0; g < G; g++) weight[g] = new double[W];
        if (W == 1)
        {
            for (int g = 0; g < G; g++) weight[g][0] = 1;
            return weight;
        }

        var h = new double[W - 1];
        for (int i = 0; i < W - 1; i++) h[i] = nodes[i + 1] - nodes[i];
        var y = new double[W];
        var m = new double[W];   // second derivatives at the nodes
        for (int unit = 0; unit < W; unit++)
        {
            Array.Clear(y);
            y[unit] = 1;
            Array.Clear(m);
            if (W > 2)
            {
                // tridiagonal system for the interior second derivatives (Thomas algorithm)
                int n = W - 2;
                var diag = new double[n];
                var rhs = new double[n];
                var upper = new double[n];
                for (int i = 0; i < n; i++)
                {
                    diag[i] = 2 * (h[i] + h[i + 1]);
                    upper[i] = h[i + 1];
                    rhs[i] = 6 * ((y[i + 2] - y[i + 1]) / h[i + 1] - (y[i + 1] - y[i]) / h[i]);
                }
                for (int i = 1; i < n; i++)
                {
                    double f = h[i] / diag[i - 1];
                    diag[i] -= f * upper[i - 1];
                    rhs[i] -= f * rhs[i - 1];
                }
                for (int i = n - 1; i >= 0; i--)
                    m[i + 1] = (rhs[i] - (i < n - 1 ? upper[i] * m[i + 2] : 0)) / diag[i];
            }
            double slopeFirst = (y[1] - y[0]) / h[0] - h[0] * m[1] / 6;
            double slopeLast = (y[W - 1] - y[W - 2]) / h[W - 2] + h[W - 2] * m[W - 2] / 6;

            for (int g = 0, j = 0; g < G; g++)
            {
                double w = grid[g];
                if (w <= nodes[0]) { weight[g][unit] = y[0] + slopeFirst * Math.Max(w - nodes[0], -edge); continue; }
                if (w >= nodes[W - 1]) { weight[g][unit] = y[W - 1] + slopeLast * Math.Min(w - nodes[W - 1], edge); continue; }
                while (nodes[j + 1] < w) j++;
                double a = (nodes[j + 1] - w) / h[j], b = (w - nodes[j]) / h[j];
                weight[g][unit] = a * y[j] + b * y[j + 1] + ((a * a * a - a) * m[j] + (b * b * b - b) * m[j + 1]) * h[j] * h[j] / 6;
            }
        }
        return weight;
    }

    /// <summary>Solves A·x = b (A square) by Gaussian elimination with partial pivoting; null when singular.</summary>
    private static double[] SolveDense(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var y = (double[])b.Clone();
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
            if (Math.Abs(m[piv, c]) < 1e-300) return null;
            if (piv != c)
            {
                for (int k = 0; k < n; k++) (m[c, k], m[piv, k]) = (m[piv, k], m[c, k]);
                (y[c], y[piv]) = (y[piv], y[c]);
            }
            for (int r = c + 1; r < n; r++)
            {
                double f = m[r, c] / m[c, c];
                if (f == 0) continue;
                for (int k = c; k < n; k++) m[r, k] -= f * m[c, k];
                y[r] -= f * y[c];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double s = y[r];
            for (int k = r + 1; k < n; k++) s -= m[r, k] * x[k];
            x[r] = s / m[r, r];
        }
        return x.All(double.IsFinite) ? x : null;
    }

    /// <summary>
    /// Assembles the joint ellipsometry fit units: the primary (<paramref name="ell"/>, <paramref name="model"/>)
    /// plus any additional (data, model) pairs from other open samples. Each unit is evaluated through its
    /// OWN model (per-sample thickness etc.) while sharing the extracted layer's (n,k). A pair whose model
    /// is null or lacks the extracted layer falls back to the primary model.
    /// </summary>
    private static List<(EllipsometryData Data, ModelObject Model, List<double> Angles)> BuildEllUnits(
        ModelObject model, EllipsometryData ell,
        IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll, int layerIndex)
    {
        var units = new List<(EllipsometryData, ModelObject, List<double>)>();
        void Add(EllipsometryData d, ModelObject m)
        {
            if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
            var mm = m != null && layerIndex < m.Layers.Count ? m : model;
            var ang = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
            units.Add((d, mm, new List<double>(ang)));
        }

        Add(ell, model);
        if (extraEll != null) foreach (var (d, m) in extraEll) Add(d, m);
        return units;
    }

    /// <summary>
    /// Builds the per-wavelength evaluation cells shared by the global inverters: the union wavelength
    /// grid, the measured data vector at each wavelength, a forward(n,k)-&gt;predicted-vector closure
    /// (ellipsometry N/C/S and/or reflectance R), a "has data" flag, and the model's seed n,k. Returns
    /// false if there are no measured wavelengths. All ellipsometry datasets (primary + extras) are
    /// included, each through its own model, sharing the extracted layer's (n,k).
    /// </summary>
    private static bool BuildPointCells(
        ModelObject model, EllipsometryData ell, IReadOnlyList<IntensityData> reflectances, int layerIndex,
        out double[] union, out double[][] meas, out Func<double, double, double[]>[] forwards,
        out bool[] has, out double[] nSeed, out double[] kSeed,
        IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll = null)
    {
        union = Array.Empty<double>(); meas = null; forwards = null; has = null; nSeed = null; kSeed = null;

        var ellUnits = BuildEllUnits(model, ell, extraEll, layerIndex);

        var wlSet = new SortedSet<double>();
        foreach (var u in ellUnits)
            foreach (var w in u.Data.Wavelengths) if (double.IsFinite(w) && w > 0) wlSet.Add(w);
        foreach (var rd in reflectances ?? Array.Empty<IntensityData>())
            if (rd?.Wavelengths != null) foreach (var w in rd.Wavelengths) if (double.IsFinite(w) && w > 0) wlSet.Add(w);
        if (wlSet.Count == 0) return false;

        union = wlSet.ToArray();
        int W = union.Length;
        int L = model.Layers.Count;
        var material = model.Layers[layerIndex].Material;
        meas = new double[W][];
        forwards = new Func<double, double, double[]>[W];
        has = new bool[W];
        var (seedNAll, seedKAll, _) = material.CalculateOpticalConstants(union);
        nSeed = new double[W];
        kSeed = new double[W];

        for (int wi = 0; wi < W; wi++)
        {
            double wl = union[wi];
            nSeed[wi] = double.IsFinite(seedNAll[wi]) ? seedNAll[wi] : 1.5;
            kSeed[wi] = double.IsFinite(seedKAll[wi]) ? Math.Max(0, seedKAll[wi]) : 0.0;

            var one = new[] { wl };
            var (baseN, layerNe) = LayersAt(model, wl);

            // Base optical constants for each EXTRA ell unit's own model at this wavelength (the
            // primary model's are the baseN/layerNe above).
            var unitBase = new (Complex[] BaseN, Complex[] LayerNe)[ellUnits.Count];
            for (int u = 0; u < ellUnits.Count; u++)
            {
                var m = ellUnits[u].Model;
                unitBase[u] = ReferenceEquals(m, model) ? (baseN, layerNe) : LayersAt(m, wl);
            }

            var ellHere = new List<(EllipsometryData Data, ModelObject Model, List<double> Angles, int Wi, int Unit)>();
            for (int u = 0; u < ellUnits.Count; u++)
            {
                int j = IndexOfWavelength(ellUnits[u].Data.Wavelengths, wl);
                if (j >= 0) ellHere.Add((ellUnits[u].Data, ellUnits[u].Model, ellUnits[u].Angles, j, u));
            }

            var reflHere = new List<(IntensityData Data, int Wi, List<double> Angles)>();
            foreach (var rd in reflectances ?? Array.Empty<IntensityData>())
            {
                int j = IndexOfWavelength(rd?.Wavelengths, wl);
                if (j >= 0)
                {
                    var ang = rd.SelectedAngles.Count > 0 ? rd.SelectedAngles : rd.AnglesOfIncidence;
                    reflHere.Add((rd, j, new List<double>(ang)));
                }
            }

            if (ellHere.Count == 0 && reflHere.Count == 0) { has[wi] = false; continue; }
            has[wi] = true;

            var mList = new List<double>();
            foreach (var (d, _, angles, j, _) in ellHere)
                for (int a = 0; a < angles.Count; a++)
                {
                    int ai = d.AnglesOfIncidence.IndexOf(angles[a]);
                    if (ai < 0) ai = 0;
                    mList.Add(Get(d.N, ai, j));
                    mList.Add(Get(d.C, ai, j));
                    mList.Add(Get(d.S, ai, j));
                }
            foreach (var (rd, j, ang) in reflHere)
                for (int a = 0; a < ang.Count; a++)
                {
                    int ai = rd.AnglesOfIncidence.IndexOf(ang[a]);
                    if (ai < 0) ai = 0;
                    mList.Add(ai < rd.Values.Count && j < rd.Values[ai].Length ? rd.Values[ai][j] : double.NaN);
                }
            meas[wi] = mList.ToArray();

            int wiCap = wi;
            var measRef = meas;
            forwards[wi] = (n, k) =>
            {
                var c = new List<double>(measRef[wiCap].Length);
                foreach (var (_, m, angles, _, u) in ellHere)
                {
                    var (bn, ne) = unitBase[u];
                    var (cN, cC, cS) = Forward(m, layerIndex, wl, n, k, angles, bn, ne, m.Layers.Count);
                    for (int a = 0; a < angles.Count; a++) { c.Add(cN[a]); c.Add(cC[a]); c.Add(cS[a]); }
                }
                foreach (var (rd, j, ang) in reflHere)
                    for (int a = 0; a < ang.Count; a++)
                        c.Add(ForwardR(model, layerIndex, wl, n, k, ang[a], baseN, layerNe, L));
                return c.ToArray();
            };
        }

        return true;
    }

    /// <summary>
    /// Smoothness-coupled point-by-point n,k inversion. Unlike <see cref="ExtractPointByPointCombined"/>
    /// (which solves each wavelength independently and is rank-deficient wherever only reflectance
    /// constrains the two unknowns n,k), this solves all wavelengths together with a curvature penalty:
    /// each wavelength is fit to its data PLUS a term pulling its (n,k) toward the value its neighbours
    /// linearly interpolate (zero second derivative), swept to convergence. Reflectance-only wavelengths
    /// are therefore pinned smoothly between the ellipsometry anchors and shaped by the dense fringe
    /// pattern, instead of branch-jumping.
    ///
    /// The smoothing strength is set by a spectral RESOLUTION <paramref name="resolutionEv"/> (eV): the
    /// curvature penalty is a low-pass filter whose cutoff is that resolution, so structure finer than
    /// it is smoothed while broader features (e.g. the band edge) are preserved. By smoothing-spline
    /// theory the penalty weight scales as (R / (2*pi*h))^4 with h the LOCAL energy spacing, so the
    /// resolution is uniform in eV even though the grid is uniform in nm. The weight is also scaled by
    /// the median data sensitivity so well-determined (ellipsometry) wavelengths still move freely.
    /// </summary>
    public static TabulatedModel ExtractPointByPointSmooth(
        ModelObject model, EllipsometryData ell, IReadOnlyList<IntensityData> reflectances, int layerIndex,
        double resolutionEv = 0.03, int sweeps = 8, Action<string> progress = null, System.Threading.CancellationToken ct = default,
        IReadOnlyCollection<double> holdKZeroWls = null,
        IReadOnlyList<(EllipsometryData Data, ModelObject Model)> extraEll = null)
    {
        if (model == null || layerIndex < 0 || layerIndex >= model.Layers.Count) return null;
        reflectances ??= Array.Empty<IntensityData>();

        if (!BuildPointCells(model, ell, reflectances, layerIndex,
                out var union, out var meas, out var forwards, out var has, out var nArr, out var kArr,
                extraEll))
            return null;

        // Transparent-range membership: hold k=0 (fit n only, keeping the curvature penalty) at these
        // wavelengths. Tolerance-based (1e-6 nm) since the set is built from the same union grid but the
        // exact doubles are not guaranteed bit-identical across the two list builds.
        bool HoldKZero(double wl) => holdKZeroWls != null && holdKZeroWls.Any(w => Math.Abs(w - wl) < 1e-6);
        int W = union.Length;

        // Data sensitivity per wavelength (for auto-scaling the smoothness weight).
        var dataDiag = new double[W];
        for (int wi = 0; wi < W; wi++)
            if (has[wi]) dataDiag[wi] = DataJacobianDiag(meas[wi], forwards[wi], nArr[wi], kArr[wi]);

        // Global smoothness weight = smoothFrac x median data sensitivity.
        var diags = dataDiag.Where((d, i) => has[i] && double.IsFinite(d) && d > 0).OrderBy(d => d).ToArray();
        double medianDiag = diags.Length > 0 ? diags[diags.Length / 2] : 1.0;
        // Photon energy (eV) at each wavelength, and the per-point smoothing weight from the requested
        // resolution: weight = medianSensitivity * (R / (2*pi*h_local))^4, where h_local is the local
        // energy spacing. The ^4 is the second-derivative smoothing-spline cutoff; using the LOCAL
        // spacing keeps the smoothing resolution uniform in eV on this nm-uniform grid.
        var energies = new double[W];
        for (int wi = 0; wi < W; wi++) energies[wi] = EvNm / union[wi];
        double res = resolutionEv > 0 ? resolutionEv : 0.03;
        double twoPi = 2.0 * Math.PI;
        var betaPt = new double[W];
        for (int wi = 0; wi < W; wi++)
        {
            double hL = wi > 0 ? Math.Abs(energies[wi] - energies[wi - 1]) : 0;
            double hR = wi < W - 1 ? Math.Abs(energies[wi + 1] - energies[wi]) : 0;
            double h = hL > 0 && hR > 0 ? 0.5 * (hL + hR) : Math.Max(hL, hR);
            if (!(h > 0)) h = 0.02;
            double ratio = res / (twoPi * h);
            double f = ratio * ratio * ratio * ratio;          // (R / 2*pi*h)^4
            betaPt[wi] = medianDiag * Math.Min(f, 1e6);          // clamp to keep the solve conditioned
        }

        // Gauss-Seidel sweeps (alternating direction) with the curvature penalty pulling each point
        // toward the value its neighbours linearly interpolate (so a straight dispersion is free).
        for (int sweep = 0; sweep < sweeps && !ct.IsCancellationRequested; sweep++)
        {
            bool forward = (sweep % 2) == 0;
            int start = forward ? 0 : W - 1, stop = forward ? W : -1, step = forward ? 1 : -1;
            for (int wi = start; wi != stop; wi += step)
            {
                if (!has[wi]) continue;

                int lo = wi - 1, hi = wi + 1;
                bool hasLo = lo >= 0 && has[lo], hasHi = hi < W && has[hi];
                double nTarget, kTarget, b;
                if (hasLo && hasHi)
                {
                    // Linear interpolation at this energy (zero-curvature target), grid-spacing aware.
                    double t = (energies[wi] - energies[lo]) / (energies[hi] - energies[lo]);
                    nTarget = nArr[lo] + (nArr[hi] - nArr[lo]) * t;
                    kTarget = kArr[lo] + (kArr[hi] - kArr[lo]) * t;
                    b = betaPt[wi];
                }
                else if (hasLo || hasHi)
                {
                    int nb = hasLo ? lo : hi;
                    nTarget = nArr[nb]; kTarget = kArr[nb];
                    b = betaPt[wi];
                }
                else { nTarget = nArr[wi]; kTarget = kArr[wi]; b = 0.0; }

                if (HoldKZero(union[wi]))
                {
                    // Transparent (Cauchy) range: fit only n with the curvature penalty, then FORCE k=0
                    // (the clamp alone reaches 0 but does not pin it; we set it exactly so no residual
                    // thickness error leaks into spurious visible absorption).
                    nArr[wi] = SolveNkSmooth_KFixed(meas[wi], forwards[wi], nArr[wi], nTarget, b);
                    kArr[wi] = 0.0;
                }
                else
                {
                    var (nn, kk) = SolveNkSmooth(meas[wi], forwards[wi], nArr[wi], kArr[wi], nTarget, kTarget, b);
                    nArr[wi] = nn; kArr[wi] = kk;
                }
            }

            progress?.Invoke($"smooth n,k sweep {sweep + 1}/{sweeps} (res {res:G3} eV)");
        }

        var tab = new TabulatedParameters { Units = "nm" };
        for (int wi = 0; wi < W; wi++)
        {
            if (!has[wi]) continue;
            tab.Wavelengths.Add(union[wi]);
            tab.N.Add(nArr[wi]);
            tab.K.Add(kArr[wi]);
        }

        return tab.Wavelengths.Count > 0 ? new TabulatedModel(tab) : null;
    }

    /// <summary>Sum of squared Jacobian columns (n and k sensitivity) of the data residual at (n,k).</summary>
    private static double DataJacobianDiag(double[] meas, Func<double, double, double[]> forward, double n, double k)
    {
        var r0 = forward(n, k);
        double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4), hK = 1e-5;
        var rN = forward(n + hN, k);
        var rK = forward(n, k + hK);
        double a00 = 0, a11 = 0;
        for (int i = 0; i < meas.Length && i < r0.Length; i++)
        {
            if (!double.IsFinite(meas[i]) || !double.IsFinite(r0[i])) continue;
            double jn = (rN[i] - r0[i]) / hN, jk = (rK[i] - r0[i]) / hK;
            a00 += jn * jn; a11 += jk * jk;
        }

        return a00 + a11;
    }

    /// <summary>
    /// One-wavelength damped least-squares like <see cref="SolveNk"/> but with a curvature penalty
    /// beta*[(n-nTarget)^2 + (k-kTarget)^2] coupling it to its neighbours' average.
    /// </summary>
    private static (double n, double k) SolveNkSmooth(
        double[] meas, Func<double, double, double[]> forward, double nSeed, double kSeed,
        double nTarget, double kTarget, double beta)
    {
        double n = nSeed, k = Math.Max(0, kSeed);
        double lambda = 1e-3;

        double Cost(double nn, double kk)
        {
            var c = forward(nn, kk);
            double s = 0;
            for (int i = 0; i < meas.Length && i < c.Length; i++)
            {
                double d = meas[i] - c[i];
                if (double.IsFinite(d)) s += d * d;
            }
            s += beta * ((nn - nTarget) * (nn - nTarget) + (kk - kTarget) * (kk - kTarget));
            return s;
        }

        double cost = Cost(n, k);

        for (int iter = 0; iter < 30; iter++)
        {
            var r0 = forward(n, k);
            double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4), hK = 1e-5;
            var rN = forward(n + hN, k);
            var rK = forward(n, k + hK);

            double a00 = beta, a01 = 0, a11 = beta;       // curvature penalty on the diagonal
            double b0 = -beta * (n - nTarget), b1 = -beta * (k - kTarget);
            for (int i = 0; i < meas.Length; i++)
            {
                if (!double.IsFinite(meas[i]) || i >= r0.Length || !double.IsFinite(r0[i])) continue;
                double r = meas[i] - r0[i];
                double jn = (rN[i] - r0[i]) / hN, jk = (rK[i] - r0[i]) / hK;
                a00 += jn * jn; a01 += jn * jk; a11 += jk * jk;
                b0 += jn * r; b1 += jk * r;
            }

            bool stepTaken = false;
            for (int tries = 0; tries < 8 && !stepTaken; tries++)
            {
                double d00 = a00 * (1 + lambda), d11 = a11 * (1 + lambda);
                double det = d00 * d11 - a01 * a01;
                if (Math.Abs(det) < 1e-30) { lambda *= 10; continue; }

                double dn = (b0 * d11 - b1 * a01) / det;
                double dk = (b1 * d00 - b0 * a01) / det;
                double nT = Math.Clamp(n + dn, 0.05, 12.0);
                double kT = Math.Clamp(k + dk, 0.0, 12.0);
                double cT = Cost(nT, kT);

                if (cT < cost && double.IsFinite(cT))
                {
                    n = nT; k = kT; cost = cT;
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

        return (n, k);
    }

    /// <summary>
    /// One-parameter version of <see cref="SolveNkSmooth"/>: fits ONLY n (k pinned to exactly 0) while
    /// KEEPING the curvature penalty beta*(n-nTarget)^2. Used in the transparent (k=0) region of the
    /// smoothness-coupled inversion: holding k=0 stops a residual thickness error from leaking into
    /// spurious visible absorption, and the retained n curvature term under-relaxes n at the
    /// transparent/absorbing seam (avoiding a sharp jump where the held-k=0 region meets the fitted-k region).
    /// </summary>
    private static double SolveNkSmooth_KFixed(
        double[] meas, Func<double, double, double[]> forward, double nSeed,
        double nTarget, double beta)
    {
        double n = nSeed;
        const double k = 0.0;
        double lambda = 1e-3;

        double Cost(double nn)
        {
            var c = forward(nn, k);
            double s = 0;
            for (int i = 0; i < meas.Length && i < c.Length; i++)
            {
                double d = meas[i] - c[i];
                if (double.IsFinite(d)) s += d * d;
            }

            s += beta * (nn - nTarget) * (nn - nTarget);
            return s;
        }

        double cost = Cost(n);

        for (int iter = 0; iter < 30; iter++)
        {
            var r0 = forward(n, k);
            double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4);
            var rN = forward(n + hN, k);

            double a00 = beta;                            // curvature penalty on the diagonal
            double b0 = -beta * (n - nTarget);
            for (int i = 0; i < meas.Length; i++)
            {
                if (!double.IsFinite(meas[i]) || i >= r0.Length || !double.IsFinite(r0[i])) continue;
                double r = meas[i] - r0[i];
                double jn = (rN[i] - r0[i]) / hN;
                a00 += jn * jn; b0 += jn * r;
            }

            bool stepTaken = false;
            for (int tries = 0; tries < 8 && !stepTaken; tries++)
            {
                double d00 = a00 * (1 + lambda);
                if (Math.Abs(d00) < 1e-30) { lambda *= 10; continue; }

                double dn = b0 / d00;
                double nT = Math.Clamp(n + dn, 0.05, 12.0);
                double cT = Cost(nT);

                if (cT < cost && double.IsFinite(cT))
                {
                    n = nT; cost = cT;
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

        return n;
    }

    /// <summary>
    /// EXPERIMENTAL / NOT production-ready. Kramers-Kronig-consistent point-by-point inversion: the only
    /// free variable at each wavelength is k (&gt;= 0), and n = n_inf + KK(k) is a causal consequence of
    /// the whole k spectrum. The intent is to remove the rank-deficiency at reflectance-only wavelengths
    /// WITHOUT the band-edge blurring a smoothness penalty causes (KK is exact). HOWEVER the simple
    /// fixed-point sweep implemented here (compute n from KK(k); refit each k with n held; repeat) is
    /// UNSTABLE - the k -&gt; n -&gt; k feedback through the KK integral is not a contraction, so spurious
    /// absorption accumulates in the transparent region and n diverges (validated to be much worse than
    /// the smoothness method on perovskite). A stable version needs a GLOBAL least-squares solve - fit
    /// all k jointly with n = n_inf + KK(k) and the dense KK Jacobian - which is left as future work.
    /// Not wired into any pipeline. Prefer <see cref="ExtractPointByPointSmooth"/>.
    /// </summary>
    public static TabulatedModel ExtractPointByPointKK(
        ModelObject model, EllipsometryData ell, IReadOnlyList<IntensityData> reflectances, int layerIndex,
        int sweeps = 12, Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        if (model == null || layerIndex < 0 || layerIndex >= model.Layers.Count) return null;
        reflectances ??= Array.Empty<IntensityData>();

        if (!BuildPointCells(model, ell, reflectances, layerIndex,
                out var union, out var meas, out var forwards, out var has, out var nSeed, out var kSeed))
            return null;

        int W = union.Length;
        var energies = new double[W];
        var kArr = new double[W];
        for (int i = 0; i < W; i++)
        {
            energies[i] = EvNm / union[i];
            kArr[i] = has[i] ? Math.Max(0.0, kSeed[i]) : 0.0;
        }

        // n_inf seed: the transparent (lowest-energy) n minus the KK contribution there.
        double ninf = 1.5;
        {
            var nPart0 = KkPart(energies, kArr, has);
            for (int i = W - 1; i >= 0; i--)
                if (has[i]) { ninf = Math.Max(0.5, nSeed[i] - nPart0[i]); break; }
        }

        for (int sweep = 0; sweep < sweeps && !ct.IsCancellationRequested; sweep++)
        {
            var nPart = KkPart(energies, kArr, has);          // KK of k -> n part, held this sweep
            ninf = FitNinf(ninf, nPart, kArr, meas, forwards, has);

            for (int i = 0; i < W; i++)
            {
                if (!has[i]) continue;
                double n = Math.Max(0.05, ninf + nPart[i]);
                double kFit = SolveK(meas[i], forwards[i], n, kArr[i]);
                kArr[i] = 0.5 * kArr[i] + 0.5 * kFit;   // under-relax to damp the k->n->k feedback
            }

            progress?.Invoke($"KK n,k sweep {sweep + 1}/{sweeps}");
        }

        var nPartF = KkPart(energies, kArr, has);
        var tab = new TabulatedParameters { Units = "nm" };
        for (int i = 0; i < W; i++)
        {
            if (!has[i]) continue;
            tab.Wavelengths.Add(union[i]);
            tab.N.Add(Math.Max(0.05, ninf + nPartF[i]));
            tab.K.Add(Math.Max(0.0, kArr[i]));
        }

        return tab.Wavelengths.Count > 0 ? new TabulatedModel(tab) : null;
    }

    /// <summary>
    /// Kramers-Kronig transform of <paramref name="f"/> (here k) to its conjugate part (here the n
    /// contribution): interpolate onto a uniform energy grid (zero outside the measured range), apply
    /// the KK integral, interpolate back. n = n_inf + this; the same integral that takes eps2-&gt;eps1.
    /// </summary>
    private static double[] KkPart(double[] energies, double[] f, bool[] has)
    {
        var pts = new List<(double E, double F)>();
        for (int i = 0; i < energies.Length; i++)
            if (has[i]) pts.Add((energies[i], Math.Max(0.0, f[i])));
        var outp = new double[energies.Length];
        if (pts.Count < 3) return outp;

        pts.Sort((a, b) => a.E.CompareTo(b.E));
        var eAsc = pts.Select(p => p.E).ToArray();
        var fAsc = pts.Select(p => p.F).ToArray();
        double lo = eAsc[0], hi = eAsc[^1];
        double margin = 1.5;
        double gLo = Math.Max(0.05, lo - margin), gHi = hi + margin;
        int M = Math.Max(512, (int)((gHi - gLo) / 0.01));
        var gE = new double[M];
        double h = (gHi - gLo) / (M - 1);
        for (int i = 0; i < M; i++) gE[i] = gLo + i * h;

        var fg = new double[M];
        for (int i = 0; i < M; i++) fg[i] = (gE[i] < lo || gE[i] > hi) ? 0.0 : LinInterp(eAsc, fAsc, gE[i]);
        var kkg = KramersKronig.Eps1FromEps2(gE, fg);   // same KK integral form (2/pi) P int E' f /(E'^2-E^2)

        for (int i = 0; i < energies.Length; i++)
            if (has[i]) outp[i] = LinInterp(gE, kkg, energies[i]);
        return outp;
    }

    /// <summary>Line-searches n_inf (n = n_inf + nPart) to minimise the total data residual.</summary>
    private static double FitNinf(double ninf, double[] nPart, double[] kArr, double[][] meas,
        Func<double, double, double[]>[] forwards, bool[] has)
    {
        double Cost(double v)
        {
            double s = 0;
            for (int i = 0; i < has.Length; i++)
            {
                if (!has[i]) continue;
                double n = Math.Max(0.05, v + nPart[i]);
                var c = forwards[i](n, kArr[i]);
                for (int j = 0; j < meas[i].Length && j < c.Length; j++)
                {
                    double d = meas[i][j] - c[j];
                    if (double.IsFinite(d)) s += d * d;
                }
            }
            return s;
        }

        double best = ninf, bestC = Cost(ninf);
        foreach (double step in new[] { 0.5, 0.2, 0.05, 0.01 })
            for (int dir = -1; dir <= 1; dir += 2)
            {
                double e = best;
                for (int it = 0; it < 20; it++)
                {
                    double ne = Math.Clamp(e + dir * step, 0.3, 6.0);
                    double c = Cost(ne);
                    if (c < bestC) { bestC = c; best = ne; e = ne; } else break;
                }
            }
        return best;
    }

    /// <summary>Damped 1-parameter fit of k (&gt;= 0) to the data, with n held fixed.</summary>
    private static double SolveK(double[] meas, Func<double, double, double[]> forward, double n, double kSeed)
    {
        double k = Math.Max(0.0, kSeed);
        double lambda = 1e-3;

        double Cost(double v)
        {
            var c = forward(n, v);
            double s = 0;
            for (int i = 0; i < meas.Length && i < c.Length; i++)
            {
                double d = meas[i] - c[i];
                if (double.IsFinite(d)) s += d * d;
            }
            return s;
        }

        double cost = Cost(k);
        for (int iter = 0; iter < 30; iter++)
        {
            double h = 1e-5;
            var r0 = forward(n, k);
            var rh = forward(n, k + h);

            double a = 0, b = 0;
            for (int i = 0; i < meas.Length && i < r0.Length; i++)
            {
                if (!double.IsFinite(meas[i]) || !double.IsFinite(r0[i])) continue;
                double r = meas[i] - r0[i];
                double j = (rh[i] - r0[i]) / h;
                a += j * j; b += j * r;
            }

            bool stepped = false;
            for (int tries = 0; tries < 8 && !stepped; tries++)
            {
                double d = a * (1 + lambda);
                if (d < 1e-30) { lambda *= 10; continue; }
                double dk = b / d;
                double trial = Math.Clamp(k + dk, 0.0, 12.0);
                double ct = Cost(trial);
                if (ct < cost && double.IsFinite(ct)) { k = trial; cost = ct; lambda = Math.Max(lambda / 3.0, 1e-9); stepped = true; }
                else lambda = Math.Min(lambda * 5.0, 1e9);
            }
            if (!stepped) break;
        }

        return k;
    }

    /// <summary>Linear interpolation on an ascending x grid (clamped at the ends).</summary>
    private static double LinInterp(double[] x, double[] y, double xi)
    {
        int n = x.Length;
        if (n == 0) return 0;
        if (xi <= x[0]) return y[0];
        if (xi >= x[n - 1]) return y[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (x[mid] <= xi) lo = mid; else hi = mid; }
        double t = (xi - x[lo]) / (x[hi] - x[lo]);
        return y[lo] + t * (y[hi] - y[lo]);
    }

    /// <summary>
    /// Seed for the first extrapolation step: the fitted value at the in-range edge nearest the
    /// extrapolation direction (lowest in-range wavelength when going down, highest when going up),
    /// falling back to the model's optical constants at that edge.
    /// </summary>
    private static (double n, double k) NearestInRangeSeed(
        Dictionary<double, (double n, double k)> fitted, double selMin, double selMax, bool fromLow, IMaterialModel material)
    {
        var inRangeKeys = fitted.Keys.Where(w => w >= selMin && w <= selMax);
        inRangeKeys = fromLow ? inRangeKeys.OrderBy(w => w) : inRangeKeys.OrderByDescending(w => w);
        foreach (var w in inRangeKeys) return fitted[w];

        double edge = fromLow ? selMin : selMax;
        var (n, k, _) = material.CalculateOpticalConstants(new[] { edge });
        return (double.IsFinite(n[0]) ? n[0] : 1.5, double.IsFinite(k[0]) ? Math.Max(0, k[0]) : 0.0);
    }

    /// <summary>Index of <paramref name="wl"/> in the array (tolerant exact match), or -1.</summary>
    private static int IndexOfWavelength(double[] wavelengths, double wl)
    {
        if (wavelengths == null) return -1;
        for (int i = 0; i < wavelengths.Length; i++)
            if (Math.Abs(wavelengths[i] - wl) < 1e-6) return i;
        return -1;
    }

    /// <summary>Unpolarized reflectance R = (|Rp|^2+|Rs|^2)/2 at one wavelength/angle with the layer (n,k) override.</summary>
    private static double ForwardR(
        ModelObject model, int layerIndex, double wl, double n, double k, double angleDeg,
        Complex[] baseN, Complex[] layerNe, int L)
    {
        var layerN = (Complex[])baseN.Clone();
        layerN[layerIndex] = new Complex(n, -k);
        double theta = angleDeg * Math.PI / 180.0;
        Optimize.ComputeRpRs(model, L, new Complex(Math.Cos(theta), 0), Math.Sin(theta), wl,
            layerN, layerNe, out Complex Rp, out Complex Rs);
        double rp2 = Rp.Real * Rp.Real + Rp.Imaginary * Rp.Imaginary;
        double rs2 = Rs.Real * Rs.Real + Rs.Imaginary * Rs.Imaginary;
        double r = 0.5 * (rp2 + rs2);
        return double.IsFinite(r) ? Math.Clamp(r, 0.0, 1.0) : 1.0;
    }

    /// <summary>Generic damped 2-parameter (n,k) least-squares fit against a measured channel vector.</summary>
    private static (double n, double k) SolveNk(double[] meas, Func<double, double, double[]> forward, double nSeed, double kSeed)
    {
        double n = nSeed, k = Math.Max(0, kSeed);
        double lambda = 1e-3;

        double Cost(double nn, double kk)
        {
            var c = forward(nn, kk);
            double s = 0;
            for (int i = 0; i < meas.Length && i < c.Length; i++)
            {
                double d = meas[i] - c[i];
                if (double.IsFinite(d)) s += d * d;
            }

            return s;
        }

        double cost = Cost(n, k);

        for (int iter = 0; iter < 40; iter++)
        {
            var r0 = forward(n, k);
            double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4);
            double hK = 1e-5;
            var rN = forward(n + hN, k);
            var rK = forward(n, k + hK);

            double a00 = 0, a01 = 0, a11 = 0, b0 = 0, b1 = 0;
            for (int i = 0; i < meas.Length; i++)
            {
                if (!double.IsFinite(meas[i]) || i >= r0.Length || !double.IsFinite(r0[i])) continue;
                double r = meas[i] - r0[i];
                double jn = (rN[i] - r0[i]) / hN;
                double jk = (rK[i] - r0[i]) / hK;
                a00 += jn * jn; a01 += jn * jk; a11 += jk * jk;
                b0 += jn * r; b1 += jk * r;
            }

            bool stepTaken = false;
            for (int tries = 0; tries < 8 && !stepTaken; tries++)
            {
                double d00 = a00 * (1 + lambda);
                double d11 = a11 * (1 + lambda);
                double det = d00 * d11 - a01 * a01;
                if (Math.Abs(det) < 1e-30) { lambda *= 10; continue; }

                double dn = (b0 * d11 - b1 * a01) / det;
                double dk = (b1 * d00 - b0 * a01) / det;

                double nTrial = Math.Clamp(n + dn, 0.05, 12.0);
                double kTrial = Math.Clamp(k + dk, 0.0, 12.0);
                double cTrial = Cost(nTrial, kTrial);

                if (cTrial < cost && double.IsFinite(cTrial))
                {
                    n = nTrial; k = kTrial; cost = cTrial;
                    lambda = Math.Max(lambda / 3.0, 1e-9);
                    stepTaken = true;
                }
                else
                {
                    lambda = Math.Min(lambda * 5.0, 1e9);
                }
            }

            if (!stepTaken) break;
            if (cost < 1e-14) break;
        }

        return (n, k);
    }

    /// <summary>
    /// Single-parameter damped least-squares like <see cref="SolveNk"/> but fitting ONLY n with k pinned
    /// to exactly 0. Used in the transparent (Cauchy k=0) region so a residual thickness error cannot leak
    /// into spurious visible absorption: there is no k degree of freedom to absorb it. Mirrors SolveNk's
    /// damping/clamp/iteration; the normal equation is 1-D (a00 = Jn.Jn, b0 = Jn.r). Returns n.
    /// </summary>
    private static double SolveNFixedKZero(double[] meas, Func<double, double, double[]> forward, double nSeed)
    {
        double n = nSeed;
        const double k = 0.0;
        double lambda = 1e-3;

        double Cost(double nn)
        {
            var c = forward(nn, k);
            double s = 0;
            for (int i = 0; i < meas.Length && i < c.Length; i++)
            {
                double d = meas[i] - c[i];
                if (double.IsFinite(d)) s += d * d;
            }

            return s;
        }

        double cost = Cost(n);

        for (int iter = 0; iter < 40; iter++)
        {
            var r0 = forward(n, k);
            double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4);
            var rN = forward(n + hN, k);

            double a00 = 0, b0 = 0;
            for (int i = 0; i < meas.Length; i++)
            {
                if (!double.IsFinite(meas[i]) || i >= r0.Length || !double.IsFinite(r0[i])) continue;
                double r = meas[i] - r0[i];
                double jn = (rN[i] - r0[i]) / hN;
                a00 += jn * jn; b0 += jn * r;
            }

            bool stepTaken = false;
            for (int tries = 0; tries < 8 && !stepTaken; tries++)
            {
                double d00 = a00 * (1 + lambda);
                if (Math.Abs(d00) < 1e-30) { lambda *= 10; continue; }

                double dn = b0 / d00;
                double nTrial = Math.Clamp(n + dn, 0.05, 12.0);
                double cTrial = Cost(nTrial);

                if (cTrial < cost && double.IsFinite(cTrial))
                {
                    n = nTrial; cost = cTrial;
                    lambda = Math.Max(lambda / 3.0, 1e-9);
                    stepTaken = true;
                }
                else
                {
                    lambda = Math.Min(lambda * 5.0, 1e9);
                }
            }

            if (!stepTaken) break;
            if (cost < 1e-14) break;
        }

        return n;
    }

    /// <summary>Levenberg-Marquardt fit of (n,k) for one layer at a single wavelength against N/C/S.</summary>
    private static (double n, double k) FitNkAtWavelength(
        ModelObject model, int layerIndex, double wl, int wi, EllipsometryData data,
        IReadOnlyList<double> angles, double nSeed, double kSeed)
    {
        // Measured N/C/S at this wavelength for each selected angle.
        int na = angles.Count;
        var measN = new double[na];
        var measC = new double[na];
        var measS = new double[na];
        for (int a = 0; a < na; a++)
        {
            int ai = data.AnglesOfIncidence.IndexOf(angles[a]);
            if (ai < 0) ai = 0;
            measN[a] = Get(data.N, ai, wi);
            measC[a] = Get(data.C, ai, wi);
            measS[a] = Get(data.S, ai, wi);
        }

        // Pre-evaluate every layer's complex index at this wavelength (target overwritten per trial).
        int L = model.Layers.Count;
        var (baseN, layerNe) = LayersAt(model, wl);

        double n = nSeed, k = Math.Max(0, kSeed);
        double lambda = 1e-3;

        double Cost(double nn, double kk)
        {
            var (cN, cC, cS) = Forward(model, layerIndex, wl, nn, kk, angles, baseN, layerNe, L);
            double sum = 0;
            for (int a = 0; a < na; a++)
            {
                double dN = measN[a] - cN[a];
                double dC = measC[a] - cC[a];
                double dS = measS[a] - cS[a];
                if (double.IsFinite(dN)) sum += dN * dN;
                if (double.IsFinite(dC)) sum += dC * dC;
                if (double.IsFinite(dS)) sum += dS * dS;
            }

            return sum;
        }

        double cost = Cost(n, k);

        for (int iter = 0; iter < 30; iter++)
        {
            // Numeric residuals + Jacobian (rows = na*3, cols = 2).
            var (rN, rC, rS) = Forward(model, layerIndex, wl, n, k, angles, baseN, layerNe, L);
            double hN = Math.Max(1e-5, Math.Abs(n) * 1e-4);
            double hK = 1e-5;
            var (rNn, rCn, rSn) = Forward(model, layerIndex, wl, n + hN, k, angles, baseN, layerNe, L);
            var (rNk, rCk, rSk) = Forward(model, layerIndex, wl, n, k + hK, angles, baseN, layerNe, L);

            // Normal equations: J^T J (with damping) da = J^T r.
            double a00 = 0, a01 = 0, a11 = 0, b0 = 0, b1 = 0;
            void Acc(double meas, double calc, double dCalcN, double dCalcK)
            {
                if (!double.IsFinite(meas) || !double.IsFinite(calc)) return;
                double r = meas - calc;
                double jn = (dCalcN - calc) / hN;
                double jk = (dCalcK - calc) / hK;
                a00 += jn * jn; a01 += jn * jk; a11 += jk * jk;
                b0 += jn * r; b1 += jk * r;
            }

            for (int a = 0; a < na; a++)
            {
                Acc(measN[a], rN[a], rNn[a], rNk[a]);
                Acc(measC[a], rC[a], rCn[a], rCk[a]);
                Acc(measS[a], rS[a], rSn[a], rSk[a]);
            }

            bool stepTaken = false;
            for (int tries = 0; tries < 8 && !stepTaken; tries++)
            {
                double d00 = a00 * (1 + lambda);
                double d11 = a11 * (1 + lambda);
                double det = d00 * d11 - a01 * a01;
                if (Math.Abs(det) < 1e-30) { lambda *= 10; continue; }

                double dn = (b0 * d11 - b1 * a01) / det;
                double dk = (b1 * d00 - b0 * a01) / det;

                double nTrial = Math.Clamp(n + dn, 0.05, 12.0);
                double kTrial = Math.Clamp(k + dk, 0.0, 12.0);
                double cTrial = Cost(nTrial, kTrial);

                if (cTrial < cost && double.IsFinite(cTrial))
                {
                    n = nTrial; k = kTrial; cost = cTrial;
                    lambda = Math.Max(lambda / 3.0, 1e-9);
                    stepTaken = true;
                }
                else
                {
                    lambda = Math.Min(lambda * 5.0, 1e9);
                }
            }

            if (!stepTaken) break;
            if (cost < 1e-14) break;
        }

        return (n, k);
    }

    private static (double[] N, double[] C, double[] S) Forward(
        ModelObject model, int layerIndex, double wl, double n, double k,
        IReadOnlyList<double> angles, Complex[] baseN, Complex[] layerNe, int L)
    {
        var layerN = (Complex[])baseN.Clone();
        layerN[layerIndex] = new Complex(n, -k); // N = n - i k

        int na = angles.Count;
        var outN = new double[na];
        var outC = new double[na];
        var outS = new double[na];
        const double DegToRad = Math.PI / 180.0;

        for (int a = 0; a < na; a++)
        {
            double theta = angles[a] * DegToRad;
            Optimize.ComputeRpRs(model, L, new Complex(Math.Cos(theta), 0), Math.Sin(theta), wl,
                layerN, layerNe, out Complex Rp, out Complex Rs);

            Complex r = Rs == Complex.Zero ? Complex.Zero : Rp / Rs;
            double psi = Math.Atan(r.Magnitude);
            double sin2 = Math.Sin(2 * psi);
            double delta = r.Phase;
            outN[a] = Math.Cos(2 * psi);
            outC[a] = sin2 * Math.Cos(delta);
            outS[a] = sin2 * Math.Sin(delta);
        }

        return (outN, outC, outS);
    }

    private static double Get(List<double[]> data, int angleIndex, int wi)
    {
        if (data == null || angleIndex < 0 || angleIndex >= data.Count) return double.NaN;
        var arr = data[angleIndex];
        return arr != null && wi < arr.Length ? arr[wi] : double.NaN;
    }

    // ---- Gaussian basis helpers ---------------------------------------------

    /// <summary>Energy grid (eV) spanning the data, ascending (lowest energy / longest wavelength first).</summary>
    public static List<double> BuildEnergyGrid(double lambdaMinNm, double lambdaMaxNm, double spacingEv)
    {
        var list = new List<double>();
        if (spacingEv <= 0 || lambdaMaxNm <= 0 || lambdaMinNm <= 0 || lambdaMaxNm <= lambdaMinNm) return list;

        double eLow = EvNm / lambdaMaxNm;   // longest wavelength
        double eHigh = EvNm / lambdaMinNm;  // shortest wavelength
        for (double e = eLow; e <= eHigh + 1e-9 && list.Count < MaxGaussians; e += spacingEv)
            list.Add(e);

        return list;
    }

    /// <summary>Refractive index n of a material at a wavelength (nm).</summary>
    public static double EvalN(IMaterialModel material, double lambdaNm)
    {
        if (material == null) return 1.5;
        var (n, _, _) = material.CalculateOpticalConstants(new[] { lambdaNm });
        return n.Length > 0 && double.IsFinite(n[0]) ? n[0] : 1.5;
    }

    /// <summary>Seed amplitude for a Gaussian at energy E (eV): eps2 = 2 n k of the starting material.</summary>
    public static double SeedAmplitude(IMaterialModel material, double energyEv)
    {
        if (material == null || energyEv <= 0) return 0.0;
        double lambda = EvNm / energyEv;
        var (n, k, _) = material.CalculateOpticalConstants(new[] { lambda });
        if (n.Length == 0 || !double.IsFinite(n[0]) || !double.IsFinite(k[0])) return 0.0;
        return Math.Max(0.0, 2.0 * n[0] * k[0]);
    }

    public static GaussianOscillator MakeGaussian(double amp, double brEv, double enEv)
    {
        var g = new GaussianOscillator(amp, brEv, enEv, enabled: true);
        g.Amp.Fit = true;
        g.Br.Fit = false;
        g.En.Fit = false;
        return g;
    }

    /// <summary>
    /// Fits the Oscillator transparent background (Einf, UVAmp, UVEn) so its eps1 reproduces the
    /// starting material's (Cauchy) dispersion across the given wavelengths. Data-independent.
    /// </summary>
    public static void FitBackgroundToCauchy(OscillatorParameters genParams, IMaterialModel startingMaterial, double[] wavelengths)
    {
        if (genParams == null || startingMaterial == null || wavelengths == null || wavelengths.Length == 0) return;

        int m = wavelengths.Length;
        var energies = new double[m];
        var target = new double[m];
        var (nc, kc, _) = startingMaterial.CalculateOpticalConstants(wavelengths);
        for (int i = 0; i < m; i++)
        {
            energies[i] = EvNm / wavelengths[i];
            double t = nc[i] * nc[i] - kc[i] * kc[i]; // eps1 of the starting material (k small)
            target[i] = double.IsFinite(t) ? t : 2.25;
        }

        FitBackgroundEps1(genParams, energies, target);
    }

    /// <summary>
    /// Builds a Oscillator model that reproduces a target dispersion (e.g. a point-by-point n,k result):
    ///   1. Gaussian oscillators are placed progressively from the transparent (Cauchy) region toward
    ///      the UV by <see cref="AutoOscillatorBuilder"/>, matching the target eps2 = 2 n k; then
    ///   2. the eps1 background (Einf, UVAmp, UVEn) is fit to the residual eps1 = (n^2 - k^2) minus
    ///      the oscillators' Kramers-Kronig eps1 contribution.
    /// The transparent region [<paramref name="transparentMinWl"/>, <paramref name="transparentMaxWl"/>]
    /// is the Cauchy-fit range: the march starts just shorter than it and keeps the transparent range
    /// in the fit. Entirely data-independent - it fits the supplied dispersion, not the measured spectra.
    /// </summary>
    public static OscillatorModel BuildOscillatorFromDispersion(
        IMaterialModel target, double[] wavelengths, double spacingEv,
        double transparentMinWl, double transparentMaxWl,
        Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        if (target == null || wavelengths == null) return null;
        if (!(spacingEv > 0)) spacingEv = 0.3;

        var wl = wavelengths.Where(w => double.IsFinite(w) && w > 0).Distinct().OrderBy(w => w).ToArray();
        if (wl.Length == 0) return null;

        // Energy-ascending grid (longest wavelength / lowest energy first), with the target eps1/eps2.
        int m = wl.Length;
        var (nT, kT, _) = target.CalculateOpticalConstants(wl);
        var energies = new double[m];
        var eps1T = new double[m];
        var eps2T = new double[m];
        for (int i = 0; i < m; i++)
        {
            int j = m - 1 - i; // reverse: ascending energy
            double w = wl[j];
            energies[i] = EvNm / w;
            double n = double.IsFinite(nT[j]) ? nT[j] : 1.5;
            double k = double.IsFinite(kT[j]) ? Math.Max(0.0, kT[j]) : 0.0;
            eps1T[i] = n * n - k * k;
            eps2T[i] = 2.0 * n * k;
        }

        double dataMinWl = wl[0];      // shortest measured wavelength (UV end)
        double dataMaxWl = wl[^1];     // longest measured wavelength

        // Transparent (Cauchy) range: clamp into the data span. The march starts at its short edge.
        double transMin = double.IsFinite(transparentMinWl) && transparentMinWl > 0
            ? Math.Clamp(transparentMinWl, dataMinWl, dataMaxWl) : dataMaxWl;
        double transMax = double.IsFinite(transparentMaxWl) && transparentMaxWl > 0
            ? Math.Clamp(transparentMaxWl, dataMinWl, dataMaxWl) : dataMaxWl;
        if (transMax < transMin) (transMin, transMax) = (transMax, transMin);

        double fitLowEv = EvNm / transMax;      // pinned low-energy edge (transparent far end)
        double marchStartEv = EvNm / transMin;  // transparent short-wavelength edge
        double marchMaxEv = EvNm / dataMinWl;    // UV end

        var genParams = new OscillatorParameters();
        AutoOscillatorBuilder.Build(genParams, energies, eps2T, fitLowEv, marchStartEv, marchMaxEv, spacingEv, progress, ct);

        // Background eps1 fit to the residual after removing the oscillators' Kramers-Kronig eps1.
        var bgTarget = new double[m];
        for (int i = 0; i < m; i++)
        {
            double oscE1 = 0;
            foreach (var osc in genParams.Oscillators)
                if (osc.Enabled) oscE1 += osc.EvaluateEpsilon(energies[i]).de1;
            bgTarget[i] = eps1T[i] - oscE1;
        }

        FitBackgroundEps1(genParams, energies, bgTarget);
        progress?.Invoke("Background eps1 fit");

        return new OscillatorModel(genParams);
    }

    /// <summary>
    /// Auto-oscillator exactly as the dispersion editor's "Auto Oscillator" button does it (so the
    /// programmatic multi-step pipeline matches the manual workflow):
    ///   (1) place Gaussian oscillators to reproduce the source eps2 over the absorbing region
    ///       (energies above <paramref name="transparentMinWl"/>'s edge), via AutoOscillatorBuilder;
    ///   (2) progressively fit the eps1 background - Einf, then UVAmp, then UVEn - each by a
    ///       coordinate-descent line search against the source eps1, keeping a term ONLY when it cuts
    ///       the eps1 MSE by >= 20% (otherwise reverted and left off). This gated background fit is the
    ///       key difference from <see cref="BuildOscillatorFromDispersion"/>'s aggressive 3-parameter LM,
    ///       which can drive a runaway UV pole and blow up the index.
    /// The full wavelength grid is sampled (oscillator placement is restricted to the absorbing region,
    /// not the grid).
    /// </summary>
    public static OscillatorModel BuildOscillatorEditorStyle(
        IMaterialModel source, double[] wavelengths, double brEv,
        double transparentMinWl, double transparentMaxWl, Action<string> progress = null)
    {
        if (source == null || wavelengths == null) return null;
        if (!(brEv > 0)) brEv = 0.3;

        var wl = wavelengths.Where(w => double.IsFinite(w) && w > 0).Distinct().OrderBy(w => w).ToArray();
        if (wl.Length == 0) return null;

        var (nR, kR, _) = source.CalculateOpticalConstants(wl);

        // Energy-ascending arrays (descending wavelength), matching the editor.
        int m = wl.Length;
        var order = Enumerable.Range(0, m).OrderByDescending(i => wl[i]).ToArray();
        var energies = new double[m];
        var refEps1 = new double[m];
        var refEps2 = new double[m];
        for (int t = 0; t < m; t++)
        {
            int i = order[t];
            double n = double.IsFinite(nR[i]) ? nR[i] : 1.5;
            double k = double.IsFinite(kR[i]) ? Math.Max(0.0, kR[i]) : 0.0;
            energies[t] = EvNm / wl[i];
            refEps1[t] = n * n - k * k;
            refEps2[t] = 2.0 * n * k;
        }

        double dataMinNm = wl[0];
        double transMin = double.IsFinite(transparentMinWl) && transparentMinWl > 0 ? transparentMinWl : wl[^1];
        double transMax = double.IsFinite(transparentMaxWl) && transparentMaxWl > 0 ? transparentMaxWl : wl[^1];
        if (transMax < transMin) (transMin, transMax) = (transMax, transMin);

        double fitLowEv = EvNm / transMax;
        double marchStartEv = EvNm / transMin;
        double marchMaxEv = EvNm / dataMinNm;

        var genParams = new OscillatorParameters();
        AutoOscillatorBuilder.Build(genParams, energies, refEps2, fitLowEv, marchStartEv, marchMaxEv, brEv, progress);
        var model = new OscillatorModel(genParams);

        FitBackgroundProgressive(model, wl, refEps1);
        MarkBuiltOscillatorsForFit(genParams, energies);
        return model;
    }

    /// <summary>
    /// When a Oscillator model is built, mark every placed oscillator's parameters as fitting - they are all
    /// non-nominal (the auto-oscillator set each Amp/En/Br to a meaningful value), so a subsequent data fit
    /// (the main Fit button OR the extraction pipeline) adjusts ALL of them, not just the amplitudes. The
    /// band gap Eg of a Tauc-Lorentz is deliberately LEFT pinned: a shared-gap material has one gap, and
    /// letting Eg float collapses it. Each oscillator's energy is bounded to a margin around the measured
    /// range so an unconstrained manual fit cannot drift one to an absurd out-of-range value.
    /// </summary>
    private static void MarkBuiltOscillatorsForFit(OscillatorParameters genParams, double[] energies)
    {
        double eMin = energies != null && energies.Length > 0 ? energies[0] : 0.5;
        double eMax = energies != null && energies.Length > 0 ? energies[^1] : 6.5;

        foreach (var osc in genParams.Oscillators)
        {
            foreach (var p in osc.Parameters)
                if (!string.Equals(p.Name, "Eg", StringComparison.Ordinal)) p.Fit = true;

            var en = OscEnergyParam(osc);
            if (en != null)
            {
                en.Min = Math.Max(en.Min, Math.Max(0.05, eMin - 1.0));
                en.Max = Math.Min(en.Max, eMax + 2.0);
                en.Value = Math.Clamp(en.Value, en.Min, en.Max);
            }
        }
    }

    private static Parameter OscEnergyParam(OscillatorBase o) => o switch
    {
        GaussianOscillator g => g.En,
        TaucLorentzOscillator t => t.En,
        CodyLorentzOscillator c => c.En,
        _ => null,
    };

    /// <summary>
    /// eps1 background fit (Einf -> UVAmp -> UVEn), replicating the dispersion editor. Each term is
    /// line-searched to minimize the eps1 MSE against <paramref name="refEps1"/> and ALWAYS kept (the
    /// line search never raises the MSE, so it cannot run a UV pole into the data); the oscillators'
    /// Kramers-Kronig eps1 is already included. The auto-oscillator always finishes with this.
    /// </summary>
    private static void FitBackgroundProgressive(OscillatorModel model, double[] wl, double[] refEps1)
    {
        var bg = model.Params.Background;
        bg.Einf.Fit = false; bg.UVAmp.Fit = false; bg.UVEn.Fit = false;

        double Eps1Mse()
        {
            var (n, k, _) = model.CalculateOpticalConstants(wl);
            double s = 0; int c = 0;
            for (int i = 0; i < wl.Length && i < refEps1.Length; i++)
            {
                double e1 = n[i] * n[i] - k[i] * k[i];
                double d = e1 - refEps1[i];
                if (double.IsFinite(d)) { s += d * d; c++; }
            }

            return c > 0 ? s / c : double.NaN;
        }

        void TryParam(Parameter p)
        {
            double before = Eps1Mse();
            if (double.IsFinite(before) && before > 1e-30) OptimizeOneParam(p, Eps1Mse, before);
            p.Fit = true;   // always optimize and keep the eps1 background (Einf/UVAmp/UVEn)
        }

        TryParam(bg.Einf);
        TryParam(bg.UVAmp);
        TryParam(bg.UVEn);
    }

    /// <summary>Coordinate-descent line search of one parameter (replicates the editor's OptimizeOne).</summary>
    private static double OptimizeOneParam(Parameter p, Func<double> mseFn, double mseCur)
    {
        double orig = p.Value;
        double range = Math.Max(1e-12, p.Max - p.Min);

        foreach (double frac in new[] { 1e-2, 1e-3, 1e-4, 1e-5 })
        {
            double step = range * frac;
            if (step < 1e-12) continue;

            p.SetValueSilently(Math.Min(p.Max, orig + step));
            double msePlus = mseFn();
            p.SetValueSilently(Math.Max(p.Min, orig - step));
            double mseMinus = mseFn();

            if (msePlus < mseCur && msePlus <= mseMinus)
            {
                double best = orig + step, bestMse = msePlus;
                for (int k = 0; k < 30; k++)
                {
                    double next = best + step;
                    if (next > p.Max) break;
                    p.SetValueSilently(next);
                    double mm = mseFn();
                    if (mm < bestMse) { bestMse = mm; best = next; } else break;
                }

                p.SetValueSilently(best);
                return bestMse;
            }

            if (mseMinus < mseCur)
            {
                double best = orig - step, bestMse = mseMinus;
                for (int k = 0; k < 30; k++)
                {
                    double next = best - step;
                    if (next < p.Min) break;
                    p.SetValueSilently(next);
                    double mm = mseFn();
                    if (mm < bestMse) { bestMse = mm; best = next; } else break;
                }

                p.SetValueSilently(best);
                return bestMse;
            }

            p.SetValueSilently(orig);
        }

        p.SetValueSilently(orig);
        return mseCur;
    }

    /// <summary>
    /// Fits the Oscillator transparent background eps1(E) = Einf + UVAmp / (UVEn^2 - E^2) to a target
    /// eps1 spectrum sampled at the given photon energies (eV). The UV pole is kept above the data.
    /// </summary>
    public static void FitBackgroundEps1(OscillatorParameters genParams, double[] energies, double[] target)
    {
        if (genParams == null || energies == null || target == null) return;
        int m = Math.Min(energies.Length, target.Length);
        if (m == 0) return;

        double eMax = double.NegativeInfinity, tMin = double.PositiveInfinity;
        for (int i = 0; i < m; i++)
        {
            if (energies[i] > eMax) eMax = energies[i];
            double t = double.IsFinite(target[i]) ? target[i] : 2.25;
            if (t < tMin) tMin = t;
        }

        // eps1(E) = Einf + UVAmp / (UVEn^2 - E^2); pole kept above the data range.
        double einf = double.IsFinite(tMin) ? Math.Max(0.5, tMin - 0.5) : 2.0;
        double uvAmp = 1.0;
        double uvEn = eMax + 2.0;

        double Eps1(double a, double b, double c, double e)
        {
            double denom = c * c - e * e;
            if (Math.Abs(denom) < 1e-6) denom = Math.CopySign(1e-6, denom);
            return a + b / denom;
        }

        double Cost(double a, double b, double c)
        {
            double s = 0;
            for (int i = 0; i < m; i++)
            {
                double d = Eps1(a, b, c, energies[i]) - target[i];
                s += d * d;
            }

            return s;
        }

        double lambda = 1e-3;
        double cost = Cost(einf, uvAmp, uvEn);

        for (int iter = 0; iter < 80; iter++)
        {
            double hE = 1e-4;
            double hA = Math.Max(1e-3, Math.Abs(uvAmp) * 1e-3);
            double hU = 1e-3;

            var A = new double[3, 3];
            var b3 = new double[3];
            for (int i = 0; i < m; i++)
            {
                double e = energies[i];
                double f = Eps1(einf, uvAmp, uvEn, e);
                double r = target[i] - f;
                double jE = (Eps1(einf + hE, uvAmp, uvEn, e) - f) / hE;
                double jA = (Eps1(einf, uvAmp + hA, uvEn, e) - f) / hA;
                double jU = (Eps1(einf, uvAmp, uvEn + hU, e) - f) / hU;
                double[] j = { jE, jA, jU };
                for (int a = 0; a < 3; a++)
                {
                    b3[a] += j[a] * r;
                    for (int c = 0; c < 3; c++) A[a, c] += j[a] * j[c];
                }
            }

            bool stepped = false;
            for (int tries = 0; tries < 8 && !stepped; tries++)
            {
                var Ad = (double[,])A.Clone();
                for (int d = 0; d < 3; d++) Ad[d, d] *= 1 + lambda;
                if (!Solve3x3(Ad, b3, out double dE, out double dA, out double dU)) { lambda *= 10; continue; }

                double a2 = Math.Clamp(einf + dE, 0.1, 30.0);
                double b2 = Math.Clamp(uvAmp + dA, 0.0, 5000.0);
                double c2 = Math.Max(eMax + 0.2, uvEn + dU);
                double ct = Cost(a2, b2, c2);
                if (ct < cost && double.IsFinite(ct))
                {
                    einf = a2; uvAmp = b2; uvEn = c2; cost = ct;
                    lambda = Math.Max(lambda / 3.0, 1e-9);
                    stepped = true;
                }
                else
                {
                    lambda = Math.Min(lambda * 5.0, 1e9);
                }
            }

            if (!stepped) break;
        }

        genParams.Background.Einf.SetValueSilently(einf);
        genParams.Background.UVAmp.SetValueSilently(uvAmp);
        genParams.Background.UVEn.SetValueSilently(uvEn);
    }

    private static bool Solve3x3(double[,] a, double[] b, out double x0, out double x1, out double x2)
    {
        x0 = x1 = x2 = 0;
        double det =
            a[0, 0] * (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1])
            - a[0, 1] * (a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0])
            + a[0, 2] * (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]);
        if (Math.Abs(det) < 1e-30) return false;

        double Det(double c00, double c01, double c02, double c10, double c11, double c12, double c20, double c21, double c22)
            => c00 * (c11 * c22 - c12 * c21) - c01 * (c10 * c22 - c12 * c20) + c02 * (c10 * c21 - c11 * c20);

        x0 = Det(b[0], a[0, 1], a[0, 2], b[1], a[1, 1], a[1, 2], b[2], a[2, 1], a[2, 2]) / det;
        x1 = Det(a[0, 0], b[0], a[0, 2], a[1, 0], b[1], a[1, 2], a[2, 0], b[2], a[2, 2]) / det;
        x2 = Det(a[0, 0], a[0, 1], b[0], a[1, 0], a[1, 1], b[1], a[2, 0], a[2, 1], b[2]) / det;
        return true;
    }

    /// <summary>Every layer's complex index, and extraordinary index (0 when isotropic), at one wavelength. Coupled
    /// materials (EMA roughness, Coupled) resolve the layer they refer to, wherever it sits (<see cref="LayerChain"/>).</summary>
    private static (Complex[] N, Complex[] Ne) LayersAt(ModelObject m, double wl)
    {
        var chain = LayerChain.For(m, new[] { wl }).ComputeAll();
        var n = new Complex[m.Layers.Count];
        var ne = new Complex[m.Layers.Count];
        for (int l = 0; l < n.Length; l++)
        {
            n[l] = chain.N[l][0];
            ne[l] = chain.Ne[l]?[0] ?? Complex.Zero;
        }
        return (n, ne);
    }
}
