#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.LinearAlgebra.Double;
using MNVector = MathNet.Numerics.LinearAlgebra.Vector<double>;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Fits an optical model to one ellipsometry measurement (Levenberg-Marquardt, see Optimize.Solver.cs) and holds the
/// forward model: 2×2 transfer matrices per wavelength and angle (uniaxial layers, graded slices, backside light,
/// thickness non-uniformity, angle spread), averaged over each LED's spectrum for Film Sense data, reported as N, C, S
/// and depolarization.
/// </summary>
public partial class Optimize
{
    private EllipsometryData data;
    private ModelObject model;
    private readonly bool forwardOnly;
    private int maxIterations;

    // the fitted data: angles, wavelengths (possibly a sub-range) and the measured channels per angle
    private List<double> angles;
    private double[] wavelengths;
    private Dictionary<double, double[]> measPsiByAngle, measDeltaByAngle, measNByAngle, measCByAngle, measSByAngle, measDepolByAngle;

    private List<FitParameter> fitParams;
    private Dictionary<string, FitParameter> allParams;

    // LED spectral averaging: per wavelength the quadrature sub-wavelengths and weights (null: no lineshape), all
    // sub-wavelengths concatenated into one grid so each evaluation computes a layer's dispersion in one call, and
    // each wavelength's offset into that grid (-1: none). Fixed per dataset.
    private List<LedLineshape> ledLineshapes;
    private double[][] quadWls;
    private double[][] quadWeights;
    private double[] ledGrid;
    private int[] ledGridStart;
    private readonly LedQuadratureDensity? ledQuadratureOverride;   // null: the app setting

    // False: the data are a wavelength grid for drawing the model between measured wavelengths of which only some have
    // the model's wavelength shift (the smooth curve), so the shift is left out (ModelWavelengths).
    private readonly bool applyWavelengthShift;

    private bool NCSfit = true;

    // Depolarization as a 4th residual channel (model depolarization from non-uniformity, backside light and LED
    // bandwidth against the measured one).
    private bool includeDepol;

    // Psi-only data (e.g. a Psi/Intensity map): its only real channel is N = cos 2ψ (or ψ itself in Psi/Delta mode);
    // the C/S/Delta/depolarization placeholders must stay out of the residual or they pull the fit toward zeros.
    private readonly bool psiOnly;

    /// <summary>Residual channels per wavelength: N/C/S (3), N/C/S + depolarization (4), Psi/Delta (2), Psi-only (1).</summary>
    private int Comps => psiOnly ? 1 : NCSfit ? (includeDepol ? 4 : 3) : 2;

    // A Mueller matrix measurement fitted element by element (the model's Mueller matrix modeling, on data that carry
    // their matrix): per fitted wavelength the 16 measured elements normalized to m11 (NaN where not measured) and the
    // LED's fold-in (null: none). The residual rows are then the measured elements (m11 left out), wavelength by
    // wavelength: muellerRowW/muellerRowE give each row's wavelength and element (row-major index).
    private bool fitMueller;
    private double[][] measMueller;
    private double[][] muellerFoldIn;
    private int[] muellerRowW, muellerRowE;

    /// <summary>Residual rows per angle.</summary>
    private int RowsPerAngle => fitMueller ? muellerRowW.Length : Comps * wavelengths.Length;

    // The instrument averaged the measurement's two zones (source polarizer at +45° and −45°): only a sample with
    // in-plane anisotropy reads differently without (ReduceToNcs).
    private readonly bool zoneAverage;

    private const int WAVELENGTH_PARALLEL_THRESHOLD = 256;

    public static bool EnableDebugOutput { get; set; } = true;

    /// <summary>Iterations of the most recent <see cref="RunFit"/> (diagnostics).</summary>
    public int LastIterations { get; private set; }

    [Conditional("DEBUG")]
    private static void DebugLog(string message)
    {
        if (EnableDebugOutput) Debug.WriteLine(message);
    }

    /// <param name="useRangeFilter">Fit only the wavelengths inside the data's selected range (and not excluded).</param>
    /// <param name="ledQuadrature">Pins the LED convolution method (the factory wavelength calibration always uses the
    /// FS-1's own); null = the app setting.</param>
    /// <param name="forwardOnly">Only ComputeModel/ComputeMSE will be called: the fit parameters are not collected (the
    /// forward model never reads them, and naming them is most of a construction).</param>
    /// <param name="wavelengthShift">False leaves the model's wavelength shift out: for data that are a wavelength grid
    /// for drawing the model between measured wavelengths of which only some have the shift (the smooth curve).</param>
    public Optimize(EllipsometryData data, ModelObject model, int maxIter = 100, bool useRangeFilter = false,
        LedQuadratureDensity? ledQuadrature = null, bool forwardOnly = false, bool wavelengthShift = true)
    {
        this.data = data;
        this.model = model;
        this.forwardOnly = forwardOnly;
        applyWavelengthShift = wavelengthShift;
        maxIterations = maxIter;
        ledQuadratureOverride = ledQuadrature;
        psiOnly = data?.HasDelta == false;
        includeDepol = !psiOnly && (model?.IncludeDepolarization ?? false);
        angles = data.SelectedAngles.Any() ? data.SelectedAngles : data.AnglesOfIncidence;

        int[] keep = useRangeFilter ? WavelengthsInRange(data) : null;   // null: all of them, arrays shared with data
        wavelengths = keep == null ? data.Wavelengths : Array.ConvertAll(keep, i => data.Wavelengths[i]);
        measPsiByAngle = MeasuredByAngle(data.Psi, keep);
        measDeltaByAngle = MeasuredByAngle(data.Delta, keep);
        measNByAngle = MeasuredByAngle(data.N, keep);
        measCByAngle = MeasuredByAngle(data.C, keep);
        measSByAngle = MeasuredByAngle(data.S, keep);
        measDepolByAngle = MeasuredByAngle(data.Depolarization, keep);
        ledLineshapes = keep != null && data.LedLineshapes != null && data.LedLineshapes.Count == data.Wavelengths.Length
            ? keep.Select(i => data.LedLineshapes[i]).ToList()
            : data.LedLineshapes;
        zoneAverage = data.ZoneAveraged ?? true;
        BuildMuellerTarget(keep);

        BuildLedQuadratureCache();
        CollectParameters();
        ResetLinearSystem(fitParams.Count);
    }

    /// <summary>
    /// Sets up the element-by-element fit (<see cref="fitMueller"/>) when the model asks for Mueller matrix modeling and
    /// the data carry their Mueller matrix measurement: every measured element of every fitted LED, normalized to m11
    /// (15 where the LED was solved for all 16, 11 where the fourth column is not measured), is a residual row.
    /// </summary>
    private void BuildMuellerTarget(int[] keep)
    {
        fitMueller = false;
        var mm = data.Mueller;
        var leds = data.MuellerLeds;
        if (mm == null || leds == null || leds.Length != data.Wavelengths.Length || psiOnly
            || model?.MuellerModeling != true || angles.Count != 1) return;

        int numWvl = wavelengths.Length;
        measMueller = new double[numWvl][];
        muellerFoldIn = new double[numWvl][];
        var rowW = new List<int>();
        var rowE = new List<int>();
        for (int w = 0; w < numWvl; w++)
        {
            var el = new double[16];
            Array.Fill(el, double.NaN);
            measMueller[w] = el;

            int led = leds[keep == null ? w : keep[w]];
            if (led < 0 || led >= mm.Matrix.Length) continue;
            var matrix = mm.Matrix[led];
            double m11 = matrix[0, 0];
            if (!(m11 > 0) || !double.IsFinite(m11)) continue;
            int cols = matrix.GetLength(1);
            if (cols < 4)
            {
                // the fourth column folds a little into the three measured ones (MuellerData.FoldIn)
                var c = mm.FoldInOf(led);
                if (!(double.IsFinite(c[0]) && double.IsFinite(c[1]) && double.IsFinite(c[2]))) continue;
                if (c[0] != 0 || c[1] != 0 || c[2] != 0) muellerFoldIn[w] = c;
            }

            for (int e = 1; e < 16; e++)
            {
                int row = e >> 2, col = e & 3;
                if (col >= cols) continue;
                double v = matrix[row, col] / m11;
                if (!double.IsFinite(v)) continue;
                el[e] = v;
                rowW.Add(w);
                rowE.Add(e);
            }
        }

        if (rowW.Count == 0) return;
        muellerRowW = rowW.ToArray();
        muellerRowE = rowE.ToArray();
        fitMueller = true;
    }


    /// <summary>The fit is to the measured Mueller matrix elements (not to N, C, S).</summary>
    public bool FitsMuellerElements => fitMueller;

    /// <summary>Element <paramref name="e"/> (row-major) of a model matrix normalized to m11 as the measurement shows it
    /// at fitted wavelength <paramref name="w"/>: its own, or at an LED solved for 12 elements with the model's fourth
    /// column folded in as the measurement's solve folds the sample's (<see cref="MuellerData.FoldedElement"/>).</summary>
    private double ModelElement(double[] el, int w, int e)
    {
        var c = muellerFoldIn[w];
        if (c == null) return el[e];
        int row = e >> 2, col = e & 3;   // col < 3: a folded LED has no fourth column measured
        return (el[e] + el[row * 4 + 3] * c[col]) / (el[0] + el[3] * c[0]);
    }

