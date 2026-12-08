using System.Diagnostics;
using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSense.Sdk;

/// <summary>A fitted parameter: its value and its 90 % error bar (NaN when not determined), with what else the fit
/// knows about it.</summary>
public sealed record FittedParameter(string Key, double Value, double Error)
{
    /// <summary>The name FS Studio shows ("Thickness", "A", "Amp").</summary>
    public string Name { get; init; } = "";
    public string Unit { get; init; } = "";
    /// <summary>The layer number (null for a model-wide parameter).</summary>
    public int? Layer { get; init; }
    /// <summary>The value before the fit.</summary>
    public double StartValue { get; init; } = double.NaN;
    /// <summary>The fit range.</summary>
    public double Min { get; init; } = double.NegativeInfinity;
    public double Max { get; init; } = double.PositiveInfinity;
    /// <summary>True when the fit ended at the edge of the range (the result is the bound, not a minimum).</summary>
    public bool AtLimit => Value <= Min + 1e-9 * Math.Max(1, Math.Abs(Min)) || Value >= Max - 1e-9 * Math.Max(1, Math.Abs(Max));
    /// <summary>How much the data moves per unit change of the parameter (RMS over N, C, S at all wavelengths);
    /// × a step × 1000 = the RMSE change that step causes. Near zero: the data cannot see this parameter.</summary>
    public double Sensitivity { get; init; } = double.NaN;
}

/// <summary>
/// The result of a fit. The model passed in holds the fitted values afterwards. RMSE is Film Sense's goodness-of-fit
/// number: the root-mean-square difference between measured and modelled N, C and S, scaled ×1000 (0.222 = an RMS
/// difference of 0.000222); lower is better.
/// <para>Statistics: <see cref="Covariance"/> and <see cref="Correlation"/> are m×m arrays whose rows and columns are in
/// the order of <see cref="Parameters"/>. The covariance is (JᵀJ)⁻¹·χ²/(N−m) at the solution, so a parameter's 90 %
/// error bar is 1.65·√Cᵢᵢ.</para>
/// </summary>
public sealed record FitResult(double Rmse, IReadOnlyList<FittedParameter> Parameters)
{
    /// <summary>The RMSE before the fit.</summary>
    public double RmseBefore { get; init; } = double.NaN;
    /// <summary>Levenberg-Marquardt iterations taken.</summary>
    public int Iterations { get; init; }
    /// <summary>Why the fit stopped: "converged" (steps and gain became negligible), "no further improvement" (no step
    /// could lower the RMSE: at a minimum), "iteration limit" (stopped early: fit again or allow more iterations) or "no
    /// parameters to fit".</summary>
    public string StopReason { get; init; } = "";
    /// <summary>True when the fit reached a minimum (it did not stop at the iteration limit).</summary>
    public bool Converged => StopReason is "converged" or "no further improvement";
    /// <summary>Parameter covariance, m×m, rows and columns in <see cref="Parameters"/> order (null when not available).</summary>
    public double[,]? Covariance { get; init; }
    /// <summary>Parameter correlation ρᵢⱼ = Cᵢⱼ/√(CᵢᵢCⱼⱼ), m×m in <see cref="Parameters"/> order. |ρ| near 1: the two
    /// parameters trade against each other and the data does not determine them independently.</summary>
    public double[,]? Correlation { get; init; }
    /// <summary>χ²: the sum of squared N, C, S differences at the solution (unscaled).</summary>
    public double ChiSquare { get; init; } = double.NaN;
    /// <summary>Data points in the fit (N, C, S × wavelengths × angles).</summary>
    public int Points { get; init; }
    /// <summary>Points − fitted parameters.</summary>
    public int DegreesOfFreedom { get; init; }
    /// <summary>χ²/(N−m) for a noise of 0.001 per point (the noise behind RMSE's ×1000 scale): about 1 for a fit at
    /// the instrument noise.</summary>
    public double ReducedChiSquare => DegreesOfFreedom > 0 ? ChiSquare / 1e-6 / DegreesOfFreedom : double.NaN;
    /// <summary>How long the fit took.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Parameter pairs whose correlation is at least <paramref name="threshold"/> in size, strongest first.</summary>
    public IReadOnlyList<(string A, string B, double Rho)> StronglyCorrelated(double threshold = 0.9)
    {
        var list = new List<(string, string, double)>();
        if (Correlation is not { } rho) return list;
        for (int i = 0; i < Parameters.Count; i++)
            for (int j = i + 1; j < Parameters.Count; j++)
                if (Math.Abs(rho[i, j]) >= threshold) list.Add((Parameters[i].Key, Parameters[j].Key, rho[i, j]));
        return list.OrderByDescending(x => Math.Abs(x.Item3)).ToList();
    }
}

/// <summary>The model on a dense wavelength grid (<see cref="Fitting.CalculateSmooth"/>): wavelengths in nm.</summary>
public sealed record SmoothCurve(double[] Wavelengths, double[] N, double[] C, double[] S);

