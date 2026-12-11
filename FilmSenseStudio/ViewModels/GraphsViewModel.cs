#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;
using Microsoft.UI;
using Windows.UI;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Drives the Graphs panel: spectral (Psi/Delta/N/C/S) and trajectory plots, double-Y axis,
/// measured-vs-generated overlay, and the optical-constants (n/k) plot.
/// </summary>
public sealed partial class GraphsViewModel : ObservableObject
{
    private static readonly Color[] AnglePalette =
    {
        Colors.DeepSkyBlue, Colors.Orange, Colors.MediumSpringGreen, Colors.Violet, Colors.Gold,
        Colors.Tomato, Colors.Aquamarine, Colors.HotPink,
    };

    private static readonly Color GeneratedColor = Colors.White;

    // FilmSense brand defaults for Psi / Delta on the standard graphs.
    private static readonly Color FsPsiRed = Color.FromArgb(255, 0xA6, 0x19, 0x2E);
    private static readonly Color FsDeltaGold = Color.FromArgb(255, 0xD4, 0xAF, 0x37);

    /// <summary>
    /// Color for channel <paramref name="channel"/> (0=primary, 1=secondary, 2=tertiary) of sample
    /// <paramref name="sampleIndex"/>. Each sample rotates the palette by 3 (coprime with its length of 8),
    /// so in multi-sample overlays every dataset gets a distinct color while the channels within one
    /// sample stay distinct too. Sample 0 keeps the historical palette[0..2] colors.
    /// </summary>
    private static Color SampleColor(int sampleIndex, int channel)
        => AnglePalette[(Math.Max(0, sampleIndex) * 3 + channel) % AnglePalette.Length];

    private readonly AnalysisSession _session = AppServices.Analysis;

    public GraphsViewModel() : this(bindShortcuts: true) { }

    /// <summary>
    /// <paramref name="bindShortcuts"/> = false makes a SECONDARY instance (the dashboard's compact dynamic
    /// preview) that only builds series — it must NOT seize the app-wide Ctrl+Y / Ctrl+P / Ctrl+D handlers,
    /// which belong to the primary Graphs panel.
    /// </summary>
    public GraphsViewModel(bool bindShortcuts)
    {
        if (!bindShortcuts) return;

        // App-wide shortcuts act on this instance's display state:
        // Ctrl+Y toggles the double Y axis; Ctrl+P / Ctrl+D show Psi / Delta alone, and
        // pressing again flips to the OTHER channel (Psi ⇄ Delta). Ctrl+Y returns to both.
        AppShortcuts.ToggleDoubleY = () => DoubleYAxis = !DoubleYAxis;
        AppShortcuts.TogglePsiOnly = () => ToggleSingleChannel("Psi");
        AppShortcuts.ToggleDeltaOnly = () => ToggleSingleChannel("Delta");

        // Once a fit is done the model is worth seeing between the measured wavelengths: Smooth plot comes on
        // (the user can switch it off again; the next fit brings it back).
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _session.FitCompleted += (_, outcome) =>
        {
            if (outcome is not { Succeeded: true }) return;
            if (dispatcher == null || dispatcher.HasThreadAccess) SmoothPlot = true;
            else dispatcher.TryEnqueue(() => SmoothPlot = true);
        };
        // Clear model: no model curve to smooth -- Smooth Plot goes off (the next fit turns it back on)
        _session.ModelCleared += (_, _) =>
        {
            if (dispatcher == null || dispatcher.HasThreadAccess) SmoothPlot = false;
            else dispatcher.TryEnqueue(() => SmoothPlot = false);
        };
    }

    /// <summary>Set by the Graphs panel when Ctrl+P / Ctrl+D brought the spectral tab forward from another tab: that press
    /// shows its own channel; only a press on the spectral view itself flips to the other one.</summary>
    public bool SpectralTabJustShown { get; set; }

    private void ToggleSingleChannel(string channel)
    {
        // A repeat press is one on the spectral view already showing this channel alone. Decided first: leaving Trajectory
        // (or another tab) brings the remembered channel back, which is not what the user was looking at.
        bool repeat = !SpectralTabJustShown && !IsTrajectory && !DoubleYAxis && SelectedDataParameter == channel;
        SpectralTabJustShown = false;
        if (IsTrajectory) IsTrajectory = false;   // Psi/Delta live on the spectral view

        string target = repeat ? (channel == "Psi" ? "Delta" : "Psi") : channel;
        if (DataParameters.Contains(target)) SelectedDataParameter = target;
        DoubleYAxis = false;
    }

    [ObservableProperty]
    private bool _isTrajectory;

    [ObservableProperty]
    private string _selectedDataParameter = "Psi";

    [ObservableProperty]
    private bool _doubleYAxis;

    /// <summary>When on, a measured+generated pair is collapsed to a single residual curve (measured − model).</summary>
    [ObservableProperty]
    private bool _differenceMode;

    [ObservableProperty]
    private bool _graphAllSamples;

    /// <summary>True while the Dynamic tab is active: the data menu folds in hardware/scalar and
    /// per-point fit-result params, and the plot is driven by (param, wavelength) vs time.</summary>
    [ObservableProperty]
    private bool _isDynamicMode;

    /// <summary>Per-point fit-result names (n/k/Thickness/MSE) folded into the dynamic param menu; set by the panel.</summary>
    public IReadOnlyList<string> DynamicModelResultNames { get; set; } = System.Array.Empty<string>();

    partial void OnIsDynamicModeChanged(bool value) => RebuildDataParameters(resetSelection: true);

    public ObservableCollection<string> DataParameters { get; } = new() { "Psi", "Delta", "N", "C", "S", "DOP" };

    public event Action SeriesInvalidated;

    partial void OnIsTrajectoryChanged(bool value)
    {
        RebuildDataParameters(resetSelection: true);
        SeriesInvalidated?.Invoke();
    }

    partial void OnSelectedDataParameterChanged(string value)
    {
        RememberSpectralChannel(value);
        SeriesInvalidated?.Invoke();
    }
    partial void OnDoubleYAxisChanged(bool value) => SeriesInvalidated?.Invoke();
    partial void OnPlotVsAngleChanged(bool value) => SeriesInvalidated?.Invoke();
    partial void OnDifferenceModeChanged(bool value) => SeriesInvalidated?.Invoke();
    partial void OnGraphAllSamplesChanged(bool value) => SeriesInvalidated?.Invoke();

    /// <summary>X axis = angle of incidence: one curve per wavelength (multi-angle data only).</summary>
    [ObservableProperty]
    private bool _plotVsAngle;

    /// <summary>True when any loaded dataset carries more than one angle (gates the vs-angle toggle).</summary>
    public bool HasMultipleAngles
    {
        get
        {
            foreach (var smp in _session.Store.Samples)
            {
                if (smp.IsIntensity && (smp.Intensity?.AnglesOfIncidence.Count ?? 0) > 1) return true;
                if (!smp.IsIntensity && (smp.Data?.AnglesOfIncidence.Count ?? 0) > 1) return true;
            }

            return (_session.MeasuredData?.AnglesOfIncidence.Count ?? 0) > 1;
        }
    }

    /// <summary>Re-evaluates the vs-angle gate after data changes (auto-off when it no longer applies).</summary>
    public void RefreshAngleModeState()
    {
        OnPropertyChanged(nameof(HasMultipleAngles));
        if (PlotVsAngle && !HasMultipleAngles)
            PlotVsAngle = false;
    }

    /// <summary>Optical-properties channel filter: 0 = n + k, 1 = n only, 2 = k only.</summary>
    [ObservableProperty]
    private int _nkChannelMode;

    partial void OnNkChannelModeChanged(int value) => SeriesInvalidated?.Invoke();

    /// <summary>Optical-properties wavelengths: 0 = the curve, 1 = the curve plus dots at the data's wavelengths
    /// (the FS-8's eight when no data is loaded), 2 = those dots only (comparison overlays as dots too).</summary>
    [ObservableProperty]
    private int _nkWavelengthMode;

    partial void OnNkWavelengthModeChanged(int value) => SeriesInvalidated?.Invoke();

    /// <summary>
    /// Smooth Plot: the model draws as a SMOOTH dense-grid curve (2 nm for parameterized layers, capped
    /// at the coarsest tabulated layer's resolution) while the measured multi-wavelength data draws as
    /// circles — the spectroscopic view of how the model fits the discrete LED wavelengths.
    /// </summary>
    [ObservableProperty]
    private bool _smoothPlot;

    partial void OnSmoothPlotChanged(bool value)
    {
        _session.SmoothPlotEnabled = value;
        _ = _session.GenerateAsync();   // (re)builds or clears the dense model curves; GeneratedChanged refreshes
    }

    public void Invalidate() => SeriesInvalidated?.Invoke();

    /// <summary>True when samples exist and ALL are selected — drives the "All samples" toggle's checked state.</summary>
    public bool AllSamplesSelected => _session.Store.Count > 0 && _session.Store.Samples.All(s => s.IsSelected);