    /// <summary>Measured − model for every residual row of an element-by-element fit (0 where the result carries no
    /// matrix for the angle).</summary>
    private double[] MuellerResiduals(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
    {
        int rows = muellerRowW.Length;
        var r = new double[angles.Count * rows];
        var elements = MuellerElements(calc);
        int o = 0;
        foreach (var angle in angles)
        {
            if (elements != null && elements.TryGetValue(angle, out var el))
                for (int k = 0; k < rows; k++)
                {
                    int w = muellerRowW[k], e = muellerRowE[k];
                    r[o + k] = Sanitize(measMueller[w][e] - ModelElement(el[w], w, e));
                }
            o += rows;
        }
        return r;
    }

    /// <summary>Indices of the wavelengths inside the selected range, or null when the range is unset or keeps every
    /// wavelength (or none).</summary>
    private static int[] WavelengthsInRange(EllipsometryData data)
    {
        var range = data.SelectedRange;
        if (range == null || !(range.MaxWavelength > range.MinWavelength && range.MinWavelength > 0)) return null;
        var inside = new List<int>();
        for (int i = 0; i < data.Wavelengths.Length; i++)
            if (range.Includes(data.Wavelengths[i])) inside.Add(i);
        return inside.Count > 0 && inside.Count < data.Wavelengths.Length ? inside.ToArray() : null;
    }

    /// <summary>One measured channel per fitted angle (zeros where the data lacks it), restricted to
    /// <paramref name="keep"/> when given.</summary>
    private Dictionary<double, double[]> MeasuredByAngle(List<double[]> channel, int[] keep)
    {
        var byAngle = new Dictionary<double, double[]>();
        foreach (var angle in angles)
        {
            int a = data.AnglesOfIncidence.IndexOf(angle);
            if (a == -1) throw new Exception($"Angle {angle} not found.");
            var full = channel?.Count > a ? channel[a] : new double[data.Wavelengths.Length];
            byAngle[angle] = keep == null ? full : Array.ConvertAll(keep, i => full[i]);
        }
        return byAngle;
    }

    /// <summary>
    /// Precomputes the LED quadrature sub-wavelengths once per dataset (they depend only on the
    /// lineshapes, which never change during a fit) and concatenates them into one grid so each
    /// model evaluation can compute every layer's dispersion in a single batched call.
    /// </summary>
    private void BuildLedQuadratureCache()
    {
        quadWls = null;
        quadWeights = null;
        ledGrid = null;
        ledGridStart = null;

        if (ledLineshapes == null || ledLineshapes.Count != wavelengths.Length) return;

        int numWvl = wavelengths.Length;
        quadWls = new double[numWvl][];
        quadWeights = new double[numWvl][];
        ledGridStart = new int[numWvl];
        var grid = new List<double>();

        var density = ledQuadratureOverride ?? Services.AnalysisSettings.Current.LedQuadrature;
        var opticalThickness = density == LedQuadratureDensity.FilmSense ? FilmOpticalThicknesses() : null;
        for (int w = 0; w < numWvl; w++)
        {
            ledGridStart[w] = -1;
            var ls = ledLineshapes[w];
            if (ls == null || ls.W <= 0) continue;

            double ot = opticalThickness?[w] ?? 0.0;
            var (subWls, weights) = ls.GenerateQuadrature(density, ot);
            quadWls[w] = subWls;
            quadWeights[w] = weights;
            ledGridStart[w] = grid.Count;
            grid.AddRange(subWls);
        }

        ledGrid = grid.Count > 0 ? grid.ToArray() : null;
    }

    /// <summary>
    /// FS-1's optical thickness for its adaptive LED node count, at each LED peak: Σ d·Re(n) over the films
    /// (substrate excluded), from the model as it stands when the quadrature is built. The stack is evaluated
    /// through the <see cref="LayerChain"/>, so coupled layers (roughness EMAs) resolve their partners; evaluating
    /// each film on its own threw for every coupled layer at every LED — caught, but each exception cost
    /// milliseconds under the debugger (training generation: ~3 per row, 2–3 minutes per 10k rows). A film whose
    /// n is not finite counts with n = 1.5, as does the whole stack if it can't be evaluated.
    /// </summary>
    private double[] FilmOpticalThicknesses()
    {
        var ots = new double[ledLineshapes.Count];
        if (model?.Layers == null) return ots;
        var peaks = ledLineshapes.Select(ls => ls?.P ?? 550.0).ToArray();
        Complex[][] n = null;
        try { n = LayerChain.For(model, peaks).ComputeAll().N; }
        catch { /* uncomputable stack: every film at n = 1.5 */ }

        for (int l = 0; l < model.Layers.Count; l++)
        {
            var layer = model.Layers[l];
            if (layer.IsSubstrate || layer.Thickness == null) continue;
            double d = Math.Max(0, layer.Thickness.Value);
            for (int w = 0; w < ots.Length; w++)
            {
                double nr = n?[l]?[w].Real ?? double.NaN;
                ots[w] += d * (double.IsFinite(nr) && nr > 0 ? nr : 1.5);
            }
        }
        return ots;
    }

    /// <summary>True when any parameter of the model is coupled to another (Parameter.CoupledTo set).</summary>
    public static bool HasCouplings(ModelObject m)
    {
        if (m == null || !Parameter.AnyCoupled) return false;
        foreach (var fp in CollectAllParamsForModel(m).Values)
            if (!string.IsNullOrEmpty(fp.Ref.CoupledTo)) return true;
        return false;
    }

    /// <summary>Prefix marking a cross-sample coupling reference: "@S{sampleIndex}.{key}" points at
    /// another sample's parameter. Resolved by <see cref="ApplyCouplingsAcrossSamples"/> (OptimizeMSA /
    /// AnalysisSession); the single-model <see cref="ApplyCouplings"/> leaves such refs untouched.</summary>
    public const string CrossSamplePrefix = "@S";

    /// <summary>The coupled parameter's value from its master's value: the coupling expression f(x)
    /// when set (invalid expressions fall back to equality), else the master's value.</summary>
    internal static double ApplyExpression(Parameter p, double masterValue)
        => string.IsNullOrWhiteSpace(p.CouplingExpression) ? masterValue
         : CouplingMath.TryEval(p.CouplingExpression, masterValue, out double v) && double.IsFinite(v) ? v
         : masterValue;

    /// <summary>
    /// Resolves parameter couplings WITHIN one model: every parameter with a
    /// <see cref="Parameter.CoupledTo"/> key takes f(master's value) — resolving chains recursively in
    /// dependency order (cycle-guarded) so chained expressions compose. Called at the top of every
    /// forward-model evaluation, so fitting a master automatically determines its coupled parameters —
    /// including inside the LM Jacobian, which makes the master's derivative correctly include the
    /// coupled parameter's effect. Cross-sample ("@S…") refs are left untouched here (they resolve at
    /// the MSA level, where every sample's model is visible). Cheap no-op without couplings.
    /// </summary>
    public static void ApplyCouplings(ModelObject m)
    {
        if (m == null || m.Layers.Count == 0 || !Parameter.AnyCoupled) return;
        var all = CollectAllParamsForModel(m);

        bool any = false;
        foreach (var fp in all.Values)
            if (!string.IsNullOrEmpty(fp.Ref.CoupledTo)) { any = true; break; }
        if (!any) return;

        var resolving = new HashSet<Parameter>();
        double Resolve(Parameter p)
        {
            if (string.IsNullOrEmpty(p.CoupledTo)
                || p.CoupledTo.StartsWith(CrossSamplePrefix, StringComparison.Ordinal)
                || !resolving.Add(p))
                return p.Value;   // uncoupled root, cross-sample (resolved elsewhere), or cycle

            try
            {
                if (!all.TryGetValue(p.CoupledTo, out var master)) return p.Value;
                double val = ApplyExpression(p, Resolve(master.Ref));
                p.SetValueSilently(val);
                return val;
            }
            finally
            {
                resolving.Remove(p);
            }
        }

        foreach (var fp in all.Values)
            if (!string.IsNullOrEmpty(fp.Ref.CoupledTo))
                Resolve(fp.Ref);
    }

    /// <summary>
    /// Binds each cross-sample COUPLED LAYER (CoupledModel with TargetSampleIndex >= 0) to its target
    /// sample's model, so its optical constants can be computed through that model at evaluation time.
    /// Indices are positions in <paramref name="models"/> (store/fit sample order). An out-of-range
    /// index unbinds (the layer then reports a clear "sample not available" error if evaluated).
    /// </summary>
    public static void BindCrossSampleLayerCouplings(IReadOnlyList<ModelObject> models)
    {
        if (models == null || models.Count == 0) return;
        foreach (var m in models)
        {
            if (m == null) continue;
            foreach (var layer in m.Layers)
            {
                if (layer.Material is not CoupledModel cm || cm.TargetSampleIndex < 0) continue;
                cm.TargetModel = cm.TargetSampleIndex < models.Count ? models[cm.TargetSampleIndex] : null;
            }
        }
    }

    /// <summary>True when any layer of the model is cross-sample coupled (mirrors another sample's layer).</summary>
    public static bool HasCrossSampleLayerCouplings(ModelObject m)
    {
        if (m == null) return false;
        foreach (var layer in m.Layers)
            if (layer.Material is CoupledModel { TargetSampleIndex: >= 0 }) return true;
        return false;
    }

    /// <summary>
    /// Resolves couplings ACROSS a set of sample models (MSA): within-model refs resolve inside each
    /// model as usual, while "@S{i}.{key}" refs pull the master from models[i] — so one sample's
    /// parameter can be driven by another sample's. Indices are positions in <paramref name="models"/>
    /// (the store/fit sample order). Unresolvable refs leave the parameter at its current value.
    /// </summary>
    public static void ApplyCouplingsAcrossSamples(IReadOnlyList<ModelObject> models)
    {
        if (models == null || models.Count == 0) return;

        var maps = new Dictionary<string, FitParameter>[models.Count];
        bool any = false;
        for (int i = 0; i < models.Count; i++)
        {
            if (models[i] == null || models[i].Layers.Count == 0) continue;
            maps[i] = CollectAllParamsForModel(models[i]);
            if (!any)
                foreach (var fp in maps[i].Values)
                    if (!string.IsNullOrEmpty(fp.Ref.CoupledTo)) { any = true; break; }
        }
        if (!any) return;

        var resolving = new HashSet<Parameter>();
        double Resolve(int si, Parameter p)
        {
            if (string.IsNullOrEmpty(p.CoupledTo) || !resolving.Add(p)) return p.Value;
            try
            {
                string key = p.CoupledTo;
                int masterSample = si;
                if (key.StartsWith(CrossSamplePrefix, StringComparison.Ordinal))
                {
                    int dot = key.IndexOf('.');
                    if (dot <= CrossSamplePrefix.Length
                        || !int.TryParse(key.Substring(CrossSamplePrefix.Length, dot - CrossSamplePrefix.Length), out masterSample)
                        || masterSample < 0 || masterSample >= models.Count)
                        return p.Value;
                    key = key.Substring(dot + 1);
                }

                var map = maps[masterSample];
                if (map == null || !map.TryGetValue(key, out var master)) return p.Value;
                double val = ApplyExpression(p, Resolve(masterSample, master.Ref));
                p.SetValueSilently(val);
                return val;
            }
            finally
            {
                resolving.Remove(p);
            }
        }

        for (int si = 0; si < maps.Length; si++)
        {
            if (maps[si] == null) continue;
            foreach (var fp in maps[si].Values)
                if (!string.IsNullOrEmpty(fp.Ref.CoupledTo))
                    Resolve(si, fp.Ref);
        }
    }

    /// <summary>
    /// Grid search for starting values (Film Sense "St Incr"): each fit parameter whose search
    /// Increment &gt; 0 contributes a grid of candidate starts (Min..Max stepped by Increment). The
    /// combination (over all searched parameters) that minimizes the forward MSE becomes the starting
    /// point; LM then refines. Parameters with Increment &lt;= 0 keep their current value (no search).
    /// Bounds always clamp via the FitParameter.Value setter. No-op (skips) when the grid would exceed
    /// the evaluation cap (too fine an increment over too wide a range).
    /// </summary>
    private void GridSearchStartingValues()
    {
        LastSearchedNames = Array.Empty<string>();
        var searched = new List<FitParameter>();
        foreach (var fp in fitParams)
            if (fp.Ref.Increment > 0 && fp.Max > fp.Min) searched.Add(fp);
        if (searched.Count == 0) return;

        // Build one candidate-start axis per searched parameter using the user's EXACT increment: the grid
        // resolution dialed in is what runs (floor((Max-Min)/Increment)+1 points). The limits below are ONLY
        // runaway / out-of-memory backstops set far above any deliberate grid — they do not silently coarsen
        // or skip a normal search (the old 2000-per-parameter / 20000-total caps made every fine increment
        // take the same time and made large multi-parameter grids do nothing). The fit runs on a background
        // thread, so a large but intended search stays responsive.
        const int MaxAxisPoints = 2_000_000;   // ~16 MB per axis; only clamps an absurdly fine single increment
        const long MaxCombos = 2_000_000;      // total-evaluation backstop across all searched parameters

        var axes = new double[searched.Count][];
        for (int i = 0; i < searched.Count; i++)
        {
            var fp = searched[i];
            long raw = (long)Math.Floor((fp.Max - fp.Min) / fp.Ref.Increment) + 1;
            bool clamped = raw > MaxAxisPoints;                 // only when an absurdly fine increment hits the OOM guard
            int n = clamped ? MaxAxisPoints : (int)Math.Max(1, raw);
            // Use the user's EXACT increment normally; only re-space to span the window when the clamp hit.
            double inc = clamped && n > 1 ? (fp.Max - fp.Min) / (n - 1) : fp.Ref.Increment;
            var pts = new double[n];
            for (int j = 0; j < n; j++) pts[j] = Math.Min(fp.Max, fp.Min + j * inc);
            axes[i] = pts;
        }

        long total = 1;
        foreach (var a in axes) total *= a.Length;

        // A multi-parameter product can still explode; coarsen EVERY axis proportionally to fit the backstop
        // so the whole [Min,Max] space is still searched (never silently skipped), just at a slightly coarser
        // grid. Single-parameter searches (the common case) are never touched — n <= MaxCombos.
        if (total > MaxCombos)
        {
            double scale = Math.Pow((double)MaxCombos / total, 1.0 / searched.Count);
            for (int i = 0; i < searched.Count; i++)
            {
                var fp = searched[i];
                int n = Math.Max(2, (int)(axes[i].Length * scale));
                double inc = (fp.Max - fp.Min) / (n - 1);
                var pts = new double[n];
                for (int j = 0; j < n; j++) pts[j] = Math.Min(fp.Max, fp.Min + j * inc);
                axes[i] = pts;
            }

            total = 1;
            foreach (var a in axes) total *= a.Length;
        }

        var idx = new int[searched.Count];
        var bestVals = new double[searched.Count];
        for (int i = 0; i < searched.Count; i++) bestVals[i] = searched[i].Value;
        double bestMse = double.PositiveInfinity;

        LastSearchedNames = searched.Select(p => p.Name).ToArray();
        long nextReport = Environment.TickCount64 + SearchReportMs;
        bool reported = false;

        for (long c = 0; c < total; c++)
        {
            // One model evaluation per combination, so a large search (two million of them is minutes) stops at once.
            cancel.ThrowIfCancellationRequested();
            for (int i = 0; i < searched.Count; i++) searched[i].Value = axes[i][idx[i]];
            double mse = ComputeMSE(ComputeModel(this.model, parallelWavelengths: true));
            if (double.IsFinite(mse) && mse < bestMse)
            {
                bestMse = mse;
                for (int i = 0; i < searched.Count; i++) bestVals[i] = axes[i][idx[i]];
            }

            for (int i = 0; i < searched.Count; i++) // mixed-radix odometer over the grid axes
            {
                if (++idx[i] < axes[i].Length) break;
                idx[i] = 0;
            }

            if (SearchReport != null && Environment.TickCount64 >= nextReport)
            {
                SearchReport(c + 1, total);
                nextReport = Environment.TickCount64 + SearchReportMs;
                reported = true;
            }
        }

        if (reported) SearchReport(total, total);
        for (int i = 0; i < searched.Count; i++) searched[i].Value = bestVals[i];
    }

    private const int SearchReportMs = 250;

    /// <summary>Called during the starting-value search with (combinations tried, combinations in all): first a quarter
    /// of a second into the search, then at most four times a second, and once more when a search that reported has
    /// ended. A search shorter than that reports nothing. For a progress display; it never changes the fit.</summary>
    public Action<long, long> SearchReport { get; set; }

    /// <summary>The fit parameters the most recent starting-value search covered (those with a search increment), named
    /// as in the result dictionary; empty when there was no search.</summary>
    public IReadOnlyList<string> LastSearchedNames { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Per-parameter 90% confidence limits from the most recent <see cref="RunFit"/>, keyed like its
    /// result dictionary. Numerical-Recipes style with the FS-1 conventions: C = (JᵀJ)⁻¹ evaluated
    /// at the solution (no LM damping), error_i = 1.65 · sqrt(C_ii · chi²/(N−M)) with N residual
    /// rows and M fit parameters. As in FS-1 (lmmin.c), a near-perfect fit — residual norm
    /// sqrt(chi²) below <see cref="ErrorBarNormThreshold"/> — uses a TOTAL norm of
    /// <see cref="ErrorBarNormFloor"/> instead, so error bars on noise-free simulated data match
    /// FS-1 rather than collapsing to zero. Empty when the fit had no parameters or the errors could
    /// not be computed.
    /// </summary>
    public IReadOnlyDictionary<string, double> LastFitErrors { get; private set; } =
        new Dictionary<string, double>();

    /// <summary>Gaussian z-value for two-sided 90% coverage (FS-1 reports the same limits).</summary>
    internal const double Confidence90 = 1.65;

    /// <summary>FS-1 (lmmin.c): when the residual norm sqrt(chi²) — summed over ALL rows, not per
    /// point — is below this, the error scaling substitutes <see cref="ErrorBarNormFloor"/>.</summary>
    internal const double ErrorBarNormThreshold = 1e-4;

    /// <summary>FS-1's substitute TOTAL residual norm for a near-perfect fit (chi² = 1e-6).</summary>
    internal const double ErrorBarNormFloor = 1e-3;

    /// <summary>FS-1's error-bar chi²: the actual chi² unless its norm is below
    /// <see cref="ErrorBarNormThreshold"/>, then <see cref="ErrorBarNormFloor"/>². Not a max — a
    /// fit with norm between the two uses its own (smaller) chi², exactly as FS-1 does.</summary>
    internal static double ErrorBarChi2(double chi2) =>
        Math.Sqrt(chi2) < ErrorBarNormThreshold ? ErrorBarNormFloor * ErrorBarNormFloor : chi2;

    /// <summary>
    /// Parameter correlation matrix from the most recent <see cref="RunFit"/>: rho_ij =
    /// C_ij / sqrt(C_ii C_jj) with C = (JᵀJ)⁻¹ at the solution, Names in the same order as the
    /// matrix rows/columns. |rho| near 1 means the two parameters trade against each other and are
    /// not independently determined by the data. Null when unavailable. Run a fit with maxIter 0
    /// to obtain the correlation at the CURRENT parameter values without moving them.
    /// </summary>
    public (string[] Names, double[,] Rho)? LastFitCorrelation { get; private set; }

    /// <summary>
    /// Parameter covariance from the most recent <see cref="RunFit"/>, Names in the matrix's row/column order:
    /// C = (JᵀJ)⁻¹ · chi²/(N−M) at the solution (with FS-1's near-perfect-fit chi² floor, as the error bars), so the
    /// 90 % error bar is 1.65·sqrt(C_ii). Null when unavailable.
    /// </summary>
    public (string[] Names, double[,] Cov)? LastFitCovariance { get; private set; }

    /// <summary>Sum of squared residuals (N, C, S differences, unscaled) at the most recent fit's solution.</summary>
    public double LastFitChi2 { get; private set; } = double.NaN;

    /// <summary>Residual rows (N, C, S × wavelengths × angles in the fit) and degrees of freedom (rows − fit
    /// parameters) of the most recent fit.</summary>
    public int LastFitRows { get; private set; }
    public int LastFitDegreesOfFreedom { get; private set; }

    /// <summary>Why the most recent fit stopped: "converged" (steps and gain became negligible), "no further improvement" (no
    /// step could lower the RMSE: at a minimum), "iteration limit" (stopped early) or "cancelled" (RunFit's token: the
    /// values are those from before the fit).</summary>
    public string LastStopReason { get; private set; } = "";

    /// <summary>Called after each fit iteration with (iteration, RMSE after it, whether the step was accepted); for a
    /// verbose display. Observes only: it never changes the fit.</summary>
    public Action<int, double, bool> IterationReport { get; set; }

    /// <summary>
    /// Per-parameter RMS Jacobian-column magnitude from the most recent <see cref="RunFit"/> —
    /// "data movement per unit parameter move" in residual-channel units (N/C/S) per parameter
    /// unit, keyed like <see cref="LastFitErrors"/>. Multiply by a parameter step and ×1000 to get
    /// the first-order RMSE change that step would cause; near zero means the data cannot see
    /// the parameter at all (the Model Report's sensitivity test). Free by-product of the error
    /// bars (same Jacobian).
    /// </summary>
    public IReadOnlyDictionary<string, double> LastFitSensitivity { get; private set; } =
        new Dictionary<string, double>();

    private Dictionary<string, double> ComputeParameterErrors(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calcFinal)
    {
        var errors = new Dictionary<string, double>(StringComparer.Ordinal);
        LastFitCorrelation = null;
        LastFitCovariance = null;
        LastFitChi2 = double.NaN;
        LastFitRows = 0;
        LastFitDegreesOfFreedom = 0;
        LastFitSensitivity = new Dictionary<string, double>();
        try
        {
            int m = fitParams.Count;
            if (m == 0) return errors;

            var partials = ComputePartialsForwardParallel(calcFinal);   // Jacobian at the solution
            int rows = partials.GetLength(0);
            int dof = rows - m;
            if (dof < 1) return errors;

            // Per-column RMS = the data movement (RMS over all residual rows) per unit change of
            // each parameter — the raw per-parameter sensitivity.
            var sens = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < m; i++)
            {
                double s2 = 0;
                for (int r2 = 0; r2 < rows; r2++) s2 += partials[r2, i] * partials[r2, i];
                sens[fitParams[i].Name] = Math.Sqrt(s2 / rows);
            }

            LastFitSensitivity = sens;

            var r = ResidualVector();
            double chi2 = 0;
            foreach (var v in r) chi2 += v * v;

            var J = Matrix<double>.Build.DenseOfArray(partials);
            var cov = J.TransposeThisAndMultiply(J).PseudoInverse();   // robust to a singular JᵀJ
            // FS-1's near-perfect-fit substitution so simulated data reports the same error bars.
            double scale = ErrorBarChi2(chi2) / dof;
            for (int i = 0; i < m; i++)
            {
                double d = cov[i, i] * scale;
                if (double.IsFinite(d) && d >= 0)
                    errors[fitParams[i].Name] = Confidence90 * Math.Sqrt(d);
            }

            var names = fitParams.Select(p => p.Name).ToArray();
            LastFitCorrelation = (names, CorrelationFromCovariance(cov, m));
            var scaled = new double[m, m];
            for (int i = 0; i < m; i++)
                for (int j = 0; j < m; j++) scaled[i, j] = cov[i, j] * scale;
            LastFitCovariance = (names, scaled);
            LastFitChi2 = chi2;
            LastFitRows = rows;
            LastFitDegreesOfFreedom = dof;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;   // cancelled in the Jacobian: the fit is cancelled (RunFit), not finished without error bars
        }
        catch
        {
            // Uncertainties are diagnostics; never let them fail the fit.
        }

        return errors;
    }

    /// <summary>rho_ij = C_ij / sqrt(C_ii C_jj); degenerate (zero-variance) rows report rho 0 off-diagonal.</summary>
    internal static double[,] CorrelationFromCovariance(Matrix<double> cov, int m)
    {
        var rho = new double[m, m];
        for (int i = 0; i < m; i++)
        {
            for (int j = 0; j < m; j++)
            {
                double den = Math.Sqrt(Math.Max(0, cov[i, i]) * Math.Max(0, cov[j, j]));
                double v = i == j ? 1.0 : den > 0 ? cov[i, j] / den : 0.0;
                rho[i, j] = double.IsFinite(v) ? Math.Clamp(v, -1, 1) : 0.0;
            }
        }
        return rho;
    }

    public Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> ComputeModel()
        => ComputeModel(this.model, parallelWavelengths: true);

    internal bool DoLedCorrection(ModelObject m) =>
        m.LedCorrectionEnabled && ledLineshapes != null && ledLineshapes.Count == wavelengths.Length && quadWls != null;

    /// <summary>The wavelengths one evaluation of the model is computed at (<see cref="ModelWavelengths"/>): one per
    /// fitted data wavelength, each LED's band nodes, all the nodes as one grid, and how far each data wavelength was
    /// moved (null: none was).</summary>
    internal readonly record struct WavelengthSet(double[] Main, double[][] Quad, double[] Grid, double[] Moved);

    /// <summary>
    /// The one place where a data wavelength becomes the wavelength the model is computed at. Without a wavelength shift
    /// (<see cref="ModelObject.WavelengthShiftNm"/> at 0, or left out by the caller) these are the dataset's own
    /// arrays. With one, each data wavelength it applies to (<see cref="ModelObject.WavelengthShiftAppliesTo"/>) is
    /// moved by it, and that LED's band nodes with it (the whole band moves with the LED); the others stay as they are.
    /// </summary>
    private WavelengthSet ModelWavelengths(ModelObject m)
    {
        double shift = applyWavelengthShift ? m.WavelengthShiftNm?.Value ?? 0.0 : 0.0;
        if (shift == 0.0 || !double.IsFinite(shift)) return new WavelengthSet(wavelengths, quadWls, ledGrid, null);

        int numWvl = wavelengths.Length, inData = data.Wavelengths.Length;
        var main = (double[])wavelengths.Clone();
        var quad = (double[][])quadWls?.Clone();
        var grid = (double[])ledGrid?.Clone();
        var moved = new double[numWvl];
        for (int w = 0; w < numWvl; w++)
        {
            if (!m.WavelengthShiftAppliesTo(wavelengths[w], inData)) continue;
            moved[w] = shift;
            main[w] += shift;
            if (quad?[w] is not { } nodes) continue;
            var band = new double[nodes.Length];
            for (int q = 0; q < nodes.Length; q++) band[q] = nodes[q] + shift;
            quad[w] = band;
            Array.Copy(band, 0, grid, ledGridStart[w], band.Length);
        }
        return new WavelengthSet(main, quad, grid, moved);
    }

    /// <summary>
    /// Backside films are computed AFTER the front stack in every optical-constant array, so front
    /// indices (couplings, EMA constituents, the Jacobian layer cache) are unaffected: combined
    /// index i maps to Layers[i] for i &lt; Layers.Count, else BacksideLayers[i - Layers.Count].
    /// </summary>
    internal static int TotalLayerCount(ModelObject m) => m.Layers.Count + (m.BacksideLayers?.Count ?? 0);

    internal static LayerModel LayerAt(ModelObject m, int i)
        => i < m.Layers.Count ? m.Layers[i] : m.BacksideLayers[i - m.Layers.Count];

    /// <summary>
    /// Computes every layer's complex optical constants on the measurement grid (and, when LED correction
    /// is active, the LED-quadrature grid), both as <paramref name="at"/> gives them for this evaluation
    /// (<see cref="ModelWavelengths"/>), reusing the cached arrays for layers below
    /// <paramref name="recomputeFrom"/>. Each layer's dispersion may read any other layer's constants through the
    /// shared <see cref="LayerChain"/> (which computes them first). Reusing the cache below the perturbed layer is
    /// exact only when no layer reads a later one: callers pass 0 otherwise (<see cref="HasForwardLayerReferences"/>).
    /// </summary>
    internal (Complex[][] n, Complex[][] ne, Complex[][] nQuad, Complex[][] neQuad) ComputeLayerConstants(
        ModelObject m, WavelengthSet at, bool doLedCorrection,
        Complex[][] cachedN, Complex[][] cachedNe, Complex[][] cachedNQuad, Complex[][] cachedNeQuad, int recomputeFrom)
    {
        int reusable = Math.Min(recomputeFrom, TotalLayerCount(m));
        LayerChain Evaluate(double[] grid, Complex[][] knownN, Complex[][] knownNe)
        {
            var chain = LayerChain.For(m, grid);
            if (knownN != null)
                for (int l = 0; l < reusable; l++) chain.Use(l, knownN[l], knownNe?[l]);
            return chain.ComputeAll();
        }

        var main = Evaluate(at.Main, cachedN, cachedNe);
        // LED averaging: every layer's dispersion over the whole concatenated sub-wavelength grid in one call per layer
        // (one call per sub-wavelength dominated the fit time)
        var led = doLedCorrection && at.Grid != null ? Evaluate(at.Grid, cachedNQuad, cachedNeQuad) : null;
        return (main.N, main.Ne, led?.N, led?.Ne);
    }

    /// <summary>
    /// True when a layer's optical constants read a layer computed after it in stack order (a layer coupled to one
    /// above it, or a front layer coupled to a backside film). The Jacobian's reuse of the constants below a perturbed
    /// layer assumes no such reference, so callers recompute every layer when this is true. A model whose constants
    /// can't be computed here counts as true (recompute everything).
    /// </summary>
    internal static bool HasForwardLayerReferences(ModelObject m)
    {
        if (m?.Layers == null) return false;
        try
        {
            var chain = LayerChain.For(m, new[] { 550.0 }).ComputeAll();
            return chain.HasForwardReferences;
        }
        catch
        {
            return true;
        }
    }

    public Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> ComputeModel(
        ModelObject m, bool parallelWavelengths)
        => ComputeModel(m, parallelWavelengths, null, null, null, null, 0);

    /// <summary>
    /// Forward model with optional reuse of cached per-layer optical constants. The Jacobian perturbs one
    /// parameter at a time, which changes at most ONE layer's dispersion (or none, for a thickness): when no
    /// layer's optical constants read a later layer (<see cref="HasForwardLayerReferences"/>; callers pass 0
    /// otherwise), layers below <paramref name="recomputeFrom"/> are unchanged and
    /// their cached <paramref name="cachedN"/>/<paramref name="cachedNQuad"/> are reused - only the
    /// perturbed layer and any later layers are recomputed. With <paramref name="cachedN"/> null (the
    /// public path) every layer is computed. This avoids recomputing every layer's dispersion - including
    /// the expensive LED-quadrature grid - for every Jacobian column.
    /// </summary>
    internal Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> ComputeModel(
        ModelObject m, bool parallelWavelengths,
        Complex[][] cachedN, Complex[][] cachedNe, Complex[][] cachedNQuad, Complex[][] cachedNeQuad, int recomputeFrom)
    {
        ApplyCouplings(m);   // coupled params take their master's value before every evaluation

        int numWvl = wavelengths.Length;
        int noOfLayers = m.Layers.Count;
        int totalLayers = TotalLayerCount(m);   // + backside films (appended after the front stack)

        bool doParallelW = parallelWavelengths && numWvl >= WAVELENGTH_PARALLEL_THRESHOLD;

        bool doLedCorrection = DoLedCorrection(m);

        bool doBackside = m.IncludeBacksideReflection;

        // Transmission ellipsometry (the model's backside-reflection option): Psi/Delta of the beam leaving the back
        // of the sample (tp/ts), from the same coherency sums as reflection.
        bool transmission = m.IsTransmissionEllipsometry;

        // Thickness non-uniformity: incoherent 9-point Gaussian average over film thickness.
        bool doTnu = m.ThicknessNonUniformityEnabled && (m.NonUniformityPercent?.Value ?? 0) > 1e-9;
        double[] tnuScales = null, tnuWeights = null;
        if (doTnu)
            (tnuScales, tnuWeights) = BuildNonUniformityQuadrature(m.NonUniformityPercent.Value);

        // Angle spread: incoherent 9-point Gaussian average over the angle of incidence.
        bool doAngleSpread = m.AngleSpreadEnabled && (m.AngleSpreadDeg?.Value ?? 0) > 1e-9;
        double[] spreadOffsets = null, spreadWeights = null;
        if (doAngleSpread)
            (spreadOffsets, spreadWeights) = BuildAngleSpreadQuadrature(m.AngleSpreadDeg.Value);

        // Delta offset: wavelength-dependent correction added to the model Delta (degrees), rotating C/S.
        // δΔ(λ) = A·(λref/λ) + B·(λref/λ)², λ in nm — a retardance-error term (window birefringence, etc.).
        double dOffA = m.DeltaOffsetEnabled ? (m.DeltaOffset1?.Value ?? 0.0) : 0.0;
        double dOffB = m.DeltaOffsetEnabled ? (m.DeltaOffset2?.Value ?? 0.0) : 0.0;
        bool doDeltaOffset = Math.Abs(dOffA) > 1e-12 || Math.Abs(dOffB) > 1e-12;

        // the wavelengths this evaluation is computed at: the data's, moved by the model's wavelength shift where it applies
        var at = ModelWavelengths(m);

        var (n, nExtraordinary, nQuad, neQuad) =
            ComputeLayerConstants(m, at, doLedCorrection, cachedN, cachedNe, cachedNQuad, cachedNeQuad, recomputeFrom);

        // The 4×4 model (Optimize.FullMatrix.cs): for a layer with in-plane anisotropy, for Mueller matrix modeling, and
        // always when this fit is to the measured Mueller matrix elements (their model values come from it). Also for
        // an LED's band over a thick substrate with an extraordinary index when light that crosses it is collected:
        // the phase between its two waves can turn faster across the band than the quadrature nodes follow, which
        // only the 4×4 model's band treatment allows for (while it turns slowly both models give the same numbers).
        bool bandOverPlate = doLedCorrection && doBackside && noOfLayers > 0 && m.Layers[0].IsSubstrate
            && nExtraordinary[0] != null;
        FullMatrixSetup full = fitMueller || m.MuellerModeling || bandOverPlate || NeedsFullMatrix(m)
            ? BuildFullMatrixSetup(m, at, n, nExtraordinary, nQuad, neQuad) : null;
        var muellerResult = full != null ? new MuellerResult(angles.Count) : null;
        var modelDataByAngle = muellerResult
            ?? new Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)>(angles.Count);

        foreach (var currentAngle in angles)
        {
            var psi = new double[numWvl];
            var delta = new double[numWvl];
            var Nmod = new double[numWvl];
            var Cmod = new double[numWvl];
            var Smod = new double[numWvl];
            var Dmod = new double[numWvl];
            var elements = full != null ? new double[numWvl][] : null;

            double thetaL = AmbientAngle(m, currentAngle);
            double sinThetaL = Math.Sin(thetaL);
            Complex cosAmbient = new Complex(Math.Cos(thetaL), 0);

            // Per-offset ambient angles for the angle-spread average.
            int spreadCount = doAngleSpread ? spreadOffsets.Length : 1;
            var spreadSin = new double[spreadCount];
            var spreadCos = new Complex[spreadCount];
            if (doAngleSpread)
            {
                for (int j = 0; j < spreadCount; j++)
                {
                    double th = thetaL + spreadOffsets[j] * DegToRad;
                    spreadSin[j] = Math.Sin(th);
                    spreadCos[j] = new Complex(Math.Cos(th), 0);
                }
            }
            else
            {
                spreadSin[0] = sinThetaL;
                spreadCos[0] = cosAmbient;
            }

            // Reflected or transmitted coherency (pp, ss, p·s*) at one angle.
            void Coherency(Complex cosA, double sinA, double wvlQ, Complex[] lN, Complex[] lNe,
                out double pp, out double ss, out Complex ps, double thicknessScale = 1.0)
            {
                if (transmission)
                    ComputeTransmissionCoherency(m, noOfLayers, cosA, sinA, wvlQ, lN, lNe, out pp, out ss, out ps, thicknessScale);
                else
                    ComputeCoherency(m, noOfLayers, cosA, sinA, wvlQ, lN, lNe, doBackside, out pp, out ss, out ps, thicknessScale);
            }

            // Coherency including backside, thickness non-uniformity, and/or angle-spread averaging.
            void CoherencyAveraged(double wvlQ, Complex[] lN, Complex[] lNe,
                out double rppOut, out double rssOut, out Complex rpsOut)
            {
                if (!doTnu && !doAngleSpread)
                {
                    Coherency(cosAmbient, sinThetaL, wvlQ, lN, lNe, out rppOut, out rssOut, out rpsOut);
                    return;
                }

                rppOut = rssOut = 0;
                rpsOut = Complex.Zero;
                for (int j = 0; j < spreadCount; j++)
                {
                    double wj = doAngleSpread ? spreadWeights[j] : 1.0;
                    if (!doTnu)
                    {
                        Coherency(spreadCos[j], spreadSin[j], wvlQ, lN, lNe, out double a0, out double b0, out Complex c0);
                        rppOut += wj * a0;
                        rssOut += wj * b0;
                        rpsOut += wj * c0;
                        continue;
                    }

                    for (int k = 0; k < tnuScales.Length; k++)
                    {
                        Coherency(spreadCos[j], spreadSin[j], wvlQ, lN, lNe, out double a, out double b, out Complex c, tnuScales[k]);
                        double wjk = wj * tnuWeights[k];
                        rppOut += wjk * a;
                        rssOut += wjk * b;
                        rpsOut += wjk * c;
                    }
                }
            }

            void Work(int w)
            {
                double wvl = at.Main[w];

                if (!doLedCorrection || ledLineshapes[w].W <= 0)
                {
                    Complex[] layerN = new Complex[totalLayers];
                    Complex[] layerNe = new Complex[totalLayers];
                    for (int l = 0; l < totalLayers; l++)
                    {
                        layerN[l] = n[l][w];
                        layerNe[l] = nExtraordinary[l] != null ? nExtraordinary[l][w] : Complex.Zero;
                    }

                    if (!transmission && !doBackside && !doTnu && !doAngleSpread)
                    {
                        ComputeRpRs(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, out Complex Rp, out Complex Rs);
                        NcsFromAmplitudes(Rp, Rs, out Nmod[w], out Cmod[w], out Smod[w]);
                    }
                    else
                    {
                        CoherencyAveraged(wvl, layerN, layerNe, out double rpp, out double rss, out Complex rps);
                        double m11 = rpp + rss;
                        if (m11 > 0 && double.IsFinite(m11))
                        {
                            Nmod[w] = (rss - rpp) / m11;
                            Cmod[w] = 2.0 * rps.Real / m11;
                            Smod[w] = 2.0 * rps.Imaginary / m11;
                        }
                    }
                }
                else
                {
                    var subWls = at.Quad[w];
                    var weights = quadWeights[w];
                    int gridOffset = ledGridStart[w];

                    double sumM11 = 0;
                    double sumNunorm = 0, sumCunorm = 0, sumSunorm = 0;

                    Complex[] subN = new Complex[totalLayers];
                    Complex[] subNe = new Complex[totalLayers];

                    for (int q = 0; q < subWls.Length; q++)
                    {
                        if (Math.Abs(weights[q]) < 1e-12) continue;   // FilmSense weights can be slightly negative

                        int g = gridOffset + q;
                        for (int l = 0; l < totalLayers; l++)
                        {
                            subN[l] = nQuad[l][g];
                            subNe[l] = neQuad[l] != null ? neQuad[l][g] : Complex.Zero;
                        }

                        CoherencyAveraged(subWls[q], subN, subNe,
                            out double rpMag2, out double rsMag2, out Complex rpRsConj);

                        if (!double.IsFinite(rpMag2) || !double.IsFinite(rsMag2))
                            continue;

                        double m11 = rpMag2 + rsMag2;
                        double nUn = rsMag2 - rpMag2;
                        double cUn = 2.0 * rpRsConj.Real;
                        double sUn = 2.0 * rpRsConj.Imaginary;

                        sumM11 += m11 * weights[q];
                        sumNunorm += nUn * weights[q];
                        sumCunorm += cUn * weights[q];
                        sumSunorm += sUn * weights[q];
                    }

                    if (sumM11 > 0)
                    {
                        Nmod[w] = sumNunorm / sumM11;
                        Cmod[w] = sumCunorm / sumM11;
                        Smod[w] = sumSunorm / sumM11;
                    }
                }

                // N/C/S are reported as normalized direction cosines (matching measured FS data,
                // where degree-of-polarization is stored separately). Any magnitude deficit from
                // incoherent averaging (non-uniformity / backside / LED bandwidth) is the model
                // depolarization. A fully coherent stack gives magnitude 1 and zero depolarization.
                double mag = Math.Sqrt(Nmod[w] * Nmod[w] + Cmod[w] * Cmod[w] + Smod[w] * Smod[w]);
                Dmod[w] = Math.Clamp(1.0 - mag, 0.0, 1.0);
                if (mag > 1e-12)
                {
                    Nmod[w] /= mag;
                    Cmod[w] /= mag;
                    Smod[w] /= mag;
                }

                // Delta offset: rotate (C, S) by δΔ(λ) = A·(λref/λ) + B·(λref/λ)² degrees. N is unchanged
                // (it carries no Delta); the sin2Psi magnitude √(C²+S²) is preserved, only the phase turns.
                if (doDeltaOffset)
                {
                    double r = ModelObject.DeltaOffsetRefNm / wvl;
                    double dOffRad = (dOffA * r + dOffB * r * r) * DegToRad;
                    double sin2psi = Math.Sqrt(Cmod[w] * Cmod[w] + Smod[w] * Smod[w]);
                    double dRad = Math.Atan2(Smod[w], Cmod[w]) + dOffRad;
                    Cmod[w] = sin2psi * Math.Cos(dRad);
                    Smod[w] = sin2psi * Math.Sin(dRad);
                }

                (psi[w], delta[w]) = PsiDeltaDegrees(Nmod[w], Cmod[w], Smod[w]);
            }

            // The same wavelength through the 4×4 model: the sample's Mueller matrix, averaged as the 2×2 sums are
            // (LED spectrum, angle spread, thickness non-uniformity, backside light), then N, C, S and depolarization as
            // the instrument reduces a measurement of that sample.
            void WorkFull(int w, FullMatrixWork wk)
            {
                double wvl = at.Main[w];
                var f = wk.F;
                Array.Clear(f);

                // one wavelength (LED quadrature node q, or the wavelength itself: q < 0) with its weight; left out
                // where the stack can't be solved, as the 2×2 path leaves out a node that isn't finite
                void AddNode(double wvlQ, int q, double weight)
                {
                    var node = wk.Node;
                    Array.Clear(node);
                    int scales = doTnu ? tnuScales.Length : 1;
                    for (int j = 0; j < spreadCount; j++)
                    {
                        // the node's weight, unless the band's shares for this angle hold it already
                        double[] share = q >= 0 && wk.Band.On[j] ? wk.Band.Share[j] : null;
                        double wj = (doAngleSpread ? spreadWeights[j] : 1.0) * (share == null ? weight : 1.0);
                        for (int k = 0; k < scales; k++)
                        {
                            if (!AddFullMatrixCoherency(m, full, wk, noOfLayers, spreadSin[j], wvlQ, wk.LayerN, wk.LayerNe, wk.LayerNy,
                                    transmission, doBackside, doTnu ? tnuScales[k] : 1.0, share, q * (PhaseGrid * PhaseGrid), node,
                                    doTnu ? wj * tnuWeights[k] : wj))
                                return;
                        }
                    }

                    for (int i = 0; i < 16; i++)
                        if (!double.IsFinite(node[i].Real) || !double.IsFinite(node[i].Imaginary)) return;
                    for (int i = 0; i < 16; i++) f[i] += node[i];
                }

                if (!doLedCorrection || ledLineshapes[w].W <= 0)
                {
                    for (int l = 0; l < totalLayers; l++)
                    {
                        wk.LayerN[l] = n[l][w];
                        wk.LayerNe[l] = nExtraordinary[l] != null ? nExtraordinary[l][w] : Complex.Zero;
                        wk.LayerNy[l] = full.Ny[l] != null ? full.Ny[l][w] : Complex.Zero;
                    }

                    AddNode(wvl, -1, 1.0);
                }
                else
                {
                    var subWls = at.Quad[w];
                    var weights = quadWeights[w];
                    int gridOffset = ledGridStart[w];

                    // A thick anisotropic substrate's phases can turn too fast across the band for the nodes to
                    // follow: each node's part of the average then comes as shares of the plate at turned phases
                    // (per angle of the spread; the substrate is layer 0).
                    bool banded = false;
                    wk.Band.Angles(spreadCount);
                    for (int j = 0; j < spreadCount; j++)
                        banded |= wk.Band.On[j] = BuildBandShares(m, full, wk, spreadSin[j], subWls, weights, ledLineshapes[w],
                            at.Moved?[w] ?? 0.0, nQuad[0], neQuad[0], full.NyQuad[0], gridOffset, transmission, doBackside,
                            ref wk.Band.Share[j]);

                    for (int q = 0; q < subWls.Length; q++)
                    {
                        // FilmSense weights can be slightly negative; a node without weight still has shares
                        if (!banded && Math.Abs(weights[q]) < 1e-12) continue;

                        int g = gridOffset + q;
                        for (int l = 0; l < totalLayers; l++)
                        {
                            wk.LayerN[l] = nQuad[l][g];
                            wk.LayerNe[l] = neQuad[l] != null ? neQuad[l][g] : Complex.Zero;
                            wk.LayerNy[l] = full.NyQuad[l] != null ? full.NyQuad[l][g] : Complex.Zero;
                        }

                        AddNode(subWls[q], q, weights[q]);
                    }
                }

                var mu = new double[16];
                Berreman.ToMueller(f, mu);
                double m11 = mu[0];
                if (m11 > 0 && double.IsFinite(m11))
                {
                    for (int i = 0; i < 16; i++) mu[i] /= m11;

                    // Delta offset: a retardance δΔ between p and s after the sample, which turns Mueller rows 3 and 4
                    // into each other (for an isotropic sample exactly the 2×2 path's rotation of C and S).
                    if (doDeltaOffset)
                    {
                        double r = ModelObject.DeltaOffsetRefNm / wvl;
                        (double sn, double cs) = Math.SinCos((dOffA * r + dOffB * r * r) * DegToRad);
                        for (int c = 0; c < 4; c++)
                        {
                            double row3 = mu[8 + c], row4 = mu[12 + c];
                            mu[8 + c] = cs * row3 + sn * row4;
                            mu[12 + c] = cs * row4 - sn * row3;
                        }
                    }

                    ReduceToNcs(mu, zoneAverage, out Nmod[w], out Cmod[w], out Smod[w], out Dmod[w]);
                }
                else
                {
                    // nothing could be computed: N = C = S = 0 and full depolarization, as the 2×2 path reports it
                    Array.Clear(mu);
                    mu[0] = 1.0;
                    Dmod[w] = 1.0;
                }

                elements[w] = mu;
                (psi[w], delta[w]) = PsiDeltaDegrees(Nmod[w], Cmod[w], Smod[w]);
            }

            if (full != null)
            {
                // each wavelength costs far more here than in the 2×2 path: worth splitting from a few wavelengths on
                if (parallelWavelengths && numWvl >= 4)
                    Parallel.For(0, numWvl, () => new FullMatrixWork(full.MaxSlabs, totalLayers),
                        (w, _, wk) => { WorkFull(w, wk); return wk; }, _ => { });
                else
                {
                    var wk = new FullMatrixWork(full.MaxSlabs, totalLayers);
                    for (int w = 0; w < numWvl; w++) WorkFull(w, wk);
                }

                muellerResult.Elements[currentAngle] = elements;
            }
            else if (!doParallelW)
                for (int w = 0; w < numWvl; w++) Work(w);
            else
                Parallel.For(0, numWvl, Work);

            modelDataByAngle[currentAngle] = (psi, delta, Nmod, Cmod, Smod, Dmod);
        }

        return modelDataByAngle;
    }