/// <summary>The result of an n,k fit (<see cref="Fitting.FitNk"/>): the RMSE before and after, and the fitted n and k at
/// each measured wavelength (nm).</summary>
public sealed record NkFitResult(double RmseBefore, double Rmse, double[] Wavelengths, double[] N, double[] K);

/// <summary>Model calculation and fitting.</summary>
public static class Fitting
{
    /// <summary>Fits the model's fitted parameters (those with Fit = true) to the measurement. The model is updated in
    /// place; the result has the values, error bars and the fit statistics.</summary>
    /// <param name="verbose">Receives what the fit is doing, a line at a time: what is fitted, each iteration's RMSE and
    /// values, the outcome (for example <c>Console.WriteLine</c>). Called on the fitting thread.</param>
    public static FitResult Fit(FilmModel model, Measurement measurement, int maxIterations = 100, Action<string>? verbose = null)
    {
        Guard.Enter();
        var all = Optimize.CollectAllParamsForModel(model.Model);
        var start = all.ToDictionary(kv => kv.Key, kv => kv.Value.Value);
        var sw = Stopwatch.StartNew();
        var pre = new Optimize(measurement.Data, model.Model, maxIter: 1, forwardOnly: true);
        double before = pre.ComputeMSE(pre.ComputeModel());   // a separate calculation: the fit runs exactly as always
        var opt = new Optimize(measurement.Data, model.Model, maxIterations);
        if (verbose != null)
        {
            var toFit = all.Values.Where(p => p.Fit && string.IsNullOrEmpty(p.Ref.CoupledTo)).ToList();
            verbose(toFit.Count == 0
                ? $"Nothing is set to fit; RMSE {before:0.000}."
                : $"Fitting {toFit.Count} parameter{(toFit.Count == 1 ? "" : "s")} ({string.Join(", ", toFit.Select(p => p.Name))}) " +
                  $"to {measurement.Wavelengths.Count} wavelengths × {measurement.AnglesOfIncidence.Count} angle(s); RMSE {before:0.000}.");
            string Values() => string.Join(", ", toFit.Select(p => $"{p.Name} {p.Ref.Value:G5}"));
            bool quiet = false;   // a run of rejected steps (the step shrinking at the minimum) says so once
            opt.IterationReport = (i, mse, accepted) =>
            {
                if (accepted) { quiet = false; verbose($"Iteration {i}: RMSE {mse:0.000}   ({Values()})"); }
                else if (!quiet) { quiet = true; verbose($"Iteration {i}: no improvement; trying smaller steps…"); }
            };
        }
        var (values, rmse) = opt.RunFit();
        sw.Stop();
        verbose?.Invoke($"Done: RMSE {rmse:0.000} after {opt.LastIterations} iterations ({opt.LastStopReason}), {sw.Elapsed.TotalSeconds:0.00} s.");

        // the statistics' order (the fit's own) for the parameter list, so the matrices line up with it
        var order = opt.LastFitCovariance?.Names ?? values.Keys.ToArray();
        var errors = opt.LastFitErrors;
        var sens = opt.LastFitSensitivity;
        var fitted = order.Where(values.ContainsKey).Select(key =>
        {
            var rec = all.TryGetValue(key, out var fp) ? FilmModel.ToRecord(model.Model, fp) : null;
            return new FittedParameter(key, values[key], errors.TryGetValue(key, out var e) ? e : double.NaN)
            {
                Name = rec?.Name ?? key,
                Unit = rec?.Unit ?? "",
                Layer = rec?.Layer,
                StartValue = start.TryGetValue(key, out var s0) ? s0 : double.NaN,
                Min = rec?.Min ?? double.NegativeInfinity,
                Max = rec?.Max ?? double.PositiveInfinity,
                Sensitivity = sens.TryGetValue(key, out var sv) ? sv : double.NaN,
            };
        }).ToList();

        model.NotifyChanged();
        return new FitResult(rmse, fitted)
        {
            RmseBefore = before,
            Iterations = opt.LastIterations,
            StopReason = opt.LastStopReason,
            Covariance = opt.LastFitCovariance?.Cov,
            Correlation = opt.LastFitCorrelation?.Rho,
            ChiSquare = opt.LastFitChi2,
            Points = opt.LastFitRows,
            DegreesOfFreedom = opt.LastFitDegreesOfFreedom,
            Duration = sw.Elapsed,
        };
    }

