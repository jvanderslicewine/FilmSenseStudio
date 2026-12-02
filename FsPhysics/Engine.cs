using System.Collections.Concurrent;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FsPhysics;

/// <summary>
/// FS Studio's forward model for Python (pythonnet). One handle per (recipe class, substrate). A row of inputs is
/// [Thickness, the class's labels (recipe names, TL_on for multiOsc, L2_on for metal), the substrate's nuisances] in physical units
/// (<see cref="InputNames"/> gives the order); a row of outputs is N, C, S, D at the 8 FS-8 LEDs (32 values,
/// N,C,S unit-normalized, D the depolarization), exactly what the app's training generator writes.
/// Arrays are passed as raw addresses (numpy .ctypes.data) of contiguous float64 buffers: no per-element marshalling.
/// Rows run in parallel. <see cref="Jacobian"/> adds d(outputs)/d(inputs) by forward differences for the trainer's
/// physics loss (the C# model is not differentiable).
/// </summary>
public static class Engine
{
    private sealed class Context
    {
        public TrainingRecipeSampler Sampler;
        public TrainingStackSampler Stack;   // a two-layer stack: inputs are its labels (Thickness_top/bot, top_*, bot_*, sub_*)
        public string[] Labels;      // class labels (no Thickness)
        public string[] Nuisances;
        public double[] Wavelengths;
        public List<LedLineshape> Leds;
        public double Angle;
        public LedQuadratureDensity Quadrature;   // this handle's LED convolution (not the process-wide setting)
        public double[] Scale;        // per input: the step scale (range width) for the Jacobian
        public bool[] Constant;       // per input: not differentiable (the *_on switches)
        public (double Lo, double Hi)[] NuisanceRange;
        public int LabelOffset => Stack != null ? 0 : 1;   // a class's row starts with its Thickness
        public int NumInputs => LabelOffset + Labels.Length + Nuisances.Length;
    }

    private static readonly ConcurrentDictionary<int, Context> Contexts = new();
    private static int _next;

    public const int NumOutputs = 32;

    /// <summary>
    /// A handle for one class on one substrate. <paramref name="layersDir"/> is the app's layers library (substrate
    /// and native-oxide files; a missing one throws); <paramref name="ledQuadrature"/> must match the data ("FilmSense",
    /// what the app's training generator always uses, "HighAccuracy", "Average" or "Sparse"), for this handle only;
    /// <paramref name="angle"/> is the angle of incidence (65).
    /// </summary>
    public static int Create(string recipePath, string layersDir, string className, string substrate,
        string ledQuadrature = "FilmSense", double angle = 65.0)
    {
        var quadrature = Enum.Parse<LedQuadratureDensity>(ledQuadrature);
        var recipe = TrainingRecipe.Load(recipePath);
        var files = new Dictionary<string, string>
        {
            ["si"] = Path.Combine("Semiconductors", "Si.txt"),
            ["glass"] = Path.Combine("Dielectrics", "Glass.txt"),
            ["sio2"] = Path.Combine("Dielectrics", "SiO2.txt"),
        };
        var (subMat, subLabel) = TrainingRecipe.LoadLibraryFile(layersDir, files[substrate]);
        var (oxide, _) = TrainingRecipe.LoadLibraryFile(layersDir, files["sio2"]);
        var leds = FsLedDefaults.LedsFor(isFs8: true);
        var wls = leds.Select(l => l.P).ToArray();
        if (recipe.Stacks != null && recipe.Stacks.ContainsKey(className))
            return CreateStack(recipe, layersDir, className, substrate, subMat, subLabel, oxide, leds, wls, angle, quadrature);
        var sampler = new TrainingRecipeSampler(recipe, className, substrate, wls,
            LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate), oxide);

        var labels = sampler.LabelNames.Where(n => n != "Thickness").ToArray();
        var nuis = sampler.NuisanceNames.ToArray();
        var cls = recipe.Classes[className];
        var th = cls.Thickness ?? recipe.Thickness;
        var scale = new List<double> { Math.Max(th.UniHi, th.LogHi) - Math.Min(th.UniLo, th.LogLo) };
        var constant = new List<bool> { false };
        foreach (var l in labels)
        {
            scale.Add(cls.Params.TryGetValue(l, out var r) ? Math.Abs(r.Hi - r.Lo) : 1.0);
            constant.Add(l.EndsWith("_on", StringComparison.Ordinal));
        }
        foreach (var n in nuis)
        {
            scale.Add(recipe.Nuisance.TryGetValue(n, out var r) ? Math.Abs(r.Hi - r.Lo) : 1.0);
            constant.Add(false);
        }

