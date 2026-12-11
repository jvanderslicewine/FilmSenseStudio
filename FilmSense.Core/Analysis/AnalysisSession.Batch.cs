#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

// Re-analysis of other datasets with one model (the Data Export window): everything here fits copies and never
// changes the live session.
public sealed partial class AnalysisSession
{
    /// <summary>
    /// What a batch re-analysis fits with: the model every dataset starts from (never changed: each fit works on a
    /// copy), the fit window with the unticked LEDs (unset = every wavelength), and whether the LED bandwidth
    /// correction follows each dataset (on for Film Sense data, as opening a data file sets it) or stays as the model
    /// has it.
    /// </summary>
    public sealed record BatchSetup(ModelObject Model, DisplayedRange Range, bool LedFromData);

    /// <summary>One dataset's batch result: the fitted parameters (result keys, in fit order) with their values and
    /// the RMSE; <see cref="Error"/> says why a dataset could not be fitted (then there are no values).</summary>
    public sealed record BatchPointResult(IReadOnlyList<string> Names, double[] Values, double Rmse, string Error);

    /// <summary>One map's batch result: the fitted parameters (result keys, in fit order), every point's values (null
    /// for a point a cancel left unfitted; NaN values for a point that could not be fitted) and RMSE (NaN likewise),
    /// and how many points were fitted.</summary>
    public sealed record BatchMapResult(IReadOnlyList<string> Names, double[][] Values, double[] Rmse, int Fitted);

    /// <summary>
    /// The Analysis window's model and fit window for a batch re-analysis: a copy of the model as it stands, and the
    /// window and unticked LEDs the Fit button fits on. In multi-sample mode the copy is what leaving that mode
    /// leaves (see <see cref="ClearStoreForSingle"/>): what it takes from the other samples becomes its own and,
    /// after a multi-sample fit, the parameters that fit shared are fixed. The LED correction stays as the model has
    /// it when the Analysis window's data is Film Sense data (then it is the user's setting for such data), and
    /// follows each dataset otherwise. Null, with the reason in <paramref name="why"/>, when there is no sample
    /// model to analyze with. Call on the UI thread.
    /// </summary>
    public BatchSetup CurrentBatchSetup(out string why)
    {
        why = null;
        if (IsBusy) why = BusyMessage;
        else if (IsSystemMode) why = "The Analysis window is in System Model mode: it has no sample model.";
        else if (IsElementMode) why = "The Analysis window holds a retarder or polarizer model, which fits Mueller matrix data only.";
        else if (Model == null || Model.Layers.Count == 0) why = "There is no model in the Analysis window.";
        if (why != null) return null;

        var copy = ModelClone.DeepClone(Model);
        if (Store.Count > 1)
        {
            DetachFromOtherSamples(copy);
            if (_msaFitInMultiSample)
                foreach (var fp in Optimize.CollectAllParamsForModel(copy).Values)
                    if (fp.Ref.Fit && !fp.Ref.IsMSA && string.IsNullOrEmpty(fp.Ref.CoupledTo)) fp.Ref.Fit = false;
        }

        bool ledData = MeasuredData?.LedLineshapes is { Count: > 0 };
        return new BatchSetup(copy, SliceFitRange(), LedFromData: !ledData);
    }

