#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Drives the wafer-map plots (large Graphs tab + compact Results preview): which quantity and
/// wavelength are visualized, marker options, and which map points are selected for analysis.
///
/// Quantities come from two places: measured spectra (Psi/Delta/N/C/S/DOP, selected via the
/// pre-existing data dropdown) and per-point results (fit results + hardware/measurement
/// parameters, selected via the map's own results dropdown). After the app's sequential map fit
/// runs, its results replace the file's stored results in the dropdown while the hardware
/// parameters (the file's Z height, angle detector and corrected angle; X-Align, Y-Align, intensity) remain.
///
/// A single shared instance keeps both plots in sync (see <see cref="AppServices.Map"/>).
/// </summary>
public sealed class MapViewModel
{
    private readonly AnalysisSession _session = AppServices.Analysis;

    /// <summary>Measured spectral quantities (driven by the pre-existing data dropdown).</summary>
    private static readonly string[] MeasuredQuantities = { "Psi", "Delta", "N", "C", "S", "DOP" };

    /// <summary>Hardware / measurement parameters always offered in the results dropdown.</summary>
    private static readonly string[] HardwareQuantities = { "X-Align", "Y-Align", "Avg Intensity", "Intensity" };

    public string SelectedQuantity { get; private set; } = "N";

    public int SelectedWavelengthIndex { get; set; }

    /// <summary>Whether the per-point markers are shown (shared by the big map and the preview).</summary>
    public bool ShowPoints { get; private set; } = true;

    /// <summary>Marker diameter in pixels for the big map (the preview scales it down).</summary>
    public double MarkerSize { get; private set; } = 4;

    /// <summary>
    /// Raised when quantity/wavelength/map/results changed so hosts re-pull values and redraw.
    /// This is the single redraw trigger: hosts must not also subscribe to the session's map
    /// events for redrawing, or every change costs multiple full heatmap rebuilds.
    /// </summary>
    public event EventHandler DisplayChanged;

    /// <summary>Raised when marker visibility/size changed (markers-only redraw, no heatmap rebuild).</summary>
    public event EventHandler MarkerOptionsChanged;

    /// <summary>Whether both map plots show the statistics box (toggled from either map's context menu).</summary>
    public bool ShowStatistics { get; private set; }

    public event EventHandler ShowStatisticsChanged;

    // Cached per-point values + lazily-built map surface, shared by the big map and the preview.
    // The Lazy defers the dense solve to the plots' background render threads (and runs it once).
    private double[] _cachedValues;
    private Lazy<MapSurfaceInterpolator> _cachedSurface;
    private bool _displayDirty = true;

    public MapViewModel()
    {
        _session.MapChanged += (_, _) => OnMapLoaded();
        _session.MapResultsChanged += (_, _) => OnResultsChanged();
        // Thickness quantities are shown in the Options thickness unit.
        UnitSettings.Current.Changed += (_, _) => RaiseDisplayChanged();
        // Every Additional Parameter in the Results panel is a map quantity too.
        AdditionalParameters.Changed += (_, _) => OnResultsChanged();
    }

