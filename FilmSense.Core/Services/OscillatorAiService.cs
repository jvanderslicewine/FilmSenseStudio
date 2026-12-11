#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json.Linq;

namespace FilmSenseStudio.Services;

/// <summary>One oscillator family's path in the oscillator AI: the network's answer, then the fit and the add/remove pass.</summary>
internal sealed class OscillatorAiCandidate
{
    public string Family;
    /// <summary>The network's answer as built (before any fit).</summary>
    public OscillatorParameters Network;
    /// <summary>After the fit and the add/remove pass.</summary>
    public OscillatorParameters Model;
    /// <summary>RMSE of (ε₁, ε₂) against the reference over every given point: the network's answer, after the first
    /// fit, and the final model (the oscillator editor's own number).</summary>
    public double RmseNetwork, RmseFit, Rmse;
    /// <summary>The largest difference of n or k against the reference at any point, final model.</summary>
    public double NkMax;
    /// <summary>Free parameters of the final model: ε∞, 2 per UV pole, 1 for the IR pole, each oscillator's own.</summary>
    public int Parameters;
    /// <summary>The RMSE as the pick compares it: per degree of freedom, RMSE·√(values / (values − parameters)).</summary>
    public double Compared;
    /// <summary>What was tried, one line per decision (for the harness and logs; not customer text).</summary>
    public List<string> Trail = new();
}

/// <summary>The oscillator AI's result: the pick and every family's path (the pick first, then by RMSE).</summary>
internal sealed class OscillatorAiResult
{
    public OscillatorAiCandidate Best;
    public List<OscillatorAiCandidate> Candidates = new();
    /// <summary>The number of points given, and whether they were treated as few separate points (an n,k fit at the LEDs).</summary>
    public int Points;
    public bool Sparse;
}

/// <summary>
/// The oscillator editor's Auto Osc: which oscillators a dielectric function needs, and where they go. The networks
/// (Assets\ML\oscnet.onnx + oscnet.json, trained by pytorch-fs8-workspace/oscnet.py on the curves of
/// oscnet_recipes.json) are one expert per oscillator family; each reads the same curve and answers with its family's
/// parameters. There is no router: the pick is by fit.
///  1. Every family's answer is built with the training's own builder (<see cref="OscillatorSetSampler.Build"/>) and
///     fitted to the reference ε₁, ε₂ (Levenberg-Marquardt, bounded).
///  2. An add/remove pass on each, on one rule: a term belongs when the RMSE without it is more than
///     <see cref="TermWorth"/> times the RMSE with it. A UV or IR pole the network left out is tried; then every term
///     (each oscillator, each pole) is tried without, and the cheapest removal is kept for as long as the fit stays
///     as good (or good enough).
///  3. The pick: among the fits within <see cref="PickTolerance"/> of the best RMSE, or good enough, the one with
///     the fewest parameters.
///  4. A spectrum the pick still misses by more than <see cref="BandNk"/> in n or k (more bands than any family
///     holds) gets up to <see cref="MaxExtraBands"/> more Gaussians, each where the absorption is missed the most,
///     on the same rule.
/// Every comparison is on the RMSE per degree of freedom, RMSE·√(values / (values − parameters)): the same number
/// for a spectrum, and for a few separate points the price of each parameter (a large set passes through 8 points).
/// "Good enough" is n and k within <see cref="GoodNk"/> of the reference at every point: without it the best RMSE
/// of an exact curve is always the largest set. It is tighter than the miss that earns an extra band: a simpler set
/// has to match the reference to win, while a new band needs a miss worth three more parameters.
/// </summary>
internal static class OscillatorAiService
{
    /// <summary>E = 1240/λ: the oscillator layer's own conversion (<see cref="OscillatorModel"/>), so the fit and the
    /// editor see the same curve.</summary>
    private const double EvNm = 1240.0;

    /// <summary>At most this many points are "a few separate points" (an n,k fit at the LEDs) for the caller.</summary>
    internal const int SparsePoints = 24;

    /// <summary>The fits run on at most about this many points (even in energy); the RMSE is always over all of them.</summary>
    private const int MaxFitPoints = 200;

    /// <summary>The UV pole's energy: fixed (user, 2026-12-10), so that ε∞ and the pole's amplitude are what the fit
    /// moves; ε∞ stays at 1 or above and the amplitude at 0 or above. With a free energy the pole slid down next to the
    /// data and traded against ε∞.</summary>
    internal const double UvPoleEv = 7.0;

    /// <summary>The pole's energy for this data: <see cref="UvPoleEv"/>, or just above the data when they reach it.</summary>
    private static double PoleEnergy(Data d) => Math.Max(UvPoleEv, Math.Min(d.Top + 0.3, 14.9));

    internal static double PickTolerance = 1.2;
    internal static double TermWorth = 1.1;
    internal static double GoodNk = 0.002;
    internal static double BandNk = 0.005;
    internal static int MaxExtraBands = 3;

    private sealed class Family
    {
        public string Name, Output;
        public OscillatorSetSampler Sampler;
        /// <summary>The network's own output scale per label (the export's sidecar; the recipe may be edited later).</summary>
        public (double Lo, double Hi, bool Log)[] Scale;
        public bool[] IsSwitch;
    }

