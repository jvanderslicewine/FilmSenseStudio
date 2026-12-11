#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Model;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.LinearAlgebra.Double;
using MNVector = MathNet.Numerics.LinearAlgebra.Vector<double>;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// The Levenberg-Marquardt fit (K. Levenberg 1944; D. W. Marquardt, J. SIAM 11, 431 (1963); the formulation of
/// Numerical Recipes §15.5): forward-difference Jacobian, normal equations scaled by the diagonal (Marquardt's
/// scale-invariant damping), Cholesky solve with an SVD fallback, damping ÷3 after an accepted step and ×5 after a
/// rejected one.
/// </summary>
public partial class Optimize
{
    private Matrix<double> alpha;   // JᵀJ
    private MNVector beta;          // Jᵀr
    private MNVector da;            // the proposed step
    private double[] lastApplied;   // the step actually taken (after clamping), to undo it
    private double lambda = 0.01;   // damping; carried over between RunFit calls on the same instance
    private CancellationToken cancel;   // the running RunFit's (none outside one): looked at between model evaluations

    /// <param name="gridSearchStart">Run the starting-value grid search first. Multi-pass refinement passes false
    /// after the first pass, so the (expensive) search runs once and later passes refine with LM instead of resetting
    /// the searched parameters to the best grid point.</param>
    /// <param name="ct">Cancels the fit. It is looked at between model evaluations: at every combination of the
    /// starting-value search, in every iteration, between the columns of the Jacobian and in the error bars' Jacobian. A
    /// cancelled fit throws <see cref="OperationCanceledException"/> and keeps the best values it had reached (the last
    /// step that lowered the RMSE), when they are better than the model was when the fit started; otherwise every value
    /// of the model (the coupled ones too) is as it was when the fit started. So a cancelled fit never leaves the model
    /// worse, and a cancel during the starting-value search changes nothing.</param>
    public Tuple<Dictionary<string, double>, double> RunFit(bool gridSearchStart = true, CancellationToken ct = default)
    {
        if (!ct.CanBeCanceled) return RunFitCore(gridSearchStart);

        var before = CollectAllParamsForModel(model).Values.Select(p => (p.Ref, p.Ref.Value)).ToArray();
        double lambdaBefore = lambda;
        cancel = ct;
        reached = null;
        reachedMse = double.PositiveInfinity;
        reachedParams = before.Select(b => b.Ref).ToArray();
        try
        {
            return RunFitCore(gridSearchStart);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var (p, value) in before) p.SetValueSilently(value);
            lambda = lambdaBefore;
            LastStopReason = "cancelled";
            cancel = default;   // the comparison below is one evaluation, not part of the cancelled fit
            if (reached != null && reachedMse < ComputeMSE(ComputeModel(model, parallelWavelengths: true)))
                for (int i = 0; i < reached.Length; i++) reachedParams[i].SetValueSilently(reached[i]);
            throw;
        }
        finally
        {
            cancel = default;
            reached = null;
            reachedParams = null;
        }
    }

    // What a cancellable fit has reached: every value of the model at the accepted step with the lowest RMSE so far.
    private Parameter[] reachedParams;
    private double[] reached;
    private double reachedMse;

    private void NoteReached(double mse)
    {
        if (reachedParams == null || !(mse < reachedMse)) return;
        reachedMse = mse;
        reached ??= new double[reachedParams.Length];
        for (int i = 0; i < reached.Length; i++) reached[i] = reachedParams[i].Value;
    }

    private Tuple<Dictionary<string, double>, double> RunFitCore(bool gridSearchStart)
    {
        CollectParameters();
        ResetLinearSystem(fitParams.Count);
        derivWorkers = null;   // the fit set may have changed; the Jacobian workers rebuild on demand
        if (fitParams == null || fitParams.Count == 0)
        {
            double still = ComputeMSE(ComputeModel(model, parallelWavelengths: true));
            LastIterations = 0;
            LastStopReason = "no parameters to fit";
            return Tuple.Create(new Dictionary<string, double>(), still);
        }

        // The starting-value search is there to find a better place to start from, so it may only help. The values the
        // model has now are kept: when the search starts the fit somewhere else, the fit is also run from them, and the
        // better of the two results is the fit's. (Without this a fit could end worse than the model was before it: the
        // search always puts a searched parameter on its grid, so a second Fit left the result of the first.)
        double[] here = null;
        double lambdaStart = lambda;
        if (gridSearchStart)
        {
            var before = fitParams.Select(p => p.Value).ToArray();
            GridSearchStartingValues();
            for (int i = 0; i < before.Length; i++)
                if (fitParams[i].Value != before[i]) { here = before; break; }
        }

        var (iterations, mse, final) = Iterate();
        if (here != null)
        {
            var found = fitParams.Select(p => p.Value).ToArray();
            double lambdaFound = lambda;
            string stopFound = LastStopReason;
            for (int i = 0; i < here.Length; i++) fitParams[i].Value = here[i];
            lambda = lambdaStart;
            var (iterationsHere, mseHere, finalHere) = Iterate();
            if (mseHere < mse)
            {
                (iterations, mse, final) = (iterationsHere, mseHere, finalHere);
            }
            else
            {
                for (int i = 0; i < found.Length; i++) fitParams[i].Value = found[i];
                lambda = lambdaFound;
                LastStopReason = stopFound;
            }
        }

        LastIterations = iterations;
        LastFitErrors = ComputeParameterErrors(final);
        return Tuple.Create(fitParams.ToDictionary(p => p.Name, p => p.Value), mse);
    }

    // Stop after two consecutive accepted steps that are both tiny (scaled step < 1e-4) and gain almost nothing
    // (relative < 1e-6). The gradient norm is deliberately not a criterion: |Jᵀr| grows with the number of residual
    // rows and the parameters' units, so no fixed threshold works on large datasets (709-wavelength maps burned every
    // iteration); a small gradient still ends the fit through the tiny steps it produces.
    private const double StepTolerance = 1e-4;
    private const double GainTolerance = 1e-6;
    private const double MaxDamping = 1e12;

    private (int Iterations, double Mse, Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> Final) Iterate()
    {
        var current = ComputeModel(model, parallelWavelengths: true);
        double mse = ComputeMSE(current);
        int quietSteps = 0;
        LastStopReason = "iteration limit";

        int iter;
        for (iter = 0; iter < maxIterations; iter++)
        {
            cancel.ThrowIfCancellationRequested();
            UpdateAlphaAndBeta(ComputePartialsForwardParallel(current), current);
            SolveIncrements();
            cancel.ThrowIfCancellationRequested();   // before the trial evaluation (RunFit puts every value back)
            ApplyIncrements(temporary: true);

            var trial = ComputeModel(model, parallelWavelengths: true);
            double trialMse = ComputeMSE(trial);
            double gain = (mse - trialMse) / Math.Max(1e-12, mse);

            if (!(double.IsFinite(trialMse) && trialMse < mse))
            {
                ApplyIncrements(temporary: false, revert: true);
                quietSteps = 0;
                lambda = Math.Min(lambda * 5.0, MaxDamping);
                IterationReport?.Invoke(iter + 1, mse, false);
                // at the damping ceiling the steps are ~zero and nothing can be accepted any more: stuck for good
                if (lambda >= MaxDamping) { LastStopReason = "no further improvement"; break; }
                continue;
            }

            lambda = Math.Max(lambda / 3.0, 1e-8);
            bool quiet = ScaledStepInfNorm(da, fitParams) < StepTolerance && gain < GainTolerance;
            quietSteps = quiet ? quietSteps + 1 : 0;
            mse = trialMse;
            current = trial;
            NoteReached(mse);
            IterationReport?.Invoke(iter + 1, mse, true);
            if (quietSteps >= 2) { LastStopReason = "converged"; break; }
        }

        return (iter, mse, current);
    }

    /// <summary>Largest step component relative to its parameter's magnitude (at least 1).</summary>
    private static double ScaledStepInfNorm(MNVector step, List<FitParameter> fps)
    {
        double worst = 0.0;
        for (int i = 0; i < fps.Count; i++)
            worst = Math.Max(worst, Math.Abs(step[i]) / Math.Max(1.0, Math.Abs(fps[i].Value)));
        return worst;
    }

    /// <summary>
    /// Forward-difference step: 0.1 % of the value itself, with a small floor tied to the parameter's range (at most
    /// 1e-3) and an absolute floor of 1e-7. A step tied to the range instead (1e-4·(Max − Min)) is a 100 % change for a
    /// wide-range parameter such as an oscillator amplitude (range 0-1e4), which gave meaningless derivatives.
    /// </summary>
    private static double ChooseDiffStep(FitParameter fp, double x)
    {
        double fromValue = 1e-3 * Math.Abs(x);
        double fromRange = Math.Min(1e-6 * Math.Max(1e-12, fp.Max - fp.Min), 1e-3);
        return Math.Max(1e-7, Math.Max(fromValue, fromRange));
    }

    private static void SetSilentlyClamped(Parameter p, double v)
    {
        if (p == null) return;
        p.SetValueSilently(v < p.Min ? p.Min : v > p.Max ? p.Max : v);
    }

    /// <summary>A private model copy for one Jacobian thread, with its parameters in fit-list order.</summary>
    private sealed class DerivWorker
    {
        public ModelObject Model;
        public List<FitParameter> FitParams;
    }

    // Created once per RunFit and reused across iterations (cloning the model per iteration was costly).
    private ThreadLocal<DerivWorker> derivWorkers;

    private DerivWorker NewDerivWorker()
    {
        var copy = ModelClone.DeepClone(model);
        var byName = CollectAllParamsForModel(copy);
        var mine = new List<FitParameter>(fitParams.Count);
        foreach (var fp in fitParams)
            mine.Add(byName.TryGetValue(fp.Name, out var c) ? c : throw new InvalidOperationException($"Clone missing parameter '{fp.Name}'."));
        return new DerivWorker { Model = copy, FitParams = mine };
    }

    /// <summary>
    /// Jacobian of the model channels (rows laid out as in <see cref="FlattenResiduals"/>) by forward differences —
    /// backward when the forward step would leave the bounds. Columns run in parallel on per-thread model copies.
    /// Each column reuses the unperturbed layers' optical constants: a material parameter of layer L changes only L
    /// and above, a thickness changes none. With couplings, or a layer reading a layer above it, any layer may change,
    /// so everything is recomputed.
    /// </summary>
    private double[,] ComputePartialsForwardParallel(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> baseline)
    {
        int numWvl = wavelengths.Length;
        int numFit = fitParams.Count;
        int rowsPerAngle = RowsPerAngle;
        var J = new double[angles.Count * rowsPerAngle, numFit];
        if (numFit == 0) return J;

        var x0 = fitParams.Select(p => p.Value).ToArray();
        var workers = derivWorkers ??= new ThreadLocal<DerivWorker>(NewDerivWorker);

        var (baseN, baseNe, baseNQuad, baseNeQuad) =
            ComputeLayerConstants(model, ModelWavelengths(model), DoLedCorrection(model), null, null, null, null, 0);
        bool everything = HasCouplings(model) || HasForwardLayerReferences(model);
        int layers = model.Layers.Count;
        var firstChanged = new int[numFit];
        for (int i = 0; i < numFit; i++)
        {
            var fp = fitParams[i];
            firstChanged[i] = everything ? 0
                : fp.ParamKey == "Thickness" ? layers
                : Math.Max(0, fp.LayerIndex);
        }

        // Fewer columns than cores (a handful of parameters over many wavelengths): spare cores split each column's
        // wavelengths. Many columns (B-spline node fits): the columns alone fill the machine.
        int cores = Environment.ProcessorCount;
        bool splitWavelengths = numFit < cores;

        // A cancelled fit starts no further column (the ones under way finish) and the loop throws OperationCanceledException.
        Parallel.For(0, numFit, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(cores, numFit), CancellationToken = cancel }, col =>
        {
            var wk = workers.Value;
            for (int i = 0; i < numFit; i++) SetSilentlyClamped(wk.FitParams[i].Ref, x0[i]);

            var fp = wk.FitParams[col];
            double x = x0[col];
            double h = ChooseDiffStep(fp, x);
            bool forward = !(x + h > fp.Max);
            double moved = Math.Max(fp.Min, Math.Min(fp.Max, forward ? x + h : x - h));
            double dx = forward ? moved - x : x - moved;
            if (dx <= 0) return;
            SetSilentlyClamped(fp.Ref, moved);

            var shifted = ComputeModel(wk.Model, splitWavelengths, baseN, baseNe, baseNQuad, baseNeQuad, firstChanged[col]);
            double Slope(double at0, double at1) => (forward ? at1 - at0 : at0 - at1) / dx;

            if (fitMueller)
            {
                // rows as in MuellerResiduals: each measured element, as the measurement shows the model's
                var at0 = MuellerElements(baseline);
                var at1 = MuellerElements(shifted);
                if (at0 == null || at1 == null) return;
                int first = 0;
                foreach (var ang in angles)
                {
                    var a = at0[ang];
                    var b = at1[ang];
                    for (int k = 0; k < rowsPerAngle; k++)
                    {
                        int w = muellerRowW[k], e = muellerRowE[k];
                        J[first + k, col] = Slope(ModelElement(a[w], w, e), ModelElement(b[w], w, e));
                    }
                    first += rowsPerAngle;
                }
                return;
            }

            int row = 0;
            foreach (var ang in angles)
            {
                var a = baseline[ang];
                var b = shifted[ang];
                for (int w = 0; w < numWvl; w++)
                {
                    if (psiOnly)
                    {
                        J[row + w, col] = NCSfit ? Slope(a.Nmod[w], b.Nmod[w]) : Slope(a.psi[w], b.psi[w]);
                    }
                    else if (NCSfit)
                    {
                        J[row + w, col] = Slope(a.Nmod[w], b.Nmod[w]);
                        J[row + numWvl + w, col] = Slope(a.Cmod[w], b.Cmod[w]);
                        J[row + 2 * numWvl + w, col] = Slope(a.Smod[w], b.Smod[w]);
                        if (includeDepol) J[row + 3 * numWvl + w, col] = Slope(a.Dmod[w], b.Dmod[w]);
                    }
                    else
                    {
                        J[row + w, col] = Slope(a.psi[w], b.psi[w]);
                        J[row + numWvl + w, col] = Slope(a.delta[w], b.delta[w]);
                    }
                }
                row += rowsPerAngle;
            }
        });

        return J;
    }

    /// <summary>Zeroed normal equations and step buffers for <paramref name="size"/> fit variables.</summary>
    private void ResetLinearSystem(int size)
    {
        (alpha, beta, da) = (Matrix<double>.Build.Dense(size, size), MNVector.Build.Dense(size), MNVector.Build.Dense(size));
        lastApplied = new double[size];
    }

    /// <summary>JᵀJ and Jᵀr (r = measured − model), non-finite entries treated as 0. Undamped: SolveIncrements damps
    /// the diagonal-normalized system. (An absolute damping set by the stiffest parameter froze the others: a free
    /// Cauchy_X D held every thickness in place.)</summary>
    private void UpdateAlphaAndBeta(
        double[,] partials,
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
    {
        double[] r = NormalEquationResiduals(calc);
        int rows = r.Length;
        int n = fitParams.Count;

        var cols = new double[n][];
        for (int i = 0; i < n; i++)
        {
            var c = new double[rows];
            for (int d = 0; d < rows; d++) c[d] = Sanitize(partials[d, i]);
            cols[i] = c;
        }

        for (int i = 0; i < n; i++)
        {
            double b = 0.0;
            for (int d = 0; d < rows; d++) b += r[d] * cols[i][d];
            beta[i] = b;

            for (int j = i; j < n; j++)   // the products commute exactly, so the lower triangle mirrors the upper
            {
                double s = 0.0;
                for (int d = 0; d < rows; d++) s += cols[i][d] * cols[j][d];
                alpha[i, j] = s;
                alpha[j, i] = s;
            }
        }

        SanitizeInPlace(alpha);
        SanitizeInPlace(beta);
        SymmetrizeInPlace(alpha);
    }

    /// <summary>Sanitized measured − model per row for the normal equations: N (Psi for Psi-only data fitted in
    /// Psi/Delta mode) then C, S and depolarization, or Delta in Psi/Delta mode.</summary>
    private double[] NormalEquationResiduals(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
    {
        if (fitMueller) return MuellerResiduals(calc);

        int numWvl = wavelengths.Length;
        var r = new double[angles.Count * Comps * numWvl];
        int o = 0;
        foreach (var angle in angles)
        {
            var c = calc[angle];
            void Block(int at, double[] meas, double[] mod)
            {
                for (int w = 0; w < numWvl; w++) r[o + at * numWvl + w] = Sanitize(meas[w] - mod[w]);
            }

            if (psiOnly && !NCSfit) Block(0, measPsiByAngle[angle], c.psi);
            else Block(0, measNByAngle[angle], c.Nmod);

            if (!psiOnly)
            {
                if (NCSfit)
                {
                    Block(1, measCByAngle[angle], c.Cmod);
                    Block(2, measSByAngle[angle], c.Smod);
                    if (includeDepol) Block(3, measDepolByAngle[angle], c.Dmod);
                }
                else
                {
                    Block(1, measDeltaByAngle[angle], c.delta);
                }
            }
            o += Comps * numWvl;
        }
        return r;
    }

    private static double Sanitize(double v) => double.IsFinite(v) ? v : 0.0;

    private static void SanitizeInPlace(Matrix<double> m) => m.MapInplace(Sanitize, Zeros.Include);

    private static void SanitizeInPlace(MNVector v) => v.MapInplace(Sanitize, Zeros.Include);

    // the diagonal sanitized, each off-diagonal pair replaced by its (sanitized) mean
    private static void SymmetrizeInPlace(Matrix<double> a)
    {
        int n = a.RowCount;
        for (int i = 0; i < n; i++) a[i, i] = Sanitize(a[i, i]);
        for (int j = 1; j < n; j++)
            for (int i = 0; i < j; i++)
            {
                double mean = 0.5 * (Sanitize(a[i, j]) + Sanitize(a[j, i]));
                a[i, j] = mean;
                a[j, i] = mean;
            }
    }

    /// <summary>
    /// Solves (Â + μI)z = b̂ for the step, where Â = D⁻¹(JᵀJ)D⁻¹ and b̂ = D⁻¹Jᵀr with D = sqrt(diag JᵀJ), then
    /// δ = D⁻¹z. μ starts at the damping λ and grows ×10 while the Cholesky factorization fails (up to 8 tries); after
    /// that an SVD solve, and as a last resort a tiny gradient step. λ takes the μ that was used.
    /// </summary>
    private void SolveIncrements()
    {
        int n = fitParams.Count;
        if (n == 0)
        {
            da = DenseVector.Create(0, 0.0);
            return;
        }

        // Marquardt's scaling D = sqrt(diag JᵀJ), floored so a dead column can't divide by zero
        var d = new double[n];
        for (int i = 0; i < n; i++) d[i] = Math.Sqrt(Math.Max(1e-30, Sanitize(alpha[i, i])));

        var a = Matrix<double>.Build.Dense(n, n, (i, j) => Sanitize(alpha[i, j] / (d[i] * d[j])));
        var b = MNVector.Build.Dense(n, i => Sanitize(beta[i] / d[i]));
        for (int j = 1; j < n; j++)
            for (int i = 0; i < j; i++)
            {
                double mean = 0.5 * (a[i, j] + a[j, i]);
                a[i, j] = mean;
                a[j, i] = mean;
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
            catch { z = b.Clone().Multiply(1e-6); }
        }

        da = DenseVector.Build.Dense(n);
        for (int i = 0; i < n; i++) da[i] = z[i] / d[i];
        lambda = mu;
    }

    /// <summary>Applies the step (each component capped at a quarter of the parameter's range, the result clamped to
    /// its bounds) and remembers what was applied — or, with <paramref name="revert"/>, takes it back.</summary>
    private void ApplyIncrements(bool temporary, bool revert = false)
    {
        if (fitParams == null || fitParams.Count == 0) return;

        for (int i = 0; i < fitParams.Count; i++)
        {
            var fp = fitParams[i];
            if (revert)
            {
                fp.Value = fp.Value - lastApplied[i];
                lastApplied[i] = 0.0;
                continue;
            }

            double before = fp.Value;
            double cap = 0.25 * Math.Max(1e-12, fp.Max - fp.Min);
            fp.Value = before + Math.Max(-cap, Math.Min(cap, da[i]));
            lastApplied[i] = fp.Value - before;
        }
    }
}