    /// <summary>
    /// 9-point Gaussian quadrature for thickness non-uniformity: multiplicative film-thickness
    /// scale factors sampled at equal steps over +-2.5 sigma with normalized Gaussian weights.
    /// The percent value is the FWHM of the thickness distribution relative to nominal.
    /// </summary>
    internal static (double[] scales, double[] weights) BuildNonUniformityQuadrature(double percent)
    {
        const int Points = 9;
        const double SpanSigmas = 2.5;

        double sigma = Math.Max(0.0, percent) / 100.0 / 2.354820045; // FWHM -> sigma (fractional)
        var scales = new double[Points];
        var weights = new double[Points];

        double sum = 0;
        for (int k = 0; k < Points; k++)
        {
            double x = (2.0 * k / (Points - 1) - 1.0) * SpanSigmas; // -2.5 .. +2.5 sigma
            scales[k] = Math.Max(0.0, 1.0 + x * sigma);
            weights[k] = Math.Exp(-0.5 * x * x);
            sum += weights[k];
        }

        for (int k = 0; k < Points; k++)
            weights[k] /= sum;

        return (scales, weights);
    }

    /// <summary>
    /// 9-point Gaussian quadrature for angle spread (angular divergence of the probe beam):
    /// additive angle-of-incidence offsets in degrees sampled at equal steps over +-2.5 sigma
    /// with normalized Gaussian weights. The value is the FWHM of the angle distribution in degrees.
    /// </summary>
    internal static (double[] offsetsDeg, double[] weights) BuildAngleSpreadQuadrature(double fwhmDeg)
    {
        const int Points = 9;
        const double SpanSigmas = 2.5;

        double sigma = Math.Max(0.0, fwhmDeg) / 2.354820045; // FWHM -> sigma (degrees)
        var offsets = new double[Points];
        var weights = new double[Points];

        double sum = 0;
        for (int k = 0; k < Points; k++)
        {
            double x = (2.0 * k / (Points - 1) - 1.0) * SpanSigmas; // -2.5 .. +2.5 sigma
            offsets[k] = x * sigma;
            weights[k] = Math.Exp(-0.5 * x * x);
            sum += weights[k];
        }

        for (int k = 0; k < Points; k++)
            weights[k] /= sum;

        return (offsets, weights);
    }