        int h = Interlocked.Increment(ref _next);
        Contexts[h] = new Context
        {
            Sampler = sampler, Labels = labels, Nuisances = nuis, Wavelengths = wls, Leds = leds, Angle = angle,
            Quadrature = quadrature, Scale = scale.ToArray(), Constant = constant.ToArray(),
            NuisanceRange = nuis.Select(n => recipe.Nuisance.TryGetValue(n, out var r)
                ? (Math.Min(r.Lo, r.Hi), Math.Max(r.Lo, r.Hi)) : (0.0, double.MaxValue)).ToArray(),
        };
        return h;
    }

    /// <summary>A two-layer stack (recipe "stacks"): inputs = its labels (Thickness_top, Thickness_bot, top_*, bot_*, and
    /// sub_* for a sampled bulk substrate) then its complexities, all in physical units.</summary>
    private static int CreateStack(TrainingRecipe recipe, string layersDir, string stackName, string substrate,
        IMaterialModel subMat, string subLabel, IMaterialModel oxide, List<LedLineshape> leds, double[] wls, double angle,
        LedQuadratureDensity quadrature)
    {
        var stack = new TrainingStackSampler(recipe, stackName, substrate, wls,
            LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate), oxide, layersDir);
        var labels = stack.LabelNames.ToArray();
        var nuis = stack.NuisanceNames.ToArray();
        var st = recipe.Stacks[stackName];
        var bounds = stack.LabelBounds;
        double ThickScale(RecipeStackLayer l) => l.AsSubstrate ? 1.0 : st.Total != null
            ? Math.Min(l.DMax, Math.Max(st.Total.UniHi, st.Total.LogHi))
            : l.Thickness != null ? Math.Max(l.Thickness.UniHi, l.Thickness.LogHi) : 2000;
        var scale = labels.Select(l => l == "Thickness_top" ? ThickScale(st.Top)
            : l == "Thickness_bot" ? ThickScale(st.Bottom)
            : bounds.TryGetValue(l, out var r) ? Math.Abs(r.Hi - r.Lo) : 1.0).ToList();
        var constant = labels.Select(l => l.EndsWith("_on", StringComparison.Ordinal)).ToList();
        RecipeRange Nr(string n) => st.Nuisance != null && st.Nuisance.TryGetValue(n, out var o) && o != null ? o
            : recipe.Nuisance.TryGetValue(n, out var r) ? r : null;
        foreach (var n in nuis)
        {
            scale.Add(Nr(n) is { } r ? Math.Abs(r.Hi - r.Lo) : 1.0);
            constant.Add(false);
        }
        int h = Interlocked.Increment(ref _next);
        Contexts[h] = new Context
        {
            Stack = stack, Labels = labels, Nuisances = nuis, Wavelengths = wls, Leds = leds, Angle = angle,
            Quadrature = quadrature, Scale = scale.ToArray(), Constant = constant.ToArray(),
            NuisanceRange = nuis.Select(n => Nr(n) is { } r ? (Math.Min(r.Lo, r.Hi), Math.Max(r.Lo, r.Hi)) : (0.0, double.MaxValue)).ToArray(),
        };
        return h;
    }

    /// <summary>The input order of a row: "Thickness,label1,...,nuisance1,..." (a stack: "Thickness_top,Thickness_bot,top_...,bot_...[,sub_...],nuisance1,...").</summary>
    public static string InputNames(int handle)
    {
        var c = Contexts[handle];
        return string.Join(",", (c.Stack != null ? Array.Empty<string>() : new[] { "Thickness" }).Concat(c.Labels).Concat(c.Nuisances));
    }

    public static int NumInputs(int handle) => Contexts[handle].NumInputs;

    /// <summary>
    /// Spectra for <paramref name="n"/> rows: inputs at <paramref name="pIn"/> (n × NumInputs doubles), outputs to
    /// <paramref name="pOut"/> (n × 32 doubles). A row whose model can't be evaluated gets NaN. Returns that count.
    /// </summary>
    public static unsafe int Forward(int handle, long pIn, int n, long pOut)
    {
        var c = Contexts[handle];
        double* input = (double*)pIn, output = (double*)pOut;
        int ni = c.NumInputs, failed = 0;
        Parallel.For(0, n, i =>
        {
            var row = new double[ni];
            for (int j = 0; j < ni; j++) row[j] = input[(long)i * ni + j];
            var spec = Evaluate(c, row);
            if (spec == null) Interlocked.Increment(ref failed);
            for (int k = 0; k < NumOutputs; k++) output[(long)i * NumOutputs + k] = spec?[k] ?? double.NaN;
        });
        return failed;
    }

    /// <summary>
    /// The film's optical constants for <paramref name="n"/> rows (single-class handles only): n at
    /// <paramref name="pOut"/>[i·2W .. +W], k at [+W .. +2W], at the <paramref name="nWl"/> wavelengths (nm) in
    /// <paramref name="pWl"/>. Built exactly as the forward model builds the film. Returns the number of failed rows (NaN).
    /// </summary>
    public static unsafe int FilmNK(int handle, long pIn, int n, long pWl, int nWl, long pOut)
    {
        var c = Contexts[handle];
        if (c.Stack != null) throw new InvalidOperationException("FilmNK: single-class handles only");
        double* input = (double*)pIn, output = (double*)pOut;
        var wls = new double[nWl];
        for (int k = 0; k < nWl; k++) wls[k] = ((double*)pWl)[k];
        int ni = c.NumInputs, failed = 0;
        for (int i = 0; i < n; i++)
        {
            double[] nn = null, kk = null;
            try
            {
                var labels = new Dictionary<string, double>();
                for (int j = 0; j < c.Labels.Length; j++) labels[c.Labels[j]] = input[(long)i * ni + c.LabelOffset + j];
                (nn, kk, _) = c.Sampler.FilmFromLabels(c.Sampler.Sanitize(labels)).CalculateOpticalConstants(wls);
            }
            catch
            {
                failed++;
            }
            for (int k = 0; k < nWl; k++)
            {
                output[(long)i * 2 * nWl + k] = nn?[k] ?? double.NaN;
                output[(long)i * 2 * nWl + nWl + k] = kk?[k] ?? double.NaN;
            }
        }
        return failed;
    }

    /// <summary>
    /// Spectra and their Jacobian: outputs to <paramref name="pOut"/> (n × 32), d(output k)/d(input j) to
    /// <paramref name="pJac"/> (n × NumInputs × 32), by forward differences with step relStep·max(|v|, 1e-2·range)
    /// (non-differentiable inputs such as TL_on get 0). Returns the number of rows that failed (NaN rows, zero Jacobian).
    /// </summary>
    public static unsafe int Jacobian(int handle, long pIn, int n, long pOut, long pJac, double relStep = 1e-4)
    {
        var c = Contexts[handle];
        double* input = (double*)pIn, output = (double*)pOut, jac = (double*)pJac;
        int ni = c.NumInputs, failed = 0;
        Parallel.For(0, n, i =>
        {
            var row = new double[ni];
            for (int j = 0; j < ni; j++) row[j] = input[(long)i * ni + j];
            long jo = (long)i * ni * NumOutputs;
            var y0 = Evaluate(c, row);
            for (int k = 0; k < NumOutputs; k++) output[(long)i * NumOutputs + k] = y0?[k] ?? double.NaN;
            if (y0 == null)
            {
                Interlocked.Increment(ref failed);
                for (long q = 0; q < (long)ni * NumOutputs; q++) jac[jo + q] = 0;
                return;
            }
            for (int j = 0; j < ni; j++)
            {
                if (c.Constant[j])
                {
                    for (int k = 0; k < NumOutputs; k++) jac[jo + (long)j * NumOutputs + k] = 0;
                    continue;
                }
                double v = row[j];
                double step = relStep * Math.Max(Math.Abs(v), 1e-2 * c.Scale[j]);
                row[j] = v + step;
                var y1 = Evaluate(c, row);
                row[j] = v;
                for (int k = 0; k < NumOutputs; k++)
                    jac[jo + (long)j * NumOutputs + k] = y1 == null ? 0 : (y1[k] - y0[k]) / step;
            }
        });
        return failed;
    }

    /// <summary>One row: build the structure from the inputs and run the app's forward model (LED-convolved).</summary>
    private static double[] Evaluate(Context c, double[] row)
    {
        try
        {
            int off = c.LabelOffset;
            var labels = new Dictionary<string, double>();
            for (int j = 0; j < c.Labels.Length; j++) labels[c.Labels[j]] = row[off + j];
            // Each nuisance inside its recipe range (grading is signed: ±8 %).
            var nuis = new Dictionary<string, double>();
            for (int j = 0; j < c.Nuisances.Length; j++)
            {
                double v = row[off + c.Labels.Length + j];
                var (lo, hi) = c.NuisanceRange[j];
                nuis[c.Nuisances[j]] = double.IsFinite(v) ? Math.Clamp(v, lo, hi) : 0.0;
            }
            var model = c.Stack != null ? c.Stack.BuildModel(labels, nuis) : c.Sampler.BuildModel(labels, row[0], nuis);
            model.LedCorrectionEnabled = true;
            var data = new EllipsometryData
            {
                Wavelengths = c.Wavelengths,
                AnglesOfIncidence = new List<double> { c.Angle },
                SelectedAngles = new List<double> { c.Angle },
                LedLineshapes = c.Leds,
            };
            var (_, _, nArr, cArr, sArr, dArr) = new Optimize(data, model, maxIter: 1, ledQuadrature: c.Quadrature, forwardOnly: true)
                .ComputeModel()[c.Angle];
            int w = c.Wavelengths.Length;
            var spec = new double[NumOutputs];
            for (int k = 0; k < w; k++)
            {
                spec[k] = nArr[k];
                spec[w + k] = cArr[k];
                spec[2 * w + k] = sArr[k];
                spec[3 * w + k] = dArr[k];
            }
            return spec.All(double.IsFinite) ? spec : null;
        }
        catch
        {
            return null;
        }
    }
}
