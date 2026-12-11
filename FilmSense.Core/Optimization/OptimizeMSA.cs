#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.LinearAlgebra.Double;
using MNVector = MathNet.Numerics.LinearAlgebra.Vector<double>;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Multi-Sample Analysis fit via a single joint Levenberg-Marquardt over all datasets. Shared
/// parameters (Fit=true, IsMSA=false) drive every dataset's residual; MSA parameters (Fit=true,
/// IsMSA=true) drive only their own dataset's residual. Datasets may be ellipsometry (N/C/S) or
/// reflectance (R); each dataset's residual rows are scaled by sqrt(weight / nPoints) so datasets
/// with very different point counts are balanced by the per-sample fit weight.
/// </summary>
public sealed class OptimizeMSA
{
    private readonly List<ModelObject> _models;
    private readonly List<SampleDataType> _kinds;
    private readonly List<EllipsometryData> _ellData;   // null for intensity samples
    private readonly List<IntensityData> _intData;      // null for ellipsometry samples
    private readonly List<string> _labels;
    private readonly List<double> _weights;             // relative fit weight per sample (fraction)
    private readonly int _maxIter;
    private readonly bool _useRangeFilter;

    /// <summary>
    /// Layer whose Gaussian-oscillator amplitudes get a smoothness (curvature) penalty during the
    /// fit, or -1 for none. Used by the Gaussian-basis extraction to keep the under-determined
    /// reflectance-only regions (e.g. the absorbing UV) from fitting to noise.
    /// </summary>
    public int SmoothLayerIndex { get; set; } = -1;

    /// <summary>Strength of the amplitude-curvature smoothness penalty (0 = off).</summary>
    public double SmoothWeight { get; set; } = 0.0;


    /// <summary>False skips the error bars at the end of the fit (an extra Jacobian), for callers that only need
    /// the RMSE.</summary>
    public bool ComputeErrors { get; set; } = true;

    /// <summary>Shared fit parameters the last <see cref="RunFit"/> left out because a sample's model has no such
    /// parameter (its structure differs from the others'; a layer that mirrors another sample's layer is not missing
    /// it): they were fitted on no sample. Empty normally.</summary>
    public IReadOnlyList<string> DroppedSharedGroups => _droppedGroups;

    private readonly List<string> _droppedGroups = new();

    public OptimizeMSA(List<EllipsometryData> datas, List<ModelObject> models, int maxIter = 100, bool useRangeFilter = false)
    {
        if (datas == null || models == null) throw new ArgumentNullException();
        if (datas.Count != models.Count) throw new ArgumentException("Sample count mismatch.");
        if (datas.Count == 0) throw new ArgumentException("At least one sample required.");
        _models = models;
        _kinds = datas.Select(_ => SampleDataType.Ellipsometry).ToList();
        _ellData = datas;
        _intData = datas.Select(_ => (IntensityData)null).ToList();
        _labels = datas.Select((_, i) => $"Sample{i}").ToList();
        _weights = datas.Select(_ => 1.0).ToList();
        _maxIter = maxIter;
        _useRangeFilter = useRangeFilter;
    }

    /// <summary>Mixed-modality MSA: each sample may be ellipsometry or reflectance/transmittance.</summary>
    /// <param name="inFit">The samples that are fitted (null: all). The others take no part in the cost: they are there so
    /// cross-sample references ("@S{i}" couplings, coupled layers) resolve by position in <paramref name="samples"/> — the
    /// store order they name.</param>
    public OptimizeMSA(IReadOnlyList<SampleEntry> samples, int maxIter = 100, bool useRangeFilter = false,
        ICollection<SampleEntry> inFit = null)
    {
        if (samples == null) throw new ArgumentNullException(nameof(samples));
        if (samples.Count == 0) throw new ArgumentException("At least one sample required.");

        _models = samples.Select(s => s.Model ?? new ModelObject()).ToList();
        _kinds = samples.Select(s => s.DataType).ToList();
        _ellData = samples.Select(s => s.Data).ToList();
        _intData = samples.Select(s => s.Intensity).ToList();
        _labels = samples.Select((s, i) => string.IsNullOrWhiteSpace(s.Label) ? $"Sample{i}" : s.Label).ToList();
        _weights = samples.Select(s => inFit != null && !inFit.Contains(s) ? 0.0 : Math.Max(0.0, s.FitWeightPercent) / 100.0).ToList();
        _maxIter = maxIter;
        _useRangeFilter = useRangeFilter;
    }