    /// <summary>
    /// Transfer-matrix core: computes complex stack reflection amplitudes Rp, Rs at one wavelength
    /// for a given layer stack. Shared by the ellipsometry (N/C/S) and reflectance forward models.
    /// </summary>
    internal static void ComputeRpRs(ModelObject m, int noOfLayers, Complex cosAmbient, double sinThetaL, double wvl,
        Complex[] layerN, Complex[] layerNe, out Complex Rp, out Complex Rs)
    {
        ComputeSystemMatrices(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, out Mat2 Sp, out Mat2 Ss);
        Rp = Reflection(Sp);
        Rs = Reflection(Ss);
    }

    /// <summary>
    /// Builds the full 2x2 system (scattering) matrices for the stack, relating the ambient field
    /// amplitudes to those just inside the substrate. Besides the front reflection r = S10/S00,
    /// they also yield t = 1/S00 (forward transmission into the substrate), r' = -S01/S00
    /// (reflection of the stack for light incident from inside the substrate) and
    /// t' = det(S)/S00 (reverse transmission), which are needed for backside reflections.
    /// </summary>
    private static void ComputeSystemMatrices(ModelObject m, int noOfLayers, Complex cosAmbient, double sinThetaL,
        double wvl, Complex[] layerN, Complex[] layerNe, out Mat2 SpOut, out Mat2 SsOut,
        double thicknessScale = 1.0)
    {
        Complex sinThetaLSq = new Complex(sinThetaL * sinThetaL, 0);

        // Roughness-inclusive thickness accounting (app setting, default on): the fitted film thickness
        // includes half the roughness layer, so the slab directly below the EMA contributes
        // (Thickness − Roughness/2).
        int stealBelow = -1;
        double stealHalf = 0.0;
        if (m.RoughnessStealingEnabled ?? Services.AnalysisSettings.Current.RoughnessStealing)
        {
            for (int l = noOfLayers - 1; l >= 0; l--)
            {
                if (m.Layers[l].Material is EMAModel { IsRoughness: true })
                {
                    stealBelow = l - 1;
                    stealHalf = 0.5 * m.Layers[l].Thickness.Value;
                    break;
                }
            }
        }

        Mat2 Sp = Mat2.Identity, Ss = Mat2.Identity;

        // State of the medium above the current (sub-)layer, starting at the ambient. Carrying
        // this explicitly (instead of indexing layer i+1) lets a graded layer expand into several
        // slices with different indices.
        Complex nUp = Complex.One;
        Complex cosUpS = cosAmbient;
        Complex cosUpP = cosAmbient;

        for (int i = noOfLayers - 1; i >= 0; i--)
        {
            bool isSubstrate = m.Layers[i].IsSubstrate;
            Complex baseN = layerN[i];
            Complex baseNe = layerNe != null ? layerNe[i] : Complex.Zero;
            bool hasNe = baseNe != Complex.Zero;

            // Graded layer: split into equal slices whose index varies with depth (linear scale
            // or a Bruggeman host+void mix, per the wrapper's GradeType).
            GradedModel graded = isSubstrate ? null : m.Layers[i].Material as GradedModel;
            int slices = graded?.SliceCount ?? 1;
            // thicknessScale models spot thickness non-uniformity (all films scale together).
            double dLayer = m.Layers[i].Thickness.Value;
            if (i == stealBelow) dLayer = Math.Max(0.0, dLayer - stealHalf);
            double sliceThickness = isSubstrate ? 0.0 : dLayer * thicknessScale / slices;

            for (int j = 0; j < slices; j++)
            {
                Complex no_i = graded != null ? graded.SliceIndex(baseN, j, slices) : baseN;
                Complex cosiS = Complex.Sqrt(Complex.One - sinThetaLSq / (no_i * no_i));

                Complex cosiP;
                if (hasNe)
                {
                    // Uniaxial, optic axis along surface normal (z). The extraordinary (TM/p)
                    // wave's z-wavevector is q_e/k0 = n_o*sqrt(1 - xi^2/n_e^2), so cos(theta_p)
                    // uses n_e^2.
                    Complex ne_i = graded != null ? graded.SliceIndex(baseNe, j, slices) : baseNe;
                    cosiP = Complex.Sqrt(Complex.One - sinThetaLSq / (ne_i * ne_i));
                }
                else
                {
                    cosiP = cosiS;
                }

                // Interface matrix I = (1/t)*[[1, r],[r, 1]] computed directly as u = 1/t, v = r/t —
                // both share the denominator 2*n*cos, so each polarization costs ONE complex
                // reciprocal (complex division is several times a multiply; the old r, t and
                // matrix/t divisions cost six per slice).
                //   s: r = (nUp cosUp - n cos)/(nUp cosUp + n cos), t = 2 nUp cosUp / (same)
                Complex nUcUs = nUp * cosUpS;
                Complex nIcIs = no_i * cosiS;
                Complex inv2s = Complex.One / (2.0 * nUcUs);
                Complex uS = (nUcUs + nIcIs) * inv2s;
                Complex vS = (nUcUs - nIcIs) * inv2s;

                // The TM/p Fresnel amplitudes use the in-plane permittivity, eps_xx = n_o^2, so the
                // effective index is the ordinary index n_o for both isotropic and uniaxial layers.
                // The extraordinary index n_e enters only through cos(theta_p) (and thus the phase).
                //   p: r = (n cosUp - nUp cos)/(n cosUp + nUp cos), t = 2 nUp cosUp / (same)
                Complex nIcUp = no_i * cosUpP;
                Complex nUcIp = nUp * cosiP;
                Complex inv2p = Complex.One / (2.0 * (nUp * cosUpP));
                Complex uP = (nIcUp + nUcIp) * inv2p;
                Complex vP = (nIcUp - nUcIp) * inv2p;

                // Propagation phases e^{+i*beta}, e^{-i*beta} with beta = (2*pi*d/lambda)*n*cos =
                // x + i*y, decomposed as e^{-y}(cos x + i sin x) / e^{+y}(cos x - i sin x): one
                // SinCos + one real Exp instead of two Complex.Exp calls.
                Complex eS, emS, eP, emP;
                if (isSubstrate)
                {
                    eS = emS = eP = emP = Complex.One;
                }
                else
                {
                    double k = 2.0 * Math.PI * sliceThickness / wvl;
                    (double sinS, double cosS) = Math.SinCos(k * nIcIs.Real);
                    double exS = Math.Exp(-k * nIcIs.Imaginary);
                    eS = new Complex(exS * cosS, exS * sinS);
                    emS = new Complex(cosS / exS, -sinS / exS);

                    if (hasNe)
                    {
                        // Extraordinary phase thickness: beta_p = (2*pi*d/lambda) * q_e, with
                        // q_e = n_o * cos(theta_p) = n_o * sqrt(1 - xi^2/n_e^2).
                        Complex qE = no_i * cosiP;
                        (double sinP, double cosP) = Math.SinCos(k * qE.Real);
                        double exP = Math.Exp(-k * qE.Imaginary);
                        eP = new Complex(exP * cosP, exP * sinP);
                        emP = new Complex(cosP / exP, -sinP / exP);
                    }
                    else
                    {
                        eP = eS;
                        emP = emS;
                    }
                }

                // S' = (S * I) * diag(e, em): the symmetric interface product then a column scale —
                // 12 complex multiplies per polarization instead of two full 2x2 products + division.
                Complex m00 = Sp.a00 * uP + Sp.a01 * vP;
                Complex m01 = Sp.a00 * vP + Sp.a01 * uP;
                Complex m10 = Sp.a10 * uP + Sp.a11 * vP;
                Complex m11 = Sp.a10 * vP + Sp.a11 * uP;
                Sp = new Mat2(m00 * eP, m01 * emP, m10 * eP, m11 * emP);

                m00 = Ss.a00 * uS + Ss.a01 * vS;
                m01 = Ss.a00 * vS + Ss.a01 * uS;
                m10 = Ss.a10 * uS + Ss.a11 * vS;
                m11 = Ss.a10 * vS + Ss.a11 * uS;
                Ss = new Mat2(m00 * eS, m01 * emS, m10 * eS, m11 * emS);

                nUp = no_i;
                cosUpS = cosiS;
                cosUpP = cosiP;
            }
        }

        SpOut = Sp;
        SsOut = Ss;
    }