    private sealed class Net
    {
        public InferenceSession Session;
        public double[] GridEv;
        public List<Family> Families = new();
    }

    private static readonly object Gate = new();
    private static Net _net;
    private static bool _loadFailed;

    private static string AssetPath(string file) => Path.Combine(AppPaths.ResourceFolder, "Assets", "ML", file);

    /// <summary>The network files are bundled.</summary>
    public static bool IsAvailable =>
        !_loadFailed && AssetFiles.Exists(AssetPath("oscnet.onnx")) && AssetFiles.Exists(AssetPath("oscnet.json")) &&
        AssetFiles.Exists(AssetPath("oscnet_recipes.json"));

    /// <summary>Loads the networks in the background, so the first Auto Osc does not wait for them.</summary>
    public static void Preload()
    {
        if (IsAvailable) Task.Run(Load);
    }

    private static Net Load()
    {
        lock (Gate)
        {
            if (_net != null || _loadFailed) return _net;
            try
            {
                var recipe = OscillatorSetRecipe.Parse(AssetFiles.ReadAllText(AssetPath("oscnet_recipes.json")));
                var meta = JObject.Parse(AssetFiles.ReadAllText(AssetPath("oscnet.json")));
                var net = new Net { GridEv = recipe.Grid.Energies() };
                var grid = meta["grid"]?.Values<double>().ToArray() ?? Array.Empty<double>();
                if (grid.Length != net.GridEv.Length || Math.Abs(grid[0] - net.GridEv[0]) > 1e-9 || Math.Abs(grid[^1] - net.GridEv[^1]) > 1e-9)
                    throw new InvalidDataException("oscnet.json and oscnet_recipes.json are on different energy grids.");
                foreach (var f in ((JObject)meta["families"]).Properties())
                {
                    if (!recipe.Families.ContainsKey(f.Name)) continue;
                    var sampler = new OscillatorSetSampler(recipe, f.Name);
                    var labels = (JArray)f.Value["labels"];
                    // the network's outputs must be the builder's labels, in order
                    if (labels.Count != sampler.Labels.Count ||
                        Enumerable.Range(0, labels.Count).Any(i => (string)labels[i]["name"] != sampler.Labels[i].Name))
                    {
                        AppLog.Warn($"Oscillator AI: family '{f.Name}' skipped (its labels are not the recipe's).");
                        continue;
                    }
                    net.Families.Add(new Family
                    {
                        Name = f.Name,
                        Output = "params_" + f.Name,
                        Sampler = sampler,
                        Scale = labels.Select(l => ((double)l["lo"], (double)l["hi"], (string)l["dist"] == "log")).ToArray(),
                        IsSwitch = labels.Select(l => (bool)l["isSwitch"]).ToArray(),
                    });
                }
                if (net.Families.Count == 0) throw new InvalidDataException("oscnet.json holds no family of the recipe.");
                net.Session = new InferenceSession(AssetFiles.ReadAllBytes(AssetPath("oscnet.onnx")));
                _net = net;
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                AppLog.Warn("Oscillator AI: not loaded. " + ex.Message);
            }
            return _net;
        }
    }

    /// <summary>
    /// The oscillator set for a dielectric function given at <paramref name="wavelengthsNm"/> (any order; a spectrum
    /// or a few separate points). Null when the networks are not there or the data does not reach their range
    /// (0.6–6.5 eV): the caller keeps its old way.
    /// </summary>
    public static OscillatorAiResult Run(IReadOnlyList<double> wavelengthsNm, IReadOnlyList<double> eps1, IReadOnlyList<double> eps2,
        CancellationToken ct = default)
    {
        var net = Load();
        if (net == null) return null;

        var pts = new List<(double E, double E1, double E2)>();
        for (int i = 0; i < wavelengthsNm.Count; i++)
            if (wavelengthsNm[i] > 0 && double.IsFinite(wavelengthsNm[i]) && double.IsFinite(eps1[i]) && double.IsFinite(eps2[i]))
                pts.Add((EvNm / wavelengthsNm[i], eps1[i], eps2[i]));
        pts.Sort((a, b) => a.E.CompareTo(b.E));
        for (int i = pts.Count - 1; i > 0; i--)
            if (pts[i].E - pts[i - 1].E < 1e-9) pts.RemoveAt(i);
        if (pts.Count < 4) return null;
        var data = new Data(pts.Select(p => p.E).ToArray(), pts.Select(p => p.E1).ToArray(), pts.Select(p => p.E2).ToArray());

        var x = OscillatorNetInput.Build(net.GridEv, data.E, data.R1, data.R2);
        int inside = 0;
        for (int j = 0; j < net.GridEv.Length; j++)
            if (x[j * OscillatorNetInput.Channels + 2] > 0) inside++;
        if (inside < 8) return null;

        float[][] answers;
        var input = new DenseTensor<float>(x, new[] { 1, net.GridEv.Length, OscillatorNetInput.Channels });
        using (var results = net.Session.Run(new[] { NamedOnnxValue.CreateFromTensor("eps_in", input) }))
        {
            var byName = results.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray());
            answers = net.Families.Select(f => byName.TryGetValue(f.Output, out var a) ? a : null).ToArray();
        }