    /// <summary>
    /// Fits one dataset as the Fit button fits it, on a copy of <paramref name="setup"/>'s model: the bounds widened
    /// to the starting values, then up to five passes until the RMSE settles (the starting-value search on the first
    /// pass only). Every dataset starts from the same values, so a result does not depend on the datasets before it.
    /// The dataset's fit window is set to the setup's. Safe off the UI thread.
    /// </summary>
    public static BatchPointResult FitDataCopy(EllipsometryData data, BatchSetup setup, CancellationToken ct = default)
    {
        try
        {
            var model = ModelClone.DeepClone(setup.Model);
            if (setup.LedFromData) model.LedCorrectionEnabled = data.LedLineshapes is { Count: > 0 };
            EnsureBoundsIncludeValues(model);
            data.SelectedRange = setup.Range ?? new DisplayedRange();

            // As FitAsync: a single pass does not fully converge correlated parameters.
            const int MaxPasses = 5;
            const double RelTol = 0.002;
            double prevMse = double.NaN;
            Tuple<Dictionary<string, double>, double> result = null;
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                if (pass > 0 && ct.IsCancellationRequested) break;
                var opt = new Optimize(data, model, maxIter: 100, useRangeFilter: true);
                result = opt.RunFit(gridSearchStart: pass == 0);
                if (double.IsFinite(prevMse) && !(result.Item2 < prevMse * (1 - RelTol))) break;
                prevMse = result.Item2;
            }

            return new BatchPointResult(result.Item1.Keys.ToList(), result.Item1.Values.ToArray(), result.Item2, null);
        }
        catch (Exception ex)
        {
            AppLog.Error("Batch fit of a dataset failed", ex);
            return new BatchPointResult(Array.Empty<string>(), Array.Empty<double>(), double.NaN, ex.Message);
        }
    }

    /// <summary>
    /// <see cref="FitDataCopy"/> for every dataset, over the cores. <paramref name="progress"/> gets (done, total) on
    /// a worker thread. A cancel between datasets leaves the rest null.
    /// </summary>
    public static BatchPointResult[] FitDataCopies(IReadOnlyList<EllipsometryData> data, BatchSetup setup,
        Action<int, int> progress = null, CancellationToken ct = default)
    {
        int n = data.Count;
        var results = new BatchPointResult[n];
        int done = 0;
        var po = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, Math.Max(1, n)),
            CancellationToken = ct,
        };
        try
        {
            Parallel.For(0, n, po, i =>
            {
                results[i] = FitDataCopy(data[i], setup, ct);
                progress?.Invoke(Interlocked.Increment(ref done), n);
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled between datasets: keep whatever completed.
        }

        return results;
    }

    /// <summary>
    /// Fits every point of <paramref name="map"/> as the Analysis window's map fit does (<see cref="FitMapAsync"/>),
    /// on copies: point 0 first from the setup's values, then the other points over the cores, each worker
    /// warm-starting from its previous point. The map itself is not changed (its stored and app-fit results stay).
    /// <paramref name="progress"/> gets (points done, points) on a worker thread. A cancel keeps the points already
    /// fitted. Safe off the UI thread.
    /// </summary>
    public static BatchMapResult FitMapCopy(MapData map, BatchSetup setup, Action<int, int> progress = null,
        CancellationToken ct = default)
    {
        int n = map?.Points.Count ?? 0;
        if (n == 0) return new BatchMapResult(Array.Empty<string>(), Array.Empty<double[]>(), Array.Empty<double>(), 0);

        var pointData = Enumerable.Range(0, n).Select(map.ToEllipsometryData).ToArray();
        var model = ModelClone.DeepClone(setup.Model);
        if (setup.LedFromData) model.LedCorrectionEnabled = pointData[0].LedLineshapes is { Count: > 0 };
        var range = setup.Range ?? new DisplayedRange();

        var entries = new MapPointFit[n];
        entries[0] = FitOneMapPoint(pointData[0], 0, model, range);
        progress?.Invoke(1, n);

        int workers = Math.Clamp(Environment.ProcessorCount - 1, 1, n);
        if (n > 1 && !ct.IsCancellationRequested)
            FitRemainingMapPoints(pointData, entries, model, range, workers, c => progress?.Invoke(c, n), ct);

        // The names come from the first point that fitted (as the map fit).
        var names = new List<string>();
        if (entries.FirstOrDefault(e => e?.Vals.Count > 0) is { } named) names.AddRange(named.Vals.Keys);

        var values = new double[n][];
        var rmse = new double[n];
        int fitted = 0;
        for (int i = 0; i < n; i++)
        {
            rmse[i] = double.NaN;
            var e = entries[i];
            if (e == null) continue;
            var vals = new double[names.Count];
            for (int k = 0; k < vals.Length; k++)
                vals[k] = e.Vals.TryGetValue(names[k], out double v) ? v : double.NaN;
            values[i] = vals;
            rmse[i] = e.Mse;
            fitted++;
        }

        progress?.Invoke(fitted, n);
        return new BatchMapResult(names, values, rmse, fitted);
    }
}
