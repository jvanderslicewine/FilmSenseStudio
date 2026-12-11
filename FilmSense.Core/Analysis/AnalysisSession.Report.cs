#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// One analyzed point evaluated at its current values: the fitted parameters (result keys), their 90 % confidence
/// limits, the RMSE, and the evaluated model copy (single-sample) or sample copies (multi-sample).
/// </summary>
public sealed record PointEvaluation(
    IReadOnlyDictionary<string, double> Values,
    IReadOnlyDictionary<string, double> Errors,
    double Mse,
    IReadOnlyDictionary<string, double> PerSampleMse,
    ModelObject Model,
    IReadOnlyList<SampleEntry> Samples);

/// <summary>The data and model of one map point or dynamic time slice, as its fit left it.</summary>
public sealed record PointSetup(EllipsometryData Data, ModelObject Model, bool Fitted, bool UseRange);

// Read-only access for the Analysis Report: everything here works on copies and never changes the live session.
public sealed partial class AnalysisSession
{
    private const int MaxMsaHistory = 20;

    /// <summary>Completed multi-sample analyses, oldest first (survives loading other data; saved with the project).</summary>
    public List<MsaRecord> MsaHistory { get; } = new();

    /// <summary>
    /// Records a finished multi-sample fit: the shared parameters (by their key in the sample models, tied to the fit's
    /// result names by reference so graded / anisotropic / EMA names line up), their values and 90 % limits, and the
    /// RMSEs. A re-run of the same analysis replaces its earlier record.
    /// </summary>
    private void RecordMsa(List<SampleEntry> samples, OptimizeMSA msa, double fitDiff)
    {
        var names = msa.LastVariableNames;
        var rec = new MsaRecord
        {
            Time = DateTime.Now,
            Samples = samples.Select(s => s.Label ?? string.Empty).ToList(),
            FitDiff = fitDiff,
            PerSampleFitDiff = msa.LastPerSampleMse.ToDictionary(kv => kv.Key, kv => kv.Value),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in samples)
        {
            if (s.Model == null) continue;
            foreach (var (key, fp) in Optimize.CollectAllParamsForModel(s.Model))
            {
                if (!names.TryGetValue(fp.Ref, out string resultName) || !seen.Add(resultName)) continue;
                bool perSample = resultName.EndsWith("]", StringComparison.Ordinal);
                var p = new MsaParam
                {
                    Key = perSample ? $"{key} [{s.Label}]" : key,
                    ResultName = resultName,
                    ParamName = fp.Ref.Name ?? string.Empty,
                    Display = FriendlyParameterName(perSample ? $"{key} [{s.Label}]" : key),
                    Value = fp.Ref.Value,
                    Error = msa.LastFitErrors.TryGetValue(resultName, out double e) ? e : double.NaN,
                };
                (perSample ? rec.PerSample : rec.Shared).Add(p);
            }
        }

        if (rec.Shared.Count == 0 && rec.PerSample.Count == 0) return;
        MsaHistory.RemoveAll(r => r.SameAnalysis(rec));
        MsaHistory.Add(rec);
        while (MsaHistory.Count > MaxMsaHistory) MsaHistory.RemoveAt(0);
    }

    /// <summary>The model curves for <paramref name="meas"/>: on the measured grid, or (<paramref name="smooth"/>) on the
    /// dense Smooth Plot grid (null when that cannot be built).</summary>
    public static EllipsometryData ComputeModelCurves(EllipsometryData meas, ModelObject model, bool smooth)
    {
        if (meas == null || model == null || model.Layers.Count == 0) return null;
        if (smooth) return ComputeSmoothGenerated(meas, model);
        return BuildGenerated(meas, new Optimize(meas, model, maxIter: 1).ComputeModel(), model);
    }