    /// <summary>
    /// Coherency-matrix elements of the reflected beam at one wavelength:
    /// rpp = sum |E_p|^2, rss = sum |E_s|^2, rps = sum E_p * conj(E_s) (per unit incident amplitude).
    /// Without backside reflections these reduce to |Rp|^2, |Rs|^2 and Rp*conj(Rs).
    ///
    /// With <paramref name="includeBackside"/>, light transmitted into the substrate, reflected off
    /// the (bare) back surface and re-transmitted through the stack is added *incoherently*: the
    /// substrate is far thicker than the coherence length, so the substrate propagation phase is
    /// random between beams and only intensities add. Within each beam the p and s components share
    /// the same substrate path, so the propagation phase cancels in the p*conj(s) cross term and the
    /// geometric series over internal round trips can be summed in closed form. The substrate
    /// thickness enters only through the single-pass intensity attenuation
    /// alpha = exp(-4*pi*Im(N_sub*cos(theta_sub))*d_sub/lambda); for a transparent substrate
    /// alpha = 1 and the thickness drops out, while an absorbing substrate suppresses the
    /// contribution naturally. Assumes 100% of the backside-reflected light is collected.
    /// The resulting N/C/S satisfy N^2+C^2+S^2 &lt; 1 (depolarization), as physically expected.
    /// </summary>
    internal static void ComputeCoherency(ModelObject m, int noOfLayers, Complex cosAmbient, double sinThetaL,
        double wvl, Complex[] layerN, Complex[] layerNe, bool includeBackside,
        out double rpp, out double rss, out Complex rps, double thicknessScale = 1.0)
    {
        ComputeSystemMatrices(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, out Mat2 Sp, out Mat2 Ss,
            thicknessScale);

        Complex Rp = Reflection(Sp), Rs = Reflection(Ss);
        rpp = SquaredMagnitude(Rp);
        rss = SquaredMagnitude(Rs);
        rps = Rp * Complex.Conjugate(Rs);

        if (!includeBackside) return;

        // Fraction of the backside-reflected intensity collected by the detector (the backside
        // beams are laterally displaced and may partially miss the detection aperture).
        double collected = (m.BacksidePercent?.Value ?? 100.0) / 100.0;
        if (collected <= 0) return;
        if (collected > 1) collected = 1;

        int subIdx = -1;
        for (int i = 0; i < noOfLayers; i++)
            if (m.Layers[i].IsSubstrate) { subIdx = i; break; }
        if (subIdx < 0) return;

        // Forward/reverse stack amplitudes from the system matrices.
        Complex detP = Sp.a00 * Sp.a11 - Sp.a01 * Sp.a10;
        Complex detS = Ss.a00 * Ss.a11 - Ss.a01 * Ss.a10;
        Complex Tp = Complex.One / Sp.a00;
        Complex Ts = Complex.One / Ss.a00;
        Complex RpRev = -Sp.a01 / Sp.a00;
        Complex RsRev = -Ss.a01 / Ss.a00;
        Complex TpRev = detP / Sp.a00;
        Complex TsRev = detS / Ss.a00;

        // Substrate internal cosines (same convention as ComputeSystemMatrices).
        Complex nSub = layerN[subIdx];
        Complex sinThetaLSq = new Complex(sinThetaL * sinThetaL, 0);
        Complex cosSubS = Complex.Sqrt(Complex.One - sinThetaLSq / (nSub * nSub));
        Complex cosSubP = cosSubS;
        if (layerNe != null && layerNe[subIdx] != Complex.Zero)
        {
            Complex neSub = layerNe[subIdx];
            cosSubP = Complex.Sqrt(Complex.One - sinThetaLSq / (neSub * neSub));
        }

        // Backside interface reflection for light incident from INSIDE the substrate. With backside
        // films present this is the reflection of the whole backside stack (substrate -> films ->
        // ambient below); bare, it is the plain substrate-ambient Fresnel interface (identical to
        // the stack computation with zero layers).
        Complex rbS, rbP;
        if (m.BacksideLayers is { Count: > 0 })
        {
            ComputeBacksideRb(m, noOfLayers, layerN, nSub, cosSubS, cosSubP, cosAmbient, sinThetaLSq,
                wvl, out rbS, out rbP);
        }
        else
        {
            rbS = (nSub * cosSubS - cosAmbient) / (nSub * cosSubS + cosAmbient);
            rbP = (cosSubP - nSub * cosAmbient) / (cosSubP + nSub * cosAmbient);
        }

        // Single-pass intensity attenuation through the substrate, per polarization. Materials use
        // the N = n - ik convention, so Im(N*cos) <= 0 and these factors are <= 1.
        double dSub = m.Layers[subIdx].Thickness.Value;
        double aS = Math.Exp(4.0 * Math.PI * (nSub * cosSubS).Imaginary * dSub / wvl);
        double aP = Math.Exp(4.0 * Math.PI * (nSub * cosSubP).Imaginary * dSub / wvl);

        // Round-trip p*conj(s) substrate factor. Its magnitude is aP*aS (so the intensity
        // bookkeeping is unchanged), but it also carries the p-s BIREFRINGENT RETARDATION: for a
        // uniaxial (e.g. c-cut) substrate the p wave travels with q_p = n_o*cosSubP and the s wave
        // with q_s = n_o*cosSubS, so a round trip leaves a relative phase 2*(2*pi*d/lambda)*(q_p-q_s).
        // A wave advances as e^(−iβ) here (N = n − ik), so p·conj(s) picks up e^(−i·retardation): the
        // sign a coherent film of the same material shows (checked against the plate as a thick film
        // averaged over thickness; e^(+i·…) had S of the backside light reversed).
        // That retardation is the anisotropy interference the backside introduces; using the real
        // aP*aS alone (valid only when q_p==q_s) discards it. The absolute substrate phase stays
        // absent (thick substrate → incoherent front×backside), and the rapidly-varying retardation
        // is damped correctly by the LED-bandwidth quadrature averaging in the caller. Isotropic:
        // cosSubP==cosSubS → retardation 0 → gPS == aP*aS and every term below is unchanged.
        double roundTripRetardation = 2.0 * (2.0 * Math.PI * dSub / wvl) * (nSub * (cosSubP - cosSubS)).Real;
        Complex gPS = (aP * aS) * Complex.Exp(-Complex.ImaginaryOne * roundTripRetardation);

        // k-th backside beam amplitude: t * (r' * rb)^(k-1) * rb * t' (k substrate round trips).
        Complex fwdP = Tp * TpRev * rbP;
        Complex fwdS = Ts * TsRev * rbS;
        Complex loopP = RpRev * rbP;
        Complex loopS = RsRev * rbS;

        double loopP2 = loopP.Real * loopP.Real + loopP.Imaginary * loopP.Imaginary;
        double loopS2 = loopS.Real * loopS.Real + loopS.Imaginary * loopS.Imaginary;

        double denP = 1.0 - loopP2 * aP * aP;
        double denS = 1.0 - loopS2 * aS * aS;
        Complex denPS = Complex.One - loopP * Complex.Conjugate(loopS) * gPS;

        if (denP < 1e-12 || denS < 1e-12) return; // unphysical/degenerate; skip backside terms

        double fwdP2 = fwdP.Real * fwdP.Real + fwdP.Imaginary * fwdP.Imaginary;
        double fwdS2 = fwdS.Real * fwdS.Real + fwdS.Imaginary * fwdS.Imaginary;

        double addPP = collected * fwdP2 * aP * aP / denP;
        double addSS = collected * fwdS2 * aS * aS / denS;
        Complex addPS = collected * fwdP * Complex.Conjugate(fwdS) * gPS / denPS;

        if (!double.IsFinite(addPP) || !double.IsFinite(addSS)
            || !double.IsFinite(addPS.Real) || !double.IsFinite(addPS.Imaginary))
            return;

        rpp += addPP;
        rss += addSS;
        rps += addPS;
    }