    /// <summary>
    /// FS Studio's Raw NK Fit: fits the n and k of layer <paramref name="layer"/> at each measured wavelength, with its
    /// thickness and everything else in the model held. The layer's material becomes the fitted table (named
    /// "Tabulated"). With LED data the n and k at the measured wavelengths are fitted against the data averaged over
    /// each LED's band, started from the layer's own values there; between the measured wavelengths the fitted layer
    /// is a smooth curve through them (a natural cubic spline). A finely tabulated layer, such as reference n and k,
    /// keeps its own shape between them, so a table that already describes the film stays as it is. The model's
    /// options (non-uniformity, angle spread, backside light, and the depolarization when
    /// <see cref="ModelOptions.FitDepolarization"/> is on) are used as they are set. Start from a model whose layer is
    /// close, such as a fitted dispersion model: its values decide which solution is found, and the thickness is held.
    /// </summary>
    /// <param name="layer">The layer's number (the substrate 0, the films 1, 2, … upward); not the roughness layer.</param>
    /// <param name="verbose">Receives what the fit is doing, a line at a time. Called on the fitting thread.</param>
    public static NkFitResult FitNk(FilmModel model, Measurement measurement, int layer, Action<string>? verbose = null)
    {
        Guard.Enter();
        var target = model.Layer(layer);
        if (target.IsRoughness) throw new ArgumentException("The roughness layer mixes the layer below it with void; fit that layer's n and k.", nameof(layer));
        var m = model.Model;
        if (m.IsTransmissionEllipsometry) throw new NotSupportedException("The n,k fit needs reflection ellipsometry data.");
        int index = m.Layers.IndexOf(target.Layer);
        if (index < 0) throw new ArgumentException("The n,k fit works on the front layers, not on a backside film.", nameof(layer));
        var data = measurement.Data;

        double before = Rmse(model, measurement);
        verbose?.Invoke($"Fitting n and k of layer {layer} ({target.Name}) at {data.Wavelengths.Length} wavelengths; RMSE {before:0.000}.");
        var options = (m.ThicknessNonUniformityEnabled, m.AngleSpreadEnabled, m.IncludeBacksideReflection, m.IncludeDepolarization);
        var working = ModelClone.DeepClone(m);
        working.ThicknessNonUniformityEnabled = false;
        working.AngleSpreadEnabled = false;
        working.IncludeBacksideReflection = false;
        working.IncludeDepolarization = false;
        var table = OpticalConstantExtractor.RawNkFit(working, data, Array.Empty<IntensityData>(),
                        Array.Empty<(EllipsometryData Data, ModelObject Model)>(), index, data.Wavelengths.Min(), data.Wavelengths.Max(), options, verbose)
                    ?? throw new InvalidOperationException("The n,k fit found no n and k that fit the data.");

        m.Layers[index].Material = table;
        m.Layers[index].Name = LayerFactory.FormatName(m.Layers[index].IsSubstrate, "Tabulated");
        model.NotifyChanged();
        double after = Rmse(model, measurement);
        var nk = table.CalculateOpticalConstants(data.Wavelengths);
        verbose?.Invoke($"Done: RMSE {after:0.000}.");
        return new NkFitResult(before, after, data.Wavelengths.ToArray(), nk.n, nk.k);
    }

    /// <summary>The RMSE of the model as it stands (no fitting).</summary>
    public static double Rmse(FilmModel model, Measurement measurement)
    {
        Guard.Enter();
        var opt = new Optimize(measurement.Data, model.Model, maxIter: 1, forwardOnly: true);
        return opt.ComputeMSE(opt.ComputeModel());
    }

    /// <summary>
    /// FS Studio's Smooth plot: the model's N, C and S on a 1 nm grid across the measurement's range, at angle
    /// <paramref name="angleIndex"/>. With the instrument's LED bandwidths interpolated between the LEDs, so the curve
    /// passes exactly through the fitted model at each measured wavelength (the measured points sit on it when the fit
    /// is good). Null when it can't be computed.
    /// </summary>
    public static SmoothCurve? CalculateSmooth(FilmModel model, Measurement measurement, int angleIndex = 0)
    {
        Guard.Enter();
        var d = FilmSenseStudio.Analysis.AnalysisSession.ComputeSmoothGenerated(measurement.Data, model.Model);
        if (d == null) return null;
        double aoi = measurement.Data.AnglesOfIncidence[angleIndex];
        int i = d.AnglesOfIncidence.IndexOf(aoi);
        if (i < 0) i = Math.Min(angleIndex, d.N.Count - 1);
        return i < 0 ? null : new SmoothCurve(d.Wavelengths.ToArray(), d.N[i], d.C[i], d.S[i]);
    }

    /// <summary>The model's N, C and S at the measurement's wavelengths and angle <paramref name="angleIndex"/>.</summary>
    public static (double[] N, double[] C, double[] S) Calculate(FilmModel model, Measurement measurement, int angleIndex = 0)
    {
        Guard.Enter();
        var opt = new Optimize(measurement.Data, model.Model, maxIter: 1, forwardOnly: true);
        var calc = opt.ComputeModel();
        var aoi = measurement.Data.AnglesOfIncidence[angleIndex];
        var r = calc[aoi];
        return (r.Nmod, r.Cmod, r.Smod);
    }
}