    /// <summary>Model reflectance or transmittance at the measured wavelengths and angles of an intensity sample
    /// (unpolarized: one array per angle; polarized: the p and s arrays per angle), as the Graphs overlay computes it.</summary>
    public static IntensityData ComputeIntensityModel(IntensityData d, ModelObject m, bool transmission)
    {
        if (d == null || m == null || m.Layers.Count == 0) return null;
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        if (d.IsPolarized)
        {
            var calcPol = transmission
                ? Optimize.ComputePolarizedTransmittance(m, d.Wavelengths, angles)
                : Optimize.ComputePolarizedReflectance(m, d.Wavelengths, angles, m.LedCorrectionEnabled, d.LedLineshapes);
            return BuildGeneratedPolarizedIntensity(d, calcPol);
        }

        var calc = transmission
            ? Optimize.ComputeTransmittance(m, d.Wavelengths, angles)
            : Optimize.ComputeReflectance(m, d.Wavelengths, angles, m.LedCorrectionEnabled, d.LedLineshapes);
        return BuildGeneratedIntensity(d, calc);
    }

    /// <summary>
    /// Optical constants of layer <paramref name="idx"/> of <paramref name="model"/> at <paramref name="wl"/> (nm),
    /// as the n/k plot computes them: through the stack (so coupled / EMA layers resolve), and for an anisotropic
    /// layer the in-plane (XY) and out-of-plane (Z) constants.
    /// </summary>
    public static (double[] N, double[] K, double[] NZ, double[] KZ) ComputeLayerOptical(ModelObject model, int idx, double[] wl)
    {
        var material = model.Layers[idx].Material;
        if (material is UniaxialModel uni)
        {
            var (n0, k0, _) = uni.CalculateOpticalConstants(wl);
            var (nz, kz, _) = uni.CalculateExtraordinaryOpticalConstants(wl);
            return (n0, k0, nz, kz);
        }

        var (n, k) = ComputeLayerNkWithContext(model, idx, wl);
        return (n, k, null, null);
    }

    /// <summary>A biaxial layer's y′ constants at <paramref name="wl"/> (nm), which <see cref="ComputeLayerOptical"/>'s
    /// first pair (then its X values) and Z pair leave out; null for any other layer.</summary>
    public static (double[] N, double[] K)? ComputeLayerOpticalY(ModelObject model, int idx, double[] wl)
    {
        if (model.Layers[idx].Material is not UniaxialModel { Biaxial: true } uni) return null;
        var (n, k, _) = uni.CalculateYOpticalConstants(wl);
        return (n, k);
    }

    /// <summary>The wavelength grid (nm) the n/k plot uses, for every kind of layer: 2 nm over the measured range. A
    /// tabulated layer too: on the measured wavelengths alone an FS-8 plot of a 200-point file is 8 straight segments.</summary>
    public static double[] OpticalGrid(double[] measured) =>
        measured is { Length: > 1 } ? BuildGrid(measured.Min(), measured.Max(), 2.0) : BuildOpticalGrid();

    /// <summary>
    /// Evaluates <paramref name="data"/> against a copy of <paramref name="model"/> without moving any value
    /// (<paramref name="maxIter"/> 0): the fitted parameters' values, their 90 % limits from the fit Jacobian at those
    /// values (the same calculation as after a fit), and the RMSE. With <paramref name="maxIter"/> &gt; 0 the copy is
    /// fit first. Thread-safe on its own copy.
    /// </summary>
    public static PointEvaluation EvaluatePoint(EllipsometryData data, ModelObject model, bool useRange, int maxIter = 0)
    {
        var clone = ModelClone.DeepClone(model);
        if (maxIter == 0)
            foreach (var fp in Optimize.CollectAllParamsForModel(clone).Values)
                fp.Ref.Increment = 0;
        var opt = new Optimize(data, clone, maxIter: maxIter, useRangeFilter: useRange);
        var r = opt.RunFit(gridSearchStart: maxIter > 0);
        return new PointEvaluation(r.Item1, opt.LastFitErrors, r.Item2, null, clone, null);
    }

