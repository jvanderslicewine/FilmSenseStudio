using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>A single result row shown in the Results panel: compact name ("Amp1.2"), value, ±90%
/// confidence limit (1.65-sigma, FS-1 convention), a POOR flag (error &gt; |value|/10 — the whole
/// row draws red), and the full descriptive name as tooltip detail.</summary>
public sealed record ResultRow(string Name, string Value, string Error, bool Poor, string Detail, bool Derived = false, AdditionalParamDef? Def = null)
{
    /// <summary>"83.189 ± 0.12" — value and 90% confidence limit share one column.</summary>
    public string ValueWithError => string.IsNullOrEmpty(Error) ? Value : $"{Value} {Error}";
}

/// <summary>
/// Backs the Results panel: shows fitted parameters + MSE from the analysis session, and the
/// latest measurement parameters from the (mocked) instrument.
/// </summary>
public sealed partial class ResultsViewModel : ObservableObject
{
    private readonly DispatcherQueue? _dispatcher;

    [ObservableProperty]
    private string _summary = "No results yet.";

    public ObservableCollection<ResultRow> Results { get; } = new();

    // The Additional Parameters list is shared with the map (each entry is also a map quantity).
    public void AddAdditional(AdditionalParamDef def) => AdditionalParameters.Add(def);

    public void RemoveAdditional(AdditionalParamDef def)
    {
        if (def != null) AdditionalParameters.Remove(def);
    }

    /// <summary>The wavelength most recently used when adding a parameter — the prefill for the
    /// next Add. Each entry keeps its own wavelength, so changing this never rewrites existing rows.</summary>
    public double DerivedWavelength
    {
        get => AdditionalParameters.LastWavelength;
        set
        {
            double before = AdditionalParameters.LastWavelength;
            AdditionalParameters.LastWavelength = value;
            if (AdditionalParameters.LastWavelength != before) OnPropertyChanged();
        }
    }

    public void RefreshDerived()
    {
        for (int i = Results.Count - 1; i >= 0; i--)
            if (Results[i].Derived)
                Results.RemoveAt(i);

        var defs = AdditionalParameters.Definitions;
        if (defs.Count == 0) return;

        var rows = DerivedQuantities.Compute(defs, _analysis.Model, _analysis.MeasuredData, AdditionalParameters.LastWavelength);

        // Blank spacer row separates the fitted parameters from the derived (gray) ones; each row
        // carries its definition so the X button can remove it.
        Results.Add(new ResultRow(string.Empty, string.Empty, string.Empty, false, string.Empty, Derived: true));
        bool element = _analysis.IsElementMode;
        for (int i = 0; i < rows.Count && i < defs.Count; i++)
        {
            // A layer model's quantity with a retarder or polarizer model says so (its own reason would blame the layer).
            var k = defs[i].Kind;
            string detail = element && !DerivedQuantities.IsElementKind(k) && k != AdditionalParamKind.AvgPolarization
                ? "A layer model's quantity: not available for a retarder or polarizer model"
                : rows[i].Detail;
            Results.Add(new ResultRow(rows[i].Name, rows[i].Value, string.Empty, false, detail, Derived: true, Def: defs[i]));
        }
    }

    public ResultsViewModel()
        : this(AppServices.FsApi, AppServices.Analysis)
    {
    }

    private FitOutcome? _lastFit;

    private readonly AnalysisSession _analysis;

    public ResultsViewModel(IFsApiService api, AnalysisSession analysis)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _analysis = analysis;
        // The Results panel shows analysis (fit) output only; raw measurement parameters are not
        // mirrored here — they belong to the measurement/alignment readout.
        analysis.FitCompleted += OnFitCompleted;
        analysis.ModelChanged += (_, _) => RunOnUi(RefreshDerived);
        analysis.GeneratedChanged += (_, _) => RunOnUi(RefreshDerived);
        // A new measurement: the last fit's rows go with its data (the next fit brings them back; the derived rows
        // come back with the clear's GeneratedChanged).
        analysis.ClearedForNewMeasurement += (_, _) => RunOnUi(ClearFit);
        // Other data, or a project without a fit, was opened: the last fit was not of this data.
        analysis.LastFitCleared += (_, _) => RunOnUi(() =>
        {
            ClearFit();
            RefreshDerived();
        });
        AdditionalParameters.Changed += (_, _) => RunOnUi(RefreshDerived);
        UnitSettings.Current.Changed += (_, _) => RunOnUi(() =>
        {
            if (_lastFit != null) RenderFit(_lastFit);
            RefreshDerived();
        });
    }

    private void ClearFit()
    {
        _lastFit = null;
        Results.Clear();
        Summary = "No results yet.";
    }

    private void OnFitCompleted(object? sender, FitOutcome outcome)
    {
        _lastFit = outcome;
        RunOnUi(() =>
        {
            RenderFit(outcome);
            RefreshDerived();
        });
    }

    private void RenderFit(FitOutcome outcome)
    {
        Results.Clear();
        Results.Add(new ResultRow("RMSE", UnitConverter.FormatResultValue(outcome.Mse), string.Empty, false, "RMSE (combined)"));

        // Per-sample RMSE (MSA): shows which samples carry the combined misfit — a well-fitting
        // sample keeps small error bars even when the pool's RMSE is large.
        if (outcome.PerSampleMse != null)
        {
            foreach (var kv in outcome.PerSampleMse)
            {
                string name = _analysis.CompactParameterName($"RMSE [{kv.Key}]");
                Results.Add(new ResultRow(name, UnitConverter.FormatResultValue(kv.Value), string.Empty, false, $"RMSE — {kv.Key}"));
            }
        }
        // A retarder's or polarizer's angles and phases (in degrees) have an arbitrary zero — the azimuth — so they are judged
        // by their error in degrees, not against their value: an aligned plate's axis at 0.05 ± 0.02° is well determined.
        var degrees = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
        if (_analysis.Element is { } el)
            foreach (var t in el.Terms)
                foreach (var p in t.PerLed.Concat(new[] { t.Constant, t.C0, t.C1, t.C2, t.Amplitude, t.Peaks, t.Phase }))
                    if (p?.Unit == "°") degrees.Add(FilmSenseStudio.Model.Elements.ElementFitter.ResultName(el, p));

        foreach (var (name, value) in outcome.Parameters)
        {
            // ±90% confidence limit from the fit covariance (1.65-sigma with the FS-1 RMSE
            // floor — see Optimize.LastFitErrors); the whole row flags red when the uncertainty
            // exceeds one tenth of the parameter's value (a poorly determined parameter), or 1° for an element's angle.
            double sigma = double.NaN;
            if (outcome.Errors != null && outcome.Errors.TryGetValue(name, out double s) && double.IsFinite(s))
                sigma = s;
            bool poor = double.IsFinite(sigma) && (degrees.Contains(name) ? sigma > 1.0 : sigma > System.Math.Abs(value) * 0.1);

            // Thicknesses are fit in canonical nm; value and ± both go to the display unit.
            var toDisplay = ResultUnits.For(name, _analysis.Model).ToDisplay;
            Results.Add(new ResultRow(
                _analysis.CompactParameterName(name),
                UnitConverter.FormatResultValue(toDisplay(value)),
                double.IsFinite(sigma) ? $"± {UnitConverter.FormatResultError(toDisplay(sigma))}" : string.Empty,
                poor,
                _analysis.FriendlyParameterName(name)));
        }

        Summary = outcome.Succeeded
            ? $"Fit complete - {outcome.Parameters.Count} fitted parameters."
            : "Fit failed.";
    }

    private void RunOnUi(System.Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}