    /// <param name="gridSearchStart">Run the starting-value grid search first. Multi-pass fits pass false after the first
    /// pass (as <see cref="Optimize.RunFit"/>): a later pass refines the previous solution instead of resetting the searched
    /// parameters to the best grid point with the other parameters where the last pass left them.</param>
    /// <param name="ct">Cancels the fit, as <see cref="Optimize.RunFit"/>'s: looked at between model evaluations (the
    /// starting-value search, every iteration, the Jacobian's columns, the error bars). A cancelled fit throws
    /// <see cref="OperationCanceledException"/> and leaves every value of every sample's model as it was when the fit
    /// started.</param>
    public Tuple<Dictionary<string, double>, double> RunFit(bool gridSearchStart = true, CancellationToken ct = default)
    {
        if (!ct.CanBeCanceled) return RunFitCore(gridSearchStart);

        var before = new Dictionary<Parameter, double>(ReferenceEqualityComparer.Instance);
        foreach (var m in _models)
        {
            if (m == null) continue;
            foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) before[fp.Ref] = fp.Ref.Value;
        }
        _cancel = ct;
        _reached = null;
        _reachedChi = double.PositiveInfinity;
        _reachedParams = before.Keys.ToArray();
        try
        {
            return RunFitCore(gridSearchStart);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // As Optimize.RunFit: the best values reached are kept when they are better than the models were when the
            // fit started; otherwise (a cancel in the starting-value search too) everything is as it was.
            foreach (var kv in before) kv.Key.SetValueSilently(kv.Value);
            _cancel = default;   // the comparison below is one evaluation, not part of the cancelled fit
            if (_reached != null && _chiNow != null && _reachedChi < _chiNow())
                for (int i = 0; i < _reached.Length; i++) _reachedParams[i].SetValueSilently(_reached[i]);
            throw;
        }
        finally
        {
            _cancel = default;
            _reached = null;
            _reachedParams = null;
            _chiNow = null;
        }
    }

    // What a cancellable fit has reached: every value of every model at the accepted step with the lowest chi-square.
    private Parameter[] _reachedParams;
    private double[] _reached;
    private double _reachedChi;
    private Func<double> _chiNow;   // chi-square of the models as they are (set by the running fit)

    private void NoteReached(double chi)
    {
        if (_reachedParams == null || !(chi < _reachedChi)) return;
        _reachedChi = chi;
        _reached ??= new double[_reachedParams.Length];
        for (int i = 0; i < _reached.Length; i++) _reached[i] = _reachedParams[i].Value;
    }

    private CancellationToken _cancel;   // the running RunFit's (none outside one)

    private Tuple<Dictionary<string, double>, double> RunFitCore(bool gridSearchStart)
    {
        _hasCross = HasCrossSampleCouplings();

        var sharedGroups = new List<SharedGroup>();
        var msaParamsBySample = new List<List<NamedParam>>();
        for (int i = 0; i < _models.Count; i++)
            msaParamsBySample.Add(new List<NamedParam>());

        _droppedGroups.Clear();
        CollectParams(sharedGroups, msaParamsBySample);

        // Build the residual datasets (one per fittable sample) with row offsets and weight scaling.
        var datasets = BuildDatasets(out int totalRows, out double sumWeight);
        if (totalRows == 0 || datasets.Count == 0)
            return Tuple.Create(new Dictionary<string, double>(), 0.0);

        // Optional amplitude-smoothness regularization: extra residual rows penalizing the curvature
        // (second difference) of the layer's Gaussian amplitudes. Smooth k(lambda) has ~zero
        // curvature so this barely touches good solutions, but it strongly damps the neighbor-to-
        // neighbor oscillation that under-determined (reflectance-only) regions produce. Added
        // before allDs so shared amplitude parameters drive it automatically.
        AppendSmoothnessDataset(datasets, ref totalRows);

        var dsBySample = new Dictionary<int, int>();
        for (int i = 0; i < datasets.Count; i++) dsBySample[datasets[i].SampleIndex] = i;
        var allDs = Enumerable.Range(0, datasets.Count).ToList();

        // Build fit variables: shared -> all datasets; MSA -> its own dataset.
        var vars = new List<FitVar>();
        var resultNames = new List<string>();
        foreach (var grp in sharedGroups)
        {
            vars.Add(new FitVar { Params = grp.Instances, Affected = allDs, Scope = allDs });
            resultNames.Add(grp.Name);
        }

        for (int s = 0; s < msaParamsBySample.Count; s++)
        {
            if (!dsBySample.TryGetValue(s, out int di)) continue; // sample not in the fit
            string label = s < _labels.Count ? _labels[s] : $"Sample{s}";
            foreach (var np in msaParamsBySample[s])
            {
                var own = new List<int> { di };
                vars.Add(new FitVar { Params = new List<Parameter> { np.Param }, Affected = own, Scope = own });
                resultNames.Add($"{np.Name} [{label}]");
            }
        }

        var varNames = new Dictionary<Parameter, string>(ReferenceEqualityComparer.Instance);
        for (int k = 0; k < vars.Count; k++)
            foreach (var p in vars[k].Params)
                varNames[p] = resultNames[k];
        LastVariableNames = varNames;

        // Cross-sample couplings make ANY variable able to influence ANY sample's residual (a coupled
        // parameter in sample B can hang off a master in sample A), so the per-variable affected-dataset
        // optimization is no longer valid — every variable recomputes every dataset. NOTE: only Affected
        // (what the Jacobian recomputes) widens; Scope (which datasets STATISTICALLY belong to the
        // variable, used for the per-variable error-bar chi²) keeps the true ownership — otherwise one
        // cross coupling anywhere would silently revert every error bar to the global scale.
        if (_hasCross)
            foreach (var v in vars)
                v.Affected = allDs;

        int nVars = vars.Count;

        // Grid search: choose starting values for any fit variable with a positive search Increment. The values the
        // models have now are kept (as in Optimize.RunFit): when the search starts the fit somewhere else, the fit is
        // also run from them, and the better of the two results is the fit's, so a search can only help.
        double[] here = null;
        if (gridSearchStart)
        {
            var before = new double[nVars];
            for (int k = 0; k < nVars; k++) before[k] = vars[k].Value;
            GridSearchStart(vars, resultNames, datasets, totalRows);
            for (int k = 0; k < nVars; k++)
                if (vars[k].Value != before[k]) { here = before; break; }
        }

        var r0 = new double[totalRows];
        FillAll(datasets, r0);
        double chi0 = Dot(r0, totalRows);
        _chiNow = () => { var r = new double[totalRows]; FillAll(datasets, r); return Dot(r, totalRows); };

        if (nVars == 0)
            return Tuple.Create(new Dictionary<string, double>(), ReportMse(chi0, sumWeight));

        var rPert = new double[totalRows];
        var J = new double[totalRows, nVars];
        const double lambdaMax = 1e12;

        // Levenberg-Marquardt from the variables' present values (r0 and chi0 are theirs, and follow the fit).
        void Refine()
        {
            double lambda = 1e-3;
            for (int iter = 0; iter < _maxIter; iter++)
            {
                _cancel.ThrowIfCancellationRequested();

                // ---- Numeric Jacobian of the modeled data: Jcalc = d(calc)/d(p) ----
                FillJacobian(vars, datasets, r0, rPert, J);

                // ---- Normal equations: alpha = Jt J, beta = Jt r0 ----
                var alpha = new double[nVars, nVars];
                var beta = new double[nVars];
                for (int i = 0; i < nVars; i++)
                {
                    double bi = 0.0;
                    for (int row = 0; row < totalRows; row++) bi += r0[row] * J[row, i];
                    beta[i] = bi;

                    for (int j = i; j < nVars; j++)
                    {
                        double a = 0.0;
                        for (int row = 0; row < totalRows; row++) a += J[row, i] * J[row, j];
                        alpha[i, j] = a;
                        alpha[j, i] = a;
                    }
                }

                var delta = SolveDamped(alpha, beta, lambda, nVars);

                _cancel.ThrowIfCancellationRequested();   // before the trial evaluation (RunFit puts every value back)
                var saved = new double[nVars];
                for (int k = 0; k < nVars; k++) saved[k] = vars[k].Value;
                for (int k = 0; k < nVars; k++) vars[k].Set(saved[k] + delta[k]);

                FillAll(datasets, rPert);
                double chi1 = Dot(rPert, totalRows);

                if (double.IsFinite(chi1) && chi1 < chi0)
                {
                    double rel = (chi0 - chi1) / Math.Max(1e-30, chi0);
                    lambda = Math.Max(lambda / 3.0, 1e-9);
                    Array.Copy(rPert, r0, totalRows);
                    chi0 = chi1;
                    NoteReached(chi0);
                    if (rel < 1e-7) break;
                }
                else
                {
                    for (int k = 0; k < nVars; k++) vars[k].Set(saved[k]);   // rejected: undo, damp harder
                    lambda = Math.Min(lambda * 5.0, lambdaMax);
                    if (lambda >= lambdaMax) break;   // at the ceiling nothing more can be accepted
                }
            }
        }

        Refine();
        if (here != null)
        {
            var found = new double[nVars];
            for (int k = 0; k < nVars; k++) found[k] = vars[k].Value;
            var rFound = (double[])r0.Clone();
            double chiFound = chi0;

            for (int k = 0; k < nVars; k++) vars[k].Set(here[k]);
            FillAll(datasets, r0);
            chi0 = Dot(r0, totalRows);
            Refine();
            if (!(chi0 < chiFound))
            {
                for (int k = 0; k < nVars; k++) vars[k].Set(found[k]);
                Array.Copy(rFound, r0, totalRows);
                chi0 = chiFound;
            }
        }

        // NR-style parameter uncertainties at the solution: refresh the Jacobian at the final values,
        // C = (JᵀJ)⁻¹, error_k = 1.65·sqrt(C_kk · chi²/(N−M)) — 90% confidence limits with the
        // FS-1 RMSE floor (see LastFitErrors).
        if (ComputeErrors)
            LastFitErrors = ComputeParameterErrors(vars, resultNames, datasets, totalRows, r0, rPert, J, chi0);

        // Per-sample RMSE at the solution — the same sqrt(mean-square)·1000 an INDEPENDENT fit of
        // that sample would report, so the user can see which samples carry the combined misfit.
        var perSample = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var d in datasets)
        {
            if (d.RegAmps != null || d.SampleIndex < 0 || d.SampleIndex >= _weights.Count) continue;
            double chiD = 0;
            for (int row = d.Offset; row < d.Offset + d.Count; row++) chiD += r0[row] * r0[row];
            double w = Math.Max(1e-12, _weights[d.SampleIndex]);
            string label = d.SampleIndex < _labels.Count ? _labels[d.SampleIndex] : $"Sample{d.SampleIndex}";
            perSample[label] = Math.Sqrt(chiD / w) * 1000.0;   // row scaling sqrt(w/n) → this is sqrt(mean r²)·1000
        }
        LastPerSampleMse = perSample;

        var result = new Dictionary<string, double>();
        for (int k = 0; k < nVars; k++) result[resultNames[k]] = vars[k].Value;
        return Tuple.Create(result, ReportMse(chi0, sumWeight));
    }

    /// <summary>The result name ("Thickness.Layer1", "G.Amp.Osc0.Layer2", "n633.Layer1 [sample]") of each model
    /// parameter instance the last <see cref="RunFit"/> varied, by reference — every sample's copy of a shared
    /// parameter maps to the shared name. Lets callers tie result keys back to the parameters themselves.</summary>
    public IReadOnlyDictionary<Parameter, string> LastVariableNames { get; private set; } =
        new Dictionary<Parameter, string>(ReferenceEqualityComparer.Instance);

    /// <summary>Per-sample RMSE from the last <see cref="RunFit"/>, keyed by sample label (same
    /// convention as an independent single-sample fit). Empty until a fit runs.</summary>
    public IReadOnlyDictionary<string, double> LastPerSampleMse { get; private set; } =
        new Dictionary<string, double>();

    /// <summary>Per-variable 90% confidence limits (1.65·sigma, FS-1 convention) from the last
    /// <see cref="RunFit"/>, keyed like its result dictionary (shared name, or "name [sample label]"
    /// for per-sample variables). Each scoped sample's chi² gets FS-1's near-perfect-fit substitution
    /// (<see cref="Optimize.ErrorBarChi2"/>, applied in that sample's unweighted units), so error bars
    /// on noise-free simulated data match a single-sample fit. Empty when unavailable.</summary>
    public IReadOnlyDictionary<string, double> LastFitErrors { get; private set; } =
        new Dictionary<string, double>();

    /// <summary>
    /// Variable correlation matrix from the last <see cref="RunFit"/> (rho_ij = C_ij/sqrt(C_ii C_jj),
    /// C = (JᵀJ)⁻¹ at the solution; Names ordered like the matrix). |rho| near 1 marks variables the
    /// combined data cannot separate. Null when unavailable. Run with maxIter 0 for the correlation
    /// at the CURRENT values.
    /// </summary>
    public (string[] Names, double[,] Rho)? LastFitCorrelation { get; private set; }

    /// <summary>
    /// Per-variable RMS Jacobian-column magnitude from the last <see cref="RunFit"/> — data
    /// movement per unit variable move on the SAME per-point scale as the reported RMSE
    /// (rows carry sqrt(weight/n); dividing by ΣW reproduces the ReportMse normalization).
    /// Regularization rows are excluded, matching the reported MSE. Keyed like
    /// <see cref="LastFitErrors"/>. Near zero = the combined data cannot see the variable.
    /// </summary>
    public IReadOnlyDictionary<string, double> LastFitSensitivity { get; private set; } =
        new Dictionary<string, double>();

    private Dictionary<string, double> ComputeParameterErrors(
        List<FitVar> vars, List<string> resultNames, List<Dataset> datasets,
        int totalRows, double[] r0, double[] rPert, double[,] J, double chi2)
    {
        var errors = new Dictionary<string, double>(StringComparer.Ordinal);
        LastFitCorrelation = null;
        LastFitSensitivity = new Dictionary<string, double>();
        try
        {
            int nVars = vars.Count;
            if (nVars == 0 || totalRows - nVars < 1) return errors;

            FillJacobian(vars, datasets, r0, rPert, J);   // Jacobian at the (converged) parameters
            var Jm = Matrix<double>.Build.DenseOfArray(J);
            var cov = Jm.TransposeThisAndMultiply(Jm).PseudoInverse();

            LastFitCorrelation = (resultNames.ToArray(), Optimize.CorrelationFromCovariance(cov, nVars));

            // Per-column RMS over the DATA rows only (regularization rows excluded, like the
            // reported MSE), normalized by the total weight so the scale matches ReportMse.
            double sumWeight = 0;
            foreach (var d in datasets)
                if (d.RegAmps == null && d.SampleIndex >= 0 && d.SampleIndex < _weights.Count)
                    sumWeight += Math.Max(1e-12, _weights[d.SampleIndex]);
            if (sumWeight > 0)
            {
                var sens = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int k = 0; k < nVars; k++)
                {
                    double s2 = 0;
                    foreach (var d in datasets)
                    {
                        if (d.RegAmps != null) continue;
                        for (int row = d.Offset; row < d.Offset + d.Count; row++)
                            s2 += J[row, k] * J[row, k];
                    }

                    sens[resultNames[k]] = Math.Sqrt(s2 / sumWeight);
                }

                LastFitSensitivity = sens;
            }

            // HETEROSCEDASTIC scaling: each variable's reduced chi-square comes from the datasets IT
            // AFFECTS, not the global pool. MSA datasets routinely have very different misfit levels
            // (e.g. a bare-Si sample fitting near-perfectly alongside hard absorbing films); with a
            // single global chi2/(N-M), the badly-fitting samples would inflate the error bars of
            // parameters that belong entirely to well-fitting samples. A per-sample variable is scaled
            // by its own sample's residuals (matching what an independent fit of that sample reports);
            // a shared variable spans all its datasets, reproducing the global scale.
            var chiPerDs = new double[datasets.Count];
            for (int di = 0; di < datasets.Count; di++)
            {
                var d = datasets[di];
                double s = 0;
                for (int row = d.Offset; row < d.Offset + d.Count; row++) s += r0[row] * r0[row];
                // FS-1's near-perfect-fit substitution, applied in the sample's UNWEIGHTED units:
                // rows carry sqrt(weight/n), so unweighted chi² = s·n/weight.
                if (d.RegAmps == null && d.SampleIndex >= 0 && d.SampleIndex < _weights.Count && d.Count > 0)
                {
                    double wPerRow = Math.Max(1e-12, _weights[d.SampleIndex]) / d.Count;
                    s = Optimize.ErrorBarChi2(s / wPerRow) * wPerRow;
                }

                chiPerDs[di] = s;
            }

            for (int k = 0; k < nVars; k++)
            {
                // Scope of this variable: rows + chi2 of the datasets it statistically belongs to
                // (Scope, NOT Affected — Affected widens to all datasets when cross-sample couplings
                // exist), and the count of DISTINCT variables also scoped to any of them.
                var scopeK = vars[k].Scope ?? vars[k].Affected;
                double chiA = 0;
                int rowsA = 0;
                var touching = new HashSet<int>();
                foreach (int di in scopeK)
                {
                    if (di < 0 || di >= datasets.Count) continue;
                    chiA += chiPerDs[di];
                    rowsA += datasets[di].Count;
                    for (int j = 0; j < nVars; j++)
                        if ((vars[j].Scope ?? vars[j].Affected).Contains(di)) touching.Add(j);
                }

                int dofA = Math.Max(1, rowsA - touching.Count);
                double scale = chiA / dofA;
                double variance = cov[k, k] * scale;
                if (double.IsFinite(variance) && variance >= 0)
                    errors[resultNames[k]] = Optimize.Confidence90 * Math.Sqrt(variance);
            }
        }
        catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
        {
            throw;   // cancelled in the Jacobian: the fit is cancelled (RunFit), not finished without error bars
        }
        catch
        {
            // Uncertainties are diagnostics; never let them fail the fit.
        }

        return errors;
    }

    /// <summary>Escape hatch (diagnostics/benchmarks): forces every Jacobian column to recompute all
    /// layer optical constants — the pre-cache behavior.</summary>
    public static bool DisableJacobianLayerCache;

    // Per-(variable, dataset) first-layer-to-recompute for the Jacobian layer cache; rebuilt when
    // RunFit constructs a new variable list (the mapping is static across LM iterations).
    private List<FitVar> _rfVars;
    private int[][] _rf;

    /// <summary>Numeric forward-difference Jacobian of every fit variable over its affected datasets
    /// (rows outside a variable's datasets stay zero). Restores parameters and coupling state.
    /// Ellipsometry forwards reuse each dataset's baseline layer optical constants (refreshed here)
    /// so a perturbation only re-evaluates dispersion from its own layer up — the MSA analogue of
    /// the single-sample Jacobian cache.</summary>
    private void FillJacobian(List<FitVar> vars, List<Dataset> datasets, double[] r0, double[] rPert, double[,] J)
    {
        if (!ReferenceEquals(_rfVars, vars))
        {
            _rf = BuildRecomputeFrom(vars, datasets);
            _rfVars = vars;
        }

        // Columns side by side on per-thread copies (the arithmetic of the loop below, bit for bit). Cross-sample
        // couplings resolve on the shared models, so they keep the sequential loop.
        if (ParallelJacobian && !_hasCross && vars.Count >= 2 && Environment.ProcessorCount > 1)
        {
            FillJacobianParallel(vars, datasets, r0, J);
            Optimize.ApplyCouplingsAcrossSamples(_models);
            return;
        }

        foreach (var d in datasets)
            d.Ell?.RefreshLayerCache();   // baseline constants at the CURRENT (unperturbed) values

        Array.Clear(J, 0, J.Length);
        for (int k = 0; k < vars.Count; k++)
        {
            _cancel.ThrowIfCancellationRequested();
            var v = vars[k];
            double x = v.Value;
            double h = Math.Max(1e-7, Math.Abs(x) * 1e-4);
            double target = x + h;
            if (target > v.Max) target = x - h;
            double signed = target - x;
            if (Math.Abs(signed) < 1e-15) continue;

            v.Set(target);
            ResolveCrossCouplings();   // coupled params in OTHER samples follow the perturbed master
            FillGrouped(datasets, v.Affected, rPert, di => _rf[k][di]);
            v.Set(x);

            foreach (int di in v.Affected)
            {
                var d = datasets[di];
                for (int row = d.Offset; row < d.Offset + d.Count; row++)
                {
                    double jc = (r0[row] - rPert[row]) / signed; // d(calc)/d(p)
                    J[row, k] = double.IsFinite(jc) ? jc : 0.0;
                }
            }
        }

        // Leave EVERY coupled parameter (within-model and cross-sample) consistent with the restored
        // parameters: the perturbed forward passes wrote master+h into coupled params, and when this
        // runs post-fit (error bars) no further forward evaluation follows to re-resolve them.
        Optimize.ApplyCouplingsAcrossSamples(_models);
    }

    /// <summary>Jacobian columns in parallel (on by default; the sequential loop gives the same numbers).</summary>
    internal static bool ParallelJacobian = true;

    /// <summary>One thread's private copy of the joint problem: clones of the sample models, the datasets on them and
    /// the fit variables mapped onto the clones' parameters. Each Jacobian column perturbs only its thread's copy.</summary>
    private sealed class JacobianWorker
    {
        public List<Dataset> Datasets;
        public List<FitVar> Vars;
        public double[] RPert;
        public int Epoch = -1;   // the FillJacobian call its copy was last synchronized to
    }

    private ThreadLocal<JacobianWorker> _jacWorkers;
    private List<FitVar> _jacWorkersVars;
    private int _jacEpoch;

    private JacobianWorker NewJacobianWorker(List<FitVar> vars, List<Dataset> datasets, int totalRows)
    {
        var map = new Dictionary<Parameter, Parameter>(ReferenceEqualityComparer.Instance);
        var clones = new ModelObject[_models.Count];
        for (int s = 0; s < _models.Count; s++)
        {
            if (_models[s] == null) continue;
            clones[s] = ModelClone.DeepClone(_models[s]);
            var copy = Optimize.CollectAllParamsForModel(clones[s]);
            foreach (var (key, fp) in Optimize.CollectAllParamsForModel(_models[s]))
                if (copy.TryGetValue(key, out var c)) map[fp.Ref] = c.Ref;
        }

        Parameter Map(Parameter p) =>
            map.TryGetValue(p, out var c) ? c : throw new InvalidOperationException("A fit variable is missing from the model copy.");
        ModelObject Clone(int s) => s >= 0 && s < clones.Length ? clones[s] : null;

        var ds = datasets.Select(d => new Dataset
        {
            SampleIndex = d.SampleIndex, Offset = d.Offset, Count = d.Count, Scale = d.Scale,
            Ell = d.Ell == null ? null : new Optimize(_ellData[d.SampleIndex], Clone(d.SampleIndex), maxIter: 1, useRangeFilter: _useRangeFilter),
            Refl = d.Refl, Model = d.Model == null ? null : Clone(d.SampleIndex), ReflAngles = d.ReflAngles,
            ReflWavelengths = d.ReflWavelengths, ReflWlIndices = d.ReflWlIndices, ReflLineshapes = d.ReflLineshapes,
            RegAmps = d.RegAmps?.Select(Map).ToList(), RegScale = d.RegScale, IsTransmission = d.IsTransmission,
        }).ToList();
        var vs = vars.Select(v => new FitVar { Params = v.Params.Select(Map).ToList(), Affected = v.Affected, Scope = v.Scope }).ToList();
        return new JacobianWorker { Datasets = ds, Vars = vs, RPert = new double[totalRows] };
    }

    private void FillJacobianParallel(List<FitVar> vars, List<Dataset> datasets, double[] r0, double[,] J)
    {
        int totalRows = r0.Length;
        if (!ReferenceEquals(_jacWorkersVars, vars))
        {
            _jacWorkers?.Dispose();
            _jacWorkers = new ThreadLocal<JacobianWorker>(() => NewJacobianWorker(vars, datasets, totalRows));
            _jacWorkersVars = vars;
        }

        var workers = _jacWorkers;
        int epoch = ++_jacEpoch;
        var x0 = vars.Select(v => v.Value).ToArray();
        Array.Clear(J, 0, J.Length);

        // A cancelled fit starts no further column (the ones under way finish) and the loop throws OperationCanceledException.
        Parallel.For(0, vars.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, vars.Count), CancellationToken = _cancel }, k =>
        {
            var w = workers.Value;
            if (w.Epoch != epoch)
            {
                // this thread's copy to the current parameters, and its baseline layer constants there
                for (int i = 0; i < x0.Length; i++) w.Vars[i].Set(x0[i]);
                foreach (var d in w.Datasets) d.Ell?.RefreshLayerCache();
                w.Epoch = epoch;
            }

            var v = w.Vars[k];
            double x = x0[k];
            double h = Math.Max(1e-7, Math.Abs(x) * 1e-4);
            double target = x + h;
            if (target > v.Max) target = x - h;
            double signed = target - x;
            if (Math.Abs(signed) < 1e-15) return;

            v.Set(target);
            FillGrouped(w.Datasets, v.Affected, w.RPert, di => _rf[k][di]);
            v.Set(x);

            foreach (int di in v.Affected)
            {
                var d = w.Datasets[di];
                for (int row = d.Offset; row < d.Offset + d.Count; row++)
                {
                    double jc = (r0[row] - w.RPert[row]) / signed; // d(calc)/d(p)
                    J[row, k] = double.IsFinite(jc) ? jc : 0.0;
                }
            }
        });
    }

    /// <summary>
    /// First layer whose optical constants a variable's perturbation can change, per dataset: the
    /// minimum LayerIndex of the variable's parameters in that sample's model (layers above it may
    /// depend on it through EMA/coupled materials, so everything from there up recomputes).
    /// Model-level parameters (LayerIndex &lt; 0), any coupling in play, and a layer reading a later layer force a full recompute
    /// (0); a variable with no parameter in the sample's model invalidates nothing (Layers.Count).
    /// </summary>
    private int[][] BuildRecomputeFrom(List<FitVar> vars, List<Dataset> datasets)
    {
        var layerOf = new Dictionary<Parameter, int>[_models.Count];
        var hasCoupling = new bool[_models.Count];
        for (int s = 0; s < _models.Count; s++)
        {
            var map = new Dictionary<Parameter, int>();
            if (_models[s] != null)
            {
                foreach (var fp in Optimize.CollectAllParamsForModel(_models[s]).Values)
                    map[fp.Ref] = fp.LayerIndex;
                hasCoupling[s] = Optimize.HasCouplings(_models[s]) || Optimize.HasForwardLayerReferences(_models[s]);
            }
            layerOf[s] = map;
        }

        var rf = new int[vars.Count][];
        for (int k = 0; k < vars.Count; k++)
        {
            var arr = new int[datasets.Count];
            for (int d = 0; d < datasets.Count; d++)
            {
                int s = datasets[d].SampleIndex;
                if (DisableJacobianLayerCache || datasets[d].Ell == null || _hasCross
                    || s < 0 || s >= _models.Count || _models[s] == null || hasCoupling[s])
                {
                    arr[d] = 0;
                    continue;
                }

                int from = int.MaxValue;
                foreach (var p in vars[k].Params)
                    if (layerOf[s].TryGetValue(p, out int li))
                        from = Math.Min(from, li >= 0 ? li : 0);
                arr[d] = from == int.MaxValue ? _models[s].Layers.Count : from;
            }
            rf[k] = arr;
        }
        return rf;
    }

    /// <summary>
    /// Grid search for starting values (Film Sense "St Incr") in the joint fit: each fit variable
    /// whose search Increment &gt; 0 contributes a grid of starts (Min..Max stepped by Increment); the
    /// combination minimizing the combined weighted residual becomes the starting point, then LM
    /// refines. Variables with Increment &lt;= 0 keep their current value. Bounds always clamp via
    /// FitVar.Set. No-op when the grid would exceed the evaluation cap.
    /// </summary>
    private void GridSearchStart(List<FitVar> vars, List<string> resultNames, List<Dataset> datasets, int totalRows)
    {
        LastSearchedNames = Array.Empty<string>();
        var searched = new List<FitVar>();
        var searchedNames = new List<string>();
        for (int k = 0; k < vars.Count; k++)
        {
            var v = vars[k];
            if (v.Params.Count > 0 && v.Params[0].Increment > 0 && v.Max > v.Min)
            {
                searched.Add(v);
                searchedNames.Add(resultNames[k]);
            }
        }
        if (searched.Count == 0) return;

        const long MaxCombos = 20000;
        var axes = new double[searched.Count][];
        long total = 1;
        for (int i = 0; i < searched.Count; i++)
        {
            var v = searched[i];
            double inc = v.Params[0].Increment;
            int n = (int)Math.Floor((v.Max - v.Min) / inc) + 1;
            n = Math.Max(1, n);
            if (n > 2000)
            {
                // Too fine for the cap: coarsen the step so the grid still spans the whole
                // [Min,Max] window (see Optimize.GridSearchStartingValues).
                n = 2000;
                inc = (v.Max - v.Min) / (n - 1);
            }
            var pts = new double[n];
            for (int j = 0; j < n; j++) pts[j] = Math.Min(v.Max, v.Min + j * inc);
            axes[i] = pts;
            total *= n;
            if (total > MaxCombos) return;
        }

        var buf = new double[totalRows];
        var idx = new int[searched.Count];
        var bestVals = new double[searched.Count];
        for (int i = 0; i < searched.Count; i++) bestVals[i] = searched[i].Value;
        double bestChi = double.PositiveInfinity;

        LastSearchedNames = searchedNames;
        long nextReport = Environment.TickCount64 + SearchReportMs;
        bool reported = false;

        for (long c = 0; c < total; c++)
        {
            _cancel.ThrowIfCancellationRequested();   // one evaluation of every sample per combination
            for (int i = 0; i < searched.Count; i++) searched[i].Set(axes[i][idx[i]]);
            FillAll(datasets, buf);
            double chi = Dot(buf, totalRows);
            if (double.IsFinite(chi) && chi < bestChi)
            {
                bestChi = chi;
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
        for (int i = 0; i < searched.Count; i++) searched[i].Set(bestVals[i]);
    }

    private const int SearchReportMs = 250;

    /// <summary>Called during the starting-value search with (combinations tried, combinations in all), as
    /// <see cref="Optimize.SearchReport"/>: from a quarter of a second into the search, at most four times a second, and
    /// once more when a search that reported has ended. For a progress display; it never changes the fit.</summary>
    public Action<long, long> SearchReport { get; set; }

    /// <summary>The fit variables the most recent starting-value search covered (those with a search increment), named
    /// as in the result dictionary; empty when there was no search.</summary>
    public IReadOnlyList<string> LastSearchedNames { get; private set; } = Array.Empty<string>();

    /// <summary>Combined weighted MSE of the current models against the data (no fitting).</summary>
    public double CurrentMse()
    {
        _hasCross = HasCrossSampleCouplings();
        var datasets = BuildDatasets(out int totalRows, out double sumWeight);
        if (totalRows == 0) return double.NaN;
        var r = new double[totalRows];
        FillAll(datasets, r);
        return ReportMse(Dot(r, totalRows), sumWeight);
    }

    // ---- Joint-LM support -----------------------------------------------

    private sealed class FitVar
    {
        public List<Parameter> Params;   // shared -> one instance per sample model; MSA -> single
        public List<int> Affected;       // dataset indices recomputed when this variable changes
        public List<int> Scope;          // dataset indices the variable statistically BELONGS to (error bars)

        public double Value => Params[0].Value;
        public double Min => Params[0].Min;
        public double Max => Params[0].Max;

        public void Set(double v)
        {
            double cv = Math.Max(Min, Math.Min(Max, v));
            foreach (var p in Params) p.SetValueSilently(cv);
        }
    }

    private sealed class Dataset
    {
        public int SampleIndex;
        public int Offset;
        public int Count;
        public double Scale;          // sqrt(weight / nPoints)
        public Optimize Ell;            // ellipsometry forward (null for reflectance)
        public IntensityData Refl;      // reflectance data (null for ellipsometry)
        public ModelObject Model;       // model used by the reflectance forward
        public List<double> ReflAngles;
        public double[] ReflWavelengths; // wavelengths to model (filtered to the selected range)
        public int[] ReflWlIndices;      // index of each ReflWavelength in Refl.Values arrays
        public List<LedLineshape> ReflLineshapes;   // LED lineshapes of ReflWavelengths (reflectance), or null

        public List<Parameter> RegAmps;  // non-null => amplitude-curvature regularization dataset
        public double RegScale;
        public bool IsTransmission;      // true => intensity dataset is transmittance (T), not reflectance

        public void Fill(double[] dest) => Fill(dest, -1);

        /// <summary>Fills this dataset's residual rows. <paramref name="recomputeFrom"/> &gt;= 0 uses
        /// the ellipsometry forward's layer-constant cache (see Optimize.ResidualVector(int)).</summary>
        public void Fill(double[] dest, int recomputeFrom)
        {
            if (RegAmps != null)
            {
                // r_i = scale * (A[i] - 2 A[i+1] + A[i+2]); zero for a smooth amplitude profile.
                int ro = Offset;
                for (int i = 0; i + 2 < RegAmps.Count; i++)
                    dest[ro++] = RegScale * (RegAmps[i].Value - 2.0 * RegAmps[i + 1].Value + RegAmps[i + 2].Value);
                return;
            }

            if (Ell != null)
            {
                var r = recomputeFrom >= 0 ? Ell.ResidualVector(recomputeFrom) : Ell.ResidualVector();
                int n = Math.Min(Count, r.Length);
                for (int i = 0; i < n; i++) dest[Offset + i] = Scale * r[i];
                for (int i = n; i < Count; i++) dest[Offset + i] = 0.0;
                return;
            }

            var calc = IsTransmission
                ? Optimize.ComputeTransmittance(Model, ReflWavelengths, ReflAngles)
                : Optimize.ComputeReflectance(Model, ReflWavelengths, ReflAngles, Model.LedCorrectionEnabled, ReflLineshapes);
            int numWvl = ReflWavelengths.Length;
            int o = Offset;
            foreach (var angle in ReflAngles)
            {
                int ai = Refl.AnglesOfIncidence.IndexOf(angle);
                double[] meas = (ai >= 0 && ai < Refl.Values.Count) ? Refl.Values[ai] : null;
                calc.TryGetValue(angle, out var cr);
                for (int j = 0; j < numWvl; j++)
                {
                    double rv = 0.0;
                    int mi = ReflWlIndices[j];
                    if (meas != null && cr != null && mi < meas.Length && j < cr.Length)
                    {
                        double diff = meas[mi] - cr[j];
                        if (double.IsFinite(diff)) rv = diff;
                    }

                    dest[o++] = Scale * rv;
                }
            }
        }
    }

    private List<Dataset> BuildDatasets(out int totalRows, out double sumWeight)
    {
        var list = new List<Dataset>();
        int offset = 0;
        double sw = 0.0;

        for (int s = 0; s < _models.Count; s++)
        {
            double w = s < _weights.Count ? _weights[s] : 1.0;
            if (w <= 0) continue;

            Dataset d = null;
            if (_kinds[s] == SampleDataType.Ellipsometry && _ellData[s] != null)
            {
                var opt = new Optimize(_ellData[s], _models[s], maxIter: 1, useRangeFilter: _useRangeFilter);
                int count = opt.ResidualCount;
                if (count <= 0) continue;
                d = new Dataset { SampleIndex = s, Ell = opt, Count = count };
            }
            else if (_kinds[s] == SampleDataType.Reflection && _intData[s] != null)
            {
                var rd = _intData[s];
                var angles = rd.SelectedAngles.Count > 0 ? rd.SelectedAngles : rd.AnglesOfIncidence;
                var (wls, idx) = FilterWavelengths(rd.Wavelengths, rd.SelectedRange);
                int count = wls.Length * angles.Count;
                if (count <= 0) continue;
                d = new Dataset
                {
                    SampleIndex = s,
                    Refl = rd,
                    Model = _models[s],
                    ReflAngles = new List<double>(angles),
                    ReflWavelengths = wls,
                    ReflWlIndices = idx,
                    ReflLineshapes = rd.LedLineshapes?.Count == rd.Wavelengths.Length
                        ? idx.Select(i => rd.LedLineshapes[i]).ToList() : null,
                    Count = count,
                };
            }
            else if (_kinds[s] == SampleDataType.Transmission && _intData[s] != null)
            {
                // Transmittance is a near-normal-incidence intensity dataset: same residual structure
                // as reflectance, but the forward value comes from ComputeTransmittance (see Fill).
                var td = _intData[s];
                var angles = td.SelectedAngles.Count > 0 ? td.SelectedAngles : td.AnglesOfIncidence;
                var (wls, idx) = FilterWavelengths(td.Wavelengths, td.SelectedRange);
                int count = wls.Length * angles.Count;
                if (count <= 0) continue;
                d = new Dataset
                {
                    SampleIndex = s,
                    Refl = td,
                    Model = _models[s],
                    ReflAngles = new List<double>(angles),
                    ReflWavelengths = wls,
                    ReflWlIndices = idx,
                    IsTransmission = true,
                    Count = count,
                };
            }
            else
            {
                continue;
            }

            d.Offset = offset;
            d.Scale = Math.Sqrt(w / d.Count);
            offset += d.Count;
            sw += w;
            list.Add(d);
        }

        totalRows = offset;
        sumWeight = sw;
        return list;
    }

    /// <summary>True when any sample carries a CROSS-SAMPLE coupling: a parameter with an "@S…"
    /// reference, or a whole LAYER coupled to another sample's layer (CoupledModel). Either way a
    /// variable in one sample can influence another sample's residuals, so the per-variable
    /// affected-dataset optimization must widen and cross refs resolve here (where every sample's
    /// model is visible). Computed once per fit; also (re)binds the coupled-layer model references.</summary>
    private bool HasCrossSampleCouplings()
    {
        Optimize.BindCrossSampleLayerCouplings(_models);

        foreach (var m in _models)
        {
            if (m == null || m.Layers.Count == 0) continue;
            if (Optimize.HasCrossSampleLayerCouplings(m)) return true;
            foreach (var fp in Optimize.CollectAllParamsForModel(m).Values)
                if (fp.Ref.CoupledTo?.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal) == true)
                    return true;
        }

        return false;
    }

    private bool _hasCross;   // set at the start of RunFit / CurrentMse

    /// <summary>Resolves cross-sample couplings before residuals are computed (see RunFit).</summary>
    private void ResolveCrossCouplings()
    {
        if (_hasCross) Optimize.ApplyCouplingsAcrossSamples(_models);
    }

    private void FillAll(List<Dataset> datasets, double[] dest)
    {
        ResolveCrossCouplings();
        FillGrouped(datasets, Enumerable.Range(0, datasets.Count).ToList(), dest, _ => -1);
    }

    /// <summary>Evaluates the given datasets' forwards in PARALLEL, grouped by sample: datasets
    /// of different samples touch different models (independent forwards, disjoint residual
    /// rows), while datasets of the SAME sample share a model (its forward resolves couplings
    /// into it), so a group runs sequentially. This is the MSA speedup axis — sample count —
    /// complementing the wavelength parallelism inside each dataset's own forward.</summary>
    private static void FillGrouped(List<Dataset> datasets, IReadOnlyList<int> indices, double[] dest,
        Func<int, int> recomputeFrom)
    {
        if (indices.Count <= 1)
        {
            foreach (int di in indices) datasets[di].Fill(dest, recomputeFrom(di));
            return;
        }

        var groups = indices.GroupBy(di => datasets[di].SampleIndex).Select(g => g.ToArray()).ToArray();
        if (groups.Length == 1)
        {
            foreach (int di in groups[0]) datasets[di].Fill(dest, recomputeFrom(di));
            return;
        }

        System.Threading.Tasks.Parallel.ForEach(groups, g =>
        {
            foreach (int di in g) datasets[di].Fill(dest, recomputeFrom(di));
        });
    }

    /// <summary>
    /// Appends an amplitude-curvature smoothness regularization dataset (when enabled) so the
    /// shared Gaussian-amplitude parameters are penalized for roughness. Scaled relative to the
    /// data rows so the balance is independent of point counts. The penalty rows are excluded from
    /// the reported MSE weight (they are a constraint, not data).
    /// </summary>
    private void AppendSmoothnessDataset(List<Dataset> datasets, ref int totalRows)
    {
        if (SmoothLayerIndex < 0 || SmoothWeight <= 0 || _models.Count == 0) return;

        int owner = LayerOwner(SmoothLayerIndex);   // the oscillators the fit varies (CollectParams)
        if (owner < 0 || _models[owner].Layers[SmoothLayerIndex].Material is not OscillatorModel g) return;

        var amps = g.Params.Oscillators.OfType<GaussianOscillator>().Select(o => o.Amp).ToList();
        if (amps.Count < 3) return;

        double avgScale = datasets.Count > 0 ? datasets.Average(d => d.Scale) : 1.0;
        if (!(avgScale > 0) || !double.IsFinite(avgScale)) avgScale = 1.0;

        var reg = new Dataset
        {
            SampleIndex = -1,
            Offset = totalRows,
            Count = amps.Count - 2,
            RegAmps = amps,
            RegScale = SmoothWeight * avgScale,
        };
        datasets.Add(reg);
        totalRows += reg.Count;
    }

    /// <summary>
    /// Returns the wavelengths (and their original indices) within the selected range. When range
    /// filtering is disabled or the range is invalid/covers everything, all wavelengths are kept.
    /// </summary>
    private (double[] Wavelengths, int[] Indices) FilterWavelengths(double[] wavelengths, DisplayedRange range)
    {
        wavelengths ??= Array.Empty<double>();
        bool useRange = _useRangeFilter && range != null && range.MaxWavelength > range.MinWavelength && range.MinWavelength > 0;

        if (!useRange)
        {
            var allIdx = new int[wavelengths.Length];
            for (int i = 0; i < wavelengths.Length; i++) allIdx[i] = i;
            return ((double[])wavelengths.Clone(), allIdx);
        }

        var wls = new List<double>();
        var idx = new List<int>();
        for (int i = 0; i < wavelengths.Length; i++)
        {
            if (!range.Includes(wavelengths[i])) continue;
            wls.Add(wavelengths[i]);
            idx.Add(i);
        }

        // Fall back to the full set if the range excludes everything (avoids a zero-row dataset).
        if (wls.Count == 0)
        {
            var allIdx = new int[wavelengths.Length];
            for (int i = 0; i < wavelengths.Length; i++) allIdx[i] = i;
            return ((double[])wavelengths.Clone(), allIdx);
        }

        return (wls.ToArray(), idx.ToArray());
    }

    private static double Dot(double[] v, int n)
    {
        double s = 0.0;
        for (int i = 0; i < n; i++) s += v[i] * v[i];
        return s;
    }

    private static double ReportMse(double chi, double sumWeight)
        => Math.Sqrt(chi / Math.Max(1e-30, sumWeight)) * 1000.0;

    /// <summary>
    /// Marquardt step: (Â + μI)z = b̂ with Â = D⁻¹αD⁻¹, b̂ = D⁻¹β, D = sqrt(diag α), and δ = D⁻¹z. μ starts at λ and
    /// grows ×10 while the Cholesky factorization fails (8 tries); then an SVD solve; as a last resort z = b̂.
    /// </summary>
    private static double[] SolveDamped(double[,] alpha, double[] beta, double lambda, int n)
    {
        var step = new double[n];
        if (n == 0) return step;

        var dScale = new double[n];
        for (int i = 0; i < n; i++)
        {
            double aii = alpha[i, i];
            dScale[i] = Math.Sqrt(Math.Max(1e-30, double.IsFinite(aii) && aii > 0 ? aii : 0.0));
        }

        var a = DenseMatrix.Build.Dense(n, n, 0.0);
        var b = DenseVector.Build.Dense(n);
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                double v = dScale[i] > 0 && dScale[j] > 0 ? alpha[i, j] / (dScale[i] * dScale[j]) : (i == j ? 1.0 : 0.0);
                a[i, j] = double.IsFinite(v) ? v : 0.0;
            }
            double bi = dScale[i] > 0 ? beta[i] / dScale[i] : 0.0;
            b[i] = double.IsFinite(bi) ? bi : 0.0;
        }

        double mu = Math.Max(lambda, 1e-12);
        Matrix<double> Damped()
        {
            var m = a.Clone();
            for (int i = 0; i < n; i++) m[i, i] += mu;
            return m;
        }

        MNVector z = null;
        for (int attempt = 0; attempt < 8 && z == null; attempt++)
        {
            try { z = Damped().Cholesky().Solve(b); }
            catch { mu *= 10.0; }
        }
        if (z == null)
        {
            try { z = Damped().Svd(true).Solve(b); }
            catch { z = b.Clone(); }
        }

        for (int i = 0; i < n; i++)
            step[i] = dScale[i] > 0 && double.IsFinite(z[i]) ? z[i] / dScale[i] : 0.0;
        return step;
    }

    private void CollectParams(List<SharedGroup> sharedGroups, List<List<NamedParam>> msaParamsBySample)
    {
        var primary = _models[0];

        // Model-level parameters (only active while their feature is enabled on the model).
        CollectModelLevelParam(primary.IncludeBacksideReflection, primary.BacksidePercent, "BacksidePct",
            mdl => mdl.BacksidePercent, sharedGroups, msaParamsBySample);
        CollectModelLevelParam(primary.ThicknessNonUniformityEnabled, primary.NonUniformityPercent, "NonUniformityPct",
            mdl => mdl.NonUniformityPercent, sharedGroups, msaParamsBySample);
        CollectModelLevelParam(primary.AngleSpreadEnabled, primary.AngleSpreadDeg, "AngleSpread",
            mdl => mdl.AngleSpreadDeg, sharedGroups, msaParamsBySample);
        // Common AOI offset: always active when present (no enabling feature flag).
        CollectModelLevelParam(primary.AngleOffsetDeg != null, primary.AngleOffsetDeg, "AngleOffset",
            mdl => mdl.AngleOffsetDeg, sharedGroups, msaParamsBySample);
        CollectModelLevelParam(primary.DeltaOffsetEnabled, primary.DeltaOffset1, "DeltaOffset1",
            mdl => mdl.DeltaOffset1, sharedGroups, msaParamsBySample);
        CollectModelLevelParam(primary.DeltaOffsetEnabled, primary.DeltaOffset2, "DeltaOffset2",
            mdl => mdl.DeltaOffset2, sharedGroups, msaParamsBySample);
        // Wavelength shift: always active when present, as the angle offset.
        CollectModelLevelParam(primary.WavelengthShiftNm != null, primary.WavelengthShiftNm, "WavelengthShift",
            mdl => mdl.WavelengthShiftNm, sharedGroups, msaParamsBySample);

        for (int li = 0; li < primary.Layers.Count; li++)
        {
            int layerIdx = li;
            string thickName = $"Thickness.Layer{li}";
            // Designation flags come from the first sample whose copy is NOT coupled: a coupled copy is
            // derived (Fit forced off), and with cross-sample couplings the coupled copy may be on ANY
            // sample — including the primary.
            var flag = FirstUncoupled(s => layerIdx < _models[s].Layers.Count ? _models[s].Layers[layerIdx].Thickness : null);
            if (flag == null)
            {
                // Every sample's copy is coupled: nothing to fit for this parameter.
            }
            else if (flag.IsMSA)
            {
                for (int s = 0; s < _models.Count; s++)
                {
                    var pS = _models[s].Layers[layerIdx].Thickness;
                    if (pS != null && pS.Fit && string.IsNullOrEmpty(pS.CoupledTo))
                        msaParamsBySample[s].Add(new NamedParam(pS, thickName));
                }
            }
            else if (flag.Fit)
            {
                // Shared group: one value across samples. Coupled copies are skipped (their values are
                // derived from their own masters); a structurally missing copy still drops the group.
                var grp = new SharedGroup { Name = thickName };
                bool ok = true;
                for (int s = 0; s < _models.Count; s++)
                {
                    var pS = _models[s].Layers[layerIdx].Thickness;
                    if (pS == null) { ok = false; break; }
                    if (string.IsNullOrEmpty(pS.CoupledTo)) grp.Instances.Add(pS);
                }

                if (!ok) Dropped(thickName);
                else if (grp.Instances.Count > 0) sharedGroups.Add(grp);
            }

            // The layer's material parameters come from the first sample whose layer has optics of its own: a layer that
            // mirrors another sample's layer has none (were it sample 0's, the layer's would be left out on every sample).
            int owner = LayerOwner(li);
            if (owner >= 0)
                CollectMaterialParams(li, _models[owner].Layers[li].Material, "", sharedGroups, msaParamsBySample);
        }

        // Backside films: thickness-only fitting, same shared/MSA semantics as a model-level
        // parameter (one value across samples unless marked MSA).
        for (int bi = 0; bi < primary.BacksideLayers.Count; bi++)
        {
            int b = bi;
            CollectModelLevelParam(true, primary.BacksideLayers[bi].Thickness, $"Thickness.Backside{bi}",
                mdl => b < mdl.BacksideLayers.Count ? mdl.BacksideLayers[b].Thickness : null,
                sharedGroups, msaParamsBySample);
        }
    }

    /// <summary>
    /// Collects a model-level parameter (e.g. backside %, non-uniformity %) across all sample
    /// models: shared group when fit, per-sample entries when marked MSA. Skipped when the owning
    /// feature is disabled (the parameter would have no effect on the model).
    /// </summary>
    private void CollectModelLevelParam(bool featureEnabled, Parameter primaryParam, string name,
        Func<ModelObject, Parameter> selector, List<SharedGroup> sharedGroups, List<List<NamedParam>> msaParamsBySample)
    {
        if (!featureEnabled || primaryParam == null) return;

        var flag = FirstUncoupled(s => selector(_models[s]));
        if (flag == null) return;   // every copy coupled: derived, never fit

        if (flag.IsMSA)
        {
            for (int s = 0; s < _models.Count; s++)
            {
                var pS = selector(_models[s]);
                if (pS != null && pS.Fit && string.IsNullOrEmpty(pS.CoupledTo))
                    msaParamsBySample[s].Add(new NamedParam(pS, name));
            }
        }
        else if (flag.Fit)
        {
            var grp = new SharedGroup { Name = name };
            bool ok = true;
            for (int s = 0; s < _models.Count; s++)
            {
                var pS = selector(_models[s]);
                if (pS == null) { ok = false; break; }
                if (string.IsNullOrEmpty(pS.CoupledTo)) grp.Instances.Add(pS);
            }

            if (!ok) Dropped(name);
            else if (grp.Instances.Count > 0) sharedGroups.Add(grp);
        }
    }

    /// <summary>A shared parameter a sample's model lacks: left out of the fit, and reported (DroppedSharedGroups).</summary>
    private void Dropped(string name)
    {
        _droppedGroups.Add(name);
        System.Diagnostics.Debug.WriteLine($"OptimizeMSA: shared parameter {name} left out (a sample's model has no such parameter).");
    }

    /// <summary>True when sample <paramref name="s"/>'s layer <paramref name="li"/> mirrors another sample's layer (a
    /// cross-sample coupled layer): its optics are that layer's, and it has no material parameters of its own.</summary>
    private bool MirrorsLayer(int s, int li) =>
        li < _models[s].Layers.Count && _models[s].Layers[li].Material is CoupledModel { TargetSampleIndex: >= 0 };

    /// <summary>The first sample whose layer <paramref name="li"/> has optics of its own (it does not mirror another
    /// sample's layer), or -1.</summary>
    private int LayerOwner(int li)
    {
        for (int s = 0; s < _models.Count; s++)
            if (li < _models[s].Layers.Count && !MirrorsLayer(s, li)) return s;
        return -1;
    }

    /// <summary>The first sample's copy of a parameter that is NOT coupled (its flags carry the
    /// designation), or null when every sample's copy is coupled.</summary>
    private Parameter FirstUncoupled(Func<int, Parameter> selector)
    {
        for (int s = 0; s < _models.Count; s++)
        {
            var p = selector(s);
            if (p != null && string.IsNullOrEmpty(p.CoupledTo)) return p;
        }

        return null;
    }

    private void CollectMaterialParams(int li, IMaterialModel primaryMat, string prefix,
        List<SharedGroup> sharedGroups, List<List<NamedParam>> msaParamsBySample)
    {
        string pfx = string.IsNullOrEmpty(prefix) ? "" : prefix + ".";
        int layerIdx = li;

        void Handle(Func<IMaterialModel, Parameter> selector, string name)
        {
            var p0 = selector(primaryMat);
            if (p0 == null) return;
            string full = $"{pfx}{name}.Layer{li}";

            Parameter AtSample(int s) => selector(ResolveMaterial(_models[s].Layers[layerIdx].Material, prefix));
            var flag = FirstUncoupled(AtSample);
            if (flag == null) return;   // every copy coupled: derived, never fit

            if (flag.IsMSA)
            {
                for (int s = 0; s < _models.Count; s++)
                {
                    var pS = AtSample(s);
                    if (pS != null && pS.Fit && string.IsNullOrEmpty(pS.CoupledTo))
                        msaParamsBySample[s].Add(new NamedParam(pS, full));
                }
            }
            else if (flag.Fit)
            {
                var grp = new SharedGroup { Name = full };
                bool ok = true;
                for (int s = 0; s < _models.Count; s++)
                {
                    if (MirrorsLayer(s, layerIdx)) continue;   // follows the layer it mirrors: not missing the parameter
                    var pS = AtSample(s);
                    if (pS == null) { ok = false; break; }
                    if (string.IsNullOrEmpty(pS.CoupledTo)) grp.Instances.Add(pS);
                }

                if (!ok) Dropped(full);
                else if (grp.Instances.Count > 0) sharedGroups.Add(grp);
            }
        }

        if (primaryMat is CauchyModel)
        {
            Handle(m => (m as CauchyModel)?.Params.A, "A");
            Handle(m => (m as CauchyModel)?.Params.B, "B");
            Handle(m => (m as CauchyModel)?.Params.C, "C");
            Handle(m => (m as CauchyModel)?.Params.kAmp, "kAmp");
            Handle(m => (m as CauchyModel)?.Params.Exp, "Exp");
            Handle(m => (m as CauchyModel)?.Params.Eg, "Eg");
            Handle(m => (m as CauchyModel)?.Params.D, "D");
        }
        else if (primaryMat is CauchyFsModel)
        {
            Handle(m => (m as CauchyFsModel)?.Params.N633, "n633");
            Handle(m => (m as CauchyFsModel)?.Params.Nslope, "nSlope");
            Handle(m => (m as CauchyFsModel)?.Params.K633, "k633");
            Handle(m => (m as CauchyFsModel)?.Params.Kslope, "kSlope");
            Handle(m => (m as CauchyFsModel)?.Params.Cn, "Cn");
            Handle(m => (m as CauchyFsModel)?.Params.Dn, "Dn");
        }
        else if (primaryMat is OscillatorModel pg)
        {
            Handle(m => (m as OscillatorModel)?.Params.Background.Einf, "Einf");
            Handle(m => (m as OscillatorModel)?.Params.Background.UVAmp, "UVAmp");
            Handle(m => (m as OscillatorModel)?.Params.Background.UVEn, "UVEn");
            Handle(m => (m as OscillatorModel)?.Params.Background.IRAmp, "IRAmp");

            for (int oi = 0; oi < pg.Params.Oscillators.Count; oi++)
            {
                int oscIdx = oi;
                var osc = pg.Params.Oscillators[oi];
                if (!osc.Enabled) continue;   // contributes nothing: never a fit variable
                if (osc is TaucLorentzOscillator)
                {
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is TaucLorentzOscillator t ? t.Amp : null, $"Amp.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is TaucLorentzOscillator t ? t.En : null, $"En.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is TaucLorentzOscillator t ? t.Br : null, $"Br.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is TaucLorentzOscillator t ? t.Eg : null, $"Eg.Osc{oscIdx}");
                }
                else if (osc is GaussianOscillator)
                {
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is GaussianOscillator g ? g.Amp : null, $"Amp.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is GaussianOscillator g ? g.En : null, $"En.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is GaussianOscillator g ? g.Br : null, $"Br.Osc{oscIdx}");
                }
                else if (osc is LorentzOscillator)
                {
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is LorentzOscillator lo ? lo.Amp : null, $"Amp.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is LorentzOscillator lo ? lo.En : null, $"En.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is LorentzOscillator lo ? lo.Br : null, $"Br.Osc{oscIdx}");
                }
                else if (osc is DrudeOscillator)
                {
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is DrudeOscillator dr ? dr.Ep : null, $"Ep.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is DrudeOscillator dr ? dr.Br : null, $"Br.Osc{oscIdx}");
                }
                else if (osc is CodyLorentzOscillator)
                {
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Amp : null, $"Amp.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.En : null, $"En.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Br : null, $"Br.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Eg : null, $"Eg.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Ep : null, $"Ep.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Et : null, $"Et.Osc{oscIdx}");
                    Handle(m => (m as OscillatorModel)?.Params.Oscillators[oscIdx] is CodyLorentzOscillator c ? c.Eu : null, $"Eu.Osc{oscIdx}");
                }
            }
        }
        else if (primaryMat is BSplineModel pbs)
        {
            Handle(m => (m as BSplineModel)?.Params.EpsInf, "EpsInf");
            for (int ni = 0; ni < pbs.Params.Eps2Nodes.Count; ni++)
            {
                int nodeIdx = ni;
                Handle(m => (m as BSplineModel) is { } bs && nodeIdx < bs.Params.Eps2Nodes.Count
                    ? bs.Params.Eps2Nodes[nodeIdx] : null, $"E2Node{nodeIdx}");
            }

            if (!pbs.Params.KkConsistent)
                for (int ni = 0; ni < pbs.Params.Eps1Nodes.Count; ni++)
                {
                    int nodeIdx = ni;
                    Handle(m => (m as BSplineModel) is { } bs && nodeIdx < bs.Params.Eps1Nodes.Count
                        ? bs.Params.Eps1Nodes[nodeIdx] : null, $"E1Node{nodeIdx}");
                }
        }
        else if (primaryMat is UniaxialModel pu)
        {
            if (pu.MaterialXY != null)
                CollectMaterialParams(li, pu.MaterialXY, AppendPrefix(prefix, "XY"), sharedGroups, msaParamsBySample);
            if (pu.DifferenceMode)
            {
                Handle(m => (m as UniaxialModel)?.DiffA, "dA");
                Handle(m => (m as UniaxialModel)?.DiffB, "dB");
                Handle(m => (m as UniaxialModel)?.DiffC, "dC");
            }
            else if (pu.MaterialZ != null)
                CollectMaterialParams(li, pu.MaterialZ, AppendPrefix(prefix, "Z"), sharedGroups, msaParamsBySample);
            if (pu.Biaxial)
            {
                if (pu.DifferenceMode)
                {
                    Handle(m => (m as UniaxialModel)?.DiffYA, "dAy");
                    Handle(m => (m as UniaxialModel)?.DiffYB, "dBy");
                    Handle(m => (m as UniaxialModel)?.DiffYC, "dCy");
                }
                else if (pu.MaterialY != null)
                    CollectMaterialParams(li, pu.MaterialY, AppendPrefix(prefix, "Y"), sharedGroups, msaParamsBySample);
            }
            Handle(m => (m as UniaxialModel)?.Phi, "Phi");
            Handle(m => (m as UniaxialModel)?.Theta, "Theta");
            if (pu.Biaxial) Handle(m => (m as UniaxialModel)?.Psi, "Psi");
        }
        else if (primaryMat is EMAModel pe && !pe.IsRoughness)
        {
            Handle(m => (m as EMAModel)?.Params.Constituents is { Count: >= 2 } cs ? cs[1].Fraction : null, "Frac2");
            Handle(m => (m as EMAModel)?.Params.Depol, "Depol");
            for (int ci = 0; ci < pe.Params.Constituents.Count; ci++)
                if (pe.Params.Constituents[ci].Material is { } cm)
                    CollectMaterialParams(li, cm, AppendPrefix(prefix, $"M{ci + 1}"), sharedGroups, msaParamsBySample);
        }
        else if (primaryMat is GradedModel pgr)
        {
            // Only the ACTIVE grade type's knobs enter the fit (the inactive set has no effect
            // on the forward model and would zero a Jacobian column).
            if (pgr.Type == GradeType.Standard)
            {
                Handle(m => (m as GradedModel)?.TopPercent, "GradTop");
                Handle(m => (m as GradedModel)?.BottomPercent, "GradBot");
                if (pgr.ActiveShapeParam != null)
                    Handle(m => (m as GradedModel)?.ActiveShapeParam, "GradShape");
            }
            else
            {
                Handle(m => (m as GradedModel)?.Inhomogeneity, "Inhomog");
            }

            if (pgr.Inner != null)
                CollectMaterialParams(li, pgr.Inner, AppendPrefix(prefix, "G"), sharedGroups, msaParamsBySample);
        }
    }

    private static string AppendPrefix(string prefix, string seg) =>
        string.IsNullOrEmpty(prefix) ? seg : prefix + "/" + seg;

    private static IMaterialModel ResolveMaterial(IMaterialModel m, string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return m;
        foreach (var seg in prefix.Split('/'))
        {
            if (m is UniaxialModel u)
                m = seg == "XY" ? u.MaterialXY : (seg == "Z" ? u.MaterialZ : null);
            else if (m is GradedModel g)
                m = seg == "G" ? g.Inner : null;
            else if (m is EMAModel e && seg.Length >= 2 && seg[0] == 'M'
                     && int.TryParse(seg.Substring(1), out int mi)
                     && mi >= 1 && mi <= e.Params.Constituents.Count)
                m = e.Params.Constituents[mi - 1].Material;
            else
                return null;
            if (m == null) return null;
        }

        return m;
    }

    private sealed class SharedGroup
    {
        public List<Parameter> Instances = new();
        public string Name = "";
    }

    private sealed class NamedParam
    {
        public Parameter Param;
        public string Name;
        public NamedParam(Parameter p, string n) { Param = p; Name = n; }
    }
}