    /// <summary>
    /// Reflection amplitudes of the BACKSIDE layer stack for light incident from inside the
    /// substrate (substrate -> backside films -> ambient below), built with the same interface and
    /// phase conventions as <see cref="ComputeSystemMatrices"/>. Backside layer optical constants
    /// sit at combined indices <paramref name="noOfLayers"/>.. in <paramref name="layerN"/> (see
    /// <see cref="TotalLayerCount"/>). With zero backside layers this reduces exactly to the bare
    /// substrate-ambient Fresnel interface. Backside films are treated as isotropic (a uniaxial
    /// material contributes its ordinary index) and are not scaled by thickness non-uniformity
    /// (the front-spot non-uniformity does not describe the back surface).
    /// </summary>
    private static void ComputeBacksideRb(ModelObject m, int noOfLayers, Complex[] layerN,
        Complex nSub, Complex cosSubS, Complex cosSubP, Complex cosAmbient, Complex sinThetaLSq,
        double wvl, out Complex rbS, out Complex rbP)
    {
        ComputeBacksideMatrices(m, noOfLayers, layerN, nSub, cosSubS, cosSubP, cosAmbient, sinThetaLSq, wvl,
            out Mat2 Sp, out Mat2 Ss);
        rbP = Sp.a10 / Sp.a00;
        rbS = Ss.a10 / Ss.a00;
    }