    /// <summary>Selects every loaded sample (and enables overlay) so the spectral plot shows them all.</summary>
    public void SelectAllSamples()
    {
        bool added = _session.Store.Samples.Any(s => !s.IsSelected);
        foreach (var s in _session.Store.Samples) s.IsSelected = true;
        GraphAllSamples = true;
        OnPropertyChanged(nameof(AllSamplesSelected));
        Invalidate();
        // Model curves are made for the selected samples: the newly selected get theirs (a view change, not an edit).
        if (added) _ = _session.GenerateAsync(recordUndo: false);
    }

    /// <summary>Re-fires the All-samples toggle state (call after a chip click changes a sample's IsSelected).</summary>
    public void RefreshAllSamplesState() => OnPropertyChanged(nameof(AllSamplesSelected));

    // ---- Main plot (spectral / trajectory) ------------------------------

    private sealed class PlotPair
    {
        public SampleDataType Kind;
        public EllipsometryData EllMeas;
        public EllipsometryData EllGen;
        public EllipsometryData EllSmooth;   // dense-grid model curve (Smooth Plot), or null
        public IntensityData IntMeas;
        public IntensityData IntGen;
        public string Label = string.Empty;
    }

    /// <summary>
    /// What the main graph shows while it has no data: the axes of the CURRENT channel selection
    /// (Psi 0–90°, Delta over its [-90, 270) wrap, N/C/S −1…1, R/T 0…1; a trajectory plots channel
    /// vs channel; vs-angle mode uses 40–80°), so the empty graph already reads as that graph.
    /// </summary>
    public Controls.EmptyAxesSpec EmptyMainAxes()
    {
        if (ShowsMuellerElements && !IsDynamicMode) return MuellerEmptyAxes();
        string p = string.IsNullOrEmpty(SelectedDataParameter) ? "Psi" : SelectedDataParameter;
        if (IsTrajectory)
        {
            var (xKey, yKey) = ParseTrajectory(p);
            return Controls.EmptyAxesSpec.ChannelVsChannel(AxisTitleFor(xKey), AxisTitleFor(yKey));
        }

        if (PlotVsAngle && !IsDynamicMode)
        {
            var (yMin, yMax, yTick) = Controls.EmptyAxesSpec.ChannelRange(p);
            return new Controls.EmptyAxesSpec(40, 80, 10, p, yMin, yMax, yTick);
        }

        if (DoubleYAxis && p is not ("R" or "T"))
            return p is "Psi" or "Delta"
                ? Controls.EmptyAxesSpec.Spectral("Psi", "Delta")
                : Controls.EmptyAxesSpec.Spectral("N", "S");   // N & C share the primary axis
        return Controls.EmptyAxesSpec.Spectral(p);
    }

    private string EmptyMainXTitle()
    {
        if (IsTrajectory && !string.IsNullOrEmpty(SelectedDataParameter))
            return AxisTitleFor(ParseTrajectory(SelectedDataParameter).xKey);
        return PlotVsAngle && !IsDynamicMode ? "Angle of incidence (°)" : UnitConverter.WavelengthAxisTitle;
    }

    private string EmptyMainTitle()
    {
        string p = string.IsNullOrEmpty(SelectedDataParameter) ? "Psi" : SelectedDataParameter;
        if (IsTrajectory) return $"Trajectory ({p})";
        if (p is "R") return "Reflectance";
        if (p is "T") return "Transmittance";
        return DoubleYAxis ? (p is "Psi" or "Delta" ? "Psi & Delta" : "N, C & S") : p;
    }

    /// <summary>The n,k graph's empty axes: n (or e1) on the primary axis, k (or e2) on the second.</summary>
    public Controls.EmptyAxesSpec EmptyNkAxes()
    {
        string pl = UnitConverter.PrimaryOpticalLabel, sl = UnitConverter.SecondaryOpticalLabel;
        return NkChannelMode switch
        {
            1 => Controls.EmptyAxesSpec.Spectral(pl),
            2 => Controls.EmptyAxesSpec.Spectral(sl),
            _ => Controls.EmptyAxesSpec.Spectral(pl, sl),
        };
    }

    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildMainSeries()
    {
        TrackGeneratedCurves();   // on every redraw, so a new publish is seen with its own selection
        if (_session.CurrentSystemModel is { } system) return BuildSystemSpectralSeries(system);
        if (ShowsMuellerElements) return BuildMuellerSpectralSeries(_session.CurrentMueller!);   // Data Type: Mueller Matrix

        var series = new List<PlotSeries>();
        var pairs = GetPlotPairs();
        if (pairs.Count == 0 || string.IsNullOrEmpty(SelectedDataParameter))
            return (series, EmptyMainXTitle(), EmptyMainTitle());   // empty axes: see EmptyMainAxes

        if (IsTrajectory)
        {
            foreach (var p in pairs.Where(p => p.Kind == SampleDataType.Ellipsometry))
            {
                if (p.EllMeas != null) AddTrajectory(series, p.EllMeas, isGenerated: false);
                if (p.EllGen != null) AddTrajectory(series, p.EllGen, isGenerated: true);
            }

            var (xKey, _) = ParseTrajectory(SelectedDataParameter);
            return (series, AxisTitleFor(xKey), $"Trajectory ({SelectedDataParameter})");
        }

        // X = angle of incidence: one curve per wavelength (Brewster scans, angle sweeps).
        if (PlotVsAngle && !IsDynamicMode)
        {
            bool bundledA = SelectedDataParameter is "R" or "T";
            int sa = 0;
            foreach (var p in pairs)
            {
                if (p.Kind == SampleDataType.Ellipsometry)
                {
                    if (bundledA)
                    {
                        var meas = SelectedDataParameter == "R" ? p.EllMeas?.Reflectance : p.EllMeas?.Transmittance;
                        var gen = SelectedDataParameter == "R" ? p.EllGen?.Reflectance : p.EllGen?.Transmittance;
                        if (meas != null) AddReflectanceVsAngle(series, meas, isGenerated: false, p.Label, sa);
                        if (gen != null) AddReflectanceVsAngle(series, gen, isGenerated: true, p.Label, sa);
                    }
                    else
                    {
                        if (p.EllMeas != null) AddSpectralVsAngle(series, p.EllMeas, isGenerated: false, p.Label, sa);
                        if (p.EllGen != null) AddSpectralVsAngle(series, p.EllGen, isGenerated: true, p.Label, sa);
                    }
                }
                else
                {
                    if (p.IntMeas != null) AddReflectanceVsAngle(series, p.IntMeas, isGenerated: false, p.Label, sa);
                    if (p.IntGen != null) AddReflectanceVsAngle(series, p.IntGen, isGenerated: true, p.Label, sa);
                }

                sa++;
            }

            string angleTitle = bundledA
                ? (SelectedDataParameter == "R" ? "Reflectance vs angle" : "Transmittance vs angle")
                : $"{SelectedDataParameter} vs angle";
            return (series, "Angle of incidence (\u00b0)", angleTitle);
        }

        // Bundled view channel: plot the ellipsometry datasets' attached R/T instead of Psi/Delta.
        bool bundledChannel = SelectedDataParameter is "R" or "T";

        bool anyEll = false, anyInt = false, anyResidual = false;
        int si = 0;   // sample index: rotates the palette so each overlaid dataset gets its own color
        foreach (var p in pairs)
        {
            if (p.Kind == SampleDataType.Ellipsometry)
            {
                if (bundledChannel)
                {
                    var meas = SelectedDataParameter == "R" ? p.EllMeas?.Reflectance : p.EllMeas?.Transmittance;
                    var gen = SelectedDataParameter == "R" ? p.EllGen?.Reflectance : p.EllGen?.Transmittance;
                    if (meas != null) { AddReflectance(series, meas, isGenerated: false, p.Label, si); anyInt = true; }
                    if (gen != null) AddReflectance(series, gen, isGenerated: true, p.Label, si);
                }
                else if (DifferenceMode && p.EllMeas != null && p.EllGen != null)
                {
                    AddSpectralDifference(series, p.EllMeas, p.EllGen, p.Label, si);
                    anyEll = anyResidual = true;
                }
                else
                {
                    // Measured data are points, never connected (user): the model connects them. Smooth Plot: the model is
                    // a smooth dense-grid curve, DOTTED in the data's own colour.
                    bool smooth = SmoothPlot && p.EllSmooth != null;
                    if (p.EllMeas != null) AddSpectral(series, p.EllMeas, isGenerated: false, p.Label, si, markersOnly: true, familyColors: smooth);
                    var gen = smooth ? p.EllSmooth : p.EllGen;
                    if (gen != null) AddSpectral(series, gen, isGenerated: true, p.Label, si, markersOnly: false, smoothCurve: smooth, familyColors: smooth);
                    anyEll = true;
                }
            }
            else
            {
                if (p.IntMeas != null) AddReflectance(series, p.IntMeas, isGenerated: false, p.Label, si);
                if (p.IntGen != null) AddReflectance(series, p.IntGen, isGenerated: true, p.Label, si);
                anyInt = true;
            }

            si++;
        }

        // Residual only where one was drawn: Difference mode with no model plots the data themselves.
        bool showingResidual = anyResidual;

        // The title says WHAT is plotted and FOR WHICH data file: "Psi & Delta for Ta2O5 on SiO2".
        string fileStem = System.IO.Path.GetFileNameWithoutExtension(
            Services.AppServices.Analysis.LastFileName ?? string.Empty);
        string forFile = string.IsNullOrWhiteSpace(fileStem) ? string.Empty : $" for {fileStem}";
        string spectralName = DoubleYAxis
            ? (SelectedDataParameter is "Psi" or "Delta" ? "Psi & Delta" : "N, C & S")
            : SelectedDataParameter;
        string title = bundledChannel
            ? (SelectedDataParameter == "R" ? "Reflectance" : "Transmittance") + forFile
            : (anyInt && !anyEll ? $"Reflectance / Transmittance{forFile}"
                : showingResidual ? $"Residual ({SelectedDataParameter}: meas − model)" : $"{spectralName}{forFile}");
        return (series, UnitConverter.WavelengthAxisTitle, title);
    }