    private bool VisibleRangeSet =>
        double.IsFinite(VisibleRangeMin) && double.IsFinite(VisibleRangeMax) && VisibleRangeMax > VisibleRangeMin;

    /// <summary>
    /// The current single-sample or multi-sample fit evaluated at its current values (copies only; the live model is
    /// not touched): values, 90 % limits, RMSE and, for a multi-sample fit, the per-sample RMSEs and the
    /// evaluated sample copies. Null when there is nothing to evaluate.
    /// </summary>
    public async Task<PointEvaluation> EvaluateCurrentFitAsync()
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0) return null;
        bool useRange = VisibleRangeSet;

        if (UseMsaPath)
        {
            var clones = CloneFitSamplesForValidation();
            if (clones == null) return null;
            return await Task.Run(() =>
            {
                var msa = new OptimizeMSA(clones, maxIter: 0, useRangeFilter: useRange);
                var r = msa.RunFit();
                int active = Math.Max(0, clones.FindIndex(c => c.Label == Store.ActiveSample?.Label));
                return new PointEvaluation(r.Item1, msa.LastFitErrors, r.Item2, msa.LastPerSampleMse, clones[active].Model, clones);
            });
        }

        if (MeasuredData == null) return null;
        var data = MeasuredData;
        var model = ModelClone.DeepClone(Model);
        return await Task.Run(() => EvaluatePoint(data, model, useRange));
    }

    /// <summary>Map point <paramref name="index"/>'s data and model: a copy of the model the map fit started from with
    /// that point's fitted values applied (<see cref="PointSetup.Fitted"/> false when the app's map fit has not
    /// produced a result for it; the model is then a copy of the current model).</summary>
    public PointSetup MapPointSetup(int index)
    {
        var map = CurrentMap;
        if (map == null || index < 0 || index >= map.Points.Count) return null;

        var model = ModelClone.DeepClone(map.FitModel ?? Model);
        bool fitted = false;
        if (map.HasAppFitResults && index < map.FitResultValues.Count && map.FitResultValues[index] is { } vals)
        {
            var pars = Optimize.CollectAllParamsForModel(model);
            for (int k = 0; k < map.FitResultNames.Count && k < vals.Length; k++)
                if (double.IsFinite(vals[k]) && pars.TryGetValue(map.FitResultNames[k], out var fp))
                    fp.Ref.SetValueSilently(vals[k]);
            Optimize.ApplyCouplings(model);
            fitted = map.FitMse != null && index < map.FitMse.Count && double.IsFinite(map.FitMse[index]);
        }

        // As the map fit (FitOneMapPoint): the Fit button's window and unticked LEDs.
        var data = map.ToEllipsometryData(index);
        data.SelectedRange = new DisplayedRange
        {
            MinWavelength = VisibleRangeMin, MaxWavelength = VisibleRangeMax, ExcludedWavelengths = ExcludedWavelengths.ToList(),
        };
        return new PointSetup(data, model, fitted, VisibleRangeSet);
    }

    /// <summary>Dynamic time point <paramref name="index"/>'s slice and model: a copy of the model the dynamic fit started
    /// from with that time point's values applied (<see cref="PointSetup.Fitted"/> false without a dynamic fit).</summary>
    public PointSetup DynamicPointSetup(int index)
    {
        var full = CurrentDynamic;
        if (full?.DynamicTimes is not { Length: > 0 } times || index < 0 || index >= times.Length) return null;

        var res = _dynamicFitResults;
        var model = ModelClone.DeepClone(res?.FitModel ?? Model);
        bool fitted = false;
        if (res != null && res.Count == times.Length)
        {
            ApplyDynamicPoint(res, model, index);
            Optimize.ApplyCouplings(model);
            fitted = res.Series.TryGetValue("RMSE", out var fd) && index < fd.Length && double.IsFinite(fd[index]);
        }

        return new PointSetup(BuildDynamicSlice(full, index), model, fitted, VisibleRangeSet);
    }
}