    /// <summary>System matrices of the backside stack (substrate → backside films → ambient below), as used by
    /// <see cref="ComputeBacksideRb"/>: r = S10/S00 and t = 1/S00 for light leaving the substrate. With zero
    /// backside layers this is the bare substrate-ambient interface.</summary>
    private static void ComputeBacksideMatrices(ModelObject m, int noOfLayers, Complex[] layerN,
        Complex nSub, Complex cosSubS, Complex cosSubP, Complex cosAmbient, Complex sinThetaLSq,
        double wvl, out Mat2 SpOut, out Mat2 SsOut)
    {
        Mat2 Sp = Mat2.Identity, Ss = Mat2.Identity;

        // The substrate is the "ambient" of this sub-problem (its p/s cosines may differ when the
        // substrate is uniaxial); the true ambient below (n = 1) is the semi-infinite exit medium.
        Complex nUp = nSub;
        Complex cosUpS = cosSubS;
        Complex cosUpP = cosSubP;

        int count = m.BacksideLayers.Count;
        for (int j = 0; j <= count; j++)
        {
            bool exit = j == count;
            Complex no_i = exit ? Complex.One : layerN[noOfLayers + j];
            Complex cosi = exit ? cosAmbient : Complex.Sqrt(Complex.One - sinThetaLSq / (no_i * no_i));

            Complex nUcUs = nUp * cosUpS;
            Complex nIcIs = no_i * cosi;
            Complex inv2s = Complex.One / (2.0 * nUcUs);
            Complex uS = (nUcUs + nIcIs) * inv2s;
            Complex vS = (nUcUs - nIcIs) * inv2s;

            Complex nIcUp = no_i * cosUpP;
            Complex nUcIp = nUp * cosi;
            Complex inv2p = Complex.One / (2.0 * (nUp * cosUpP));
            Complex uP = (nIcUp + nUcIp) * inv2p;
            Complex vP = (nIcUp - nUcIp) * inv2p;

            Complex eS, emS;
            if (exit)
            {
                eS = emS = Complex.One;
            }
            else
            {
                double k = 2.0 * Math.PI * m.BacksideLayers[j].Thickness.Value / wvl;
                (double sin, double cos) = Math.SinCos(k * nIcIs.Real);
                double ex = Math.Exp(-k * nIcIs.Imaginary);
                eS = new Complex(ex * cos, ex * sin);
                emS = new Complex(cos / ex, -sin / ex);
            }

            Complex m00 = Sp.a00 * uP + Sp.a01 * vP;
            Complex m01 = Sp.a00 * vP + Sp.a01 * uP;
            Complex m10 = Sp.a10 * uP + Sp.a11 * vP;
            Complex m11 = Sp.a10 * vP + Sp.a11 * uP;
            Sp = new Mat2(m00 * eS, m01 * emS, m10 * eS, m11 * emS);

            m00 = Ss.a00 * uS + Ss.a01 * vS;
            m01 = Ss.a00 * vS + Ss.a01 * uS;
            m10 = Ss.a10 * uS + Ss.a11 * vS;
            m11 = Ss.a10 * vS + Ss.a11 * uS;
            Ss = new Mat2(m00 * eS, m01 * emS, m10 * eS, m11 * emS);

            nUp = no_i;
            cosUpS = cosi;
            cosUpP = cosi;
        }

        SpOut = Sp;
        SsOut = Ss;
    }

    /// <summary>
    /// Forward model for unpolarized reflectance R = (|Rp|^2 + |Rs|^2)/2 per angle of incidence.
    /// Front-surface reflection from the layer stack (substrate semi-infinite), plus incoherent
    /// backside reflections when the model enables them. LED-aware when
    /// <paramref name="ledLineshapes"/> is provided (intensity-weighted quadrature on |Rp|^2/|Rs|^2).
    /// Returns the two polarizations separately: P = Rp = |rp|^2, S = Rs = |rs|^2.
    /// </summary>
    public static Dictionary<double, (double[] P, double[] S)> ComputePolarizedReflectance(ModelObject m,
        double[] wavelengths, IReadOnlyList<double> angles, bool ledCorrection = false,
        IReadOnlyList<LedLineshape> ledLineshapes = null)
    {
        ApplyCouplings(m);   // coupled params take their master's value before every evaluation

        int numWvl = wavelengths.Length;
        int noOfLayers = m.Layers.Count;
        const double DegToRad = Math.PI / 180.0;

        bool doLed = ledCorrection && ledLineshapes != null && ledLineshapes.Count == numWvl;
        bool doBackside = m.IncludeBacksideReflection;

        bool doTnu = m.ThicknessNonUniformityEnabled && (m.NonUniformityPercent?.Value ?? 0) > 1e-9;
        double[] tnuScales = null, tnuWeights = null;
        if (doTnu)
            (tnuScales, tnuWeights) = BuildNonUniformityQuadrature(m.NonUniformityPercent.Value);

        // Angle spread: incoherent 9-point Gaussian average over the angle of incidence.
        bool doAngleSpread = m.AngleSpreadEnabled && (m.AngleSpreadDeg?.Value ?? 0) > 1e-9;
        double[] spreadOffsets = null, spreadWeights = null;
        if (doAngleSpread)
            (spreadOffsets, spreadWeights) = BuildAngleSpreadQuadrature(m.AngleSpreadDeg.Value);

        // Coherency including backside, thickness non-uniformity, and/or angle-spread averaging.
        // Takes the nominal ambient angle in radians so angle spread can offset it per quadrature point.
        void CoherencyAveragedR(double thetaRad, double wvlQ, Complex[] lN, Complex[] lNe,
            out double rppOut, out double rssOut)
        {
            if (!doTnu && !doAngleSpread)
            {
                ComputeCoherency(m, noOfLayers, new Complex(Math.Cos(thetaRad), 0), Math.Sin(thetaRad),
                    wvlQ, lN, lNe, doBackside, out rppOut, out rssOut, out _);
                return;
            }

            rppOut = rssOut = 0;
            int spreadCount = doAngleSpread ? spreadOffsets.Length : 1;
            for (int j = 0; j < spreadCount; j++)
            {
                double th = doAngleSpread ? thetaRad + spreadOffsets[j] * DegToRad : thetaRad;
                double wj = doAngleSpread ? spreadWeights[j] : 1.0;
                Complex cosAmb = new Complex(Math.Cos(th), 0);
                double sinT = Math.Sin(th);

                if (!doTnu)
                {
                    ComputeCoherency(m, noOfLayers, cosAmb, sinT, wvlQ, lN, lNe, doBackside,
                        out double a0, out double b0, out _);
                    rppOut += wj * a0;
                    rssOut += wj * b0;
                    continue;
                }

                for (int k = 0; k < tnuScales.Length; k++)
                {
                    ComputeCoherency(m, noOfLayers, cosAmb, sinT, wvlQ, lN, lNe, doBackside,
                        out double a, out double b, out _, tnuScales[k]);
                    double wjk = wj * tnuWeights[k];
                    rppOut += wjk * a;
                    rssOut += wjk * b;
                }
            }
        }

        int totalLayers = TotalLayerCount(m);   // + backside films (appended after the front stack)
        var (n, nExtraordinary) = LayerConstants(m, wavelengths);

        var result = new Dictionary<double, (double[] P, double[] S)>(angles.Count);

        foreach (var currentAngle in angles)
        {
            double thetaL = AmbientAngle(m, currentAngle);
            var chP = new double[numWvl];
            var chS = new double[numWvl];

            for (int w = 0; w < numWvl; w++)
            {
                if (!doLed || ledLineshapes[w].W <= 0)
                {
                    var layerN = new Complex[totalLayers];
                    var layerNe = new Complex[totalLayers];
                    for (int l = 0; l < totalLayers; l++)
                    {
                        layerN[l] = n[l][w];
                        layerNe[l] = nExtraordinary[l] != null ? nExtraordinary[l][w] : Complex.Zero;
                    }

                    CoherencyAveragedR(thetaL, wavelengths[w], layerN, layerNe,
                        out double rpp, out double rss);
                    chP[w] = PassiveReflectance(rpp);
                    chS[w] = PassiveReflectance(rss);
                }
                else
                {
                    var ls = ledLineshapes[w];
                    var (subWls, weights) = ls.GenerateQuadrature();
                    double sumW = 0, sumRp = 0, sumRs = 0;
                    for (int q = 0; q < subWls.Length; q++)
                    {
                        if (Math.Abs(weights[q]) < 1e-12) continue;   // FilmSense weights can be slightly negative
                        var subN = new Complex[totalLayers];
                        var subNe = new Complex[totalLayers];
                        var (subNArrays, subNeArrays) = LayerConstants(m, new[] { subWls[q] });
                        for (int l = 0; l < totalLayers; l++)
                        {
                            subN[l] = subNArrays[l][0];
                            if (subNeArrays[l] != null) subNe[l] = subNeArrays[l][0];
                        }

                        CoherencyAveragedR(thetaL, subWls[q], subN, subNe,
                            out double rpp, out double rss);
                        sumRp += PassiveReflectance(rpp) * weights[q];
                        sumRs += PassiveReflectance(rss) * weights[q];
                        sumW += weights[q];
                    }

                    chP[w] = sumW > 0 ? sumRp / sumW : 0.0;
                    chS[w] = sumW > 0 ? sumRs / sumW : 0.0;
                }
            }

            result[currentAngle] = (chP, chS);
        }

        return result;
    }

    /// <summary>Unpolarized reflectance R = (Rp + Rs)/2 (see <see cref="ComputePolarizedReflectance"/>).</summary>
    public static Dictionary<double, double[]> ComputeReflectance(ModelObject m, double[] wavelengths,
        IReadOnlyList<double> angles, bool ledCorrection = false, IReadOnlyList<LedLineshape> ledLineshapes = null)
    {
        var pol = ComputePolarizedReflectance(m, wavelengths, angles, ledCorrection, ledLineshapes);
        var result = new Dictionary<double, double[]>(pol.Count);
        foreach (var kv in pol)
        {
            var (cp, cs) = kv.Value;
            var r = new double[cp.Length];
            for (int w = 0; w < r.Length; w++) r[w] = 0.5 * (cp[w] + cs[w]);
            result[kv.Key] = r;
        }

        return result;
    }

    /// <summary>
    /// Forward model for unpolarized transmittance T per angle of incidence: light enters through
    /// the film stack, traverses the substrate (incoherently, with single-pass absorption), exits
    /// through the back surface and its films (<see cref="ModelObject.BacksideLayers"/>; the light
    /// passes them whether or not backside reflection is on), including the incoherent sum over
    /// internal substrate round trips: T = |t_f * t_b|^2 * alpha / (1 - |r'_f * r_b|^2 * alpha^2).
    /// The entry/exit power factors cancel because both outer media are the ambient. Used for
    /// simulated T data.
    /// </summary>
    public static Dictionary<double, (double[] P, double[] S)> ComputePolarizedTransmittance(ModelObject m,
        double[] wavelengths, IReadOnlyList<double> angles)
    {
        ApplyCouplings(m);   // coupled params take their master's value before every evaluation

        int numWvl = wavelengths.Length;
        int noOfLayers = m.Layers.Count;
        int totalLayers = TotalLayerCount(m);   // + backside films (appended after the front stack)
        const double DegToRad = Math.PI / 180.0;

        var (n, nExtraordinary) = LayerConstants(m, wavelengths);

        int subIdx = -1;
        for (int i = 0; i < noOfLayers; i++)
            if (m.Layers[i].IsSubstrate) { subIdx = i; break; }

        var result = new Dictionary<double, (double[] P, double[] S)>(angles.Count);

        foreach (var currentAngle in angles)
        {
            double thetaL = AmbientAngle(m, currentAngle);
            double sinThetaL = Math.Sin(thetaL);
            Complex cosAmbient = new Complex(Math.Cos(thetaL), 0);
            Complex sinThetaLSq = new Complex(sinThetaL * sinThetaL, 0);
            var outP = new double[numWvl];
            var outS = new double[numWvl];

            for (int w = 0; w < numWvl; w++)
            {
                if (subIdx < 0) { outP[w] = 0; outS[w] = 0; continue; }

                var layerN = new Complex[totalLayers];
                var layerNe = new Complex[totalLayers];
                for (int l = 0; l < totalLayers; l++)
                {
                    layerN[l] = n[l][w];
                    layerNe[l] = nExtraordinary[l] != null ? nExtraordinary[l][w] : Complex.Zero;
                }

                ComputeSystemMatrices(m, noOfLayers, cosAmbient, sinThetaL, wavelengths[w], layerN, layerNe,
                    out Mat2 Sp, out Mat2 Ss);

                Complex Tp = Complex.One / Sp.a00;
                Complex Ts = Complex.One / Ss.a00;
                Complex RpRev = -Sp.a01 / Sp.a00;
                Complex RsRev = -Ss.a01 / Ss.a00;

                Complex nSub = layerN[subIdx];
                Complex cosSubS = Complex.Sqrt(Complex.One - sinThetaLSq / (nSub * nSub));
                Complex cosSubP = cosSubS;
                if (layerNe[subIdx] != Complex.Zero)
                {
                    Complex neSub = layerNe[subIdx];
                    cosSubP = Complex.Sqrt(Complex.One - sinThetaLSq / (neSub * neSub));
                }

                // Back surface with its films (substrate -> backside films -> ambient), same conventions as the
                // front: r_b = S10/S00, t_b = 1/S00. Without backside films this is the bare Fresnel interface.
                ComputeBacksideMatrices(m, noOfLayers, layerN, nSub, cosSubS, cosSubP, cosAmbient, sinThetaLSq,
                    wavelengths[w], out Mat2 Bp, out Mat2 Bs);
                Complex rbP = Bp.a10 / Bp.a00, rbS = Bs.a10 / Bs.a00;
                Complex tbP = Complex.One / Bp.a00, tbS = Complex.One / Bs.a00;

                // Single-pass intensity attenuation (N = n - ik convention -> Im <= 0).
                double dSub = m.Layers[subIdx].Thickness.Value;
                double aS = Math.Exp(4.0 * Math.PI * (nSub * cosSubS).Imaginary * dSub / wavelengths[w]);
                double aP = Math.Exp(4.0 * Math.PI * (nSub * cosSubP).Imaginary * dSub / wavelengths[w]);

                outP[w] = TransOnePol(Tp, tbP, RpRev, rbP, aP);
                outS[w] = TransOnePol(Ts, tbS, RsRev, rbS, aS);
            }

            result[currentAngle] = (outP, outS);
        }

        return result;

        static double TransOnePol(Complex tf, Complex tb, Complex rfRev, Complex rb, double alpha)
        {
            Complex fwd = tf * tb;
            double fwd2 = fwd.Real * fwd.Real + fwd.Imaginary * fwd.Imaginary;
            Complex loop = rfRev * rb;
            double loop2 = loop.Real * loop.Real + loop.Imaginary * loop.Imaginary;
            double den = 1.0 - loop2 * alpha * alpha;
            if (den < 1e-12) return 0;
            double t = fwd2 * alpha / den;
            return double.IsFinite(t) ? Math.Clamp(t, 0.0, 1.0) : 0.0;
        }
    }