    private void RaiseDisplayChanged()
    {
        _displayDirty = true;
        DisplayChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Per-point values and the (lazily solved) smooth interpolation surface for the current
    /// selection, computed once and shared by both map plots.
    /// </summary>
    public (double[] Values, Lazy<MapSurfaceInterpolator> Surface) GetDisplayData()
    {
        if (_displayDirty || _cachedValues == null)
        {
            _cachedValues = ComputeValues();
            var map = _session.CurrentMap;
            var values = _cachedValues;
            _cachedSurface = new Lazy<MapSurfaceInterpolator>(
                () => map == null
                    ? null
                    : MapSurfaceInterpolator.Build(map.Points.Select(p => (p.X, p.Y)).ToList(), values),
                isThreadSafe: true);
            _displayDirty = false;
        }

        return (_cachedValues, _cachedSurface);
    }

    private void OnMapLoaded()
    {
        var map = _session.CurrentMap;
        if (map != null)
        {
            // A map being measured starts on Psi; otherwise default to the file's stored fit results when
            // present, else a measured quantity.
            if (map.IsLive)
                SelectedQuantity = "Psi";
            else if (!AllQuantities().Contains(SelectedQuantity))
                SelectedQuantity = map.ParamNames.Count > 0 ? map.ParamNames[0] : "N";
            if (SelectedWavelengthIndex < 0 || SelectedWavelengthIndex >= map.Wavelengths.Length)
                SelectedWavelengthIndex = 0;
        }

        RaiseDisplayChanged();
    }

    private void OnResultsChanged()
    {
        // App fit results replaced the file's results (or points were deleted): keep the selection
        // when still valid, otherwise jump to the first fit result.
        if (!AllQuantities().Contains(SelectedQuantity))
        {
            var results = ResultQuantities;
            SelectedQuantity = results.Count > 0 ? results[0] : "N";
        }

        RaiseDisplayChanged();
    }

    public void SetShowPoints(bool show)
    {
        if (ShowPoints == show) return;
        ShowPoints = show;
        MarkerOptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetShowStatistics(bool show)
    {
        if (ShowStatistics == show) return;
        ShowStatistics = show;
        ShowStatisticsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetMarkerSize(double size)
    {
        size = Math.Clamp(size, 2, 24);
        if (Math.Abs(MarkerSize - size) < 1e-9) return;
        MarkerSize = size;
        MarkerOptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public MapData Map => _session.CurrentMap;

    public bool HasMap => _session.CurrentMap != null;

    public IReadOnlyList<int> SelectedPoints => _session.SelectedMapPoints;

    /// <summary>
    /// The map results dropdown: per-point fit results (app fit when available - fitted parameters, the derived
    /// Additional Parameters and RMSE - otherwise the file's stored results) plus the hardware/measurement parameters.
    /// </summary>
    public List<string> ResultQuantities
    {
        get
        {
            var list = new List<string>();
            var map = _session.CurrentMap;
            if (map == null) return list;

            if (map.HasAppFitResults)
            {
                list.AddRange(map.FitResultNames);
                list.AddRange(DerivedQuantityList().Select(d => d.Name));
                list.Add("RMSE");
                // The file's hardware readings stay: they are not results the app's fit replaced.
                list.AddRange(map.ParamNames.Where(n => MapData.IsHardwareParam(n) && !list.Contains(n)));
            }
            else
            {
                list.AddRange(map.ParamNames);
            }

            list.AddRange(HardwareQuantities);
            return list;
        }
    }

    private List<string> AllQuantities()
    {
        var list = new List<string>(MeasuredQuantities);
        list.AddRange(ResultQuantities);
        return list;
    }

    /// <summary>Wavelength display strings for the wavelength combo.</summary>
    public List<string> WavelengthLabels
    {
        get
        {
            var map = _session.CurrentMap;
            if (map == null) return new List<string>();
            return map.Wavelengths.Select(w => $"{w:0.#} nm").ToList();
        }
    }

    /// <summary>True when the selected quantity is resolved per wavelength.</summary>
    public bool QuantityUsesWavelength => UsesWavelength(SelectedQuantity);

    public static bool UsesWavelength(string quantity) =>
        quantity is "N" or "C" or "S" or "Psi" or "Delta" or "DOP" or "Intensity";

    /// <summary>Selects a quantity from the map results dropdown (or programmatically).</summary>
    public void SetQuantity(string quantity)
    {
        if (string.IsNullOrEmpty(quantity) || quantity == SelectedQuantity) return;
        SelectedQuantity = quantity;
        RaiseDisplayChanged();
    }

    /// <summary>
    /// Routes the pre-existing data dropdown (Psi/Delta/N/C/S/DOP) to the map. Non-spectral
    /// entries (R/T, trajectory pairs) are ignored.
    /// </summary>
    public void SetMeasuredQuantity(string dataMenuItem)
    {
        if (_session.CurrentMap == null) return;
        if (Array.IndexOf(MeasuredQuantities, dataMenuItem) < 0) return;
        SetQuantity(dataMenuItem);
    }

    public void SetWavelengthIndex(int index)
    {
        var map = _session.CurrentMap;
        if (map == null || index < 0 || index >= map.Wavelengths.Length || index == SelectedWavelengthIndex) return;
        SelectedWavelengthIndex = index;
        RaiseDisplayChanged();
    }

    /// <summary>Applies a click-selection from either map plot.</summary>
    public void ApplySelection(IReadOnlyList<int> indices) => _session.SelectMapPoints(indices);

    /// <summary>
    /// Switches the map to the first fitted parameter (typically thickness) - called when a
    /// sequential map fit completes so its result is shown immediately.
    /// </summary>
    public void ShowFirstFitResult()
    {
        var map = _session.CurrentMap;
        if (map == null || !map.HasAppFitResults) return;
        SetQuantity(map.FitResultNames.Count > 0 ? map.FitResultNames[0] : "RMSE");
    }

    /// <summary>Title shown above the large map.</summary>
    public string Title => TitleFor(SelectedQuantity, SelectedWavelengthIndex);

    /// <summary>A map quantity's title with its wavelength ("Psi @ 632.8 nm") or unit ("Thickness.Layer1 [nm]").</summary>
    public string TitleFor(string quantity, int wavelengthIndex)
    {
        var map = _session.CurrentMap;
        if (map == null) return string.Empty;
        if (UsesWavelength(quantity) && map.Wavelengths.Length > 0)
            return $"{quantity} @ {map.Wavelengths[Math.Clamp(wavelengthIndex, 0, map.Wavelengths.Length - 1)]:0.#} nm";
        if (ThicknessScale(quantity) is { } t) return $"{quantity} [{t.Suffix}]";
        return DerivedQuantityList().FirstOrDefault(d => d.Name == quantity) is { Unit.Length: > 0 } dq
            ? $"{quantity} [{dq.Unit}]"
            : quantity;
    }

    /// <summary>The unit a map quantity's values are in (the display thickness unit, a derived quantity's unit), or "".</summary>
    public string UnitFor(string quantity)
    {
        if (ThicknessScale(quantity) is { } t) return t.Suffix;
        return DerivedQuantityList().FirstOrDefault(d => d.Name == quantity)?.Unit ?? string.Empty;
    }

    /// <summary>
    /// The Additional Parameters (Results panel) as map quantities, once the app's map fit has run: name and unit of
    /// each ("nm" = a length). Names that duplicate a fitted parameter are left out.
    /// </summary>
    private List<DerivedQuantities.Number> DerivedQuantityList()
    {
        var map = _session.CurrentMap;
        var model = map?.FitModel ?? _session.Model;
        if (map?.HasAppFitResults != true || model == null || AdditionalParameters.Definitions.Count == 0)
            return new List<DerivedQuantities.Number>();
        return DerivedQuantities.ComputeNumbers(AdditionalParameters.Definitions, model, null, AdditionalParameters.LastWavelength)
            .Where(d => !map.FitResultNames.Contains(d.Name))
            .GroupBy(d => d.Name).Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// Per-point values of a derived quantity, or null when <paramref name="quantity"/> isn't one: each point's fitted
    /// values are applied to a copy of the map fit's model and the Additional Parameter is evaluated on it, exactly as
    /// the Results panel evaluates it for the selected point.
    /// </summary>
    private double[] DerivedValues(MapData map, string quantity)
    {
        if (!DerivedQuantityList().Any(d => d.Name == quantity)) return null;
        var model = ModelClone.DeepClone(map.FitModel ?? _session.Model);
        var pars = Optimize.CollectAllParamsForModel(model);
        var defs = AdditionalParameters.Definitions;
        var values = new double[map.Points.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = double.NaN;
            var fit = i < map.FitResultValues.Count ? map.FitResultValues[i] : null;
            if (fit == null) continue;
            for (int k = 0; k < map.FitResultNames.Count && k < fit.Length; k++)
                if (double.IsFinite(fit[k]) && pars.TryGetValue(map.FitResultNames[k], out var fp))
                    fp.Ref?.SetValueSilently(fit[k]);
            Optimize.ApplyCouplings(model);
            var hit = DerivedQuantities.ComputeNumbers(defs, model, map.ToEllipsometryData(i), AdditionalParameters.LastWavelength)
                .FirstOrDefault(d => d.Name == quantity);
            if (hit != null) values[i] = hit.Value;
        }

        return values;
    }

    private static readonly System.Text.RegularExpressions.Regex AppThickness =
        new(@"^Thickness\.(?<k>Layer|Backside)(?<i>\d+)$");
    private static readonly System.Text.RegularExpressions.Regex FileThickness =
        new(@"^Thick.*\((?<u>nm|A|Å|um|µm)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// For a thickness quantity, the factor from its stored values to nm, the nm → display conversion of the Options
    /// thickness unit (the substrate's own unit for a fitted substrate), and the display suffix; null otherwise.
    /// App fit results ("Thickness.Layer1") are in nm; FS-1 files name their unit ("Thick(nm).1", "Thick1(A)").
    /// </summary>
    private (double ToNm, Func<double, double> ToDisplay, string Suffix)? ThicknessScale(string quantity)
    {
        if (string.IsNullOrEmpty(quantity)) return null;
        var app = AppThickness.Match(quantity);
        if (app.Success)
        {
            var layers = _session.Model?.Layers;
            bool substrate = app.Groups["k"].Value == "Layer" && layers != null
                && int.TryParse(app.Groups["i"].Value, out int li) && li >= 0 && li < layers.Count && layers[li].IsSubstrate;
            return substrate
                ? (1.0, UnitConverter.SubstrateThicknessToDisplay, UnitConverter.SubstrateThicknessSuffix)
                : (1.0, UnitConverter.ThicknessToDisplay, UnitConverter.ThicknessSuffix);
        }
        var file = FileThickness.Match(quantity);
        if (!file.Success)
            return DerivedQuantityList().Any(d => d.Name == quantity && d.Unit == "nm")
                ? (1.0, UnitConverter.ThicknessToDisplay, UnitConverter.ThicknessSuffix)
                : null;
        double toNm = file.Groups["u"].Value.ToLowerInvariant() switch { "a" or "å" => 0.1, "um" or "µm" => 1000.0, _ => 1.0 };
        return (toNm, UnitConverter.ThicknessToDisplay, UnitConverter.ThicknessSuffix);
    }

    /// <summary>The per-point value array for the current quantity/wavelength selection.</summary>
    public double[] ComputeValues() => ComputeValues(SelectedQuantity, SelectedWavelengthIndex);

    /// <summary>The per-point values of any map quantity (thicknesses in the display unit), leaving the selection alone.</summary>
    public double[] ComputeValues(string quantity, int wavelengthIndex)
    {
        var map = _session.CurrentMap;
        if (map == null) return Array.Empty<double>();

        int n = map.Points.Count;
        var values = new double[n];
        int w = Math.Clamp(wavelengthIndex, 0, Math.Max(0, map.Wavelengths.Length - 1));

        // Result lookups: app fit results take precedence over the file's stored results.
        int appIdx = map.HasAppFitResults ? map.FitResultNames.IndexOf(quantity) : -1;
        int fileIdx = !map.HasAppFitResults || MapData.IsHardwareParam(quantity) ? map.ParamNames.IndexOf(quantity) : -1;
        var derived = appIdx < 0 ? DerivedValues(map, quantity) : null;

        for (int i = 0; i < n; i++)
        {
            var p = map.Points[i];
            values[i] = quantity switch
            {
                "N" => At(p.N, w),
                "C" => At(p.C, w),
                "S" => At(p.S, w),
                "Psi" => PsiAt(p, w),
                "Delta" => DeltaAt(p, w),
                "DOP" => At(p.DegPol, w),
                "Intensity" => At(p.Intensity, w),
                "Depolarization" => 1.0 - At(p.DegPol, w),
                "Avg Intensity" => p.AvgIntensity,
                "X-Align" => p.AlignX,
                "Y-Align" => p.AlignY,
                "RMSE" => map.FitMse != null && i < map.FitMse.Count ? map.FitMse[i] : double.NaN,
                _ when appIdx >= 0 => At(i < map.FitResultValues.Count ? map.FitResultValues[i] : null, appIdx),
                _ when derived != null => derived[i],
                _ when fileIdx >= 0 => At(p.ParamValues, fileIdx),
                _ => double.NaN,
            };
        }

        if (ThicknessScale(quantity) is { } t)
            for (int i = 0; i < n; i++) values[i] = t.ToDisplay(values[i] * t.ToNm);

        return values;
    }

    private static double At(double[] arr, int i)
        => arr != null && i >= 0 && i < arr.Length ? arr[i] : double.NaN;

    private static double PsiAt(MapPoint p, int w)
    {
        double n = Math.Max(-1.0, Math.Min(1.0, At(p.N, w)));
        return double.IsNaN(n) ? double.NaN : 0.5 * Math.Acos(n) * 180.0 / Math.PI;
    }

    private static double DeltaAt(MapPoint p, int w)
    {
        double c = At(p.C, w), s = At(p.S, w);
        if (double.IsNaN(c) || double.IsNaN(s)) return double.NaN;
        return DeltaConvention.Canonical(Math.Atan2(s, c) * 180.0 / Math.PI);
    }
}