        var paths = new OscillatorAiCandidate[net.Families.Count];
        Parallel.For(0, paths.Length, new ParallelOptions { CancellationToken = ct }, i =>
        {
            if (answers[i] == null || answers[i].Length != net.Families[i].Scale.Length) return;
            try
            {
                paths[i] = FamilyPath(net.Families[i], answers[i], data);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Oscillator AI: family '{net.Families[i].Name}' failed. {ex.Message}");
            }
        });

        var ok = paths.Where(c => c != null && double.IsFinite(c.Rmse)).ToList();
        if (ok.Count == 0) return null;
        foreach (var c in ok) c.Compared = data.Compared(c.Rmse, c.Parameters);
        double best = ok.Min(c => c.Compared);
        var pick = ok.Where(c => c.Compared <= PickTolerance * best || (c.NkMax <= GoodNk && double.IsFinite(c.Compared)))
                       .OrderBy(c => c.Parameters).ThenBy(c => c.Rmse).FirstOrDefault()
                   ?? ok.OrderBy(c => c.Rmse).First();

        if (data.Decimated)
        {
            // the fits ran on a thinned set: finish the pick on every point
            var all = new Fitter(data.E, data.R1, data.R2);
            all.Run(pick.Model, Variables(pick.Model, data), 30);
            Tidy(pick.Model);
            (pick.Rmse, pick.NkMax) = all.Score(pick.Model);
            pick.Parameters = Count(pick.Model);
            pick.Compared = data.Compared(pick.Rmse, pick.Parameters);
        }
        if (!data.Sparse) ExtraBands(pick, data);
        foreach (var c in ok) Finish(c.Model);