    /// <summary>Unpolarized transmittance T = (Tp + Ts)/2 (see <see cref="ComputePolarizedTransmittance"/>).</summary>
    public static Dictionary<double, double[]> ComputeTransmittance(ModelObject m, double[] wavelengths,
        IReadOnlyList<double> angles)
    {
        var pol = ComputePolarizedTransmittance(m, wavelengths, angles);
        var result = new Dictionary<double, double[]>(pol.Count);
        foreach (var kv in pol)
        {
            var (tp, ts) = kv.Value;
            var t = new double[tp.Length];
            for (int w = 0; w < t.Length; w++) t[w] = 0.5 * (tp[w] + ts[w]);
            result[kv.Key] = t;
        }

        return result;
    }

    /// <summary>
    /// Intensity reflectance |r|^2 for one polarization, clamped to the physical passive range [0,1].
    /// Near total reflection the transfer matrix can overshoot or go non-finite numerically; clamping
    /// keeps the modeled reflectance finite and plottable (a passive stack cannot reflect more than 1).
    /// </summary>
    private static double PassiveReflectance(double mag2)
    {
        if (!double.IsFinite(mag2)) return 1.0;
        return mag2 > 1.0 ? 1.0 : (mag2 < 0.0 ? 0.0 : mag2);
    }

    /// <summary>Scaled RMS error (x1000) between measured intensity data and computed reflectance.</summary>
    public static double ComputeIntensityMSE(IntensityData data, Dictionary<double, double[]> calcR)
    {
        var anglesList = data.SelectedAngles.Count > 0 ? data.SelectedAngles : data.AnglesOfIncidence;
        double sum = 0;
        int nPoints = 0;

        foreach (var angle in anglesList)
        {
            int ai = data.AnglesOfIncidence.IndexOf(angle);
            if (ai < 0 || ai >= data.Values.Count) continue;
            if (!calcR.TryGetValue(angle, out var calc)) continue;

            var meas = data.Values[ai];
            int count = Math.Min(meas.Length, calc.Length);
            for (int w = 0; w < count; w++)
            {
                double c = calc[w];
                double mv = meas[w];
                if (!double.IsFinite(c) || !double.IsFinite(mv)) continue; // ignore bad points
                double d = c - mv;
                sum += d * d;
                nPoints++;
            }
        }

        // No valid points (model produced only non-finite values): return a large finite penalty so
        // the optimizer steers away from this region instead of seeing a NaN/0 "perfect" cost.
        if (nPoints == 0) return 1.0e6;
        return Math.Sqrt(sum / nPoints) * 1000.0;
    }

    /// <summary>Number of residual rows this dataset contributes (components x wavelengths x angles; for a fit to
    /// Mueller matrix elements, the measured elements of the fitted LEDs).</summary>
    public int ResidualCount => RowsPerAngle * angles.Count;

    // ---- Layer-constant cache for the MSA Jacobian ------------------------------------------
    // Baseline optical constants of this dataset's model, refreshed by OptimizeMSA once per LM
    // iteration so per-variable perturbation residuals skip dispersion evaluation for every layer
    // below the perturbed one (mirrors the single-sample Jacobian cache).
    private Complex[][] _extCachedN, _extCachedNe, _extCachedNQuad, _extCachedNeQuad;

    /// <summary>(Re)computes the cached baseline layer optical constants used by
    /// <see cref="ResidualVector(int)"/>. Call after any accepted parameter change.</summary>
    public void RefreshLayerCache()
    {
        ApplyCouplings(model);
        (_extCachedN, _extCachedNe, _extCachedNQuad, _extCachedNeQuad) =
            ComputeLayerConstants(model, ModelWavelengths(model), DoLedCorrection(model), null, null, null, null, 0);
    }

    /// <summary>
    /// Residual vector reusing the cached baseline optical constants for layers below
    /// <paramref name="recomputeFrom"/> (layers at/above it — and anything depending on them — are
    /// re-evaluated). Pass 0 to recompute everything. Requires <see cref="RefreshLayerCache"/>.
    /// </summary>
    public double[] ResidualVector(int recomputeFrom)
    {
        var calc = _extCachedN != null
            ? ComputeModel(model, true, _extCachedN, _extCachedNe, _extCachedNQuad, _extCachedNeQuad, recomputeFrom)
            : ComputeModel(this.model, parallelWavelengths: true);
        return FlattenResiduals(calc);
    }

    /// <summary>
    /// Flattened (measured - calculated) residual vector for the current model, in the same row
    /// order used by the LM normal equations (per angle: N block, C block, S block - or Psi/Delta).
    /// Non-finite entries are zeroed.
    /// </summary>
    public double[] ResidualVector()
    {
        var calc = ComputeModel(this.model, parallelWavelengths: true);
        return FlattenResiduals(calc);
    }

    private double[] FlattenResiduals(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
    {
        if (fitMueller) return MuellerResiduals(calc);

        int numWvl = wavelengths.Length;
        int comps = Comps;
        var r = new double[comps * numWvl * angles.Count];

        int o = 0;
        foreach (var angle in angles)
        {
            var c = calc[angle];
            if (psiOnly)
            {
                // Single-channel rows: N in NCS mode (carries exactly the Psi information), Psi otherwise.
                if (NCSfit)
                    for (int w = 0; w < numWvl; w++) r[o + w] = Sanitize(measNByAngle[angle][w] - c.Nmod[w]);
                else
                    for (int w = 0; w < numWvl; w++) r[o + w] = Sanitize(measPsiByAngle[angle][w] - c.psi[w]);
            }
            else if (NCSfit)
            {
                for (int w = 0; w < numWvl; w++) r[o + w] = Sanitize(measNByAngle[angle][w] - c.Nmod[w]);
                for (int w = 0; w < numWvl; w++) r[o + numWvl + w] = Sanitize(measCByAngle[angle][w] - c.Cmod[w]);
                for (int w = 0; w < numWvl; w++) r[o + 2 * numWvl + w] = Sanitize(measSByAngle[angle][w] - c.Smod[w]);
                if (includeDepol)
                    for (int w = 0; w < numWvl; w++) r[o + 3 * numWvl + w] = Sanitize(measDepolByAngle[angle][w] - c.Dmod[w]);
            }
            else
            {
                for (int w = 0; w < numWvl; w++) r[o + w] = Sanitize(measPsiByAngle[angle][w] - c.psi[w]);
                for (int w = 0; w < numWvl; w++) r[o + numWvl + w] = Sanitize(measDeltaByAngle[angle][w] - c.delta[w]);
            }

            o += comps * numWvl;
        }

        return r;
    }

    /// <summary>
    /// RMSE: 1000 × the RMS difference between model and measurement over every fitted point and channel (N, C, S
    /// and depolarization when it is fitted; ψ, Δ in Psi/Delta mode; N or ψ alone for Psi-only data).
    /// </summary>
    public double ComputeMSE(Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
    {
        double sumSq = 0;
        int count = 0;
        if (fitMueller)
        {
            // every measured Mueller matrix element (normalized to m11) of every fitted LED
            var r = MuellerResiduals(calc);
            foreach (double v in r) sumSq += v * v;
            return Math.Sqrt(sumSq / Math.Max(1, r.Length)) * 1000.0;
        }

        foreach (var angle in angles)
        {
            var fit = calc[angle];
            for (int w = 0; w < wavelengths.Length; w++)
            {
                if (psiOnly)
                {
                    double d = NCSfit ? fit.Nmod[w] - measNByAngle[angle][w] : fit.psi[w] - measPsiByAngle[angle][w];
                    sumSq += d * d;
                    count += 1;
                    continue;
                }

                if (!NCSfit)
                {
                    double dPsi = fit.psi[w] - measPsiByAngle[angle][w];
                    double dDelta = fit.delta[w] - measDeltaByAngle[angle][w];
                    sumSq += dPsi * dPsi + dDelta * dDelta;
                    count += 2;
                    continue;
                }

                double dn = fit.Nmod[w] - measNByAngle[angle][w];
                double dc = fit.Cmod[w] - measCByAngle[angle][w];
                double ds = fit.Smod[w] - measSByAngle[angle][w];
                sumSq += dn * dn + dc * dc + ds * ds;
                count += 3;
                if (includeDepol)
                {
                    double dd = fit.Dmod[w] - measDepolByAngle[angle][w];
                    sumSq += dd * dd;
                    count += 1;
                }
            }
        }

        return Math.Sqrt(sumSq / Math.Max(1, count)) * 1000.0;
    }

    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;

    /// <summary>Angle of incidence (rad) for a nominal angle (deg), with the model's common angle offset.</summary>
    private static double AmbientAngle(ModelObject m, double nominalDeg) => (nominalDeg + (m.AngleOffsetDeg?.Value ?? 0.0)) * DegToRad;

    /// <summary>Stack reflection amplitude r = S10/S00 from a system matrix.</summary>
    private static Complex Reflection(in Mat2 sys) => sys.a10 / sys.a00;

    private static double SquaredMagnitude(Complex z) => z.Real * z.Real + z.Imaginary * z.Imaginary;

    /// <summary>N, C, S from the complex reflection ratio ρ = rp/rs = tan ψ·e^{iΔ}: N = cos 2ψ, C = sin 2ψ cos Δ,
    /// S = sin 2ψ sin Δ.</summary>
    private static void NcsFromAmplitudes(Complex rp, Complex rs, out double n, out double c, out double s)
    {
        Complex rho = rp / rs;
        double twoPsi = 2 * Math.Atan(rho.Magnitude);
        double sinTwoPsi = Math.Sin(twoPsi);
        n = Math.Cos(twoPsi);
        c = sinTwoPsi * Math.Cos(rho.Phase);
        s = sinTwoPsi * Math.Sin(rho.Phase);
    }

    /// <summary>ψ and Δ in degrees from N, C, S (Δ in the app's canonical branch).</summary>
    private static (double Psi, double Delta) PsiDeltaDegrees(double n, double c, double s)
    {
        double psi = 0.5 * Math.Acos(Math.Max(-1, Math.Min(1, n))) * RadToDeg;
        return (psi, Data.DeltaConvention.Canonical(Math.Atan2(s, c) * RadToDeg));
    }

    /// <summary>A 2×2 complex matrix [[a00, a01], [a10, a11]] for the transfer-matrix products.</summary>
    private readonly struct Mat2
    {
        public readonly Complex a00, a01, a10, a11;

        public Mat2(Complex a00, Complex a01, Complex a10, Complex a11) =>
            (this.a00, this.a01, this.a10, this.a11) = (a00, a01, a10, a11);

        public static Mat2 Identity => new(Complex.One, Complex.Zero, Complex.Zero, Complex.One);

        /// <summary>The product A·B.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Mat2 Mul(in Mat2 A, in Mat2 B) => new(
            RowCol(A.a00, A.a01, B.a00, B.a10), RowCol(A.a00, A.a01, B.a01, B.a11),
            RowCol(A.a10, A.a11, B.a00, B.a10), RowCol(A.a10, A.a11, B.a01, B.a11));

        /// <summary>Every element divided by <paramref name="s"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Mat2 Div(in Mat2 A, Complex s) => new(A.a00 / s, A.a01 / s, A.a10 / s, A.a11 / s);

        // (row r0 r1)·(column c0 c1)ᵀ
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Complex RowCol(Complex r0, Complex r1, Complex c0, Complex c1) => r0 * c0 + r1 * c1;
    }
}