    /// <summary>The ellipsometry dataset currently driving the spectral view (for the R/T channel).</summary>
    private EllipsometryData ActiveEllipsometry()
    {
        if (_session.Store.Count > 0)
        {
            var active = _session.Store.ActiveSample;
            if (active != null && !active.IsIntensity && active.Data != null) return active.Data;
            var ell = _session.Store.Samples.FirstOrDefault(s => !s.IsIntensity && s.Data != null);
            return ell?.Data ?? _session.MeasuredData;
        }

        return _session.MeasuredData;
    }

    /// <summary>The spectral view's data carry Psi alone (Delta, C, S are placeholders): it has no trajectory.</summary>
    public bool MeasuredIsPsiOnly => ActiveEllipsometry() is { HasDelta: false };

    /// <summary>
    /// Rebuilds the data-channel dropdown. In spectral mode the base list (Psi/Delta/N/C/S) is
    /// extended with R/T when the active ellipsometry dataset has bundled reflectance/transmittance.
    /// </summary>
    public void RefreshDataParameters() => RebuildDataParameters(resetSelection: false);

    /// <summary>
    /// Guards <see cref="RebuildDataParameters"/> against re-entrancy: editing <see cref="DataParameters"/>
    /// makes the bound ComboBox push a new <see cref="SelectedDataParameter"/>, whose change handler calls
    /// back into this method. Modifying the collection again while the outer CollectionChanged is still
    /// dispatching throws a WinRT "collection modification in progress" COMException, so the nested call
    /// must bail — the outer pass already computes the correct final list.
    /// </summary>
    private bool _rebuildingDataParameters;

    private void RebuildDataParameters(bool resetSelection)
    {
        if (_rebuildingDataParameters) return;
        _rebuildingDataParameters = true;
        try
        {
            RebuildDataParametersCore(resetSelection);
        }
        finally
        {
            _rebuildingDataParameters = false;
        }
    }

    private void RebuildDataParametersCore(bool resetSelection)
    {
        List<string> desired;
        string remembered = null;   // the Spectral tab's last channel on this menu (Mueller elements or N, C, S)
        if (_session.CurrentSystemModel is { } system)
        {
            desired = SystemDataParameters(system);
        }
        else if (ShowsMuellerElements && !IsDynamicMode)
        {
            desired = MuellerDataParameters();
            remembered = _muellerChannel;
        }
        else if (IsDynamicMode)
        {
            // Dynamic tab: per-wavelength channels + folded-in hardware/scalar params, plus per-point
            // fit-result params (n/k/Thickness/MSE) when a model fit has been computed. Live and loaded
            // expose slightly different channels (the live stream carries Psi/Delta/P; a loaded series
            // also carries N/C/S/DOP/Int derived from them).
            if (AppServices.Measurement.IsCapturing)
            {
                desired = StreamHasLedChannels(AppServices.Measurement.Dynamic.GetNames())
                    ? new List<string> { "Psi", "Delta", "P" } : new List<string>();
                foreach (var s in LiveScalarNames()) if (!desired.Contains(s)) desired.Add(s);
            }
            else
            {
                desired = new List<string> { "Psi", "Delta", "N", "C", "S", "DOP", "Int" };
                var dyn = _session.CurrentDynamic;
                if (dyn?.DynamicScalars != null)
                    foreach (var k in dyn.DynamicScalars.Keys) if (!desired.Contains(k)) desired.Add(k);
            }

            if (DynamicModelResultNames != null)
                foreach (var m in DynamicModelResultNames) if (!desired.Contains(m)) desired.Add(m);
        }
        else if (IsTrajectory)
        {
            desired = new List<string> { "N vs C", "S vs C", "S vs N", "Psi vs Delta" };
        }
        else
        {
            var ell = ActiveEllipsometry();
            // Psi-only data (no Delta measured): its Delta/C/S/DOP arrays are placeholders, so
            // offering them would plot fabricated zeros against real model curves.
            desired = ell is { HasDelta: false }
                ? new List<string> { "Psi", "N" }
                : new List<string> { "Psi", "Delta", "N", "C", "S", "DOP" };
            if (ell?.Reflectance != null) desired.Add("R");
            if (ell?.Transmittance != null) desired.Add("T");
            remembered = _ncsChannel;
        }

        // Sync incrementally (do NOT Clear) so the bound ComboBox never momentarily drops its
        // selection - a full Clear() pushes SelectedItem=null back into SelectedDataParameter and
        // crashes the plot build. Remove extras, then insert missing items in the desired order.
        string current = SelectedDataParameter;   // removing the selected entry pushes null back through the binding
        for (int i = DataParameters.Count - 1; i >= 0; i--)
            if (!desired.Contains(DataParameters[i])) DataParameters.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            if (i >= DataParameters.Count)
                DataParameters.Add(desired[i]);
            else if (DataParameters[i] != desired[i])
                DataParameters.Insert(i, desired[i]);
        }

        // Entries that changed order were inserted again ahead of their old place: the old ones are left past the end.
        while (DataParameters.Count > desired.Count) DataParameters.RemoveAt(DataParameters.Count - 1);