        return new OscillatorAiResult
        {
            Best = pick,
            Candidates = ok.OrderBy(c => c == pick ? 0 : 1).ThenBy(c => c.Rmse).ToList(),
            Points = data.E.Length,
            Sparse = data.Sparse,
        };
    }

    /// <summary>
    /// The wavelengths at which a reference is really known, when it is an n,k table that holds nothing between them:
    /// a table of at most <see cref="SparsePoints"/> rows (its rows), or a fine table that between the measured
    /// wavelengths is only the natural spline through its own values there (a Raw NK Fit of LED data, see
    /// OpticalConstantExtractor.RefineAtLedBands). Null for every other reference: it is read as a curve.
    /// </summary>
    public static double[] SparseNodes(IMaterialModel reference, IReadOnlyList<double> measuredNm)
    {
        if (reference is not TabulatedModel { Params: { Wavelengths: { Count: >= 4 } rows } table }) return null;
        if (rows.Count <= SparsePoints) return rows.Distinct().OrderBy(w => w).ToArray();

        var nodes = measuredNm?.Where(w => double.IsFinite(w) && w > 0).Distinct().OrderBy(w => w).ToArray();
        if (nodes == null || nodes.Length < 4 || nodes.Length > SparsePoints) return null;
        var (nodeN, nodeK, _) = reference.CalculateOpticalConstants(nodes);
        var inside = Enumerable.Range(0, rows.Count).Where(i => rows[i] >= nodes[0] && rows[i] <= nodes[^1]).ToArray();
        if (inside.Length < 2 * nodes.Length) return null;
        var weight = FilmSenseStudio.Optimization.OpticalConstantExtractor.SplineWeights(nodes, inside.Select(i => rows[i]).ToArray(), 0);
        for (int r = 0; r < inside.Length; r++)
        {
            double n = 0, k = 0;
            for (int j = 0; j < nodes.Length; j++)
            {
                n += weight[r][j] * nodeN[j];
                k += weight[r][j] * nodeK[j];
            }
            double tn = table.N[inside[r]], tk = table.K[inside[r]];
            // the fit keeps n above 0.05 and k at or above 0
            if (Math.Abs(tn - Math.Max(0.05, n)) > 1e-6 * Math.Max(1, Math.Abs(tn)) || Math.Abs(tk - Math.Max(0, k)) > 1e-6 * Math.Max(1, tk))
                return null;
        }
        return nodes;
    }

    /// <summary>
    /// Fits an oscillator set as it stands (every parameter marked Fit; nothing added or removed) to a dielectric
    /// function, with the fit the networks' answers get. Returns the RMSE of (ε₁, ε₂) over the given points.
    /// </summary>
    internal static double Refit(OscillatorParameters model, IReadOnlyList<double> wavelengthsNm, IReadOnlyList<double> eps1,
        IReadOnlyList<double> eps2, int maxIter = 80)
    {
        var order = Enumerable.Range(0, wavelengthsNm.Count).OrderByDescending(i => wavelengthsNm[i]).ToArray();
        var data = new Data(order.Select(i => EvNm / wavelengthsNm[i]).ToArray(), order.Select(i => eps1[i]).ToArray(), order.Select(i => eps2[i]).ToArray());
        var all = new Fitter(data.E, data.R1, data.R2);
        all.Run(model, Variables(model, data), maxIter);
        Finish(model);
        return all.Score(model).Rmse;
    }

    // ------------------------------------------------------------------ one family

    private sealed class Data
    {
        /// <summary>Every point, ascending in energy.</summary>
        public readonly double[] E, R1, R2;
        /// <summary>The points the fits run on (all of them, or thinned to an even spacing in energy).</summary>
        public readonly double[] Ef, F1, F2;
        public readonly double Lo, Top;
        public readonly bool Sparse, Decimated;

        public Data(double[] e, double[] r1, double[] r2)
        {
            (E, R1, R2) = (e, r1, r2);
            (Lo, Top) = (e[0], e[^1]);
            Sparse = e.Length <= SparsePoints;
            if (e.Length <= MaxFitPoints)
            {
                (Ef, F1, F2) = (e, r1, r2);
                return;
            }
            double step = (Top - Lo) / MaxFitPoints;
            var keep = new List<int> { 0 };
            for (int i = 1; i < e.Length - 1; i++)
                if (e[i] - e[keep[^1]] >= step) keep.Add(i);
            keep.Add(e.Length - 1);
            Ef = keep.Select(i => e[i]).ToArray();
            F1 = keep.Select(i => r1[i]).ToArray();
            F2 = keep.Select(i => r2[i]).ToArray();
            Decimated = true;
        }

        /// <summary>The RMSE per degree of freedom: RMSE·√(values / (values − parameters)), values = ε₁ and ε₂ at every
        /// point. ∞ when the parameters leave no value over.</summary>
        public double Compared(double rmse, int parameters)
        {
            int values = 2 * E.Length;
            return values > parameters ? rmse * Math.Sqrt(values / (double)(values - parameters)) : double.PositiveInfinity;
        }
    }

    private static OscillatorAiCandidate FamilyPath(Family f, float[] y, Data d)
    {
        var values = new double[y.Length];
        for (int i = 0; i < y.Length; i++)
            values[i] = f.IsSwitch[i] ? y[i] : OscRange.Map(Math.Clamp(y[i], 0f, 1f), f.Scale[i].Lo, f.Scale[i].Hi, f.Scale[i].Log);
        var model = f.Sampler.Build(f.Sampler.Sanitize(values, d.Top));
        Activate(model, d);

        var c = new OscillatorAiCandidate { Family = f.Name, Network = Copy(model) };
        var fit = new Fitter(d.Ef, d.F1, d.F2);
        var all = d.Decimated ? new Fitter(d.E, d.R1, d.R2) : fit;

        c.RmseNetwork = all.Score(model).Rmse;
        fit.Run(model, Variables(model, d), 60);
        Tidy(model);
        var (rmse, nk) = all.Score(model);
        c.RmseFit = rmse;
        c.Trail.Add($"network {c.RmseNetwork:G4} -> fit {rmse:G4} ({Count(model)} parameters: {Describe(model)})");

        // a pole the network left out
        foreach (bool uv in new[] { true, false })
        {
            if (nk <= GoodNk) break;
            var bg = model.Background;
            if (uv ? bg.UVAmp.Fit : bg.IRAmp.Fit || model.Oscillators.Any(o => o is DrudeOscillator)) continue;
            var trial = Copy(model);
            var tb = trial.Background;
            if (uv)
            {
                tb.UVAmp.Value = 1;
                tb.UVEn.Value = PoleEnergy(d);
                tb.UVAmp.Fit = true;
            }
            else
            {
                tb.IRAmp.Value = 0.01;
                tb.IRAmp.Fit = true;
            }
            fit.Run(trial, Variables(trial, d), 40);
            Tidy(trial);
            var (r, k) = all.Score(trial);
            bool kept = (uv ? trial.Background.UVAmp.Fit : trial.Background.IRAmp.Fit) &&
                        TermWorth * d.Compared(r, Count(trial)) <= d.Compared(rmse, Count(model));
            c.Trail.Add($"{(uv ? "UV" : "IR")} pole tried: {rmse:G4} -> {r:G4}, {(kept ? "added" : "not needed")}");
            if (kept) (model, rmse, nk) = (trial, r, k);
        }

        // every term in turn without it: the cheapest removal is kept while the fit stays as good
        double reference = d.Compared(rmse, Count(model));
        while (true)
        {
            (string What, OscillatorParameters Model, double Rmse, double Nk) cheapest = (null, null, 0, 0);
            double compared = double.PositiveInfinity;
            foreach (var (what, remove) in Removals(model, d))
            {
                var trial = Copy(model);
                remove(trial);
                fit.Run(trial, Variables(trial, d), 30);
                Tidy(trial);
                var (r, k) = all.Score(trial);
                double per = d.Compared(r, Count(trial));
                if (per < compared) (cheapest, compared) = ((what, trial, r, k), per);
            }
            if (cheapest.Model == null) break;
            bool asGood = compared <= TermWorth * reference || cheapest.Nk <= GoodNk;
            c.Trail.Add($"without the {cheapest.What}: {rmse:G4} -> {cheapest.Rmse:G4}, {(asGood ? "removed" : "kept")}");
            if (!asGood) break;
            (model, rmse, nk) = (cheapest.Model, cheapest.Rmse, cheapest.Nk);
            reference = Math.Min(reference, compared);
        }

        (c.Model, c.Rmse, c.NkMax, c.Parameters) = (model, rmse, nk, Count(model));
        return c;
    }

    /// <summary>
    /// Bands beyond the families' own (a spectrum with more absorption bands than any family holds): while the pick
    /// is off the reference by more than <see cref="BandNk"/> in n or k, one more Gaussian where ε₂ is missed the
    /// most, fitted with everything else, and kept only when it is worth a term (<see cref="TermWorth"/>). Never for
    /// a few separate points.
    /// </summary>
    private static void ExtraBands(OscillatorAiCandidate c, Data d)
    {
        var fit = new Fitter(d.Ef, d.F1, d.F2);
        var all = d.Decimated ? new Fitter(d.E, d.R1, d.R2) : fit;
        for (int added = 0; added < MaxExtraBands && c.NkMax > BandNk; added++)
        {
            var (center, height, width) = fit.LargestMiss(c.Model);
            if (!(height > 1e-3)) break;
            var trial = Copy(c.Model);
            var band = new GaussianOscillator(height, width, center, enabled: true);
            foreach (var q in band.Parameters) q.Fit = true;
            trial.Oscillators.Add(band);
            fit.Run(trial, Variables(trial, d), 60);
            if (d.Decimated) all.Run(trial, Variables(trial, d), 20);
            Tidy(trial);
            var (r, k) = all.Score(trial);
            double compared = d.Compared(r, Count(trial));
            bool kept = trial.Oscillators.Contains(band) && TermWorth * compared <= c.Compared;
            c.Trail.Add($"Gaussian tried at {center:F2} eV: {c.Rmse:G4} -> {r:G4}, {(kept ? "added" : "not needed")}");
            if (!kept) break;
            (c.Model, c.Rmse, c.NkMax, c.Parameters, c.Compared) = (trial, r, k, Count(trial), compared);
        }
    }

    /// <summary>
    /// The ways to a simpler set, each with the edit that does it (on a copy): a pole or an oscillator taken out, and
    /// an oscillator whose absorption the data may not see traded for the pole that bends ε₁ the same way with fewer
    /// parameters (a band above the data for a UV pole, a Drude term for the IR pole).
    /// </summary>
    private static List<(string What, Action<OscillatorParameters> Remove)> Removals(OscillatorParameters p, Data d)
    {
        var list = new List<(string, Action<OscillatorParameters>)>();
        var bg = p.Background;
        if (bg.UVAmp.Fit) list.Add(("UV pole", m => PoleOff(m.Background.UVAmp, m.Background.UVEn)));
        if (bg.IRAmp.Fit) list.Add(("IR pole", m => PoleOff(m.Background.IRAmp, null)));
        double mid = 0.5 * (d.Lo + d.Top);
        for (int i = 0; i < p.Oscillators.Count; i++)
        {
            int index = i;
            var osc = p.Oscillators[i];
            list.Add((Describe(osc), m => m.Oscillators.RemoveAt(index)));

            double peak = osc switch
            {
                TaucLorentzOscillator tl => tl.En.Value,
                GaussianOscillator g => g.En.Value,
                LorentzOscillator l => l.En.Value,
                _ => double.NaN,
            };
            if (!bg.UVAmp.Fit && peak > d.Top)
            {
                // the pole that gives the band's ε₁ at the middle of the data
                double en = PoleEnergy(d);
                double amp = Math.Max(0.01, osc.EvaluateEpsilon(mid).de1 * (en * en - mid * mid));
                list.Add((Describe(osc) + ", a UV pole in its place", m =>
                {
                    m.Oscillators.RemoveAt(index);
                    var b = m.Background;
                    (b.UVAmp.Value, b.UVEn.Value) = (amp, en);
                    b.UVAmp.Fit = true;
                }));
            }
            if (osc is DrudeOscillator drude && !bg.IRAmp.Fit)
            {
                // without its broadening a Drude term is the IR pole of amplitude Ep²
                double amp = Math.Min(drude.Ep.Value * drude.Ep.Value, 100);
                list.Add(("Drude term, the IR pole in its place", m =>
                {
                    m.Oscillators.RemoveAt(index);
                    m.Background.IRAmp.Value = amp;
                    m.Background.IRAmp.Fit = true;
                }));
            }
        }
        return list;
    }

    private static void PoleOff(Parameter amp, Parameter en)
    {
        amp.Value = 0;
        amp.Fit = false;
        if (en != null) en.Fit = false;
    }

    private static string Describe(OscillatorBase o) => o switch
    {
        TaucLorentzOscillator tl => $"Tauc-Lorentz (gap {tl.Eg.Value:F2} eV)",
        GaussianOscillator g => $"Gaussian at {g.En.Value:F2} eV",
        LorentzOscillator l => $"Lorentz at {l.En.Value:F2} eV",
        DrudeOscillator => "Drude term",
        _ => o.Label,
    };

    internal static string Describe(OscillatorParameters p)
    {
        var parts = new List<string> { "e-inf" };
        if (p.Background.UVAmp.Fit) parts.Add("UV pole");
        if (p.Background.IRAmp.Fit) parts.Add("IR pole");
        parts.AddRange(p.Oscillators.Select(Describe));
        return string.Join(" + ", parts);
    }

    /// <summary>Free parameters: ε∞, the UV pole's amplitude (its energy is fixed), the IR pole's one, each oscillator's own.</summary>
    internal static int Count(OscillatorParameters p) =>
        1 + (p.Background.UVAmp.Fit ? 1 : 0) + (p.Background.IRAmp.Fit ? 1 : 0) + p.Oscillators.Sum(o => o.Parameters.Count);

    private static OscillatorParameters Copy(OscillatorParameters p) =>
        new(p.Background.Clone(), p.Oscillators.Select(o => o.Clone()).ToList());

    /// <summary>The Fit flags say what is in the model: ε∞, the UV pole's amplitude (always tried: the pole sits at its
    /// fixed energy, and a fit that takes the amplitude to 0 takes the pole out), an IR pole with an amplitude, every
    /// oscillator parameter.</summary>
    private static void Activate(OscillatorParameters p, Data d)
    {
        var bg = p.Background;
        bg.Einf.Fit = true;
        if (bg.Einf.Value < 1) bg.Einf.Value = 1;
        // the network's pole moved to the fixed energy: the amplitude that gives the same ε₁ at the middle of the data
        double pole = PoleEnergy(d), mid = 0.5 * (d.Lo + d.Top), was = bg.UVEn.Value;
        if (bg.UVAmp.Value > 0 && was > mid + 0.05)
            bg.UVAmp.Value = Math.Clamp(bg.UVAmp.Value * (pole * pole - mid * mid) / (was * was - mid * mid), 0, 1000);
        bg.UVEn.Value = pole;
        bg.UVEn.Fit = false;
        if (!(bg.UVAmp.Value > 0)) bg.UVAmp.Value = 1;
        bg.UVAmp.Fit = true;
        bg.IRAmp.Fit = bg.IRAmp.Value > 0;
        foreach (var o in p.Oscillators)
        {
            o.Enabled = true;
            foreach (var q in o.Parameters) q.Fit = true;
        }
    }

    /// <summary>A pole or band the fit took to zero is out of the model.</summary>
    private static void Tidy(OscillatorParameters p)
    {
        var bg = p.Background;
        if (bg.UVAmp.Fit && bg.UVAmp.Value <= 1e-9) PoleOff(bg.UVAmp, bg.UVEn);
        if (bg.IRAmp.Fit && bg.IRAmp.Value <= 1e-9) PoleOff(bg.IRAmp, null);
        p.Oscillators.RemoveAll(o => o switch
        {
            GaussianOscillator g => g.Amp.Value <= 1e-9,
            LorentzOscillator l => l.Amp.Value <= 1e-9,
            _ => false,
        });
    }

    /// <summary>Ready for the editor: every value inside its parameter's limits (a limit moves, never the value).</summary>
    private static void Finish(OscillatorParameters p)
    {
        foreach (var q in p.Background.Parameters.Concat(p.Oscillators.SelectMany(o => o.Parameters)))
        {
            if (q.Value > q.Max) q.Max = 1.5 * q.Value;
            if (q.Value < q.Min) q.Min = q.Value > 0 ? 0.5 * q.Value : q.Value;
        }
    }

    // ------------------------------------------------------------------ the fit

    /// <summary>One fitted quantity: usually a parameter; a Tauc-Lorentz is fitted as gap, En − gap, broadening,
    /// amplitude (the network's own form), so the resonance stays above the gap.</summary>
    private sealed class Var
    {
        public Func<double> Get;
        public Action<double> Set;
        public double Lo, Hi;
    }

    /// <summary>What a fit may move, with its limits: band energies stay near the data (<see cref="Data.Lo"/> to
    /// <see cref="Data.Top"/>), the UV pole above it.</summary>
    private static List<Var> Variables(OscillatorParameters p, Data d)
    {
        var v = new List<Var>();
        void Add(Parameter q, double lo, double hi) => v.Add(new Var { Get = () => q.Value, Set = q.SetValueSilently, Lo = lo, Hi = hi });

        var bg = p.Background;
        // ε∞ at 1 or above, the UV pole's amplitude at 0 or above, its energy fixed (UvPoleEv)
        Add(bg.Einf, 1, 10);
        if (bg.UVAmp.Fit) Add(bg.UVAmp, 0, 1000);
        if (bg.IRAmp.Fit) Add(bg.IRAmp, 0, 100);

        foreach (var o in p.Oscillators)
        {
            switch (o)
            {
                case TaucLorentzOscillator tl:
                    v.Add(new Var
                    {
                        Get = () => tl.Eg.Value,
                        Set = x => { double gapToPeak = tl.En.Value - tl.Eg.Value; tl.Eg.SetValueSilently(x); tl.En.SetValueSilently(x + gapToPeak); },
                        Lo = 0.1, Hi = d.Top + 1.2,
                    });
                    v.Add(new Var { Get = () => tl.En.Value - tl.Eg.Value, Set = x => tl.En.SetValueSilently(tl.Eg.Value + x), Lo = 0.02, Hi = 7 });
                    // under critical damping (Br < 2·En), with the training's margin
                    v.Add(new Var { Get = () => tl.Br.Value, Set = x => tl.Br.SetValueSilently(Math.Min(x, 1.9 * tl.En.Value)), Lo = 0.05, Hi = 15 });
                    Add(tl.Amp, 0.01, 1e4);
                    break;
                case GaussianOscillator g:
                    Add(g.En, Math.Max(0.05, d.Lo - 0.3), d.Top + 0.6);
                    Add(g.Br, 0.04, 5);
                    Add(g.Amp, 0, 1e4);
                    break;
                case LorentzOscillator l:
                    Add(l.En, Math.Max(0.05, d.Lo - 0.5), d.Top + 1.5);
                    Add(l.Br, 0.03, 12);
                    Add(l.Amp, 0, 1000);
                    break;
                case DrudeOscillator dr:
                    Add(dr.Ep, 0.05, 40);
                    Add(dr.Br, 0.002, 20);
                    break;
            }
        }
        return v;
    }

    /// <summary>
    /// Bounded Levenberg-Marquardt on the residuals (ε₁ − ε₁ref, ε₂ − ε₂ref) at a set of points (K. Levenberg, Quart.
    /// Appl. Math. 2, 164 (1944); D. W. Marquardt, J. SIAM 11, 431 (1963)): forward-difference Jacobian, the damping on
    /// the diagonal of JᵀJ, a variable held while it sits on a limit that the step pushes against.
    /// </summary>
    private sealed class Fitter
    {
        private readonly double[] _e, _r1, _r2, _m1, _m2, _d1, _d2;

        public Fitter(double[] e, double[] r1, double[] r2)
        {
            (_e, _r1, _r2) = (e, r1, r2);
            int n = e.Length;
            (_m1, _m2, _d1, _d2) = (new double[n], new double[n], new double[n], new double[n]);
        }

        private void Curve(OscillatorParameters p)
        {
            var bg = p.Background;
            for (int i = 0; i < _e.Length; i++)
            {
                _m1[i] = bg.DeltaEps1(_e[i]);
                _m2[i] = 0;
            }
            foreach (var o in p.Oscillators)
            {
                if (!o.Enabled) continue;
                o.EvaluateEpsilon(_e, _d1, _d2);
                for (int i = 0; i < _e.Length; i++)
                {
                    _m1[i] += _d1[i];
                    _m2[i] += _d2[i];
                }
            }
        }

        /// <summary>The residuals into <paramref name="r"/> (ε₁ then ε₂); returns their sum of squares (∞ when not finite).</summary>
        private double Residuals(OscillatorParameters p, double[] r)
        {
            Curve(p);
            int n = _e.Length;
            double s = 0;
            for (int i = 0; i < n; i++)
            {
                double a = _m1[i] - _r1[i], b = _m2[i] - _r2[i];
                r[i] = a;
                r[n + i] = b;
                s += a * a + b * b;
            }
            return double.IsFinite(s) ? s : double.PositiveInfinity;
        }

        /// <summary>RMSE of (ε₁, ε₂), and the largest difference of n or k at any point, over this fitter's points.</summary>
        public (double Rmse, double Nk) Score(OscillatorParameters p)
        {
            Curve(p);
            int n = _e.Length;
            double s = 0, nk = 0;
            for (int i = 0; i < n; i++)
            {
                double a = _m1[i] - _r1[i], b = _m2[i] - _r2[i];
                s += a * a + b * b;
                var (n1, k1) = Index(_m1[i], _m2[i]);
                var (n0, k0) = Index(_r1[i], _r2[i]);
                nk = Math.Max(nk, Math.Max(Math.Abs(n1 - n0), Math.Abs(k1 - k0)));
            }
            if (!double.IsFinite(s)) return (double.PositiveInfinity, double.PositiveInfinity);
            return (Math.Sqrt(s / (2 * n)), nk);
        }

        /// <summary>Where the model has the least of the reference's absorption: the point of the largest ε₂ shortfall,
        /// its size, and its full width at half that size (0.1 to 1.5 eV).</summary>
        public (double Center, double Height, double Width) LargestMiss(OscillatorParameters p)
        {
            Curve(p);
            int n = _e.Length, at = 0;
            for (int i = 1; i < n; i++)
                if (_r2[i] - _m2[i] > _r2[at] - _m2[at]) at = i;
            double height = _r2[at] - _m2[at];
            if (!(height > 0)) return (_e[at], 0, 0);
            int lo = at, hi = at;
            while (lo > 0 && _r2[lo] - _m2[lo] > 0.5 * height) lo--;
            while (hi < n - 1 && _r2[hi] - _m2[hi] > 0.5 * height) hi++;
            return (_e[at], height, Math.Clamp(_e[hi] - _e[lo], 0.1, 1.5));
        }

        private static (double N, double K) Index(double e1, double e2)
        {
            double mod = Math.Sqrt(e1 * e1 + e2 * e2);
            return (Math.Sqrt(Math.Max(0, (mod + e1) / 2)), Math.Sqrt(Math.Max(0, (mod - e1) / 2)));
        }

        private static void Apply(List<Var> vars, double[] x)
        {
            for (int j = 0; j < x.Length; j++) vars[j].Set(x[j]);
        }

        /// <summary>Fits in place; returns the sum of squared residuals.</summary>
        public double Run(OscillatorParameters p, List<Var> vars, int maxIter)
        {
            int n = vars.Count, m = 2 * _e.Length;
            var x = new double[n];
            for (int j = 0; j < n; j++) x[j] = Math.Clamp(vars[j].Get(), vars[j].Lo, vars[j].Hi);
            Apply(vars, x);
            for (int j = 0; j < n; j++) x[j] = Math.Clamp(vars[j].Get(), vars[j].Lo, vars[j].Hi);

            double[] r = new double[m], rTry = new double[m], jac = new double[m * n];
            double[] a = new double[n * n], g = new double[n], h = new double[n * n], rhs = new double[n], xTry = new double[n];
            var free = new int[n];
            double cost = Residuals(p, r);
            if (n == 0 || !double.IsFinite(cost)) return cost;

            double mu = 1e-3;
            int flat = 0;
            for (int iter = 0; iter < maxIter && cost > 1e-26 * m; iter++)
            {
                for (int j = 0; j < n; j++)
                {
                    double xj = x[j], step = 1e-6 * Math.Max(Math.Abs(xj), 1e-3);
                    if (xj + step > vars[j].Hi) step = -step;
                    x[j] = xj + step;
                    Apply(vars, x);
                    bool finite = double.IsFinite(Residuals(p, rTry));
                    for (int i = 0; i < m; i++) jac[i * n + j] = finite ? (rTry[i] - r[i]) / step : 0;
                    x[j] = xj;
                }
                Apply(vars, x);

                Array.Clear(a);
                Array.Clear(g);
                for (int i = 0; i < m; i++)
                {
                    int row = i * n;
                    double ri = r[i];
                    for (int j = 0; j < n; j++)
                    {
                        double jj = jac[row + j];
                        if (jj == 0) continue;
                        g[j] += jj * ri;
                        for (int k = 0; k <= j; k++) a[j * n + k] += jj * jac[row + k];
                    }
                }
                double top = 0;
                for (int j = 0; j < n; j++) top = Math.Max(top, a[j * n + j]);
                if (!(top > 0)) break;

                int nf = 0;
                for (int j = 0; j < n; j++)
                {
                    bool held = (x[j] <= vars[j].Lo && g[j] > 0) || (x[j] >= vars[j].Hi && g[j] < 0);
                    if (!held) free[nf++] = j;
                }
                if (nf == 0) break;

                bool moved = false;
                double gain = 0;
                for (int tries = 0; tries < 14 && mu < 1e13; tries++, mu *= 5)
                {
                    for (int s = 0; s < nf; s++)
                    {
                        int j = free[s];
                        rhs[s] = -g[j];
                        for (int t = 0; t <= s; t++)
                        {
                            int k = free[t];
                            h[s * nf + t] = j >= k ? a[j * n + k] : a[k * n + j];
                        }
                        h[s * nf + s] += mu * Math.Max(a[j * n + j], 1e-12 * top);
                    }
                    if (!Solve(h, nf, rhs)) continue;
                    Array.Copy(x, xTry, n);
                    for (int s = 0; s < nf; s++)
                    {
                        int j = free[s];
                        xTry[j] = Math.Clamp(x[j] + rhs[s], vars[j].Lo, vars[j].Hi);
                    }
                    Apply(vars, xTry);
                    double c = Residuals(p, rTry);
                    if (!(c < cost)) continue;
                    gain = (cost - c) / cost;
                    cost = c;
                    (r, rTry) = (rTry, r);
                    for (int j = 0; j < n; j++) x[j] = Math.Clamp(vars[j].Get(), vars[j].Lo, vars[j].Hi);
                    mu = Math.Max(mu / 4, 1e-10);
                    moved = true;
                    break;
                }
                if (!moved) break;
                if (gain < 1e-5)
                {
                    if (++flat >= 3) break;
                }
                else flat = 0;
            }
            Apply(vars, x);
            return cost;
        }

        /// <summary>Solves the symmetric positive-definite system (lower triangle given, row-major n × n) by Cholesky
        /// factorisation, in place; the solution comes back in <paramref name="b"/>. False when not positive definite.</summary>
        private static bool Solve(double[] a, int n, double[] b)
        {
            for (int j = 0; j < n; j++)
            {
                double d = a[j * n + j];
                for (int k = 0; k < j; k++) d -= a[j * n + k] * a[j * n + k];
                if (!(d > 0) || !double.IsFinite(d)) return false;
                d = Math.Sqrt(d);
                a[j * n + j] = d;
                for (int i = j + 1; i < n; i++)
                {
                    double s = a[i * n + j];
                    for (int k = 0; k < j; k++) s -= a[i * n + k] * a[j * n + k];
                    a[i * n + j] = s / d;
                }
            }
            for (int i = 0; i < n; i++)
            {
                double s = b[i];
                for (int k = 0; k < i; k++) s -= a[i * n + k] * b[k];
                b[i] = s / a[i * n + i];
            }
            for (int i = n - 1; i >= 0; i--)
            {
                double s = b[i];
                for (int k = i + 1; k < n; k++) s -= a[k * n + i] * b[k];
                b[i] = s / a[i * n + i];
            }
            return true;
        }
    }
}