        // Back on one of the Spectral tab's menus (a new measurement clears the screen and swaps the menu twice; the Data Type
        // switch, the Dynamic tab and Trajectory swap it too), its last channel comes back, else the first.
        if (resetSelection || string.IsNullOrEmpty(current) || !desired.Contains(current))
            SelectedDataParameter = remembered is not null && desired.Contains(remembered)
                ? remembered
                : desired.Count > 0 ? desired[0] : "Psi";
        else if (SelectedDataParameter != current)
            SelectedDataParameter = current;   // the selected entry was one of those removed from the end
    }

    /// <summary>Known non-per-wavelength stream channels surfaced as selectable dynamic params.</summary>
    private static readonly HashSet<string> LiveScalarAllow =
        new(StringComparer.OrdinalIgnoreCase) { "AlignX", "AlignY", "AveInt", "AvgInt", "Intensity", "Temp" };

    /// <summary>The live stream's values of their own: hardware scalars, and the fit parameters an instrument model sends
    /// (not the LED channels, the point number "n" or "Time").</summary>
    private static List<string> LiveScalarNames()
    {
        var result = new List<string>();
        foreach (var nm in AppServices.Measurement.Dynamic.GetNames())
            if (LiveScalarAllow.Contains(nm) || (!IsLiveLedChannel(nm) && nm is not ("n" or "Time"))) result.Add(nm);
        return result;
    }

    /// <summary>A live stream name that is one LED's channel ("Blue Psi", "IR850 Delta", "UV P"), as opposed to a fit
    /// parameter or hardware value the instrument streams on its own (with an instrument model it sends no channels).</summary>
    public static bool IsLiveLedChannel(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        int sp = Math.Max(name.LastIndexOf(' '), name.LastIndexOf('_'));
        return sp > 0 && sp < name.Length - 1 && IsChannelToken(name.Substring(sp + 1));
    }

    /// <summary>The live stream carries per-LED channels (Psi, Delta, ...), or nothing yet: with an instrument model it sends
    /// that model's fit parameters instead. The main Dynamic tab and the dashboard tile offer the LED channels only then.</summary>
    public static bool StreamHasLedChannels(IReadOnlyList<string> streamed) => streamed.Count == 0 || streamed.Any(IsLiveLedChannel);

    private static bool IsChannelToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        if (token.Equals("Psi", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Delta", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Int", StringComparison.OrdinalIgnoreCase)) return true;
        return token.Length == 1 && "NCSPI".IndexOf(char.ToUpperInvariant(token[0])) >= 0;
    }

    // ---- Dynamic plot driver: (param, wavelength) -> time series -------------

    /// <summary>The wavelength grid (nm) for the dynamic view: the loaded series, or the live scan's grid.</summary>
    public IReadOnlyList<double> DynamicWavelengthGrid()
    {
        if (AppServices.Measurement.IsCapturing)
        {
            var w = AppServices.Measurement.Wavelengths;
            return w != null ? (IReadOnlyList<double>)w : System.Array.Empty<double>();
        }
        var dyn = _session.CurrentDynamic;
        return dyn?.Wavelengths != null ? dyn.Wavelengths : (IReadOnlyList<double>)System.Array.Empty<double>();
    }

    /// <summary>True when the param is a wavelength-independent series (a scalar or a per-point fit result).</summary>
    public bool DynamicParamIsWavelengthFree(string param)
    {
        if (string.IsNullOrEmpty(param)) return true;
        if (DynamicModelResultNames != null && DynamicModelResultNames.Contains(param)) return true;
        if (AppServices.Measurement.IsCapturing)
            return LiveScalarAllow.Contains(param)
                || (!IsLiveLedChannel(param) && AppServices.Measurement.Dynamic.GetNames().Contains(param));
        var dyn = _session.CurrentDynamic;
        return dyn?.DynamicScalars != null && dyn.DynamicScalars.ContainsKey(param);
    }

    /// <summary>
    /// Builds the dynamic time series for the selected (<paramref name="param"/>, wavelength). Routes a
    /// per-point fit-result param to the model series (X = time; a live run's own fits: point #), a scalar param to its
    /// own series (wavelength ignored), and a per-wavelength channel to one or all wavelengths overlaid (X = time).
    /// </summary>
    /// <summary>
    /// Builds the dynamic (vs-time) series for a parameter. <paramref name="wavelengths"/> selects which
    /// per-wavelength channels overlay — null or empty means ALL measured wavelengths; otherwise just those
    /// (matched to the nearest measured λ). When <paramref name="uptoIndex"/> is given, each series is
    /// truncated to the first (uptoIndex + 1) time points — the "reveal as time goes" playback effect.
    /// </summary>
    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildDynamicSeriesFor(
        string param, IReadOnlyList<double> wavelengths, AnalysisSession.DynamicAnalysisResults results,
        int? uptoIndex = null)
    {
        var r = BuildDynamicSeriesForCore(param, wavelengths, results);
        if (uptoIndex is int lim)
            return (r.series.Select(s => CloneTruncated(s, lim + 1)).ToList(), r.xTitle, r.dataTitle);
        return r;
    }

    /// <summary>Clones a series with its X/Y/YError arrays cut to at most <paramref name="n"/> leading points
    /// (time-ordered), preserving all styling. Used for progressive "reveal over time" playback.</summary>
    private static PlotSeries CloneTruncated(PlotSeries s, int n)
    {
        if (n < 0) n = 0;
        static double[] Slice(double[] a, int n) => a == null ? null : (a.Length <= n ? a : a.Take(n).ToArray());
        return new PlotSeries
        {
            X = Slice(s.X, n) ?? System.Array.Empty<double>(),
            Y = Slice(s.Y, n) ?? System.Array.Empty<double>(),
            YError = Slice(s.YError, n),
            Color = s.Color,
            Thickness = s.Thickness,
            Name = s.Name,
            IsDashed = s.IsDashed,
            LineStyle = s.LineStyle,
            IsScatter = s.IsScatter,
            IsOutline = s.IsOutline,
            MarkerSize = s.MarkerSize,
            YAxisId = s.YAxisId,
            YAxisLabel = s.YAxisLabel,
        };
    }

    private (List<PlotSeries> series, string xTitle, string dataTitle) BuildDynamicSeriesForCore(
        string param, IReadOnlyList<double> wavelengths, AnalysisSession.DynamicAnalysisResults results)
    {
        var empty = new List<PlotSeries>();
        if (string.IsNullOrEmpty(param)) return (empty, "Time [s]", "Dynamic");

        // 1) Per-point fit-result param (n/k/Thickness/MSE).
        if (results?.Series != null && results.Series.ContainsKey(param))
            return BuildDynamicModelSeries(results, param);

        bool live = AppServices.Measurement.IsCapturing;

        // 2) Scalar / hardware param (no wavelength).
        if (live)
        {
            // A streamed value of its own: a hardware scalar, or a fit parameter the instrument's model sends.
            var streamed = AppServices.Measurement.Dynamic.GetNames();
            if (streamed.Contains(param) && (LiveScalarAllow.Contains(param) || !IsLiveLedChannel(param)))
                return BuildDynamicSeries(param);
        }
        else
        {
            var dyn = _session.CurrentDynamic;
            if (dyn?.DynamicScalars != null && dyn.DynamicScalars.ContainsKey(param))
                return BuildDynamicMeasurementSeries(dyn, param);
        }

        // 3) Per-wavelength channel: the selected wavelengths overlaid (null/empty ⇒ all).
        var grid = DynamicWavelengthGrid();
        if (grid.Count == 0) return (empty, "Time [s]", $"Dynamic ({param})");
        List<double> targets = (wavelengths == null || wavelengths.Count == 0)
            ? grid.ToList()
            : grid.Where(w => wavelengths.Any(sw => Math.Abs(w - sw) < 0.5)).ToList();
        if (targets.Count == 0) targets = grid.ToList();   // selection matched nothing → fall back to all

        var series = new List<PlotSeries>();
        int ci = 0;
        foreach (var wl in targets)
        {
            var sub = live ? BuildLiveChannelAt(param, wl)
                           : BuildDynamicMeasurementSeries(_session.CurrentDynamic, $"{param} {wl:0}nm");
            foreach (var s in sub.series)
            {
                s.Color = AnglePalette[ci % AnglePalette.Length];
                s.Name = $"{param} {wl:0}nm";
                s.YAxisLabel = param;
                series.Add(s);
            }
            ci++;
        }
        return (series, "Time [s]", $"Dynamic ({param})");
    }

    /// <summary>Resolves a live-stream per-wavelength series by matching a wavelength to its LED label.</summary>
    private (List<PlotSeries> series, string xTitle, string dataTitle) BuildLiveChannelAt(string channel, double wl)
    {
        var empty = (new List<PlotSeries>(), "Time [s]", "Dynamic");
        var names = AppServices.Measurement.Dynamic.GetNames();
        var wls = AppServices.Measurement.Wavelengths;
        if (wls == null || wls.Length == 0) return empty;

        // LED labels in first-appearance order, parallel to the wavelength grid.
        var ledOrder = new List<string>();
        foreach (var nm in names)
        {
            int sp = Math.Max(nm.LastIndexOf(' '), nm.LastIndexOf('_'));
            if (sp <= 0) continue;
            string led = nm.Substring(0, sp);
            if (!IsChannelToken(nm.Substring(sp + 1))) continue;
            if (!ledOrder.Any(l => l.Equals(led, StringComparison.OrdinalIgnoreCase))) ledOrder.Add(led);
        }
        if (ledOrder.Count == 0) return empty;

        int k = 0; double best = double.MaxValue;
        for (int i = 0; i < wls.Length; i++)
        {
            double d = Math.Abs(wls[i] - wl);
            if (d < best) { best = d; k = i; }
        }
        if (k >= ledOrder.Count) return empty;
        return BuildDynamicSeries($"{ledOrder[k]} {channel}");
    }

    private List<PlotPair> GetPlotPairs()
    {
        var list = new List<PlotPair>();
        // Overlay when "graph all" is on OR whenever more than one sample is selected (so multi-select
        // always plots every selected sample, not just the active one).
        bool all = (_session.IsMultiSample || _session.HasIntensitySamples)
                   && (GraphAllSamples || _session.Store.GetSelectedSamples().Count > 1);

        if (_session.Store.Count > 0 && all)
        {
            foreach (var s in _session.Store.GetSelectedSamples())
                list.Add(PairFromSample(s));
        }
        else if (_session.Store.Count > 0)
        {
            // Single view follows the active sample (defaults to sample 0: the first ellipsometry
            // dataset for appended R/T, or the reflectance dataset when opened standalone).
            var active = _session.Store.ActiveSample ?? _session.Store.Samples.FirstOrDefault();
            if (active != null) list.Add(PairFromSample(active));
        }
        else if (_session.MeasuredData != null)
        {
            list.Add(new PlotPair
            {
                Kind = SampleDataType.Ellipsometry,
                EllMeas = _session.MeasuredData,
                EllGen = _session.GeneratedData,
                EllSmooth = _session.SmoothGeneratedData,
            });
        }

        return list;
    }

    // ---- model curves per sample ----------------------------------------
    // The session publishes the selected samples' model curves as lists parallel to the selection its generate started
    // from, and raises GeneratedChanged on a sample switch too, without regenerating. So each list belongs to the selection
    // taken when its entries change (a new publish), and a sample's curve is found by identity in it: never by position in
    // the current selection, never another sample's curve. A single dataset's model is GeneratedData alone.
    private readonly SampleCurves<EllipsometryData> _modelCurves = new(), _smoothCurves = new();
    private readonly SampleCurves<IntensityData> _intensityCurves = new();

    // GeneratedData when last seen, and the measured data it was made for (the session's one dataset then).
    private EllipsometryData _seenGenerated;
    private EllipsometryData _generatedFor;

    private void TrackGeneratedCurves()
    {
        var selected = _session.Store.GetSelectedSamples();
        _modelCurves.Track(_session.PerSampleGenerated, selected);
        _smoothCurves.Track(_session.PerSampleSmoothGenerated, selected);
        _intensityCurves.Track(_session.PerSampleGeneratedIntensity, selected);
        if (!ReferenceEquals(_session.GeneratedData, _seenGenerated))
        {
            _seenGenerated = _session.GeneratedData;
            _generatedFor = _session.MeasuredData;
        }
    }

    private sealed class SampleCurves<T> where T : class
    {
        private T[] _curves = System.Array.Empty<T>();
        private List<Data.SampleEntry> _samples = new();

        /// <summary>A list whose entries changed was just published, for the current selection.</summary>
        public void Track(List<T> list, List<Data.SampleEntry> selected)
        {
            if (list.SequenceEqual(_curves, ReferenceEqualityComparer.Instance)) return;
            _curves = list.ToArray();
            _samples = selected;
        }

        /// <summary>The curve made for <paramref name="s"/>; null when the last publish had none for it.</summary>
        public T For(Data.SampleEntry s)
        {
            int i = _samples.IndexOf(s);
            return i >= 0 && i < _curves.Length ? _curves[i] : null;
        }
    }

    private PlotPair PairFromSample(Data.SampleEntry s)
    {
        if (s.IsIntensity)
            return new PlotPair { Kind = s.DataType, IntMeas = s.Intensity, IntGen = _intensityCurves.For(s), Label = s.Label };

        var genE = _modelCurves.For(s);
        var genS = _smoothCurves.For(s);
        // No per-sample lists: the session generated for its one dataset (the lone sample, or the first dataset before
        // others were appended).
        if (_session.PerSampleGenerated.Count == 0 && _seenGenerated != null && ReferenceEquals(s.Data, _generatedFor))
        {
            genE = _seenGenerated;
            genS = _session.SmoothGeneratedData;
        }
        return new PlotPair { Kind = SampleDataType.Ellipsometry, EllMeas = s.Data, EllGen = genE, EllSmooth = genS, Label = s.Label };
    }

    /// <summary>Evenly spaced wavelength picks for angle-mode curves (dense simulated grids stay readable).</summary>
    private static int[] PickWavelengthIndexes(int count, int cap = 8)
    {
        if (count <= cap) return Enumerable.Range(0, count).ToArray();
        var idx = new int[cap];
        for (int i = 0; i < cap; i++)
            idx[i] = (int)Math.Round(i * (count - 1) / (double)(cap - 1));
        return idx.Distinct().ToArray();
    }

    /// <summary>A model has values only at the angles it was computed for, the selected ones: the others hold zeros. Measured
    /// data are real at every angle.</summary>
    private static bool ModelHasAngle(List<double> selectedAngles, List<double> angles, bool isGenerated, int a)
        => !isGenerated || selectedAngles.Count == 0 || selectedAngles.Contains(angles[a]);

    /// <summary>Selected ellipsometric channel vs angle of incidence — one curve per wavelength.</summary>
    private void AddSpectralVsAngle(List<PlotSeries> series, EllipsometryData d, bool isGenerated, string label, int sampleIndex)
    {
        if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
        var src = SelectedDataParameter switch
        {
            "Delta" => d.Delta,
            "N" => d.N,
            "C" => d.C,
            "S" => d.S,
            "DOP" => d.Depolarization,   // holds 1 − DOP: converted as it is read
            _ => d.Psi,
        };
        if (src == null || src.Count < 2) return;
        bool dop = SelectedDataParameter == "DOP";

        var angles = d.AnglesOfIncidence;
        int aCount = Math.Min(angles.Count, src.Count);
        int k = 0;
        foreach (int wi in PickWavelengthIndexes(d.Wavelengths.Length))
        {
            var xs = new List<double>(aCount);
            var ys = new List<double>(aCount);
            for (int a = 0; a < aCount; a++)
            {
                var arr = src[a];
                if (arr == null || wi >= arr.Length || !ModelHasAngle(d.SelectedAngles, angles, isGenerated, a)) continue;
                double v = dop ? 1.0 - arr[wi] : arr[wi];
                if (!double.IsFinite(v)) continue;
                xs.Add(angles[a]);
                ys.Add(v);
            }

            if (xs.Count >= 2)
            {
                series.Add(new PlotSeries
                {
                    X = xs.ToArray(),
                    Y = ys.ToArray(),
                    Name = isGenerated
                        ? $"/{SelectedDataParameter} Model {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"
                        : (string.IsNullOrEmpty(label)
                            ? $"{SelectedDataParameter} {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"
                            : $"{label}: {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"),
                    Color = isGenerated ? GeneratedColor : SampleColor(sampleIndex, k),
                    Thickness = 2.2,
                    IsDashed = isGenerated,
                    IsScatter = !isGenerated,   // measured: points, never connected
                    MarkerSize = MeasuredMarkerSize(xs.Count),
                    YAxisId = "Primary",
                    YAxisLabel = SelectedDataParameter,
                });
            }

            k++;
        }
    }

    /// <summary>Intensity channels vs angle of incidence — one curve per wavelength (both
    /// polarizations for polarized data).</summary>
    private void AddReflectanceVsAngle(List<PlotSeries> series, IntensityData d, bool isGenerated, string label, int sampleIndex)
    {
        if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
        var angles = d.AnglesOfIncidence;
        int aCount = Math.Min(angles.Count, d.Values.Count);
        if (aCount < 2) return;

        void AddChannel(List<double[]> src, string chan, int slotOffset)
        {
            int k = 0;
            foreach (int wi in PickWavelengthIndexes(d.Wavelengths.Length))
            {
                var xs = new List<double>(aCount);
                var ys = new List<double>(aCount);
                for (int a = 0; a < aCount; a++)
                {
                    var arr = a < src.Count ? src[a] : null;
                    if (arr == null || wi >= arr.Length || !ModelHasAngle(d.SelectedAngles, angles, isGenerated, a)
                        || !double.IsFinite(arr[wi])) continue;
                    xs.Add(angles[a]);
                    ys.Add(arr[wi]);
                }

                if (xs.Count >= 2)
                {
                    series.Add(new PlotSeries
                    {
                        X = xs.ToArray(),
                        Y = ys.ToArray(),
                        Name = isGenerated
                            ? $"/{chan} Model {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"
                            : (string.IsNullOrEmpty(label)
                                ? $"{chan} {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"
                                : $"{label}: {chan} {UnitConverter.WavelengthToDisplay(d.Wavelengths[wi]):G4}"),
                        Color = isGenerated ? GeneratedColor : SampleColor(sampleIndex, k + slotOffset),
                        Thickness = 2.2,
                        IsDashed = isGenerated,
                        IsScatter = !isGenerated,
                        MarkerSize = MeasuredMarkerSize(xs.Count),
                        YAxisId = "Primary",
                        YAxisLabel = d.DisplayChannel,
                    });
                }

                k++;
            }
        }

        AddChannel(d.Values, d.IsPolarized ? d.ChannelPLabel : d.DisplayChannel, 0);
        if (d.IsPolarized)
            AddChannel(d.SValues, d.ChannelSLabel, 1);
    }

    private void AddReflectance(List<PlotSeries> series, IntensityData d, bool isGenerated, string label, int sampleIndex = 0)
    {
        if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        var x = UnitConverter.WavelengthArrayToDisplay(d.Wavelengths);

        foreach (var angle in angles)
        {
            int idx = d.AnglesOfIncidence.IndexOf(angle);
            if (idx < 0 || idx >= d.Values.Count) continue;
            var y = d.Values[idx];
            if (y == null || y.Length == 0) continue;

            bool polarized = d.IsPolarized && idx < d.SValues.Count;
            string chanP = polarized ? d.ChannelPLabel : d.DisplayChannel;
            // The angle stays in the name when several are plotted (the legend shows and hides curves by name).
            string MeasuredName(string chan)
            {
                string baseName = angles.Count > 1 ? $"{chan} {angle:F1}°" : chan;
                return string.IsNullOrEmpty(label) ? baseName : $"{label}: {baseName}";
            }
            string name = isGenerated
                ? "/" + (angles.Count > 1 ? $"{chanP} Model {angle:F1}°" : $"{chanP} Model")
                : MeasuredName(chanP);

            series.Add(new PlotSeries
            {
                X = x,
                Y = y,
                Name = name,
                Color = isGenerated ? GeneratedColor : SampleColor(sampleIndex, 0),
                Thickness = 2.2,
                IsDashed = isGenerated,
                IsScatter = !isGenerated,
                MarkerSize = MeasuredMarkerSize(y.Length),
                YAxisId = "Primary",
                YAxisLabel = d.DisplayChannel,
            });

            if (polarized)
            {
                var ys = d.SValues[idx];
                if (ys == null || ys.Length == 0) continue;
                series.Add(new PlotSeries
                {
                    X = x,
                    Y = ys,
                    Name = isGenerated
                        ? "/" + (angles.Count > 1 ? $"{d.ChannelSLabel} Model {angle:F1}°" : $"{d.ChannelSLabel} Model")
                        : MeasuredName(d.ChannelSLabel),
                    Color = isGenerated ? GeneratedColor : SampleColor(sampleIndex, 1),
                    Thickness = 2.2,
                    IsDashed = isGenerated,
                    IsScatter = !isGenerated,
                    MarkerSize = MeasuredMarkerSize(ys.Length),
                    YAxisId = "Primary",
                    YAxisLabel = d.DisplayChannel,
                });
            }
        }
    }

    /// <summary>Measured points: large on sparse data (an FS-8's 8 LEDs), small on dense spectra so they still read as a trace.</summary>
    private static double MeasuredMarkerSize(int points) => points > 60 ? 4.0 : points > 25 ? 7.0 : 12.0;

    private void AddSpectral(List<PlotSeries> series, EllipsometryData d, bool isGenerated, string label, int sampleIndex = 0, bool markersOnly = false, bool smoothCurve = false, bool familyColors = false)
    {
        // Smooth Plot points follow the red/green family convention: Psi is ALWAYS a red shade and
        // Delta ALWAYS a green shade (shades rotate per sample), matching the n/k plot's families.
        // Standard curves: the FilmSense brand DEFAULT — Psi = FS red, Delta = FS gold (the first
        // sample; additional samples keep the rotating palette so they stay distinguishable).
        Color PsiColor() => familyColors ? NkRedShades[sampleIndex % NkRedShades.Length]
            : sampleIndex == 0 ? FsPsiRed : SampleColor(sampleIndex, 0);
        Color DeltaColor() => familyColors ? NkGreenShades[sampleIndex % NkGreenShades.Length]
            : sampleIndex == 0 ? FsDeltaGold : SampleColor(sampleIndex, 1);

        if (DoubleYAxis)
        {
            if (SelectedDataParameter is "Psi" or "Delta")
            {
                AddParamSeries(series, d, "psi", "Primary", "Psi", isGenerated, label, PsiColor(), markersOnly, smoothCurve);
                AddParamSeries(series, d, "delta", "Secondary", "Delta", isGenerated, label, DeltaColor(), markersOnly, smoothCurve);
            }
            else
            {
                AddParamSeries(series, d, "n", "Primary", "N", isGenerated, label, SampleColor(sampleIndex, 0), markersOnly, smoothCurve);
                AddParamSeries(series, d, "c", "Primary", "C", isGenerated, label, SampleColor(sampleIndex, 2), markersOnly, smoothCurve);
                AddParamSeries(series, d, "s", "Secondary", "S", isGenerated, label, SampleColor(sampleIndex, 1), markersOnly, smoothCurve);
            }
        }
        else
        {
            string key = SelectedDataParameter.ToLowerInvariant();
            string axisLabel = SelectedDataParameter;
            var color = key == "psi" ? PsiColor() : key == "delta" ? DeltaColor() : SampleColor(sampleIndex, 0);
            AddParamSeries(series, d, key, "Primary", axisLabel, isGenerated, label, color, markersOnly, smoothCurve);
        }
    }

    private void AddParamSeries(List<PlotSeries> series, EllipsometryData d, string key, string axisId, string axisLabel, bool isGenerated, string sampleLabel, Color color, bool markersOnly = false, bool smoothCurve = false)
    {
        // Psi-only data: its Delta, C, S and DOP are placeholder zeros (the data menu offers Psi and N alone).
        if (!d.HasDelta && key is not ("psi" or "n")) return;
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        int ai = 0;
        foreach (var angle in angles)
        {
            int idx = d.AnglesOfIncidence.IndexOf(angle);
            if (idx < 0) continue;

            double[] y;
            try { y = d.GetData(key, idx); }
            catch { continue; }
            if (y == null || y.Length == 0) continue;

            // Legend names stay minimal: "Psi", not "Psi [deg] 65.0deg" — the angle only appears
            // when several angles are actually plotted, the sample label only in multi-sample.
            string name;
            if (isGenerated)
            {
                name = string.Empty;
            }
            else
            {
                string baseName = angles.Count > 1 ? $"{axisLabel} {angle:F1}°" : axisLabel;
                name = string.IsNullOrEmpty(sampleLabel) ? baseName : $"{sampleLabel}: {baseName}";
            }

            // Model curves carry a real name (identifiable in Plot Studio / tooltips) but the
            // leading "/" keeps them OUT of the standard graph legend.
            if (isGenerated)
                name = "/" + (angles.Count > 1 ? $"{axisLabel} Model {angle:F1}°" : $"{axisLabel} Model");

            series.Add(new PlotSeries
            {
                X = UnitConverter.WavelengthArrayToDisplay(d.Wavelengths),
                Y = y,
                Name = name,
                // Smooth Plot: the dense model curve is DOTTED in the data's colour (user); the ordinary generated
                // overlay stays dashed white.
                Color = isGenerated && !smoothCurve ? GeneratedColor : color,
                Thickness = 2.2,
                IsDashed = isGenerated && !smoothCurve,
                LineStyle = isGenerated && smoothCurve ? PlotLineStyle.Dot : PlotLineStyle.Solid,
                // Measured data: filled dots, never connected; smaller on dense spectra so they read as a trace.
                IsScatter = markersOnly,
                IsOutline = false,
                MarkerSize = MeasuredMarkerSize(d.Wavelengths.Length),
                YAxisId = axisId,
                YAxisLabel = axisLabel,
            });

            ai++;
        }
    }

    /// <summary>Difference Mode: collapse a measured+generated pair into the residual (measured − model)
    /// for the active parameter(s), mirroring AddSpectral's axis layout.</summary>
    private void AddSpectralDifference(List<PlotSeries> series, EllipsometryData meas, EllipsometryData gen, string label, int sampleIndex = 0)
    {
        if (DoubleYAxis)
        {
            if (SelectedDataParameter is "Psi" or "Delta")
            {
                AddDiffParamSeries(series, meas, gen, "psi", "Primary", "Δ Psi", label, SampleColor(sampleIndex, 0));
                AddDiffParamSeries(series, meas, gen, "delta", "Secondary", "Δ Delta", label, SampleColor(sampleIndex, 1));
            }
            else
            {
                AddDiffParamSeries(series, meas, gen, "n", "Primary", "Δ N", label, SampleColor(sampleIndex, 0));
                AddDiffParamSeries(series, meas, gen, "c", "Primary", "Δ C", label, SampleColor(sampleIndex, 2));
                AddDiffParamSeries(series, meas, gen, "s", "Secondary", "Δ S", label, SampleColor(sampleIndex, 1));
            }
        }
        else
        {
            string key = SelectedDataParameter.ToLowerInvariant();
            string axisLabel = $"Δ {SelectedDataParameter}";
            AddDiffParamSeries(series, meas, gen, key, "Primary", axisLabel, label, SampleColor(sampleIndex, 0));
        }
    }

    private void AddDiffParamSeries(List<PlotSeries> series, EllipsometryData meas, EllipsometryData gen, string key, string axisId, string axisLabel, string sampleLabel, Color color)
    {
        if (!meas.HasDelta && key is not ("psi" or "n")) return;   // Psi-only data: no measured Delta, C or S to subtract from
        var angles = meas.SelectedAngles.Count > 0 ? meas.SelectedAngles : meas.AnglesOfIncidence;
        foreach (var angle in angles)
        {
            int mi = meas.AnglesOfIncidence.IndexOf(angle);
            int gi = gen.AnglesOfIncidence.IndexOf(angle);
            if (mi < 0 || gi < 0) continue;

            double[] ym, yg;
            try { ym = meas.GetData(key, mi); yg = gen.GetData(key, gi); }
            catch { continue; }
            if (ym == null || yg == null || ym.Length == 0) continue;

            int n = System.Math.Min(ym.Length, yg.Length);
            var diff = new double[n];
            for (int i = 0; i < n; i++)
            {
                diff[i] = ym[i] - yg[i];
                // Delta is kept on [-90, 270): across that seam the residual is the short way round, within ±180°.
                if (key == "delta") diff[i] -= 360 * Math.Round(diff[i] / 360);
            }

            string baseName = angles.Count > 1 ? $"{axisLabel} {angle:F1}°" : axisLabel;   // as AddParamSeries names them
            string name = string.IsNullOrEmpty(sampleLabel) ? baseName : $"{sampleLabel}: {baseName}";
            series.Add(new PlotSeries
            {
                X = UnitConverter.WavelengthArrayToDisplay(meas.Wavelengths),
                Y = diff,
                Name = name,
                Color = color,
                Thickness = 2.2,
                YAxisId = axisId,
                YAxisLabel = axisLabel,
            });
        }
    }

    private void AddTrajectory(List<PlotSeries> series, EllipsometryData d, bool isGenerated)
    {
        if (!d.HasDelta) return;   // Psi-only data: every trajectory pairs a placeholder channel (its model's is real)
        var (xKey, yKey) = ParseTrajectory(SelectedDataParameter);
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;

        foreach (var angle in angles)
        {
            int idx = d.AnglesOfIncidence.IndexOf(angle);
            if (idx < 0) continue;

            double[] xData, yData;
            try { xData = d.GetData(xKey, idx); yData = d.GetData(yKey, idx); }
            catch { continue; }
            if (xData == null || yData == null) continue;

            int n = Math.Min(xData.Length, yData.Length);
            for (int i = 0; i < n; i++)
            {
                double wl = i < d.Wavelengths.Length ? d.Wavelengths[i] : 550;
                series.Add(new PlotSeries
                {
                    X = new[] { xData[i] },
                    Y = new[] { yData[i] },
                    Name = string.Empty,
                    IsScatter = true,
                    IsOutline = isGenerated,
                    MarkerSize = isGenerated ? 12 : 7,
                    Color = PlotColors.WavelengthToColor(wl),
                });
            }
        }
    }

    private static (string xKey, string yKey) ParseTrajectory(string pair)
    {
        // "Y vs X" -> Y on vertical, X on horizontal
        var parts = pair.Split(new[] { " vs " }, StringSplitOptions.None);
        if (parts.Length != 2) return ("c", "n");
        return (parts[1].Trim().ToLowerInvariant(), parts[0].Trim().ToLowerInvariant());
    }

    private static string AxisTitleFor(string key) => key switch
    {
        "n" => "N",
        "c" => "C",
        "s" => "S",
        "psi" => "Psi",
        "delta" => "Delta",
        _ => key.ToUpperInvariant(),
    };

    // ---- dynamic time-series plot ---------------------------------------

    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildDynamicSeries(string paramName)
    {
        var series = new List<PlotSeries>();
        if (string.IsNullOrEmpty(paramName))
            return (series, "Time [s]", "Dynamic");

        var (x, y) = AppServices.Measurement.Dynamic.GetSeries(paramName);
        if (x.Length == 0) return (series, "Time [s]", $"Dynamic ({paramName})");

        series.Add(new PlotSeries
        {
            X = x,
            Y = y,
            Name = paramName,
            Color = Colors.OrangeRed,
            Thickness = 2.0,
            YAxisId = "Primary",
            YAxisLabel = paramName,
        });

        return (series, "Time [s]", $"Dynamic ({paramName})");
    }

    /// <summary>
    /// Builds the dynamic time-series from per-point analysis-model fit results (n/k/Thickness/MSE
    /// over the loaded dynamic series). X is the time, as for the measured channels, so the cursor, the replay
    /// frame and a click or a deletion all mean the same point; a live run's own fits (a subset of its points) plot against
    /// each fit's point time.
    /// </summary>
    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildDynamicModelSeries(
        AnalysisSession.DynamicAnalysisResults results, string paramName)
    {
        var series = new List<PlotSeries>();
        if (results == null || string.IsNullOrEmpty(paramName)
            || !results.Series.TryGetValue(paramName, out var y) || y.Length == 0)
            return (series, "Point #", "Dynamic");

        // The session's results hold one value per time point of the loaded series (deleting a point removes its result too);
        // a live run's carry their points' times.
        var times = AppServices.Measurement.IsCapturing
            ? results.Series.GetValueOrDefault(FilmSenseStudio.Measurement.MeasurementCoordinator.LiveFitTimeKey)
            : _session.CurrentDynamic?.DynamicTimes;
        bool vsTime = times != null && times.Length == y.Length;
        var x = new double[y.Length];
        for (int i = 0; i < x.Length; i++) x[i] = vsTime ? times[i] : i + 1;
        string xTitle = vsTime ? "Time [s]" : "Point #";

        series.Add(new PlotSeries
        {
            X = x,
            Y = y,
            Name = paramName,
            Color = Colors.OrangeRed,
            Thickness = 2.0,
            YAxisId = "Primary",
            YAxisLabel = paramName,
        });

        return (series, xTitle, $"Dynamic ({paramName})");
    }

    /// <summary>Per-wavelength measurement channels offered for a loaded dynamic time series.</summary>
    private static readonly string[] DynamicMeasChannels = { "Psi", "Delta", "N", "C", "S", "DOP", "Int" };

    /// <summary>
    /// Measurement-parameter names for a loaded dynamic dataset: "{Channel} {wl}nm" for each
    /// channel × wavelength (Psi/Delta/N/C/S/DOP/Int), plus any scalar channels (AlignX/AlignY/Temp).
    /// Empty when the dataset isn't a dynamic time series. Lets the Dynamic plot keep showing the raw
    /// measured signals vs time after a run stops (when there may be no model to derive results from).
    /// </summary>
    public IReadOnlyList<string> DynamicMeasurementNames(EllipsometryData data)
    {
        var names = new List<string>();
        if (data == null || !data.IsDynamic || data.Wavelengths == null) return names;
        foreach (var ch in DynamicMeasChannels)
            foreach (var wl in data.Wavelengths)
                names.Add($"{ch} {wl:0}nm");
        if (data.DynamicScalars != null)
            foreach (var key in data.DynamicScalars.Keys)
                names.Add(key);
        return names;
    }

    /// <summary>
    /// Builds a measurement time-series (X = time [s]) for a "{Channel} {wl}nm" name or a scalar name,
    /// read directly from a loaded dynamic dataset's per-time-point arrays.
    /// </summary>
    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildDynamicMeasurementSeries(
        EllipsometryData data, string name)
    {
        var series = new List<PlotSeries>();
        if (data == null || !data.IsDynamic || data.DynamicTimes == null || string.IsNullOrEmpty(name))
            return (series, "Time [s]", "Dynamic");

        var raw = ExtractDynamicMeasurement(data, name);
        if (raw == null || raw.Length == 0) return (series, "Time [s]", $"Dynamic ({name})");

        int n = Math.Min(raw.Length, data.DynamicTimes.Length);
        var x = new double[n];
        var y = new double[n];
        Array.Copy(data.DynamicTimes, x, n);
        Array.Copy(raw, y, n);

        series.Add(new PlotSeries
        {
            X = x,
            Y = y,
            Name = name,
            Color = Colors.OrangeRed,
            Thickness = 2.0,
            YAxisId = "Primary",
            YAxisLabel = name,
        });
        return (series, "Time [s]", $"Dynamic ({name})");
    }

    /// <summary>Pulls the time series for a scalar name, or a "{Channel} {wl}nm" per-wavelength channel.</summary>
    private static double[] ExtractDynamicMeasurement(EllipsometryData data, string name)
    {
        if (data.DynamicScalars != null && data.DynamicScalars.TryGetValue(name, out var scalar))
            return scalar;

        int sp = name.LastIndexOf(' ');
        if (sp <= 0) return null;
        string ch = name.Substring(0, sp);
        string wlTok = name.Substring(sp + 1);
        if (wlTok.EndsWith("nm", StringComparison.OrdinalIgnoreCase))
            wlTok = wlTok.Substring(0, wlTok.Length - 2);
        if (!double.TryParse(wlTok, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double wl))
            return null;

        int w = DynNearestWlIndex(data.Wavelengths, wl);
        if (w < 0) return null;

        List<double[]> src = ch switch
        {
            "Psi" => data.Psi,
            "Delta" => data.Delta,
            "N" => data.N,
            "C" => data.C,
            "S" => data.S,
            "DOP" => data.Depolarization,   // holds 1 − DOP: converted as it is read
            "Int" => data.Intensity,
            _ => null,
        };
        if (src == null) return null;
        bool dop = ch == "DOP";

        var y = new double[src.Count];
        for (int t = 0; t < src.Count; t++)
            y[t] = (src[t] != null && w < src[t].Length) ? (dop ? 1.0 - src[t][w] : src[t][w]) : double.NaN;
        return y;
    }

    /// <summary>Index of the wavelength nearest <paramref name="wl"/> nm (handles rounded labels).</summary>
    private static int DynNearestWlIndex(double[] wavelengths, double wl)
    {
        if (wavelengths == null || wavelengths.Length == 0) return -1;
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < wavelengths.Length; i++)
        {
            double d = Math.Abs(wavelengths[i] - wl);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    // ---- n/k plot -------------------------------------------------------

    // n is ALWAYS a shade of red and k ALWAYS a shade of green, so with several overlaid layers/samples
    // the two families stay instantly recognizable. Index 0 = the active layer's solid curves; overlays
    // walk the remaining (dashed) shades, ordered strong → light → dark → … so consecutive overlays
    // contrast sharply instead of blending.
    private static readonly Color[] NkRedShades =
    {
        Colors.OrangeRed, Colors.Pink, Colors.DarkRed, Colors.LightSalmon,
        Colors.DeepPink, Colors.MistyRose, Colors.Firebrick, Colors.PaleVioletRed,
    };

    private static readonly Color[] NkGreenShades =
    {
        Colors.LimeGreen, Colors.PaleGreen, Colors.DarkGreen, Colors.MediumSpringGreen,
        Colors.YellowGreen, Colors.Honeydew, Colors.SeaGreen, Colors.GreenYellow,
    };

    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildNkSeries()
    {
        var series = new List<PlotSeries>();
        var ri = _session.RefractiveIndex;
        if (ri == null || ri.Wavelengths == null || ri.Wavelengths.Length == 0)
            return (series, UnitConverter.WavelengthAxisTitle, "Optical Properties");

        var wl = UnitConverter.WavelengthArrayToDisplay(ri.Wavelengths);
        var (primary, secondary) = UnitConverter.OpticalToDisplay(ri.N, ri.K);
        string primaryLabel = UnitConverter.PrimaryOpticalLabel;
        string secondaryLabel = UnitConverter.SecondaryOpticalLabel;

        // Channel filter (n + k / n only / k only). With a single visible channel everything moves to
        // the PRIMARY axis so the plot doesn't show an empty second axis.
        bool showN = NkChannelMode != 2;
        bool showK = NkChannelMode != 1;
        string kAxisId = showN ? "Secondary" : "Primary";

        // The ACTIVE layer's curves carry the sample they belong to (multi-sample sessions) AND
        // the layer's name ("n, Ta2O5") so the identity survives into legends / Plot Studio;
        // for uniaxial layers, distinguish ordinary (XY) and extraordinary (Z) arms.
        string samplePrefix = _session.IsMultiSample && _session.Store.ActiveSample is { } act
            ? $"{act.DisplayLabel} · "
            : string.Empty;
        string layerTag = string.IsNullOrWhiteSpace(ri.LayerLabel) ? "" : $", {ri.LayerLabel}";
        string pBase = $"{samplePrefix}{primaryLabel}{layerTag}";
        string sBase = $"{samplePrefix}{secondaryLabel}{layerTag}";
        string firstArm = ri.IsBiaxial ? "X" : "XY";   // a biaxial layer: X, Y and Z
        string pName = ri.IsUniaxial ? $"{pBase} ({firstArm})" : pBase;
        string sName = ri.IsUniaxial ? $"{sBase} ({firstArm})" : sBase;

        // Wavelengths shown: the curve, the curve plus dots at the data's wavelengths, or the dots only.
        bool dots = NkWavelengthMode != 0 && ri.HasDataPoints;
        bool curves = NkWavelengthMode != 2 || !ri.HasDataPoints;
        double[] dataWl = dots ? UnitConverter.WavelengthArrayToDisplay(ri.DataWavelengths) : null;
        const double NkDotSize = 7;

        if (curves && showN)
            series.Add(new PlotSeries { X = wl, Y = primary, Name = pName, Color = NkRedShades[0], Thickness = 2.2, YAxisId = "Primary", YAxisLabel = primaryLabel });
        if (curves && showK)
            series.Add(new PlotSeries { X = wl, Y = secondary, Name = sName, Color = NkGreenShades[0], Thickness = 2.2, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
        if (dots)
        {
            var (dp, ds) = UnitConverter.OpticalToDisplay(ri.DataN, ri.DataK);
            if (showN)
                series.Add(new PlotSeries { X = dataWl, Y = dp, Name = $"{pName} (data λ)", Color = NkRedShades[0], IsScatter = true, MarkerSize = NkDotSize, YAxisId = "Primary", YAxisLabel = primaryLabel });
            if (showK)
                series.Add(new PlotSeries { X = dataWl, Y = ds, Name = $"{sName} (data λ)", Color = NkGreenShades[0], IsScatter = true, MarkerSize = NkDotSize, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
        }

        if (ri.IsUniaxial && curves)
        {
            var (primaryZ, secondaryZ) = UnitConverter.OpticalToDisplay(ri.NZ, ri.KZ);
            if (showN)
                series.Add(new PlotSeries { X = wl, Y = primaryZ, Name = $"{pBase} (Z)", Color = NkRedShades[1], Thickness = 2.2, IsDashed = true, YAxisId = "Primary", YAxisLabel = primaryLabel });
            if (showK)
                series.Add(new PlotSeries { X = wl, Y = secondaryZ, Name = $"{sBase} (Z)", Color = NkGreenShades[1], Thickness = 2.2, IsDashed = true, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
        }

        if (ri.IsBiaxial && curves)
        {
            var (primaryY, secondaryY) = UnitConverter.OpticalToDisplay(ri.NY, ri.KY);
            if (showN)
                series.Add(new PlotSeries { X = wl, Y = primaryY, Name = $"{pBase} (Y)", Color = NkRedShades[2 % NkRedShades.Length], Thickness = 2.2, IsDashed = true, YAxisId = "Primary", YAxisLabel = primaryLabel });
            if (showK)
                series.Add(new PlotSeries { X = wl, Y = secondaryY, Name = $"{sBase} (Y)", Color = NkGreenShades[2 % NkGreenShades.Length], Thickness = 2.2, IsDashed = true, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
        }

        // Index gradient: the center curve above is the host index; overlay the TOP and BOTTOM
        // interface indices computed by the session (linear scale or EMA void mix). Conversion
        // happens on the interface n,k so dielectric-function display stays right.
        bool gradient = ri.HasGradient;
        if (gradient && curves)
        {
            var (pTop, sTop) = UnitConverter.OpticalToDisplay(ri.GradientTopN, ri.GradientTopK);
            var (pBot, sBot) = UnitConverter.OpticalToDisplay(ri.GradientBottomN, ri.GradientBottomK);

            if (showN)
            {
                series.Add(new PlotSeries { X = wl, Y = pTop, Name = $"{pName} (top)", Color = NkRedShades[1], Thickness = 1.8, IsDashed = true, YAxisId = "Primary", YAxisLabel = primaryLabel });
                series.Add(new PlotSeries { X = wl, Y = pBot, Name = $"{pName} (bottom)", Color = NkRedShades[2 % NkRedShades.Length], Thickness = 1.8, IsDashed = true, YAxisId = "Primary", YAxisLabel = primaryLabel });
            }

            if (showK)
            {
                series.Add(new PlotSeries { X = wl, Y = sTop, Name = $"{sName} (top)", Color = NkGreenShades[1], Thickness = 1.8, IsDashed = true, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
                series.Add(new PlotSeries { X = wl, Y = sBot, Name = $"{sName} (bottom)", Color = NkGreenShades[2 % NkGreenShades.Length], Thickness = 1.8, IsDashed = true, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
            }
        }

        // Comparison overlays: each right-clicked layer's material, computed over the SAME wavelength
        // grid as the selected layer and drawn dashed — n in the next red shade, k in the next green
        // shade (label carries sample + layer). With the data wavelengths only, they are dots at those
        // wavelengths too. Guarded so a misbehaving material can't take down the whole n/k plot.
        int ci = ri.IsBiaxial ? 3 : ri.IsUniaxial ? 2 : (gradient ? 3 : 1);   // shades already used by the active layer's curves
        foreach (var c in _session.NkComparisons)
        {
            if (c?.Material == null) continue;
            try
            {
                bool asDots = !curves;
                var (cn, ck, _) = c.Material.CalculateOpticalConstants(asDots ? ri.DataWavelengths : ri.Wavelengths);
                if (cn == null || ck == null) continue;
                var (cp, cs) = UnitConverter.OpticalToDisplay(cn, ck);
                var nColor = NkRedShades[ci % NkRedShades.Length];
                var kColor = NkGreenShades[ci % NkGreenShades.Length];
                if (asDots)
                {
                    if (showN)
                        series.Add(new PlotSeries { X = dataWl, Y = cp, Name = $"{c.Label} · {primaryLabel} (data λ)", Color = nColor, IsScatter = true, MarkerSize = NkDotSize, YAxisId = "Primary", YAxisLabel = primaryLabel });
                    if (showK)
                        series.Add(new PlotSeries { X = dataWl, Y = cs, Name = $"{c.Label} · {secondaryLabel} (data λ)", Color = kColor, IsScatter = true, MarkerSize = NkDotSize, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
                }
                else
                {
                    if (showN)
                        series.Add(new PlotSeries { X = wl, Y = cp, Name = $"{c.Label} · {primaryLabel}", Color = nColor, Thickness = 1.6, IsDashed = true, YAxisId = "Primary", YAxisLabel = primaryLabel });
                    if (showK)
                        series.Add(new PlotSeries { X = wl, Y = cs, Name = $"{c.Label} · {secondaryLabel}", Color = kColor, Thickness = 1.6, IsDashed = true, YAxisId = kAxisId, YAxisLabel = secondaryLabel });
                }
                ci++;
            }
            catch
            {
                // Skip an overlay whose material can't compute on this grid.
            }
        }

        string channelText = showN && showK ? $"{primaryLabel}/{secondaryLabel}" : showN ? primaryLabel : secondaryLabel;
        string layerSuffix = string.IsNullOrWhiteSpace(ri.LayerLabel) ? "" : $" - {ri.LayerLabel}";
        return (series, UnitConverter.WavelengthAxisTitle, $"Optical Properties ({channelText}){layerSuffix}");
    }
}
