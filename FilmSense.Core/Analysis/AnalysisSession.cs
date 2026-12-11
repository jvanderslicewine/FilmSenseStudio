#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;
using Newtonsoft.Json;

namespace FilmSenseStudio.Analysis;

/// <summary>Which arm of an anisotropic (uniaxial) layer to plot in the optical-properties view.</summary>
/// <summary>The direction(s) of an anisotropic layer the n/k plot shows: every one, the first (XY; a biaxial
/// layer's X), Z, or a biaxial layer's Y.</summary>
public enum OpticalAxis { Both, XY, Z, Y }

/// <summary>Result of a fit operation surfaced to the UI.</summary>
public sealed record FitOutcome(
    bool Succeeded, double Mse, IReadOnlyList<(string Name, double Value)> Parameters,
    IReadOnlyDictionary<string, double> Errors = null,
    IReadOnlyDictionary<string, double> PerSampleMse = null)
{
    /// <summary>Why a failed fit fitted nothing, for the status line (null when there is nothing to say).</summary>
    public string Message { get; init; }

    /// <summary>The fit was cancelled (<see cref="AnalysisSession.CancelFit"/>) before it finished. The models hold the
    /// best values it had reached (<see cref="KeptProgress"/>) or, when it had not improved on them yet, their values
    /// from before it; <see cref="Mse"/> is theirs.</summary>
    public bool Cancelled { get; init; }

    /// <summary>A cancelled fit that had already lowered the RMSE: the models hold where it stopped, one undo from
    /// where it started.</summary>
    public bool KeptProgress { get; init; }
}

/// <summary>A stored model state (before/after a fit) the user can revert to.</summary>
public sealed class ModelSnapshot
{
    public string Label { get; init; } = string.Empty;
    public double Mse { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;
    public string ModelJson { get; init; } = string.Empty;

    /// <summary>System Model mode: the whole setup (system parameters and beam-splitter chips) instead of one model.</summary>
    public string SystemSetupJson { get; init; }

    /// <summary>
    /// Multi-sample: EVERY sample's model, by sample index (the active one too), so a reset puts each sample's own
    /// (MSA) values back — the active model alone would leave the other samples' MSA values as they were fit.
    /// Null for a single sample.
    /// </summary>
    public string[] SampleModelJsons { get; init; }

    /// <summary>Brief note describing what changed in the model vs the previous snapshot (e.g. "Added
    /// roughness", "L1 →Oscillator", "+2 osc"); empty when only parameter values were fit/edited.</summary>
    public string Change { get; init; } = string.Empty;

    public string Display => string.IsNullOrEmpty(Change)
        ? $"{Time:HH:mm:ss}  {Label}  (RMSE {Fmt(Mse)})"
        : $"{Time:HH:mm:ss}  {Label}  ·  {Change}  (RMSE {Fmt(Mse)})";

    private static string Fmt(double mse) => double.IsNaN(mse) ? "-" : mse.ToString("0.####");
}

/// <summary>
/// Central analysis state and operations: the loaded measurement(s), the optical model,
/// generated (model) spectra, multi-sample (MSA) store, and the optical-constants for the
/// currently inspected layer. Backed by the ported Optimize / OptimizeMSA engines.
/// </summary>
public sealed partial class AnalysisSession
{
    private static readonly JsonSerializerSettings ModelJsonSettings = new()
    {
        TypeNameHandling = TypeNameHandling.All,
        Formatting = Formatting.Indented,
        SerializationBinder = new Model.LegacyTypeBinder(),   // older saves name the oscillator container differently
    };

    public EllipsometryData MeasuredData { get; private set; }
    public EllipsometryData GeneratedData { get; private set; }
    public ModelObject Model { get; private set; } = new();
    public MultiSampleStore Store { get; } = new();
    public List<EllipsometryData> PerSampleGenerated { get; } = new();

    /// <summary>Generated (model) reflectance per selected sample, aligned with <see cref="PerSampleGenerated"/>; null for ellipsometry samples.</summary>
    public List<IntensityData> PerSampleGeneratedIntensity { get; } = new();

    /// <summary>
    /// "Smooth Plot": when enabled, <see cref="GenerateAsync"/> also computes the model on a DENSE 1 nm
    /// grid across the measured range, whatever the layers' own grids, with the LED lineshapes interpolated
    /// between the real LEDs (<see cref="ComputeSmoothGenerated"/>), so the spectral view can draw the model
    /// as a smooth curve with the multi-wavelength measured data as circles. Set by the graph options toggle;
    /// the toggle regenerates.
    /// </summary>
    public bool SmoothPlotEnabled { get; set; }

    /// <summary>Dense-grid generated data (single-sample path) when Smooth Plot is on; else null.</summary>
    public EllipsometryData SmoothGeneratedData { get; private set; }

    /// <summary>Dense-grid generated data per selected sample (MSA path), aligned with
    /// <see cref="PerSampleGenerated"/>; entries are null for intensity samples or when Smooth Plot is off.</summary>
    public List<EllipsometryData> PerSampleSmoothGenerated { get; } = new();
    public RefractiveIndexData RefractiveIndex { get; private set; }
    public string LastFileName { get; private set; } = string.Empty;

    /// <summary>The active sample's intensity (R/T) data, when the active sample is reflectance/transmittance.</summary>
    public IntensityData MeasuredIntensity => Store.ActiveSample?.Intensity;

    /// <summary>True when any loaded sample is reflectance/transmittance.</summary>
    public bool HasIntensitySamples => Store.Samples.Any(s => s.IsIntensity);

    /// <summary>True when a transmittance (T) dataset has been appended (drives substrate-thickness UI).</summary>
    public bool HasTransmissionSamples => Store.Samples.Any(s => s.DataType == SampleDataType.Transmission);

    /// <summary>
    /// Whether intensity (reflectance + transmittance) data is included in the fit. Stored on the model
    /// (for serialization) but kept identical across every sample model via
    /// <see cref="SetIntensityFitEnabled"/> so it does not flip when the active sample changes (each
    /// sample has its own model clone).
    /// </summary>
    public bool IntensityFitEnabled => Model?.IntensityFitEnabled ?? false;

    /// <summary>Sets the intensity-fit flag on the active model AND every sample model (a global setting).</summary>
    public void SetIntensityFitEnabled(bool on)
    {
        if (Model != null) Model.IntensityFitEnabled = on;
        foreach (var s in Store.Samples)
            if (s.Model != null) s.Model.IntensityFitEnabled = on;
    }

    /// <summary>
    /// True when the substrate's bulk thickness should be shown/edited: transmission data is loaded,
    /// or backside reflection is enabled (both use the substrate thickness for absorption).
    /// </summary>
    public bool ShowSubstrateThickness => HasTransmissionSamples || (Model?.IncludeBacksideReflection ?? false);

    /// <summary>True when fitting/generation should use the multi-sample (Store-driven) path.</summary>
    private bool UseMsaPath => Store.Count > 1 || HasIntensitySamples;

    /// <summary>The samples a fit uses: those marked for fitting, reflectance/transmittance only while the intensity fit
    /// is on (otherwise they are shown, not fitted). Every fit and RMSE takes its samples from here, so they agree.</summary>
    private List<SampleEntry> FitSampleSet(ModelObject model = null)
    {
        var fitSamples = Store.GetFitSamples();
        if (!((model ?? Model)?.IntensityFitEnabled ?? false))
            fitSamples = fitSamples.Where(s => !s.IsIntensity).ToList();
        return fitSamples;
    }

    /// <summary>The joint fit of <paramref name="fitSamples"/> over all the samples <paramref name="all"/> (the store, in
    /// order): a cross-sample reference names a sample by its store position ("@S2" is the third sample, fitted or not),
    /// so the samples left out of the fit stay in the list without weight.</summary>
    private static OptimizeMSA JointFit(List<SampleEntry> all, List<SampleEntry> fitSamples, int maxIter = 100, bool useRange = false) =>
        fitSamples.Count == all.Count
            ? new OptimizeMSA(fitSamples, maxIter, useRange)
            : new OptimizeMSA(all, maxIter, useRange, inFit: fitSamples);

    /// <summary>Layer index (list index) whose optical constants are plotted in the n/k view.</summary>
    public int OpticalPropertiesLayerIndex { get; set; } = -1;

    /// <summary>
    /// Which arm of an anisotropic layer to plot: Both (XY + Z overlay), or a single direction
    /// when the user graphs one arm explicitly.
    /// </summary>
    public OpticalAxis OpticalPropertiesAxis { get; set; } = OpticalAxis.Both;

    // ---- n/k comparison overlays ----------------------------------------

    /// <summary>A material whose optical constants are overlaid (dashed) on the n/k plot for comparison
    /// against the selected layer. Right-click a layer to add it.</summary>
    public sealed record NkComparison(string Label, FilmSenseStudio.Model.IMaterialModel Material, string ColorHex);

    private readonly List<NkComparison> _nkComparisons = new();

    /// <summary>Materials currently overlaid (dashed) on the n/k plot for comparison.</summary>
    public IReadOnlyList<NkComparison> NkComparisons => _nkComparisons;

    /// <summary>Raised when the n/k comparison overlay set changes (host rebuilds the n/k plot).</summary>
    public event EventHandler NkComparisonsChanged;

    /// <summary>Distinct overlay colors, cycled by current count; chosen to avoid the primary n/k
    /// curves' OrangeRed/DeepSkyBlue (and the uniaxial Gold/MediumSpringGreen arms).</summary>
    private static readonly string[] NkComparisonPalette =
        { "#22C55E", "#A855F7", "#F59E0B", "#14B8A6", "#EC4899", "#84CC16" };

    /// <summary>Adds the given layer's material to the n/k comparison overlay (no-op if the index is
    /// invalid or that exact material is already overlaid). The overlay label carries the layer name,
    /// its stack position, and — in a multi-sample session — the sample it came from, so the legend
    /// stays readable with several overlays: "2-1 10nm TiN si: TiN (L2)".</summary>
    public void AddNkComparison(int layerIndex)
    {
        if (Model?.Layers == null || layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        var layer = Model.Layers[layerIndex];
        var material = layer?.Material;
        if (material == null) return;
        if (_nkComparisons.Any(c => ReferenceEquals(c.Material, material))) return;

        string label = $"{layer.Name} (L{layerIndex})";
        if (IsMultiSample && Store.ActiveSample is { } active && !string.IsNullOrWhiteSpace(active.Label))
            label = $"{active.Label}: {label}";

        string colorHex = NkComparisonPalette[_nkComparisons.Count % NkComparisonPalette.Length];
        _nkComparisons.Add(new NkComparison(label, material, colorHex));
        NkComparisonsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes all n/k comparison overlays (raises the change event only if any were present).</summary>
    public void ClearNkComparisons()
    {
        if (_nkComparisons.Count == 0) return;
        _nkComparisons.Clear();
        NkComparisonsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes a single comparison overlay by its material (used by a per-item remove).</summary>
    public void RemoveNkComparison(FilmSenseStudio.Model.IMaterialModel material)
    {
        if (material == null) return;
        int removed = _nkComparisons.RemoveAll(c => ReferenceEquals(c.Material, material));
        if (removed > 0) NkComparisonsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops stale comparison overlays on a new file/model load (no event; the subsequent
    /// MeasuredChanged/ModelChanged already triggers a plot rebuild).</summary>
    private void ClearNkComparisonsSilently() => _nkComparisons.Clear();

    /// <summary>Visible spectral X-range (nm) used to constrain fitting; NaN = full range.</summary>
    public double VisibleRangeMin { get; set; } = double.NaN;
    public double VisibleRangeMax { get; set; } = double.NaN;

    /// <summary>When enabled, the fit also optimizes the angle of incidence (single-sample only).</summary>
    public bool FitAngleEnabled { get; set; }

    private const int MaxHistory = 30;

    /// <summary>Left-click reset's position in <see cref="History"/>: the snapshot it last restored (-1 = none), so
    /// repeated clicks keep stepping back instead of bouncing between the two newest states. Any new snapshot resets it.</summary>
    private int _resetCursor = -1;

    /// <summary>The snapshot at <see cref="_resetCursor"/> and the history's length when it was set: the cursor only holds
    /// while both are unchanged (System Model snapshots, a history swapped on entering or leaving the mode, or a cleared one
    /// would leave it pointing elsewhere).</summary>
    private ModelSnapshot _resetCursorSnapshot;
    private int _resetCursorCount;

    private void SetResetCursor(int index)
    {
        _resetCursor = index >= 0 && index < History.Count ? index : -1;
        _resetCursorSnapshot = _resetCursor >= 0 ? History[_resetCursor] : null;
        _resetCursorCount = History.Count;
    }

    /// <summary><see cref="_resetCursor"/>, or -1 once the history has changed since it was set.</summary>
    private int ValidResetCursor =>
        _resetCursor >= 0 && _resetCursor < History.Count && History.Count == _resetCursorCount
        && ReferenceEquals(History[_resetCursor], _resetCursorSnapshot) ? _resetCursor : -1;

    /// <summary>Safety cap on point-by-point n,k -> auto-oscillator refinement passes in the multi-step
    /// extraction. The loop normally stops earlier, when the MSE stops improving (see
    /// <see cref="NkPatience"/>/<see cref="NkMinRelGain"/>); this is just a backstop.</summary>
    private const int NkRefinePasses = 20;

    /// <summary>A refine pass "improved" if it cut the MSE by at least this fraction (0.2%).</summary>
    private const double NkMinRelGain = 0.002;

    /// <summary>Stop refining after this many consecutive passes without a meaningful improvement.</summary>
    private const int NkPatience = 3;

    /// <summary>Max oscillators the misfit-guided refine may add at the end of the multi-step extraction
    /// (it stops earlier once an added oscillator no longer lowers the MSE).</summary>
    private const int MisfitRefineMaxAdd = 8;

    /// <summary>
    /// Secondary (necessary) condition for the misfit-refine to KEEP an added oscillator: its integrated
    /// eps2 strength (area under its ε₂ over the measured energy grid) must be at least this fraction of
    /// the model's total integrated eps2. Using AREA (not peak) stops a tall narrow noise spike from
    /// passing. The primary gate is still the MSE-improvement test; this is applied on top of it.
    /// </summary>
    private const double MisfitMinFractionalStrength = 0.01;

    /// <summary>
    /// Absolute floor (eps2·eV) on an added oscillator's integrated eps2 strength, applied alongside
    /// <see cref="MisfitMinFractionalStrength"/>. Stops a relative pass on a near-transparent film where the
    /// total integrated strength is itself tiny (so a meaningless oscillator could clear the fraction test).
    /// </summary>
    private const double MisfitMinAbsStrength = 0.01;

    private FitOutcome _lastOutcome;

    /// <summary>Raised when the last fit's results no longer belong to the data (other data, or a project without a fit, was
    /// opened): the Results panel and the fit status clear.</summary>
    public event EventHandler LastFitCleared;

    /// <summary>The last fit's results go with the data they were fit on: other data drops them, so a project saved after
    /// it does not carry them as its own.</summary>
    private void ForgetLastFit()
    {
        if (_lastOutcome == null) return;
        _lastOutcome = null;
        LastFitCleared?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Wavelengths (nm) over which the point-by-point n,k expansion holds k pinned to 0 - the film's
    /// transparent (Cauchy) range, set just before the multi-step extraction's expansion stage so a
    /// residual thickness error cannot leak into spurious visible absorption. Null outside that stage
    /// (cleared in the extraction's finally block) so interactive extractions are unaffected.
    /// </summary>
    private HashSet<double> _transparentKZeroWls;

    /// <summary>Stored model states (most recent last), capped at <see cref="MaxHistory"/>.</summary>
    public List<ModelSnapshot> History { get; } = new();

    public event EventHandler HistoryChanged;

    public bool IsMultiSample => Store.Count > 1;

    // ---- Mapping (translation) dataset state ------------------------------

    /// <summary>The loaded mapping dataset, or null when the current data is not a map.</summary>
    public MapData CurrentMap { get; private set; }

    /// <summary>Indices into <see cref="MapData.Points"/> currently selected for analysis.</summary>
    public IReadOnlyList<int> SelectedMapPoints => _selectedMapPoints;

    private readonly List<int> _selectedMapPoints = new();

    // ---- Dynamic (time-series) selection state ----------------------------

    /// <summary>
    /// The full loaded dynamic series (every time point), or null when the current data is not a
    /// dynamic series. Retained while <see cref="MeasuredData"/> holds only the single selected
    /// time-point slice that the spectral view + Fit operate on (mirrors <see cref="CurrentMap"/>).
    /// </summary>
    public EllipsometryData CurrentDynamic { get; private set; }

    private int _selectedDynamicIndex;

    /// <summary>Index of the time point currently materialized as the active fit target.</summary>
    public int SelectedDynamicIndex
    {
        get => _selectedDynamicIndex;
        set => SetSelectedDynamicPoint(value);
    }

    /// <summary>Number of time points in the loaded dynamic series (0 when not a dynamic series).</summary>
    public int DynamicPointCount => CurrentDynamic?.DynamicTimes?.Length ?? 0;

    /// <summary>Set while the Graphs "play" replay is running. The dynamic time-series views read it to
    /// reveal the curve progressively (only up to <see cref="SelectedDynamicIndex"/>) instead of drawing
    /// the whole stream at once — so playback looks like a live capture. Pure view state; no event (the
    /// per-point <see cref="DynamicSelectionChanged"/> already drives the refreshes that read this).</summary>
    public bool IsDynamicPlaying { get; set; }

    /// <summary>True when the loaded dynamic series came from Simulate (its label starts with
    /// "Simulated") — the Graphs view offers to replay the capture over time in that case.</summary>
    public bool IsDynamicSimulated =>
        DynamicPointCount > 1 && (LastFileName?.StartsWith("Simulated", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Time (seconds) of the selected dynamic point, or NaN when not a dynamic series.</summary>
    public double SelectedDynamicTime =>
        CurrentDynamic?.DynamicTimes is { Length: > 0 } t && _selectedDynamicIndex >= 0 && _selectedDynamicIndex < t.Length
            ? t[_selectedDynamicIndex] : double.NaN;

    /// <summary>Raised when the selected dynamic time point changes, or a dynamic series loads/clears.</summary>
    public event EventHandler DynamicSelectionChanged;

    /// <summary>Nudges the dynamic (vs-time) views to re-plot without changing the selected point — used when
    /// <see cref="IsDynamicPlaying"/> flips (play start/stop) so the progressive "reveal over time" view is
    /// applied or cleared immediately.</summary>
    public void RaiseDynamicViewsRefresh() => DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised when a map dataset is loaded or cleared.</summary>
    public event EventHandler MapChanged;

    /// <summary>Raised when the set of selected map points changes.</summary>
    public event EventHandler MapSelectionChanged;

    /// <summary>
    /// Raised when the map's contents change without a reload: points deleted, or per-point fit
    /// results added/updated by the sequential map fit. Hosts re-sync menus and redraw (no tab switch).
    /// </summary>
    public event EventHandler MapResultsChanged;

    public event EventHandler MeasuredChanged;
    public event EventHandler GeneratedChanged;
    public event EventHandler ModelChanged;
    public event EventHandler SamplesChanged;
    public event EventHandler<FitOutcome> FitCompleted;

    public AnalysisSession()
    {
        // Record every model change to the review log (in addition to the labelled snapshots).
        ModelChanged += (_, _) => LogOnModelChanged();
        ModelChanged += (_, _) => RecordUndoPoint();
        // A new set of samples starts a new undo baseline at once (older entries can't restore into it), so the first
        // edit after it is undoable.
        SamplesChanged += (_, _) => RecordUndoPoint();
    }

    /// <summary>Requests the spectral plots zoom to a wavelength window (nm); used by the expanding extraction.</summary>
    public event EventHandler<(double MinNm, double MaxNm)> VisibleRangeRequested;

    // ---- File operations -------------------------------------------------

    public void OpenFsData(string filePath)
    {
        var data = FsDataParser.Open(filePath);

        // A multi-point dynamic (time-series) file loads as a selectable series (slice = fit target).
        if (data?.DynamicTimes is { Length: > 1 })
        {
            LoadDynamicSeries(data, System.IO.Path.GetFileName(filePath));
            return;
        }
        LoadFsData(data, System.IO.Path.GetFileName(filePath));
    }

    /// <summary>The opened file's data (read first, so a file that can't be read says so at once).</summary>
    private void LoadFsData(EllipsometryData data, string fileName)
    {
        if (DeferLoad(() => LoadFsData(data, fileName))) return;   // after the running fit

        ForgetLastFit();      // first: leaving multi-sample mode below posts its own note
        ClearSystemModel();   // before the data defaults: leaving System Model mode puts the analysis model back
        ApplyLedDefaultForData(data);
        MeasuredData = data;
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearMap();
        ClearNkComparisonsSilently();
        LastFileName = fileName;

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Opens a Film Sense mapping (translation) data file. The map becomes the current dataset and
    /// the first map point is auto-selected so the spectral plots have data immediately. Other map
    /// points are materialized lazily via <see cref="SelectMapPoints"/>.
    /// </summary>
    public void OpenMapData(string filePath)
    {
        // Two mapping formats: native Film Sense translation data, and Psi/Intensity spectral
        // maps ("AOI X Y wl..." header). Route by content.
        var map = FsMapDataParser.IsMapFile(filePath)
            ? FsMapDataParser.Open(filePath)
            : PsiMapDataParser.Open(filePath);
        // A saved map's camera pictures sit beside it: "Wafer 3.txt" has "Wafer 3_images".
        string images = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(filePath) ?? ".",
            System.IO.Path.GetFileNameWithoutExtension(filePath) + "_images");
        if (map != null && System.IO.Directory.Exists(images)) map.ImagesFolder = images;
        LoadMap(map, System.IO.Path.GetFileName(filePath));
    }

    /// <summary>Makes a map the current dataset with point <paramref name="selected"/> selected (the open-a-map-file path).</summary>
    public void LoadMap(MapData map, string label, int selected = 0)
    {
        if (map == null || map.Points.Count == 0)
            throw new FsDataParser.FsParseException("Mapping file contains no measurement points.");
        selected = Math.Clamp(selected, 0, map.Points.Count - 1);
        if (DeferLoad(() => LoadMap(map, label, selected))) return;   // after the running fit

        ForgetLastFit();   // first: leaving multi-sample mode below posts its own note
        // A map replaces any loaded dynamic series (the other open paths do this through ClearMap).
        ClearDynamic();
        CurrentMap = map;
        ApplyLedDefaultForData(map.ToEllipsometryData(selected));
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearNkComparisonsSilently();
        LastFileName = label;

        _selectedMapPoints.Clear();
        _selectedMapPoints.Add(selected);
        MeasuredData = map.ToEllipsometryData(selected);

        MapChanged?.Invoke(this, EventArgs.Empty);
        MapSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Live map (Map mode: the map fills in point by point as the instrument measures) ----------
    private ModelObject _liveMapFitModel;
    private SeedGuard _liveMapGuard;
    private long _liveMapResultsTick;

    /// <summary>
    /// Starts a map being measured, before its first point: it becomes the current map (the plots show the empty
    /// substrate) and the spectral view clears until the first point arrives. When the model has fit parameters,
    /// each point is fit as it arrives (<see cref="FitLiveMapPointAsync"/>), from a copy of the model taken now,
    /// each fit starting where the previous point's ended.
    /// </summary>
    public void BeginLiveMap(MapData map, string label)
    {
        if (DeferLoad(() => BeginLiveMap(map, label))) return;   // after the running fit (its points wait with it)
        map.IsLive = true;
        ClearDynamic();
        CurrentMap = map;
        MeasuredData = null;
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearNkComparisonsSilently();
        LastFileName = label;
        _selectedMapPoints.Clear();
        MapChanged?.Invoke(this, EventArgs.Empty);
        MapSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);

        bool fits = Model is { Layers.Count: > 0 } && Optimize.CollectAllParamsForModel(Model).Values.Any(p => p.Fit);
        _liveMapFitModel = fits ? ModelClone.DeepClone(Model) : null;
        _liveMapGuard = new SeedGuard();
        if (fits) map.FitModel = ModelClone.DeepClone(Model);
        _liveMapResultsTick = 0;
    }

    /// <summary>True while <see cref="BeginLiveMap"/>'s points are being fit.</summary>
    public bool LiveMapFits => _liveMapFitModel != null;

    /// <summary>The live map's next point and status line changed (the plots redraw their marks).</summary>
    public void SetLiveMapProgress(MapData map, int target, string status)
    {
        map.LiveTarget = target;
        map.LiveStatus = status;
        if (ReferenceEquals(map, CurrentMap)) RaiseLiveMapResults(force: true);
    }

    /// <summary>Adds a measured point to the live map and shows it (it becomes the selected point).</summary>
    public void AppendLiveMapPoint(MapData map, MapPoint point)
    {
        // Behind data that waits for a running fit (the map's own start among it), in order. A fit the user runs during
        // the map goes on: the new point is only not selected under it (SelectMapPoints).
        if (_deferredLoads != null)
        {
            QueueLoad(() => AppendLiveMapPoint(map, point));
            return;
        }
        map.Points.Add(point);   // kept even when the user opened something else meanwhile: the map is still saved
        map.InvalidateLineScan();
        if (map.FitMse != null)
        {
            map.FitResultValues.Add(null);
            map.FitMse.Add(double.NaN);
        }
        if (map.Points.Count == 1)
        {
            // The live fit's model copies were taken before any data: they get the LED default of the data, as the
            // model does below (Film Sense data carries its LED lineshapes).
            bool led = map.ToEllipsometryData(0).LedLineshapes is { Count: > 0 };
            if (_liveMapFitModel != null) _liveMapFitModel.LedCorrectionEnabled = led;
            if (map.FitModel != null) map.FitModel.LedCorrectionEnabled = led;
        }
        if (!ReferenceEquals(map, CurrentMap)) return;
        if (map.Points.Count == 1) ApplyLedDefaultForData(map.ToEllipsometryData(0));   // as opening a map does
        RaiseLiveMapResults(force: true);
        SelectMapPoints(new[] { map.Points.Count - 1 });
    }

    /// <summary>
    /// Fits one live-map point on a worker thread and stores the result on the map (UI thread). Points are
    /// fit one at a time, in order; the caller awaits each before starting the next.
    /// </summary>
    public async Task FitLiveMapPointAsync(MapData map, MapPoint point)
    {
        await WhenDataLoadedAsync();   // the map's start and this point, when they waited for a running fit
        var model = _liveMapFitModel;
        if (model == null) return;
        int idx = map.Points.IndexOf(point);
        if (idx < 0) return;

        // Built here: the worker must not read the point list while the next point is added to it.
        var data = map.ToEllipsometryData(idx);
        data.SelectedRange = SliceFitRange();   // the window and unticked LEDs of the point fit
        Dictionary<string, double> vals;
        double mse;
        try
        {
            var guard = _liveMapGuard ??= new SeedGuard();
            (vals, mse) = await Task.Run(() => guard.Fit(model, () => new Optimize(data, model, maxIter: 100, useRangeFilter: true).RunFit(), r => r.Item2));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Live map fit of point {idx + 1} failed", ex);
            return;
        }

        idx = map.Points.IndexOf(point);   // a point may have been deleted while this one was fitting
        if (idx < 0 || !ReferenceEquals(map, CurrentMap)) return;
        if (map.FitMse == null)
        {
            map.FitResultNames = vals.Keys.ToList();
            map.FitResultValues = Enumerable.Repeat<double[]>(null, map.Points.Count).ToList();
            map.FitMse = Enumerable.Repeat(double.NaN, map.Points.Count).ToList();
        }
        map.FitResultValues[idx] = map.FitResultNames.Select(n => vals.TryGetValue(n, out double v) ? v : double.NaN).ToArray();
        map.FitMse[idx] = mse;
        RaiseLiveMapResults(force: false);
    }

    /// <summary>The live map is complete (or stopped): final results refresh, and the model shows the last point's fit.</summary>
    public async Task EndLiveMapAsync(MapData map)
    {
        await WhenDataLoadedAsync();   // the map's start and points, when they waited for a running fit
        var model = _liveMapFitModel;
        _liveMapFitModel = null;
        map.IsLive = false;   // drawn as any map from now on
        if (!ReferenceEquals(map, CurrentMap)) return;
        if (map.Points.Count == 0)
        {
            ClearMap();   // stopped before the first point: nothing to show
            return;
        }
        MapResultsChanged?.Invoke(this, EventArgs.Empty);

        int last = map.FitResultValues?.FindLastIndex(v => v != null) ?? -1;
        // Only into the model the map was fitted with: another model opened during a long run keeps its own values (and
        // a fit running now keeps its own).
        if (model != null && last >= 0 && MayChangeModel && StructureSignature(Model) == StructureSignature(map.FitModel))
        {
            var all = Optimize.CollectAllParamsForModel(Model);
            for (int k = 0; k < map.FitResultNames.Count; k++)
                if (all.TryGetValue(map.FitResultNames[k], out var fp))
                    fp.Ref?.SetValueSilently(map.FitResultValues[last][k]);
            NotifyParameterValuesChanged();
            ModelChanged?.Invoke(this, EventArgs.Empty);
            SelectMapPoints(new[] { last });
        }
        await GenerateAsync();
    }

    /// <summary>MapResultsChanged rebuilds the heatmaps, so live fits raise it at most once a second.</summary>
    private void RaiseLiveMapResults(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - _liveMapResultsTick < 1000) return;
        _liveMapResultsTick = now;
        MapResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Selects map points for analysis: one point behaves like a single loaded measurement; two or
    /// more points are materialized as appended samples (one <see cref="SampleEntry"/> per point),
    /// which puts the app into the normal multi-sample (MSA) mode.
    /// </summary>
    public void SelectMapPoints(IReadOnlyList<int> indices)
    {
        var map = CurrentMap;
        if (map == null || !MayChangeModel) return;   // a running fit works on the selected points' data and samples

        var valid = (indices ?? Array.Empty<int>())
            .Where(i => i >= 0 && i < map.Points.Count)
            .Distinct()
            .ToList();
        if (valid.Count == 0) return;

        _selectedMapPoints.Clear();
        _selectedMapPoints.AddRange(valid);

        ClearGeneratedCurves();

        if (valid.Count == 1)
        {
            ClearStoreForSingle();
            MeasuredData = map.ToEllipsometryData(valid[0]);
        }
        else
        {
            Store.Clear();   // re-selecting several points stays in multi-sample mode
            for (int k = 0; k < valid.Count; k++)
            {
                var data = map.ToEllipsometryData(valid[k]);
                var model = k == 0 ? Model : (Model != null ? ModelClone.DeepClone(Model) : new ModelObject());
                Store.AddSample(data, map.FileName, model);
                // Chip label is the point's (x, y); AddSample would mangle it as a file name.
                Store.Samples[Store.Count - 1].Label = map.PointLabel(valid[k]);
                Store.Samples[Store.Count - 1].PointIndex = valid[k];   // deleting a point takes only its own sample
            }

            MeasuredData = Store.ActiveSample?.Data;
        }

        MapSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClearMap()
    {
        // Loading any non-dynamic dataset must also drop a previously loaded dynamic series.
        ClearDynamic();
        if (CurrentMap == null && _selectedMapPoints.Count == 0) return;
        CurrentMap = null;
        _selectedMapPoints.Clear();
        MapChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops the retained dynamic series (every ClearMap caller is a non-dynamic load path).</summary>
    private void ClearDynamic()
    {
        ClearSystemModel();   // every load path that leaves dynamic data also leaves System Model mode
        ClearMueller();       // and the Mueller matrix view
        if (CurrentDynamic == null && _dynamicFitResults == null) return;
        CurrentDynamic = null;
        _selectedDynamicIndex = 0;
        if (_dynamicFitResults != null)
        {
            _dynamicFitResults = null;
            DynamicResultsChanged?.Invoke(this, EventArgs.Empty);
        }
        DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised by <see cref="ClearForNewMeasurement"/> before the data goes, so what is kept outside the session
    /// (the Results panel's last fit, the fit status, the last Real Time run's points) goes with it.</summary>
    public event EventHandler ClearedForNewMeasurement;

    /// <summary>
    /// A new measurement is starting (Single Point, a map or Real Time): the last data leaves every view now, not when
    /// the new data arrives. That is the map and its selected points, a dynamic series and its fit results, System
    /// Model data, the spectra and every model curve, appended samples (leaving multi-sample mode, as any new data
    /// does), n/k comparisons and the last fit's results. The model and its fit settings, the model history, the
    /// multi-sample record and the fit range stay. The old data is still in the measurement history.
    /// </summary>
    public void ClearForNewMeasurement()
    {
        if (DeferLoad(ClearForNewMeasurement)) return;   // a running fit stops first; the clear follows when it has
        _lastOutcome = null;
        ClearedForNewMeasurement?.Invoke(this, EventArgs.Empty);   // first: leaving multi-sample mode below posts its own note
        MeasuredData = null;
        ClearGeneratedCurves();
        ClearStoreForSingle();      // before ClearMap: the dynamic views see single-sample mode when the series goes
        ClearNkComparisonsSilently();
        LastFileName = string.Empty;
        ClearMap();                 // the map and its selection (MapChanged), the dynamic series and its fit results, System Model mode
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Loads a full dynamic (time-series) dataset. The whole series is retained on
    /// <see cref="CurrentDynamic"/> while a single time-point slice becomes the active fit target
    /// (<see cref="MeasuredData"/>), so the spectral view + Fit operate on the selected point while the
    /// Dynamic plot/stats still see every point. Mirrors <see cref="OpenMapData"/>'s point auto-select.
    /// </summary>
    public void LoadDynamicSeries(EllipsometryData full, string label, int initialIndex = -1) =>
        LoadDynamicSeries(full, label, initialIndex, dataDefaults: true);

    /// <param name="dataDefaults">False for a simulation (see <see cref="LoadMeasuredData(EllipsometryData, string, bool)"/>).</param>
    private void LoadDynamicSeries(EllipsometryData full, string label, int initialIndex, bool dataDefaults)
    {
        if (full == null || DeferLoad(() => LoadDynamicSeries(full, label, initialIndex, dataDefaults))) return;   // after the running fit
        if (full.DynamicTimes is not { Length: > 1 })
        {
            // Not actually a multi-point series — load it as ordinary measured data.
            LoadMeasuredData(full, label, dataDefaults);
            return;
        }

        ForgetLastFit();            // first: leaving multi-sample mode below posts its own note
        ClearMap();                 // also clears any prior dynamic series
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearNkComparisonsSilently();
        LastFileName = string.IsNullOrWhiteSpace(label) ? "Dynamic" : label;

        CurrentDynamic = full;
        ApplyLedDefaultForData(full, setLed: dataDefaults);
        int count = full.DynamicTimes.Length;
        // Default to the LAST point (the most recent / most-converged state); -1 means "auto".
        _selectedDynamicIndex = initialIndex < 0 ? count - 1 : Math.Clamp(initialIndex, 0, count - 1);
        MeasuredData = SliceDynamicDataset(full, _selectedDynamicIndex, VisibleRangeMin, VisibleRangeMax);

        DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Materializes time point <paramref name="i"/> of the loaded dynamic series as the active fit
    /// target, so the spectral view + Fit operate on that single time point. The full series stays on
    /// <see cref="CurrentDynamic"/>. Mirrors <see cref="SelectMapPoints"/> for a single map point.
    /// </summary>
    public void SetSelectedDynamicPoint(int i)
    {
        var full = CurrentDynamic;
        if (full?.DynamicTimes is not { Length: > 1 }) return;
        // While a fit runs on the live model (a dynamic fit walks the series in it) only the cursor and the data move:
        // another point's values must not go into the model being fitted, nor the samples change under it.
        bool busy = !MayChangeModel;
        if (busy && Store.Count > 0) return;
        i = Math.Clamp(i, 0, full.DynamicTimes.Length - 1);
        _selectedDynamicIndex = i;

        ClearGeneratedCurves();   // the last point's curves (Smooth Plot too) never draw over this one's data
        ClearStoreForSingle();
        MeasuredData = SliceDynamicDataset(full, i, VisibleRangeMin, VisibleRangeMax);

        // When a per-time fit exists (simulated truth or a real dynamic fit), move the model to this
        // time slice's parameter values and recompute the overlay SYNCHRONOUSLY (before the change events)
        // — so the model curve tracks the slider smoothly instead of blanking then repopulating (which
        // reads as a distracting flash during playback). Without fit results the curve waits for the next generate.
        if (_dynamicFitResults != null && !busy)
        {
            ApplyDynamicFitPointToModel(i);
            NotifyParameterValuesChanged();   // reflect this slice's values in the layer editor (values update live)
            RegenerateGeneratedNow();
        }

        DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Applies dynamic time point <paramref name="i"/>'s fitted parameter values to the live model (silent
    /// — no events, no clamp; the values are the fit/truth). Only the parameters the fit varied are
    /// touched; fixed parameters keep their current values. No-op when there are no dynamic fit results.
    /// </summary>
    private void ApplyDynamicFitPointToModel(int i) => ApplyDynamicPoint(_dynamicFitResults, Model, i);

    /// <summary>Sets time point <paramref name="i"/>'s values of <paramref name="r"/> on <paramref name="model"/> (silently).</summary>
    private static void ApplyDynamicPoint(DynamicAnalysisResults r, ModelObject model, int i)
    {
        if (r == null || model == null) return;
        var all = Optimize.CollectAllParamsForModel(model);
        // Iterate the SERIES dictionary, not Names: Names is the plot menu, and the simulated
        // sweep deliberately keeps its raw fit-key series (needed here to move the model) out of
        // the menu, which already offers the same curves under their friendly scalar names.
        foreach (var kv in r.Series)
        {
            if (kv.Key == "RMSE") continue;
            var arr = kv.Value;
            if (i >= 0 && i < arr.Length && !double.IsNaN(arr[i]) && all.TryGetValue(kv.Key, out var fp))
                fp.Ref.SetValueSilently(arr[i]);
        }
    }

    /// <summary>
    /// Synchronously recomputes <see cref="GeneratedData"/> from the current model + measured slice and
    /// swaps it in atomically (never nulling first), so dynamic time-slice scrubbing updates the model
    /// curve smoothly. Ellipsometry overlay only; caller fires <see cref="GeneratedChanged"/>.
    /// </summary>
    private void RegenerateGeneratedNow()
    {
        var measured = MeasuredData;
        var model = Model;
        if (measured == null || model == null || model.Layers.Count == 0)
        {
            GeneratedData = null;
            SmoothGeneratedData = null;
            return;
        }

        try
        {
            var opt = new Optimize(measured, model, maxIter: 1);
            GeneratedData = BuildGenerated(measured, opt.ComputeModel(), model);
            SmoothGeneratedData = SmoothPlotEnabled ? ComputeSmoothGenerated(measured, model) : null;
        }
        catch
        {
            GeneratedData = null;
            SmoothGeneratedData = null;
        }
    }

    /// <summary>
    /// Selects one or more time points of the loaded dynamic series. A single index behaves like
    /// <see cref="SetSelectedDynamicPoint"/>; two or more materialize one MSA sample per time point
    /// (multi-sample mode), mirroring <see cref="SelectMapPoints"/> for the time axis.
    /// </summary>
    public void SelectDynamicPoints(IReadOnlyList<int> indices)
    {
        var full = CurrentDynamic;
        if (full?.DynamicTimes is not { Length: > 1 }) return;
        int n = full.DynamicTimes.Length;

        var valid = (indices ?? Array.Empty<int>())
            .Where(i => i >= 0 && i < n)
            .Distinct()
            .OrderBy(i => i)
            .ToList();
        if (valid.Count == 0) return;
        if (valid.Count == 1) { SetSelectedDynamicPoint(valid[0]); return; }
        if (!MayChangeModel) return;   // no new samples under a running fit

        ClearGeneratedCurves();
        Store.Clear();

        for (int k = 0; k < valid.Count; k++)
        {
            var data = SliceDynamicDataset(full, valid[k], VisibleRangeMin, VisibleRangeMax);
            var model = k == 0 ? Model : (Model != null ? ModelClone.DeepClone(Model) : new ModelObject());
            Store.AddSample(data, LastFileName, model);
            double t = full.DynamicTimes[valid[k]];
            Store.Samples[Store.Count - 1].Label = double.IsNaN(t) ? $"pt {valid[k] + 1}" : $"t={t:0.##}s";
            Store.Samples[Store.Count - 1].PointIndex = valid[k];   // deleting a point takes only its own sample
        }

        _selectedDynamicIndex = valid[0];
        MeasuredData = Store.ActiveSample?.Data;

        DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Removes one time point from the loaded dynamic series (e.g. an outlier), together with its stored channels and
    /// dynamic fit results. <paramref name="selection"/> (the selected points) shifts past it and never ends up empty;
    /// in multi-sample mode on selected points the samples are the selection, and only the deleted point's own sample goes.
    /// A series keeps at least two points.
    /// </summary>
    public void DeleteDynamicPoint(int index, IReadOnlyList<int> selection)
    {
        var full = CurrentDynamic;
        if (full?.DynamicTimes is not { Length: > 2 } times || index < 0 || index >= times.Length) return;
        if (!MayChangeModel) return;   // a running dynamic fit walks this series (and stores its results by index)

        static double[] Without(double[] a, int i) =>
            a != null && i < a.Length ? a.Where((_, k) => k != i).ToArray() : a;
        void Drop(List<double[]> list)
        {
            if (list != null && index < list.Count) list.RemoveAt(index);
        }
        void DropAll(Dictionary<string, double[]> channels)
        {
            if (channels == null) return;
            foreach (var key in channels.Keys.ToList()) channels[key] = Without(channels[key], index);
        }

        Drop(full.Psi); Drop(full.Delta); Drop(full.N); Drop(full.C); Drop(full.S);
        Drop(full.Depolarization); Drop(full.Intensity);
        full.DynamicTimes = Without(times, index);
        DropAll(full.DynamicScalars);
        DropAll(full.DynamicModelParams);

        if (_dynamicFitResults is { } r)
        {
            _dynamicFitResults = new DynamicAnalysisResults(
                r.Names, r.Series.ToDictionary(kv => kv.Key, kv => Without(kv.Value, index)), Math.Max(0, r.Count - 1), r.FitModel);
            DynamicResultsChanged?.Invoke(this, EventArgs.Empty);
        }

        // Multi-sample mode on the selected points: only the deleted point's sample goes, and the others keep their own
        // models and per-sample values (selecting the points again would make every sample a copy of the active model).
        if (ShiftPointSamples(index, out var gone))
        {
            _selectedDynamicIndex = Store.Samples.Where(s => s != gone).Min(s => s.PointIndex);
            foreach (var s in Store.Samples)   // a point without a time is named by its place in the series
                if (s != gone && double.IsNaN(full.DynamicTimes[s.PointIndex])) s.Label = $"pt {s.PointIndex + 1}";
            if (gone != null) RemoveSample(gone);
            DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
            MeasuredChanged?.Invoke(this, EventArgs.Empty);   // the series has a point less (the time slider)
            return;
        }

        var newSel = (selection ?? new[] { _selectedDynamicIndex })
            .Where(i => i != index)
            .Select(i => i > index ? i - 1 : i)
            .Distinct()
            .ToList();
        if (newSel.Count == 0)
            newSel.Add(Math.Min(index, full.DynamicTimes.Length - 1));
        SelectDynamicPoints(newSel);
    }

    /// <summary>Removes one measurement point from the loaded map (e.g. an outlier or bad point).</summary>
    public void DeleteMapPoint(int index)
    {
        var map = CurrentMap;
        if (map == null || index < 0 || index >= map.Points.Count || map.Points.Count <= 1) return;
        if (!MayChangeModel) return;   // a running map fit stores its results by point index

        map.Points.RemoveAt(index);
        map.InvalidateLineScan();
        if (map.FitResultValues != null && index < map.FitResultValues.Count)
            map.FitResultValues.RemoveAt(index);
        if (map.FitMse != null && index < map.FitMse.Count)
            map.FitMse.RemoveAt(index);

        // Multi-sample mode on the selected points: only the deleted point's sample goes, as for a dynamic point.
        if (ShiftPointSamples(index, out var gone))
        {
            _selectedMapPoints.Clear();
            _selectedMapPoints.AddRange(Store.Samples.Where(s => s != gone).Select(s => s.PointIndex));
            MapResultsChanged?.Invoke(this, EventArgs.Empty);
            if (gone != null) RemoveSample(gone);
            MapSelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Shift the selection past the removed point; never end up with nothing selected.
        var newSel = _selectedMapPoints
            .Where(i => i != index)
            .Select(i => i > index ? i - 1 : i)
            .Distinct()
            .ToList();
        if (newSel.Count == 0)
            newSel.Add(Math.Min(index, map.Points.Count - 1));

        MapResultsChanged?.Invoke(this, EventArgs.Empty);
        SelectMapPoints(newSel);
    }

    /// <summary>
    /// Point <paramref name="index"/> of the map or dynamic series was deleted while the samples are its selected points
    /// (multi-sample mode): the later points' samples move down past it, and <paramref name="gone"/> is the deleted point's
    /// own sample (null when it was not selected). False, with nothing changed, when a sample is a dataset of its own (an
    /// appended file): the points are then selected again.
    /// </summary>
    private bool ShiftPointSamples(int index, out SampleEntry gone)
    {
        gone = null;
        if (Store.Count < 2 || Store.Samples.Any(s => s.PointIndex < 0)) return false;
        foreach (var s in Store.Samples)
        {
            if (s.PointIndex == index) gone = s;
            else if (s.PointIndex > index) s.PointIndex--;
        }
        return true;
    }

    /// <summary>Per-point timing log of the most recent map fit (for performance diagnostics).</summary>
    public static string MapFitTimingLogPath =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FilmSenseStudio_mapfit_timing.log");

    /// <summary>
    /// Map fit: point 0 is fitted first from the live model, then the other points are fitted in parallel, each worker
    /// on its own model copy seeded from point 0's result and warm-starting from its previous point (<see cref="SeedGuard"/>). Every point is
    /// fitted on the session's window and ticked LEDs. Only throttled progress text reaches the UI during the fit (no
    /// highlight walk); the per-point values and RMSE go onto the map at the end (shown as map quantities, replacing the
    /// file's stored results), the live model is left at the last fitted point and that point is selected. A cancel
    /// (<paramref name="ct"/>) keeps the points already fitted. Returns how many points were fitted.
    /// </summary>
    public async Task<int> FitMapAsync(Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        var map = CurrentMap;
        if (map == null || map.Points.Count == 0)
            throw new InvalidOperationException("No mapping data loaded.");
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException("Load a model before fitting the map.");
        if (map.IsLive)
            throw new InvalidOperationException("The map is still being measured: fit it when the measurement has finished.");
        using var op = BeginOperation();
        ct = op.Cancellable(ct);

        // The map fit analyzes one point at a time: it ends multi-sample mode up front (fixing the parameters a
        // multi-sample fit shared), not when it finally selects the last point.
        if (Store.Count > 1) ClearStoreForSingle();

        // Every point is fitted on the window and unticked LEDs a point's own fit uses (taken now, on the UI thread).
        var range = SliceFitRange();

        // Every point's data is built here, so the workers never read the point list; the results go onto the map
        // only at the end (a fit that fails keeps the map's previous results).
        int n = map.Points.Count;
        var pointData = Enumerable.Range(0, n).Select(map.ToEllipsometryData).ToArray();
        var resultNames = new List<string>();

        // Timing diagnostics: separates the fit itself (and its LM iteration count) from data
        // prep and the UI work between fits, plus managed-memory growth.
        var log = new System.Text.StringBuilder();
        int fitParamCount = Optimize.CollectAllParamsForModel(Model).Values.Count(p => p.Fit);
        log.AppendLine($"==== Map fit {DateTime.Now:HH:mm:ss}  points={n}  fitParams={fitParamCount}  layers={Model.Layers.Count}  wvls={map.Wavelengths.Length} ====");
        log.AppendLine("pt\tselUiMs\tbuildMs\tctorMs\tfitMs\titers\tstoreUiMs\ttotalMs\tmse\tgcMB");
        TryWriteTimingLog(log.ToString(), append: false);
        log.Clear();

        var swTotal = System.Diagnostics.Stopwatch.StartNew();
        var model = Model;
        var entries = new MapPointFit[n];
        var fitModel = ModelClone.DeepClone(model);

        // Point 0 is fit synchronously from the live model: its converged result seeds every
        // parallel worker below (the map varies smoothly across the wafer, so this replaces the
        // warm start the old point-by-point walk provided) and fixes the result-name order.
        progress?.Invoke($"Fitting map point 1 / {n}  {map.PointLabel(0)}...");
        _selectedMapPoints.Clear();
        _selectedMapPoints.Add(0);
        MapSelectionChanged?.Invoke(this, EventArgs.Empty);

        entries[0] = await Task.Run(() => FitOneMapPoint(pointData[0], 0, model, range), System.Threading.CancellationToken.None);

        // Remaining points fan out over the cores, each worker fitting its share on its own model
        // clone (FitRemainingMapPoints). The UI thread only receives throttled progress strings; map
        // highlights would race, so the wafer walk is replaced by a completed-count status.
        int workers = Math.Clamp(Environment.ProcessorCount - 1, 1, n);
        if (n > 1 && !ct.IsCancellationRequested)
            await Task.Run(() => FitRemainingMapPoints(pointData, entries, model, range, workers,
                c => progress?.Invoke($"Fitting map points... {c} / {n}"), ct), System.Threading.CancellationToken.None);

        // Collect results (in point order) and the timing log. The names come from the first point that fitted.
        if (entries.FirstOrDefault(e => e?.Vals.Count > 0) is { } named)
            resultNames.AddRange(named.Vals.Keys);
        var resultValues = Enumerable.Repeat<double[]>(null, n).ToList();
        var resultMse = Enumerable.Repeat(double.NaN, n).ToList();
        int done = 0;
        int lastDone = -1;
        for (int i = 0; i < n; i++)
        {
            var e = entries[i];
            if (e == null) continue;

            var vals = new double[resultNames.Count];
            for (int k = 0; k < vals.Length; k++)
                vals[k] = e.Vals.TryGetValue(resultNames[k], out double v) ? v : double.NaN;

            resultValues[i] = vals;
            resultMse[i] = e.Mse;
            done++;
            lastDone = i;

            log.AppendLine($"{i + 1}\t0\t{e.BuildMs:F0}\t{e.CtorMs:F0}\t{e.FitMs:F0}\t{e.Iters}\t0\t{e.BuildMs + e.CtorMs + e.FitMs:F0}\t{e.Mse:F4}\t0");
        }

        map.FitModel = fitModel;
        map.FitResultNames = resultNames;
        map.FitResultValues = resultValues;
        map.FitMse = resultMse;

        // Leave the live model at the last fitted point (the old sequential walk's end state), so
        // the spectral overlay and parameter panel match the point selected below.
        if (lastDone > 0 && entries[lastDone] != null)
        {
            var all = Optimize.CollectAllParamsForModel(model);
            foreach (var kv in entries[lastDone].Vals)
                if (all.TryGetValue(kv.Key, out var fp))
                    fp.Ref?.SetValueSilently(kv.Value);
        }

        TryWriteTimingLog(log.ToString(), append: true);
        TryWriteTimingLog($"==== done: {done} points in {swTotal.Elapsed.TotalSeconds:F1}s ({workers} workers) ====\r\n", append: true);

        // Final state: results menu/maps up to date, last fitted point properly selected (so the
        // spectral plot and model match), and the model overlay regenerated.
        MapResultsChanged?.Invoke(this, EventArgs.Empty);
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        if (lastDone >= 0)
            SelectMapPoints(new[] { lastDone });
        await GenerateAsync();
        return done;
    }

    /// <summary>
    /// True when the oscillator model's absorption is still strong at the UV data edge (eps2 there is
    /// at least 30% of the in-range peak) - the signature of a band TRUNCATED by the measured range
    /// (Si3N4, TiO2). Only such films get the far-UV band alternative; for an in-range band the
    /// far-UV re-seed is a wrong-basin trap.
    /// </summary>
    private static bool BandTruncatedAtUvEdge(OscillatorModel osc, double fullMin, double fullMax)
    {
        const double EvNm = 1239.84193;
        if (osc == null || !(fullMin > 0) || !(fullMax > fullMin)) return false;
        double eMin = EvNm / fullMax, eMax = EvNm / fullMin;
        double step = Math.Max(0.02, (eMax - eMin) / 200.0);

        double peak = 0, edge = 0;
        for (double e = eMin; e <= eMax + 1e-9; e += step)
        {
            double v = 0;
            foreach (var o in osc.Params.Oscillators)
                if (o.Enabled) v += o.EvaluateEpsilon(e).de2;
            if (v > peak) peak = v;
            edge = v;
        }

        return peak > 1e-6 && edge >= 0.3 * peak;
    }

    /// <summary>One map-point fit result (parallel map fit worker output).</summary>
    private sealed class MapPointFit
    {
        public Dictionary<string, double> Vals;
        public double Mse;
        public int Iters;
        public double BuildMs, CtorMs, FitMs;
    }

    /// <summary>
    /// Warm-start guard for point-by-point fits (maps, dynamic series): each point starts from the previous point's
    /// result, unless that point blew up — RMSE more than <see cref="BlowUpFactor"/>× the best so far (or not
    /// finite) — then the next point starts from the last good point instead (user rule).
    /// </summary>
    private sealed class SeedGuard
    {
        public const double BlowUpFactor = 10;
        private Dictionary<string, double> _good;
        private double _best = double.PositiveInfinity;

        public bool IsBlownUp(double mse) => !double.IsFinite(mse) || (double.IsFinite(_best) && mse > BlowUpFactor * _best);

        /// <summary>Records <paramref name="m"/> as the last good point.</summary>
        public void Accept(ModelObject m, double mse)
        {
            _good = Optimize.CollectAllParamsForModel(m).ToDictionary(kv => kv.Key, kv => kv.Value.Ref.Value);
            if (mse < _best) _best = mse;
        }

        /// <summary>Puts the last good point's values back into <paramref name="m"/>; false when there is none yet.</summary>
        public bool RestoreGood(ModelObject m)
        {
            if (_good == null) return false;
            foreach (var kv in Optimize.CollectAllParamsForModel(m))
                if (_good.TryGetValue(kv.Key, out double v) && double.IsFinite(v)) kv.Value.Ref.SetValueSilently(v);
            return true;
        }

        /// <summary>
        /// Fits one point with <paramref name="fit"/> (on <paramref name="m"/>, from its current values). A blow-up is
        /// re-fit once from the last good point (the better result kept); afterwards <paramref name="m"/> holds the
        /// seed for the next point — this result when good, the last good point's values when not.
        /// </summary>
        public T Fit<T>(ModelObject m, Func<T> fit, Func<T, double> mseOf)
        {
            var r = fit();
            if (IsBlownUp(mseOf(r)) && RestoreGood(m))
            {
                var retry = fit();
                if (double.IsNaN(mseOf(r)) || mseOf(retry) < mseOf(r)) r = retry;   // a finite retry beats a NaN, never the reverse
            }

            if (IsBlownUp(mseOf(r))) RestoreGood(m);
            else Accept(m, mseOf(r));
            return r;
        }
    }

    /// <summary>The fit window and unticked LEDs for a map point fitted on its own data copy: those of the Fit button (an
    /// unset window keeps every wavelength). Taken on the UI thread.</summary>
    private DisplayedRange SliceFitRange() => new()
    {
        MinWavelength = VisibleRangeMin,
        MaxWavelength = VisibleRangeMax,
        ExcludedWavelengths = ExcludedWavelengths.ToList(),
    };

    /// <param name="data">The point's data (built on the UI thread; each worker gets its own points).</param>
    /// <param name="range">The fit window and unticked LEDs (<see cref="SliceFitRange"/>), shared read-only by the workers.</param>
    private static MapPointFit FitOneMapPoint(EllipsometryData data, int idx, ModelObject model, DisplayedRange range)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            data.SelectedRange = range;
            double tBuild = sw.Elapsed.TotalMilliseconds;

            var opt = new Optimize(data, model, maxIter: 100, useRangeFilter: true);
            double tCtor = sw.Elapsed.TotalMilliseconds;

            var r = opt.RunFit();
            double tFit = sw.Elapsed.TotalMilliseconds;

            return new MapPointFit
            {
                Vals = r.Item1,
                Mse = r.Item2,
                Iters = opt.LastIterations,
                BuildMs = tBuild,
                CtorMs = tCtor - tBuild,
                FitMs = tFit - tCtor,
            };
        }
        catch (Exception ex)
        {
            // one point that can't be fitted (degenerate data) is stored as NaN; the rest of the map goes on
            AppLog.Error($"Map fit of point {idx + 1} failed", ex);
            return new MapPointFit { Vals = new Dictionary<string, double>(), Mse = double.NaN };
        }
    }

    /// <summary>
    /// Fits map points 1..n-1 once point 0 is done (<paramref name="entries"/>[0]; <paramref name="model"/> holds its
    /// result): the points fan out over <paramref name="workers"/> threads, each worker fitting its share on its own
    /// copy of <paramref name="model"/> and warm-starting point to point within its share (<see cref="SeedGuard"/>).
    /// <paramref name="completed"/> gets the number of points done, at most every 100 ms, on a worker thread. A cancel
    /// (<paramref name="ct"/>) between points keeps the points already fitted. The Analysis window's map fit and the
    /// Data Export window's (<see cref="FitMapCopy"/>) both run here, so they give the same numbers.
    /// </summary>
    private static void FitRemainingMapPoints(EllipsometryData[] pointData, MapPointFit[] entries, ModelObject model,
        DisplayedRange range, int workers, Action<int> completed, System.Threading.CancellationToken ct)
    {
        int n = pointData.Length;
        int done = 1;
        long lastReport = 0;
        var po = new ParallelOptions
        {
            MaxDegreeOfParallelism = workers,
            CancellationToken = ct,
        };
        try
        {
            System.Threading.Tasks.Parallel.For(1, n, po,
                () => ((ModelObject)null, (SeedGuard)null),
                (i, _, worker) =>
                {
                    if (worker.Item1 == null)
                    {
                        worker.Item1 = ModelClone.DeepClone(model);
                        worker.Item2 = new SeedGuard();
                        worker.Item2.Accept(worker.Item1, entries[0].Mse);   // point 0 is the first good point
                    }

                    var wm = worker.Item1;
                    entries[i] = worker.Item2.Fit(wm, () => FitOneMapPoint(pointData[i], i, wm, range), e => e.Mse);

                    int c = System.Threading.Interlocked.Increment(ref done);
                    long now = Environment.TickCount64;
                    long last = System.Threading.Interlocked.Read(ref lastReport);
                    if (now - last >= 100 &&
                        System.Threading.Interlocked.CompareExchange(ref lastReport, now, last) == last)
                        completed?.Invoke(c);

                    return worker;
                },
                _ => { });
        }
        catch (OperationCanceledException)
        {
            // Cancelled between points: keep whatever completed.
        }
    }

    private static void TryWriteTimingLog(string text, bool append)
    {
        try
        {
            if (append) System.IO.File.AppendAllText(MapFitTimingLogPath, text);
            else System.IO.File.WriteAllText(MapFitTimingLogPath, text);
        }
        catch
        {
            // Diagnostics only - never let logging break the fit.
        }
    }

    /// <summary>Model overlay for a POLARIZED intensity sample: both channels, matching the
    /// measured data's amplitude/intensity convention.</summary>
    private static IntensityData BuildGeneratedPolarizedIntensity(IntensityData meas,
        Dictionary<double, (double[] P, double[] S)> calc)
    {
        var g = new IntensityData
        {
            Kind = meas.Kind,
            Wavelengths = meas.Wavelengths,
            AnglesOfIncidence = new List<double>(meas.AnglesOfIncidence),
            SelectedAngles = new List<double>(meas.SelectedAngles),
            IsAmplitude = meas.IsAmplitude,
        };

        foreach (var angle in g.AnglesOfIncidence)
        {
            if (!calc.TryGetValue(angle, out var pair))
            {
                g.Values.Add(Array.Empty<double>());
                g.SValues.Add(Array.Empty<double>());
                continue;
            }

            var (pArr, sArr) = pair;
            if (meas.IsAmplitude)
            {
                pArr = pArr.Select(Math.Sqrt).ToArray();
                sArr = sArr.Select(Math.Sqrt).ToArray();
            }
            g.Values.Add(pArr);
            g.SValues.Add(sArr);
        }

        return g;
    }

    /// <summary>
    /// Generates simulated "measured" data from the current model over the given wavelength and
    /// angle grid and loads it as the active dataset (ellipsometric N/C/S, reflectance, or
    /// transmittance through the substrate). When <paramref name="lineshapes"/> are provided
    /// (FS-4 / FS-8 presets) and the model's LED correction is enabled, the simulation includes
    /// the LED spectral averaging, and the lineshapes stay attached to the data for later fits.
    /// </summary>
    public void SimulateData(double[] wavelengths, List<double> angles, SampleDataType type,
        List<LedLineshape> lineshapes = null, bool polarized = false, bool amplitude = false)
    {
        RefuseWhileBusy();   // it simulates the model a running fit is changing (the Analysis panel ends it first)
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException("Build a model first (the simulation is generated from it).");
        if (wavelengths == null || wavelengths.Length == 0 || angles == null || angles.Count == 0)
            throw new ArgumentException("Simulation needs at least one wavelength and one angle.");

        if (lineshapes != null && lineshapes.Count != wavelengths.Length)
            lineshapes = null;

        if (type == SampleDataType.Ellipsometry)
        {
            bool transmissionEll = Model.IsTransmissionEllipsometry;   // the model's backside-reflection option
            if (transmissionEll)
                (wavelengths, lineshapes) = TransmittingWavelengths(wavelengths, lineshapes, angles);

            var data = new EllipsometryData
            {
                Wavelengths = wavelengths,
                AnglesOfIncidence = new List<double>(angles),
                SelectedAngles = new List<double>(angles),
                LedLineshapes = lineshapes,
            };

            var calc = new Optimize(data, Model, maxIter: 1).ComputeModel();
            foreach (var angle in angles)
            {
                var (psi, delta, nArr, cArr, sArr, dArr) = calc[angle];
                data.Psi.Add(psi);
                data.Delta.Add(delta);
                data.N.Add(nArr);
                data.C.Add(cArr);
                data.S.Add(sArr);
                data.Depolarization.Add(dArr);
            }

            // The model keeps the LED and roughness settings the data was generated with (a measured file gets the defaults
            // of its kind; a simulation must still match its own model exactly).
            LoadMeasuredData(data, transmissionEll ? "Simulated (transmission ellipsometry)" : "Simulated", dataDefaults: false);
            return;
        }

        bool transmission = type == SampleDataType.Transmission;

        var intensity = new IntensityData
        {
            Kind = transmission ? MeasurementKind.Transmission : MeasurementKind.Reflection,
            Wavelengths = wavelengths,
            // Reflectance is LED-averaged below; keep the lineshapes so the model and fits average it the same way.
            LedLineshapes = transmission ? null : lineshapes,
            AnglesOfIncidence = new List<double>(angles),
            SelectedAngles = new List<double>(angles),
            IsAmplitude = polarized && amplitude,
        };

        if (polarized)
        {
            // p- and s-channels kept separate (optionally as amplitude coefficients |r| = sqrt R).
            var calcPol = transmission
                ? Optimize.ComputePolarizedTransmittance(Model, wavelengths, angles)
                : Optimize.ComputePolarizedReflectance(Model, wavelengths, angles, Model.LedCorrectionEnabled, lineshapes);
            foreach (var angle in angles)
            {
                var (pArr, sArr) = calcPol[angle];
                if (amplitude)
                {
                    pArr = pArr.Select(Math.Sqrt).ToArray();
                    sArr = sArr.Select(Math.Sqrt).ToArray();
                }
                intensity.Values.Add(pArr);
                intensity.SValues.Add(sArr);
            }
        }
        else
        {
            var calcI = transmission
                ? Optimize.ComputeTransmittance(Model, wavelengths, angles)
                : Optimize.ComputeReflectance(Model, wavelengths, angles, Model.LedCorrectionEnabled, lineshapes);
            foreach (var angle in angles)
                intensity.Values.Add(calcI[angle]);
        }

        MeasuredData = null;
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearMap();
        ClearNkComparisonsSilently();
        string label = !polarized
            ? (transmission ? "Simulated (T)" : "Simulated (R)")
            : transmission
                ? (amplitude ? "Simulated (|tp|,|ts|)" : "Simulated (Tp,Ts)")
                : (amplitude ? "Simulated (|rp|,|rs|)" : "Simulated (Rp,Rs)");
        Store.AddIntensitySample(intensity, label, Model);
        SetIntensityFitEnabled(true);   // the simulated R/T is all the data there is: Fit fits it (as appending R/T does)
        LastFileName = label;

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Transmittance below which no transmission ellipsometry is simulated at a wavelength.</summary>
    public const double MinSimulatedTransmittance = 1e-6;

    /// <summary>
    /// For transmission ellipsometry: the wavelengths (and their LED lineshapes) at which the current model transmits
    /// at least <see cref="MinSimulatedTransmittance"/> at every angle. Where nothing gets through (e.g. Si below about
    /// 900 nm) Psi/Delta of the transmitted beam are undefined, so those wavelengths are left out.
    /// </summary>
    private (double[] wavelengths, List<LedLineshape> lineshapes) TransmittingWavelengths(
        double[] wavelengths, List<LedLineshape> lineshapes, IReadOnlyList<double> angles)
    {
        var t = Optimize.ComputeTransmittance(Model, wavelengths, angles);
        var keep = Enumerable.Range(0, wavelengths.Length)
            .Where(i => angles.All(a => t[a][i] >= MinSimulatedTransmittance))
            .ToArray();
        if (keep.Length == 0)
            throw new InvalidOperationException(
                "The sample transmits no light at these wavelengths (the substrate or a film absorbs it all), so there is " +
                "nothing to simulate in transmission. Use a transparent substrate, or a wavelength range where the sample transmits.");
        if (keep.Length == wavelengths.Length) return (wavelengths, lineshapes);
        return (keep.Select(i => wavelengths[i]).ToArray(), lineshapes?.Count == wavelengths.Length ? keep.Select(i => lineshapes[i]).ToList() : null);
    }

    /// <summary>
    /// Generates a simulated DYNAMIC (time-series) dataset from the current model. The time evolution is
    /// driven by the model's own Min/Max/Increment: every parameter that has a positive grid
    /// <see cref="Parameter.Increment"/> and a real Min&lt;Max span is swept from Min to Max in Increment
    /// steps (one time point per step), and the model's forward spectrum is computed at each step. The
    /// longest sweep sets the point count; shorter ones clamp at their Max once reached. The swept values
    /// are also stored as plottable scalar channels so the user can see what drives the evolution. Loads as
    /// the active dynamic series, so it shows on the Dynamic tab and can be fit point-by-point.
    /// </summary>
    public void SimulateDynamicData(double[] wavelengths, List<double> angles, SampleDataType type,
        List<LedLineshape> lineshapes = null)
    {
        RefuseWhileBusy();   // as SimulateData
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException("Build a model first (the simulation is generated from it).");
        if (wavelengths == null || wavelengths.Length == 0 || angles == null || angles.Count == 0)
            throw new ArgumentException("Simulation needs at least one wavelength and one angle.");
        if (type != SampleDataType.Ellipsometry)
            throw new InvalidOperationException(
                "A dynamic reflectance or transmittance series can't be fitted yet. Simulate ellipsometry data for a dynamic series.");

        if (lineshapes != null && lineshapes.Count != wavelengths.Length)
            lineshapes = null;

        // Sweep every parameter the user marked with a positive Increment (the same Min/Max/Increment field
        // grid search uses) across a real Min..Max span. Those drive the data's change over time.
        var swept = Optimize.CollectAllParamsForModel(Model).Values
            .Where(fp => fp.Ref.Increment > 0 && fp.Max > fp.Min)
            .ToList();
        if (swept.Count == 0)
            throw new InvalidOperationException(
                "No parameter is set to change over time. In Edit Parameter, give the parameter you want to " +
                "evolve a Min, a Max, and a positive Increment (e.g. thickness 0 to 100 by 10), then simulate again.");

        // Point count = the longest sweep; shorter parameters clamp at their Max once they reach it.
        const int MaxPoints = 2000;
        int points = 1;
        foreach (var fp in swept)
        {
            int steps = (int)Math.Floor((fp.Max - fp.Min) / fp.Ref.Increment + 1e-9) + 1;
            if (steps > points) points = steps;
        }
        points = Math.Min(points, MaxPoints);
        if (points < 2)
            throw new InvalidOperationException(
                "The sweep has only one step: the Increment is larger than Max minus Min. Give the parameter a smaller " +
                "Increment (e.g. thickness 0 to 100 by 10), then simulate again.");

        double angle = angles[0];   // dynamic data is single-angle (the instrument measures at one AOI)
        bool transmission = type == SampleDataType.Transmission;
        bool reflection = type == SampleDataType.Reflection;
        bool ellipsometric = !transmission && !reflection;
        var angleList = new List<double> { angle };
        bool transmissionEll = ellipsometric && Model.IsTransmissionEllipsometry;
        if (transmissionEll)
            (wavelengths, lineshapes) = TransmittingWavelengths(wavelengths, lineshapes, angleList);

        var data = new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double> { angle },
            SelectedAngles = new List<double> { angle },
            LedLineshapes = lineshapes,
        };
        if (!ellipsometric) data.Intensity = new List<double[]>(points);

        // Friendly, unique channel names for the swept parameters (so each plots on the Dynamic tab).
        var sweptNames = new List<string>(swept.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fp in swept)
        {
            string baseName = fp.LayerIndex >= 0 ? $"{fp.ParamKey} L{fp.LayerIndex}" : fp.ParamKey;
            if (!string.IsNullOrEmpty(fp.Ref.Unit)) baseName += $" ({fp.Ref.Unit})";
            string name = baseName;
            for (int n = 2; !used.Add(name); n++) name = $"{baseName} #{n}";
            sweptNames.Add(name);
        }
        var sweptSeries = sweptNames.ToDictionary(nm => nm, _ => new double[points], StringComparer.Ordinal);

        // Per-time swept values keyed by the FIT-parameter name (matching what RunFit returns), so we
        // can hand the Graphs view a ready-made dynamic "fit" — the data is generated from the model,
        // so the true per-time parameter values ARE the (perfect) fit at every time slice.
        var fitByName = swept.ToDictionary(fp => fp.Name, _ => new double[points], StringComparer.Ordinal);

        var times = new double[points];
        var originals = swept.Select(fp => fp.Ref.Value).ToList();
        var optimize = ellipsometric ? new Optimize(data, Model, maxIter: 1) : null;

        try
        {
            for (int i = 0; i < points; i++)
            {
                times[i] = i;   // synthetic time axis = step index (seconds)
                for (int k = 0; k < swept.Count; k++)
                {
                    double v = Math.Min(swept[k].Max, swept[k].Ref.Min + i * swept[k].Ref.Increment);
                    swept[k].Value = v;   // FitParameter setter clamps to [Min, Max]
                    sweptSeries[sweptNames[k]][i] = swept[k].Ref.Value;
                    fitByName[swept[k].Name][i] = swept[k].Ref.Value;
                }

                if (ellipsometric)
                {
                    var calc = optimize.ComputeModel();
                    var (psi, delta, nArr, cArr, sArr, dArr) = calc[angle];
                    data.Psi.Add(psi); data.Delta.Add(delta);
                    data.N.Add(nArr); data.C.Add(cArr); data.S.Add(sArr); data.Depolarization.Add(dArr);
                }
                else
                {
                    var calcI = transmission
                        ? Optimize.ComputeTransmittance(Model, wavelengths, angleList)
                        : Optimize.ComputeReflectance(Model, wavelengths, angleList, Model.LedCorrectionEnabled, lineshapes);
                    data.Intensity.Add(calcI[angle]);
                    // Keep the per-time channel lists parallel (empty spectra; the Int channel carries the data).
                    data.Psi.Add(Array.Empty<double>()); data.Delta.Add(Array.Empty<double>());
                    data.N.Add(Array.Empty<double>()); data.C.Add(Array.Empty<double>());
                    data.S.Add(Array.Empty<double>()); data.Depolarization.Add(Array.Empty<double>());
                }
            }
        }
        finally
        {
            // Leave the live model exactly as the user had it.
            for (int k = 0; k < swept.Count; k++) swept[k].Ref.Value = originals[k];
        }

        data.DynamicTimes = times;
        data.DynamicScalars = sweptSeries;

        string label = ellipsometric
            ? (transmissionEll ? "Simulated (dynamic, transmission ellipsometry)" : "Simulated (dynamic)")
            : transmission ? "Simulated (dynamic T)" : "Simulated (dynamic R)";
        LoadDynamicSeries(data, label, -1, dataDefaults: false);   // as in SimulateData: the model keeps the settings it generated with

        // Hand the Graphs view a ready-made per-time "fit": the swept parameter values (the exact
        // truth) plus an RMSE of 0 at every point. So immediately after simulating, the Dynamic
        // tab shows the model tracking the data perfectly at all time slices — no fit run needed.
        var fitSeries = new Dictionary<string, double[]>(fitByName, StringComparer.Ordinal)
        {
            ["RMSE"] = new double[points],   // all zeros — the model generated the data
        };
        // Menu names: ONLY "RMSE". The swept values are already in the param menus under their
        // friendly DynamicScalars names ("Thickness L1 (nm)"); listing the raw fit keys here too
        // put the same curve in the menu twice ("Thickness.Layer1"). The raw-key series stay in
        // fitSeries — ApplyDynamicFitPointToModel needs them to move the model per time slice.
        var fitNames = new List<string> { "RMSE" };
        _dynamicFitResults = new DynamicAnalysisResults(fitNames, fitSeries, points, ModelClone.DeepClone(Model));
        DynamicResultsChanged?.Invoke(this, EventArgs.Empty);

        // LoadDynamicSeries selected the last slice but left the generated overlay un-regenerated.
        // Now that the per-time truth exists, re-select that slice so the model curve is shown matching
        // the data immediately (before the user touches the time slider or presses play).
        SetSelectedDynamicPoint(_selectedDynamicIndex);
    }

    /// <summary>The simulated instrument's LED lineshapes, in LED order.</summary>
    internal static LedLineshape[] SimulatedLedLineshapes => SimFs8Lineshapes
        .Select(r => new LedLineshape { P = r[0], W = r[1], E_L = r[2], E_R = r[3], E_L2 = r[4], E_R2 = r[5], S = r[6] }).ToArray();

    /// <summary>
    /// The simulated instrument's LEDs: an FS-8's eight lineshapes (P, W, E_L, E_R, E_L2, E_R2, S) as
    /// recorded by a real instrument (FS-1 install, data\Examples\Native Oxide CA.txt).
    /// </summary>
    private static readonly double[][] SimFs8Lineshapes =
    {
        new[] { 366.19, 14.56, 3.02, 6.10, 1.346, 1.262, 0.251 },
        new[] { 449.08, 15.12, 4.13, 8.60, 1.248, 1.592, 0.056 },
        new[] { 519.59, 26.31, 3.47, 4.28, 1.081, 1.275, 0.122 },
        new[] { 593.91, 13.86, 6.84, 4.00, 1.256, 1.105, -0.161 },
        new[] { 655.99, 17.61, 6.36, 3.85, 1.233, 0.984, -0.233 },
        new[] { 732.60, 26.32, 5.29, 2.80, 1.091, 1.068, -0.273 },
        new[] { 851.74, 23.86, 7.16, 3.98, 1.280, 0.822, -0.417 },
        new[] { 944.09, 25.24, 3.22, 6.95, 0.600, 1.062, -0.405 },
    };

    /// <summary>
    /// A simulated SINGLE measurement generated from the analysis model: the model's forward N/C/S at
    /// <paramref name="aoiDeg"/> (FS-8 LEDs with real lineshapes, so the LED bandwidth correction applies
    /// exactly as on an instrument) plus optional Gaussian <paramref name="noise"/> (default none: the
    /// model's exact values), returned as Film_Sense_Data text — so it
    /// loads and fits like a real measurement and the fit recovers the model. Computed on a CLONE.
    /// Throws <see cref="InvalidOperationException"/> (user-facing message) when no model is loaded.
    /// </summary>
    public string BuildSimulatedSingleMeasurement(double aoiDeg = 65.0, double noise = 0.0, Action<ModelObject> vary = null)
    {
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException(
                "Simulation needs a model: load or build one in the Analysis panel first. Simulated measurements are generated from it at 65°.");

        var clone = ModelClone.DeepClone(Model)
            ?? throw new InvalidOperationException("Could not copy the model for simulation.");
        vary?.Invoke(clone);   // e.g. a simulated map point: the film a little thicker or thinner there

        var lineshapes = SimFs8Lineshapes
            .Select(r => new LedLineshape { P = r[0], W = r[1], E_L = r[2], E_R = r[3], E_L2 = r[4], E_R2 = r[5], S = r[6] })
            .ToList();
        int nw = lineshapes.Count;
        var data = new EllipsometryData
        {
            Wavelengths = lineshapes.Select(l => l.P).ToArray(),
            AnglesOfIncidence = new List<double> { aoiDeg },
            SelectedAngles = new List<double> { aoiDeg },
            LedLineshapes = lineshapes,
        };
        var (_, _, nArr, cArr, sArr, dArr) = new Optimize(data, clone, maxIter: 1).ComputeModel()[aoiDeg];

        var rng = new Random();
        double Gauss() => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
        var n = new double[nw]; var c = new double[nw]; var s = new double[nw]; var depol = new double[nw];
        for (int w = 0; w < nw; w++)
        {
            double nn = nArr[w] + noise * Gauss(), cc = cArr[w] + noise * Gauss(), ss = sArr[w] + noise * Gauss();
            double mag = Math.Sqrt(nn * nn + cc * cc + ss * ss);   // FS data stores N/C/S as a unit vector
            if (mag > 0) { nn /= mag; cc /= mag; ss /= mag; }
            n[w] = nn; c[w] = cc; s[w] = ss;
            depol[w] = Math.Clamp(dArr[w] + 0.001, 0.0, 1.0);    // model depolarization + a typical instrument floor
        }
        data.N = new List<double[]> { n };
        data.C = new List<double[]> { c };
        data.S = new List<double[]> { s };
        data.Depolarization = new List<double[]> { depol };
        return DataWriter.ToFilmSenseData(data);
    }

    /// <summary>
    /// Builds a model-driven dynamic STREAM for the software simulator: one frame per time point, each a
    /// list of streamed <see cref="FsParameter"/> shaped exactly like a live FS stream — per-wavelength
    /// "W{i} Psi"/"W{i} Delta" (degrees) and "W{i} P" (degree of polarization, 1 - the model depolarization)
    /// plus AlignX/AlignY/AveInt scalars. The time evolution is driven by
    /// the model's own Min/Max/Increment (every parameter with a positive Increment is swept Min→Max), and
    /// each frame's Psi/Delta come from the model's forward calculation at that step. The simulator replays
    /// the frames live, so raw Psi/Delta/N/C/S plot in real time (and the live per-point fit recovers the
    /// model parameters), just like a real acquisition. Sweeps a CLONE — the live model is never touched.
    /// Throws <see cref="InvalidOperationException"/> (with a user-facing message) when there is no model or
    /// no swept parameter, so the caller can prompt.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<FsParameter>> BuildDynamicSimulationFrames(double[] wavelengths, double aoiDeg)
    {
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException(
                "Load a model first, then set Min / Max / Increment on the parameter you want to evolve over time.");
        if (wavelengths == null || wavelengths.Length == 0)
            throw new ArgumentException("Simulation needs at least one wavelength.");

        var clone = ModelClone.DeepClone(Model)
            ?? throw new InvalidOperationException("Could not copy the model for simulation.");

        var swept = Optimize.CollectAllParamsForModel(clone).Values
            .Where(fp => fp.Ref.Increment > 0 && fp.Max > fp.Min)
            .ToList();
        if (swept.Count == 0)
            throw new InvalidOperationException(
                "No parameter is set to change over time. In Edit Parameter, give the parameter you want to " +
                "evolve a Min, a Max, and a positive Increment (e.g. thickness 0 to 100 by 10), then start again.");

        const int MaxPoints = 2000;
        int points = 1;
        foreach (var fp in swept)
        {
            int steps = (int)Math.Floor((fp.Max - fp.Min) / fp.Ref.Increment + 1e-9) + 1;
            if (steps > points) points = steps;
        }
        points = Math.Min(points, MaxPoints);

        var data = new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double> { aoiDeg },
            SelectedAngles = new List<double> { aoiDeg },
            LedLineshapes = null,   // ideal source: keeps the Psi/Delta <-> N/C/S round-trip exact
        };
        var optimize = new Optimize(data, clone, maxIter: 1);

        var frames = new List<IReadOnlyList<FsParameter>>(points);
        for (int i = 0; i < points; i++)
        {
            for (int k = 0; k < swept.Count; k++)
                swept[k].Ref.SetValueSilently(Math.Min(swept[k].Max, swept[k].Ref.Min + i * swept[k].Ref.Increment));

            var calc = optimize.ComputeModel();
            var (_, _, nArr, cArr, sArr, dArr) = calc[aoiDeg];

            var frame = new List<FsParameter>(wavelengths.Length * 3 + 3);
            for (int w = 0; w < wavelengths.Length; w++)
            {
                double n = w < nArr.Length ? nArr[w] : double.NaN;
                double c = w < cArr.Length ? cArr[w] : double.NaN;
                double s = w < sArr.Length ? sArr[w] : double.NaN;
                // N/C/S -> Psi/Delta (deg), the exact inverse of the stream's Psi/Delta -> N/C/S conversion
                // (n = cos2Psi; c = sin2Psi cosDelta; s = sin2Psi sinDelta), so the live rebuild recovers
                // N/C/S losslessly. The "W{w}" label maps to wavelengths[w] by index in the live pipeline.
                double psiDeg = 0.5 * Math.Acos(Math.Clamp(n, -1.0, 1.0)) * 180.0 / Math.PI;
                double deltaDeg = Math.Atan2(s, c) * 180.0 / Math.PI;
                frame.Add(new FsParameter($"W{w} Psi", (float)psiDeg));
                frame.Add(new FsParameter($"W{w} Delta", (float)deltaDeg));
                // The degree of polarization P = 1 - model depolarization (non-uniformity, backside light, angle
                // spread), streamed per LED like a real FS-8 stream, so a fit that includes depolarization sees
                // the model's own depolarization in the simulated data (without P the rebuild reads zero).
                double depol = w < dArr.Length && double.IsFinite(dArr[w]) ? dArr[w] : 0.0;
                frame.Add(new FsParameter($"W{w} P", (float)(1.0 - depol)));
            }
            // Mild deterministic scalars so the AlignX/AlignY/AveInt live channels animate too.
            double phase = points > 1 ? (double)i / (points - 1) : 0.0;
            frame.Add(new FsParameter("AlignX", (float)(0.01 * Math.Sin(phase * 2 * Math.PI))));
            frame.Add(new FsParameter("AlignY", (float)(0.01 * Math.Cos(phase * 2 * Math.PI))));
            frame.Add(new FsParameter("AveInt", (float)(23.0 + Math.Sin(phase * Math.PI))));
            frames.Add(frame);
        }

        return frames;
    }

    /// <summary>
    /// LED bandwidth correction default for a newly opened dataset: ON for Film Sense (LED) data -
    /// identified by the LED lineshapes it carries - and OFF for spectroscopic data, which has none
    /// (the correction could not apply to it anyway). Set on each primary open, like the roughness
    /// thickness approach; appends, simulations and project opens keep the model's own setting. The
    /// modeling follows the data the same way (<see cref="ApplyDataKindToModel"/>).
    /// </summary>
    /// <param name="setLed">False for a simulation: the model keeps the setting it generated the data with.</param>
    private void ApplyLedDefaultForData(EllipsometryData data, bool setLed = true)
    {
        ExcludedWavelengths = new List<double>();   // a new dataset starts with every LED/point in the fit
        if (setLed && Model != null && data != null)
            Model.LedCorrectionEnabled = data.LedLineshapes is { Count: > 0 };
        // and its modeling: Standard or Mueller matrix, reflection or (a straight-through measurement) transmission
        if (setLed && data != null) ApplyDataKindToModel(data);
    }

    /// <summary>Loads already-parsed measured data (e.g. from a live instrument measurement).</summary>
    public void LoadMeasuredData(EllipsometryData data, string label) => LoadMeasuredData(data, label, dataDefaults: true);

    /// <param name="dataDefaults">Give the model the LED and roughness defaults of the data's kind; false for a simulation,
    /// which must still match the model that generated it.</param>
    private void LoadMeasuredData(EllipsometryData data, string label, bool dataDefaults)
    {
        if (data == null || DeferLoad(() => LoadMeasuredData(data, label, dataDefaults))) return;   // after the running fit
        ForgetLastFit();      // first: leaving multi-sample mode below posts its own note
        ClearSystemModel();   // before the data defaults: leaving System Model mode puts the analysis model back

        // Thickness approach follows the data kind (LED sets -> Standard, full spectrum ->
        // Stealing) unless the user saved an explicit default. Stored on the MODEL, so saved
        // projects/models keep their own approach and this never rewrites the user's default.
        if (Model != null && dataDefaults)
            Model.RoughnessStealingEnabled =
                Services.AnalysisSettings.Current.ResolveRoughnessApproachForData(data.Wavelengths?.Length ?? 0);
        ApplyLedDefaultForData(data, setLed: dataDefaults);

        MeasuredData = data;
        ClearGeneratedCurves();
        ClearStoreForSingle();
        ClearMap();
        ClearNkComparisonsSilently();
        LastFileName = string.IsNullOrWhiteSpace(label) ? "Measurement" : label;

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Swaps in already-parsed measured data WITHOUT resetting the multi-sample store, map, or
    /// generated overlay. Used by the live dynamic acquisition to refresh the current-point spectrum
    /// many times per scan (so the user can fit mid-scan) without the heavier teardown
    /// <see cref="LoadMeasuredData"/> performs on every call.
    /// </summary>
    internal void SetMeasuredData(EllipsometryData data, string label)
    {
        if (data == null) return;
        MeasuredData = data;
        if (!string.IsNullOrWhiteSpace(label)) LastFileName = label;
        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Parses Film Sense data-file bytes (from "Save External") and loads them as measured data.</summary>
    /// <param name="imagesFolder">A map's camera pictures (from the measurement history), or null.</param>
    public void LoadMeasuredBytes(byte[] bytes, string label, string imagesFolder = null)
    {
        if (bytes == null || bytes.Length == 0) return;

        // A Mueller matrix measurement: the Graphs panel's Mueller tab, and in reflection its N, C, S as the measured data.
        if (MuellerFile.IsMuellerBytes(bytes))
        {
            var mueller = MuellerFile.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            if (!DeferLoad(() => LoadMueller(mueller, label))) LoadMueller(mueller, label);   // whole, after a running fit
            return;
        }

        // A map from Map mode (the measurement history keeps them with the single points).
        if (FsMapDataParser.IsMapBytes(bytes))
        {
            var map = FsMapDataParser.OpenText(System.Text.Encoding.UTF8.GetString(bytes), label);
            if (map != null) map.ImagesFolder = imagesFolder;
            LoadMap(map, label);
            return;
        }

        // The instrument's binary dynamic blob (cmd 46 "Save External" on the FS-8) leads with the
        // "Film_Sense_Dyn_Bin_Data" marker; parse it as a raw float matrix instead of UTF-8 text.
        var data = FsDataParser.IsBinaryDynamic(bytes)
            ? FsDataParser.OpenDynamicBinary(bytes)
            : FsDataParser.OpenText(System.Text.Encoding.UTF8.GetString(bytes));

        // A multi-point dynamic file loads as a selectable time series (slice = fit target), matching OpenFsData.
        if (data?.DynamicTimes is { Length: > 1 })
        {
            LoadDynamicSeries(data, label);
            return;
        }
        LoadMeasuredData(data, label);
    }

    /// <summary>
    /// Appends Film Sense transmission file(s) as additional samples that share the optical model with the
    /// existing data (combined fit, MSA-style).
    /// </summary>
    public int AppendReflectanceData(IEnumerable<string> filePaths)
    {
        RefuseWhileBusy();   // new samples under a running fit (the Analysis panel ends it first: EndOperationAsync)
        if (MeasuredData == null && Store.Count == 0)
            throw new InvalidOperationException("Load primary data first before appending.");

        if (Store.Count == 0 && MeasuredData != null)
            Store.AddSample(MeasuredData, LastFileName, Model);

        int added = 0;
        foreach (var path in filePaths)
        {
            IntensityData data = LoadAppendedIntensity(path);
            if (data == null) continue;

            var clonedModel = Model != null ? ModelClone.DeepClone(Model) : new ModelObject();
            Store.AddIntensitySample(data, System.IO.Path.GetFileName(path), clonedModel);
            added++;
        }

        if (added > 0)
        {
            // Appending intensity data (R or T) turns the intensity fit on; any transmittance also
            // exposes the substrate thickness (default 1 mm from LayerFactory.CreateSubstrate).
            SetIntensityFitEnabled(true);
            FollowMeasuredMueller();   // the Mueller views stay on the active sample's measurement
            SamplesChanged?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>
    /// Loads one appended transmission dataset: a Film Sense data file carrying transmission in its Intensity
    /// channel (5th value per wavelength), read as near-normal-incidence (0 deg) transmittance. Returns null for
    /// any other file.
    /// </summary>
    private static IntensityData LoadAppendedIntensity(string path)
    {
        // Film Sense ellipsometry file carrying transmission in its Intensity channel.
        if (FsDataParser.TryReadIntensitySpectrum(path, out var wls, out var inten) && wls.Length > 0)
        {
            var t = new IntensityData
            {
                Kind = MeasurementKind.Transmission,
                Wavelengths = wls,
                AnglesOfIncidence = new List<double> { 0.0 }, // near-normal-incidence transmission
                SelectedAngles = new List<double> { 0.0 },
            };
            t.Values.Add(inten);
            return t;
        }

        return null;
    }

    public int AppendFsData(IEnumerable<string> filePaths)
    {
        RefuseWhileBusy();   // new samples under a running fit (the Analysis panel ends it first: EndOperationAsync)
        if (MeasuredData == null)
            throw new InvalidOperationException("Load primary data first (Open FS Data) before appending.");

        if (Store.Count == 0)
            Store.AddSample(MeasuredData, LastFileName, Model);

        int added = 0;
        foreach (var path in filePaths)
        {
            var data = LoadAppendedEllipsometry(path);
            if (data == null) continue;
            // One geometry for the set (the samples share the model's reflection or transmission): a straight-through
            // Mueller matrix measurement is in transmission, a reflection one is not.
            if (data.Mueller is { } matrix && matrix.IsStraightThrough != (Model?.IsTransmissionEllipsometry ?? false)) continue;
            var clonedModel = Model != null ? ModelClone.DeepClone(Model) : new ModelObject();
            Store.AddSample(data, System.IO.Path.GetFileName(path), clonedModel);
            added++;
        }

        if (added > 0)
        {
            FollowMeasuredMueller();   // the Mueller views stay on the active sample's measurement
            SamplesChanged?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>
    /// Loads one appended ellipsometry dataset with the SAME format routing Open FS Data uses: plain Film Sense
    /// text files, Film Sense dynamic time-series text files (last time point), and the binary dynamic format
    /// (last time point). Returns null when the file is none of these — e.g. a transmission-only file, which
    /// appends via "Append Transmission Data" instead.
    /// </summary>
    private static EllipsometryData LoadAppendedEllipsometry(string path)
    {
        try
        {
            // A Mueller matrix measurement: its N, C, S, tied to the matrix (a multi-sample fit with Mueller matrix
            // modeling fits each such sample's elements).
            var raw = System.IO.File.ReadAllBytes(path);
            if (MuellerFile.IsMuellerBytes(raw))
                return MuellerFile.Parse(System.Text.Encoding.UTF8.GetString(raw))?.ToEllipsometryData();

            // Plain Film Sense text file (a dynamic time-series text file yields its last point).
            var data = FsDataParser.ParseSingle(path);
            if (data != null) return data;

            // Binary dynamic file: read the full series and keep its last time point as the sample.
            var bytes = System.IO.File.ReadAllBytes(path);
            if (FsDataParser.IsBinaryDynamic(bytes))
                return LastDynamicPoint(FsDataParser.OpenDynamicBinary(bytes));
        }
        catch
        {
            // Unreadable/unrecognized file: reported to the user via the caller's added-vs-picked count.
        }

        return null;
    }

    /// <summary>Reduces a multi-point dynamic series to its LAST time point's spectrum (the appended
    /// sample), mirroring what ParseSingle does for dynamic text files. Non-dynamic data passes through.</summary>
    private static EllipsometryData LastDynamicPoint(EllipsometryData full)
    {
        if (full == null || full.DynamicTimes is not { Length: > 1 }) return full;

        int i = full.N.Count - 1;
        if (i < 0) return null;

        static List<double[]> One(List<double[]> src, int idx) =>
            new() { src != null && idx < src.Count ? src[idx] : Array.Empty<double>() };

        return new EllipsometryData
        {
            Wavelengths = full.Wavelengths,
            AnglesOfIncidence = new List<double>(full.AnglesOfIncidence),
            SelectedAngles = new List<double>(full.SelectedAngles),
            LedLineshapes = full.LedLineshapes,
            ZoneAveraged = full.ZoneAveraged,
            Psi = One(full.Psi, i),
            Delta = One(full.Delta, i),
            N = One(full.N, i),
            C = One(full.C, i),
            S = One(full.S, i),
            Depolarization = One(full.Depolarization, i),
        };
    }

    /// <summary>Opens an FS Studio model file, or an FS-1 model file (converted; layer files that are not found
    /// become red placeholder layers - the Open Model command asks for them first).</summary>
    public void LoadModel(string filePath)
    {
        if (FsModelFile.IsFsModel(filePath))
        {
            LoadModel(FsModelImporter.Import(filePath, MaterialLibrary.SearchFolders).Model);
            return;
        }

        var json = System.IO.File.ReadAllText(filePath);
        LoadModel(JsonConvert.DeserializeObject<ModelObject>(json, ModelJsonSettings) ?? new ModelObject());
    }

    public void LoadModel(ModelObject model)
    {
        RefuseWhileBusy();
        RefuseElementModelInSystemMode(model);
        model.AnchorRoughnessToLayerBelow();   // heal a stale roughness coupling saved by an older build
        MsaFixedKeys = null;                   // a loaded model is a new model: the last multi-sample fit's keys aren't its own
        ApplyDataKindToNewModel(model);        // the modeling and the geometry are the data's, not the file's
        SetModel(model);
        SyncSharedParametersToAllSamples();
        NewModelLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A new model replaced the analysis model: a model file, a prebuilt, AI or element model, Clear model, or a
    /// project. Undo, redo and the model history are the same model's states and don't raise it. What was set up for the
    /// old model goes with it (the app starts the Results panel's Additional Parameters over).</summary>
    public event EventHandler NewModelLoaded;

    public void SaveModel(string filePath) => WriteFileReplacing(filePath, JsonConvert.SerializeObject(Model, ModelJsonSettings));

    /// <summary>The model as saved in a model file (for embedding, e.g. in a mapping profile).</summary>
    public string ModelToJson() => ModelToJson(Model);

    public static string ModelToJson(ModelObject model) => JsonConvert.SerializeObject(model, ModelJsonSettings);

    public static ModelObject ModelFromJson(string json) =>
        JsonConvert.DeserializeObject<ModelObject>(json, ModelJsonSettings) ?? new ModelObject();

    /// <summary>True when there is a loaded/active dataset that can be saved.</summary>
    public bool HasSaveableData => MeasuredData != null || Store.ActiveSample != null || CurrentMueller != null
                                   || CurrentMap is { Points.Count: > 0 };

    /// <summary>UTF-8 bytes of the loaded dynamic series as a Film_Sense_Dyn_Data file, written off the calling thread (a
    /// long run is tens of MB of text); null when no multi-point series with a spectrum is loaded (the .txt format needs
    /// wavelengths). Used by Save Data and the dynamic "Save data to file" option on Stop. A run that waits to load (a fit
    /// was running when it ended) is loaded first: it is the one written.</summary>
    public async System.Threading.Tasks.Task<byte[]> BuildDynamicSaveBytesAsync()
    {
        await WhenDataLoadedAsync();
        if (CurrentDynamic is not { } dyn || dyn.DynamicTimes is not { Length: > 1 } || dyn.Wavelengths.Length == 0)
            return null;
        // Written from a copy taken here: deleting a point meanwhile edits the series' lists in place. It never edits an
        // array in place (it swaps in new ones), so copying the containers is enough.
        var snap = new EllipsometryData
        {
            Wavelengths = dyn.Wavelengths,
            AnglesOfIncidence = new List<double>(dyn.AnglesOfIncidence),
            LedLineshapes = dyn.LedLineshapes?.ToList(),
            ZoneAveraged = dyn.ZoneAveraged,
            DynamicTimes = dyn.DynamicTimes,
            Psi = new List<double[]>(dyn.Psi),
            Delta = new List<double[]>(dyn.Delta),
            N = new List<double[]>(dyn.N),
            C = new List<double[]>(dyn.C),
            S = new List<double[]>(dyn.S),
            Depolarization = new List<double[]>(dyn.Depolarization),
            Intensity = dyn.Intensity is { } i ? new List<double[]>(i) : null,
            DynamicScalars = dyn.DynamicScalars is { } sc ? new Dictionary<string, double[]>(sc, sc.Comparer) : null,
            DynamicModelParams = dyn.DynamicModelParams is { } mp ? new Dictionary<string, double[]>(mp, mp.Comparer) : null,
            HasDelta = dyn.HasDelta,
            CollectedDate = dyn.CollectedDate,
        };
        return await System.Threading.Tasks.Task.Run(() => System.Text.Encoding.UTF8.GetBytes(DataWriter.WriteDynamic(snap)));
    }

    /// <summary>
    /// Saves the loaded data as a Film Sense file: a Mueller matrix measurement as its Mueller file (the whole matrix), a
    /// dynamic series as a dynamic file and a map as a mapping file (every time point, every point, not only the selected
    /// one), else the active dataset as a data file (single-angle ellipsometry, with its LED lineshapes and depolarization).
    /// Reflectance/transmittance, multi-angle ellipsometry and Psi-only maps have no Film Sense file format and are
    /// refused. The old file is replaced only once the new one is written.
    /// </summary>
    public void SaveData(string filePath) => WriteFileReplacing(filePath, SaveDataBytes());

    /// <summary><see cref="SaveData"/>, with a dynamic series' text built from a copy and the file written off the calling
    /// thread (a long Real Time run is tens of MB of text).</summary>
    public async Task SaveDataAsync(string filePath)
    {
        await WhenDataLoadedAsync();   // data that waits to load is what is saved (as BuildDynamicSaveBytesAsync)
        var bytes = SavesDynamicSeries ? await BuildDynamicSaveBytesAsync() : SaveDataBytes();
        await Task.Run(() => WriteFileReplacing(filePath, bytes));
    }

    /// <summary>Save Data writes the dynamic series: no Mueller measurement, no reflectance/transmittance sample active, and
    /// a series with a spectrum.</summary>
    private bool SavesDynamicSeries =>
        CurrentMueller == null && Store.ActiveSample is not { IsIntensity: true, Intensity: not null }
        && CurrentDynamic is { DynamicTimes.Length: > 1, Wavelengths.Length: > 0 };

    /// <summary>What <see cref="SaveData"/> writes (UTF-8).</summary>
    private byte[] SaveDataBytes()
    {
        if (CurrentMueller != null) return MuellerFile.WriteBytes(CurrentMueller);   // the matrix, not only its N, C, S

        var active = Store.ActiveSample;
        if (active != null && active.IsIntensity && active.Intensity != null)
            throw new InvalidOperationException("Reflectance and transmittance data can't be saved to a file.");

        // A loaded dynamic series saves the FULL time series (not just the selected slice), a map every point.
        if (SavesDynamicSeries) return System.Text.Encoding.UTF8.GetBytes(DataWriter.WriteDynamic(CurrentDynamic));
        if (CurrentMap is { Points.Count: > 0 } map)
        {
            if (!map.HasDelta)
                throw new InvalidOperationException("A Psi-only map can't be saved to a Film Sense map file.");
            return System.Text.Encoding.UTF8.GetBytes(DataWriter.WriteMap(map));
        }

        var ell = MeasuredData ?? active?.Data;
        if (ell != null && ell.Wavelengths.Length > 0)
        {
            if (ell.AnglesOfIncidence.Count > 1)
                throw new InvalidOperationException("Data with more than one angle of incidence can't be saved to a Film Sense data file.");
            return System.Text.Encoding.UTF8.GetBytes(DataWriter.ToFilmSenseData(ell));
        }

        throw new InvalidOperationException("No data is loaded to save.");
    }

    /// <summary>System Model mode edits a beam splitter's plate, a layer model: a retarder or polarizer model has no place
    /// there (the System fit and the Matrix tab would be meaningless).</summary>
    private void RefuseElementModelInSystemMode(ModelObject model)
    {
        if (IsSystemMode && model?.Element != null)
            throw new InvalidOperationException("Mueller element models are not available in System Model mode.");
    }

    /// <summary>A model swap waits for the running fit or extraction (<see cref="IsBusy"/>): it would leave that operation
    /// fitting a model no longer shown, then report its result for this one.</summary>
    private void RefuseWhileBusy()
    {
        if (!MayChangeModel) throw new InvalidOperationException(BusyMessage);
    }

    public void SetModel(ModelObject model)
    {
        RefuseWhileBusy();
        RefuseElementModelInSystemMode(model);
        Model = model ?? new ModelObject();
        SyncSystemChipModel();
        if (Store.ActiveSample != null)
            Store.ActiveSample.Model = Model;
        // Comparison overlays reference the previous model's materials; drop them on a model swap.
        ClearNkComparisonsSilently();
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyModelChanged() => ModelChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Installs an AI-predicted model as the live model (history snapshot first, so the whole
    /// step is one revert away). Keeps MSA sample models in sync the same way ClearModel does.
    /// </summary>
    public void ApplyAiModel(ModelObject built, string label)
        => ApplyModel(built, $"Before AI model ({label})");

    /// <summary>The models the last AI fit tried on <see cref="AiAlternativesData"/> (every candidate class, its final Fit
    /// Diff, and whether it was the pick): the report counts how many "might work". Null without an AI fit.</summary>
    public IReadOnlyList<AiAlternative> AiAlternatives { get; private set; }

    /// <summary>The dataset <see cref="AiAlternatives"/> belong to (the report uses them only for that data).</summary>
    public EllipsometryData AiAlternativesData { get; private set; }

    public void SetAiAlternatives(IReadOnlyList<AiAlternative> alternatives, EllipsometryData data)
    {
        AiAlternatives = alternatives;
        AiAlternativesData = data;
    }

    /// <summary>
    /// Replaces the live model with <paramref name="built"/> (e.g. a prebuilt starting model): history
    /// snapshot first under <paramref name="snapshotLabel"/>, then every MSA sample gets the new
    /// structure (the active sample shares the instance, siblings get clones).
    /// </summary>
    public void ApplyModel(ModelObject built, string snapshotLabel)
    {
        if (built == null) return;
        RefuseWhileBusy();
        RefuseElementModelInSystemMode(built);
        CaptureSnapshot(snapshotLabel, ComputeCurrentMse(VisibleRangeSet));
        MsaFixedKeys = null;

        ApplyDataKindToNewModel(built);   // the modeling and the geometry are the data's
        Model = built;
        SyncSystemChipModel();
        foreach (var s in Store.Samples)
            s.Model = ReferenceEquals(s, Store.ActiveSample) ? built : built.DeepClone<ModelObject>();

        ClearNkComparisonsSilently();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        NewModelLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised by <see cref="ClearModel"/>: the graphs turn Smooth Plot off (it comes back with the next fit).</summary>
    public event EventHandler ModelCleared;

    /// <summary>Drops every model curve (point-wise and Smooth Plot, single and per-sample) so nothing stale draws, and
    /// keeps a generate still running for the old data from publishing afterwards.</summary>
    private void ClearGeneratedCurves()
    {
        ++_generateSeq;
        GeneratedData = null;
        SmoothGeneratedData = null;
        PerSampleGenerated.Clear();
        PerSampleGeneratedIntensity.Clear();
        PerSampleSmoothGenerated.Clear();
    }

    public void ClearModel()
    {
        RefuseWhileBusy();
        if (Model == null) Model = new ModelObject();
        Model.Layers.Clear();
        Model.RoughnessEnabled = false;
        Model.Element = null;   // a retarder or polarizer model goes too
        Model.ResetWavelengthShift();   // set up for the model that is going: the new one starts without it

        // MSA samples all share one model structure, so clear every sample's model now (consistently)
        // rather than leaving siblings stale until the lazy EnsureSharedStructureAcrossSamples on the
        // next sample switch.
        foreach (var s in Store.Samples)
        {
            if (s.Model == null || ReferenceEquals(s.Model, Model)) continue;
            s.Model.Layers.Clear();
            s.Model.RoughnessEnabled = false;
            s.Model.Element = null;
            s.Model.ResetWavelengthShift();
        }

        ClearNkComparisonsSilently();
        // the model's curves leave the graphs with it (and Smooth Plot goes off)
        ClearGeneratedCurves();
        ModelCleared?.Invoke(this, EventArgs.Empty);
        ModelChanged?.Invoke(this, EventArgs.Empty);
        NewModelLoaded?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Sample (MSA) operations ----------------------------------------

    public void SwitchActiveSample(int index)
    {
        if (index < 0 || index >= Store.Count || !MayChangeModel) return;   // a running fit works on the samples' models

        // Before leaving the current sample: make sure every sibling shares the current model
        // structure (so switching never reveals a stale/empty model), then flush shared parameter
        // values — in that order, as GenerateAsync and FitAsync do: syncing onto a stale sibling
        // first would push values by key into layers that have since moved. The model applies to
        // all datasets; only per-sample (IsMSA) parameters vary.
        EnsureSharedStructureAcrossSamples();
        SyncSharedParametersToAllSamples();

        Store.ActiveSampleIndex = index;
        var sample = Store.ActiveSample;
        if (sample == null) return;

        if (sample.Model == null)
            sample.Model = Model != null ? ModelClone.DeepClone(Model) : new ModelObject();

        MeasuredData = sample.Data;
        Model = sample.Model;
        bool muellerShown = FollowMeasuredMueller(notify: false);   // the Mueller views show the active sample's measurement

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        ModelChanged?.Invoke(this, EventArgs.Empty);
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
        if (muellerShown) NotifyMuellerSampleShown();
    }

    // ---- Leaving multi-sample mode -----------------------------------------

    /// <summary>A multi-sample fit has run since the analysis entered multi-sample mode.</summary>
    private bool _msaFitInMultiSample;

    /// <summary>The parameters leaving multi-sample mode fixed at their joint values: the report judges this sample's
    /// fit against the one with them freed (like a sample inside the multi-sample fit). Cleared by a new model.</summary>
    public HashSet<string> MsaFixedKeys { get; private set; }

    /// <summary>
    /// Leaves multi-sample mode for appended datasets: keeps the active sample, removes the others. Removing down to
    /// one sample fixes the shared parameters at their joint values (<see cref="FixSharedParametersAfterMsa"/>).
    /// </summary>
    public void ExitMultiSample()
    {
        var keep = Store.ActiveSample;
        if (keep == null || Store.Count <= 1 || !MayChangeModel) return;   // a running fit works on these samples
        // Each sample is taken out as RemoveSample does it (in the same order, so couplings detach and re-index the
        // same way), but the samples, the shared-parameter fix-up and the generate change once, not once per sample.
        foreach (var s in Store.Samples.Where(s => !ReferenceEquals(s, keep)).ToList())
        {
            int removed = Store.Samples.IndexOf(s);
            int activeIdx = Store.ActiveSampleIndex;
            if (TakeOutSample(s, removed) && activeIdx > removed)
                Store.ActiveSampleIndex = activeIdx - 1;   // the kept sample stays active, one place down
        }

        SamplesChanged?.Invoke(this, EventArgs.Empty);
        if (Store.Count == 1) FixSharedParametersAfterMsa();   // one sample left: multi-sample mode has ended
        _ = GenerateAsync();
    }

    /// <summary>Raised when leaving multi-sample mode fixed the shared parameters (argument: how many).</summary>
    public event EventHandler<int> SharedParametersFixed;

    /// <summary>Empties the sample store for a single-dataset view, which ends multi-sample mode when it held two or
    /// more samples (see <see cref="FixSharedParametersAfterMsa"/>).</summary>
    private void ClearStoreForSingle()
    {
        bool leaving = Store.Count > 1;
        if (leaving && Model != null) DetachFromOtherSamples(Model);
        Store.Clear();
        if (!leaving) return;
        RecordUndoPoint();   // the single-sample undo baseline first, so fixing the shared parameters is its own undo step
        FixSharedParametersAfterMsa();
    }

    /// <summary>Leaving multi-sample mode: what the model that stays takes from the other samples becomes its own, as
    /// removing a sample does — a cross-sample coupled layer a copy of its target's material, an @S coupled parameter
    /// its current value.</summary>
    private void DetachFromOtherSamples(ModelObject m)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values)
            if (fp.Ref.CoupledTo?.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal) == true)
            {
                fp.Ref.CoupledTo = null;
                fp.Ref.CouplingExpression = null;
            }

        foreach (var layer in m.Layers)
        {
            if (layer.Material is not CoupledModel { TargetSampleIndex: >= 0 } cm) continue;
            var target = (cm.TargetSampleIndex < Store.Count ? Store.Samples[cm.TargetSampleIndex].Model : null) ?? cm.TargetModel;
            var tl = target?.Layers;
            if (tl != null && cm.TargetLayerIndex >= 0 && cm.TargetLayerIndex < tl.Count)
            {
                layer.Material = tl[cm.TargetLayerIndex].DeepClone<LayerModel>().Material;
                layer.Name = tl[cm.TargetLayerIndex].Name;
            }
            else
            {
                layer.Material = new VoidModel();
            }
        }
    }

    /// <summary>
    /// Leaving multi-sample mode after a multi-sample fit: every parameter that fit shared across the samples (Fit on,
    /// not MSA) is fixed at the value the samples determined together, so the next single-point, map or dynamic fit
    /// varies only the per-sample (MSA) parameters. Without a multi-sample fit since entering the mode, nothing changes.
    /// </summary>
    private void FixSharedParametersAfterMsa()
    {
        if (!_msaFitInMultiSample) return;
        _msaFitInMultiSample = false;
        if (Model == null) return;

        int n = 0;
        var fixedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in Optimize.CollectAllParamsForModel(Model))
        {
            var p = kv.Value.Ref;
            if (!p.Fit || p.IsMSA || !string.IsNullOrEmpty(p.CoupledTo)) continue;
            p.Fit = false;
            fixedKeys.Add(kv.Key);
            n++;
        }

        if (n == 0) return;
        MsaFixedKeys = fixedKeys;
        _pendingUndoLabel = "fix shared parameters after multi-sample fit";
        ModelChanged?.Invoke(this, EventArgs.Empty);   // the layer editor shows the new Fit flags
        SharedParametersFixed?.Invoke(this, n);
    }

    /// <summary>
    /// Removes one sample from the multi-sample set (right-click a sample chip). Cross-sample
    /// couplings pointing at the removed sample detach gracefully — parameters keep their last
    /// value, a coupled LAYER materializes a snapshot of its target's material — and references to
    /// later samples re-index. If the removed sample was active, the nearest remaining sample
    /// becomes active. The last remaining sample cannot be removed.
    /// </summary>
    public void RemoveSample(SampleEntry sample)
    {
        if (sample == null || Store.Count <= 1 || !MayChangeModel) return;   // a running fit works on these samples
        int removed = Store.Samples.IndexOf(sample);
        if (removed < 0) return;
        bool wasActive = ReferenceEquals(Store.ActiveSample, sample);
        int activeIdx = Store.ActiveSampleIndex;

        if (!TakeOutSample(sample, removed)) return;

        if (wasActive)
        {
            Store.ActiveSampleIndex = Math.Min(removed, Store.Count - 1);
            var act = Store.ActiveSample;
            if (act != null)
            {
                act.Model ??= Model != null ? ModelClone.DeepClone(Model) : new ModelObject();
                MeasuredData = act.Data;
                Model = act.Model;
            }
            bool muellerShown = FollowMeasuredMueller(notify: false);
            MeasuredChanged?.Invoke(this, EventArgs.Empty);
            ModelChanged?.Invoke(this, EventArgs.Empty);
            if (muellerShown) NotifyMuellerSampleShown();
        }
        else if (activeIdx > removed)
        {
            Store.ActiveSampleIndex = activeIdx - 1;   // same active sample, shifted position
        }

        SamplesChanged?.Invoke(this, EventArgs.Empty);
        if (Store.Count == 1) FixSharedParametersAfterMsa();   // one sample left: multi-sample mode has ended
        _ = GenerateAsync();
    }

    /// <summary>Takes sample <paramref name="sample"/> (at store index <paramref name="removed"/>) out of the store, with
    /// no events: the other samples' cross-sample couplings to it detach and those to later samples re-index BEFORE the
    /// store indices shift. The caller hands the active sample over.</summary>
    private bool TakeOutSample(SampleEntry sample, int removed)
    {
        foreach (var s in Store.Samples)
        {
            if (ReferenceEquals(s, sample) || s.Model == null) continue;
            FixupCrossSampleRefsForRemoval(s.Model, removed, sample.Model);
        }

        return Store.RemoveSample(sample);
    }

    /// <summary>Rewrites @S{i} parameter couplings and cross-sample coupled layers in <paramref name="m"/>
    /// for the removal of sample <paramref name="removedIdx"/>: refs to it detach (parameters keep their
    /// last value; coupled layers take a deep-cloned snapshot of the removed target's material), refs to
    /// later samples shift down by one.</summary>
    private static void FixupCrossSampleRefsForRemoval(ModelObject m, int removedIdx, ModelObject removedModel)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values)
        {
            var p = fp.Ref;
            if (string.IsNullOrEmpty(p.CoupledTo)
                || !p.CoupledTo.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal))
                continue;
            int dot = p.CoupledTo.IndexOf('.');
            if (dot <= Optimize.CrossSamplePrefix.Length
                || !int.TryParse(p.CoupledTo.AsSpan(Optimize.CrossSamplePrefix.Length, dot - Optimize.CrossSamplePrefix.Length), out int si))
                continue;

            if (si == removedIdx)
            {
                p.CoupledTo = null;              // master gone: detach, keep the last synced value
                p.CouplingExpression = null;
            }
            else if (si > removedIdx)
            {
                p.CoupledTo = Optimize.CrossSamplePrefix + (si - 1) + p.CoupledTo.Substring(dot);
            }
        }

        foreach (var layer in m.Layers)
        {
            if (layer.Material is not CoupledModel cm || cm.TargetSampleIndex < 0) continue;
            if (cm.TargetSampleIndex == removedIdx)
            {
                var tgtLayers = removedModel?.Layers;
                layer.Material = tgtLayers != null && cm.TargetLayerIndex >= 0 && cm.TargetLayerIndex < tgtLayers.Count
                    ? tgtLayers[cm.TargetLayerIndex].DeepClone<LayerModel>().Material
                    : new VoidModel();
            }
            else if (cm.TargetSampleIndex > removedIdx)
            {
                cm.TargetSampleIndex--;
                cm.TargetModel = null;           // re-bound from the shifted index on the next fit
            }
        }
    }

    // ---- Oscillator on/off and delete ---------------------------------------

    /// <summary>The model plus, in multi-sample mode, every sample's model (each once): structure edits apply to all.</summary>
    private List<ModelObject> ModelsForStructureEdit()
    {
        var models = new List<ModelObject>();
        if (Model != null) models.Add(Model);
        foreach (var s in Store.Samples)
            if (s.Model != null && !models.Any(m => ReferenceEquals(m, s.Model)))
                models.Add(s.Model);
        return models;
    }

    // ---- Edits that reach every sample (multi-sample) ----------------------

    /// <summary>
    /// Runs <paramref name="edit"/> on <paramref name="layer"/> (a layer of the live model) and, in multi-sample mode, on
    /// every other sample's copy of it: the samples share one structure, so a change to a layer's material is made on
    /// each model when it is made. The copy is the layer at the same combined index (front stack from the substrate up,
    /// then the backside films) of each sample with the same stack; a copy that mirrors another sample's layer (a
    /// cross-sample coupled layer, that sample's own choice) is left alone. The edit receives the model and its layer.
    /// </summary>
    public void EditLayerInEverySample(LayerModel layer, Action<ModelObject, LayerModel> edit)
    {
        if (layer == null || edit == null || Model is not { } live) return;
        int idx = live.Layers.Concat(live.BacksideLayers).ToList().IndexOf(layer);
        edit(live, layer);
        if (idx < 0) return;

        foreach (var m in ModelsForStructureEdit())
        {
            if (ReferenceEquals(m, live) || m.Layers.Count != live.Layers.Count || m.BacksideLayers.Count != live.BacksideLayers.Count)
                continue;   // a sample with another stack takes the whole structure at the next structure check
            var copy = idx < m.Layers.Count ? m.Layers[idx] : m.BacksideLayers[idx - m.Layers.Count];
            if (copy.Material is CoupledModel { TargetSampleIndex: >= 0 }) continue;
            edit(m, copy);
        }
    }

    /// <summary><see cref="EditLayerInEverySample(LayerModel, Action{ModelObject, LayerModel})"/> for an edit that only
    /// needs the layer.</summary>
    public void EditLayerInEverySample(LayerModel layer, Action<LayerModel> edit)
    {
        if (edit != null) EditLayerInEverySample(layer, (_, l) => edit(l));
    }

    /// <summary>
    /// Puts <paramref name="material"/> into <paramref name="layer"/> (a layer of the live model) and an own copy of it into
    /// every other sample's copy of the layer; each keeps its own thickness. A sample whose old material was made up the
    /// same way (an edited dispersion, the same library file) also keeps its own per-sample values of it.
    /// <paramref name="name"/> (when not null) becomes the layer name; an FS-1 placeholder layer ends its red state.
    /// </summary>
    public void SetLayerMaterial(LayerModel layer, IMaterialModel material, string name)
    {
        if (material == null) return;
        EditLayerInEverySample(layer, (m, l) =>
        {
            bool live = ReferenceEquals(l, layer);
            var mat = live ? material : material.DeepClone();
            var keep = !live && MaterialSignature(l.Material) == MaterialSignature(mat)
                ? LayerMsaValues(m, m.Layers.Concat(m.BacksideLayers).ToList().IndexOf(l))
                : null;
            l.Material = mat;
            if (name != null) l.Name = name;
            if (l.MissingMaterial != null)
            {
                l.MissingMaterial = null;
                l.LayerColor = LayerFactory.DefaultColor(l);
            }
            // An interfacial material mixes this layer's neighbors (and a neighbor that was one no longer is).
            LayerFactory.ApplyInterfacialThicknessLimit(l);
            m.AnchorInterfacialToNeighbors();
            if (keep != null) ApplyMSAValues(m, keep);
        });
    }

    /// <summary>
    /// After a structure change made on the live model (a layer added, removed or moved, the substrate or roughness
    /// changed; <paramref name="before"/> taken just before it): in multi-sample mode every other sample whose stack
    /// matched takes the same change, its OWN layers moved with the live ones, so each keeps its own per-sample values
    /// and couplings (a new layer is a copy of the live one, a removed one goes). Couplings then follow their layers,
    /// within each model and between the samples. A sample whose stack already differed is rebuilt at the next
    /// structure check.
    /// </summary>
    public void FollowStructureInEverySample(StackCouplings.Before before)
    {
        var live = Model;
        var samples = Store.Samples;
        int active = Store.ActiveSampleIndex;
        if (live == null || before == null) return;
        if (samples.Count < 2 || active < 0 || active >= samples.Count || !ReferenceEquals(samples[active].Model, live))
        {
            StackCouplings.Follow(before, live);
            return;
        }

        var after = live.Layers.Concat(live.BacksideLayers).ToList();
        int front = live.Layers.Count;
        var models = samples.Select(s => s.Model).ToList();
        var befores = new StackCouplings.Before[models.Count];
        befores[active] = before;
        for (int i = 0; i < models.Count; i++)
        {
            var m = models[i];
            if (i == active || m == null || IsSharedModel(models, i, live)
                || m.Layers.Count != before.FrontCount || m.Layers.Count + m.BacksideLayers.Count != before.Layers.Count)
                continue;

            befores[i] = StackCouplings.Capture(m);
            var old = befores[i].Layers;
            var mine = after.Select(l =>
            {
                int k = before.Layers.IndexOf(l);
                return k >= 0 ? old[k] : l.DeepClone();
            }).ToList();
            for (int k = 0; k < mine.Count; k++)
            {
                if (mine[k].IsSubstrate == after[k].IsSubstrate) continue;
                // A film dropped below the substrate became the substrate (and the old one a film): the same reset.
                mine[k].IsSubstrate = after[k].IsSubstrate;
                if (mine[k].Thickness is { } t && after[k].Thickness is { } a)
                {
                    t.Value = a.Value;
                    t.Fit = a.Fit;
                }
            }

            m.Layers.Clear();
            m.Layers.AddRange(mine.Take(front));
            m.BacksideLayers.Clear();
            m.BacksideLayers.AddRange(mine.Skip(front));
            m.RoughnessEnabled = live.RoughnessEnabled;
            m.IncludeBacksideReflection = live.IncludeBacksideReflection;
        }

        StackCouplings.FollowSamples(befores, models);
        for (int i = 0; i < models.Count; i++)
            if (i != active && befores[i] != null) LayerFactory.RecalculateLayerIndices(models[i]);
    }

    /// <summary>
    /// Makes a structure change on the live model and, in multi-sample mode, the same change on every other sample's
    /// model whose stack matches (each in place, so it keeps its own per-sample values; one with another stack is rebuilt
    /// at the next structure check). Couplings follow the layers the change moved, within each model and between the
    /// samples. False (the others untouched) when the change could not be made on the live model.
    /// </summary>
    private bool ChangeEverySample(Func<ModelObject, bool> change)
    {
        var live = Model;
        var samples = Store.Samples;
        int active = Store.ActiveSampleIndex;
        if (samples.Count < 2 || active < 0 || active >= samples.Count || !ReferenceEquals(samples[active].Model, live))
        {
            var b = StackCouplings.Capture(live);
            bool done = change(live);
            StackCouplings.Follow(b, live);
            LayerFactory.RecalculateLayerIndices(live);
            return done;
        }

        var models = samples.Select(s => s.Model).ToList();
        var befores = models.Select((m, i) => i == active
            || m != null && !IsSharedModel(models, i, live)
               && m.Layers.Count == live.Layers.Count && m.BacksideLayers.Count == live.BacksideLayers.Count
            ? StackCouplings.Capture(m) : null).ToArray();

        bool ok = change(live);
        for (int i = 0; i < models.Count; i++)
        {
            if (i == active || befores[i] == null) continue;
            if (ok) change(models[i]);
            else befores[i] = null;
        }

        StackCouplings.FollowSamples(befores, models);
        for (int i = 0; i < models.Count; i++)
            if (befores[i] != null) LayerFactory.RecalculateLayerIndices(models[i]);
        return ok;
    }

    /// <summary>Sample <paramref name="i"/>'s model is the live model or an earlier sample's (one object, changed once).</summary>
    private static bool IsSharedModel(List<ModelObject> models, int i, ModelObject live) =>
        ReferenceEquals(models[i], live) || models.Take(i).Any(o => ReferenceEquals(o, models[i]));

    /// <summary>A layer mirroring another sample's layer: a per-sample choice that report actions leave alone.</summary>
    private static bool MirrorsOtherSample(ModelObject m, int layerIndex) =>
        layerIndex >= 0 && layerIndex < m.Layers.Count && m.Layers[layerIndex].Material is CoupledModel { TargetSampleIndex: >= 0 };

    /// <summary>Switches oscillator <paramref name="osc"/> of layer <paramref name="layer"/> on or off (in every sample's
    /// model). A switched-off oscillator adds nothing to the dispersion and its parameters are not fit.</summary>
    public void SetOscillatorEnabled(int layer, int osc, bool enabled)
    {
        bool changed = false;
        foreach (var m in ModelsForStructureEdit())
        {
            if (layer < 0 || layer >= m.Layers.Count || OscillatorHostOf(m.Layers[layer].Material) is not { } g
                || osc < 0 || osc >= g.Params.Oscillators.Count) continue;
            changed |= g.Params.Oscillators[osc].Enabled != enabled;
            g.Params.Oscillators[osc].Enabled = enabled;
        }

        if (!changed) return;
        _pendingUndoLabel = enabled ? "switch oscillator on" : "switch oscillator off";
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The oscillator model of a layer's material: the material itself, or a graded layer's host material.</summary>
    public static OscillatorModel OscillatorHostOf(IMaterialModel material) =>
        material is GradedModel graded ? graded.Inner as OscillatorModel : material as OscillatorModel;

    /// <summary>A new oscillator of <paramref name="kind"/>, switched on, at 3 eV (the Edit dispersion window's defaults).</summary>
    public static OscillatorBase NewOscillator(OscillatorType kind) => kind switch
    {
        OscillatorType.TaucLorentz => new TaucLorentzOscillator(amp: 20, br: 0.3, en: 3.0, eg: 1.5, enabled: true),
        OscillatorType.Lorentz => new LorentzOscillator(amp: 1.0, br: 0.3, en: 3.0, enabled: true),
        OscillatorType.Drude => new DrudeOscillator(ep: 9.0, br: 0.1, enabled: true),
        _ => new GaussianOscillator(amp: 1, br: 0.3, en: 3.0, enabled: true),
    };

    /// <summary>Adds a new oscillator of <paramref name="kind"/> at the end of layer <paramref name="layer"/>'s list (in
    /// every sample's model, each its own instance, so the oscillators stay at the same positions).</summary>
    public void AddOscillator(int layer, OscillatorType kind)
    {
        bool added = false;
        foreach (var m in ModelsForStructureEdit())
        {
            if (layer < 0 || layer >= m.Layers.Count || OscillatorHostOf(m.Layers[layer].Material) is not { } g) continue;
            g.Params.Oscillators.Add(NewOscillator(kind));
            added = true;
        }

        if (!added) return;
        _pendingUndoLabel = "add oscillator";
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Deletes oscillator <paramref name="osc"/> of layer <paramref name="layer"/> (at the same position in every sample's
    /// model, so per-sample values stay with their oscillators). Parameter couplings to the deleted oscillator detach
    /// (keeping their current values); couplings to the oscillators after it follow their renumbering.
    /// </summary>
    public void DeleteOscillator(int layer, int osc)
    {
        var models = ModelsForStructureEdit();
        bool deleted = false;
        foreach (var m in models)
        {
            if (layer < 0 || layer >= m.Layers.Count || OscillatorHostOf(m.Layers[layer].Material) is not { } g
                || osc < 0 || osc >= g.Params.Oscillators.Count) continue;
            g.Params.Oscillators.RemoveAt(osc);
            deleted = true;
        }

        if (!deleted) return;

        // Keys of a top-level oscillator model: "{param}.Osc{o}.Layer{l}", optionally "@S{i}."-prefixed (cross-sample).
        var key = new System.Text.RegularExpressions.Regex(@"^(?<head>(@S\d+\.)?[^.]+\.Osc)(?<o>\d+)\.Layer(?<l>\d+)$");
        foreach (var m in models)
        {
            foreach (var fp in Optimize.CollectAllParamsForModel(m).Values)
            {
                var p = fp.Ref;
                if (string.IsNullOrEmpty(p.CoupledTo)) continue;
                var k = key.Match(p.CoupledTo);
                if (!k.Success || int.Parse(k.Groups["l"].Value) != layer) continue;
                int o = int.Parse(k.Groups["o"].Value);
                if (o == osc)
                {
                    p.CoupledTo = null;   // master gone: detach, keep the current value
                    p.CouplingExpression = null;
                }
                else if (o > osc)
                {
                    p.CoupledTo = $"{k.Groups["head"].Value}{o - 1}.Layer{layer}";
                }
            }
        }

        _pendingUndoLabel = "delete oscillator";
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Ensures every sample's model shares the active model's structure. A missing sibling model, or one with another
    /// stack (kind of model, layer count, layer material kinds or oscillator count — a new model put on the active
    /// sample), is rebuilt as a deep clone of the active model, keeping its own per-sample (IsMSA) values by key. Edits
    /// reach every sample's model when they are made (<see cref="EditLayerInEverySample(LayerModel, Action{ModelObject, LayerModel})"/>,
    /// <see cref="FollowStructureInEverySample"/>), so beyond that this is a logged safety net: a layer whose material
    /// is made up differently (<see cref="MaterialSignature"/>) takes a copy of the active layer's material, keeping that
    /// layer's own per-sample values — never a rebuild of the whole model. This is the MSA contract: one model structure
    /// for all datasets, only individual parameters vary.
    /// </summary>
    public void EnsureSharedStructureAcrossSamples()
    {
        if (Store.Count < 2 || Model == null) return;

        var active = Model;
        var own = active.Layers.Concat(active.BacksideLayers).ToList();
        foreach (var sample in Store.Samples)
        {
            if (ReferenceEquals(sample.Model, active)) continue;

            if (IsStructurallyStale(sample.Model, active))
            {
                var saved = sample.Model != null ? CaptureMSAValues(sample.Model) : new Dictionary<string, (double, bool)>();
                var clone = ModelClone.DeepClone(active);
                ApplyMSAValues(clone, saved);
                sample.Model = clone;
                continue;
            }

            // Same stack: keep layer names aligned with the active model — except where either side is a cross-sample
            // coupled layer (a per-sample override with its own name and material).
            var theirs = sample.Model.Layers.Concat(sample.Model.BacksideLayers).ToList();
            for (int li = 0; li < own.Count && li < theirs.Count; li++)
            {
                if (own[li].Material is CoupledModel { TargetSampleIndex: >= 0 }
                    || theirs[li].Material is CoupledModel { TargetSampleIndex: >= 0 })
                    continue;
                theirs[li].Name = own[li].Name;

                string want = MaterialSignature(own[li].Material), have = MaterialSignature(theirs[li].Material);
                if (want == have) continue;
                var keep = LayerMsaValues(sample.Model, li);
                theirs[li].Material = own[li].Material.DeepClone();
                ApplyMSAValues(sample.Model, keep);
                AppLog.Warn($"Multi-sample: {sample.Label}'s {LayerFactory.DisplayLabel(active, li)} was {have}; " +
                            $"it now has the active sample's material ({want}).");
            }
        }
    }

    /// <summary>
    /// What a material is made of, for the multi-sample structure check: its kind and, inside it, everything that is
    /// structure rather than a fitted value — the oscillator types, the table, the EMA method and constituents, the grade
    /// type and profile, the B-spline nodes and Kramers-Kronig, the uniaxial mode.
    /// </summary>
    private static string MaterialSignature(IMaterialModel mat) => mat switch
    {
        null => "none",
        OscillatorModel o => $"Oscillator({string.Join(",", o.Params.Oscillators.Select(x => x.GetType().Name))})",
        GradedModel g => $"Graded({g.Type},{g.Profile},{MaterialSignature(g.Inner)})",
        EMAModel e => $"EMA({e.Method},{(e.IsRoughness ? "roughness" : e.IsInterfacialLayer ? "interfacial" : "film")}:" + string.Join(",",
            (e.Params?.Constituents ?? new List<EMAConstituent>()).Select(c => c == null ? "none" : c.IsVoid ? "void"
                : c.Material == null && c.CoupledLayerIndex >= 0 ? $"layer {c.CoupledLayerIndex}" : MaterialSignature(c.Material))) + ")",
        UniaxialModel { Biaxial: true } u => u.DifferenceMode
            ? $"Biaxial(difference,{MaterialSignature(u.MaterialXY)})"
            : $"Biaxial({MaterialSignature(u.MaterialXY)},{MaterialSignature(u.MaterialY ?? u.MaterialXY)},{MaterialSignature(u.MaterialZ)})",
        UniaxialModel u => u.DifferenceMode
            ? $"Uniaxial(difference,{MaterialSignature(u.MaterialXY)})"
            : $"Uniaxial({MaterialSignature(u.MaterialXY)},{MaterialSignature(u.MaterialZ)})",
        BSplineModel b => $"B-spline({b.Params.Eps2Nodes.Count}," + (b.Params.KkConsistent ? "KK" : $"{b.Params.Eps1Nodes.Count}") + ")",
        TabulatedModel { Params: { } tp } => $"Table({tp.Wavelengths?.Count ?? 0},{TableHash(tp)})",
        CoupledModel c => $"Coupled({c.TargetSampleIndex},{c.TargetLayerIndex})",
        _ => mat.GetType().Name,
    };

    private static int TableHash(TabulatedParameters t)
    {
        var h = new HashCode();
        foreach (var list in new[] { t.Wavelengths, t.N, t.K })
            foreach (var v in list ?? new List<double>()) h.Add(v);
        return h.ToHashCode();
    }

    /// <summary>The per-sample (IsMSA) values of one layer's parameters (by combined index: front stack, then backside), by key.</summary>
    private static Dictionary<string, (double Value, bool Fit)> LayerMsaValues(ModelObject model, int combinedIndex)
    {
        var dict = new Dictionary<string, (double, bool)>();
        if (model == null || combinedIndex < 0) return dict;
        foreach (var kv in Optimize.CollectAllParamsForModel(model))
            if (kv.Value.LayerIndex == combinedIndex && kv.Value.Ref.IsMSA)
                dict[kv.Key] = (kv.Value.Ref.Value, kv.Value.Ref.Fit);
        return dict;
    }

    /// <summary>
    /// Widens each parameter's [Min,Max] so it includes the parameter's current value. The optimizer
    /// clamps values to bounds, so a manually-entered value outside the default bounds (e.g. a
    /// Cauchy B set negative) would otherwise be snapped to a bound and degrade a good starting fit.
    /// </summary>
    private static void EnsureBoundsIncludeValues(ModelObject model)
    {
        if (model == null) return;
        foreach (var fp in Optimize.CollectAllParamsForModel(model).Values)
            IncludeValueInBounds(fp.Ref);
    }

    /// <summary><see cref="EnsureBoundsIncludeValues"/> for one parameter.</summary>
    private static void IncludeValueInBounds(Parameter p)
    {
        // A grid-searched parameter (positive St Incr) keeps the EXACT window the user typed:
        // deliberately excluding the current value is the point of a search window ("look over
        // THERE"), and the search supplies the starting value from the grid anyway — so the
        // don't-clamp-the-start rationale below doesn't apply. Widening here silently rewrote
        // the user's Max and ballooned the searched range.
        if (p.Fit && p.Increment > 0) return;

        double v = p.Value;
        if (!double.IsFinite(v)) return;
        double margin = Math.Max(1e-6, Math.Abs(v) * 0.5);
        if (v < p.Min) p.Min = v - margin;
        if (v > p.Max) p.Max = v + margin;
    }

    /// <summary>The sibling model needs a rebuild from the active one: missing, another kind of model, another layer count,
    /// or a layer of another material kind or oscillator count (a new model, or a change made on the active model alone).
    /// Finer differences inside a layer are the per-layer check in <see cref="EnsureSharedStructureAcrossSamples"/>.</summary>
    private static bool IsStructurallyStale(ModelObject target, ModelObject reference)
    {
        if (target == null) return true;
        if (reference == null) return false;
        if ((target.Element == null) != (reference.Element == null)) return true;   // a retarder / polarizer model or a layer one
        if (target.Element != null && (target.Element.Kind != reference.Element.Kind || target.Element.Concept != reference.Element.Concept))
            return true;
        if (target.Layers.Count != reference.Layers.Count) return true;
        if ((target.BacksideLayers?.Count ?? 0) != (reference.BacksideLayers?.Count ?? 0)) return true;
        for (int i = 0; i < reference.Layers.Count; i++)
        {
            var rt = reference.Layers[i].Material;
            var tt = target.Layers[i].Material;

            // A CROSS-SAMPLE coupled layer is a deliberate per-sample material override (it mirrors
            // another sample's layer): its type differing from the reference model is expected and must
            // not mark the model stale — a rebuild would silently destroy the coupling (or copy it onto
            // samples that never asked for it).
            if (rt is CoupledModel { TargetSampleIndex: >= 0 } || tt is CoupledModel { TargetSampleIndex: >= 0 })
                continue;

            if (tt?.GetType() != rt?.GetType())
                return true;

            // Oscillator oscillator count must match too (the Gaussian-basis build adds oscillators
            // incrementally; siblings must pick up each new one for the joint MSA fit).
            if (rt is OscillatorModel rg && tt is OscillatorModel tg
                && rg.Params.Oscillators.Count != tg.Params.Oscillators.Count)
                return true;
        }

        return false;
    }

    private static Dictionary<string, (double Value, bool Fit)> CaptureMSAValues(ModelObject model)
    {
        var dict = new Dictionary<string, (double, bool)>();
        if (model == null) return dict;
        foreach (var kv in Optimize.CollectAllParamsForModel(model))
        {
            if (kv.Value.Ref.IsMSA)
                dict[kv.Key] = (kv.Value.Ref.Value, kv.Value.Ref.Fit);
        }

        return dict;
    }

    private static void ApplyMSAValues(ModelObject model, Dictionary<string, (double Value, bool Fit)> values)
    {
        if (model == null || values == null || values.Count == 0) return;
        var all = Optimize.CollectAllParamsForModel(model);
        foreach (var kv in values)
        {
            if (all.TryGetValue(kv.Key, out var fp))
            {
                fp.Ref.IsMSA = true;
                fp.Ref.SetValueSilently(kv.Value.Value);
                fp.Ref.Fit = kv.Value.Fit;
            }
        }
    }

    /// <summary>
    /// Pushes the active model's parameter state to every sibling sample:
    /// - The MSA designation ("red") and bounds are always consistent across samples.
    /// - SHARED (non-MSA) parameters sync their value AND Fit flag: a shared parameter is ONE fit
    ///   variable across all datasets, so a per-sample Fit choice would be meaningless.
    /// - MSA parameters keep BOTH their value AND their Fit flag per sample, so the user can fit a
    ///   parameter on one sample while holding it fixed on another. The Fit flag is seeded from the
    ///   active model only at the moment the MSA designation FIRST propagates to a sibling — so a
    ///   newly MSA'd parameter joins the fit on every sample by default instead of being silently
    ///   excluded (e.g. an appended transmittance whose thickness was never fit). After that seeding,
    ///   each sample's own on/off choice sticks across syncs, sample switches, and fits.
    /// </summary>
    public void SyncSharedParametersToAllSamples()
    {
        if (Store.Count < 2 || Model == null) return;

        var sourceAll = Optimize.CollectAllParamsForModel(Model);
        foreach (var sample in Store.Samples)
        {
            if (sample.Model == null || ReferenceEquals(sample.Model, Model)) continue;

            // Model-level toggles describe the measurement/physics setup and are SHARED across
            // samples. Without this, flipping e.g. backside reflection only touched the ACTIVE
            // sample's model — sibling samples (and any fit/overlay built from them) silently kept
            // the old setting. Copy the flags BEFORE collecting parameters: BacksidePercent /
            // NonUniformityPercent only enter the collection when their feature flag is on.
            sample.Model.IncludeBacksideReflection = Model.IncludeBacksideReflection;
            sample.Model.TransmissionEllipsometry = Model.TransmissionEllipsometry;
            sample.Model.RoughnessStealingEnabled = Model.RoughnessStealingEnabled;
            sample.Model.ThicknessNonUniformityEnabled = Model.ThicknessNonUniformityEnabled;
            sample.Model.AngleSpreadEnabled = Model.AngleSpreadEnabled;
            sample.Model.DeltaOffsetEnabled = Model.DeltaOffsetEnabled;
            sample.Model.IncludeDepolarization = Model.IncludeDepolarization;
            sample.Model.LedCorrectionEnabled = Model.LedCorrectionEnabled;
            sample.Model.MuellerModeling = Model.MuellerModeling;
            // the wavelengths the wavelength shift applies to (its value and Fit flag follow with the parameters below)
            sample.Model.WavelengthShiftWavelengths = new List<double>(Model.WavelengthShiftWavelengths ?? new List<double>());

            // Which oscillators are switched on is part of the shared dispersion model (also inside a grade, an EMA
            // constituent or a uniaxial arm).
            for (int li = 0; li < Model.Layers.Count && li < sample.Model.Layers.Count; li++)
            {
                var srcOscs = EnumerateMaterialsDeep(Model.Layers[li].Material).OfType<OscillatorModel>().ToList();
                var dstOscs = EnumerateMaterialsDeep(sample.Model.Layers[li].Material).OfType<OscillatorModel>().ToList();
                if (srcOscs.Count != dstOscs.Count) continue;
                for (int k = 0; k < srcOscs.Count; k++)
                    if (srcOscs[k].Params.Oscillators.Count == dstOscs[k].Params.Oscillators.Count)
                        for (int o = 0; o < srcOscs[k].Params.Oscillators.Count; o++)
                            dstOscs[k].Params.Oscillators[o].Enabled = srcOscs[k].Params.Oscillators[o].Enabled;
            }

            var targetAll = Optimize.CollectAllParamsForModel(sample.Model);
            foreach (var kv in sourceAll)
            {
                var src = kv.Value.Ref;
                if (!targetAll.TryGetValue(kv.Key, out var dst)) continue;

                // CROSS-SAMPLE ("@S…") couplings are inherently PER-SAMPLE, and they exempt a parameter
                // from designation sync ENTIRELY, in both directions:
                //  • src cross-coupled (the ACTIVE sample's copy is derived): its Fit=false/IsMSA=false
                //    merely reflect being derived — pushing them would strip the MASTER sample's Fit/MSA
                //    (and clobber its value), knocking the master out of every coupling picker.
                //  • dst cross-coupled: the sibling's value/flags are governed by its own coupling.
                bool srcCross = src.CoupledTo?.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal) == true;
                bool dstCross = dst.Ref.CoupledTo?.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal) == true;
                if (srcCross || dstCross) continue;

                // MSA designation, WITHIN-MODEL coupling designation, and bounds stay consistent across
                // all samples (within-model couplings resolve inside each sample's own model, so
                // per-sample master values work).
                bool msaDesignationChanged = dst.Ref.IsMSA != src.IsMSA;
                dst.Ref.IsMSA = src.IsMSA;
                dst.Ref.CoupledTo = src.CoupledTo;
                dst.Ref.CouplingExpression = src.CouplingExpression;
                dst.Ref.Min = src.Min;
                dst.Ref.Max = src.Max;
                dst.Ref.Adjustment = src.Adjustment;   // how the parameter is nudged: the same in every sample

                if (!src.IsMSA)
                {
                    // Shared parameter: one value, one Fit decision, one grid-search step (the joint fit takes a
                    // shared parameter's step from the first sample, which need not be the active one).
                    dst.Ref.Fit = src.Fit;
                    dst.Ref.Increment = src.Increment;
                    dst.Ref.SetValueSilently(src.Value);
                }
                else
                {
                    // The MSA designation just reached this sample: seed its Fit from the active model
                    // so the parameter joins the fit by default; per-sample toggles stick afterwards.
                    if (msaDesignationChanged) dst.Ref.Fit = src.Fit;
                    // The active sample's bounds must not clamp this sample's own value onto their edge in the fit.
                    IncludeValueInBounds(dst.Ref);
                }
            }
        }

        // Resolve cross-sample couplings now that shared values are pushed, so the UI and the next
        // generate see every coupled parameter at its derived value, and every cross-sample coupled
        // LAYER is bound to its target sample's model. (Within-model couplings resolve inside each
        // forward evaluation; this is the session-level pass for "@S…" refs.)
        var sampleModels = Store.Samples.Select(s => s.Model).ToList();
        Optimize.BindCrossSampleLayerCouplings(sampleModels);
        Optimize.ApplyCouplingsAcrossSamples(sampleModels);
    }

    // ---- Generate (forward model) ---------------------------------------

    private int _generateSeq;

    public async Task GenerateAsync(bool recordUndo = true)
    {
        // Parameter edits regenerate (debounced) without raising ModelChanged — this is their
        // undo hook. Diff-based and coalesced, so repeated generates cost one comparison. Dynamic
        // time-slice scrubbing passes recordUndo:false so walking the slider doesn't flood undo.
        if (recordUndo) RecordUndoPoint();

        if (IsSystemMode)
        {
            GenerateSystem();
            return;
        }

        // A Mueller element model (retarder, polarizer) is compared with the Mueller measurement, not N, C, S: a layer model's
        // curves leave the graphs (and a layer generate still running mustn't publish).
        if (IsElementMode)
        {
            ++_generateSeq;
            ClearGeneratedCurves();
            ComputeOpticalProperties();
            GenerateElement();
            return;
        }

        // Sequence token: an older in-flight generate (e.g. the debounced generate of an edit
        // that has since been UNDONE) must not publish results computed from the superseded
        // model AFTER the newest generate published — only the latest call may publish.
        int seq = ++_generateSeq;

        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0)
        {
            ClearGeneratedCurves();
            // Still refresh optical properties so the n/k plot shows the model even without data.
            ComputeOpticalProperties();
            GeneratedChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            if (UseMsaPath)
            {
                // Keep every sample's model structurally aligned with the active model and sync
                // shared parameter values before generating.
                EnsureSharedStructureAcrossSamples();
                SyncSharedParametersToAllSamples();

                var selected = Store.GetSelectedSamples();
                var generated = await Task.Run(() =>
                {
                    var genE = new List<EllipsometryData>();
                    var genR = new List<IntensityData>();
                    var genS = new List<EllipsometryData>();
                    foreach (var s in selected)
                    {
                        var m = s.Model;
                        if (m == null || m.Layers.Count == 0) { genE.Add(null); genR.Add(null); genS.Add(null); continue; }

                        // Smooth Plot: dense-grid model curve for ellipsometry samples (parallel list).
                        genS.Add(SmoothPlotEnabled && s.DataType == SampleDataType.Ellipsometry && s.Data != null
                            ? ComputeSmoothGenerated(s.Data, m)
                            : null);

                        if (s.DataType == SampleDataType.Ellipsometry && s.Data != null)
                        {
                            var opt = new Optimize(s.Data, m, maxIter: 1);
                            genE.Add(BuildGenerated(s.Data, opt.ComputeModel(), m));
                            genR.Add(null);
                        }
                        else if (s.DataType == SampleDataType.Reflection && s.Intensity != null)
                        {
                            var d = s.Intensity;
                            var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
                            genE.Add(null);
                            if (d.IsPolarized)
                            {
                                var calcPol = Optimize.ComputePolarizedReflectance(m, d.Wavelengths, angles, m.LedCorrectionEnabled, d.LedLineshapes);
                                genR.Add(BuildGeneratedPolarizedIntensity(d, calcPol));
                            }
                            else
                            {
                                var calc = Optimize.ComputeReflectance(m, d.Wavelengths, angles, m.LedCorrectionEnabled, d.LedLineshapes);
                                genR.Add(BuildGeneratedIntensity(d, calc));
                            }
                        }
                        else if (s.DataType == SampleDataType.Transmission && s.Intensity != null)
                        {
                            // Always generate the model transmittance for display (comparison overlay),
                            // independent of whether it is enabled in the fit.
                            var d = s.Intensity;
                            var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
                            genE.Add(null);
                            if (d.IsPolarized)
                            {
                                var calcPol = Optimize.ComputePolarizedTransmittance(m, d.Wavelengths, angles);
                                genR.Add(BuildGeneratedPolarizedIntensity(d, calcPol));
                            }
                            else
                            {
                                var calc = Optimize.ComputeTransmittance(m, d.Wavelengths, angles);
                                genR.Add(BuildGeneratedIntensity(d, calc));
                            }
                        }
                        else
                        {
                            genE.Add(null);
                            genR.Add(null);
                        }
                    }

                    return (genE, genR, genS);
                });

                if (seq != _generateSeq) return;   // superseded while computing — don't publish
                PerSampleGenerated.Clear();
                PerSampleGenerated.AddRange(generated.genE);
                PerSampleGeneratedIntensity.Clear();
                PerSampleGeneratedIntensity.AddRange(generated.genR);
                PerSampleSmoothGenerated.Clear();
                PerSampleSmoothGenerated.AddRange(generated.genS);
                GeneratedData = generated.genE.FirstOrDefault(x => x != null);
                SmoothGeneratedData = generated.genS.FirstOrDefault(x => x != null);
            }
            else
            {
                var measured = MeasuredData;
                var model = Model;
                bool smooth = SmoothPlotEnabled;
                var (gen, genSmooth) = await Task.Run(() =>
                {
                    var opt = new Optimize(measured, model, maxIter: 1);
                    var g = BuildGenerated(measured, opt.ComputeModel(), model);
                    var sG = smooth ? ComputeSmoothGenerated(measured, model) : null;
                    return (g, sG);
                });
                if (seq != _generateSeq) return;   // superseded while computing — don't publish
                GeneratedData = gen;
                SmoothGeneratedData = genSmooth;
                PerSampleGenerated.Clear();
                PerSampleGeneratedIntensity.Clear();
                PerSampleSmoothGenerated.Clear();
            }
        }
        catch
        {
            if (seq != _generateSeq) return;   // superseded: a newer generate's curves stay
            ClearGeneratedCurves();
        }

        ComputeOpticalProperties();
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// "Smooth Plot" model curve: computes the model over a DENSE wavelength grid spanning the measured
    /// range, so the spectral view can draw the model as a smooth spectroscopic curve through the
    /// multi-wavelength measured points (which draw as dots). When the sample carries LED lineshapes
    /// (and the model's LED correction is on), the dense grid gets INTERPOLATED lineshapes — width/tail
    /// parameters interpolated between the real LEDs, peak at each dense wavelength — so the curve shows
    /// the band-averaged response a continuum of such LEDs would measure and passes exactly through the
    /// LED-averaged values at the real LED wavelengths (the measured dots sit ON the curve; comparing
    /// band-averaged data to the monochromatic model would show a spurious gap wherever the spectrum is
    /// strongly curved, e.g. bare Si in the UV). Without lineshapes it shows the monochromatic model.
    /// </summary>
    internal static EllipsometryData ComputeSmoothGenerated(EllipsometryData meas, ModelObject m)
    {
        try
        {
            if (meas?.Wavelengths is not { Length: > 1 } || m == null || m.Layers.Count == 0) return null;

            double lo = meas.Wavelengths.Min(), hi = meas.Wavelengths.Max();
            int n = (int)Math.Floor((hi - lo) / SmoothGridStepNm) + 1;
            if (n < 2) return null;
            var wls = new double[n];
            for (int i = 0; i < n; i++) wls[i] = lo + i * SmoothGridStepNm;

            var angles = meas.SelectedAngles.Count > 0 ? meas.SelectedAngles : meas.AnglesOfIncidence;
            var data = new EllipsometryData
            {
                Wavelengths = wls,
                AnglesOfIncidence = new List<double>(angles),
                SelectedAngles = new List<double>(angles),
            };

            if (m.LedCorrectionEnabled && meas.LedLineshapes is { Count: > 0 } srcLs
                && srcLs.Count == meas.Wavelengths.Length)
                data.LedLineshapes = wls.Select(wl => LedLineshape.Interpolate(meas.Wavelengths, srcLs, wl)).ToList();

            data.ZoneAveraged = meas.ZoneAveraged;
            // The model's wavelength shift: the curve has it when every measured wavelength does (it is then the model
            // at wavelength + shift); between chosen wavelengths there is no LED to shift, and the curve stays without it.
            var calc = new Optimize(data, m, maxIter: 1, wavelengthShift: m.WavelengthShiftIsForAll(meas.Wavelengths.Length)).ComputeModel();
            var elements = Optimize.MuellerElements(calc);   // the 4×4 model's whole matrix, when it ran
            foreach (var angle in data.AnglesOfIncidence)
            {
                if (!calc.TryGetValue(angle, out var md)) continue;
                data.Psi.Add(md.psi);
                data.Delta.Add(md.delta);
                data.N.Add(md.Nmod);
                data.C.Add(md.Cmod);
                data.S.Add(md.Smod);
                data.Depolarization.Add(md.Dmod);
                if (elements != null && elements.TryGetValue(angle, out var el)) (data.ModelMueller ??= new List<double[][]>()).Add(el);
            }

            return data.N.Count > 0 ? data : null;
        }
        catch
        {
            return null;   // the smooth overlay is a display nicety; never let it break Generate
        }
    }

    /// <summary>
    /// Grid step for the smooth model curve, whatever the layers: about a pixel across on the plot. It has to
    /// resolve the fringes, which come from the thickness, so a tabulated layer's spacing has no say in it (one
    /// coarse file, even a 2 nm native oxide, used to set the whole curve to 20 nm and cut the fringes to pieces).
    /// </summary>
    private const double SmoothGridStepNm = 1.0;

    private static IntensityData BuildGeneratedIntensity(IntensityData measured, Dictionary<double, double[]> calc)
    {
        var gen = new IntensityData
        {
            Kind = measured.Kind,
            Wavelengths = measured.Wavelengths,
            AnglesOfIncidence = new List<double>(measured.AnglesOfIncidence),
            SelectedAngles = new List<double>(measured.SelectedAngles),
        };

        foreach (var angle in measured.AnglesOfIncidence)
        {
            gen.Values.Add(calc.TryGetValue(angle, out var r) ? r : new double[measured.Wavelengths.Length]);
        }

        return gen;
    }

    private static EllipsometryData BuildGenerated(
        EllipsometryData measured,
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> modelData,
        ModelObject model = null)
    {
        var gen = new EllipsometryData
        {
            Wavelengths = measured.Wavelengths,
            AnglesOfIncidence = new List<double>(measured.AnglesOfIncidence),
            SelectedAngles = new List<double>(measured.SelectedAngles),
        };

        foreach (var angle in measured.AnglesOfIncidence)
        {
            if (modelData.TryGetValue(angle, out var md))
            {
                gen.Psi.Add(md.psi);
                gen.Delta.Add(md.delta);
                gen.N.Add(md.Nmod);
                gen.C.Add(md.Cmod);
                gen.S.Add(md.Smod);
                gen.Depolarization.Add(md.Dmod);
            }
            else
            {
                int len = measured.Wavelengths.Length;
                gen.Psi.Add(new double[len]);
                gen.Delta.Add(new double[len]);
                gen.N.Add(new double[len]);
                gen.C.Add(new double[len]);
                gen.S.Add(new double[len]);
                gen.Depolarization.Add(new double[len]);
            }
        }

        // the 4×4 model's whole matrix, when it ran (the Mueller views draw it)
        if (Optimize.MuellerElements(modelData) is { } elements)
            gen.ModelMueller = measured.AnglesOfIncidence.Select(a => elements.TryGetValue(a, out var el) ? el : null).ToList();

        // Model overlay for the bundled reflectance view channel (display only; T not modeled yet).
        if (model != null && model.Layers.Count > 0 && measured.Reflectance is { Wavelengths.Length: > 0 } refl)
        {
            var angles = refl.SelectedAngles.Count > 0 ? refl.SelectedAngles : refl.AnglesOfIncidence;
            var calc = Optimize.ComputeReflectance(model, refl.Wavelengths, angles, model.LedCorrectionEnabled, refl.LedLineshapes);
            gen.Reflectance = BuildGeneratedIntensity(refl, calc);
        }

        return gen;
    }

    // ---- One operation at a time on the live model --------------------

    /// <summary>The running fit, Auto MSA, extraction or map/dynamic fit (null = none). <see cref="_operationFlow"/> carries
    /// it through that operation's own calls and awaits, so a fit inside Auto MSA goes ahead while a click elsewhere is
    /// refused.</summary>
    private object _operation;
    private readonly AsyncLocal<object> _operationFlow = new();

    /// <summary>Stops the running operation early, as its own Cancel does (see <see cref="OperationScope.Cancellable"/>).</summary>
    private CancellationTokenSource _operationCancel;

    /// <summary>A fit, Auto MSA, an extraction or a map/dynamic fit is changing the live model, or data that arrived meanwhile
    /// waits for it to end (<see cref="DeferLoad"/>). Another one, a report Apply, an undo, a history reset or a model swap
    /// is refused until then (never run alongside it).</summary>
    public bool IsBusy => Volatile.Read(ref _operation) != null || _deferredLoads != null;

    /// <summary>Raised when <see cref="IsBusy"/> changes, on the thread that started or ended the operation (or loaded the
    /// data that waited for it).</summary>
    public event EventHandler BusyChanged;

    /// <summary>What a request refused while <see cref="IsBusy"/> tells the user.</summary>
    public const string BusyMessage = "Wait for the running fit to finish.";

    /// <summary>The caller may change the live model now: it is part of the running operation, or nothing runs and no data
    /// waits to load.</summary>
    private bool MayChangeModel => Volatile.Read(ref _operation) is { } op
        ? ReferenceEquals(_operationFlow.Value, op)
        : _deferredLoads == null;

    /// <summary>Starts an operation on the live model; dispose the result to end it. Null when another operation runs or
    /// data waits to load after one; inside the running one (a fit inside Auto MSA) a scope that ends nothing. Called from
    /// async methods only: their own calls and awaits see the mark, their callers never do.</summary>
    private OperationScope TryBeginOperation()
    {
        if (Volatile.Read(ref _operation) is { } running)
            return ReferenceEquals(_operationFlow.Value, running) ? new OperationScope(this, null) : null;
        if (_deferredLoads != null) return null;
        var token = new object();
        if (Interlocked.CompareExchange(ref _operation, token, null) != null) return null;
        _operationCancel = new CancellationTokenSource();
        _operationFlow.Value = token;
        BusyChanged?.Invoke(this, EventArgs.Empty);
        return new OperationScope(this, token);
    }

    /// <summary><see cref="TryBeginOperation"/>, or an <see cref="InvalidOperationException"/> with <see cref="BusyMessage"/>.</summary>
    private OperationScope BeginOperation() => TryBeginOperation() ?? throw new InvalidOperationException(BusyMessage);

    /// <summary>Ends the operation <c>token</c> started (a null token: a call inside it, which ends nothing).</summary>
    private sealed class OperationScope : IDisposable
    {
        private readonly AnalysisSession _session;
        private object _token;
        private CancellationTokenSource _linked;

        public OperationScope(AnalysisSession session, object token) => (_session, _token) = (session, token);

        /// <summary>This scope started the session's operation (false: a call inside the running one).</summary>
        public bool IsOuter => _token != null;

        /// <summary><paramref name="ct"/>, also cancelled when data arrives while the operation runs: the operation stops
        /// as its Cancel stops it, and the data loads when it has ended (<see cref="DeferLoad"/>).</summary>
        public CancellationToken Cancellable(CancellationToken ct)
        {
            if (_session._operationCancel is not { } stop) return ct;
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
            return _linked.Token;
        }

        public void Dispose()
        {
            _linked?.Dispose();
            _linked = null;
            var token = Interlocked.Exchange(ref _token, null);
            if (token == null || Interlocked.CompareExchange(ref _session._operation, null, token) != token) return;
            _session._operationFlow.Value = null;
            _session._operationCancel = null;
            if (_session._deferredLoads != null)
            {
                _session.ScheduleDeferredLoads();   // still busy until the data that waited is in
                return;
            }
            _session.BusyChanged?.Invoke(_session, EventArgs.Empty);
            _session.SignalIdle();
        }
    }

    // ---- Data that arrives while an operation runs ----------------------------

    /// <summary>The data loads that arrived while an operation ran, in order (null: none waits).</summary>
    private List<Action> _deferredLoads;
    private SynchronizationContext _deferredLoadsContext;

    /// <summary>The Mueller measurement current when the last load was queued (see <see cref="QueueLoad"/>).</summary>
    private MuellerData _muellerQueued;

    private TaskCompletionSource _idle;

    /// <summary>
    /// A data load that arrives while an operation runs (a measurement finishing, a file opened) would replace the data and
    /// the samples under it. The operation stops early instead, as its Cancel stops it, and <paramref name="load"/> is made
    /// once it has ended: in order with any other that waited, on the thread the first one came from. True when
    /// <paramref name="load"/> waits; false: make it now (nothing runs, or the running operation makes it itself).
    /// </summary>
    private bool DeferLoad(Action load)
    {
        if (MayChangeModel) return false;
        if (_deferredLoads == null)
        {
            _deferredLoads = new List<Action>();
            _deferredLoadsContext = SynchronizationContext.Current;
            _muellerQueued = CurrentMueller;
        }
        QueueLoad(load);
        _operationCancel?.Cancel();
        return true;
    }

    /// <summary>Queues <paramref name="load"/> behind the loads that wait. LoadMueller sets its matrix view itself once its
    /// own clear and load have been queued: a measurement that arrived that way is loaded again in its place, so the loads
    /// queued before it don't take it off the screen when they are made.</summary>
    private void QueueLoad(Action load)
    {
        if (CurrentMueller is { } arrived && !ReferenceEquals(arrived, _muellerQueued))
        {
            string label = LastFileName;
            _deferredLoads.Add(() => LoadMueller(arrived, label));
        }
        _muellerQueued = CurrentMueller;
        if (load != null) _deferredLoads.Add(load);
    }

    /// <summary>The operation has ended: the loads that waited for it are made, on their own thread.</summary>
    private void ScheduleDeferredLoads()
    {
        if (_deferredLoadsContext is { } context) context.Post(_ => MakeDeferredLoads(), null);
        else MakeDeferredLoads();
    }

    private void MakeDeferredLoads()
    {
        if (_deferredLoads == null) return;
        QueueLoad(null);   // a Mueller measurement that arrived after the last load was queued
        var loads = _deferredLoads;
        _deferredLoads = null;
        _deferredLoadsContext = null;
        _muellerQueued = null;
        foreach (var load in loads)
        {
            try { load(); }
            catch (Exception ex) { AppLog.Error("Data that waited for a running fit could not be loaded", ex); }
        }
        if (IsBusy) return;   // one of them waits again (an operation started meanwhile)
        BusyChanged?.Invoke(this, EventArgs.Empty);
        SignalIdle();
    }

    private Task IdleTask() => (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private void SignalIdle()
    {
        if (IsBusy || _idle is not { } idle) return;
        _idle = null;
        idle.TrySetResult();
    }

    /// <summary>Completes once the data that waits for a running operation to end is loaded (at once when none waits), so
    /// what reads the loaded data next sees it. It stops nothing (see <see cref="EndOperationAsync"/>).</summary>
    public Task WhenDataLoadedAsync() => _deferredLoads == null ? Task.CompletedTask : IdleTask();

    /// <summary>
    /// Stops the running operation early (as its Cancel does) and completes once it has ended and the data loads that
    /// waited for it are made; at once when nothing runs. Data opened by the user waits for it, so it loads as soon as the
    /// fit has stopped. Not for the operation's own calls (it would wait for itself).
    /// </summary>
    public Task EndOperationAsync()
    {
        if (!IsBusy) return Task.CompletedTask;
        _operationCancel?.Cancel();
        return IdleTask();
    }

    // ---- Fit ------------------------------------------------------------

    /// <summary>The running fit's Cancel (null: no fit runs that <see cref="CancelFit"/> stops).</summary>
    private CancellationTokenSource _fitCancel;

    /// <summary>A fit runs that <see cref="CancelFit"/> stops: one that is the session's own operation (the Fit button,
    /// Auto-Fit after a measurement, the report's Refit). Not a fit inside a longer operation (Auto MSA, an extraction:
    /// their own Cancel ends them) and not a System Model or element fit (they have their own).</summary>
    public bool CanCancelFit => _fitCancel != null;

    /// <summary>Raised when <see cref="CanCancelFit"/> changes, on the thread the fit's own steps run on.</summary>
    public event EventHandler CanCancelFitChanged;

    /// <summary>
    /// Cancels the running fit (nothing when <see cref="CanCancelFit"/> is false). The fit stops within about one model
    /// evaluation, also in the middle of a starting-value grid search; every value of every model in it goes back to what
    /// it was before the fit, no "After fit" state and no undo step are recorded, the last fit's results stay as they were,
    /// and <see cref="FitCancelled"/> is raised.
    /// </summary>
    public void CancelFit() => _fitCancel?.Cancel();

    /// <summary>Raised when a fit was cancelled (<see cref="CancelFit"/>), with its outcome: not succeeded,
    /// <see cref="FitOutcome.Cancelled"/>, and the RMSE of the model as it is: where the fit stopped
    /// (<see cref="FitOutcome.KeptProgress"/>) or, unchanged, as it was.</summary>
    public event EventHandler<FitOutcome> FitCancelled;

    /// <summary>What a cancelled fit's outcome says.</summary>
    public const string FitCancelledMessage = "Fit cancelled; the model is unchanged.";

    /// <summary>What a cancelled fit's outcome says when it had already improved the model.</summary>
    public const string FitStoppedMessage = "Fit stopped; the progress so far is kept (undo goes back).";

    /// <summary>Where a fit reports a starting-value grid search that takes longer than a moment ("Grid search for starting
    /// values: 682,300 of 1,950,952 (Thickness1 × dA1 × dB1)"), from its worker thread; null: nowhere. The app shows it as
    /// the fit status, so a long search reads as a search.</summary>
    public IProgress<string> FitProgress { get; set; }

    private void ReportSearch(IReadOnlyList<string> names, long done, long total) =>
        FitProgress?.Report($"Grid search for starting values: {done:N0} of {total:N0} ({string.Join(" × ", names.Select(CompactParameterName))})");

    /// <summary><see cref="CanCancelFit"/> for the fit that holds it; disposing ends it.</summary>
    private sealed class FitCancelScope : IDisposable
    {
        private readonly AnalysisSession _session;
        private readonly CancellationTokenSource _source = new();

        public FitCancelScope(AnalysisSession session)
        {
            _session = session;
            session._fitCancel = _source;
            session.CanCancelFitChanged?.Invoke(session, EventArgs.Empty);
        }

        public CancellationToken Token => _source.Token;

        public void Dispose()
        {
            if (!ReferenceEquals(_session._fitCancel, _source)) return;
            _session._fitCancel = null;   // not disposed: a Cancel that arrives now finds no fit, or a source nothing listens to
            _session.CanCancelFitChanged?.Invoke(_session, EventArgs.Empty);
        }
    }

    /// <param name="visibleMinWl">The fit window (nm); with none given, the analysis window (<see cref="VisibleRangeMin"/>,
    /// <see cref="VisibleRangeMax"/>), as the Fit button passes it.</param>
    /// <param name="ct">Checked between the passes: a fit stopped this way keeps the passes done. (The user's Cancel is
    /// <see cref="CancelFit"/>: it stops the fit at once and keeps nothing.)</param>
    public async Task<FitOutcome> FitAsync(double visibleMinWl = double.NaN, double visibleMaxWl = double.NaN,
        CancellationToken ct = default)
    {
        static FitOutcome NotFitted(string why) => new(false, double.NaN, Array.Empty<(string, double)>()) { Message = why };
        using var op = TryBeginOperation();
        if (op == null) return NotFitted(BusyMessage);   // another operation runs
        ct = op.Cancellable(ct);

        if (IsSystemMode) return await FitSystemAsync(fs1Sequence: false, ct);
        if (IsElementMode) return await FitElementAsync(ElementFitProgress, ct);

        if (MeasuredData == null && Store.Count == 0) return NotFitted("Open or measure data first.");
        if (Model == null || Model.Layers.Count == 0) return NotFitted("Build a model first: add a layer or open a model.");
        if (UseMsaPath && FitSampleSet().Count == 0)
            return NotFitted("Nothing to fit: only reflectance/transmittance data is loaded and the intensity fit is off.");

        // No window given (the report's Refit, Auto MSA): the analysis window and unticked LEDs, as the Fit button fits.
        if (!(double.IsFinite(visibleMinWl) && double.IsFinite(visibleMaxWl) && visibleMaxWl > visibleMinWl) && VisibleRangeSet)
            (visibleMinWl, visibleMaxWl) = (VisibleRangeMin, VisibleRangeMax);
        bool useRange = double.IsFinite(visibleMinWl) && double.IsFinite(visibleMaxWl) && visibleMaxWl > visibleMinWl;
        if (useRange)
            ApplyVisibleRange(visibleMinWl, visibleMaxWl);

        // Make sure each parameter's [Min,Max] includes its current value so the optimizer never
        // clamps a manually-entered starting value onto a bound (which would make the model worse).
        EnsureBoundsIncludeValues(Model);
        foreach (var s in Store.Samples) EnsureBoundsIncludeValues(s.Model);

        double mseBefore = ComputeCurrentMse(useRange);
        CaptureSnapshot("Before fit", mseBefore);

        // Every pass fits the same data and model: data loaded meanwhile (or a second sample appended) waits for the
        // next fit instead of switching the passes to another path halfway.
        bool msaPath = UseMsaPath;
        var data = MeasuredData;
        var model = Model;
        FitOutcome outcome = null;
        List<SampleEntry> fitSamples = null, storeSamples = null;
        OptimizeMSA lastMsa = null;
        if (msaPath)
        {
            // Align all sample models to the active structure and sync shared values first.
            EnsureSharedStructureAcrossSamples();
            SyncSharedParametersToAllSamples();

            // The fit includes every dataset marked for fitting (not just the viewed chips):
            // the model applies to all datasets, and per-sample (MSA) parameters vary.
            fitSamples = FitSampleSet(model);
            storeSamples = Store.Samples.ToList();

            foreach (var s in storeSamples)
                if (s.Model == null) s.Model = ModelClone.DeepClone(model);
        }

        // A single LM pass does not fully converge correlated parameters (thickness, roughness and
        // dispersion trade against each other, so LM must re-linearize from the new point to recover
        // the rest — the reason "press Fit repeatedly" used to beat one press). Repeat the pass until
        // the MSE settles; each pass restarts LM (fresh damping) from the previous solution.
        const int MaxPasses = 5;
        const double RelTol = 0.002;
        double prevMse = double.NaN;

        // The user's Cancel (CancelFit), for a fit that is the session's own operation. It stops the fit within about one
        // model evaluation, and every value of every model in the fit goes back to what it is here: after the samples were
        // aligned, before the first pass. (A fit inside a longer operation is stopped by that operation's ct, between the
        // passes, and keeps the passes done.)
        using var userCancel = op.IsOuter ? new FitCancelScope(this) : null;
        var cancel = userCancel?.Token ?? default;
        Dictionary<Parameter, double> valuesBefore = null;
        if (userCancel != null)
        {
            valuesBefore = new Dictionary<Parameter, double>(ReferenceEqualityComparer.Instance);
            foreach (var m in (storeSamples?.Select(s => s.Model) ?? Enumerable.Empty<ModelObject>()).Append(model))
            {
                if (m == null) continue;
                foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) valuesBefore[fp.Ref] = fp.Ref.Value;
            }
        }
        bool cancelled = false;

        try
        {
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                if (pass > 0 && ct.IsCancellationRequested) break;
                if (msaPath)
                {
                    var msa = JointFit(storeSamples, fitSamples, maxIter: 60, useRange: useRange);
                    msa.SearchReport = (done, total) => ReportSearch(msa.LastSearchedNames, done, total);
                    bool grid = pass == 0;   // grid search only on the first pass, as below
                    var result = await Task.Run(() => msa.RunFit(gridSearchStart: grid, ct: cancel));
                    outcome = new FitOutcome(true, result.Item2, result.Item1.Select(kv => (kv.Key, kv.Value)).ToList(),
                        msa.LastFitErrors, msa.LastPerSampleMse);
                    lastMsa = msa;
                }
                else
                {
                    // The angle of incidence is handled as angle = measured + AngleOffsetDeg in the forward
                    // model; the offset is an ordinary LM fit parameter (enabled via its Fit flag), so there
                    // is no separate absolute-angle search here.
                    var opt = new Optimize(data, model, maxIter: 100, useRangeFilter: useRange);
                    opt.SearchReport = (done, total) => ReportSearch(opt.LastSearchedNames, done, total);
                    // Grid search only on the FIRST pass; later passes LM-refine from it (no re-search).
                    var result = await Task.Run(() => opt.RunFit(gridSearchStart: pass == 0, ct: cancel));
                    outcome = new FitOutcome(true, result.Item2, result.Item1.Select(kv => (kv.Key, kv.Value)).ToList(), opt.LastFitErrors);
                }

                if (double.IsFinite(prevMse) && !(outcome.Mse < prevMse * (1 - RelTol))) break;
                prevMse = outcome.Mse;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            // A fit that can't run (a circular coupling, data the model can't be fitted to) says why; the model shows
            // where the fit left it, one undo away.
            AppLog.Error("Fit failed", ex);
            var failed = NotFitted($"Fit failed: {ex.Message}");
            CaptureSnapshot("After fit (failed)", ComputeCurrentMse(useRange));
            NotifyParameterValuesChanged();
            ModelChanged?.Invoke(this, EventArgs.Empty);
            await GenerateAsync();
            FitCompleted?.Invoke(this, failed);
            return failed;
        }

        // Cancelled (in a pass, between two, or as the last one ended). The models hold the best the fit had reached: the
        // passes done, and in the pass that was cancelled its last step that lowered the RMSE (Optimize.RunFit). When that
        // is better than where the fit started it stays, as a fit that was stopped: an "After fit (stopped)" state and one
        // undo step back to the start; the last finished fit's results and error bars stay as they were.
        if (cancelled || cancel.IsCancellationRequested)
        {
            double mseStopped = ComputeCurrentMse(useRange);
            if (double.IsFinite(mseStopped) && mseStopped < mseBefore)
            {
                CaptureSnapshot("After fit (stopped)", mseStopped);
                AppendStepLogRaw("Fit stopped", mseStopped, JsonConvert.SerializeObject(Model, ModelJsonSettings));
                var kept = new FitOutcome(false, mseStopped, Array.Empty<(string, double)>()) { Message = FitStoppedMessage, Cancelled = true, KeptProgress = true };
                NotifyParameterValuesChanged();
                ModelChanged?.Invoke(this, EventArgs.Empty);
                await GenerateAsync();
                FitCancelled?.Invoke(this, kept);
                return kept;
            }

            // Not better than the start (cancelled in the starting-value search, or before a first step): nothing is kept.
            // The values from before the first pass, no "After fit", no undo step (the next edit isn't the fit's).
            foreach (var kv in valuesBefore) kv.Key.SetValueSilently(kv.Value);
            _pendingUndoLabel = null;
            RelabelLatestSnapshot("Before fit", "Fit cancelled");   // the state the fit started from, which is the state now
            AppendStepLogRaw("Fit cancelled", mseBefore, JsonConvert.SerializeObject(Model, ModelJsonSettings));
            var stopped = new FitOutcome(false, mseBefore, Array.Empty<(string, double)>()) { Message = FitCancelledMessage, Cancelled = true };
            NotifyParameterValuesChanged();
            ModelChanged?.Invoke(this, EventArgs.Empty);
            await GenerateAsync();
            FitCancelled?.Invoke(this, stopped);
            return stopped;
        }

        if (lastMsa?.DroppedSharedGroups is { Count: > 0 } dropped)
            AppLog.Warn($"Multi-sample fit: {string.Join(", ", dropped)} not fitted — a sample's model has no such parameter.");

        CaptureSnapshot("After fit", outcome.Mse);
        _lastOutcome = outcome;
        if (lastMsa != null && fitSamples is { Count: >= 2 })
        {
            RecordMsa(fitSamples, lastMsa, outcome.Mse);
            _msaFitInMultiSample = true;
        }

        // Fitted values are written directly into the live model parameters by the optimizer;
        // notify the UI to refresh and regenerate the overlay.
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
        FitCompleted?.Invoke(this, outcome);
        return outcome;
    }

    private void NotifyParameterValuesChanged()
    {
        var all = Optimize.CollectAllParamsForModel(Model);
        foreach (var fp in all.Values)
            fp.Ref.OnPropertyChanged("Value");
    }

    /// <summary>MSE of the current model against the active measurement (without fitting).</summary>
    // ---- Model validation (Parameter Sensitivity / Correlation Matrix) ---

    /// <summary>BestFitValue/MinFitDiff come from the convergence fit run on the clones BEFORE the
    /// sweep — the established minimum the sweep curve is judged against (the plot's marker).</summary>
    public sealed record SensitivityResult(
        string ParamName, double[] Values, double[] FitDiff, double BestFitValue, double MinFitDiff);

    /// <summary>
    /// CLONES of the current fit setup (same sample set, weights and models FitAsync would use),
    /// with grid-search increments zeroed so validation sweeps/Jacobians never trigger a grid
    /// search. Returns null when there is nothing to fit against.
    /// </summary>
    private List<SampleEntry> CloneFitSamplesForValidation() => CloneFitSamplesForValidation(out _);

    /// <summary><see cref="CloneFitSamplesForValidation()"/>, with the live sample each clone was made from (same order).</summary>
    private List<SampleEntry> CloneFitSamplesForValidation(out List<SampleEntry> sources)
    {
        EnsureSharedStructureAcrossSamples();
        SyncSharedParametersToAllSamples();
        var fitSamples = FitSampleSet();
        sources = fitSamples;
        if (fitSamples.Count == 0) return null;

        var clones = new List<SampleEntry>();
        foreach (var s in fitSamples)
        {
            var clone = new SampleEntry
            {
                DataType = s.DataType,
                Data = s.Data,
                Intensity = s.Intensity,
                Model = ModelClone.DeepClone(s.Model ?? Model),
                FitWeightPercent = s.FitWeightPercent,
                IsSelected = s.IsSelected,
                Label = s.Label,
            };
            foreach (var fp in Optimize.CollectAllParamsForModel(clone.Model).Values)
                fp.Ref.Increment = 0;
            clones.Add(clone);
        }
        return clones;
    }

    /// <summary>
    /// Parameter-sensitivity ("uniqueness") scan: FIRST runs a convergence fit on CLONES of the
    /// current fit setup (every fit-enabled parameter, the swept one included) to establish the
    /// minimum RMSE and best-fit value, THEN sweeps the parameter over [min,max] from that
    /// converged solution and records the RMSE at each grid value. With
    /// <paramref name="refitOthers"/> every other fit-enabled parameter is re-optimized at each
    /// step (marching min→max, each step warm-started from the previous solution — a deep, sharp
    /// minimum at the established best-fit value means the parameter is uniquely determined; a
    /// flat or multi-valley curve means it is not). Otherwise the model is only re-evaluated at
    /// the converged values. The live model is never touched. Returns null when the parameter is
    /// unknown or no data is loaded.
    /// </summary>
    public async Task<SensitivityResult> RunSensitivityScanAsync(string paramName, double min, double max,
        int points, bool refitOthers, Action<double> progress, CancellationToken ct)
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0 || !(max > min)) return null;
        points = Math.Clamp(points, 5, 1000);

        bool msa = UseMsaPath;
        List<SampleEntry> cloneSamples = null, sweptSamples = null;
        ModelObject cloneSingle = null;
        if (msa)
        {
            cloneSamples = CloneFitSamplesForValidation(out var sources);
            if (cloneSamples == null) return null;
            sweptSamples = cloneSamples;
            // A per-sample parameter is the active sample's: only its copy is swept, every other sample keeps its own.
            if (Optimize.CollectAllParamsForModel(Model).TryGetValue(paramName, out var live) && live.Ref.IsMSA)
            {
                int own = sources.IndexOf(Store.ActiveSample);
                if (own < 0) return null;   // the active sample is not in the fit
                sweptSamples = new List<SampleEntry> { cloneSamples[own] };
            }
        }
        else
        {
            if (MeasuredData == null) return null;
            cloneSingle = ModelClone.DeepClone(Model);
            foreach (var fp in Optimize.CollectAllParamsForModel(cloneSingle).Values)
                fp.Ref.Increment = 0;
        }

        // The swept parameter's clone copies (pinned during the sweep; still FREE for the pre-fit).
        var sweptRefs = new List<Parameter>();
        void Collect(ModelObject m)
        {
            if (Optimize.CollectAllParamsForModel(m).TryGetValue(paramName, out var fp))
                sweptRefs.Add(fp.Ref);
        }
        if (msa) { foreach (var s in sweptSamples) Collect(s.Model); } else Collect(cloneSingle);
        if (sweptRefs.Count == 0) return null;

        var xs = new double[points];
        var ys = new double[points];
        double bestFitValue = double.NaN, minFitDiff = double.NaN;
        bool useRange = VisibleRangeSet;   // the window and unticked LEDs the fit used (the datasets' range)

        await Task.Run(() =>
        {
            // ---- establish the minimum FIRST: converge the clones with everything free ----
            ct.ThrowIfCancellationRequested();
            minFitDiff = msa
                ? new OptimizeMSA(cloneSamples, maxIter: 60, useRangeFilter: useRange).RunFit().Item2
                : new Optimize(MeasuredData, cloneSingle, maxIter: 100, useRangeFilter: useRange).RunFit().Item2;
            bestFitValue = sweptRefs[0].Value;

            // Now pin the swept parameter so each sweep step (re)fits only the others.
            foreach (var p in sweptRefs) p.Fit = false;

            for (int i = 0; i < points; i++)
            {
                ct.ThrowIfCancellationRequested();
                double x = min + (max - min) * i / (points - 1);
                foreach (var p in sweptRefs)
                {
                    if (x < p.Min) p.Min = x;
                    if (x > p.Max) p.Max = x;
                    p.Value = x;
                }

                double fd;
                if (msa)
                {
                    var opt = new OptimizeMSA(cloneSamples, maxIter: refitOthers ? 40 : 0, useRangeFilter: useRange);
                    fd = refitOthers ? opt.RunFit().Item2 : opt.CurrentMse();
                }
                else if (refitOthers)
                {
                    fd = new Optimize(MeasuredData, cloneSingle, maxIter: 60, useRangeFilter: useRange).RunFit().Item2;
                }
                else
                {
                    var opt = new Optimize(MeasuredData, cloneSingle, maxIter: 1, useRangeFilter: useRange);
                    fd = opt.ComputeMSE(opt.ComputeModel());
                }

                xs[i] = x;
                ys[i] = fd;
                progress?.Invoke((i + 1) / (double)points);
            }
        }, ct);

        return new SensitivityResult(paramName, xs, ys, bestFitValue, minFitDiff);
    }

    /// <summary>
    /// Correlation matrix of every fit-enabled parameter at the CURRENT values (the Jacobian is
    /// evaluated on clones — the live model is never touched). Names use the raw result keys;
    /// |rho| near 1 marks parameter pairs the data cannot separate. Null when unavailable or
    /// fewer than two parameters are enabled.
    /// </summary>
    public (string[] Names, double[,] Rho)? ComputeFitCorrelation() => PrepareFitCorrelation()?.Invoke();

    /// <summary><see cref="ComputeFitCorrelation"/> with the clones taken now, on the calling (UI) thread, and only the
    /// Jacobian on a worker: the live models are never read while an edit or a fit may change them.</summary>
    public async Task<(string[] Names, double[,] Rho)?> ComputeFitCorrelationAsync()
    {
        var run = PrepareFitCorrelation();
        return run == null ? null : await Task.Run(run);
    }

    /// <summary>The correlation's clones (taken here) and the Jacobian on them; null when there is nothing to correlate.</summary>
    private Func<(string[] Names, double[,] Rho)?> PrepareFitCorrelation()
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0) return null;

        bool useRange = VisibleRangeSet;   // the window and unticked LEDs the fit used (the datasets' range)
        if (UseMsaPath)
        {
            var clones = CloneFitSamplesForValidation();
            if (clones == null) return null;
            return () =>
            {
                var msa = new OptimizeMSA(clones, maxIter: 0, useRangeFilter: useRange);
                msa.RunFit();
                return msa.LastFitCorrelation is { Names.Length: >= 2 } c ? c : null;
            };
        }

        if (MeasuredData == null) return null;
        var data = MeasuredData;
        var clone = ModelClone.DeepClone(Model);
        foreach (var fp in Optimize.CollectAllParamsForModel(clone).Values)
            fp.Ref.Increment = 0;
        return () =>
        {
            var opt = new Optimize(data, clone, maxIter: 0, useRangeFilter: useRange);
            opt.RunFit();
            return opt.LastFitCorrelation is { Names.Length: >= 2 } c ? c : null;
        };
    }

    // ---- Model Report (one-click 0-100 model validation) -----------------

    /// <summary>Cloned fit setup the Model Report runs on: MSA sample clones or a single-sample
    /// clone. The live model is never touched; every probe restores from a JSON baseline.</summary>
    private sealed class ValidationRig
    {
        public bool Msa;
        public List<SampleEntry> Samples;        // MSA path (cloned entries + cloned models)
        public EllipsometryData SingleData;      // single-sample path
        public ModelObject SingleModel;

        /// <summary>Fit and score only each dataset's range (the window and unticked LEDs the live fit used).</summary>
        public bool UseRange;

        public IEnumerable<ModelObject> Models =>
            Msa ? Samples.Select(s => s.Model) : new[] { SingleModel };

        public ModelObject Primary => Msa ? Samples[0].Model : SingleModel;

        public (Dictionary<string, double> Values, double Mse,
            IReadOnlyDictionary<string, double> Errors,
            (string[] Names, double[,] Rho)? Corr,
            IReadOnlyDictionary<string, double> Sens) Fit(int maxIter)
        {
            if (Msa)
            {
                var msa = new OptimizeMSA(Samples, maxIter, useRangeFilter: UseRange);
                var r = msa.RunFit();

                // The joint fit names some shared variables its own way (a graded film's host: "G.A.Layer2"); the
                // report looks parameters up by their single-sample keys, so translate through the parameter objects.
                var keyOf = new Dictionary<Parameter, string>(ReferenceEqualityComparer.Instance);
                foreach (var kv in Optimize.CollectAllParamsForModel(Primary)) keyOf[kv.Value.Ref] = kv.Key;
                var rename = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (p, name) in msa.LastVariableNames)
                    if (!name.Contains('[') && keyOf.TryGetValue(p, out var key) && key != name) rename[name] = key;
                string K(string n) => rename.TryGetValue(n, out var k) ? k : n;
                var errs = msa.LastFitErrors.ToDictionary(kv => K(kv.Key), kv => kv.Value);
                var sens = msa.LastFitSensitivity.ToDictionary(kv => K(kv.Key), kv => kv.Value);
                (string[] Names, double[,] Rho)? corr = msa.LastFitCorrelation is { } c ? (c.Names.Select(K).ToArray(), c.Rho) : null;
                return (r.Item1, r.Item2, errs, corr, sens);
            }

            var opt = new Optimize(SingleData, SingleModel, maxIter, useRangeFilter: UseRange);
            var res = opt.RunFit();
            return (res.Item1, res.Item2, opt.LastFitErrors, opt.LastFitCorrelation, opt.LastFitSensitivity);
        }

        /// <summary>Fits in passes of <paramref name="passIter"/> iterations until a pass no longer changes the RMSE
        /// at decision precision (<see cref="DecisionPrecision"/>), at most <paramref name="maxPasses"/> passes, and
        /// returns the RMSE. A single capped fit stops wherever the cap falls, and on a badly conditioned model
        /// (strongly correlated oscillator parameters) that point depends on the last digits of the arithmetic.</summary>
        public double FitSteady(int passIter = 40, int maxPasses = 6)
        {
            double mse = Fit(passIter).Mse;
            for (int pass = 1; pass < maxPasses; pass++)
            {
                double next = Fit(passIter).Mse;
                bool settled = !DecisionPrecision.Better(next, mse);
                mse = Math.Min(mse, next);
                if (settled) break;
            }
            return mse;
        }

        /// <summary><see cref="FitSteady"/> for trial fits that are only compared by RMSE: the same passes (each
        /// restarts the damping, which is what carries a slow fit off a plateau) without the error bars at the end of
        /// each pass.</summary>
        public double FitTrial(int passIter = 40, int maxPasses = 6)
        {
            if (!Msa) return FitSteady(passIter, maxPasses);
            double Pass() => new OptimizeMSA(Samples, passIter, useRangeFilter: UseRange) { ComputeErrors = false }.RunFit().Item2;
            double mse = Pass();
            for (int pass = 1; pass < maxPasses; pass++)
            {
                double next = Pass();
                bool settled = !DecisionPrecision.Better(next, mse);
                mse = Math.Min(mse, next);
                if (settled) break;
            }
            return mse;
        }

        public double CurrentMse()
        {
            if (Msa) return new OptimizeMSA(Samples, useRangeFilter: UseRange).CurrentMse();
            var o = new Optimize(SingleData, SingleModel, maxIter: 1, useRangeFilter: UseRange);
            return o.ComputeMSE(o.ComputeModel());
        }

        public List<string> Serialize() =>
            Models.Select(m => JsonConvert.SerializeObject(m, ModelJsonSettings)).ToList();

        public void Restore(List<string> jsons)
        {
            if (Msa)
            {
                for (int i = 0; i < Samples.Count && i < jsons.Count; i++)
                    Samples[i].Model = JsonConvert.DeserializeObject<ModelObject>(jsons[i], ModelJsonSettings);
                Optimize.BindCrossSampleLayerCouplings(Samples.Select(s => s.Model).ToList());   // as the joint fit binds them
            }
            else
            {
                // JSON drops a cross-sample coupled layer's link to the other sample's model: the restored model reads the
                // same target as the model it replaces (one sample of a multi-sample analysis, evaluated on its own).
                var targets = new Dictionary<int, ModelObject>();
                foreach (var l in SingleModel?.Layers ?? new List<LayerModel>())
                    if (l.Material is CoupledModel { TargetSampleIndex: >= 0, TargetModel: { } tm } cm) targets.TryAdd(cm.TargetSampleIndex, tm);
                SingleModel = JsonConvert.DeserializeObject<ModelObject>(jsons[0], ModelJsonSettings);
                foreach (var l in SingleModel?.Layers ?? new List<LayerModel>())
                    if (l.Material is CoupledModel { TargetSampleIndex: >= 0 } cm && targets.TryGetValue(cm.TargetSampleIndex, out var tm))
                        cm.TargetModel = tm;
            }
        }

        /// <summary>Makes the same change on every model; couplings follow any layer it added, removed or moved (within
        /// each model and between the samples).</summary>
        public void MutateAll(Action<ModelObject> act)
        {
            var models = Models.ToList();
            var before = models.Select(StackCouplings.Capture).ToList();
            foreach (var m in models) act(m);
            if (Msa) StackCouplings.FollowSamples(before, models);
            else StackCouplings.Follow(before[0], models[0]);
        }

        /// <summary>An independent rig in the state <paramref name="jsons"/> (same data, new models) — parallel trials
        /// each work on their own.</summary>
        public ValidationRig Fork(List<string> jsons)
        {
            var r = Msa
                ? new ValidationRig
                {
                    Msa = true,
                    Samples = Samples.Select(s => new SampleEntry
                    {
                        DataType = s.DataType, Data = s.Data, Intensity = s.Intensity, Model = s.Model,
                        FitWeightPercent = s.FitWeightPercent, IsSelected = s.IsSelected, Label = s.Label,
                    }).ToList(),
                    UseRange = UseRange,
                }
                : new ValidationRig { Msa = false, SingleData = SingleData, SingleModel = SingleModel, UseRange = UseRange };
            r.Restore(jsons);
            return r;
        }
    }

    /// <remarks>The clones share the live datasets, so their range (and unticked LEDs) is the one the live fit used; the
    /// rig keeps it rather than moving the datasets to the current zoom.</remarks>
    private ValidationRig BuildValidationRig()
    {
        if (UseMsaPath)
        {
            var clones = CloneFitSamplesForValidation();
            if (clones == null || clones.Count == 0) return null;
            return new ValidationRig { Msa = true, Samples = clones, UseRange = VisibleRangeSet };
        }

        if (MeasuredData == null) return null;
        var clone = ModelClone.DeepClone(Model);
        foreach (var fp in Optimize.CollectAllParamsForModel(clone).Values)
            fp.Ref.Increment = 0;
        return new ValidationRig { Msa = false, SingleData = MeasuredData, SingleModel = clone, UseRange = VisibleRangeSet };
    }

    /// <summary>
    /// The one-click model assessment: converges the fit ON CLONES, estimates the data's noise
    /// floor, checks parameter sensitivity/reliability from the fit Jacobian, probes for missing
    /// physics (oscillator at the worst misfit, roughness, non-uniformity, backside, grading) and
    /// unjustified complexity (Occam removals), and composes a 0-100 score with findings. The
    /// LIVE model is never modified — fixes apply only through <see cref="ApplyReportAction"/>.
    /// Returns null when no data/model is available.
    /// </summary>
    public async Task<ModelReport> RunModelReportAsync(Action<string> progress, CancellationToken ct)
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0) return null;

        var rig = BuildValidationRig();
        if (rig == null) return null;
        // Per-sample copies taken now: the joint report's probes leave its own clones in a probe state.
        List<SampleEntry> perSampleSources = null;
        var perSampleClones = rig.Msa ? CloneFitSamplesForValidation(out perSampleSources) : null;
        string stamp = ReportStamp();   // the structure the report's actions refer to

        var report = await Task.Run(() =>
        {
            if (!rig.Msa)
            {
                // After leaving multi-sample mode the shared parameters are fixed at the joint values: judge the fit
                // against what this sample reaches with them freed, as inside the multi-sample fit.
                double alone = double.NaN;
                if (MsaFixedKeys is { Count: > 0 } keys)
                {
                    SwitchOffZeroTerms(rig.SingleModel);   // a term the multi-sample fit left at zero is off here too
                    progress?.Invoke("Fitting with the shared parameters freed…");
                    var free = ModelClone.DeepClone(rig.SingleModel);
                    foreach (var kv in Optimize.CollectAllParamsForModel(free))
                        if (keys.Contains(kv.Key)) kv.Value.Ref.Fit = true;
                    alone = IndividualFitDiff(new ValidationRig
                    {
                        Msa = true,
                        Samples = new List<SampleEntry> { new() { Data = rig.SingleData, Model = free } },
                        UseRange = rig.UseRange,
                    }, ct);
                }

                return BuildModelReport(rig, progress, ct, alone);
            }

            // the overall grade: the joint RMSE and error bars (no plots)
            var joint = BuildModelReport(rig, progress, ct, overallMsa: true);
            if (perSampleClones == null) return joint;

            // Multi-sample: each sample is also evaluated on its own, within the multi-sample model (user rule): the
            // shared parameters are fixed at the joint fit's values and only this sample's per-sample parameters are
            // refit, so its error bars and thickness/index ranges are what the joint analysis determines for it.
            // Fitting every parameter freely per sample throws away what the other samples pinned down.
            // (The fresh copies hold the multi-sample fit's values; the joint rig's own copies may be left in a probe state.)
            var samplesToReport = perSampleClones.Select((smp, i) => (Clone: smp, Source: perSampleSources[i]))
                .Where(x => !x.Clone.IsIntensity && x.Clone.Data != null && x.Clone.Model != null).ToList();
            var perArr = new SampleReport[samplesToReport.Count];
            // each sample's evaluation is independent (its own data and model copy): in parallel, kept in sample order
            Parallel.For(0, samplesToReport.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = TrialParallelism }, si =>
            {
                var smp = samplesToReport[si].Clone;
                string label = string.IsNullOrEmpty(smp.Label) ? smp.FileName : smp.Label;
                var clone = ModelClone.DeepClone(smp.Model);
                // What this sample reaches with every parameter free: the reference its RMSE is judged against.
                double alone = IndividualFitDiff(new ValidationRig { Msa = true, Samples = new List<SampleEntry> { smp }, UseRange = rig.UseRange }, ct);
                SwitchOffZeroTerms(clone);
                foreach (var p in Optimize.CollectAllParamsForModel(clone).Values.Select(fp => fp.Ref))
                {
                    p.Increment = 0;
                    if (p.Fit && !p.IsMSA) p.Fit = false;   // shared: fixed at the joint value
                    p.IsMSA = false;
                }
                var single = new ValidationRig { Msa = false, SingleData = smp.Data, SingleModel = clone, UseRange = rig.UseRange };
                perArr[si] = new SampleReport(label, BuildModelReport(single, t => progress?.Invoke($"{label}: {t}"), ct, alone))
                {
                    Source = samplesToReport[si].Source,   // its Apply buttons act on this sample
                };
            });
            var per = perArr.ToList();

            // A film whose optical parameters are all shared has nothing fitted in the per-sample evaluation, so no index
            // range of its own: the joint fit determines those optics, and its Monte Carlo band is the sample's.
            bool borrowed = false;
            if (joint.NkBands is { Count: > 0 } jointBands)
                for (int i = 0; i < per.Count; i++)
                {
                    var own = per[i].Report.NkBands ?? Array.Empty<NkBand>();
                    var merged = own.Concat(jointBands.Where(jb => own.All(o => o.Layer != jb.Layer))).ToList();
                    if (merged.Count > own.Count)
                    {
                        per[i] = per[i] with { Report = per[i].Report with { NkBands = merged } };
                        borrowed = true;
                    }
                }

            // shared optics (user): the combined result and its index band come first
            return joint with { PerSample = per, PreferCombined = borrowed };
        }, ct);

        // every report (and each sample's) carries the structure its actions refer to
        return report with
        {
            ModelStamp = stamp,
            PerSample = report.PerSample?.Select(p => p with { Report = p.Report with { ModelStamp = stamp } }).ToList(),
        };
    }

    /// <summary>The structure of every sample's model, whichever sample is active: each layer's material make-up (front and
    /// back) and the parameter keys. A report's actions refer to layers by position and to parameters by key, so they only
    /// hold while this is unchanged.</summary>
    private string ReportStamp()
    {
        var models = Store.Count > 1 ? Store.Samples.Select(s => s.Model).ToList() : new List<ModelObject> { Model };
        return string.Join(";", models.Select(StructureSignature));
    }

    /// <summary>A model's structure: every layer's make-up (front, then backside) and its parameter keys — not values or
    /// fit flags.</summary>
    private static string StructureSignature(ModelObject m) => m == null ? "none"
        : string.Concat(m.Layers.Concat(m.BacksideLayers).Select(l => MaterialSignature(l.Material) + "|"))
          + string.Join(",", Optimize.CollectAllParamsForModel(m).Keys);

    /// <summary>The model still has the structure <paramref name="report"/> was made on (<see cref="ModelReport.ModelStamp"/>):
    /// its actions' layer positions and parameter keys still point where they did.</summary>
    public bool IsReportCurrent(ModelReport report) => report?.ModelStamp == null || report.ModelStamp == ReportStamp();

    /// <summary><see cref="ApplyReportAction(ReportAction)"/> for an action of <paramref name="report"/>: refused (false) once the
    /// model's structure has changed since the report was made (<see cref="IsReportCurrent"/>). A report with no per-sample
    /// reports is one sample's own (or a single sample's): a per-sample value it resets is that sample's alone (the caller
    /// makes that sample the active one).</summary>
    public bool ApplyReportAction(ReportAction action, ModelReport report) =>
        IsReportCurrent(report) && ApplyReportAction(action, ownSample: report?.PerSample == null);

    /// <summary>The report of one rig (single sample, or a joint multi-sample fit): convergence, error bars and
    /// correlation, n,k and thickness ranges, plausibility, completeness/structure probes, grade and summary.</summary>
    private ModelReport BuildModelReport(ValidationRig rig, Action<string> progress, CancellationToken ct,
        double msaAloneMse = double.NaN, bool overallMsa = false)
    {
        var findings = new List<ModelFinding>();
        // ---- stage 0: convergence on the clones -------------------------
        progress?.Invoke("Converging the fit…");
        double startMse = rig.CurrentMse();
        double converged = startMse;
        IReadOnlyDictionary<string, double> errors = new Dictionary<string, double>();
        IReadOnlyDictionary<string, double> sens = new Dictionary<string, double>();
        (string[] Names, double[,] Rho)? corr = null;
        Dictionary<string, double> fitValues = new();

        double prev = double.NaN;
        for (int pass = 0; pass < 5; pass++)
        {
            ct.ThrowIfCancellationRequested();
            var r = rig.Fit(rig.Msa ? 60 : 100);
            converged = r.Mse;
            errors = r.Errors;
            corr = r.Corr;
            sens = r.Sens;
            fitValues = r.Values;
            if (double.IsFinite(prev) && !(r.Mse < prev * (1 - 0.002))) break;
            prev = r.Mse;
        }

        if (double.IsFinite(startMse) && startMse - converged > 0.02 * startMse)
        {
            findings.Add(new ModelFinding(ReportCategory.FitQuality, 1,
                "The model was not converged",
                $"Re-fitting improved the RMSE from {startMse:F2} to {converged:F2}. The report reflects " +
                "the converged solution — re-fit the live model to match.",
                new ReportAction(ReportActionKind.RefitModel)));
        }

        // ---- noise floor -----------------------------------------------
        progress?.Invoke("Estimating the data's noise floor…");
        var (noiseFloor, dense) = EstimateReportNoiseFloor(rig);
        // A true noise floor is a lower bound on any fit; an estimate ABOVE the achieved fit
        // is spectral-curvature contamination (fringes leak into the second differences), so
        // the reported floor is clamped to the converged RMSE — under-scoring is possible,
        // flattery is not.
        noiseFloor = Math.Min(noiseFloor, converged);
        double effFloor = ModelReportMath.EffectiveFloor(noiseFloor, converged);

        // A joint fit of several samples (shared optical constants) fits worse than each sample alone: real
        // sample-to-sample differences are absorbed by the misfit. The fit band is judged against what each
        // sample reaches alone, allowing the joint fit up to MsaFitDiffFlex× that before it counts against it.
        double bandMse = converged;
        double msaAlone = double.NaN;
        int msaCount = rig.Msa ? rig.Samples.Count(x => !x.IsIntensity && x.Data != null) : 0;
        if (msaCount >= 2)
        {
            progress?.Invoke("Fitting each sample alone…");
            double alone = IndividualFitDiff(rig, ct);
            msaAlone = alone;
            if (double.IsFinite(alone))
            {
                bandMse = Math.Min(converged, Math.Max(alone, converged / MsaFitDiffFlex));
                findings.Add(new ModelFinding(ReportCategory.FitQuality, 0,
                    $"Multi-sample fit of {msaCount} samples",
                    $"Each sample fitted alone reaches RMSE {alone:F2}; the joint fit ({converged:F2}) is judged " +
                    $"against that (up to {MsaFitDiffFlex:F0}× allowed for sample-to-sample differences).", null));
            }
        }
        else if (double.IsFinite(msaAloneMse))
        {
            // One sample of a multi-sample fit, shared parameters fixed: judged like the joint fit, against what the
            // sample reaches with every parameter free.
            bandMse = Math.Min(converged, Math.Max(msaAloneMse, converged / MsaFitDiffFlex));
            findings.Add(new ModelFinding(ReportCategory.FitQuality, 0,
                "Shared parameters fixed (multi-sample)",
                $"Shared parameters are fixed at the joint fit's values; only this sample's own parameters are refit. Fitted " +
                $"freely it reaches RMSE {msaAloneMse:F2}; this fit ({converged:F2}) is judged against that (up to " +
                $"{MsaFitDiffFlex:F0}× allowed for sample-to-sample differences).", null));
        }

        double judgedMse = bandMse, bandScale = 1;   // what the fit-quality criterion compares, before the sparse scale
        string scaleReason = "";
        if (!dense)
        {
            double scale = ThicknessFitDiffScale(rig.Models, out scaleReason);
            if (scale > 1)
            {
                double expected = 2 * scale;
                bandMse /= scale;
                bandScale = scale;
                findings.Add(new ModelFinding(ReportCategory.FitQuality, 0,
                    "Higher RMSE expected (thick film / glass)",
                    $"A good model of this sample reaches an RMSE of about {expected:F0}; the fit is judged against " +
                    "that (thin films ~0.5, 1 µm ~10, 2 µm ~20; ×1.5 on glass).", null));
            }
        }

        int fitScore = ModelReportMath.ScoreFitQuality(bandMse, effFloor, dense);
        if (dense && noiseFloor > 5)
        {
            findings.Add(new ModelFinding(ReportCategory.FitQuality, 0,
                "Noisy data limits the achievable fit",
                $"The measured spectra carry a noise floor of ≈{noiseFloor:F1} (RMSE units); no model can fit " +
                "below that. The fit-quality score is judged against this floor, not against zero.", null));
        }

        // ---- sensitivity + reliability (from the convergence Jacobian) ---
        progress?.Invoke("Analyzing parameter sensitivity and correlation…");
        var paramMeta = Optimize.CollectAllParamsForModel(rig.Primary);
        var diagnostics = new List<ParamDiagnostic>();
        var insensitive = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in sens.Keys)
        {
            ct.ThrowIfCancellationRequested();
            if (name.Contains('[')) continue;   // per-sample MSA variables: v1 skips (bounds ambiguous)
            if (!paramMeta.TryGetValue(name, out var fp)) continue;

            double x = fp.Ref.Value;
            double delta = ModelReportMath.PlausibleMove(x, fp.Ref.Min, fp.Ref.Max);
            double sMse = 1000.0 * sens[name] * delta;   // first-order RMSE movement for Δ
            double ratio = effFloor > 0 ? sMse / effFloor : double.PositiveInfinity;

            double sigma = errors.TryGetValue(name, out var sg) ? sg : double.NaN;
            (double rho, string partner) = WorstCorrelation(corr, name);
            diagnostics.Add(new ParamDiagnostic(name, x, sigma, sMse, ratio, rho, partner));
        }

        // Each value against its 90 % error bar (≥ 10× = well determined, < 2× = the data cannot tell it from
        // zero). The error bar already carries sensitivity and correlation (it comes from the full covariance),
        // except at an exact degeneracy (|ρ| ≥ 0.999), where the pseudo-inverse reports small, meaningless errors.
        var ratios = diagnostics.ToDictionary(d => d.Name, d => ModelReportMath.ErrorRatio(d.Value, d.Sigma));
        var undetermined = new List<string>();
        var loose = new List<string>();
        foreach (var d in diagnostics)
        {
            double ratio = d.WorstAbsRho >= ModelReportMath.DegenerateRho ? 0 : ratios[d.Name];
            if (ratio < ModelReportMath.DeterminedRatio) undetermined.Add(d.Name);
            else if (ratio < ModelReportMath.WellDeterminedRatio) loose.Add(d.Name);
        }

        // Optional physics (a term with an "off" state; an oscillator only when none of its parameters is
        // determined) is NOT needed only if switching it off also refits within the add gate — on a poor fit the
        // misfit inflates every error bar, so a needed term can look undetermined.
        var weak = new HashSet<string>(undetermined, StringComparer.Ordinal);
        var baselineFit = rig.Serialize();
        // The removal tests restore the rig from JSON (new objects): structural questions go to the model the
        // parameter table was collected from.
        var refModel = rig.Primary;
        var oscTested = new Dictionary<string, (bool Needed, double Without)>(StringComparer.Ordinal);
        foreach (var name in undetermined.ToList())
        {
            var d = diagnostics.First(x => x.Name == name);

            // What switching it off means: the term's "off" state, or for an oscillator parameter the whole
            // oscillator — only when none of its parameters is determined (otherwise it stays, all free).
            string removeKey = null;
            bool osc = IsOscillatorParameter(refModel, paramMeta, name);
            if (osc)
            {
                if (!OscillatorAllWeak(refModel, paramMeta, name, weak))
                {
                    undetermined.Remove(name);
                    loose.Add(name);
                    continue;
                }

                removeKey = OscillatorStrengthKey(refModel, paramMeta, name);
            }
            else if (NeutralReset(refModel, name, apply: false) != null)
            {
                removeKey = name;
            }

            string reset = removeKey != null ? NeutralReset(refModel, removeKey, apply: false) : null;
            double without = double.NaN;
            bool repeat = false;
            if (reset != null)
            {
                if (oscTested.TryGetValue(removeKey, out var done))
                {
                    repeat = true;   // the oscillator already has its finding
                    without = done.Without;
                }
                else
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke($"Is {FriendlyParameterName(removeKey)} needed?");
                    rig.Restore(baselineFit);
                    rig.MutateAll(m => NeutralReset(m, removeKey, apply: true));
                    without = rig.Fit(40).Mse;
                    without = Math.Min(without, rig.Fit(40).Mse);
                    rig.Restore(baselineFit);
                    oscTested[removeKey] = (!ModelReportMath.RemovalAccepted(converged, without), without);
                }

                if (oscTested[removeKey].Needed)
                {
                    undetermined.Remove(name);   // needed after all: loosely determined, not removable
                    loose.Add(name);
                    continue;
                }

                if (repeat) continue;
            }

            bool blind = d.SensitivityRatio < ModelReportMath.InsensitiveRatio;
            if (blind) insensitive.Add(name);
            string what = osc && removeKey != null ? FriendlyParameterName(removeKey).Replace(".Osc", " of oscillator ") : FriendlyParameterName(name);
            findings.Add(new ModelFinding(blind ? ReportCategory.Sensitivity : ReportCategory.Reliability, 2,
                $"{(blind ? "No sensitivity" : "Not determined")}: {FriendlyParameterName(name)}",
                $"Its error bar ({d.Sigma:G3}) is comparable to the value ({d.Value:G4}): the data cannot tell it from zero. " +
                (reset != null
                    ? $"Without it the fit is {without:F2} (now {converged:F2}). Suggested: {reset}."
                    : "Add data that separates it (another sample, angle or wavelength range)."),
                reset != null ? new ReportAction(ReportActionKind.ResetParameter, removeKey) : null)
            {
                Measured = $"{ShortParameterName(name)} ({ratios[name]:0.0}× error)",
            });
        }

        if (loose.Count > 0)
        {
            findings.Add(new ModelFinding(ReportCategory.Reliability, 0,   // shown, but no penalty: needed and determined
                $"Loosely determined: {string.Join(", ", loose.Select(FriendlyParameterName))}",
                string.Join("\n", loose.Select(n =>
                {
                    var d = diagnostics.First(x => x.Name == n);
                    return $"{FriendlyParameterName(n)} = {d.Value:G4} ± {d.Sigma:G3} (value {ratios[n]:F1}× its error bar; 10× is well determined)";
                })), null));
        }

        // Reliability: correlation clusters (union-find on |rho| >= 0.95) — reported only where they cost precision.
        AddCorrelationFindings(rig.Primary, corr, diagnostics, ratios, new HashSet<string>(StringComparer.Ordinal), findings);

        // The range of n,k the error bars allow (Monte Carlo over the fit's covariance), and thickness uniqueness
        // (RMSE vs thickness, everything else refit at each point).
        progress?.Invoke("Monte Carlo: range of n and k…");
        var nkBands = MonteCarloNkBands(rig, errors, corr, ct);
        // The overall multi-sample report has no plots: no thickness scans; the answer is judged on the joint fit's error
        // bars (every sample's thickness) and the Monte Carlo index range instead.
        var thicknessScans = new List<ThicknessScan>();
        (string Level, string Line, List<(string Layer, int Level)> Layers, List<LayerPrecision> Precision) errorBarDet = default;
        if (overallMsa)
            errorBarDet = AssessErrorBars(rig, errors, nkBands);
        else
        {
            progress?.Invoke("Checking thickness uniqueness…");
            thicknessScans = ScanThicknesses(rig, converged, findings, progress, ct);
        }

        // Physical plausibility, whatever the fit quality: a negative roughness.
        AddNegativeRoughnessFinding(rig, converged, findings, progress, ct);
        AddPlausibilityFindings(rig, diagnostics, findings);

        // ---- completeness probes ---------------------------------------
        int completenessScore;
        var tested = new List<string>();   // the model changes the probes tried, for the criteria table
        bool atNoiseFloor = ModelReportMath.AtNoiseFloor(bandMse, effFloor, dense);
        if (atNoiseFloor)
        {
            completenessScore = 100;
            findings.Add(new ModelFinding(ReportCategory.Completeness, 0,
                dense ? "Fit is at the noise floor" : "Fit is within the instrument's accuracy",
                "The model already explains everything the data can resolve; added physics would only fit noise.",
                null));
        }
        else
        {
            RunCompletenessProbes(rig, converged,
                ModelReportMath.BandFor(bandMse, effFloor, dense) == ModelReportMath.FitBand.Good, findings, progress, ct, tested);

            // ---- structure: a fair or poor fit the usual complexities do not fix ----
            var band = ModelReportMath.BandFor(bandMse, effFloor, dense);
            if (band != ModelReportMath.FitBand.Good)
            {
                AddDepolarizationFinding(rig, findings);
                RunStructureProbes(rig, converged, findings, progress, ct, tested);
            }

            completenessScore = ModelReportMath.ScoreCategoryFromFindings(ReportCategory.Completeness, findings);
        }

        // ---- compose ----------------------------------------------------
        int sensitivityScore = ModelReportMath.ScoreCategoryFromFindings(ReportCategory.Sensitivity, findings);
        int reliabilityScore = ModelReportMath.ScoreCategoryFromFindings(ReportCategory.Reliability, findings);
        int severeCount = findings.Count(f => f.Severity >= 2);
        int overall = ModelReportMath.ComposeOverall(fitScore, completenessScore, sensitivityScore,
            reliabilityScore, severeCount, findings.Count(f => f.Severity == 1));
        // What the user reads off the model (thickness, index) and how many other models the AI found that fit as
        // well: these, not the raw dispersion-parameter error bars, say how determined the answer is.
        var (detLevel, detLine, detLayers, precision) = overallMsa ? errorBarDet : AssessObservables(thicknessScans);
        var (mightWork, modelsLine, altNotes) = AssessAlternatives(rig, converged, findings);
        // the strongest correlated pairs of each film whose thickness or index is not tight (the criteria row's note)
        var corrByLayer = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (layer, lvl) in detLayers ?? new List<(string, int)>())
        {
            if (lvl == 0) continue;
            int li = ReportLayerIndex(rig.Primary, layer);
            string pairs = CorrelatedPairs(rig.Primary, corr, k => paramMeta.TryGetValue(k, out var fp) && fp.LayerIndex == li, li);
            if (pairs.Length > 0) corrByLayer[CleanLayerName(layer)] = pairs;
        }

        var fitJudgement = new FitJudgement(converged, judgedMse, bandScale, scaleReason, effFloor, dense, msaCount,
            msaCount >= 2 || double.IsFinite(msaAloneMse) ? (msaCount >= 2 ? msaAlone : msaAloneMse) : double.NaN, atNoiseFloor);
        // "Add data…" on a weakly determined film (as the summary's recommendation): not inside a multi-sample analysis
        var addData = findings.FirstOrDefault(f => f.Action?.Kind == ReportActionKind.AddDataForMsa)?.Action;
        if (MsaFixedKeys is { Count: > 0 } || msaCount >= 2) addData = null;
        var (grade, recommendation, newModel, checks, basis) = GradeFromChecks(fitJudgement, findings, detLevel, precision,
            mightWork, altNotes, tested, thicknessScans.Count > 0, corrByLayer, addData);
        var range = ModelReportMath.ScoreRange(grade);
        overall = Math.Clamp(overall, range.Lo, range.Hi);
        string verdict = ModelReportMath.VerdictFor(grade);
        var summary = BuildReportSummary(converged, bandMse, msaCount, effFloor, dense, detLevel, detLine, mightWork, modelsLine, findings, diagnostics, undetermined, loose, insensitive,
            rig.Primary, corr, detLayers);

        // Findings ordered severe-first within a stable category order.
        var ordered = findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Category)
            .ToList();

        return new ModelReport(overall, verdict,
            new CategoryResult(ReportCategory.FitQuality, fitScore,
                dense ? $"RMSE {converged:F2} vs noise floor {effFloor:F2}"
                      : $"RMSE {converged:F2} (absolute scale — noise floor assumed)"),
            new CategoryResult(ReportCategory.Completeness, completenessScore,
                completenessScore == 100 ? "No missing physics found" : "Missing or unjustified physics found"),
            new CategoryResult(ReportCategory.Sensitivity, sensitivityScore,
                sensitivityScore == 100 ? "Every fit parameter moves the data" : "Some parameters barely move the data"),
            new CategoryResult(ReportCategory.Reliability, reliabilityScore,
                reliabilityScore == 100 ? "Error bars and correlations are healthy" : "Some parameters cannot be trusted individually"),
            ordered, diagnostics, startMse, converged, noiseFloor, effFloor, dense,
            grade, summary, recommendation, newModel, nkBands, thicknessScans)
        {
            Checks = checks,
            GradeBasis = basis,
            ResultTable = detLine,
        };
    }

    /// <summary>The answer a model gives, for comparing candidate models: the total thickness of its films (roughness
    /// excluded) and n at 633 nm of its thickest film.</summary>
    public static (double Thickness, double N633) AnswerOf(ModelObject m)
    {
        if (m == null) return (double.NaN, double.NaN);
        var films = m.Layers.Where(l => !l.IsSubstrate && l.Material is not EMAModel { IsRoughness: true } && l.Thickness != null).ToList();
        if (films.Count == 0) return (double.NaN, double.NaN);
        var thickest = films.OrderByDescending(l => l.Thickness.Value).First();
        double n;
        try { n = NkAt633(thickest.Material).N; }
        catch { n = double.NaN; }
        return (films.Sum(l => l.Thickness.Value), n);
    }

    /// <summary>Two models give the same answer when their total film thickness agrees within max(3 %, 1.5 nm) and the
    /// thickest film's n at 633 nm within 0.03: a TCO, a Tauc-Lorentz or a Cauchy-on-Cauchy describing the same
    /// transparent film are not competing answers.</summary>
    private static bool SameAnswer((double Thickness, double N633) a, (double Thickness, double N633) b) =>
        double.IsFinite(a.Thickness) && double.IsFinite(b.Thickness)
        && Math.Abs(a.Thickness - b.Thickness) <= Math.Max(ModelReportMath.SameAnswerPct * Math.Max(a.Thickness, b.Thickness), ModelReportMath.SameAnswerNm)
        && (!double.IsFinite(a.N633) || !double.IsFinite(b.N633) || Math.Abs(a.N633 - b.N633) <= ModelReportMath.SameAnswerN);

    /// <summary>A layer name without the AI's provenance tag: "Tauc-Lorentz (bottom, AI v2)" → "Tauc-Lorentz (bottom)",
    /// "Cauchy film (AI v2)" → "Cauchy film".</summary>
    private static string CleanLayerName(string name) =>
        (name ?? "").Replace(", AI v2)", ")").Replace(" (AI v2)", "").Trim();

    /// <summary>A parameter key in the correlation alert's compact form: "Amp.Osc2.Layer2" → "Amp.2",
    /// "Thickness.Layer2" → "Thick" (the layer is named in the alert).</summary>
    private static string CompactName(string key)
    {
        string k = System.Text.RegularExpressions.Regex.Replace(key, @"\.Layer\d+$", "");
        k = k.Replace(".Osc", ".").Replace("Thickness", "Thick");
        return k;
    }

    /// <summary>An AI candidate "might work" when its RMSE is within this factor of the model's (the AI's add gate).</summary>
    private const double MightWorkFactor = ModelReportMath.AlternativeRmseFactor;

    /// <summary>Findings about the answer itself (not raw parameter error bars): they still cap the grade when the
    /// thickness and index ranges are known.</summary>
    private static bool IsAnswerLevelFinding(ModelFinding f) =>
        f.Title.StartsWith("At its limit", StringComparison.Ordinal)
        || f.Title.StartsWith("Eg below the spectrum", StringComparison.Ordinal)
        || f.Title.StartsWith("Multiple thickness solutions", StringComparison.Ordinal);

    /// <summary>
    /// How well the answer is determined, from the thickness scans (other parameters refit at each thickness): the
    /// thickness range (RMSE within 10 % of its minimum) and the index range (n at 633 nm over the refit models
    /// inside it). Tight: thickness ± max(2 %, 0.3 nm) and n ± 0.02; loose: ± max(5 %, 1 nm) and n ± 0.05; else wide
    /// (or open at the scan edge). An absorbing film (k633 &gt; 0.5): tight ± max(5 %, 0.5 nm), n ± 0.05; loose
    /// ± max(15 %, 1.5 nm), n ± 0.10. Null without a scan (no fitted film thickness, or multi-sample).
    /// </summary>
    private static (string Level, string Line, List<(string Layer, int Level)> Layers, List<LayerPrecision> Precision)
        AssessObservables(List<ThicknessScan> scans)
    {
        var layers = new List<(string Layer, int Level)>();
        var precision = new List<LayerPrecision>();
        if (scans == null || scans.Count == 0) return (null, null, layers, precision);
        int worst = 0;
        var parts = new List<string>();
        foreach (var t in scans)
        {
            double half = (t.RangeHi - t.RangeLo) / 2, d = t.BestThickness;
            var (nLo, nHi) = t.RangeOf(t.N633);
            double nHalf = double.IsFinite(nLo) ? (nHi - nLo) / 2 : 0;
            bool open = t.RangeOpenLo || t.RangeOpenHi;
            // An absorbing film (k at 633 nm above 0.5, a metal) is judged on proportionally looser limits: its n,k
            // and thickness trade off through the absorption (user: the 3 nm TiN on SiO2 is a good model).
            int ib = Array.IndexOf(t.Mse, t.Mse.Min());
            bool absorbing = t.K633 != null && ib >= 0 && t.K633[ib] > ModelReportMath.AbsorbingK633;
            var (tightNm, looseNm, tightN, looseN) = ModelReportMath.PrecisionLimits(d, absorbing);
            // thickness and index graded separately; the film's level is the worse of the two
            int lvlT = open ? 2 : half <= tightNm ? 0 : half <= looseNm ? 1 : 2;
            int lvlN = nHalf <= tightN ? 0 : nHalf <= looseN ? 1 : 2;
            int lvl = Math.Max(lvlT, lvlN);
            worst = Math.Max(worst, lvl);
            layers.Add((t.Layer, lvl));
            static string Pm(double v) => v < 0.01 ? "<0.01" : v < 0.1 ? $"{v:0.00}" : $"{v:0.0}";
            string n = double.IsFinite(nLo)
                ? $"   n(633) {(nLo + nHi) / 2:F3} " + (nHalf == 0 ? "(fixed)" : nHalf < 0.001 ? "±<0.001" : $"± {nHalf:0.000}")
                : "";
            parts.Add($"{CleanLayerName(t.Layer)}\t{d:F1} ± {Pm(half)} nm{(open ? " (open)" : "")}{n}");

            precision.Add(new LayerPrecision(CleanLayerName(t.Layer), null,
                open ? $"±{Pm(half)} nm, open" : $"±{Pm(half)} nm",
                $"A ±{tightNm:0.0#} · B ±{looseNm:0.0#} nm", lvlT,
                double.IsFinite(nLo) && nHalf > 0 ? (nHalf < 0.001 ? "±<0.001" : $"±{nHalf:0.000}") : null,
                $"A ±{tightN:0.00} · B ±{looseN:0.00}", lvlN));
        }

        string head = worst switch
        {
            0 => "Thickness and index well determined (90 % range):",
            1 => "Thickness and index determined, moderate precision (90 % range):",
            _ => "Thickness or index weakly determined (90 % range):",
        };
        string table = head + "\n" + string.Join("\n", parts);
        return (worst switch { 0 => "tight", 1 => "loose", _ => "wide" }, table, layers, precision);
    }

    /// <summary>
    /// One film's precision as graded: the thickness (and, when its optical constants are fitted, the index n at 633 nm)
    /// with the 90 % half-range text, the grade limits and the level (0 within the A limit, 1 within B, 2 beyond).
    /// <paramref name="IndexMeasured"/> is null when the index is fixed (not graded).
    /// </summary>
    private sealed record LayerPrecision(string Layer, string Sample,
        string ThicknessMeasured, string ThicknessRequirement, int ThicknessLevel,
        string IndexMeasured, string IndexRequirement, int IndexLevel);

    /// <summary>
    /// <see cref="AssessObservables"/> for the overall multi-sample report, from the joint fit's 90 % error bars instead of
    /// thickness scans: every film thickness (each sample's own when it is per sample, else the shared one) and n at
    /// 633 nm from the Monte Carlo band, judged on the same tight / loose limits (absorbing films looser).
    /// </summary>
    private static (string Level, string Line, List<(string Layer, int Level)> Layers, List<LayerPrecision> Precision) AssessErrorBars(ValidationRig rig,
        IReadOnlyDictionary<string, double> errors, List<NkBand> bands)
    {
        var layerLevel = new Dictionary<string, int>(StringComparer.Ordinal);
        var nShown = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();
        var precision = new List<LayerPrecision>();
        int worst = -1;
        var samples = rig.Msa ? rig.Samples : new List<SampleEntry> { new() { Model = rig.SingleModel } };
        for (int si = 0; si < samples.Count; si++)
        {
            var m = samples[si].Model;
            if (m == null || samples[si].IsIntensity) continue;
            // the joint fit's per-sample names: "<key> [<label>]" (OptimizeMSA)
            string label = string.IsNullOrWhiteSpace(samples[si].Label) ? $"Sample{si}" : samples[si].Label;
            var meta = Optimize.CollectAllParamsForModel(m);
            for (int li = 0; li < m.Layers.Count; li++)
            {
                var layer = m.Layers[li];
                if (layer.IsSubstrate || layer.Material is EMAModel { IsRoughness: true } || layer.Thickness is not { Fit: true } t) continue;
                bool own = t.IsMSA;
                if (!own && si > 0) continue;   // a shared thickness: once
                string key = meta.FirstOrDefault(kv => ReferenceEquals(kv.Value.Ref, t)).Key;
                if (key == null) continue;
                string name = ReportLayerName(m, li);
                double e = errors.TryGetValue(own ? $"{key} [{label}]" : key, out var ev) ? ev : double.NaN;
                var band = bands?.FirstOrDefault(b => b.Layer == name);
                double nHalf = band != null && double.IsFinite(band.N633Lo) ? (band.N633Hi - band.N633Lo) / 2 : 0;
                bool absorbing;
                try { absorbing = NkAt633(layer.Material).K > ModelReportMath.AbsorbingK633; } catch { absorbing = false; }
                var (_, _, tightN, looseN) = ModelReportMath.PrecisionLimits(t.Value, absorbing);
                // thickness on the error-bar rule (user): ≥ 10× its error bar well determined, under 2× not determined
                double d = t.Value, ratio = double.IsFinite(e) && e > 0 ? d / e : double.IsFinite(e) ? double.PositiveInfinity : 0;
                int lvlT = ratio >= ModelReportMath.WellDeterminedRatio ? 0 : ratio >= ModelReportMath.DeterminedRatio ? 1 : 2;
                int lvlN = nHalf <= tightN ? 0 : nHalf <= looseN ? 1 : 2;
                int lvl = Math.Max(lvlT, lvlN);
                worst = Math.Max(worst, lvl);
                layerLevel[name] = Math.Max(layerLevel.TryGetValue(name, out var lv) ? lv : 0, lvl);
                static string Pm(double v) => !double.IsFinite(v) ? "?" : v < 0.01 ? "<0.01" : v < 0.1 ? $"{v:0.00}" : $"{v:0.0}";
                // the index band is the joint fit's (shared optics): once per layer
                bool firstForLayer = band != null && nShown.Add(name);
                string n = firstForLayer
                    ? $"   n(633) {band.N633:F3} " + (nHalf < 0.001 ? "±<0.001" : $"± {nHalf:0.000}")
                    : "";
                parts.Add($"{CleanLayerName(name)}{(own ? $" ({label})" : "")}\t{d:F1} ± {Pm(e)} nm{n}");
                precision.Add(new LayerPrecision(CleanLayerName(name), own ? label : null,
                    $"±{Pm(e)} nm ({(double.IsPositiveInfinity(ratio) ? "∞" : ratio.ToString("0.#"))}×)",
                    $"A ≥ {ModelReportMath.WellDeterminedRatio:0}× · B ≥ {ModelReportMath.DeterminedRatio:0}× error", lvlT,
                    firstForLayer ? (nHalf < 0.001 ? "±<0.001" : $"±{nHalf:0.000}") : null,
                    $"A ±{tightN:0.00} · B ±{looseN:0.00}",
                    firstForLayer ? lvlN : 0));
            }
        }

        if (worst < 0) return (null, null, new List<(string, int)>(), precision);
        string head = worst switch
        {
            0 => "Thickness and index well determined (90 % error bars):",
            1 => "Thickness and index determined, moderate precision (90 % error bars):",
            _ => "Thickness or index weakly determined (90 % error bars):",
        };
        return (worst switch { 0 => "tight", 1 => "loose", _ => "wide" }, head + "\n" + string.Join("\n", parts),
            layerLevel.Select(kv => (kv.Key, kv.Value)).ToList(), precision);
    }

    /// <summary>
    /// The AI's other candidate models for this data (single-sample rigs on the data the AI fit): those within
    /// <see cref="MightWorkFactor"/> of the model's RMSE "might work". Returns their count (-1 when unknown) and a
    /// summary line; adds a finding.
    /// </summary>
    private (int Count, string Line, List<string> Notes) AssessAlternatives(ValidationRig rig, double mse, List<ModelFinding> findings)
    {
        if (rig.Msa || AiAlternatives == null || !ReferenceEquals(rig.SingleData, AiAlternativesData)) return (-1, null, null);
        // a candidate far outside any trained thickness (a 7 µm film for a 60 nm one) is not a real alternative
        double dPick = AnswerOf(rig.SingleModel).Thickness;
        var others = AiAlternatives.Where(a => !a.Picked && double.IsFinite(a.FitDiff)
                && !(a.Thickness > 5000 || (double.IsFinite(dPick) && a.Thickness > 3 * Math.Max(dPick, 100))))
            .OrderBy(a => a.FitDiff).ToList();
        // Only a candidate with a DIFFERENT answer (thickness or index) competes; one giving the same answer agrees.
        var answer = AnswerOf(rig.SingleModel);
        var near = others.Where(a => a.FitDiff <= MightWorkFactor * mse).ToList();
        var agree = near.Where(a => SameAnswer(answer, (a.Thickness, a.N633))).ToList();
        var might = near.Except(agree).ToList();
        string agreeLine = agree.Count == 0 ? "" : $" {agree.Count} other model{(agree.Count == 1 ? "" : "s")} yield{(agree.Count == 1 ? "s" : "")} the same thickness and index.";
        var notes = new List<string>();
        if (might.Count == 0)
        {
            var next = others.Except(agree).FirstOrDefault();
            string line = "Structure uniqueness: " + (next == null ? "no alternative structure gives a different result."
                : $"no alternative fits comparably (next best: {DescribeAlternative(next.Model)}, RMSE ×{next.FitDiff / Math.Max(mse, 1e-9):F1}).") + agreeLine;
            findings.Add(new ModelFinding(ReportCategory.Completeness, 0, "Only this model fits", line, null));
            if (next != null) notes.Add($"Next best: {DescribeAlternative(next.Model)}, RMSE {next.FitDiff:F2} (×{next.FitDiff / Math.Max(mse, 1e-9):F1})");
            if (agree.Count > 0) notes.Add($"{agree.Count} other model{(agree.Count == 1 ? "" : "s")} give{(agree.Count == 1 ? "s" : "")} the same thickness and index");
            return (0, line, notes);
        }

        notes.AddRange(might.Take(4).Select(a => $"{DescribeAlternative(a.Model)}: RMSE {a.FitDiff:F2}"));
        if (might.Count > 4) notes.Add($"…and {might.Count - 4} more");
        if (agree.Count > 0) notes.Add($"({agree.Count} more give{(agree.Count == 1 ? "s" : "")} the same thickness and index)");

        // "3 other models fit the data:" then one line each — what sets it apart, and its RMSE (user layout)
        // a tab splits a row into the model summary and its RMSE (the dialog lays them out as two columns)
        string text = (might.Count == 1 ? "Structure uniqueness: 1 alternative fits comparably (RMSE):" : $"Structure uniqueness: {might.Count} alternatives fit comparably (RMSE):") + "\n" +
                      string.Join("\n", might.Take(4).Select(a => $"{DescribeAlternative(a.Model)}\t{a.FitDiff:F2}")) +
                      (agree.Count > 0 ? $"\n({agree.Count} more yield{(agree.Count == 1 ? "s" : "")} the same thickness and index)" : "");
        findings.Add(new ModelFinding(ReportCategory.Completeness, 1, "Other models also fit", text, null));
        return (might.Count, text, notes);
    }

    /// <summary>
    /// A fitted term the multi-sample fit left at zero (at a lower bound of 0: a roughness, a gradient, a
    /// non-uniformity, an oscillator amplitude) is switched off in the per-sample evaluation (user rule) — refitting it
    /// only finds it unsupported or at its limit. Keys shift when a layer goes, so one at a time.
    /// </summary>
    private static void SwitchOffZeroTerms(ModelObject m)
    {
        for (int guard = 0; guard < 20; guard++)
        {
            // fitted terms only: NeutralReset takes each out of the fit (or removes it), so the loop ends
            string key = Optimize.CollectAllParamsForModel(m)
                .Where(kv => kv.Value.Ref.Fit && kv.Value.Ref.Min == 0
                             && Math.Abs(kv.Value.Ref.Value) <= (kv.Value.LayerIndex >= 0 && kv.Value.LayerIndex < m.Layers.Count
                                                                  && ReferenceEquals(kv.Value.Ref, m.Layers[kv.Value.LayerIndex].Thickness)
                                 ? 0.05 : 1e-6 * Math.Max(1.0, kv.Value.Ref.Max))
                             && NeutralReset(m, kv.Key, apply: false) != null)
                .Select(kv => kv.Key).FirstOrDefault();
            if (key == null) return;
            NeutralReset(m, key, apply: true);
        }
    }

    /// <summary>
    /// Sparse data (FS-4/FS-8): the RMSE a good model reaches grows with film thickness (user: ~0.5 for a 2 nm
    /// film, ~10 for 1 µm, ~20 for 2 µm) — thick films fringe densely and every small spectral error shows. Expected =
    /// max(0.5, 0.01 × total film thickness in nm); the fit bands (good 4, fair 12) are scaled by max(1, expected / 2),
    /// and ×1.5 on a transparent substrate or with backside reflection (its index and back-surface light add their own
    /// error — 2L-08 SiO2/Ta2O5 on B270 at 7.7 is a very good model).
    /// </summary>
    private static double ThicknessFitDiffScale(IEnumerable<ModelObject> models) => ThicknessFitDiffScale(models, out _);

    /// <summary><see cref="ThicknessFitDiffScale(IEnumerable{ModelObject})"/> with the reason in words ("total film
    /// thickness 780 nm; transparent substrate").</summary>
    private static double ThicknessFitDiffScale(IEnumerable<ModelObject> models, out string reason)
    {
        reason = "";
        var list = models.ToList();
        var d = list.Select(m => AnswerOf(m).Thickness).Where(double.IsFinite).ToList();
        if (d.Count == 0) return 1;
        double expected = Math.Max(ModelReportMath.ExpectedRmseMin, ModelReportMath.ExpectedRmsePerNm * d.Average());
        // a transparent (glass) substrate adds its own error at any thickness — its tabulated index, backside light —
        // so it scales the floor too (2L-07, 59 nm a-Si on B270, 4.7)
        static bool Glass(ModelObject m)
        {
            if (m.IncludeBacksideReflection && !m.TransmissionEllipsometry) return true;
            var sub = m.Layers.FirstOrDefault(l => l.IsSubstrate);
            if (sub == null) return false;
            try { return NkAt633(sub.Material).K < 1e-3; }
            catch { return false; }
        }

        bool onGlass = list.Any(Glass);
        double glass = onGlass ? ModelReportMath.GlassRmseFactor : 1;
        var why = new List<string>();
        if (expected / 2 > 1) why.Add($"total film thickness {d.Average():0} nm (a good model reaches about {expected:0.#})");
        if (onGlass) why.Add("transparent substrate or backside reflection");
        reason = string.Join("; ", why);
        return Math.Max(1, expected / 2) * glass;
    }

    /// <summary>
    /// A candidate model in a few words, by what sets it apart: "UV absorption: Tauc-Lorentz", "UV absorption: Cauchy +
    /// Urbach", "Two layers: Cauchy on Tauc-Lorentz", "Roughness". <paramref name="title"/> is the AI path's title
    /// ("cauchyOnCauchy + Index grading + Urbach tail (kAmp), 11.2 / 65.9 nm") or its class key.
    /// </summary>
    private static string DescribeAlternative(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "Another model";
        string t = System.Text.RegularExpressions.Regex.Replace(title, @",\s*[\d.]+(\s*/\s*[\d.]+)*\s*nm.*$", "");
        var parts = t.Split(" + ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        string cls = parts.Count > 0 ? parts[0] : "";
        var extras = parts.Skip(1).ToList();

        static string Layer(string c)
        {
            string l = c.ToLowerInvariant();
            return l.Contains("tauc") || l == "tl" ? "Tauc-Lorentz" : l.Contains("metal") ? "Metal" : l.Contains("tco") ? "TCO"
                : l.Contains("oxide") ? "Oxide" : l.Contains("cauchy") ? "Cauchy" : c;
        }

        // two-layer stacks: "cauchyOnTL", "Cauchy on Tauc-Lorentz", "metalOnSiO2"
        var on = System.Text.RegularExpressions.Regex.Match(cls, @"^(.+?)(?:On| on )(.+)$");
        string head;
        if (on.Success)
        {
            string top = Layer(on.Groups[1].Value), bottom = on.Groups[2].Value;
            bottom = bottom.Equals("TL", StringComparison.OrdinalIgnoreCase) ? "Tauc-Lorentz"
                : bottom.Contains("SiO2", StringComparison.OrdinalIgnoreCase) ? "SiO2" : Layer(bottom);
            head = $"2 layers: {top} on {bottom}";
        }
        else
        {
            string c = Layer(cls);
            bool urbach = extras.RemoveAll(e => e.Contains("Urbach", StringComparison.OrdinalIgnoreCase)) > 0;
            head = c switch
            {
                "Tauc-Lorentz" => "UV absorption: Tauc-Lorentz",
                "Metal" => "Metal: Drude",
                "TCO" => "Free carriers: TCO",
                "Cauchy" when urbach => "UV absorption: Cauchy + Urbach",
                "Cauchy" when extras.Count > 0 => null,   // a plain Cauchy: named by its complexities
                _ => c,
            };
        }

        static string Short(string e) => e.Contains("Urbach", StringComparison.OrdinalIgnoreCase) ? "Urbach"
            : e.Contains("grading", StringComparison.OrdinalIgnoreCase) ? "Grading"
            : e.Contains("Roughness", StringComparison.OrdinalIgnoreCase) ? "Roughness"
            : e.Contains("uniformity", StringComparison.OrdinalIgnoreCase) ? "Non-uniformity"
            : e.Contains("Backside", StringComparison.OrdinalIgnoreCase) ? "Backside"
            : e;
        var ex = extras.Select(Short).Distinct().ToList();
        if (head == null) return string.Join(" + ", ex);
        return ex.Count == 0 ? head : $"{head} + {string.Join(" + ", ex)}";
    }

    /// <summary>A multi-sample fit may reach this multiple of the samples' individual RMSE before it counts against
    /// the fit band (shared optical constants cannot follow real sample-to-sample differences).</summary>
    private const double MsaFitDiffFlex = ModelReportMath.MsaRmseFlex;

    /// <summary>Each ellipsometry sample of an MSA rig fitted alone (its own copy, every fit parameter free), combined
    /// as the RMS of their RMSEs, the same way the joint RMSE pools the datasets. NaN when none fit.</summary>
    private static double IndividualFitDiff(ValidationRig rig, CancellationToken ct)
    {
        var mses = new List<double>();
        foreach (var smp in rig.Samples)
        {
            ct.ThrowIfCancellationRequested();
            if (smp.IsIntensity || smp.Data == null || smp.Model == null) continue;
            try
            {
                var single = new ValidationRig { Msa = false, SingleData = smp.Data, SingleModel = ModelClone.DeepClone(smp.Model), UseRange = rig.UseRange };
                double mse = single.Fit(60).Mse;
                mse = Math.Min(mse, single.Fit(60).Mse);
                if (double.IsFinite(mse)) mses.Add(mse);
            }
            catch
            {
                // a sample that cannot be fitted alone does not set the reference
            }
        }

        return mses.Count == 0 ? double.NaN : Math.Sqrt(mses.Average(m => m * m));
    }

    /// <summary>Key of the strength parameter (Amp; a Drude's Ep) of the oscillator <paramref name="key"/> belongs to.</summary>
    private static string OscillatorStrengthKey(ModelObject m, Dictionary<string, Optimization.FitParameter> meta, string key)
    {
        if (!meta.TryGetValue(key, out var fp) || fp.LayerIndex < 0 || fp.LayerIndex >= m.Layers.Count) return null;
        foreach (var o in EnumerateMaterialsDeep(m.Layers[fp.LayerIndex].Material).OfType<OscillatorModel>())
        {
            var osc = o.Params.Oscillators.FirstOrDefault(x => x.Parameters.Any(q => ReferenceEquals(q, fp.Ref)));
            if (osc == null) continue;
            var strength = osc is DrudeOscillator dr ? dr.Ep : osc.Parameters.FirstOrDefault(q => q.Name == "Amp");
            return strength == null ? null : meta.FirstOrDefault(kv => ReferenceEquals(kv.Value.Ref, strength)).Key;
        }

        return null;
    }

    private static bool IsOscillatorParameter(ModelObject m, Dictionary<string, Optimization.FitParameter> meta, string key)
        => meta.TryGetValue(key, out var fp) && fp.LayerIndex >= 0 && fp.LayerIndex < m.Layers.Count
           && EnumerateMaterialsDeep(m.Layers[fp.LayerIndex].Material).OfType<OscillatorModel>()
               .Any(o => o.Params.Oscillators.Any(x => x.Parameters.Any(q => ReferenceEquals(q, fp.Ref))));

    /// <summary>What the fit-quality criterion judges: the RMSE, the value compared with the limits (multi-sample
    /// allowance applied), the sparse-data scale and its reason, the noise floor.</summary>
    private sealed record FitJudgement(double Rmse, double Judged, double Scale, string ScaleReason, double EffFloor,
        bool Dense, int MsaCount, double AloneMse, bool AtNoiseFloor);

    /// <summary>A criteria row while it is assembled: its cap is the worst of the findings assigned to it.</summary>
    private sealed class CheckRow
    {
        public string Criterion, Requirement, Info, PassText, Cap = "A";
        public readonly List<string> Measured = new();
        public List<string> Notes;
        public ReportAction Action;
        public bool NotApplicable;

        public void Fail(string cap, string measured, ReportAction action = null)
        {
            bool worse = string.CompareOrdinal(cap, Cap) > 0;
            if (worse) Cap = cap;
            if (!string.IsNullOrEmpty(measured) && !Measured.Contains(measured)) Measured.Add(measured);
            if (action != null && (worse || Action == null)) Action = action;   // the worst finding's fix
        }

        public GradeCheck ToCheck() => new(Clean(Criterion), Clean(Measured.Count > 0 ? string.Join("; ", Measured) : PassText ?? ""),
            Requirement ?? "", Cap, Info ?? "")
        {
            NotApplicable = NotApplicable && Cap == "A",
            Notes = Notes is { Count: > 0 } ? Notes.Select(Clean).ToList() : null,
            Action = Action,
        };

        private static string Clean(string s) => (s ?? "").Replace(", AI v2)", ")").Replace(" (AI v2)", "");
    }

    /// <summary>
    /// The grade (user scale) and the criteria behind it. Every rule caps the grade — the grade is the worst cap, no
    /// averaging — and every cap is recorded on a named criterion row with the measured value and the limits, so the
    /// report says exactly what lowered the grade:
    /// <list type="bullet">
    /// <item>A: good model, no adjustments necessary.</item>
    /// <item>B: good model, small ambiguity (moderate precision, one alternative structure, a removable term, a
    /// parameter at its limit); model stack correct.</item>
    /// <item>C: good fit, large ambiguity (weakly determined thickness or index, several alternative structures,
    /// undetermined parameters without a scan, a top film too thin for its index) or a qualifying tested addition;
    /// model stack likely correct.</item>
    /// <item>D: marginal fit, unphysical values, or a tested change that halves the misfit: major adjustments needed.</item>
    /// <item>F: poor fit: the model structure needs to be adjusted.</item>
    /// </list>
    /// Returns the grade, a one-line recommendation, whether a new model is advised (D and F), the criteria rows and
    /// the sentence naming the criteria that set the grade.
    /// </summary>
    private static (string Grade, string Recommendation, bool NewModel, List<GradeCheck> Checks, string Basis) GradeFromChecks(
        FitJudgement fit, List<ModelFinding> findings, string detLevel, List<LayerPrecision> precision,
        int mightWork, List<string> alternativeNotes, IReadOnlyList<string> tested, bool scanned,
        IReadOnlyDictionary<string, string> correlationByLayer, ReportAction addDataAction = null)
    {
        string grade = "A", why = null;
        void Cap(string g, string reason)
        {
            if (string.CompareOrdinal(g, grade) > 0) { grade = g; why = reason; }
        }

        // ---- the criteria rows, in display order ----
        var rows = new List<(string Key, CheckRow Row)>();
        CheckRow Row(string key, Func<CheckRow> make)
        {
            var hit = rows.FirstOrDefault(r => r.Key == key).Row;
            if (hit != null) return hit;
            var row = make();
            rows.Add((key, row));
            return row;
        }

        static string G(double v) => v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.#") : v.ToString("0.0#");
        var band = ModelReportMath.BandFor(fit.Dense ? fit.Judged : fit.Judged / fit.Scale, fit.EffFloor, fit.Dense);

        // Fit quality: the RMSE against the good / fair limits (sparse: × the sample's scale; dense: × the noise floor).
        var fitRow = Row("fit", () => new CheckRow
        {
            Criterion = "Fit quality",
            Requirement = fit.Dense
                ? $"A < {ModelReportMath.DenseGood:0}× · D < {ModelReportMath.DenseFair:0}× floor"
                : $"A < {G(ModelReportMath.SparseGood * fit.Scale)} · D < {G(ModelReportMath.SparseFair * fit.Scale)}",
            Info = "RMSE: the root-mean-square difference between measured and modelled N, C and S, ×1000. " +
                   (fit.Dense
                       ? "Dense spectra are judged against their own measured noise floor: a correct model sits near 1× the floor."
                       : "Sparse (LED) data is judged on the RMSE itself; the limits grow with film thickness (a good model of a " +
                         "1 µm film reaches about 10) and on glass. A fair fit limits the grade to D, a poor one to F."),
        });
        string rmseText = fit.Dense ? $"RMSE {fit.Rmse:F2} ({fit.Judged / Math.Max(1e-9, fit.EffFloor):0.0}× floor)"
            : Math.Abs(fit.Judged - fit.Rmse) > 1e-9 ? $"RMSE {fit.Rmse:F2} (as {fit.Judged:F2})" : $"RMSE {fit.Rmse:F2}";
        fitRow.PassText = rmseText;
        // why the limits are what they are: in the row's explanation
        if (!fit.Dense && fit.Scale > 1) fitRow.Info += $" Limits ×{fit.Scale:0.##} here: {fit.ScaleReason}.";
        if (double.IsFinite(fit.AloneMse))
            fitRow.Info += $" {fit.MsaCount switch { >= 2 => $"{fit.MsaCount} samples at once; each", _ => "This sample" }} fitted alone reaches " +
                           $"{fit.AloneMse:F2}; the fit is judged as min(RMSE, max(alone, RMSE ÷ {ModelReportMath.MsaRmseFlex:0})) = {fit.Judged:F2}.";
        if (band == ModelReportMath.FitBand.Fair) { Cap("D", "fit"); fitRow.Fail("D", rmseText + ", fair"); }
        if (band == ModelReportMath.FitBand.Poor) { Cap("F", "fit"); fitRow.Fail("F", rmseText + ", poor"); }

        // rows that always show, so a pass is visible too
        var physical = Row("physical", () => new CheckRow
        {
            Criterion = "Physical values", PassText = "OK",
            Requirement = "else D",
            Info = "Negative absorption (k < 0), an oscillator or pole with a negative strength or width or one sitting inside the " +
                   "spectrum, and optical constants that fail the Kramers-Kronig test (n inconsistent with the film's own absorption, " +
                   "such as an index below 1, or one falling with photon energy, where the film does not absorb) are not physical; " +
                   "nor are negative roughness, a needle oscillator or an undamped Drude term. An index below 1 next to an absorption " +
                   "band, in a metal or above a plasma edge is physical.",
        });
        var testedRow = Row("tested", () => new CheckRow
        {
            Criterion = "Tested changes",
            PassText = fit.AtNoiseFloor ? "not needed" : "none help",
            NotApplicable = fit.AtNoiseFloor,
            Requirement = $"C ≥ {ModelReportMath.Pct(ModelReportMath.ProbeAddGate)} · D ≥ {ModelReportMath.Pct(ModelReportMath.ProbeSevereCut)} cut",
            Info = "Each candidate change is added to a copy of the model and everything is refit. A change that lowers the RMSE " +
                   $"by {ModelReportMath.Pct(ModelReportMath.ProbeAddGate)} ({ModelReportMath.Pct(ModelReportMath.ProbeMultiGate)} for a layer or oscillator) " +
                   "means the model is missing that physics. Not run when the fit is already within the instrument's accuracy: " +
                   "added terms would only fit noise." + (tested is { Count: > 0 } ? $" Tested: {string.Join(", ", tested)}." : ""),
        });
        var altRow = Row("alternatives", () => new CheckRow
        {
            Criterion = "Other structures",
            PassText = mightWork < 0 ? "not checked" : "none",
            NotApplicable = mightWork < 0,
            Requirement = "B 1 · C 2 or more",
            Info = $"The AI fit's other candidate models for this data that fit within {ModelReportMath.AlternativeRmseFactor}× the RMSE " +
                   "and give a different thickness or index: the data cannot pick the structure on its own." +
                   (alternativeNotes is { Count: > 0 } ? " " + string.Join("; ", alternativeNotes) + "." : "") +
                   (mightWork < 0 ? " Not checked: the AI fit did not run on this data." : ""),
            Notes = mightWork > 0 ? alternativeNotes : null,
        });
        CheckRow UniqueRow() => new()
        {
            Criterion = "Single thickness", PassText = "yes",
            Requirement = "else B",
            Info = "The thickness scan looks for more than one thickness that fits nearly as well (interference orders).",
        };
        CheckRow ParamsRow() => new()
        {
            Criterion = "Parameters", PassText = "determined",
            Requirement = $"C < {ModelReportMath.DeterminedRatio:0}× error · B correlated",
            Info = "Without a thickness scan the fitted parameters are judged on their own 90 % error bars and correlations.",
        };
        if (scanned) Row("unique", UniqueRow);
        foreach (var p in precision ?? new List<LayerPrecision>())
        {
            string who = p.Layer + (p.Sample != null ? $" ({p.Sample})" : "");
            string notes = correlationByLayer != null && correlationByLayer.TryGetValue(p.Layer, out var pairs) ? pairs : null;
            var tRow = Row($"thick:{who}", () => new CheckRow
            {
                Criterion = $"Thickness, {who}",
                Requirement = p.ThicknessRequirement,
                Info = p.Sample == null && scanned
                    ? "Thickness scan: the thickness is fixed at points around the fit and every other parameter is refit; the " +
                      $"90 % range is where the RMSE stays within {ModelReportMath.Pct(ModelReportMath.RangeRmseLevel - 1)} of its minimum (± = half its width)."
                    : "Thickness against its 90 % error bar from the joint fit.",
            });
            tRow.Measured.Add(p.ThicknessMeasured);
            if (p.ThicknessLevel > 0)
            {
                tRow.Cap = ModelReportMath.Worse(tRow.Cap, p.ThicknessLevel == 1 ? "B" : "C");   // a row never improves
                if (notes != null) tRow.Info += " Correlated: " + notes;
                if (p.ThicknessLevel == 2) tRow.Action = addDataAction;   // another sample narrows the ranges
            }

            if (p.IndexMeasured == null) continue;
            var nRow = Row($"index:{p.Layer}", () => new CheckRow
            {
                Criterion = $"Index, {p.Layer}",
                Requirement = p.IndexRequirement,
                Info = scanned
                    ? "n at 633 nm of the refit models inside the thickness range: the spread the data allows for the index."
                    : "Half-width of the Monte Carlo n(633) range of the joint fit.",
            });
            nRow.Measured.Add(p.IndexMeasured);
            if (p.IndexLevel > 0)
            {
                nRow.Cap = ModelReportMath.Worse(nRow.Cap, p.IndexLevel == 1 ? "B" : "C");
                if (notes != null && p.ThicknessLevel == 0) nRow.Info += " Correlated: " + notes;
                if (p.IndexLevel == 2 && p.ThicknessLevel < 2) nRow.Action = addDataAction;
            }
        }

        if (detLevel == null) Row("params", ParamsRow);   // no thickness/index assessment: the raw error bars count
        var unsupported = Row("unsupported", () => new CheckRow
        {
            Criterion = "Unsupported terms", PassText = "none",
            Requirement = "else B",
            Info = "An optional term (roughness, grading, non-uniformity, backside, an oscillator, Cauchy C…) the data does not " +
                   $"support: its value is under {ModelReportMath.DeterminedRatio:0}× its error bar and its removal costs little RMSE, " +
                   "or the fit is as good or better without it.",
        });
        var limit = Row("limit", () => new CheckRow
        {
            Criterion = "At a limit", PassText = "none",
            Requirement = "else B",
            Info = "A value at its bound did not reach a minimum: the fit wanted to go further, so the model is compensating for something.",
        });

        // ---- the findings, in the grade's own order ----
        foreach (var f in findings)
        {
            string measured = f.Measured ?? f.Title;
            if (f.Title.StartsWith("Thin transparent film", StringComparison.Ordinal))
            {
                Cap("C", "thin");
                Row("thin", () => new CheckRow
                {
                    Criterion = "Thin top film",
                    Requirement = $"C if n·d < {ModelReportMath.ThinFilmOpticalNm:0} nm",
                    Info = "A transparent film this thin changes the data only through n·d: its index and thickness cannot be " +
                           "separated. Define the layer with known optical constants and fit only its thickness.",
                }).Fail("C", measured, f.Action);
            }
            else if (f.Category == ReportCategory.Completeness && f.Action is { AddsComplexity: true } && f.Severity >= 1)
            {
                string cap = f.Severity >= 2 ? "D" : "C";
                if (f.Title.StartsWith("Depolarized data", StringComparison.Ordinal))
                {
                    Cap(cap, "depol");
                    Row("depol", () => new CheckRow
                    {
                        Criterion = "Depolarization",
                        Requirement = $"C if ≥ {ModelReportMath.Pct(ModelReportMath.DepolarizedFraction)}",
                        Info = "A uniform film on an opaque substrate does not depolarize light. Measured depolarization means the " +
                               "thickness varies across the spot, or light returns from the back of a transparent substrate.",
                    }).Fail(cap, measured, f.Action);
                }
                else if (f.Title.Contains("consider a Tauc-Lorentz", StringComparison.Ordinal))
                {
                    Cap(cap, "absorption");
                    Row("absorption", () => new CheckRow
                    {
                        Criterion = "Absorption model",
                        Requirement = $"C if Urbach k > {ModelReportMath.LargeUrbachK}",
                        Info = "An exponential (Urbach) tail is a stand-in for weak absorption. Strong absorption needs a band-edge " +
                               "(Tauc-Lorentz) model.",
                    }).Fail(cap, measured, f.Action);
                }
                else
                {
                    Cap(cap, "better");
                    testedRow.Fail(cap, measured, f.Action);
                }
            }
            else if (f.Action?.IsPhysicalityFix == true && f.Action.Kind != ReportActionKind.PinEgOutsideSpectrum)
            {
                Cap("D", "unphysical");
                physical.Fail("D", f.Measured ?? f.Title.Replace("Unphysical: ", ""), f.Action);
            }
            else if (f.Title.StartsWith("Unphysical", StringComparison.Ordinal))
            {
                Cap("D", "unphysical");
                physical.Fail("D", f.Measured ?? f.Title.Replace("Unphysical: ", ""), f.Action);
            }
            else if (f.Action is { RemovesComplexity: true })
            {
                Cap("B", "simpler");
                unsupported.Fail("B", f.Measured ?? f.Title.Replace("Unjustified complexity: ", "").Replace("Not determined: ", "")
                    .Replace("No sensitivity: ", ""), f.Action);
            }
            else if (detLevel != null && f.Category is ReportCategory.Reliability or ReportCategory.Sensitivity
                     && !IsAnswerLevelFinding(f))
                continue;   // raw parameter error bars / correlation: judged through the thickness and index ranges instead
            else if (f.Severity >= 2 && f.Category is ReportCategory.Reliability or ReportCategory.Sensitivity)
            {
                Cap("C", "parameters");
                Row("params", ParamsRow).Fail("C", measured, f.Action);
            }
            else if (f.Severity == 1 && (f.Category is ReportCategory.Reliability or ReportCategory.Completeness)
                     && f.Title != "Other models also fit")
            {
                Cap("B", f.Action?.Kind == ReportActionKind.AddDataForMsa ? "correlation" : "minor");
                if (f.Title.StartsWith("At its limit", StringComparison.Ordinal))
                    limit.Fail("B", f.Measured ?? f.Title.Replace("At its limit: ", ""), f.Action);
                else if (f.Title.StartsWith("Eg below the spectrum", StringComparison.Ordinal))
                    Row("eg", () => new CheckRow
                    {
                        Criterion = "Band gap",
                        Requirement = "else B",
                        Info = "The data has no photon energies below its lowest wavelength, so it cannot see an absorption onset there.",
                    }).Fail("B", measured, f.Action);
                else if (f.Title.StartsWith("Multiple thickness solutions", StringComparison.Ordinal))
                    Row("unique", UniqueRow).Fail("B", measured, f.Action);
                else if (f.Category == ReportCategory.Reliability)
                    Row("params", ParamsRow).Fail("B", measured, f.Action);
                else
                    Row("other", () => new CheckRow { Criterion = "Other", Requirement = "B" }).Fail("B", f.Title, f.Action);
            }
        }

        // The answer's determination and the model's uniqueness (user: how many models the AI thought might work).
        // (The precision rows carry the per-film caps; their worst equals detLevel.)
        if (detLevel == "wide") Cap("C", "ranges");
        else if (detLevel == "loose") Cap("B", "ranges");
        if (mightWork >= 2) { Cap("C", "models"); altRow.Fail("C", $"{mightWork} fit as well"); }
        else if (mightWork == 1) { Cap("B", "models"); altRow.Fail("B", "1 fits as well"); }

        var checks = rows.Select(r => r.Row.ToCheck()).ToList();

        // The rows that set the grade, then any others below A: the grade's whole explanation in a sentence.
        string Who(GradeCheck c) => c.Criterion;
        var setters = checks.Where(c => c.Cap == grade && grade != "A").Select(Who).ToList();
        var others = checks.Where(c => !c.Passed && c.Cap != grade).Select(c => $"{Who(c)} ({c.Cap})").ToList();
        string basis = grade == "A" ? "All criteria met."
            : $"Limited to {grade} by: {string.Join("; ", setters)}." + (others.Count > 0 ? $" Also: {string.Join("; ", others)}." : "");

        // "<status>. <advice>": the dialog shows the status as the headline and the advice under it
        string rec = (grade, why) switch
        {
            ("A", _) => "Qualified. No adjustments needed.",
            ("B", "simpler") => "Qualified. Remove the unsupported term.",
            ("B", "correlation") => "Qualified. More samples would improve precision.",
            ("B", "models") => "Qualified. One other structure fits as well.",
            ("B", "ranges") => "Qualified. Moderate precision.",
            ("B", _) => setters.Count > 0 && checks.FirstOrDefault(c => c.Cap == "B") is { } first
                ? $"Qualified. {first.Criterion}: {first.Measured}."   // the one minor issue, named
                : "Qualified. Minor notes.",
            ("C", "models") => "Conditionally qualified. Other structures fit as well: confirm the layer structure.",
            ("C", "ranges") => "Conditionally qualified. Weakly determined: add samples.",
            ("C", "thin") => "Conditionally qualified. Top film too thin for its index: fix its optical constants.",
            ("C", "better") => "Conditionally qualified. A tested term improves the fit.",
            ("C", "depol") => "Conditionally qualified. Depolarized data: add non-uniformity or backside.",
            ("C", "absorption") => "Conditionally qualified. Strong absorption: use a Tauc-Lorentz model.",
            ("C", _) => "Conditionally qualified. Some parameters undetermined.",
            ("D", "unphysical") => "Not qualified. Unphysical values.",
            ("D", "better") => "Not qualified. A tested change improves the fit substantially.",
            ("D", _) => "Not qualified. Marginal fit: check the sample or the structure.",
            _ => "Not qualified. Poor fit: revise the structure or substrate.",
        };
        bool newModel = grade is "D" or "F";
        return (grade, rec, newModel, checks, basis);
    }

    /// <summary>
    /// The 90 % confidence range of each film's n and k at every wavelength, from the posterior of the fit's parameters.
    /// Target: p(θ | data) ∝ exp(−Δχ²(θ)/2σ²) inside the parameter bounds and with k ≥ −<see cref="ModelReportMath.NegativeKFail"/>
    /// (the physical-values limit), where Δχ² comes from the RMSE and
    /// σ² = χ²_min/(N − M) — the scaling the error bars use, so a set that fits badly is improbable. Sampled by adaptive
    /// Metropolis (Markov-chain Monte Carlo): from the fitted solution, steps θ' = θ + ε·A·z (z ~ N(0, I)) with A from the
    /// fit's covariance (every fitted parameter, thickness included, with its correlations), ε tuned to ~30 % acceptance,
    /// then A re-learned from the chain itself so the steps follow a curved valley the covariance cannot describe. The
    /// band is the 5th–95th percentile of n and k over the chain at each wavelength (pointwise 90 %); linear in the
    /// parameters, it is the plain covariance answer. Within the chosen model. Deterministic. The rig's models are
    /// perturbed in place and restored exactly.
    /// </summary>
    private static List<NkBand> MonteCarloNkBands(ValidationRig rig, IReadOnlyDictionary<string, double> errors,
        (string[] Names, double[,] Rho)? corr, CancellationToken ct)
    {
        var bands = new List<NkBand>();
        if (corr is not { } c || c.Names.Length == 0) return bands;
        double[] dataWl = rig.Msa ? rig.Samples.FirstOrDefault(x => x.Data != null)?.Data?.Wavelengths : rig.SingleData?.Wavelengths;
        if (dataWl is not { Length: > 0 }) return bands;

        var primary = rig.Primary;
        var meta = Optimize.CollectAllParamsForModel(primary);
        var metas = rig.Models.Select(Optimize.CollectAllParamsForModel).ToList();
        // Every fitted variable: a shared one is every model's copy, moving together; a joint fit's per-sample one
        // ("<key> [<label>]") is that sample's own copy, whose spread (a per-sample thickness) widens the shared optics' band.
        var idx = new List<int>();
        var refList = new List<Parameter[]>();
        var leadList = new List<Parameter>();
        for (int i = 0; i < c.Names.Length; i++)
        {
            if (!errors.TryGetValue(c.Names[i], out var e) || !(e > 0) || !double.IsFinite(e)) continue;
            if (!c.Names[i].Contains('['))
            {
                if (!meta.TryGetValue(c.Names[i], out var fp)) continue;
                idx.Add(i);
                leadList.Add(fp.Ref);
                refList.Add(metas.Select(m => m.TryGetValue(c.Names[i], out var f) ? f.Ref : null).Where(p => p != null).ToArray());
            }
            else if (SampleVariable(rig, metas, c.Names[i]) is { } own)
            {
                idx.Add(i);
                leadList.Add(own);
                refList.Add(new[] { own });
            }
        }
        if (idx.Count == 0) return bands;

        var films = new List<int>();
        for (int li = 0; li < primary.Layers.Count; li++)
        {
            var layer = primary.Layers[li];
            if (layer.IsSubstrate || layer.Material is EMAModel { IsRoughness: true }) continue;
            if (idx.Any(i => !c.Names[i].Contains('[') && meta[c.Names[i]].LayerIndex == li && !ReferenceEquals(meta[c.Names[i]].Ref, layer.Thickness)))
                films.Add(li);
        }

        if (films.Count == 0) return bands;

        int n = idx.Count;
        var refs = refList.ToArray();
        var lead = leadList.ToArray();
        var v0 = lead.Select(p => p.Value).ToArray();
        var sigma = idx.Select(i => errors[c.Names[i]] / Optimize.Confidence90).ToArray();

        // the fit's covariance Σ = D·ρ·D, as a step matrix A with A·Aᵀ = Σ (eigen square root: exact degeneracies are fine)
        var cov = new double[n, n];
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
                cov[a, b] = sigma[a] * sigma[b] * (a == b ? 1.0 : (double.IsFinite(c.Rho[idx[a], idx[b]]) ? c.Rho[idx[a], idx[b]] : 0));
        var stepA = SqrtPsd(cov);

        double wMin = dataWl.Min(), wMax = dataWl.Max();
        const int Pts = 60;
        var wl = Enumerable.Range(0, Pts).Select(i => wMin + (wMax - wMin) * i / (Pts - 1)).Append(632.8).ToArray();

        // likelihood: Δχ²/σ² from the RMSE, σ² = χ²_min/dof with the error bars' floor for a near-perfect fit
        double rmse0 = rig.CurrentMse();
        int rows = ResidualRows(rig);
        int dof = Math.Max(1, rows - c.Names.Length);
        double chi2Min = rows * Math.Pow(rmse0 / 1000.0, 2);
        double sigma2 = Optimize.ErrorBarChi2(chi2Min) / dof;
        // An exact fit (RMSE 0) still has the error bars' floor; without residual rows there is no likelihood to sample, and
        // a flat one would spread the band over the whole bounds: no band.
        if (!(double.IsFinite(rmse0) && rows > 0 && sigma2 > 0)) return bands;
        double LogLikelihood(double rmse) => !double.IsFinite(rmse) ? double.NegativeInfinity
            : -0.5 * rows * (Math.Pow(rmse / 1000.0, 2) - chi2Min / rows) / sigma2;

        var rng = new Random(12345);
        double Gauss()
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        }

        void SetAll(double[] th)
        {
            for (int i = 0; i < n; i++)
                foreach (var p in refs[i]) p.SetValueSilently(th[i]);
        }

        // log posterior and n,k of a parameter set; −∞ outside the bounds, unphysical (k < 0) or not computable
        (double LogP, Dictionary<int, (double[] N, double[] K)> Nk) Evaluate(double[] th)
        {
            for (int i = 0; i < n; i++)
                if (th[i] < lead[i].Min || th[i] > lead[i].Max) return (double.NegativeInfinity, null);
            SetAll(th);
            double ll;
            try { ll = LogLikelihood(rig.CurrentMse()); }
            catch { return (double.NegativeInfinity, null); }
            if (double.IsNegativeInfinity(ll)) return (ll, null);
            var nk = new Dictionary<int, (double[] N, double[] K)>();
            foreach (var li in films)
            {
                try
                {
                    var (nn, kk) = ComputeLayerNkWithContext(primary, li, wl);
                    // k down to the physical-values limit: a fit a hair below zero (a negligible negative term) can move
                    if (!nn.All(double.IsFinite) || !kk.All(double.IsFinite) || kk.Any(v => v < -ModelReportMath.NegativeKFail))
                        return (double.NegativeInfinity, null);
                    nk[li] = (nn, kk);
                }
                catch
                {
                    return (double.NegativeInfinity, null);
                }
            }

            return (ll, nk);
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var cur = (double[])v0.Clone();
        var (curLogP, curNk) = Evaluate(cur);
        if (curNk == null) return bands;   // the fit itself is outside the allowed region (unphysical k): no band, not a frozen chain
        double eps = 2.38 / Math.Sqrt(n);   // the optimal random-walk scale for a Gaussian target, relative to Σ
        var samples = new List<Dictionary<int, (double[] N, double[] K)>>();
        var history = new List<double[]>();
        int accepted = 0, tried = 0;

        bool Step(bool record)
        {
            var z = new double[n];
            for (int i = 0; i < n; i++) z[i] = Gauss();
            var prop = new double[n];
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                for (int j = 0; j < n; j++) s += stepA[i, j] * z[j];
                prop[i] = cur[i] + eps * s;
            }

            var (lp, nk) = Evaluate(prop);
            tried++;
            bool take = nk != null && (lp >= curLogP || rng.NextDouble() < Math.Exp(lp - curLogP));
            if (take) { cur = prop; curLogP = lp; curNk = nk; accepted++; }
            history.Add((double[])cur.Clone());
            if (record) samples.Add(curNk);
            return take;
        }

        // burn-in: tune ε to ~30 % acceptance in blocks of 50 (the chain is not recorded while it adapts)
        void Tune(int steps)
        {
            for (int s = 0; s < steps && clock.Elapsed.TotalSeconds < McmcSeconds; s += 50)
            {
                accepted = tried = 0;
                for (int k = 0; k < 50; k++) { ct.ThrowIfCancellationRequested(); Step(false); }
                double rate = tried > 0 ? (double)accepted / tried : 0;
                eps *= rate < 0.05 ? 0.35 : rate < 0.15 ? 0.6 : rate > 0.5 ? 1.6 : rate > 0.4 ? 1.2 : 1.0;
                eps = Math.Clamp(eps, 1e-6, 10);
            }
        }

        try
        {
            Tune(BurnInSteps);
            // adaptive Metropolis: learn the step shape from the chain's own spread (a curved valley the linear covariance
            // misses), when the chain has moved enough to estimate it
            if (history.Count >= 100)
            {
                var recent = history.Skip(history.Count / 2).ToList();
                var learned = EmpiricalCovariance(recent);
                bool moved = Enumerable.Range(0, n).Any(i => learned[i, i] > 0);
                if (moved)
                {
                    for (int i = 0; i < n; i++) learned[i, i] += 1e-6 * sigma[i] * sigma[i];   // keep every direction open
                    stepA = SqrtPsd(learned);
                    eps = 2.38 / Math.Sqrt(n);
                    Tune(BurnInSteps / 2);
                }
            }

            // the chain proper: fixed proposal (detailed balance), every state recorded
            accepted = tried = 0;
            for (int s = 0; s < SampleSteps && clock.Elapsed.TotalSeconds < McmcSeconds; s++)
            {
                ct.ThrowIfCancellationRequested();
                Step(true);
            }
        }
        finally
        {
            SetAll(v0);
        }

        if (samples.Count == 0) samples.Add(curNk);

        static double Pct(List<double> v, double q)
        {
            var s = v.OrderBy(x => x).ToArray();
            double pos = q * (s.Length - 1);
            int i = (int)Math.Floor(pos);
            return i + 1 < s.Length ? s[i] + (pos - i) * (s[i + 1] - s[i]) : s[^1];
        }

        foreach (var li in films)
        {
            var (bestN, bestK) = ComputeLayerNkWithContext(primary, li, wl);
            var nCol = Enumerable.Range(0, Pts + 1).Select(j => samples.Select(x => x[li].N[j]).ToList()).ToArray();
            var kCol = Enumerable.Range(0, Pts + 1).Select(j => samples.Select(x => x[li].K[j]).ToList()).ToArray();
            // effective sample size from the autocorrelation of n at 633 nm
            int ess = EffectiveSampleSize(nCol[Pts]);
            bands.Add(new NkBand(ReportLayerName(primary, li), wl.Take(Pts).ToArray(),
                bestN.Take(Pts).ToArray(), nCol.Take(Pts).Select(col => Pct(col, 0.05)).ToArray(), nCol.Take(Pts).Select(col => Pct(col, 0.95)).ToArray(),
                bestK.Take(Pts).ToArray(), kCol.Take(Pts).Select(col => Pct(col, 0.05)).ToArray(), kCol.Take(Pts).Select(col => Pct(col, 0.95)).ToArray(),
                bestN[Pts], Pct(nCol[Pts], 0.05), Pct(nCol[Pts], 0.95), ess));
        }

        return bands;
    }

    /// <summary>The parameter behind a joint fit's per-sample variable ("Thickness.Layer2 [wafer B]", OptimizeMSA's name): that
    /// key in the sample with that label ("Sample{i}" when it has none). Null when it can't be told: no such key, or two
    /// samples share the label.</summary>
    private static Parameter SampleVariable(ValidationRig rig, List<Dictionary<string, FitParameter>> metas, string name)
    {
        if (!rig.Msa) return null;
        int open = name.LastIndexOf(" [", StringComparison.Ordinal);
        if (open <= 0 || !name.EndsWith(']')) return null;
        string key = name[..open], label = name[(open + 2)..^1];
        var hits = Enumerable.Range(0, rig.Samples.Count)
            .Where(i => (string.IsNullOrWhiteSpace(rig.Samples[i].Label) ? $"Sample{i}" : rig.Samples[i].Label) == label).ToList();
        return hits.Count == 1 && hits[0] < metas.Count && metas[hits[0]].TryGetValue(key, out var fp) ? fp.Ref : null;
    }

    /// <summary>A layer's name in the report, with its number when another layer has the same name ("SiO2 (L3)"): each film
    /// gets its own criteria rows, index band and correlation alert.</summary>
    private static string ReportLayerName(ModelObject m, int li)
    {
        string clean = CleanLayerName(m.Layers[li].Name);
        bool shared = m.Layers.Where((l, i) => i != li && CleanLayerName(l.Name) == clean).Any();
        return shared ? $"{m.Layers[li].Name} (L{LayerFactory.DisplayNumber(m, li)})" : m.Layers[li].Name;   // the number users see
    }

    /// <summary>The layer a <see cref="ReportLayerName"/> names; -1 when none.</summary>
    private static int ReportLayerIndex(ModelObject m, string name)
    {
        for (int i = 0; i < m.Layers.Count; i++)
            if (ReportLayerName(m, i) == name) return i;
        return -1;
    }

    /// <summary>Markov-chain lengths: adaptation steps (each phase), recorded steps, and the time budget per report.</summary>
    private const int BurnInSteps = 400, SampleSteps = 1600;
    private const double McmcSeconds = 2.5;

    /// <summary>A symmetric positive semi-definite matrix's square root A (A·Aᵀ = M) by its eigen decomposition (negative
    /// eigenvalues from round-off clipped to zero).</summary>
    private static double[,] SqrtPsd(double[,] m)
    {
        int n = m.GetLength(0);
        var evd = MathNet.Numerics.LinearAlgebra.Matrix<double>.Build.DenseOfArray(m).Evd(MathNet.Numerics.LinearAlgebra.Symmetricity.Symmetric);
        var a = evd.EigenVectors * MathNet.Numerics.LinearAlgebra.Matrix<double>.Build.DiagonalOfDiagonalArray(
            evd.EigenValues.Select(z => Math.Sqrt(Math.Max(0, z.Real))).ToArray());
        var r = new double[n, n];
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) r[i, j] = a[i, j];
        return r;
    }

    /// <summary>The sample covariance of parameter vectors.</summary>
    private static double[,] EmpiricalCovariance(List<double[]> xs)
    {
        int n = xs[0].Length, m = xs.Count;
        var mean = new double[n];
        foreach (var x in xs) for (int i = 0; i < n; i++) mean[i] += x[i] / m;
        var c = new double[n, n];
        foreach (var x in xs)
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    c[i, j] += (x[i] - mean[i]) * (x[j] - mean[j]) / Math.Max(1, m - 1);
        return c;
    }

    /// <summary>Effective sample size of a Markov chain's series: N / (1 + 2 Σ ρ_k), the autocorrelation summed until it
    /// first drops below 0.05.</summary>
    private static int EffectiveSampleSize(List<double> v)
    {
        int m = v.Count;
        if (m < 4) return m;
        double mean = v.Average(), var0 = v.Sum(x => (x - mean) * (x - mean)) / m;
        if (!(var0 > 0)) return 1;   // the chain never moved
        double tau = 1;
        for (int k = 1; k < m / 2; k++)
        {
            double s = 0;
            for (int i = 0; i + k < m; i++) s += (v[i] - mean) * (v[i + k] - mean);
            double rho = s / ((m - k) * var0);
            if (rho < 0.05) break;
            tau += 2 * rho;
        }

        return Math.Max(1, (int)Math.Round(m / tau));
    }

    /// <summary>The residual rows behind the rig's RMSE (N, C, S × wavelengths × angles, + depolarization when fitted),
    /// all samples together for a multi-sample rig: a 0-iteration fit of each counts them.</summary>
    private static int ResidualRows(ValidationRig rig)
    {
        try
        {
            if (!rig.Msa)
            {
                var o = new Optimize(rig.SingleData, ModelClone.DeepClone(rig.SingleModel), maxIter: 0, useRangeFilter: rig.UseRange);
                o.RunFit();
                return o.LastFitRows;
            }

            int rows = 0;
            foreach (var smp in rig.Samples.Where(x => !x.IsIntensity && x.Data != null && x.Model != null))
            {
                var o = new Optimize(smp.Data, ModelClone.DeepClone(smp.Model), maxIter: 0, useRangeFilter: rig.UseRange);
                o.RunFit();
                rows += o.LastFitRows;
            }

            return rows;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Thickness uniqueness: RMSE against each fitted film thickness (up to two films) over ±40 %, with every other
    /// parameter refit at each fixed thickness (warm-started from the neighbouring point, outward from the solution) —
    /// an eval-only sweep with everything else frozen makes the minimum look sharper than it is. Several near-equal
    /// minima (fringe-order ambiguity) become a finding. Single-sample rigs only: the joint multi-sample report has no
    /// thickness scans (it judges every sample's thickness on its error bars), and each sample's own report is single.
    /// </summary>
    private List<ThicknessScan> ScanThicknesses(ValidationRig rig, double convergedMse, List<ModelFinding> findings,
        Action<string> progress, CancellationToken ct)
    {
        var scans = new List<ThicknessScan>();
        var baseline = rig.Serialize();
        var primary = rig.Primary;
        var names = Optimize.CollectAllParamsForModel(primary)
            .Where(kv => kv.Value.Ref.Fit && kv.Value.LayerIndex >= 0 && kv.Value.LayerIndex < primary.Layers.Count
                         && ReferenceEquals(kv.Value.Ref, primary.Layers[kv.Value.LayerIndex].Thickness)
                         && primary.Layers[kv.Value.LayerIndex].Material is not EMAModel { IsRoughness: true })
            .Select(kv => (kv.Key, ReportLayerName(primary, kv.Value.LayerIndex), kv.Value.LayerIndex)).Take(2).ToList();

        // n,k at 633 nm of the scanned film in the refit model at each point: the index range is the spread over the
        // points inside the thickness range (nonlinear, unlike the linearized Monte Carlo band).
        (double N, double K) Nk(int li)
        {
            try
            {
                var (n, k) = ComputeLayerNkWithContext(rig.SingleModel, li, new[] { 632.8 });
                return (n[0], k[0]);
            }
            catch
            {
                return (double.NaN, double.NaN);
            }
        }

        foreach (var (name, layerName, layerIdx) in names)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"Thickness uniqueness: {layerName}…");
            rig.Restore(baseline);
            var p0 = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
            double x0 = p0.Value;
            if (!(x0 > 0)) continue;
            double lo = Math.Max(p0.Min, 0.6 * x0), hi = Math.Min(p0.Max, 1.4 * x0);
            if (!(hi > lo)) continue;
            bool othersFree = Optimize.CollectAllParamsForModel(rig.SingleModel).Count(kv => kv.Value.Ref.Fit) > 1;

            const int Pts = 33;
            var xs0 = Enumerable.Range(0, Pts).Select(i => lo + (hi - lo) * i / (Pts - 1)).ToArray();
            var ms0 = new double[Pts];
            var ns0 = new double[Pts];
            var ks0 = new double[Pts];
            var states = new List<string>[Pts];   // each point's refit model, to restart a stalled neighbour from
            int start = Array.IndexOf(xs0, xs0.OrderBy(x => Math.Abs(x - x0)).First());
            foreach (int dir in new[] { +1, -1 })
            {
                rig.Restore(baseline);
                var p = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
                p.Fit = false;
                for (int i = dir > 0 ? start : start - 1; i >= 0 && i < Pts; i += dir)
                {
                    ct.ThrowIfCancellationRequested();
                    p.Value = xs0[i];
                    ms0[i] = othersFree ? rig.Fit(20).Mse : rig.CurrentMse();
                    (ns0[i], ks0[i]) = Nk(layerIdx);
                    states[i] = rig.Serialize();
                }
            }

            // A refit that stalls shows as a spike above both neighbours: refit it from the better neighbour's solution.
            // A real barrier between two thickness solutions stays a barrier; a stalled refit drops (1L-17: a spike at
            // 3.15 nm next to the lowest point squeezed the range to ±1e-5 nm).
            if (othersFree)
                for (int i = 1; i < Pts - 1; i++)
                {
                    if (!(ms0[i] > ms0[i - 1] && ms0[i] > ms0[i + 1])) continue;
                    int nb = ms0[i - 1] <= ms0[i + 1] ? i - 1 : i + 1;
                    rig.Restore(states[nb]);
                    var p = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
                    p.Fit = false;
                    p.Value = xs0[i];
                    double again = rig.Fit(20).Mse;
                    if (again < ms0[i])
                    {
                        ms0[i] = again;
                        (ns0[i], ks0[i]) = Nk(layerIdx);
                        states[i] = rig.Serialize();
                    }
                }

            // A minimum at the end of the scan is not bracketed (the fit stopped short of it): continue that way,
            // warm-started, until the RMSE has risen past the range level, within the bound and twice the span. Only
            // while the curve still clearly falls into the edge: a flat valley (two fully correlated thicknesses) whose
            // lowest point lands on the edge by round-off stays open on both sides.
            var xsL = xs0.ToList();
            var msL = ms0.ToList();
            var nsL = ns0.ToList();
            var ksL = ks0.ToList();
            var statesL = states.ToList();
            double step = (hi - lo) / (Pts - 1);
            foreach (int dir in new[] { +1, -1 })
            {
                int edge = dir > 0 ? xsL.Count - 1 : 0;
                if (msL.IndexOf(msL.Min()) != edge) continue;
                int inner = edge - dir;
                if (inner < 0 || inner >= msL.Count || !(msL[edge] < (1 - ScanEdgeFallFraction) * msL[inner])) continue;
                rig.Restore(statesL[edge]);
                var p = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
                p.Fit = false;
                double x = xsL[edge];
                for (int k = 0; k < 2 * (Pts - 1); k++)
                {
                    x += dir * step;
                    if (x < Math.Max(p0.Min, 1e-3) || x > p0.Max) break;
                    ct.ThrowIfCancellationRequested();
                    p.Value = x;
                    double y = othersFree ? rig.Fit(20).Mse : rig.CurrentMse();
                    var (n2, k2) = Nk(layerIdx);
                    var st = rig.Serialize();
                    if (dir > 0) { xsL.Add(x); msL.Add(y); nsL.Add(n2); ksL.Add(k2); statesL.Add(st); }
                    else { xsL.Insert(0, x); msL.Insert(0, y); nsL.Insert(0, n2); ksL.Insert(0, k2); statesL.Insert(0, st); }
                    if (y > ThicknessRangeFactor * msL.Min()) break;   // risen past the range level: bracketed
                }
            }

            var xs = xsL.ToArray();
            var ms = msL.ToArray();
            var ns = nsL.ToArray();
            var ks = ksL.ToArray();
            int count = xs.Length;
            int best = Array.IndexOf(ms, ms.Min());

            // the refit model of the scanned point nearest x: later refits start from it, not from the baseline (a
            // start far down a correlated valley stalls)
            List<string> NearestState(double x)
            {
                int bi = -1;
                for (int i = 0; i < xsL.Count; i++)
                    if (statesL[i] != null && (bi < 0 || Math.Abs(xsL[i] - x) < Math.Abs(xsL[bi] - x))) bi = i;
                return bi >= 0 ? statesL[bi] : baseline;
            }

            // A sharp minimum crosses the 10 % level within one grid step: refine around it so the range is not set by
            // the grid spacing (refits warm-started from the solution).
            var px = xs.ToList();
            var py = ms.ToList();
            var pn = ns.ToList();
            var pk = ks.ToList();
            bool sharp = (best > 0 && ms[best - 1] > ThicknessRangeFactor * ms[best])
                         || (best < count - 1 && ms[best + 1] > ThicknessRangeFactor * ms[best]);
            if (sharp && othersFree)
            {
                double a = xs[Math.Max(0, best - 1)], b = xs[Math.Min(count - 1, best + 1)];
                foreach (int dir in new[] { +1, -1 })
                {
                    rig.Restore(NearestState(xs[best]));
                    var p = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
                    p.Fit = false;
                    for (int j = 1; j <= 8; j++)
                    {
                        double x = xs[best] + dir * j / 9.0 * (dir > 0 ? b - xs[best] : xs[best] - a);
                        if (x <= a || x >= b) continue;
                        p.Value = x;
                        px.Add(x);
                        py.Add(rig.Fit(20).Mse);
                        var (n1, k1) = Nk(layerIdx);
                        pn.Add(n1);
                        pk.Add(k1);
                    }
                }

                var order = Enumerable.Range(0, px.Count).OrderBy(i => px[i]).ToArray();
                px = order.Select(i => px[i]).ToList();
                py = order.Select(i => py[i]).ToList();
                pn = order.Select(i => pn[i]).ToList();
                pk = order.Select(i => pk[i]).ToList();
            }

            var (rLo, rHi, openLo, openHi) = FitDiffRange(px, py);

            // The plot shows the range plus half its width on each side: resample that window to ~36 points so the
            // curve (and the range edges) are well resolved there — refits warm-started outward from the minimum.
            // The range can shrink once resolved, so repeat (at most 3 passes) until the final window holds 30+ points.
            const int ViewPts = 36;
            for (int pass = 0; pass < 3 && rHi > rLo; pass++)
            {
                double rw = rHi - rLo;
                double va = Math.Max(px[0], rLo - rw / 2), vb = Math.Min(px[^1], rHi + rw / 2);
                if (!(vb > va) || px.Count(x => x >= va && x <= vb) >= 30) break;
                {
                    double xBest = px[py.IndexOf(py.Min())];
                    var targets = Enumerable.Range(0, ViewPts).Select(i => va + (vb - va) * i / (ViewPts - 1))
                        .Where(x => px.All(e => Math.Abs(e - x) > 0.01 * (vb - va))).ToList();
                    foreach (var side in new[] { targets.Where(x => x >= xBest).OrderBy(x => x), targets.Where(x => x < xBest).OrderByDescending(x => x) })
                    {
                        rig.Restore(NearestState(xBest));
                        var p = Optimize.CollectAllParamsForModel(rig.SingleModel)[name].Ref;
                        p.Fit = false;
                        foreach (double x in side)
                        {
                            ct.ThrowIfCancellationRequested();
                            p.Value = x;
                            px.Add(x);
                            py.Add(othersFree ? rig.Fit(20).Mse : rig.CurrentMse());
                            var (n2, k2) = Nk(layerIdx);
                            pn.Add(n2);
                            pk.Add(k2);
                        }
                    }

                    var ord = Enumerable.Range(0, px.Count).OrderBy(i => px[i]).ToArray();
                    px = ord.Select(i => px[i]).ToList();
                    py = ord.Select(i => py[i]).ToList();
                    pn = ord.Select(i => pn[i]).ToList();
                    pk = ord.Select(i => pk[i]).ToList();
                    (rLo, rHi, openLo, openHi) = FitDiffRange(px, py);
                }
            }

            int pb = py.IndexOf(py.Min());
            scans.Add(new ThicknessScan(layerName, px.ToArray(), py.ToArray(), px[pb], rLo, rHi, openLo, openHi,
                pn.ToArray(), pk.ToArray()));

            // The fit stopped short: with everything else refit, another thickness fits clearly better (1L-17: the AI's
            // 2.26 nm at RMSE 2.91, 3.17 nm at 2.52). Say so, with the fix (the grade is still judged on the fit as it is).
            if (py[pb] < BetterThicknessFactor * convergedMse && Math.Abs(px[pb] - x0) > 1e-6 * Math.Max(1, x0))
                findings.Add(new ModelFinding(ReportCategory.FitQuality, 1,
                    $"Better fit at another thickness: {FriendlyParameterName(name)}",
                    $"With every other parameter refit, {px[pb]:0.##} nm reaches RMSE {py[pb]:F2}; the fit stopped at {x0:0.##} nm " +
                    $"(RMSE {convergedMse:F2}). Set the thickness to {px[pb]:0.##} nm and fit.",
                    new ReportAction(ReportActionKind.SetParameterValue, name, Value: px[pb]))
                {
                    Measured = $"{px[pb]:0.##} nm: RMSE {py[pb]:F2} vs {convergedMse:F2}",
                });

            double gmin = ms[best];
            var distinct = new List<double>();
            for (int i = 1; i < count - 1; i++)
                if (ms[i] <= ms[i - 1] && ms[i] <= ms[i + 1] && ms[i] <= 1.1 * gmin && distinct.All(d => Math.Abs(d - xs[i]) > 0.02 * x0))
                    distinct.Add(xs[i]);
            if (distinct.Count >= 2)
                findings.Add(new ModelFinding(ReportCategory.Reliability, 1,
                    $"Multiple thickness solutions: {FriendlyParameterName(name)}",
                    $"Near-equally good fits exist at {string.Join(", ", distinct.Select(d => d.ToString("F1")))} nm " +
                    "(interference fringe-order ambiguity). Add another angle of incidence or a wider wavelength " +
                    "range to select the true solution.", null)
                {
                    Measured = $"{string.Join(" / ", distinct.Select(d => d.ToString("F1")))} nm",
                });
        }

        rig.Restore(baseline);
        return scans;
    }

    /// <summary>The thickness range is where the RMSE stays within this factor of its minimum (user rule: 10 %).</summary>
    private const double ThicknessRangeFactor = 1.10;

    /// <summary>A thickness whose refit RMSE is below this factor of the converged fit's means the fit stopped short.</summary>
    private const double BetterThicknessFactor = 0.98;

    /// <summary>A scan's lowest point on its edge is followed past the edge only when it is this fraction below its
    /// neighbour (the curve still falls into the edge); flatter is a correlated valley, left open.</summary>
    private const double ScanEdgeFallFraction = 0.005;

    /// <summary>The interval around the minimum of a scanned curve where the RMSE stays within
    /// <see cref="ThicknessRangeFactor"/> of its minimum, linearly interpolated at the crossings. Open on a side when the
    /// curve is still inside at the scan's end.</summary>
    private static (double Lo, double Hi, bool OpenLo, bool OpenHi) FitDiffRange(List<double> x, List<double> y)
    {
        int b = y.IndexOf(y.Min());
        double level = ThicknessRangeFactor * y[b];
        double lo = x[0], hi = x[^1];
        bool openLo = true, openHi = true;
        for (int i = b; i > 0; i--)
            if (y[i - 1] > level)
            {
                lo = x[i - 1] + (level - y[i - 1]) / (y[i] - y[i - 1]) * (x[i] - x[i - 1]);
                openLo = false;
                break;
            }

        for (int i = b; i < y.Count - 1; i++)
            if (y[i + 1] > level)
            {
                hi = x[i] + (level - y[i]) / (y[i + 1] - y[i]) * (x[i + 1] - x[i]);
                openHi = false;
                break;
            }

        return (lo, hi, openLo, openHi);
    }

    /// <summary>True unless <paramref name="key"/> belongs to an oscillator with a parameter the data determines: an
    /// oscillator stays (all parameters free) when any of its parameters is determined.</summary>
    private static bool OscillatorAllWeak(ModelObject m, Dictionary<string, Optimization.FitParameter> meta, string key,
        HashSet<string> weak)
    {
        if (!meta.TryGetValue(key, out var fp) || fp.LayerIndex < 0 || fp.LayerIndex >= m.Layers.Count) return true;
        foreach (var mat in EnumerateMaterialsDeep(m.Layers[fp.LayerIndex].Material))
        {
            if (mat is not OscillatorModel o) continue;
            var osc = o.Params.Oscillators.FirstOrDefault(x => x.Parameters.Any(q => ReferenceEquals(q, fp.Ref)));
            if (osc == null) continue;
            return osc.Parameters.Where(q => q.Fit).All(q =>
            {
                var k = meta.FirstOrDefault(kv => ReferenceEquals(kv.Value.Ref, q)).Key;
                return k == null || weak.Contains(k);
            });
        }

        return true;
    }

    /// <summary>A friendly parameter name without its layer's name ("Thickness (L2)"): the summary's short form.</summary>
    private string ShortParameterName(string key) => ShortName(FriendlyParameterName(key));

    /// <summary>A parameter for the criteria table: its name and its layer, "C (Cauchy film)", "Thickness (SiNx)".</summary>
    private string LimitName(string key)
    {
        string friendly = FriendlyParameterName(key);
        int i = friendly.LastIndexOf(" — ", StringComparison.Ordinal);
        if (i < 0) return friendly;
        string name = System.Text.RegularExpressions.Regex.Replace(friendly[(i + 3)..], @"\s*\(L\d+\)$", "");
        return $"{name} ({CleanLayerName(friendly[..i])})";
    }

    private static string ShortName(string friendly)
    {
        int i = friendly.LastIndexOf(" — ", StringComparison.Ordinal);
        return i >= 0 ? friendly[(i + 3)..] : friendly;
    }

    /// <summary>"Amp.2:Eg.2 = 0.999": the strongest correlations (|ρ| ≥ 0.9, top 3; else the top 2) among pairs touching
    /// the given parameters. A parameter of another layer says so: the roughness as "Rough", others with ".L&lt;n&gt;".</summary>
    private static string CorrelatedPairs(ModelObject primary, (string[] Names, double[,] Rho)? corrMatrix,
        Func<string, bool> involves, int alertLayer = -1)
    {
        var meta = Optimize.CollectAllParamsForModel(primary);
        string Name(string key)
        {
            if (!meta.TryGetValue(key, out var fp) || fp.LayerIndex < 0 || fp.LayerIndex == alertLayer
                || fp.LayerIndex >= primary.Layers.Count) return CompactName(key);
            var l = primary.Layers[fp.LayerIndex];
            if (l.Material is EMAModel { IsRoughness: true } && ReferenceEquals(fp.Ref, l.Thickness)) return "Rough";
            return $"{CompactName(key)}.L{fp.LayerIndex}";
        }

        if (corrMatrix is not { } c) return "";
        var list = new List<(string, double)>();
        for (int i = 0; i < c.Names.Length; i++)
            for (int j = i + 1; j < c.Names.Length; j++)
            {
                if (c.Names[i].Contains('[') || c.Names[j].Contains('[')) continue;
                if (!involves(c.Names[i]) && !involves(c.Names[j])) continue;
                double r = c.Rho[i, j];
                if (double.IsFinite(r)) list.Add(($"{Name(c.Names[i])}:{Name(c.Names[j])}", Math.Abs(r)));
            }

        var top = list.OrderByDescending(t => t.Item2).Where(t => t.Item2 >= 0.9).Take(3).ToList();
        if (top.Count == 0) top = list.OrderByDescending(t => t.Item2).Take(2).ToList();
        return string.Join("   ", top.Select(t => $"{t.Item1} = {t.Item2:0.000}"));
    }

    /// <summary>
    /// The report in a few lines: how good the fit is, the most likely reason when it is not good (missing physics, a
    /// missing layer, the substrate, a non-uniform film), whether the parameters are determined, and what to do about
    /// correlation (more data). Each line carries its one-click fix when there is one.
    /// </summary>
    private List<ReportBullet> BuildReportSummary(double mse, double bandMse, int msaCount, double effFloor, bool dense,
        string detLevel, string detLine, int mightWork, string modelsLine, List<ModelFinding> findings,
        List<ParamDiagnostic> diagnostics, List<string> undetermined, List<string> loose, HashSet<string> insensitive,
        ModelObject primary, (string[] Names, double[,] Rho)? corrMatrix, List<(string Layer, int Level)> detLayers)
    {
        const string CorrInfo = "Check ranges: correlation reduces the specificity of the model.";
        var meta = Optimize.CollectAllParamsForModel(primary);
        string Pairs(Func<string, bool> involves, int alertLayer = -1) => CorrelatedPairs(primary, corrMatrix, involves, alertLayer);

        int LayerIndexOf(string name) => ReportLayerIndex(primary, name);

        var bullets = new List<ReportBullet>();
        string Names(IEnumerable<string> keys)
        {
            var list = keys.Select(ShortParameterName).ToList();
            return list.Count <= 3 ? string.Join(", ", list) : $"{string.Join(", ", list.Take(3))} and {list.Count - 3} more";
        }

        // Unphysical first: everything else was judged on it.
        foreach (var f in findings.Where(f => f.Action?.IsPhysicalityFix == true || f.Title.StartsWith("Unphysical", StringComparison.Ordinal))
                     .DistinctBy(f => f.Title))
            bullets.Add(new ReportBullet(2, f.Title + ".", f.Action));

        // 1. The fit.
        var band = ModelReportMath.BandFor(bandMse, effFloor, dense);
        string fd = msaCount >= 2 ? $"RMSE {mse:F2}, {msaCount} samples at once" : $"RMSE {mse:F2}";
        bullets.Add(band switch
        {
            ModelReportMath.FitBand.Good => new ReportBullet(0, $"Fit quality: good ({fd})."),
            ModelReportMath.FitBand.Fair => new ReportBullet(1, $"Fit quality: fair ({fd})."),
            _ => new ReportBullet(2, $"Fit quality: poor ({fd})."),
        });

        // 2. Why, when it is not good: the best-scoring physics or structure fix, else what is left to check.
        var cause = findings
            .Where(f => f.Category == ReportCategory.Completeness && f.Action is { AddsComplexity: true } && f.Severity >= 1)
            .OrderByDescending(f => f.Severity).FirstOrDefault();
        var depol = findings.FirstOrDefault(f => f.Title.StartsWith("Depolarized data", StringComparison.Ordinal));
        if (cause != null)
            bullets.Add(new ReportBullet(cause.Severity, cause.Title + ".", cause.Action));
        else if (band == ModelReportMath.FitBand.Poor)
            bullets.Add(new ReportBullet(2, depol != null
                ? "No tested correction improves the fit; the data is depolarized: possible non-uniformity or a missing layer."
                : "No tested correction improves the fit: review the layer structure and substrate."));
        else if (band == ModelReportMath.FitBand.Fair)
            bullets.Add(new ReportBullet(1, depol != null
                ? "The data is depolarized: probable thickness non-uniformity across the spot."
                : "No tested correction improves the fit: possible non-uniformity or a missing thin layer."));

        var simplify = findings.FirstOrDefault(f => f.Action is { RemovesComplexity: true } && f.Category == ReportCategory.Completeness);
        if (simplify != null && bullets.Count < 4)
            bullets.Add(new ReportBullet(1, simplify.Title.Replace("Unjustified complexity: ", "Unsupported term: ") + " (removal does not degrade the fit).",
                simplify.Action));

        // 3. How unique the model is (the AI's other candidates), and how determined the answer is (thickness, index).
        if (modelsLine != null)
            bullets.Add(new ReportBullet(mightWork <= 0 ? 0 : mightWork == 1 ? 1 : 2, modelsLine));
        var notSeen = undetermined.Concat(insensitive).Distinct().ToList();
        if (detLevel != null)
        {
            bullets.Add(new ReportBullet(detLevel == "tight" ? 0 : detLevel == "loose" ? 1 : 2, detLine));
            foreach (var (layer, lvl) in detLayers.Where(x => x.Level > 0))
            {
                int li = LayerIndexOf(layer);
                string pairs = Pairs(k => meta.TryGetValue(k, out var fp) && fp.LayerIndex == li, li);
                bullets.Add(new ReportBullet(lvl, $"Correlation alert: {CleanLayerName(layer)}" + (pairs.Length > 0 ? "\n" + pairs : ""),
                    null, CorrInfo));
            }
            // Raw dispersion parameters that trade off do not matter while thickness and index are pinned down; only a
            // term the data does not need is worth a line.
            var removable = findings.FirstOrDefault(f => f.Action?.Kind == ReportActionKind.ResetParameter && notSeen.Contains(f.Action.ParamName));
            if (removable != null)
                bullets.Add(new ReportBullet(1, $"Unsupported term: {ShortParameterName(removable.Action.ParamName)} (removal does not degrade the fit).", removable.Action));
            var addData = findings.FirstOrDefault(f => f.Action?.Kind == ReportActionKind.AddDataForMsa);
            if (detLevel == "wide" && addData != null && MsaFixedKeys is not { Count: > 0 } && msaCount < 2)
                bullets.Add(new ReportBullet(1, "Recommended: add data from another sample to reduce the ranges.", addData.Action));
            return bullets;
        }

        // 3b. Without a thickness scan: the parameters' own error bars.
        if (notSeen.Count > 0)
        {
            var one = notSeen.Count == 1 ? findings.FirstOrDefault(f => f.Action?.ParamName == notSeen[0] && f.Action.Kind == ReportActionKind.ResetParameter) : null;
            bullets.Add(new ReportBullet(2, $"Not determined by the data: {Names(notSeen)}.", one?.Action));
        }
        else if (loose.Count > 0)
        {
            var looseSet = new HashSet<string>(loose, StringComparer.Ordinal);
            string pairs = Pairs(looseSet.Contains);
            bullets.Add(new ReportBullet(1, "Correlation alert" + (pairs.Length > 0 ? "\n" + pairs : $"\n{Names(loose)}"), null, CorrInfo));
        }
        else if (diagnostics.Count > 0)
            bullets.Add(new ReportBullet(0, diagnostics.Count == 1
                ? "The fit parameter is well determined."
                : $"All {diagnostics.Count} fit parameters are well determined."));

        // 4. Correlation that costs precision → more data; else a thickness ambiguity.
        var corr = findings.FirstOrDefault(f => f.Action?.Kind == ReportActionKind.AddDataForMsa);
        var gradCorr = findings.FirstOrDefault(f => f.Title.StartsWith("Correlated with the index gradient", StringComparison.Ordinal));
        var multi = findings.FirstOrDefault(f => f.Title.StartsWith("Multiple thickness solutions", StringComparison.Ordinal));
        if (corr != null)
        {
            var names = corr.Title.Replace("Correlated: ", "").Split(" ↔ ");
            string list = names.Length <= 3 ? string.Join(", ", names.Select(ShortName)) : $"{string.Join(", ", names.Take(3).Select(ShortName))} and {names.Length - 3} more";
            bullets.Add(new ReportBullet(corr.Severity, $"{list} trade off: add data from another sample to separate them.", corr.Action));
        }
        else if (gradCorr != null)
            bullets.Add(new ReportBullet(1, "The index gradient trades off with other parameters: check whether it is needed."));
        else if (multi != null)
            bullets.Add(new ReportBullet(1, "More than one thickness fits: add another angle or sample to pick the right one."));

        return bullets;
    }

    /// <summary>Measured-data noise floor for the report: per sample/angle/channel MAD-of-second-
    /// differences, weight-combined on the RMSE scale. dense=false (assumed floor) when the
    /// data is too sparse to measure one (fewer than DenseMinWavelengths wavelengths).</summary>
    private (double FloorMse, bool Dense) EstimateReportNoiseFloor(ValidationRig rig)
    {
        var sigmas = new List<(double Sigma, double Weight)>();
        bool anyDense = false;

        void AccEll(EllipsometryData d, ModelObject m, double weight)
        {
            if (d?.Wavelengths == null) return;
            var keep = rig.UseRange ? FitWavelengthIndices(d) : null;   // only the points the fit uses
            if ((keep?.Length ?? d.Wavelengths.Length) < ModelReportMath.DenseMinWavelengths) return;
            anyDense = true;
            var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
            foreach (var ang in angles)
            {
                int ai = d.AnglesOfIncidence.IndexOf(ang);
                if (ai < 0) ai = 0;
                void Chan(List<double[]> ch)
                {
                    if (ch == null || ai >= ch.Count || ch[ai] == null) return;
                    var y = keep == null ? ch[ai] : keep.Where(i => i < ch[ai].Length).Select(i => ch[ai][i]).ToArray();
                    double s = ModelReportMath.EstimateChannelNoise(y);
                    if (s > 0) sigmas.Add((s, weight));
                }

                Chan(d.N);
                Chan(d.C);
                Chan(d.S);
                if (m?.IncludeDepolarization == true) Chan(d.Depolarization);
            }
        }

        if (rig.Msa)
        {
            foreach (var s in rig.Samples)
            {
                double w = Math.Max(1e-12, s.FitWeightPercent / 100.0);
                if (s.Data != null) AccEll(s.Data, s.Model, w);
            }
        }
        else
        {
            AccEll(rig.SingleData, rig.SingleModel, 1.0);
        }

        double floor = ModelReportMath.CombineFloors(sigmas);
        return (floor, anyDense && floor > 0);
    }

    /// <summary>The wavelength indices a range-filtered fit of <paramref name="d"/> uses (its range minus the unticked
    /// LEDs, as the optimizer picks them), or null for all of them.</summary>
    private static int[] FitWavelengthIndices(EllipsometryData d)
    {
        var r = d?.SelectedRange;
        if (r == null || !(r.MaxWavelength > r.MinWavelength && r.MinWavelength > 0)) return null;
        var keep = Enumerable.Range(0, d.Wavelengths.Length).Where(i => r.Includes(d.Wavelengths[i])).ToArray();
        return keep.Length > 0 && keep.Length < d.Wavelengths.Length ? keep : null;
    }

    private static (double Rho, string Partner) WorstCorrelation((string[] Names, double[,] Rho)? corr, string name)
    {
        if (corr is not { } c) return (0, null);
        int i = Array.IndexOf(c.Names, name);
        if (i < 0) return (0, null);
        double worst = 0;
        string partner = null;
        for (int j = 0; j < c.Names.Length; j++)
        {
            if (j == i) continue;
            double r = Math.Abs(c.Rho[i, j]);
            if (r > worst) { worst = r; partner = c.Names[j]; }
        }

        return (worst, partner);
    }

    /// <summary>
    /// Union-find clusters over |ρ| ≥ 0.95. Correlation alone is not a problem — a film's thickness and index are
    /// always strongly correlated and both can be well determined — so a cluster is reported only when a member is
    /// not well determined (value under 10× its error bar). The remedy is more data, never a frozen parameter: another
    /// sample (a different thickness separates thickness from index), fit as a multi-sample analysis.
    /// </summary>
    private void AddCorrelationFindings(ModelObject primary, (string[] Names, double[,] Rho)? corr,
        List<ParamDiagnostic> diagnostics, Dictionary<string, double> ratios,
        HashSet<string> insensitive, List<ModelFinding> findings)
    {
        if (corr is not { } c || c.Names.Length < 2) return;

        int n = c.Names.Length;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        void Union(int a, int b) { parent[Find(a)] = Find(b); }

        double worst = 0;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                double r = Math.Abs(c.Rho[i, j]);
                if (r >= 0.95) Union(i, j);
            }

        foreach (var cluster in Enumerable.Range(0, n).GroupBy(Find).Where(g => g.Count() > 1))
        {
            var idx = cluster.Where(i => !c.Names[i].Contains('[') && !insensitive.Contains(c.Names[i])).ToList();
            if (idx.Count < 2) continue;
            var members = idx.Select(i => c.Names[i]).ToList();
            worst = 0;
            foreach (var a in idx)
                foreach (var b in idx)
                    if (a < b) worst = Math.Max(worst, Math.Abs(c.Rho[a, b]));
            bool degenerate = worst >= ModelReportMath.DegenerateRho;   // the error bars themselves are unreliable

            var imprecise = members.Where(m => degenerate || (ratios.TryGetValue(m, out var r) && r < ModelReportMath.WellDeterminedRatio)).ToList();
            if (imprecise.Count == 0) continue;   // correlated, yet each is well determined: fine

            // An index gradient trades off against thickness and index the same way on every sample: more samples do
            // not separate it (user rule), so no add-data suggestion there.
            if (members.Any(IsGradientKey))
            {
                findings.Add(new ModelFinding(ReportCategory.Reliability, degenerate ? 2 : 1,
                    $"Correlated with the index gradient: {string.Join(" ↔ ", members.Select(FriendlyParameterName))}",
                    $"These parameters change the data in nearly the same way (|ρ| = {worst:F3}). More samples will not " +
                    "separate an index gradient; check whether the gradient is needed.", null)
                {
                    Measured = $"{string.Join("↔", members.Take(2).Select(ShortParameterName))} |ρ| {worst:0.000}",
                });
                continue;
            }

            bool msaAlready = Store.Count > 1;
            findings.Add(new ModelFinding(ReportCategory.Reliability, degenerate ? 2 : 1,
                $"Correlated: {string.Join(" ↔ ", members.Select(FriendlyParameterName))}",
                $"These parameters change the data in nearly the same way (|ρ| = {worst:F3}), which inflates the error " +
                $"bars of {string.Join(", ", imprecise.Select(FriendlyParameterName))}. Add data that separates them: " +
                "another sample of the same film with a different thickness, or another spot, fit together with " +
                "thickness per sample" + (msaAlready ? " (more samples, or a wider thickness spread)." : "."),
                new ReportAction(ReportActionKind.AddDataForMsa))
            {
                Measured = $"{string.Join("↔", members.Take(2).Select(ShortParameterName))} |ρ| {worst:0.000}",
            });
        }
    }

    /// <summary>A graded film's gradient parameter (Inhomog, or a Standard grade's top/bottom change).</summary>
    private static bool IsGradientKey(string key)
        => key.StartsWith("Inhomog.", StringComparison.Ordinal) || key.StartsWith("GradTop.", StringComparison.Ordinal)
           || key.StartsWith("GradBot.", StringComparison.Ordinal);

    /// <summary>Add-probes (missing physics) + Occam removals (unjustified physics), each on a
    /// fresh restore of the converged rig, judged by the established variance gates.</summary>
    private void RunCompletenessProbes(ValidationRig rig, double baseMse, bool good,
        List<ModelFinding> findings, Action<string> progress, CancellationToken ct, List<string> tested = null)
    {
        var baseline = rig.Serialize();

        // A good-band fit is already within the instrument's accuracy: an added oscillator, layer or model conversion
        // (several new parameters) would fit noise there (17.9 nm TiN at RMSE 3.8 "needed" a Gaussian). Only
        // single-term complexities are probed.

        double Probe(string label, Action<ModelObject> mutate)
        {
            tested?.Add(ProbeName(label));
            rig.Restore(baseline);
            rig.MutateAll(mutate);
            var r = rig.Fit(40);
            double mse = r.Mse;
            if (mse < baseMse * Math.Sqrt(0.95))   // clearly moving: one extra pass to converge it
                mse = rig.Fit(40).Mse;
            rig.Restore(baseline);
            return mse;
        }

        void AddProbeFinding(string title, double probedMse, string detail, ReportAction action)
        {
            if (good && action?.AddsSeveralParameters == true) return;
            if (!ModelReportMath.ProbePasses(baseMse, probedMse, action?.AddsSeveralParameters == true)) return;
            int sev = ModelReportMath.ProbeSevere(baseMse, probedMse) ? 2 : 1;
            findings.Add(new ModelFinding(ReportCategory.Completeness, sev, title,
                $"{detail} RMSE {baseMse:F2} → {probedMse:F2}.", action) { Measured = $"{title.Replace(" improves the fit", "")} {ProbeCut(baseMse, probedMse)}" });
        }

        var primary = rig.Primary;

        // Top non-roughness film + its dispersive material (through a gradient wrapper).
        int topFilmIdx = -1;
        for (int i = primary.Layers.Count - 1; i >= 1; i--)
        {
            if (primary.Layers[i].Material is EMAModel { IsRoughness: true }) continue;
            topFilmIdx = i;
            break;
        }

        var topMat = topFilmIdx >= 0 ? primary.Layers[topFilmIdx].Material : null;
        if (topMat is GradedModel g0) topMat = g0.Inner;

        // (No "missing absorption at λ" probe: a localized misfit has other causes too — user rule.)

        // ---- Dispersion ladder (the expert's "order of operations" for a Cauchy film) --------
        // Rungs, walked one per auto-correct round: C → kAmp (Urbach extinction) → Exp (k
        // exponent). Escalations: a SEVERE kAmp win, or a large fitted k, recommends converting
        // to a Tauc-Lorentz (band-edge absorber); a sharp INTERIOR misfit spike recommends an
        // oscillator model with a Gaussian there (discrete absorption attenuating the
        // interference oscillations). Conversions are recommendations, not probes — the
        // auto-correct loop refits after applying and ROLLS BACK if the score drops, which makes
        // even a risky model conversion safe to attempt. Extend the ladder by adding rungs here.
        if (topMat is CauchyModel cauchyMat && topFilmIdx >= 0)
        {
            int cLi = topFilmIdx;
            string PN(string p) => $"{p}.Layer{cLi}";

            double LadderProbe(string paramKey)
            {
                return Probe(paramKey, m =>
                {
                    if (Optimize.CollectAllParamsForModel(m).TryGetValue(paramKey, out var fp2))
                        fp2.Ref.Fit = true;
                });
            }

            // D1: the 1/λ⁴ dispersion term.
            if (!cauchyMat.Params.C.Fit)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Probing: Cauchy C term…");
                double probed = LadderProbe(PN("C"));
                AddProbeFinding("Cauchy C term improves the fit", probed,
                    "Freeing the 1/λ⁴ dispersion term significantly improves the fit — the film's dispersion " +
                    "curves more strongly than A + B/λ² allows.",
                    new ReportAction(ReportActionKind.EnableParameterFit, PN("C")));
            }

            // D2: Urbach extinction, with the Tauc-Lorentz escalation on a SEVERE win.
            if (!cauchyMat.Params.kAmp.Fit)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Probing: extinction (kAmp)…");
                double probed = LadderProbe(PN("kAmp"));
                AddProbeFinding("Extinction (k) improves the fit", probed,
                    "The film absorbs: freeing the Urbach extinction amplitude significantly improves the fit.",
                    new ReportAction(ReportActionKind.EnableParameterFit, PN("kAmp")));

                if (ModelReportMath.ProbePasses(baseMse, probed) && ModelReportMath.ProbeSevere(baseMse, probed))
                {
                    findings.Add(new ModelFinding(ReportCategory.Completeness, 1,
                        "Strong absorption — consider a Tauc-Lorentz model",
                        "Extinction explains over half the residual variance; an Urbach tail is a crude stand-in " +
                        "for real band-edge absorption. Converting the Cauchy to a Tauc-Lorentz oscillator model " +
                        "is the physical next step (auto-correct verifies the conversion and rolls it back if it " +
                        "doesn't help).",
                        new ReportAction(ReportActionKind.ConvertCauchyToTaucLorentz, LayerIndex: cLi))
                    {
                        Measured = $"absorption {ProbeCut(baseMse, probed)}",
                    });
                }
            }
            else if (LargestCauchyK(cauchyMat, rig) > ModelReportMath.LargeUrbachK)
            {
                // kAmp already active and the fitted extinction is LARGE: the Urbach tail is
                // carrying real band-edge absorption — same escalation, steady-state evidence.
                findings.Add(new ModelFinding(ReportCategory.Completeness, 1,
                    "Large fitted extinction — consider a Tauc-Lorentz model",
                    $"The fitted Urbach tail reaches k ≈ {LargestCauchyK(cauchyMat, rig):F3} at the UV edge. " +
                    "That much absorption deserves a physical band-edge model (Tauc-Lorentz) instead of an " +
                    "exponential tail.",
                    new ReportAction(ReportActionKind.ConvertCauchyToTaucLorentz, LayerIndex: cLi))
                {
                    Measured = $"Urbach k {LargestCauchyK(cauchyMat, rig):0.000}",
                });
            }

            // D3: the k exponent — only once extinction itself is active.
            if ((cauchyMat.Params.kAmp.Fit || cauchyMat.Params.kAmp.Value > 0) && !cauchyMat.Params.Exp.Fit)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Probing: k exponent…");
                double probed = LadderProbe(PN("Exp"));
                AddProbeFinding("Extinction shape (k exponent) improves the fit", probed,
                    "Freeing the Urbach-tail exponent significantly improves the fit — the absorption edge is " +
                    "steeper or softer than the default.",
                    new ReportAction(ReportActionKind.EnableParameterFit, PN("Exp")));
            }

        }

        bool hasRoughness = primary.Layers.Any(l => l.Material is EMAModel { IsRoughness: true });

        // P2: roughness.
        if (!hasRoughness)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Probing: surface roughness…");
            double probed = Probe("roughness", m => AddPhysicalRoughness(m, 2.0));
            AddProbeFinding("Surface roughness improves the fit", probed,
                "A thin roughness (EMA) layer on top significantly improves the fit — the surface is not ideally smooth.",
                new ReportAction(ReportActionKind.EnableRoughness));
        }

        // P3: thickness non-uniformity.
        if (!primary.ThicknessNonUniformityEnabled
            && primary.Layers.Any(l => !l.IsSubstrate && l.Thickness?.Value > 0))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Probing: thickness non-uniformity…");
            double probed = Probe("tnu", m =>
            {
                m.ThicknessNonUniformityEnabled = true;
                if (m.NonUniformityPercent != null) { m.NonUniformityPercent.Value = 3; m.NonUniformityPercent.Fit = true; }
            });
            AddProbeFinding("Thickness non-uniformity improves the fit", probed,
                "Averaging over a thickness distribution across the spot significantly improves the fit — the film " +
                "thickness varies within the measurement area.",
                new ReportAction(ReportActionKind.EnableNonUniformity));
        }

        // P4: backside reflection (transparent substrate only).
        if (!primary.IncludeBacksideReflection && SubstrateIsTransparent(rig))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Probing: backside reflection…");
            double probed = Probe("backside", m =>
            {
                m.IncludeBacksideReflection = true;
                if (m.BacksidePercent != null) m.BacksidePercent.Fit = true;
            });
            AddProbeFinding("Backside reflection improves the fit", probed,
                "The substrate is transparent; including reflections from its back surface significantly improves the fit.",
                new ReportAction(ReportActionKind.EnableBackside));
        }

        // P5: index grading of the top film.
        if (topFilmIdx >= 0 && primary.Layers[topFilmIdx].Material is not GradedModel
            && primary.Layers[topFilmIdx].Thickness?.Value >= 20)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Probing: index grading…");
            int li = topFilmIdx;
            double probed = Probe("grading", m =>
            {
                if (li < m.Layers.Count && m.Layers[li].Material is not GradedModel)
                {
                    m.Layers[li].Material = new GradedModel(m.Layers[li].Material);
                    ((GradedModel)m.Layers[li].Material).Inhomogeneity.Value = 8.0;
                    ((GradedModel)m.Layers[li].Material).Inhomogeneity.Fit = true;
                }
            });
            AddProbeFinding("Index grading improves the fit", probed,
                "A depth-graded index in the top film significantly improves the fit — the film is not homogeneous.",
                new ReportAction(ReportActionKind.AddGrading, LayerIndex: topFilmIdx));
        }

        // ---- Occam removals: complexity that can be removed nearly for free is unjustified ----
        void Occam(string what, Action<ModelObject> remove, ReportAction action)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"Checking whether {what} is justified…");
            rig.Restore(baseline);
            rig.MutateAll(remove);
            double removed = rig.Fit(40).Mse;
            rig.Restore(baseline);
            if (ModelReportMath.RemovalIsFree(baseMse, removed))
            {
                // "Free" has no lower limit: past the gate downward the fit is BETTER without the term (one fixed at a
                // value the data contradicts: non-uniformity held at 3 % gave RMSE 23.76 → 2.23), and the text says so.
                bool better = removed < baseMse * (1.0 - ModelReportMath.OccamRemoveGate);
                findings.Add(new ModelFinding(ReportCategory.Completeness, 1,
                    $"Unjustified complexity: {what}",
                    better
                        ? $"Removing it improves the fit (RMSE {baseMse:F2} → {removed:F2}) — the data does not " +
                          "support it at its present value."
                        : $"Removing it barely changes the fit (RMSE {baseMse:F2} → {removed:F2}) — the data does not " +
                          "support it, and unsupported complexity absorbs noise into meaningless parameters.", action)
                {
                    Measured = $"{what} (removal {(baseMse > 0 ? removed / baseMse - 1 : 0):+0%;-0%})",
                });
            }
        }

        if (hasRoughness && !HasNegativeRoughness(primary))   // a negative one has its own finding
            Occam("surface roughness", RemoveRoughnessFrom, new ReportAction(ReportActionKind.RemoveRoughness));
        if (primary.ThicknessNonUniformityEnabled)
            Occam("thickness non-uniformity", m => NeutralReset(m, "NonUniformityPct", apply: true),
                new ReportAction(ReportActionKind.DisableNonUniformity));
        if (primary.IncludeBacksideReflection && !primary.TransmissionEllipsometry)   // in transmission it is the geometry, not an option
            Occam("backside reflection", m => NeutralReset(m, "BacksidePct", apply: true),
                new ReportAction(ReportActionKind.DisableBackside));
        int gradedIdx = primary.Layers.FindIndex(l => !l.IsSubstrate && l.Material is GradedModel);
        if (gradedIdx >= 0)
            Occam("index grading", m =>
            {
                if (gradedIdx < m.Layers.Count && m.Layers[gradedIdx].Material is GradedModel gg)
                    m.Layers[gradedIdx].Material = gg.Inner;
            }, new ReportAction(ReportActionKind.RemoveGrading, LayerIndex: gradedIdx));
        if (primary.AngleSpreadEnabled)
            Occam("angle spread", m => NeutralReset(m, "AngleSpread", apply: true),
                new ReportAction(ReportActionKind.DisableAngleSpread));
    }

    /// <summary>Replaces the Drude whose Ep is <paramref name="epKey"/> with the background IR pole: a lossless Drude is
    /// -Ep²/E², the same as the pole IRAmp/(0.001² − E²) with IRAmp = Ep² (fitted). False when not found or the
    /// material already has an IR pole.</summary>
    private static bool ConvertDrudeToIrPole(ModelObject m, string epKey)
    {
        if (m == null || epKey == null || !Optimize.CollectAllParamsForModel(m).TryGetValue(epKey, out var fp)) return false;
        if (fp.LayerIndex < 0 || fp.LayerIndex >= m.Layers.Count) return false;
        foreach (var om in EnumerateMaterialsDeep(m.Layers[fp.LayerIndex].Material).OfType<OscillatorModel>())
        {
            int di = om.Params.Oscillators.FindIndex(o => o is DrudeOscillator d && ReferenceEquals(d.Ep, fp.Ref));
            if (di < 0) continue;
            var ir = om.Params.Background.IRAmp;
            if (ir.Fit || ir.Value != 0) return false;
            double amp = fp.Ref.Value * fp.Ref.Value;
            ir.Max = Math.Max(ir.Max, 4 * amp);
            ir.Value = amp;
            ir.Fit = true;
            om.Params.Oscillators.RemoveAt(di);
            return true;
        }

        return false;
    }

    /// <summary>A fitted broadening under this is a needle no LED can resolve (the AI prune's limit).</summary>
    private const double NeedleBrEv = ModelReportMath.NeedleBroadeningEv;

    /// <summary>
    /// Physical plausibility of the converged values: physical validity of every film's optical constants (negative
    /// absorption, negative or invalid terms, Kramers-Kronig: <see cref="AddPhysicalityFindings"/>), a thin transparent
    /// top film whose index can't be fitted, a Tauc-Lorentz Eg below the spectrum, needle oscillators and lossless Drude
    /// terms, and fitted parameters pinned at a bound — the fit wanted to go further, so the model is likely compensating
    /// for something else (a film thickness at 0 means the layer is not seen at all).
    /// </summary>
    private void AddPlausibilityFindings(ValidationRig rig, List<ParamDiagnostic> diagnostics, List<ModelFinding> findings)
    {
        var m = rig.Primary;
        double[] wls = rig.Msa ? rig.Samples.FirstOrDefault(x => x.Data != null)?.Data?.Wavelengths : rig.SingleData?.Wavelengths;
        AddPhysicalityFindings(rig, findings);   // before the Eg block, which mutates and restores the rig

        var meta = Optimize.CollectAllParamsForModel(m);

        // User rule: a fully transparent top film with an optical thickness n·d below 15 nm cannot have its index and
        // thickness separated — define the layer (known optical constants, thickness fit) instead of fitted values.
        int top = -1;
        for (int i = m.Layers.Count - 1; i >= 0; i--)
        {
            if (m.Layers[i].IsSubstrate) break;
            if (m.Layers[i].Material is EMAModel { IsRoughness: true }) continue;
            top = i;
            break;
        }

        if (top >= 0 && wls is { Length: > 0 }
            && meta.Values.Any(fp => fp.Ref.Fit && fp.LayerIndex == top && !ReferenceEquals(fp.Ref, m.Layers[top].Thickness)))
        {
            try
            {
                var (_, k, _) = m.Layers[top].Material.CalculateOpticalConstants(wls);
                var (n633, _) = NkAt633(m.Layers[top].Material);
                double d = m.Layers[top].Thickness?.Value ?? 0;
                if (k != null && k.All(v => v < ThinTransparentMaxK) && n633 * d < ThinOpticalThicknessNm)
                    findings.Add(new ModelFinding(ReportCategory.Reliability, 2,
                        $"Thin transparent film: define {m.Layers[top].Name}",
                        $"The film does not absorb and its optical thickness n·d is {n633 * d:F1} nm (under {ThinOpticalThicknessNm:F0} nm): " +
                        "the data cannot separate its index from its thickness. Define the layer with its known optical " +
                        "constants and fit only the thickness, rather than using the AI's predicted values.", null)
                    {
                        Measured = $"n·d {n633 * d:0.0} nm",
                    });
            }
            catch
            {
                // optical constants unavailable: nothing to judge
            }
        }

        // User rule: a fitted Tauc-Lorentz Eg below the spectrum is fixed just outside it (the data sees no onset there).
        if (wls is { Length: > 0 })
        {
            double eMin = 1239.84193 / wls.Max();
            double pin = Math.Round(eMin - EgBelowSpectrumEv, 2);
            bool EgBelow(ModelObject mm, Optimization.FitParameter fp) =>
                fp.Ref.Fit && !(fp.Ref.Value >= eMin) && fp.LayerIndex >= 0 && fp.LayerIndex < mm.Layers.Count
                && EnumerateMaterialsDeep(mm.Layers[fp.LayerIndex].Material).OfType<OscillatorModel>()
                    .SelectMany(o => o.Params.Oscillators.OfType<TaucLorentzOscillator>())
                    .Any(tl => tl.Enabled && ReferenceEquals(tl.Eg, fp.Ref));
            // By key: each test below restores the rig to new model objects, so every Eg is looked up again in the current one.
            var egKeys = meta.Where(kv => EgBelow(m, kv.Value)).Select(kv => kv.Key).ToList();
            foreach (string egKey in egKeys)
            {
                m = rig.Primary;
                if (!Optimize.CollectAllParamsForModel(m).TryGetValue(egKey, out var egParam) || !EgBelow(m, egParam)) continue;

                // Only when pinning costs little: a free Eg that beats the pinned fit by the add gate (25 % lower Fit
                // Diff) sees the edge and stays free (2L-07 a-Si: 4.67 free, 11.46 pinned).
                double egFit = egParam.Ref.Value;   // before the pin below changes this same parameter
                var snap = rig.Serialize();
                double free = rig.CurrentMse();
                rig.MutateAll(mm =>
                {
                    if (Optimize.CollectAllParamsForModel(mm).TryGetValue(egKey, out var fe)) { fe.Ref.SetValueSilently(pin); fe.Ref.Fit = false; }
                });
                double pinnedMse = rig.Fit(40).Mse;
                rig.Restore(snap);
                m = rig.Primary;
                if (double.IsFinite(free) && double.IsFinite(pinnedMse) && free <= (1 - EgFreeGate) * pinnedMse) continue;

                var egAction = new ReportAction(ReportActionKind.PinEgOutsideSpectrum, egKey, Value: pin);
                if (findings.Any(f => f.Action != null && f.Action == egAction)) continue;   // a negative Eg is already pinned
                findings.Add(new ModelFinding(ReportCategory.Reliability, 1,
                    $"Eg below the spectrum: {FriendlyParameterName(egKey)}",
                    $"Eg fitted to {egFit:0.##} eV, below the lowest measured photon energy ({eMin:0.##} eV). " +
                    $"The data sees no onset there; fix it at {pin:0.##} eV, just outside the spectrum.",
                    egAction)
                {
                    Measured = $"Eg {egFit:0.##} eV",
                });
            }
        }

        // rig.Restore in the Eg block deserialized new model objects: the lookup by reference needs a fresh table
        m = rig.Primary;
        meta = Optimize.CollectAllParamsForModel(m);

        // A needle oscillator (fitted Br under NeedleBrEv, what an LED can resolve; same limit as the AI's prune) only trades off against the others; a Drude with
        // Br at the floor has no damping — a lossless pole at 0 eV (TiN on 1 µm SiO2: Br 1e-4). A negative broadening is
        // reported by the physicality check (not causal), not as a needle.
        for (int li = 0; li < m.Layers.Count; li++)
        {
            if (m.Layers[li].IsSubstrate) continue;
            foreach (var om in EnumerateMaterialsDeep(m.Layers[li].Material).OfType<OscillatorModel>())
            {
                int real = om.Params.Oscillators.Count(o => o.Enabled);
                foreach (var osc in om.Params.Oscillators)
                {
                    var (br, strength, en) = osc switch
                    {
                        DrudeOscillator x => (x.Br, x.Ep, (Parameter)null),
                        LorentzOscillator x => (x.Br, x.Amp, x.En),
                        GaussianOscillator x => (x.Br, x.Amp, x.En),
                        TaucLorentzOscillator x => (x.Br, x.Amp, x.En),
                        _ => (null, null, null),
                    };
                    if (!osc.Enabled || br == null || !strength.Fit || real <= 1
                        || !(br.Value < NeedleBrEv) || (osc is not DrudeOscillator && br.Value < 0)) continue;
                    string key = meta.FirstOrDefault(kv => ReferenceEquals(kv.Value.Ref, strength)).Key;
                    if (key == null) continue;
                    var needleAction = new ReportAction(osc is DrudeOscillator ? ReportActionKind.ConvertDrudeToIrPole : ReportActionKind.RemoveUnphysicalOscillator, key);
                    if (findings.Any(f => f.Action != null && f.Action == needleAction)) continue;
                    findings.Add(new ModelFinding(ReportCategory.Reliability, 2,
                        osc is DrudeOscillator
                            ? $"Unphysical: lossless Drude ({m.Layers[li].Name})"
                            : $"Unphysical: needle oscillator at {en.Value:0.##} eV ({m.Layers[li].Name})",
                        osc is DrudeOscillator
                            ? $"The Drude broadening is {br.Value:G2} eV: with no damping it absorbs nothing and is just a pole at 0 eV. Replace it with the IR pole and refit."
                            : $"Its broadening is {br.Value:G2} eV, far narrower than an LED can resolve: it acts as a pole and only trades off against the other terms. Remove it and refit.",
                        new ReportAction(osc is DrudeOscillator ? ReportActionKind.ConvertDrudeToIrPole : ReportActionKind.RemoveUnphysicalOscillator, key))
                    {
                        Measured = osc is DrudeOscillator ? "lossless Drude" : $"needle oscillator {en.Value:0.##} eV",
                    });
                }
            }
        }

        var pinned = new List<string>();
        foreach (var d in diagnostics)
        {
            if (!meta.TryGetValue(d.Name, out var fp)) continue;
            var p = fp.Ref;
            double span = p.Max - p.Min;
            if (!(span > 0) || !double.IsFinite(span)) continue;
            // The fit clamps to a bound exactly; bounds spans can be huge (thickness 0-100 000 nm), so no span fraction.
            bool atMin = p.Value - p.Min <= 1e-6 * Math.Max(1.0, Math.Abs(p.Min)), atMax = p.Max - p.Value <= 1e-6 * Math.Max(1.0, Math.Abs(p.Max));
            if (!atMin && !atMax) continue;
            if (atMin && p.Min == 0 && NeutralReset(m, d.Name, apply: false) != null) continue;   // an "off" term at zero is just off
            pinned.Add(d.Name);
        }

        if (pinned.Count > 0)
        {
            findings.Add(new ModelFinding(ReportCategory.Reliability, 1,
                $"At its limit: {string.Join(", ", pinned.Select(FriendlyParameterName))}",
                "These parameters stopped at a bound: the fit wanted to go further, so the model is probably compensating " +
                "for something else. A film thickness at 0 means the layer is not seen.", null)
            {
                Measured = string.Join(", ", pinned.Select(LimitName)),
            });
        }
    }

    // ---- Structure checks (a fair or poor fit the usual complexities do not fix) ------

    /// <summary>Substrates the structure check tries in place of the model's (library files).</summary>
    private static readonly (string Name, string File)[] StructureSubstrates =
    {
        ("Si", @"Semiconductors\Si.txt"),
        ("fused silica", @"Dielectrics\SiO2.txt"),
        ("soda-lime glass", @"Dielectrics\Glass.txt"),
    };

    /// <summary>A top film with k below this everywhere in range and n·d below <see cref="ThinOpticalThicknessNm"/> is too
    /// thin to determine its index: the user should define it (user rule).</summary>
    private const double ThinTransparentMaxK = ModelReportMath.ThinFilmMaxK, ThinOpticalThicknessNm = ModelReportMath.ThinFilmOpticalNm;

    /// <summary>A Tauc-Lorentz Eg fitted below the spectrum is fixed this far below the lowest measured photon energy.</summary>
    private const double EgBelowSpectrumEv = 0.5;

    /// <summary>A sub-spectrum Eg stays free when the free fit is this much better than the pinned one (the AI add gate).</summary>
    private const double EgFreeGate = 0.25;

    /// <summary>Mean measured depolarization (fraction) at or above which the data says the light is depolarized.</summary>
    private const double DepolarizedData = ModelReportMath.DepolarizedFraction;

    /// <summary>
    /// Is the structure wrong? Fits, on the clones: a layer (Cauchy index and thickness fit, two thickness seeds) at
    /// the substrate interface and on top, each other library substrate (backside reflection on for a transparent
    /// one), and a fixed substrate index freed. Each that clears the add gate becomes a finding with its fix.
    /// </summary>
    private void RunStructureProbes(ValidationRig rig, double baseMse, List<ModelFinding> findings,
        Action<string> progress, CancellationToken ct, List<string> tested = null)
    {
        var baseline = rig.Serialize();
        var primary = rig.Primary;
        int subIdx = primary.Layers.FindIndex(l => l.IsSubstrate);
        if (subIdx < 0) return;

        double Fit2()
        {
            double mse = rig.Fit(40).Mse;
            if (mse < baseMse * Math.Sqrt(0.95)) mse = Math.Min(mse, rig.Fit(40).Mse);
            return mse;
        }

        void Add(string title, double probed, string detail, ReportAction action)
        {
            if (!double.IsFinite(probed) || !ModelReportMath.ProbePasses(baseMse, probed, action.AddsSeveralParameters)) return;
            int sev = ModelReportMath.ProbeSevere(baseMse, probed) ? 2 : 1;
            findings.Add(new ModelFinding(ReportCategory.Completeness, sev, title,
                $"{detail} RMSE {baseMse:F2} → {probed:F2}.", action) { Measured = $"{StructureLabel(title)} {ProbeCut(baseMse, probed)}" });
        }

        // A missing layer: at the substrate interface, and on top (under a roughness).
        int rough = RoughnessIndex(primary);
        int topPos = rough >= 0 ? rough : primary.Layers.Count;
        var positions = new List<(int Pos, string Where)> { (subIdx + 1, "at the substrate") };
        if (topPos > subIdx + 1) positions.Add((topPos, "on top"));
        foreach (var (pos, where) in positions)
        {
            var best = (Mse: double.PositiveInfinity, D: 0.0, A: 0.0);
            foreach (double d0 in new[] { 3.0, 30.0 })
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke($"Structure: a layer {where}?");
                rig.Restore(baseline);
                rig.MutateAll(m => InsertProbeLayer(m, pos, d0, 1.6));
                double mse = Fit2();
                if (mse < best.Mse && rig.Primary.Layers[pos].Material is CauchyModel c)
                    best = (mse, rig.Primary.Layers[pos].Thickness.Value, c.Params.A.Value);
            }

            rig.Restore(baseline);
            tested?.Add($"a layer {where}");
            Add($"A layer may be missing {where}", best.Mse,
                $"A {best.D:F1} nm layer (n ≈ {best.A:F2}) {where} fits much better.",
                new ReportAction(ReportActionKind.AddLayer, LayerIndex: pos, Value: best.D, Value2: best.A));
        }

        // The substrate: another library substrate, or a fixed parametric substrate index freed.
        var (nSub, kSub) = NkAt633(primary.Layers[subIdx].Material);
        foreach (var (name, file) in StructureSubstrates)
        {
            string path = Services.PortablePath.Combine(MaterialLibrary.FolderPath, file);
            if (!System.IO.File.Exists(path)) continue;
            (IMaterialModel Material, string Label) probe;
            try { probe = LoadSubstrateMaterial(path); }
            catch { continue; }
            var (n, k) = NkAt633(probe.Material);
            if (Math.Abs(n - nSub) < 0.03 && Math.Abs(k - kSub) < 0.03) continue;   // the same substrate

            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"Structure: is the substrate {name}?");
            rig.Restore(baseline);
            rig.MutateAll(m => SwapSubstrate(m, probe.Material.DeepClone(), probe.Label));
            double mse = Fit2();
            rig.Restore(baseline);
            tested?.Add($"substrate {name}");
            Add($"The substrate may be {name}", mse, $"Replacing the substrate with {name} fits much better.",
                new ReportAction(ReportActionKind.ReplaceSubstrate, file));
        }

        var meta = Optimize.CollectAllParamsForModel(primary);
        var subMat = primary.Layers[subIdx].Material;
        Parameter subIndex = subMat switch
        {
            CauchyModel c => c.Params.A,
            CauchyFsModel f => f.Params.N633,
            _ => null,
        };
        string subKey = subIndex == null || subIndex.Fit ? null
            : meta.FirstOrDefault(kv => ReferenceEquals(kv.Value.Ref, subIndex)).Key;
        if (subKey != null)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Structure: the substrate index?");
            rig.Restore(baseline);
            rig.MutateAll(m =>
            {
                if (Optimize.CollectAllParamsForModel(m).TryGetValue(subKey, out var fp)) fp.Ref.Fit = true;
            });
            double mse = Fit2();
            rig.Restore(baseline);
            tested?.Add("substrate index");
            Add("The substrate index may be off", mse, "Fitting the substrate's index fits much better — check the substrate.",
                new ReportAction(ReportActionKind.EnableParameterFit, subKey));
        }
    }

    /// <summary>A probe's effect for the criteria table: "RMSE 6.21 → 3.90 (−37 %)".</summary>
    private static string ProbeCut(double before, double after) =>
        $"−{ModelReportMath.Pct(before > 0 ? Math.Round(1 - after / before, 2) : 0)}";

    /// <summary>A structure probe's title in a few words: "A layer may be missing at the substrate" → "Layer at the
    /// substrate", "The substrate may be fused silica" → "Substrate: fused silica".</summary>
    private static string StructureLabel(string title) => title
        .Replace("A layer may be missing ", "Layer ")
        .Replace("The substrate may be ", "Substrate: ")
        .Replace("The substrate index may be off", "Substrate index");

    /// <summary>A completeness probe's label in words ("tnu" → "non-uniformity", "kAmp.Layer2" → "absorption (kAmp)").</summary>
    private static string ProbeName(string label)
    {
        string k = System.Text.RegularExpressions.Regex.Replace(label ?? "", @"\.Layer\d+$", "");
        return k switch
        {
            "roughness" => "roughness",
            "tnu" => "non-uniformity",
            "backside" => "backside",
            "grading" => "grading",
            "C" => "Cauchy C",
            "kAmp" => "absorption (kAmp)",
            "Exp" => "k exponent",
            _ => k,
        };
    }

    /// <summary>Depolarized data with neither non-uniformity nor backside reflection in the model: the film likely
    /// varies in thickness across the spot (or the back of a transparent substrate reflects).</summary>
    private void AddDepolarizationFinding(ValidationRig rig, List<ModelFinding> findings)
    {
        var m = rig.Primary;
        if (m.ThicknessNonUniformityEnabled || m.IncludeBacksideReflection) return;
        var d = rig.Msa ? rig.Samples.FirstOrDefault(s => s.Data != null)?.Data : rig.SingleData;
        if (d?.Depolarization == null || d.Depolarization.Count == 0) return;

        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        var vals = new List<double>();
        foreach (var ang in angles)
        {
            int ai = d.AnglesOfIncidence.IndexOf(ang);
            if (ai >= 0 && ai < d.Depolarization.Count && d.Depolarization[ai] != null)
                vals.AddRange(d.Depolarization[ai].Where(double.IsFinite));
        }

        if (vals.Count == 0) return;
        double mean = vals.Average();
        if (mean < DepolarizedData) return;

        bool transparent = SubstrateIsTransparent(rig);
        findings.Add(new ModelFinding(ReportCategory.Completeness, 1,
            "Depolarized data",
            $"The measured depolarization averages {mean * 100:F1} %. A uniform film on an opaque substrate gives none: " +
            "the film thickness likely varies across the spot" +
            (transparent ? ", or light reflects from the back of the substrate." : "."),
            transparent ? new ReportAction(ReportActionKind.EnableBackside) : new ReportAction(ReportActionKind.EnableNonUniformity))
        {
            Measured = $"{mean * 100:0.0} %",
        });
    }

    private static (double N, double K) NkAt633(IMaterialModel mat)
    {
        try
        {
            var (n, k, _) = mat.CalculateOpticalConstants(new[] { 632.8 });
            return (n[0], k[0]);
        }
        catch
        {
            return (double.NaN, double.NaN);
        }
    }

    /// <summary>Inserts a transparent Cauchy layer (A and thickness fit) at list position <paramref name="pos"/>.</summary>
    private static void InsertProbeLayer(ModelObject m, int pos, double thicknessNm, double a)
    {
        var cp = new CauchyParameters();
        cp.A.Value = a; cp.A.Fit = true;
        cp.B.Value = 0.005;
        var layer = LayerFactory.CreateFilm(new CauchyModel(cp), Math.Max(0, pos), "Added layer", thicknessNm);
        layer.Thickness.Min = 0;
        layer.Thickness.Fit = true;
        m.Layers.Insert(Math.Clamp(pos, 1, m.Layers.Count), layer);
        LayerFactory.RecalculateLayerIndices(m);
    }

    /// <summary>A library material file for the substrate probes and fixes (its fits off).</summary>
    private static (IMaterialModel Material, string Label) LoadSubstrateMaterial(string path)
    {
        var (mat, label) = MaterialFileLoader.Load(path);
        LayerFactory.DisableFits(mat);
        return (mat, label);
    }

    /// <summary>Gives the substrate <paramref name="mat"/> (the substrate layer and its thickness stay, so couplings to
    /// it keep pointing at it); a transparent one gets fitted backside reflection, an opaque one none.</summary>
    private static bool SwapSubstrate(ModelObject m, IMaterialModel mat, string label)
    {
        int si = m.Layers.FindIndex(l => l.IsSubstrate);
        if (si < 0 || mat == null) return false;
        var sub = m.Layers[si];
        sub.Material = mat;
        sub.Name = LayerFactory.FormatName(true, label);
        if (sub.MissingMaterial != null)
        {
            sub.MissingMaterial = null;   // an FS-1 placeholder substrate has its material now
            sub.LayerColor = LayerFactory.DefaultColor(sub);
        }
        var (_, k) = NkAt633(mat);
        if (m.TransmissionEllipsometry) { }
        else if (k < 1e-3)
        {
            m.IncludeBacksideReflection = true;
            if (m.BacksidePercent != null) m.BacksidePercent.Fit = true;
        }
        else if (m.IncludeBacksideReflection)
        {
            m.IncludeBacksideReflection = false;
            if (m.BacksidePercent != null) m.BacksidePercent.Fit = false;
        }

        LayerFactory.RecalculateLayerIndices(m);
        return true;
    }

    // ---- Physical plausibility and "off" states ------------------------------------

    /// <summary>A fitted roughness below this (nm) is negative — unphysical (a hair below zero is just zero).</summary>
    private const double NegativeRoughnessNm = -0.05;

    private static int RoughnessIndex(ModelObject m) => m.Layers.FindIndex(l => l.Material is EMAModel { IsRoughness: true });

    private static bool HasNegativeRoughness(ModelObject m)
    {
        int i = RoughnessIndex(m);
        return i >= 0 && m.Layers[i].Thickness?.Value < NegativeRoughnessNm;
    }

    /// <summary>Adds surface roughness that cannot go negative: the report's probes and fixes never create an unphysical
    /// roughness (a hand-added one keeps its negative range, where a negative value is a diagnostic the report flags).</summary>
    private static bool AddPhysicalRoughness(ModelObject m, double nm)
    {
        if (!LayerFactory.AddRoughness(m, nm)) return false;
        int i = RoughnessIndex(m);
        if (i >= 0 && m.Layers[i].Thickness is { } t)
        {
            t.Min = 0;
            if (t.Value < 0) t.Value = 0;
        }

        return true;
    }

    /// <summary>Negative roughness → index grading of the film it sat on, seeded with a HIGHER index at the top (what a
    /// negative roughness mimics). A film that mirrors another sample's only loses the roughness (every sample keeps one
    /// stack): it reads the grading of the film it mirrors.</summary>
    private static bool ReplaceRoughnessWithGrading(ModelObject m, int filmIdx)
    {
        // Checked first, so a change that can't be made leaves the roughness in place. The roughness is on top: the
        // indices below it do not move when it goes.
        if (filmIdx < 0 || filmIdx >= m.Layers.Count || m.Layers[filmIdx].IsSubstrate || m.Layers[filmIdx].Material is EMAModel { IsRoughness: true })
            return false;
        RemoveRoughnessFrom(m);
        if (MirrorsOtherSample(m, filmIdx)) return true;
        if (m.Layers[filmIdx].Material is GradedModel existing)
        {
            existing.Inhomogeneity.Fit = existing.Type != GradeType.Standard;
            return true;
        }

        var graded = new GradedModel(m.Layers[filmIdx].Material);
        graded.Inhomogeneity.Value = 5.0;   // +: index higher at the top
        graded.Inhomogeneity.Fit = true;
        m.Layers[filmIdx].Material = graded;
        return true;
    }

    /// <summary>Wraps layer <paramref name="li"/> in an index gradient (8 %, fitted) — not a layer that mirrors another
    /// sample's.</summary>
    private static bool AddGradingTo(ModelObject m, int li)
    {
        if (li < 0 || li >= m.Layers.Count || m.Layers[li].Material is GradedModel || MirrorsOtherSample(m, li)) return false;
        var graded = new GradedModel(m.Layers[li].Material);
        graded.Inhomogeneity.Value = 8.0;
        graded.Inhomogeneity.Fit = true;
        m.Layers[li].Material = graded;
        return true;
    }

    /// <summary>Negative roughness → a thin high-index surface layer (e.g. the dense surface of polished fused silica):
    /// a Cauchy 0.1 above the index of the layer below at 633 nm (fixed — a thin layer's index and thickness trade
    /// against each other), with its thickness fit and kept ≥ 0.</summary>
    private static bool ReplaceRoughnessWithSurfaceLayer(ModelObject m, double thicknessNm)
    {
        RemoveRoughnessFrom(m);
        if (m.Layers.Count == 0) return false;

        double nBelow = 1.5;
        try
        {
            double n = ComputeLayerNkWithContext(m, m.Layers.Count - 1, new[] { 632.8 }).n[0];
            if (double.IsFinite(n) && n > 1) nBelow = n;
        }
        catch
        {
            // keep the generic seed
        }

        var cauchy = new CauchyModel(new CauchyParameters());
        cauchy.Params.B.Value = 0.005;
        cauchy.Params.A.Value = nBelow + 0.1 - 0.005 / (0.6328 * 0.6328);   // n(633) = n below + 0.1
        var layer = LayerFactory.CreateFilm(cauchy, m.Layers.Count, "Surface layer (high index)", Math.Max(0.5, thicknessNm));
        layer.Thickness.Min = 0;
        layer.Thickness.Max = Math.Max(5.0, 2 * thicknessNm);   // a SURFACE layer: free to grow, it becomes a second film
        layer.Thickness.Fit = true;
        m.Layers.Add(layer);
        LayerFactory.RecalculateLayerIndices(m);
        return true;
    }

    /// <summary>
    /// A negative fitted roughness is unphysical. It usually stands in for a surface region whose index is HIGHER than
    /// the film (or substrate) below — an index gradient, or a dense surface layer (polished fused silica often has
    /// one). Each physical alternative is fit on the clones: no roughness, a graded film, a thin high-index surface
    /// layer; the finding recommends the best (an alternative must beat plain removal by the usual add-gate). Severe:
    /// auto-correct applies it first and keeps it even when the fit gets worse.
    /// </summary>
    private void AddNegativeRoughnessFinding(ValidationRig rig, double baseMse, List<ModelFinding> findings,
        Action<string> progress, CancellationToken ct)
    {
        var primary = rig.Primary;
        int ri = RoughnessIndex(primary);
        if (ri < 0 || !HasNegativeRoughness(primary)) return;
        double rough = primary.Layers[ri].Thickness.Value;
        int below = ri - 1;
        bool onFilm = below >= 0 && !primary.Layers[below].IsSubstrate;

        var baseline = rig.Serialize();
        double Try(Action<ModelObject> change)
        {
            ct.ThrowIfCancellationRequested();
            rig.Restore(baseline);
            rig.MutateAll(change);
            double mse = rig.Fit(40).Mse;
            mse = Math.Min(mse, rig.Fit(40).Mse);
            rig.Restore(baseline);
            return mse;
        }

        progress?.Invoke("Negative roughness: testing physical alternatives…");
        double removed = Try(RemoveRoughnessFrom);
        double graded = onFilm ? Try(m => ReplaceRoughnessWithGrading(m, below)) : double.NaN;
        double surface = Try(m => ReplaceRoughnessWithSurfaceLayer(m, -rough));

        // Plain removal unless an alternative clearly earns its extra parameter.
        var best = (Mse: removed, Action: new ReportAction(ReportActionKind.RemoveNegativeRoughness), What: "remove the roughness");
        if (double.IsFinite(graded) && ModelReportMath.ProbePasses(removed, graded) && graded < best.Mse)
            best = (graded, new ReportAction(ReportActionKind.ReplaceRoughnessWithGrading, LayerIndex: below),
                $"grade {primary.Layers[below].Name} instead (index higher at the top)");
        if (double.IsFinite(surface) && ModelReportMath.ProbePasses(removed, surface) && surface < best.Mse)
            best = (surface, new ReportAction(ReportActionKind.ReplaceRoughnessWithSurfaceLayer, Value: -rough),
                "replace it with a thin high-index surface layer");

        string F(double v) => double.IsFinite(v) ? v.ToString("F2") : "n/a";
        findings.Add(new ModelFinding(ReportCategory.Completeness, 2,
            $"Unphysical: negative roughness ({rough * 10:F1} Å)",
            "A roughness layer cannot have a negative thickness. A negative value usually stands in for a surface region " +
            "whose index is higher than the material below — an index gradient in the film, or a dense surface layer " +
            "(polished fused silica often has one). Tested without the roughness (RMSE now " + F(baseMse) + "): " +
            $"no roughness → {F(removed)}" + (onFilm ? $", graded film → {F(graded)}" : "") +
            $", thin high-index surface layer → {F(surface)}. Recommended: {best.What}.",
            best.Action) { Measured = $"roughness {rough * 10:0.0} Å" });
    }

    /// <summary>
    /// The "off" state of an insensitive or redundant parameter. Add-on physics has a value or switch at which it does
    /// nothing — thickness non-uniformity, angle spread and backside reflection switch off at their defaults, offsets
    /// go to 0, a roughness is removed, a gradient goes flat, a Cauchy's C term and extinction go to 0 (with the
    /// extinction's shape back to its defaults), background poles go to 0, and an oscillator whose strength is
    /// insensitive is switched off. Returns that change in words (for the finding text), or null when the parameter has
    /// no such state (a thickness, Cauchy A, an oscillator's energy...) — it is then only fixed at its current value.
    /// Applies the change (and takes the parameter out of the fit) when <paramref name="apply"/>.
    /// </summary>
    private static string NeutralReset(ModelObject m, string key, bool apply)
    {
        if (m == null || string.IsNullOrEmpty(key)) return null;
        var defaults = new ModelObject();

        static void Reset(Parameter p, double value)
        {
            if (p == null) return;
            p.Fit = false;
            p.SetValueSilently(value);
        }

        switch (key)
        {
            case "NonUniformityPct":
                if (apply) { m.ThicknessNonUniformityEnabled = false; Reset(m.NonUniformityPercent, defaults.NonUniformityPercent.Value); }
                return "switch thickness non-uniformity off (back to its default)";
            case "AngleSpread":
                if (apply) { m.AngleSpreadEnabled = false; Reset(m.AngleSpreadDeg, defaults.AngleSpreadDeg.Value); }
                return "switch the angle spread off (back to its default)";
            case "BacksidePct":
                if (m.TransmissionEllipsometry) return null;   // the measurement geometry, not an option
                if (apply) { m.IncludeBacksideReflection = false; Reset(m.BacksidePercent, defaults.BacksidePercent.Value); }
                return "switch backside reflection off (back to its default)";
            case "AngleOffset":
                if (apply) Reset(m.AngleOffsetDeg, 0);
                return "reset the angle offset to 0";
            case "WavelengthShift":
                if (apply) Reset(m.WavelengthShiftNm, 0);
                return "reset the wavelength shift to 0";
            case "DeltaOffset1":
            case "DeltaOffset2":
                if (apply) Reset(key == "DeltaOffset1" ? m.DeltaOffset1 : m.DeltaOffset2, 0);
                return "reset the Delta offset to 0";
        }

        if (!Optimize.CollectAllParamsForModel(m).TryGetValue(key, out var fp)) return null;
        var p = fp.Ref;
        if (fp.LayerIndex < 0 || fp.LayerIndex >= m.Layers.Count) return null;
        var layer = m.Layers[fp.LayerIndex];

        if (ReferenceEquals(p, layer.Thickness))
        {
            if (layer.Material is not EMAModel { IsRoughness: true }) return null;
            if (apply) RemoveRoughnessFrom(m);
            return "remove the surface roughness";
        }

        foreach (var mat in EnumerateMaterialsDeep(layer.Material))
        {
            switch (mat)
            {
                case GradedModel g when ReferenceEquals(p, g.Inhomogeneity) || ReferenceEquals(p, g.TopPercent) || ReferenceEquals(p, g.BottomPercent):
                    if (apply) Reset(p, 0);
                    return "flatten the index gradient (0 %)";
                case CauchyModel c when ReferenceEquals(p, c.Params.C):
                    if (apply) Reset(p, 0);
                    return "reset the Cauchy C term to 0";
                case CauchyModel c when ReferenceEquals(p, c.Params.D):
                    if (apply) Reset(p, 0);
                    return "reset the Cauchy D term to 0";
                case CauchyModel c when ReferenceEquals(p, c.Params.kAmp)
                                     || ((ReferenceEquals(p, c.Params.Exp) || ReferenceEquals(p, c.Params.Eg)) && c.Params.kAmp.Value == 0 && !c.Params.kAmp.Fit):
                {
                    if (apply)
                    {
                        var d = new CauchyParameters();
                        Reset(c.Params.kAmp, 0);
                        Reset(c.Params.Exp, d.Exp.Value);
                        Reset(c.Params.Eg, d.Eg.Value);
                    }

                    return "switch the extinction off (k = 0, its shape back to the defaults)";
                }

                case CauchyFsModel f when ReferenceEquals(p, f.Params.K633)
                                       || (ReferenceEquals(p, f.Params.Kslope) && f.Params.K633.Value == 0 && !f.Params.K633.Fit):
                {
                    if (apply)
                    {
                        Reset(f.Params.K633, 0);
                        Reset(f.Params.Kslope, new CauchyFsParameters().Kslope.Value);
                    }

                    return "switch the extinction off (k = 0, its slope back to the default)";
                }

                case CauchyFsModel f when ReferenceEquals(p, f.Params.Cn) || ReferenceEquals(p, f.Params.Dn):
                    if (apply) Reset(p, 0);
                    return $"reset {p.Name} to 0";
                case OscillatorModel o when ReferenceEquals(p, o.Params.Background.UVAmp) || ReferenceEquals(p, o.Params.Background.IRAmp):
                    if (apply) Reset(p, 0);
                    return $"switch the {(ReferenceEquals(p, o.Params.Background.UVAmp) ? "UV" : "IR")} pole off ({p.Name} = 0)";
                case OscillatorModel o:
                {
                    int oi = o.Params.Oscillators.FindIndex(osc => osc.Parameters.Any(q => ReferenceEquals(q, p)));
                    if (oi < 0) break;
                    var osc = o.Params.Oscillators[oi];
                    bool strength = osc is DrudeOscillator dr ? ReferenceEquals(p, dr.Ep) : p.Name == "Amp";
                    if (!strength) return null;
                    if (apply)
                    {
                        osc.Enabled = false;
                        foreach (var q in osc.Parameters) q.Fit = false;
                    }

                    return $"switch oscillator {oi + 1} off";
                }
            }
        }

        return null;
    }

    /// <summary>A layer's material and every material inside it (gradient host, anisotropic arms, EMA constituents).</summary>
    private static IEnumerable<IMaterialModel> EnumerateMaterialsDeep(IMaterialModel mat)
    {
        if (mat == null) yield break;
        yield return mat;
        var inner = mat switch
        {
            GradedModel g => new[] { g.Inner },
            UniaxialModel { Biaxial: true } u => new[] { u.MaterialXY, u.MaterialY, u.MaterialZ },
            UniaxialModel u => new[] { u.MaterialXY, u.MaterialZ },
            EMAModel e => e.Params.Constituents.Select(c => c.Material).ToArray(),
            _ => Array.Empty<IMaterialModel>(),
        };
        foreach (var child in inner)
            foreach (var x in EnumerateMaterialsDeep(child))
                yield return x;
    }

    private static double OscEnergyEv(OscillatorBase osc) => osc switch
    {
        GaussianOscillator ga => ga.En.Value,
        TaucLorentzOscillator tl => tl.En.Value,
        _ => 0,
    };

    private static void AddProbeOscillator(ModelObject m, int layerIndex, double enEv)
    {
        if (layerIndex < 0 || layerIndex >= m.Layers.Count) return;
        var mat = m.Layers[layerIndex].Material;
        if (mat is GradedModel g) mat = g.Inner;
        if (mat is not OscillatorModel osc) return;
        var ga = new GaussianOscillator(0.05, 0.15, enEv, true) { Fit = true };
        osc.Params.Oscillators.Add(ga);
    }

    private static void RemoveRoughnessFrom(ModelObject m) => LayerFactory.RemoveRoughness(m);

    /// <summary>The Cauchy's fitted extinction at the UV edge of the measured range — the
    /// steady-state "is the Urbach tail carrying real band-edge absorption" evidence.</summary>
    private static double LargestCauchyK(CauchyModel cauchy, ValidationRig rig)
    {
        try
        {
            double[] wls = rig.Msa
                ? rig.Samples.FirstOrDefault(s => s.Data != null)?.Data?.Wavelengths
                : rig.SingleData?.Wavelengths;
            if (wls == null || wls.Length == 0) return 0;
            var (_, k, _) = cauchy.CalculateOpticalConstants(new[] { wls.Min() });
            return k is { Length: > 0 } ? k[0] : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Shortest measured wavelength (nm) — seeds conversion band edges. Fallback 300.</summary>
    private double ShortestMeasuredWavelength()
    {
        double[] wls = MeasuredData?.Wavelengths
            ?? Store.Samples.FirstOrDefault(s => s.Data != null)?.Data?.Wavelengths;
        return wls is { Length: > 0 } ? wls.Min() : 300.0;
    }

    /// <summary>
    /// Replaces a layer's Cauchy with an oscillator model, preserving a gradient wrapper. Seeds:
    /// Einf from the Cauchy's n (eps1 ≈ n², shared with the oscillator's own eps1), plus either a
    /// Tauc-Lorentz band edge at the data's UV edge or a Gaussian at the requested energy. The
    /// caller re-fits afterwards (auto-correct verifies and rolls back a bad conversion).
    /// </summary>
    private bool ConvertCauchyLayer(ModelObject m, int layerIndex, bool taucLorentz, double gaussianEnEv)
    {
        if (layerIndex < 0 || layerIndex >= m.Layers.Count) return false;
        var layer = m.Layers[layerIndex];
        var wrap = layer.Material as GradedModel;
        var inner = wrap?.Inner ?? layer.Material;
        if (inner is not CauchyModel cauchy) return false;

        var p = new OscillatorParameters();
        double n = Math.Max(1.0, cauchy.Params.A.Value);
        p.Background.Einf.Value = Math.Max(1.0, 0.7 * n * n);   // the oscillator's eps1 supplies the rest
        p.Background.Einf.Fit = true;

        double egEv = 1239.84193 / ShortestMeasuredWavelength();   // band edge at/blue-of the data edge
        if (taucLorentz)
        {
            var tl = new TaucLorentzOscillator(60, 1.5, egEv + 1.2, egEv, enabled: true) { Fit = true };
            p.Oscillators.Add(tl);
        }
        else
        {
            var ga = new GaussianOscillator(0.1, 0.3, gaussianEnEv, enabled: true) { Fit = true };
            p.Oscillators.Add(ga);
        }

        var osc = new OscillatorModel(p);
        // A graded film keeps its grading as it is (every grade setting with its fit flags): only the host changes.
        if (wrap != null) wrap.Inner = osc;
        else layer.Material = osc;

        layer.Name = taucLorentz ? "Tauc-Lorentz" : "Oscillator";
        return true;
    }

    /// <summary>True when the substrate is optically transparent over the measured range
    /// (mean k < 1e-3) — the precondition for the backside-reflection probe.</summary>
    private bool SubstrateIsTransparent(ValidationRig rig)
    {
        try
        {
            var m = rig.Primary;
            var sub = m.Layers.FirstOrDefault(l => l.IsSubstrate);
            double[] wls = rig.Msa
                ? rig.Samples.FirstOrDefault(s => s.Data != null)?.Data?.Wavelengths
                : rig.SingleData?.Wavelengths;
            if (sub?.Material == null || wls == null || wls.Length == 0) return false;
            var (_, k, _) = sub.Material.CalculateOpticalConstants(wls);
            return k != null && k.Length > 0 && k.Average() < 1e-3;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Applies one report recommendation to the LIVE model (user-triggered only): sets
    /// Fit flags / toggles features / adds structures, snapshots for undo, and re-syncs samples.
    /// In multi-sample mode a change to the structure (a layer, the substrate, roughness, grading, a
    /// dispersion, an oscillator switched off) is made on every sample's model in place, as the
    /// report's probes made it, so each keeps its own per-sample values; couplings follow the layers.
    /// Never runs a fit (RefitModel is handled by the UI calling FitAsync). False while another operation is changing the
    /// model (<see cref="IsBusy"/>).</summary>
    public bool ApplyReportAction(ReportAction action) => ApplyReportAction(action, ownSample: false);

    /// <param name="ownSample">The action is from one sample's own report: a per-sample value it resets is reset on the
    /// active sample only (the joint report's resets were tested on every sample).</param>
    private bool ApplyReportAction(ReportAction action, bool ownSample)
    {
        if (action == null || Model == null || !MayChangeModel) return false;

        bool ok = true;
        switch (action.Kind)
        {
            case ReportActionKind.DisableFitParameter:
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fp);
                if (ok) fp.Ref.Fit = false;
                break;
            case ReportActionKind.EnableParameterFit:
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fpe);
                if (ok) fpe.Ref.Fit = true;
                break;
            case ReportActionKind.SetParameterValue:
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fpv) && double.IsFinite(action.Value);
                if (ok) fpv.Ref.Value = Math.Clamp(action.Value, fpv.Ref.Min, fpv.Ref.Max);
                break;
            case ReportActionKind.ConvertCauchyToTaucLorentz:
                ok = ChangeEverySample(m => ConvertCauchyLayer(m, action.LayerIndex, taucLorentz: true, gaussianEnEv: 0));
                break;
            case ReportActionKind.ConvertCauchyToOscillator:
                ok = ChangeEverySample(m => ConvertCauchyLayer(m, action.LayerIndex, taucLorentz: false, action.EnergyEv));
                break;
            case ReportActionKind.ConvertDrudeToIrPole:
                ok = ChangeEverySample(m => ConvertDrudeToIrPole(m, action.ParamName));
                break;
            case ReportActionKind.RemoveUnphysicalOscillator:
            case ReportActionKind.RemoveUnphysicalTerm:
            case ReportActionKind.ResetParameter:
                // Back to the parameter's "off" state (on every sample, as the report tested it); without one, just out
                // of the fit at its current value. A sample's own report resets its own per-sample value only; removing
                // the roughness is a structure change, every sample's.
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fpr)
                     || action.ParamName is "NonUniformityPct" or "AngleSpread" or "BacksidePct";
                bool ownValue = ownSample && fpr is { Ref.IsMSA: true }
                                && !(fpr.LayerIndex >= 0 && fpr.LayerIndex < Model.Layers.Count && ReferenceEquals(fpr.Ref, Model.Layers[fpr.LayerIndex].Thickness));
                if (ok && NeutralReset(Model, action.ParamName, apply: false) != null)
                {
                    if (ownValue) NeutralReset(Model, action.ParamName, apply: true);
                    else ChangeEverySample(m => NeutralReset(m, action.ParamName, apply: true) != null);
                }
                else if (ok && fpr != null)
                    fpr.Ref.Fit = false;
                break;
            case ReportActionKind.RestorePhysicalValue:
                // a parameter at an unphysical position (a UV pole inside the spectrum): set to its physical value, fixed
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fpPhys) && double.IsFinite(action.Value);
                if (ok)
                {
                    fpPhys.Ref.Min = Math.Min(fpPhys.Ref.Min, action.Value);
                    fpPhys.Ref.Max = Math.Max(fpPhys.Ref.Max, action.Value);
                    fpPhys.Ref.Value = action.Value;
                    fpPhys.Ref.Fit = false;
                }
                break;
            case ReportActionKind.EnableRoughness:
                ok = ChangeEverySample(m => AddPhysicalRoughness(m, 2.0));
                break;
            case ReportActionKind.RemoveRoughness:
            case ReportActionKind.RemoveNegativeRoughness:
                ChangeEverySample(m =>
                {
                    RemoveRoughnessFrom(m);
                    return true;
                });
                break;
            case ReportActionKind.ReplaceRoughnessWithGrading:
                ok = ChangeEverySample(m => ReplaceRoughnessWithGrading(m, action.LayerIndex));
                break;
            case ReportActionKind.ReplaceRoughnessWithSurfaceLayer:
                ok = ChangeEverySample(m => ReplaceRoughnessWithSurfaceLayer(m, action.Value));
                break;
            case ReportActionKind.EnableNonUniformity:
                Model.ThicknessNonUniformityEnabled = true;
                if (Model.NonUniformityPercent != null) { Model.NonUniformityPercent.Value = 3; Model.NonUniformityPercent.Fit = true; }
                break;
            case ReportActionKind.DisableNonUniformity:
                NeutralReset(Model, "NonUniformityPct", apply: true);   // off AND back to its default value
                break;
            case ReportActionKind.EnableBackside:
                Model.IncludeBacksideReflection = true;
                if (Model.BacksidePercent != null) Model.BacksidePercent.Fit = true;
                break;
            case ReportActionKind.DisableBackside:
                NeutralReset(Model, "BacksidePct", apply: true);
                break;
            case ReportActionKind.AddGrading:
                ok = ChangeEverySample(m => AddGradingTo(m, action.LayerIndex));
                break;
            case ReportActionKind.RemoveGrading:
                ok = ChangeEverySample(m =>
                {
                    if (action.LayerIndex < 0 || action.LayerIndex >= m.Layers.Count
                        || m.Layers[action.LayerIndex].Material is not GradedModel gr) return false;
                    m.Layers[action.LayerIndex].Material = gr.Inner;
                    return true;
                });
                break;
            case ReportActionKind.AddOscillator:
                ChangeEverySample(m =>
                {
                    AddProbeOscillator(m, action.LayerIndex, action.EnergyEv);
                    return true;
                });
                break;
            case ReportActionKind.DisableAngleSpread:
                NeutralReset(Model, "AngleSpread", apply: true);
                break;
            case ReportActionKind.PinEgOutsideSpectrum:
                ok = Optimize.CollectAllParamsForModel(Model).TryGetValue(action.ParamName ?? "", out var fpg);
                if (ok)
                {
                    fpg.Ref.Value = Math.Clamp(action.Value, fpg.Ref.Min, fpg.Ref.Max);
                    fpg.Ref.Fit = false;
                }
                break;
            case ReportActionKind.AddLayer:
                ChangeEverySample(m =>
                {
                    InsertProbeLayer(m, action.LayerIndex, Math.Max(0.5, action.Value), action.Value2 > 1 ? action.Value2 : 1.6);
                    return true;
                });
                break;
            case ReportActionKind.ReplaceSubstrate:
            {
                string path = Services.PortablePath.Combine(MaterialLibrary.FolderPath, action.ParamName ?? "");
                ok = System.IO.File.Exists(path);
                if (ok)
                {
                    var (mat, label) = LoadSubstrateMaterial(path);   // once; every other sample gets its own copy
                    ok = ChangeEverySample(m => SwapSubstrate(m, ReferenceEquals(m, Model) ? mat : mat.DeepClone(), label));
                }
                break;
            }
            case ReportActionKind.RefitModel:
            case ReportActionKind.AddDataForMsa:
                return true;   // the UI runs these itself (FitAsync; append data + SetupThicknessMsa)
            default:
                ok = false;
                break;
        }

        if (!ok) return false;

        EnsureSharedStructureAcrossSamples();
        SyncSharedParametersToAllSamples();
        CaptureSnapshot($"Model report: {action.Kind}", ComputeCurrentMse(VisibleRangeSet));
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// AUTOMATED model correction: report → apply one fix to the LIVE model → re-fit → keep or roll back → re-assess,
    /// repeated (at most 6 attempts). Only structural fixes are applied — adding or removing physics, a layer, the
    /// substrate, an unphysical-model correction — never a parameter frozen at its fitted value and never new data.
    /// The decision is on the refit RMSE, not the score (freezing a parameter raises the score without improving
    /// the model): an addition stays when it clears the 25 % add gate, a removal when it costs less than that gate,
    /// a physicality fix always. A rejected fix is rolled back and not retried; the next one is tried. A "Before
    /// auto-correct" snapshot precedes everything, so the whole run is one history-revert away.
    /// </summary>
    public async Task<ModelCorrectionResult> AutoCorrectModelAsync(Action<string> progress, CancellationToken ct)
    {
        using var op = BeginOperation();
        ct = op.Cancellable(ct);
        var report = await RunModelReportAsync(progress, ct);
        if (report == null) return null;

        int initial = report.Score;
        var rounds = new List<CorrectionRound>();
        var tried = new HashSet<ReportAction>();
        bool reverted = false;
        CaptureSnapshot("Before auto-correct", ComputeCurrentMse(VisibleRangeSet));

        for (int round = 1; round <= 6; round++)
        {
            ct.ThrowIfCancellationRequested();

            // An unphysical model (negative roughness) is corrected first: other findings judged on it are suspect.
            // Then removals of unsupported physics (simpler first), then additions, largest problem first.
            var finding = report.Findings
                .Where(f => f.Action is { AutoApplicable: true } && !tried.Contains(f.Action))
                .OrderByDescending(f => f.Action.IsPhysicalityFix)
                .ThenByDescending(f => f.Action.RemovesComplexity)
                .ThenByDescending(f => f.Severity)
                .FirstOrDefault();
            if (finding == null) break;   // nothing left to try
            tried.Add(finding.Action);

            progress?.Invoke($"Auto-correct {round}: {finding.Title}");
            var preJson = CaptureModelState();
            double before = Math.Min(report.ConvergedMse, ComputeCurrentMse(VisibleRangeSet));
            int paramsBefore = CountFitParameters();
            if (!ApplyReportAction(finding.Action)) continue;

            progress?.Invoke($"Auto-correct {round}: re-fitting…");
            double after = await FitSteadyAsync(ct);

            int paramsAfter = CountFitParameters();
            bool keep = finding.Action.IsPhysicalityFix
                        || (finding.Action.AddsComplexity && ModelReportMath.AddAccepted(before, after, finding.Action.AddsSeveralParameters))
                        || (finding.Action.RemovesComplexity && ModelReportMath.RemovalAccepted(before, after));

            if (!keep)
            {
                RestoreModelJson(preJson);
                NotifyParameterValuesChanged();
                ModelChanged?.Invoke(this, EventArgs.Empty);
                CaptureSnapshot("Auto-correct: rolled back", ComputeCurrentMse(VisibleRangeSet));
                rounds.Add(new CorrectionRound(round, finding.Title, finding.Action, report.Score, report.Score, after,
                    before, paramsBefore, paramsAfter, Kept: false));
                reverted = true;
                continue;   // the report still holds for the restored model
            }

            progress?.Invoke($"Auto-correct {round}: re-assessing…");
            var next = await RunModelReportAsync(progress, ct);
            if (next == null) break;
            rounds.Add(new CorrectionRound(round, finding.Title, finding.Action, report.Score, next.Score, next.ConvergedMse,
                before, paramsBefore, paramsAfter, Kept: true));
            report = next;
        }

        progress?.Invoke("Auto-correct finished.");
        return new ModelCorrectionResult(initial, report.Score, report, rounds, reverted);
    }

    /// <summary>Fits the live model until a pass improves the RMSE by under 0.5 % (at most 3 passes): a structural
    /// change can need more than one pass to settle. Returns the RMSE, over the analysis window the fit used.</summary>
    private async Task<double> FitSteadyAsync(CancellationToken ct = default)
    {
        double prev = double.PositiveInfinity, mse = double.NaN;
        for (int pass = 0; pass < 3; pass++)
        {
            ct.ThrowIfCancellationRequested();
            mse = (await FitAsync(ct: ct)).Mse;
            if (!(mse < prev * 0.995)) break;
            prev = mse;
        }

        return mse;
    }

    /// <summary>The fitted film thicknesses of a model, top first (substrate, roughness and fixed layers excluded).</summary>
    private static List<Parameter> FittedFilmThicknesses(ModelObject m) =>
        m.Layers.Where(l => !l.IsSubstrate && l.Material is not EMAModel { IsRoughness: true } && l.Thickness is { Fit: true })
            .Select(l => l.Thickness).Reverse().ToList();

    /// <summary>
    /// Each sample's per-sample thicknesses: from its own fit in <paramref name="seeds"/> when the film count matches
    /// (matched top-down); else the global minimum of a scan per thickness (10 nm, then 1 nm around the three best
    /// minima), the others held — thinnest first, then a second pass. An appended sample starts at the first sample's
    /// thickness, which can be far from its own, and the joint fit would stop in a fringe-order local minimum; scanning
    /// the thick SiO2 under a TiN at the wrong thickness landed on another fringe (2563 nm for 1004).
    /// </summary>
    private void SeedPerSampleThickness(IReadOnlyDictionary<EllipsometryData, ModelObject> seeds = null) =>
        SeedThickness(Store.Samples, seeds, VisibleRangeSet, CancellationToken.None);

    /// <summary><see cref="SeedPerSampleThickness"/> on any sample list (the live store, or trial copies).
    /// <paramref name="useRange"/>: score over each dataset's range, as the fit does.</summary>
    private static void SeedThickness(IEnumerable<SampleEntry> samples, IReadOnlyDictionary<EllipsometryData, ModelObject> seeds,
        bool useRange, CancellationToken ct)
    {
        foreach (var smp in samples)
        {
            if (smp.Data == null || smp.Model == null) continue;
            var msaThick = smp.Model.Layers.Where(l => !l.IsSubstrate && l.Thickness is { IsMSA: true, Fit: true })
                .Select(l => l.Thickness).Reverse().ToList();
            if (seeds != null && seeds.TryGetValue(smp.Data, out var seed) && seed != null)
            {
                var from = FittedFilmThicknesses(seed).Select(p => p.Value).ToList();
                if (from.Count >= msaThick.Count && msaThick.Count > 0)
                {
                    // top-down; a seed with more films (its own fit found an extra layer) puts their combined
                    // thickness into the shared model's bottom film
                    for (int i = 0; i < msaThick.Count; i++)
                    {
                        double v = i < msaThick.Count - 1 ? from[i] : from.Skip(i).Sum();
                        msaThick[i].SetValueSilently(Math.Clamp(v, msaThick[i].Min, msaThick[i].Max));
                    }
                    continue;
                }
            }

            double Mse()
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var o = new Optimize(smp.Data, smp.Model, maxIter: 1, useRangeFilter: useRange);
                    return o.ComputeMSE(o.ComputeModel());
                }
                catch
                {
                    return double.PositiveInfinity;
                }
            }

            var order = msaThick.OrderBy(t => t.Value).ToList();
            foreach (var t in order.Count > 1 ? order.Concat(order) : order)
            {
                double best = t.Value, bestMse = Mse();
                double lo = Math.Max(t.Min, 1.0), hi = Math.Min(t.Max, Math.Max(2000.0, 3 * t.Value));

                // 10 nm steps (a fringe-order basin is wider), then 1 nm around the three best local minima
                var coarse = new List<(double D, double Mse)>();
                for (double d = lo; d <= hi; d += 10.0)
                {
                    t.SetValueSilently(d);
                    coarse.Add((d, Mse()));
                }

                var minima = coarse
                    .Where((c, i) => double.IsFinite(c.Mse)
                                     && (i == 0 || c.Mse <= coarse[i - 1].Mse) && (i == coarse.Count - 1 || c.Mse <= coarse[i + 1].Mse))
                    .OrderBy(c => c.Mse).Take(3).ToList();
                foreach (var (center, _) in minima)
                    for (double d = Math.Max(lo, center - 10.0); d <= Math.Min(hi, center + 10.0); d += 1.0)
                    {
                        t.SetValueSilently(d);
                        double mse = Mse();
                        if (mse < bestMse) { bestMse = mse; best = d; }
                    }

                t.SetValueSilently(best);
            }
        }
    }

    /// <summary>
    /// Auto MSA (the Add-data flow without new data): with two or more samples loaded, film thickness becomes
    /// per-sample (seeded by a scan), then <see cref="SearchMsaParametersAsync"/> picks the other per-sample parameters.
    /// Null with fewer than two samples; <see cref="BusyMessage"/> (InvalidOperationException) while another operation runs.
    /// </summary>
    public async Task<MsaSearchResult> AutoMsaAsync(Action<string> progress, CancellationToken ct,
        IReadOnlyDictionary<EllipsometryData, ModelObject> seeds = null)
    {
        if (Store.Count < 2 || Model == null) return null;
        using var op = BeginOperation();
        ct = op.Cancellable(ct);
        progress?.Invoke("Fitting thickness for each sample…");
        await SetupThicknessMsaAsync(seeds, ct);
        var r = await SearchMsaParametersAsync(progress, ct);
        if (r == null) return null;

        // A shared Drude whose broadening the joint fit drove to the floor is a pole at 0 eV: the IR pole instead, on
        // every sample (the structure must match), refitted.
        var lossless = Optimize.CollectAllParamsForModel(Model).Where(kv => kv.Value.LayerIndex >= 0
                && kv.Value.LayerIndex < Model.Layers.Count
                && EnumerateMaterialsDeep(Model.Layers[kv.Value.LayerIndex].Material).OfType<OscillatorModel>()
                    .SelectMany(o => o.Params.Oscillators.OfType<DrudeOscillator>())
                    .Any(d => d.Enabled && ReferenceEquals(d.Ep, kv.Value.Ref) && d.Br.Fit && d.Br.Value < NeedleBrEv))
            .Select(kv => kv.Key).ToList();
        if (lossless.Count == 0) return r;
        var models = Store.Samples.Select(s => s.Model).Append(Model).Where(m => m != null).Distinct().ToList();
        foreach (var key in lossless)
            foreach (var m in models)
                ConvertDrudeToIrPole(m, key);
        CaptureSnapshot("Lossless Drude → IR pole (multi-sample)", ComputeCurrentMse(VisibleRangeSet));
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        progress?.Invoke("Fitting…");
        double mse = await FitSteadyAsync(ct);
        return r with { Added = r.Added.Append("Drude → IR pole").ToList(), MseAfter = double.IsFinite(mse) ? mse : r.MseAfter };
    }

    /// <summary>
    /// Multi-sample fit of an AI stack whose films are BOTH parameterized (Cauchy on Tauc-Lorentz, or the reverse): the AI
    /// holds the under-layer's optics at its estimate (one measurement can't determine them), but several samples can, so
    /// they are fitted too (user rule) — the same terms the AI fits on a top film: Cauchy A, B; oscillator Einf, Amp, En,
    /// Br, Eg. Only the AI's own films (named "AI v2"); a library material or a layer the user defined has no such
    /// parameters or stays as defined. Returns how many parameters were freed (0 for a single film or a fixed under-layer).
    /// </summary>
    public int FreeAiStackOptics()
    {
        if (Model == null || !MayChangeModel) return 0;
        double eMin0 = MeasuredData?.Wavelengths is { Length: > 0 } w0 ? 1239.84193 / w0.Max() : 0;
        int n = FreeStackOptics(Model, Store.Samples.Select(x => x.Model).Append(Model).Where(x => x != null).Distinct().ToList(), eMin0);
        if (n > 0)
        {
            SyncSharedParametersToAllSamples();
            CaptureSnapshot("Under-layer optics fitted (multi-sample)", ComputeCurrentMse(VisibleRangeSet));
            NotifyParameterValuesChanged();
            ModelChanged?.Invoke(this, EventArgs.Empty);
        }

        return n;
    }

    /// <summary><see cref="FreeAiStackOptics"/> on a model set: the terms are chosen on <paramref name="primary"/> and freed
    /// (with the Einf ≥ 1 bound) in every model of <paramref name="models"/>. Returns how many were freed on the primary.</summary>
    private static int FreeStackOptics(ModelObject primary, IReadOnlyList<ModelObject> models, double eMin)
    {
        var Model = primary;
        var meta = Optimize.CollectAllParamsForModel(Model);
        static bool Optical(string key) => key.Split('.')[0] is "A" or "B" or "Einf" or "Amp" or "En" or "Br" or "Eg";
        var films = Model.Layers.Select((l, i) => (l, i))
            .Where(x => !x.l.IsSubstrate && x.l.Material is not EMAModel { IsRoughness: true }
                        && (x.l.Name ?? "").Contains("AI v2", StringComparison.Ordinal)
                        && !(x.l.Name ?? "").Contains("your layer", StringComparison.Ordinal)   // the user's under-layer is known
                        && meta.Any(kv => kv.Value.LayerIndex == x.i && Optical(kv.Key)))
            .ToList();
        if (films.Count < 2) return 0;   // a stack of two parameterized films only

        int n = 0;
        var freedKeys = new List<string>();
        foreach (var (_, i) in films)
            foreach (var kv in meta)
                if (kv.Value.LayerIndex == i && Optical(kv.Key) && !kv.Value.Ref.Fit && string.IsNullOrEmpty(kv.Value.Ref.CoupledTo)
                    && IsEnabledTerm(Model, kv.Value)
                    // Eg: a Tauc-Lorentz gap only (a Cauchy's Urbach Eg is never fitted), and not one pinned below the spectrum
                    && !(kv.Key.StartsWith("Eg.", StringComparison.Ordinal)
                         && (!IsOscillatorParameter(Model, meta, kv.Key) || kv.Value.Ref.Value < eMin)))
                {
                    kv.Value.Ref.Fit = true;
                    freedKeys.Add(kv.Key);
                    n++;
                }

        foreach (var m in models)
        {
            if (ReferenceEquals(m, primary)) continue;
            var mm = Optimize.CollectAllParamsForModel(m);
            foreach (var k in freedKeys)
                if (mm.TryGetValue(k, out var fp)) fp.Ref.Fit = true;
        }

        // A free Einf below 1 is unphysical: the fit drove it to its 0.001 floor, trading it against the oscillator
        // amplitude. On these films it is bounded at 1, in every sample's model (bounds are not synced).
        if (n > 0)
            foreach (var m in models)
                foreach (var kv in Optimize.CollectAllParamsForModel(m))
                    if (kv.Key.StartsWith("Einf.", StringComparison.Ordinal) && films.Any(f => f.i == kv.Value.LayerIndex))
                    {
                        var p = kv.Value.Ref;
                        if (p.Min < 1.0) p.Min = 1.0;
                        if (p.Value < p.Min) p.SetValueSilently(p.Min);
                    }

        return n;
    }

    /// <summary>False for a parameter of a switched-off oscillator (freeing it would fit nothing).</summary>
    private static bool IsEnabledTerm(ModelObject m, Optimization.FitParameter fp)
    {
        if (fp.LayerIndex < 0 || fp.LayerIndex >= m.Layers.Count) return true;
        foreach (var om in EnumerateMaterialsDeep(m.Layers[fp.LayerIndex].Material).OfType<OscillatorModel>())
        {
            var osc = om.Params.Oscillators.FirstOrDefault(o => o.Parameters.Any(q => ReferenceEquals(q, fp.Ref)));
            if (osc != null) return osc.Enabled;
        }

        return true;
    }

    /// <summary>A per-sample parameter must lower the joint RMSE by this fraction to be kept.</summary>
    internal static double MsaParamGate = 0.05;

    /// <summary>At most this many parameters are made per sample by the search.</summary>
    internal static int MsaMaxRounds = 4;

    /// <summary>A per-sample parameter goes back to shared when that costs under this fraction of the joint RMSE.</summary>
    internal static double MsaDropTol = 0.02;

    /// <summary>Worker count for parallel trial fits (each on its own model copies).</summary>
    private static int TrialParallelism => Math.Max(1, Environment.ProcessorCount - 2);

    /// <summary>
    /// Multi-sample parameter search (after <see cref="SetupThicknessMsa"/>): with thickness per sample, each other
    /// fitted parameter is tried per sample, one at a time, on clones; the one that lowers the joint RMSE most is
    /// kept if it gains at least <see cref="MsaParamGate"/>, and the search repeats. An oscillator's width and
    /// position are candidates only once its amplitude is per sample. At least one fitted parameter always stays
    /// shared (all per sample would just be separate fits). The result is applied to the live model and fitted.
    /// </summary>
    public async Task<MsaSearchResult> SearchMsaParametersAsync(Action<string> progress, CancellationToken ct)
    {
        if (!UseMsaPath || Model == null) return null;
        using var op = BeginOperation();
        ct = op.Cancellable(ct);
        var rig = BuildValidationRig();
        if (rig is not { Msa: true }) return null;

        var (added, before, after) = await Task.Run(() => SearchOnRig(rig, progress, ct), ct);

        // The search's solution goes to the live samples (values, then the per-sample flags): refitting the live model
        // from its pre-search state with every new per-sample term at once can land elsewhere (nitrides: 141 → 187).
        foreach (var rs in rig.Samples)
        {
            // by both datasets: every reflectance/transmittance sample has Data == null
            var live = Store.Samples.FirstOrDefault(s => ReferenceEquals(s.Data, rs.Data) && ReferenceEquals(s.Intensity, rs.Intensity)
                                                         && s.Model != null);
            if (live == null) continue;
            var src = Optimize.CollectAllParamsForModel(rs.Model);
            foreach (var kv in Optimize.CollectAllParamsForModel(live.Model))
                if (src.TryGetValue(kv.Key, out var s2) && double.IsFinite(s2.Ref.Value))
                    kv.Value.Ref.SetValueSilently(s2.Ref.Value);
        }

        foreach (var key in added)
            if (Optimize.CollectAllParamsForModel(Model).TryGetValue(key, out var fp)) fp.Ref.IsMSA = true;
        if (added.Count > 0)
        {
            SyncSharedParametersToAllSamples();
            CaptureSnapshot("Per-sample parameters (multi-sample)", ComputeCurrentMse(VisibleRangeSet));
            NotifyParameterValuesChanged();
            ModelChanged?.Invoke(this, EventArgs.Empty);
        }

        progress?.Invoke("Fitting…");
        double final = await FitSteadyAsync(ct);
        return new MsaSearchResult(added.Select(ShortParameterName).ToList(), before, double.IsFinite(final) ? final : after);
    }

    /// <summary>The parameter search of <see cref="SearchMsaParametersAsync"/> on a multi-sample rig (live clones or a
    /// trial's copies): returns the parameters made per sample and the joint RMSE before and after.</summary>
    private (List<string> Added, double Start, double Cur) SearchOnRig(ValidationRig rig, Action<string> progress, CancellationToken ct)
    {
        progress?.Invoke("Fitting all samples…");
        // The shared optics settle first with each sample's (seeded) thickness held: fitted together from the
        // start, a sample whose film differs drags its thickness to another fringe minimum (1L-41: 524 → 307 nm).
        var heldThickness = rig.Models.SelectMany(m => m.Layers)
            .Where(l => !l.IsSubstrate && l.Thickness is { IsMSA: true, Fit: true }).Select(l => l.Thickness).ToList();
        foreach (var t in heldThickness) t.Fit = false;
        rig.Fit(60);
        foreach (var t in heldThickness) t.Fit = true;
        double cur = rig.FitTrial(60);
        double start = cur;
        var baseline = rig.Serialize();
        var chosen = new List<string>();

        var meta = Optimize.CollectAllParamsForModel(rig.Primary);
        var shared = meta.Where(kv => kv.Value.Ref.Fit && !kv.Value.Ref.IsMSA && string.IsNullOrEmpty(kv.Value.Ref.CoupledTo)
                                      && !kv.Key.Contains('['))
            .Select(kv => kv.Key).ToList();
        var refModel = rig.Primary;
        var strengthOf = shared.ToDictionary(k => k,
            k => IsOscillatorParameter(refModel, meta, k) ? OscillatorStrengthKey(refModel, meta, k) : null);

        void MarkMsa(ModelObject m, string key)
        {
            if (Optimize.CollectAllParamsForModel(m).TryGetValue(key, out var fp)) fp.Ref.IsMSA = true;
        }

        // Back to shared: every sample's value set to their mean (a shared parameter has one value).
        void MarkShared(ValidationRig r0, string key)
        {
            var refs = r0.Models.Select(m => Optimize.CollectAllParamsForModel(m).TryGetValue(key, out var fp) ? fp.Ref : null)
                .Where(r => r != null).ToList();
            if (refs.Count == 0) return;
            double mean = refs.Average(r => r.Value);
            foreach (var r in refs) { r.IsMSA = false; r.SetValueSilently(mean); }
        }

        // Forward (add the best per-sample parameter while it gains MsaParamGate) and backward passes (a chosen one
        // whose return to shared costs under MsaDropTol contributed nothing — a short trial fit can pass the gate and
        // the term then turns out redundant once everything is refit, taking a slot: SiO2/SiNx map, TL Br in, Cauchy B
        // out, 3 vs 1.8) alternate, at most three cycles. A dropped parameter is not tried again.
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        for (int cycle = 0; cycle < 3; cycle++)
        {
            bool changed = false;
            while (chosen.Count < MsaMaxRounds && chosen.Count + 1 < shared.Count)
            {
                var candidates = shared.Where(k => !chosen.Contains(k) && !dropped.Contains(k)
                    && (strengthOf[k] == null || strengthOf[k] == k || chosen.Contains(strengthOf[k]))).ToList();
                // every candidate's trial on its own rig copy, in parallel (independent fits: the same result as one
                // after another), each fitted until it settles; the best by RMSE at decision precision, ties to the
                // earlier candidate
                progress?.Invoke($"Trying {candidates.Count} parameters per sample…");
                var trial = new double[candidates.Count];
                var snap = baseline;
                Parallel.For(0, candidates.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = TrialParallelism }, ci =>
                {
                    var r2 = rig.Fork(snap);
                    r2.MutateAll(m => MarkMsa(m, candidates[ci]));
                    trial[ci] = r2.FitTrial();
                });
                string best = null;
                double bestMse = cur;
                for (int ci = 0; ci < candidates.Count; ci++)
                    if (DecisionPrecision.Better(trial[ci], bestMse)) { bestMse = trial[ci]; best = candidates[ci]; }

                rig.Restore(baseline);
                if (best == null || DecisionPrecision.Round(bestMse) > DecisionPrecision.Round(cur) * (1 - MsaParamGate)) break;

                rig.MutateAll(m => MarkMsa(m, best));
                cur = Math.Min(bestMse, rig.FitTrial(60));
                baseline = rig.Serialize();
                chosen.Add(best);
                changed = true;
            }

            // backward: every chosen parameter's return to shared tried in parallel from the same state; the
            // cheapest one within MsaDropTol goes, then again (a strength parameter whose oscillator still has
            // per-sample children stays)
            while (true)
            {
                var droppable = chosen.Where(key => !chosen.Any(k => k != key && strengthOf.TryGetValue(k, out var sk) && sk == key)).ToList();
                if (droppable.Count == 0) break;
                progress?.Invoke($"Checking {droppable.Count} per-sample parameters…");
                var res = new (double Mse, List<string> State)[droppable.Count];
                var snap = baseline;
                Parallel.For(0, droppable.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = TrialParallelism }, di =>
                {
                    var r2 = rig.Fork(snap);
                    MarkShared(r2, droppable[di]);
                    double mse = r2.FitTrial(60);
                    res[di] = (mse, r2.Serialize());
                });
                int bd = -1;
                for (int di = 0; di < droppable.Count; di++)
                    if (DecisionPrecision.Round(res[di].Mse) <= DecisionPrecision.Round(cur) * (1 + MsaDropTol)
                        && (bd < 0 || DecisionPrecision.Better(res[di].Mse, res[bd].Mse))) bd = di;
                if (bd < 0) break;
                cur = Math.Min(cur, res[bd].Mse);
                baseline = res[bd].State;
                chosen.Remove(droppable[bd]);
                dropped.Add(droppable[bd]);
                changed = true;
            }
            rig.Restore(baseline);

            if (!changed) break;
        }

        return (chosen, start, cur);
    }

    /// <summary>
    /// The AI multi-sample fit from one starting model, entirely on copies (the live model is untouched): the model on
    /// every sample, the shared fit, both films' optics freed for a parameterized stack, thickness per sample seeded from
    /// <paramref name="seeds"/>, the parameter search. Returns the joint RMSE — several starting models run in
    /// parallel this way and only the best is then applied to the live model.
    /// </summary>
    public Task<double> TrialAutoMsaAsync(ModelObject start, IReadOnlyDictionary<EllipsometryData, ModelObject> seeds, CancellationToken ct)
    {
        var src = Store.GetFitSamples().Where(x => !x.IsIntensity && x.Data != null).ToList();
        if (src.Count < 2 || start == null) return Task.FromResult(double.NaN);
        double eMin = MeasuredData?.Wavelengths is { Length: > 0 } w ? 1239.84193 / w.Max() : 0;
        bool useRange = VisibleRangeSet;
        return Task.Run(() =>
        {
            var clones = src.Select(x =>
            {
                var m = ModelClone.DeepClone(start);
                foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) fp.Ref.Increment = 0;
                return new SampleEntry
                {
                    DataType = x.DataType, Data = x.Data, Intensity = x.Intensity, Model = m,
                    FitWeightPercent = x.FitWeightPercent, IsSelected = x.IsSelected, Label = x.Label,
                };
            }).ToList();
            var rig = new ValidationRig { Msa = true, Samples = clones, UseRange = useRange };
            // no shared fit first: one thickness for every sample wrecks a stack (SiO2/SiNx map: 2.6 → 378)
            FreeStackOptics(rig.Primary, rig.Models.ToList(), eMin);         // both films' optics, a parameterized stack
            foreach (var m in rig.Models)                                    // thickness per sample (roughness stays shared)
                foreach (var layer in m.Layers)
                    if (!layer.IsSubstrate && layer.Material is not EMAModel { IsRoughness: true } && layer.Thickness is { Fit: true } t
                        && string.IsNullOrEmpty(t.CoupledTo))
                        t.IsMSA = true;
            SeedThickness(clones, seeds, useRange, ct);
            return SearchOnRig(rig, null, ct).Cur;
        }, ct);
    }

    /// <summary>Fit-enabled, uncoupled parameters of the live model.</summary>
    private int CountFitParameters() => Model == null ? 0
        : Optimize.CollectAllParamsForModel(Model).Values.Count(fp => fp.Ref.Fit && string.IsNullOrEmpty(fp.Ref.CoupledTo));

    /// <summary>
    /// Makes every fitted film thickness a multi-sample (per-sample) parameter — the default after appending data from
    /// other samples to separate thickness from the optical constants. Roughness stays shared. Each sample's thicknesses
    /// start from <paramref name="seeds"/> (that sample's own fit, e.g. the AI's, keyed by its data) when given, else a
    /// scan. Returns how many.
    /// </summary>
    public int SetupThicknessMsa(IReadOnlyDictionary<EllipsometryData, ModelObject> seeds = null)
    {
        int n = MarkFilmThicknessPerSample();
        if (n > 0)
        {
            SeedPerSampleThickness(seeds);
            ThicknessPerSampleDone();
        }

        return n;
    }

    /// <summary><see cref="SetupThicknessMsa"/> with the thickness scan on copies, off the UI thread and cancellable (a
    /// cancelled scan leaves every sample as it was).</summary>
    private async Task<int> SetupThicknessMsaAsync(IReadOnlyDictionary<EllipsometryData, ModelObject> seeds, CancellationToken ct)
    {
        var before = CaptureModelState();
        int n = MarkFilmThicknessPerSample();
        if (n == 0) return 0;

        var copies = Store.Samples.Select(s => new SampleEntry
        {
            DataType = s.DataType, Data = s.Data, Intensity = s.Intensity,
            Model = s.Model == null ? null : ModelClone.DeepClone(s.Model),
        }).ToList();
        Optimize.BindCrossSampleLayerCouplings(copies.Select(c => c.Model).ToList());   // the worker reads no live model
        bool useRange = VisibleRangeSet;
        try
        {
            await Task.Run(() => SeedThickness(copies, seeds, useRange, ct), ct);
        }
        catch (OperationCanceledException)
        {
            RestoreModelJson(before);
            throw;
        }

        // the chosen per-sample thicknesses onto the live samples (the copies have the same layers)
        for (int i = 0; i < copies.Count && i < Store.Samples.Count; i++)
        {
            var from = copies[i].Model;
            var to = Store.Samples[i].Model;
            if (from == null || to == null) continue;
            for (int li = 0; li < to.Layers.Count && li < from.Layers.Count; li++)
                if (to.Layers[li].Thickness is { IsMSA: true } t)
                    t.SetValueSilently(from.Layers[li].Thickness.Value);
        }

        ThicknessPerSampleDone();
        return n;
    }

    /// <summary>Marks every fitted, uncoupled film thickness per sample (roughness stays shared) and gives the other
    /// samples the designation. Returns how many.</summary>
    private int MarkFilmThicknessPerSample()
    {
        if (Model == null) return 0;
        int n = 0;
        foreach (var layer in Model.Layers)
        {
            if (layer.IsSubstrate || layer.Material is EMAModel { IsRoughness: true } || layer.Thickness is not { Fit: true } t) continue;
            if (!string.IsNullOrEmpty(t.CoupledTo)) continue;
            t.IsMSA = true;
            n++;
        }

        if (n > 0) SyncSharedParametersToAllSamples();
        return n;
    }

    private void ThicknessPerSampleDone()
    {
        CaptureSnapshot("Thickness per sample (multi-sample)", ComputeCurrentMse(VisibleRangeSet));
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    public double ComputeCurrentMse() => ComputeCurrentMse(useRange: false);

    /// <summary>The current model's RMSE (no fit). <paramref name="useRange"/>: over each dataset's range (the analysis
    /// window and unticked LEDs the fit used), so it compares with a fit's RMSE.</summary>
    private double ComputeCurrentMse(bool useRange)
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData || Model == null || Model.Layers.Count == 0) return double.NaN;
        try
        {
            if (UseMsaPath)
            {
                // Combined weighted MSE across all datasets included in the fit (joint-LM metric).
                var fitSamples = FitSampleSet();
                if (fitSamples.Count == 0) return double.NaN;   // nothing is fitted (only R/T data, intensity fit off)
                var all = Store.Samples.ToList();
                foreach (var fs in all)
                    if (fs.Model == null) fs.Model = ModelClone.DeepClone(Model);
                return JointFit(all, fitSamples, useRange: useRange).CurrentMse();
            }

            var opt = new Optimize(MeasuredData, Model, maxIter: 1, useRangeFilter: useRange);
            return opt.ComputeMSE(opt.ComputeModel());
        }
        catch
        {
            return double.NaN;
        }
    }

    // ---- Optical-constant extraction (point-by-point / Gaussian basis) ---

    /// <summary>Extraction method for a layer's optical constants.</summary>
    public enum ExtractMethod { PointByPoint, GaussianBasis, GaussianNkRefine, SparsePursuit, BSplineMarch }

    /// <summary>
    /// Point-by-point (nk) extraction inverts (n,k) at every measured wavelength - ellipsometry
    /// and/or reflectance, combined over their union grid - so it is available whenever any data
    /// is loaded.
    /// </summary>
    public bool CanPointByPoint => MeasuredData != null || HasIntensitySamples;

    /// <summary>
    /// Human-readable state of LED bandwidth correction for the loaded ellipsometry data: it is
    /// applied to the model only when the toggle is on AND the data carries LED lineshapes with
    /// nonzero width matching the wavelength grid. If any condition fails the model is computed
    /// monochromatically, which mismatches the (bandwidth-limited) measured data at sharp features.
    /// </summary>
    public string LedCorrectionStatus
    {
        get
        {
            var ell = MeasuredData ?? Store.Samples.FirstOrDefault(s => !s.IsIntensity)?.Data;
            bool toggle = Model?.LedCorrectionEnabled ?? false;
            var ls = ell?.LedLineshapes;
            int n = ls?.Count ?? 0;
            int wls = ell?.Wavelengths?.Length ?? 0;
            int withWidth = ls?.Count(l => l != null && l.W > 0) ?? 0;

            if (ell == null) return "LED correction: n/a (no ellipsometry data)";
            if (!toggle) return "LED correction: OFF (toggle disabled)";
            if (n == 0) return "LED correction: OFF (data has no LED lineshapes)";
            if (n != wls) return $"LED correction: OFF (lineshape count {n} != {wls} wavelengths)";
            if (withWidth == 0) return "LED correction: OFF (all lineshape widths are 0)";

            double avgW = ls.Where(l => l != null && l.W > 0).Average(l => l.W);
            return $"LED correction: ON ({withWidth} LEDs, avg FWHM {avgW:0.#} nm)";
        }
    }

    /// <summary>
    /// Replaces the given layer's material with optical constants extracted directly from the data.
    /// Point-by-point produces a tabulated dispersion (thickness fixed); the Gaussian basis builds a
    /// Oscillator model by cumulatively adding equally-spaced Gaussians (thickness floats).
    /// </summary>
    public async Task ExtractOpticalConstantsAsync(int layerIndex, ExtractMethod method, double spacingEv, Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        if (Model == null || layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData) return;
        if (method == ExtractMethod.PointByPoint) RequireReflectionEllipsometry();
        using var op = BeginOperation();
        ct = op.Cancellable(ct);

        // Extraction always spans the full measured range (the user zooms into the transparent region
        // only to watch the fit; it should not limit which wavelengths are extracted).
        var (fullMin, fullMax) = FullMeasuredWavelengthSpan();

        CaptureSnapshot("Before extraction", ComputeCurrentMse());
        var userFit = CaptureFitConfig(Model);

        // n,k extraction shouldn't run (or be skewed by) the depolarizing forward-model features.
        // Disabling them avoids the per-evaluation cost multiplier (e.g. the 9-point non-uniformity
        // average compounding over every extraction fit) and keeps the oscillator fit clean. The
        // user's settings are restored afterward.
        bool savedTnu = Model.ThicknessNonUniformityEnabled;
        bool savedSpread = Model.AngleSpreadEnabled;
        bool savedBackside = Model.IncludeBacksideReflection;
        bool savedDepol = Model.IncludeDepolarization;
        bool savedMueller = Model.MuellerModeling;   // the extraction fits N, C, S
        Model.ThicknessNonUniformityEnabled = false;
        Model.AngleSpreadEnabled = false;
        Model.IncludeBacksideReflection = false;
        Model.IncludeDepolarization = false;
        Model.MuellerModeling = false;

        try
        {
            if (method == ExtractMethod.PointByPoint)
            {
                // Combined per-wavelength inversion over the union of the ellipsometry and
                // reflectance grids: every wavelength is fit (n,k) against whatever data exist
                // there (N/C/S and/or R), marching toward the UV with continuity seeding.
                var ell = MeasuredData ?? Store.Samples.FirstOrDefault(s => !s.IsIntensity)?.Data;
                var refls = Store.Samples
                    .Where(s => s.DataType == SampleDataType.Reflection && s.Intensity != null)
                    .Select(s => s.Intensity)
                    .ToList();
                if (ell == null && refls.Count == 0) return;

                // Selected range = the visible (zoomed) window: inside it each wavelength is a
                // normal fit seeded from the model; outside it the fit extrapolates from the edge.
                double selMin = VisibleRangeMin, selMax = VisibleRangeMax;

                // Run on a clone so the live model isn't mutated on a background thread, then commit.
                // Every other open ellipsometry sample joins the fit through its own model clone.
                var working = ModelClone.DeepClone(Model);
                var extraEll = ExtraEllForExtraction(ell, working);
                // With LED data the n,k at the measured wavelengths are fitted as corrections to the existing layer's
                // n,k (which keeps its shape between them), with the user's model options on, the depolarization
                // included (see OpticalConstantExtractor.RawNkFit; the SDK's Fitting.FitNk runs the same).
                var options = (savedTnu, savedSpread, savedBackside, savedDepol);
                var tab = await Task.Run(() =>
                    OpticalConstantExtractor.RawNkFit(working, ell, refls, extraEll, layerIndex, selMin, selMax, options, progress, ct));
                if (tab != null)
                {
                    Model.Layers[layerIndex].Material = tab;
                    Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "Tabulated");
                }

                RequestVisibleRange(fullMin, fullMax);
            }
            else if (method == ExtractMethod.GaussianBasis)
            {
                await ExtractGaussianBasisAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct);
            }
            else if (method == ExtractMethod.SparsePursuit)
            {
                await ExtractSparsePursuitAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct);
            }
            else if (method == ExtractMethod.BSplineMarch)
            {
                await ExtractBSplineMarchAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct);
            }
            else
            {
                await ExtractGaussianNkRefineAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct);
            }
        }
        finally
        {
            Model.ThicknessNonUniformityEnabled = savedTnu;
            Model.AngleSpreadEnabled = savedSpread;
            Model.IncludeBacksideReflection = savedBackside;
            Model.IncludeDepolarization = savedDepol;
            Model.MuellerModeling = savedMueller;
            RestoreFitConfigOutsideLayer(userFit, layerIndex);
        }

        AlignSamplesToLiveModel();   // the other samples get the switches back before the RMSE is taken
        CaptureSnapshot("After extraction", ComputeCurrentMse());
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
    }

    /// <summary>
    /// Converts a layer's material to a KK B-spline, seeded from its current dispersion (typically a
    /// Cauchy transparent fit): each node's eps2 is sampled from the source (2 n k) and eps1 anchored
    /// via EpsInf, with nodes laid out at <paramref name="nodeSpacingEv"/> across the data range plus a
    /// few anchor nodes beyond each edge. The transparent nodes therefore come straight from the Cauchy
    /// fit; the user then frees and fits nodes from the transparent edge toward the UV. KK stays on.
    /// </summary>
    public async Task ConvertLayerToBSplineAsync(int layerIndex, double nodeSpacingEv)
    {
        if (Model == null || layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        if (!(nodeSpacingEv > 0)) nodeSpacingEv = 0.25;
        const double EvNm = 1239.84193;

        var (minNm, maxNm) = FullMeasuredWavelengthSpan();
        if (!(minNm > 0) || !(maxNm > minNm)) return;
        double minEv = EvNm / maxNm;
        double maxEv = EvNm / minNm;
        using var op = BeginOperation();

        CaptureSnapshot("Before B-spline convert", ComputeCurrentMse());

        var src = Model.Layers[layerIndex].Material;
        var bsp = BSplineModel.SeedFromDispersion(src, minEv, maxEv, nodeSpacingEv, kkConsistent: true);
        Model.Layers[layerIndex].Material = bsp;
        Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "B-Spline");

        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
    }

    /// <summary>
    /// Builds a Oscillator model on the layer. First the transparent background (Einf, then UVAmp, UVEn,
    /// IRAmp in turn) is fit to the data over the user's initial (transparent) region. Then equally
    /// spaced Gaussians (broadening = 2 x spacing) are added starting just above that region - far
    /// enough that the first Gaussian's tail has decayed before it reaches the transparent fit - and
    /// the window expands toward shorter wavelengths with each added oscillator. The real background
    /// (e1, ...) keeps fitting throughout; thickness stays fixed until the final full-range refit.
    /// </summary>
    private async Task ExtractGaussianBasisAsync(int layerIndex, double spacingEv, double dataMinWl, double dataMaxWl, Action<string> progress, System.Threading.CancellationToken ct = default, bool freezeBackground = false)
    {
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.3;
        // Oscillators are placed one broadening width apart and the broadening is the user
        // resolution, so spacing == broadening.
        double brEv = spacingEv;
        const double EvNm = 1239.84193;

        progress?.Invoke($"Gaussian basis: broadening {brEv:G4} eV");

        var original = Model.Layers[layerIndex].Material;
        var wls = FullWavelengthsSorted();

        // Transparent region = the user's current visible range (they zoom there first). Its
        // short-wavelength edge marks where absorption begins; the background fit spans from there to
        // the longest data wavelength.
        double transparentMinWl = ResolveTransparentEdgeWl(dataMinWl, dataMaxWl, progress);
        double transparentMaxWl = dataMaxWl;

        // Seed the background to the starting (Cauchy) dispersion, then refine to the data.
        var genParams = new OscillatorParameters();
        OpticalConstantExtractor.FitBackgroundToCauchy(genParams, original, wls.Length > 0 ? wls : new[] { dataMinWl, dataMaxWl });
        var oscModel = new OscillatorModel(genParams);
        Model.Layers[layerIndex].Material = oscModel;
        Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "Oscillator");
        SetLayerThicknessFit(layerIndex, fit: false);

        // 1) Progressive background fit over the transparent region: e1, +UVAmp, +UVEn, +IRAmp.
        ApplyVisibleRange(transparentMinWl, transparentMaxWl);
        await FitBackgroundStepAsync(layerIndex, true, false, false, false, "Background e1", progress);
        await FitBackgroundStepAsync(layerIndex, true, true, false, false, "Background +UVAmp", progress);
        await FitBackgroundStepAsync(layerIndex, true, true, true, false, "Background +UVEn", progress);
        await FitBackgroundStepAsync(layerIndex, true, true, true, true, "Background +IRAmp", progress);
        await GenerateAsync();
        RequestVisibleRange(transparentMinWl, transparentMaxWl);

        // 2) March oscillators into the UV. Oscillator k is placed one broadening width BEYOND the
        // current fit-range edge, so it is fit "from outside" - only its tail reaches into the data
        // being fit, which lets its amplitude come up gently. Then the fit range expands by one
        // broadening (encompassing oscillator k), oscillator k+1 is placed one broadening beyond
        // the new edge, and so on. Every placed amplitude plus the e1 background terms (Einf, UVAmp,
        // UVEn) refit each step; thickness stays fixed until the final polish.
        double e0 = EvNm / transparentMinWl;   // high-energy edge of the transparent region
        double eMaxData = EvNm / dataMinWl;     // highest measured energy
        const int MaxOsc = 400;

        for (int k = 1; k <= MaxOsc; k++)
        {
            if (ct.IsCancellationRequested) break;

            double eOsc = e0 + k * brEv;          // new oscillator, one broadening beyond the edge
            double eEdge = e0 + (k - 1) * brEv;    // fit-range high-energy edge for this step

            // Seed from the previous oscillator's amplitude (continuity) so it starts on the
            // absorption curve rather than at ~0.
            double seed = LastGaussianAmplitude(layerIndex) ?? OpticalConstantExtractor.SeedAmplitude(original, eOsc);
            AddGaussianOscillator(layerIndex, seed, brEv, eOsc);

            // Fit range: short-wavelength edge trails the newest oscillator by one broadening; the
            // long-wavelength fringes stay in (they pin n*d).
            double winShort = EvNm / Math.Min(eMaxData, eEdge);
            ApplyVisibleRange(winShort, transparentMaxWl);

            // All placed amplitudes (+ e1 background unless frozen); thickness fixed. When the caller
            // freezes the background, eps1 stays pinned at its transparent-region fit so only the
            // oscillator amplitudes move (used by sparse pursuit to keep the fit from diverging).
            SetGaussianBuildFitFlags(layerIndex, fitThickness: false, activeAmplitudeWindow: -1, fitBackground: false, fitEinf: !freezeBackground, fitPole: !freezeBackground);
            EnsureBoundsIncludeValues(Model);
            EnforceGaussianBroadening(layerIndex, brEv);

            progress?.Invoke($"Gaussian {k} @ {eOsc:G4} eV");
            await RunFitStepAsync(maxIter: 40, useRange: true, smoothLayerIndex: layerIndex, smoothWeight: GaussianSmoothWeight);
            EnforceGaussianBroadening(layerIndex, brEv);

            await GenerateAsync();
            RequestVisibleRange(EvNm / Math.Min(eMaxData, eOsc), transparentMaxWl);

            if (eEdge >= eMaxData) break; // the fit range now covers the full measured span
        }

        // 3) Final polish over the full range: thickness, e1 and all amplitudes co-adjust together
        // (smoothness penalty active) to reconcile KK consistency with the interference fringes.
        // Skipped if cancelled - the partially built model is kept as-is.
        if (!ct.IsCancellationRequested)
        {
            ApplyVisibleRange(dataMinWl, dataMaxWl);
            SetGaussianBuildFitFlags(layerIndex, fitThickness: true, activeAmplitudeWindow: -1, fitBackground: false, fitEinf: !freezeBackground, fitPole: !freezeBackground);
            EnsureBoundsIncludeValues(Model);
            EnforceGaussianBroadening(layerIndex, brEv);
            progress?.Invoke("Gaussian refit");
            await RunFitStepAsync(maxIter: 60, useRange: false, smoothLayerIndex: layerIndex, smoothWeight: GaussianSmoothWeight);
            EnforceGaussianBroadening(layerIndex, brEv);
        }

        await GenerateAsync();
        RequestVisibleRange(dataMinWl, dataMaxWl);
    }

    /// <summary>
    /// nk + AutoOsc extraction. Uses the existing, proven point-by-point inversion to get n,k from the
    /// transparent (Cauchy) region toward the UV, then runs the AutoOscillator on that dispersion at the
    /// user's interval to produce a minimal, Kramers-Kronig-consistent Oscillator:
    ///   (1) point-by-point n,k, seeded from the trusted transparent edge and marched to the UV;
    ///   (2) AutoOsc - build a minimal Oscillator that reproduces that n,k (Gaussians on eps2 = 2 n k, the
    ///       eps1 background fit to the residual) at the user-defined oscillator interval.
    /// The layer ends as a Oscillator model. (No further data refit is done here - the earlier alternating
    /// nk/AutoOsc and the direct-to-data oscillator fits proved unstable; this keeps to the two pieces
    /// that behave.)
    /// </summary>
    private async Task ExtractGaussianNkRefineAsync(int layerIndex, double spacingEv, double dataMinWl, double dataMaxWl, Action<string> progress, System.Threading.CancellationToken ct = default)
    {
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.3;

        // Transparent (Cauchy) region = the user's visible/zoom window out to the longest wavelength;
        // its short-wavelength edge is where absorption begins and the n,k march starts.
        double transparentMinWl = ResolveTransparentEdgeWl(dataMinWl, dataMaxWl, progress);
        double transparentMaxWl = dataMaxWl;

        var grid = FullWavelengthsSorted();
        if (grid.Length == 0) grid = new[] { dataMinWl, dataMaxWl };

        // Step 1: existing point-by-point n,k inversion, seeded from the transparent edge and marched
        // to the UV (selection range = transparent window; outside it the fit extrapolates continuously).
        progress?.Invoke("Step 1/2: nk (transparent -> UV)");
        if (!await RunWholeSpectrumNkAsync(layerIndex, progress, ct, transparentMinWl, transparentMaxWl, holdKZeroWls: _transparentKZeroWls) || ct.IsCancellationRequested) return;

        // Step 2: AutoOsc on the extracted n,k at the user-defined oscillator interval (spacingEv).
        progress?.Invoke("Step 2/2: AutoOsc from nk");
        var nkMaterial = Model.Layers[layerIndex].Material;
        var rebuilt = await Task.Run(() =>
            OpticalConstantExtractor.BuildOscillatorFromDispersion(nkMaterial, grid, spacingEv, transparentMinWl, transparentMaxWl, progress, ct));
        if (ct.IsCancellationRequested) { RequestVisibleRange(dataMinWl, dataMaxWl); return; }
        if (rebuilt != null)
        {
            Model.Layers[layerIndex].Material = rebuilt;
            Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "Oscillator");
        }

        await GenerateAsync();
        RequestVisibleRange(dataMinWl, dataMaxWl);
    }

    /// <summary>
    /// B-spline UV-march extraction. Converts the layer's transparent (Cauchy) dispersion to a
    /// Kramers-Kronig B-spline and marches the eps2 nodes one at a time from the transparent edge into
    /// the UV, warm-starting each new node from its lower-energy neighbour and re-fitting all freed
    /// nodes against the data each step. The transparent nodes stay at eps2 = 0 (their normal
    /// dispersion is the KK tail of the band-edge nodes); EpsInf is frozen during the march and freed
    /// only in the final full-range polish so the constant transparent level settles. The layer ends as
    /// a KK B-spline. Works through the same joint (MSA) fit as the other extractions, so reflectance +
    /// ellipsometry are fit simultaneously.
    /// </summary>
    private async Task ExtractBSplineMarchAsync(int layerIndex, double spacingEv, double dataMinWl, double dataMaxWl, Action<string> progress, System.Threading.CancellationToken ct = default,
        double transparentEdgeWl = double.NaN)
    {
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.25;

        // Transparent (Cauchy) region = the user's visible/zoom window; its short-wavelength edge is
        // where absorption begins and the node march starts. A pipeline passes the edge it resolved
        // before its Stage 0 refit, so every stage uses the same one.
        double transparentMinWl = double.IsFinite(transparentEdgeWl)
            ? transparentEdgeWl
            : ResolveTransparentEdgeWl(dataMinWl, dataMaxWl, progress);

        // B-spline node spacing: always the FINEST spacing the data supports (~4 data points per node),
        // independent of the user's oscillator resolution. The spline is an intermediate dispersion -
        // whatever it smears is unrecoverable by every later stage (an organic's vibronic peaks ~0.2 eV
        // apart become one hump at 0.3 eV nodes, and the auto-osc then collapses three real oscillators
        // into a single band). The user's resolution input governs the OSCILLATOR placement only.
        const double EvNm = 1239.84193;
        int nData = FullWavelengthsSorted().Length;
        double span = Math.Max(0.1, EvNm / dataMinWl - EvNm / dataMaxWl);
        double bsplineSpacing = Math.Clamp(span / Math.Max(8.0, nData / 4.0), 0.12, 0.5);
        progress?.Invoke($"B-spline node spacing {bsplineSpacing:F2} eV (data-supported floor)");

        var opt = new BSplineExtractor.Options
        {
            SpacingEv = bsplineSpacing,
            TransparentMinWl = transparentMinWl,
            DataMinWl = dataMinWl,
            DataMaxWl = dataMaxWl,
            MaxIterPerStep = 25,
            // The joint fit does all the work in this mode; the chunked early-stop (BSplineExtractor)
            // still ends it as soon as the MSE plateaus, so the typical cost stays low.
            FinalIter = 400,
            // JOINT fit of all nodes from the transparent (eps2 = 0) seed, not the greedy march. The
            // march - in every variant tried - bakes in a spurious eps2 spike at the band edge: while
            // its window is still mostly transparent, the observed eps1 dispersion slope can only come
            // from the KK tail of the first free node, and that spike is a local minimum no later
            // cumulative refit or polish escapes (TiO2: march strands at RMSE ~147; the joint fit
            // from zero reaches 13.6 with a textbook eps2 band). The joint fit sees the real absorption
            // data from iteration one, so the weight lands on the true band directly. Collapse to an
            // empty dispersion (the historical reason for the march) is guarded by the fallback below.
            GreedyMarch = false,
            // Thickness/roughness are FIXED during the march but FREED in the final full-range polish
            // where the dense fringes pin them - without that the spline cannot reach the measured
            // reflectance and dumps the error into eps2.
            FitThicknessInFinal = true,
            FitRoughnessInFinal = true,
        };

        // Per-step fit: window the data, run the joint (MSA or single) fit, refresh the overlay.
        async Task<double> FitWindow(double minW, double maxW, int iter)
        {
            ApplyVisibleRange(minW, maxW);
            double mse = await RunFitStepAsync(maxIter: iter, useRange: true);
            await GenerateAsync();
            RequestVisibleRange(minW, maxW);
            return mse;
        }

        // NOTE: no transparent k=0 hold here - the point-by-point n,k stage (RunWholeSpectrumNkAsync) runs
        // AFTER this B-spline and overwrites the dispersion, so the k=0 hold there is what fixes the final
        // transparent eps2. Touching the B-spline would not change the end result.
        var preMarchJson = CaptureModelState();
        double preMse = ComputeCurrentMse();
        var bspResult = await BSplineExtractor.MarchAsync(Model, layerIndex, opt,
            (a, b, c) => FitWindow(a, b, c), progress, ct);
        double jointMse = ComputeCurrentMse();

        // Guard: a joint fit from the transparent seed can collapse to an empty dispersion, or stall
        // without ever lifting the absorption off zero (it ends near the starting no-absorption MSE).
        // Either way, fall back to the greedy march - it builds the absorption incrementally and
        // cannot collapse - and keep whichever result actually fits better.
        bool collapsed = bspResult == null || !bspResult.Params.Eps2Nodes.Any(p => p.Value > 0.05);
        bool stalled = double.IsFinite(preMse) && (!double.IsFinite(jointMse) || jointMse > 0.5 * preMse);
        if (!ct.IsCancellationRequested && !opt.GreedyMarch && (collapsed || stalled))
        {
            progress?.Invoke($"B-spline joint fit {(collapsed ? "collapsed" : "stalled")} (RMSE {jointMse:F2} from {preMse:F2}); retrying with the greedy march");
            var jointJson = CaptureModelState();
            RestoreModelJson(preMarchJson);
            opt.GreedyMarch = true;
            await BSplineExtractor.MarchAsync(Model, layerIndex, opt,
                (a, b, c) => FitWindow(a, b, c), progress, ct);

            double greedyMse = ComputeCurrentMse();
            if (double.IsFinite(jointMse) && jointMse < greedyMse)
                RestoreModelJson(jointJson);
        }

        Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "B-Spline");
        await GenerateAsync();
        RequestVisibleRange(dataMinWl, dataMaxWl);
    }

    /// <summary>
    /// Full automated extraction pipeline run from a single resolution prompt. Starting from the layer's
    /// transparent Cauchy fit it chains six stages, each refining the last:
    ///   1. B-spline UV march (robust, KK-consistent eps2 from the transparent edge into the UV);
    ///   2. Auto-oscillator: build a minimal Oscillator from that B-spline dispersion and replace the layer;
    ///   3. fit those oscillators (+ thickness, + any roughness) to the data;
    ///   4. point-by-point n,k (now well seeded by the fitted Oscillator) -> tabulated dispersion;
    ///   5. Auto-oscillator again from that n,k -> Oscillator;
    ///   6. fit the oscillators a final time.
    /// The layer ends as a fitted Oscillator. Depolarizing forward-model features are disabled for the
    /// duration (restored after), mirroring <see cref="ExtractOpticalConstantsAsync"/>.
    /// <para>When <paramref name="smoothNk"/> is true the per-pass point-by-point inversion uses the
    /// smoothness-coupled solver at a spectral resolution of half the oscillator spacing (cleaner,
    /// better-conditioned n,k); otherwise it uses the independent per-wavelength inversion.</para>
    /// </summary>
    public async Task RunMultiStepExtractionAsync(int layerIndex, double spacingEv, bool smoothNk, Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        if (Model == null || layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData) return;
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.25;
        using var op = BeginOperation();
        ct = op.Cancellable(ct);

        // Smoothing resolution for the n,k inversion: half the oscillator spacing (the empirical sweet
        // spot - the n,k resolves a bit finer than the oscillator basis). NaN => per-wavelength solver.
        double nkSmoothResEv = smoothNk ? 0.5 * spacingEv : double.NaN;

        var (fullMin, fullMax) = FullMeasuredWavelengthSpan();
        double transparentMinWl = ResolveTransparentEdgeWl(fullMin, fullMax, progress);
        double transparentMaxWl = fullMax;

        CaptureSnapshot("Before multi-step extraction", ComputeCurrentMse());
        var userFit = CaptureFitConfig(Model);

        bool savedTnu = Model.ThicknessNonUniformityEnabled;
        bool savedSpread = Model.AngleSpreadEnabled;
        bool savedBackside = Model.IncludeBacksideReflection;
        bool savedDepol = Model.IncludeDepolarization;
        bool savedMueller = Model.MuellerModeling;   // the extraction fits N, C, S
        Model.ThicknessNonUniformityEnabled = false;
        Model.AngleSpreadEnabled = false;
        Model.IncludeBacksideReflection = false;
        Model.IncludeDepolarization = false;
        Model.MuellerModeling = false;

        try
        {
            // 0) Pin the thickness with a transparent-range Cauchy fit, and record the transparent
            // wavelengths over which the downstream point-by-point n,k stages will hold k=0. For a thick
            // film at a slightly wrong thickness the per-wavelength inversion otherwise compensates by
            // putting spurious absorption (k>0) across the visible/transparent region; fitting the Cauchy
            // (k=0) over the transparent fringes first pins the thickness correctly, and holding k=0 there
            // during the inversion stops a residual thickness error from leaking back into visible k. Only
            // when the layer is still the starting transparent Cauchy (otherwise the expansion is reseeding
            // an already-extracted dispersion and the thickness is already set).
            if (layerIndex >= 0 && layerIndex < Model.Layers.Count
                && Model.Layers[layerIndex].Material is CauchyModel or CauchyFsModel)
            {
                progress?.Invoke("Stage 0: pin thickness (transparent Cauchy fit)");
                SetLayerThicknessFit(layerIndex, fit: true);
                ApplyVisibleRange(transparentMinWl, fullMax);
                await RunFitStepAsync(maxIter: 30, useRange: true);
                ApplyVisibleRange(fullMin, fullMax);     // clear the narrow window before Stage 1
            }

            _transparentKZeroWls = FullWavelengthsSorted().Where(w => w >= transparentMinWl).ToHashSet();
            if (ct.IsCancellationRequested) goto finish;

            // 1) B-spline UV march.
            progress?.Invoke("Stage 1/6: B-spline UV march");
            await ExtractBSplineMarchAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct, transparentMinWl);
            if (ct.IsCancellationRequested) goto finish;

            // 2) Auto-oscillator from the B-spline dispersion.
            progress?.Invoke("Stage 2/6: auto-oscillator from B-spline");
            if (!await BuildAndReplaceOscillatorAsync(layerIndex, spacingEv, transparentMinWl, transparentMaxWl, progress, ct)) goto finish;
            if (ct.IsCancellationRequested) goto finish;

            // 3) Fit the oscillators to the data. Track this Oscillator + its MSE as the running best.
            progress?.Invoke("Stage 3: fit oscillators");
            await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax);
            if (ct.IsCancellationRequested) goto finish;
            double bestMse = ComputeCurrentMse();
            var bestJson = CaptureModelState();

            // 4) Repeat the cycle point-by-point n,k -> auto-oscillator -> fit until the MSE stops
            // improving. Each pass reseeds the inversion from the improving Oscillator and converges down
            // over several cycles. Keep the best model across all passes; stop once NkPatience
            // consecutive passes fail to cut the MSE by at least NkMinRelGain (the cycle is
            // non-monotonic - the auto-oscillator step jumps the MSE up before the fit brings it back
            // down - so a single flat pass is tolerated).
            int sinceImproved = 0;
            for (int pass = 1; pass <= NkRefinePasses; pass++)
            {
                if (ct.IsCancellationRequested) break;

                // Point-by-point over the WHOLE spectrum (like the "Point-by-point (nk)" button with
                // no zoom): every wavelength is fit to NCS + reflectance, seeded from the current
                // fitted Oscillator, so the absorbing region's residual is actually fit - not extrapolated.
                progress?.Invoke($"n,k refine pass {pass}: point-by-point");
                if (!await RunWholeSpectrumNkAsync(layerIndex, progress, ct, smoothResEv: nkSmoothResEv, holdKZeroWls: _transparentKZeroWls)) break;
                if (ct.IsCancellationRequested) break;

                progress?.Invoke($"n,k refine pass {pass}: auto-oscillator");
                if (!await BuildAndReplaceOscillatorAsync(layerIndex, spacingEv, transparentMinWl, transparentMaxWl, progress, ct)) break;
                if (ct.IsCancellationRequested) break;

                progress?.Invoke($"n,k refine pass {pass}: fit");
                await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax);

                double mse = ComputeCurrentMse();
                double relGain = (bestMse - mse) / Math.Max(1e-9, bestMse);

                if (mse < bestMse - 1e-9)
                {
                    // Strictly better - always keep it as the running best.
                    bestMse = mse;
                    bestJson = CaptureModelState();
                }

                if (relGain >= NkMinRelGain)
                    sinceImproved = 0;                 // meaningful gain - keep going
                else if (++sinceImproved >= NkPatience)
                    break;                              // MSE has stopped improving
            }

            // Ensure the best-fitting model is the one left in place before the refine stage.
            if (bestJson != null && ComputeCurrentMse() > bestMse + 1e-9)
                RestoreModelJson(bestJson);

            // 5) Misfit-guided refinement: starting from the converged Oscillator, add oscillators where
            // the model still misses the DATA (e.g. small visible oscillators the eps2-based
            // auto-oscillator skips), refitting and keeping the best. This breaks the
            // nk -> auto-osc -> nk stalemate, which can only re-shuffle the existing oscillator count.
            // It captures the right features in the dispersion but can over-place oscillators.
            if (!ct.IsCancellationRequested)
            {
                progress?.Invoke("Stage 6: misfit-guided oscillator refine");
                (bestMse, bestJson) = await RefineByMisfitCoreAsync(
                    layerIndex, spacingEv, MisfitRefineMaxAdd, fullMin, fullMax, bestMse, bestJson, progress, ct,
                    absorbingMaxWl: transparentMinWl);
            }

            // 6) Finish with the auto-oscillator: rebuild it from the now-complete dispersion. This
            // consolidates the (possibly over-placed) oscillators to the minimal BIC set at the right
            // locations - a single Tauc-Lorentz where the band warrants it - and ends with the eps1
            // background fit (Einf/UVAmp/UVEn), so n is correct, not just k. The extraction ends here.
            if (!ct.IsCancellationRequested)
            {
                progress?.Invoke("Stage 7: final auto-oscillator (consolidate + eps1)");
                await BuildAndReplaceOscillatorAsync(layerIndex, spacingEv, transparentMinWl, transparentMaxWl, progress, ct);
            }

            // 7) Settle on the DATA. The final auto-oscillator fits eps1 to the DISPERSION (which has no
            // UV pole), so it leaves UVAmp ~ 0 and only matches the data as well as the dispersion did.
            // Free the oscillators, the eps1 background (Einf/UVAmp/UVEn) AND thickness/roughness and fit
            // to the measured data: the UV pole and amplitudes are then set by the data. This is the
            // manual step the user repeated; it takes the auto-osc result from MSE ~80 to single digits.
            if (!ct.IsCancellationRequested)
            {
                progress?.Invoke("Stage 8: final fit to data (to steady state)");
                await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, transparentMinWl, steadyState: true);
                PruneZeroAmplitudeOscillators(layerIndex);   // drop oscillators the fit zeroed out
            }

            // 9) Keep-best safety net across the consolidation. Stages 7-8 normally clean the model up,
            // but on a noisy dispersion the auto-oscillator rebuild can REGRESS it badly (it rebuilds
            // from a dispersion the misfit refine fit to the data, not the reverse, so spurious eps2
            // structure becomes spurious oscillators). Never return a model worse than the misfit-refined
            // best: if the consolidation didn't stay within a good-fit band, restore the pre-consolidation
            // model. The tolerance still prefers the cleaner, BIC-consolidated Stage 7-8 model whenever it
            // is competitive (a small MSE cost buys far fewer oscillators).
            if (!ct.IsCancellationRequested && bestJson != null)
            {
                double afterMse = ComputeCurrentMse();
                if (!double.IsFinite(afterMse) || afterMse > Math.Max(4.0, bestMse + 1.0))
                {
                    progress?.Invoke($"Stage 7-8 regressed (RMSE {afterMse:F2} vs best {bestMse:F2}); restoring pre-consolidation model");
                    RestoreModelJson(bestJson);
                }
            }
        }
        finally
        {
            Model.ThicknessNonUniformityEnabled = savedTnu;
            Model.AngleSpreadEnabled = savedSpread;
            Model.IncludeBacksideReflection = savedBackside;
            Model.IncludeDepolarization = savedDepol;
            Model.MuellerModeling = savedMueller;
            _transparentKZeroWls = null;   // don't leak the hold-k=0 set into later interactive extractions
            RestoreFitConfigOutsideLayer(userFit, layerIndex);
        }

    finish:
        // Every run ends here, a cancelled one too: the layer rows must rebind to the model the stages left.
        AlignSamplesToLiveModel();   // the other samples get the switches back before the RMSE is taken
        CaptureSnapshot(ct.IsCancellationRequested ? "After multi-step extraction (cancelled)" : "After multi-step extraction", ComputeCurrentMse());
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
        RequestVisibleRange(fullMin, fullMax);
    }

    /// <summary>
    /// B-spline extraction pipeline ("Extract Oscillator Model → B-spline march"). Starting from the
    /// user-confirmed transparent Cauchy fit it runs:
    ///   0. pin the thickness with a transparent-range Cauchy fit (only while the layer is still a Cauchy);
    ///   1. convert the Cauchy to a KK-consistent B-spline on a FIXED node grid spanning the full measured
    ///      range - transparent-region nodes pinned at eps2 = 0, eps2 &gt;= 0 everywhere - and march the
    ///      remaining node amplitudes ONE at a time from the transparent edge toward the UV, each seeded
    ///      from its lower-energy neighbour's result, expanding the fit window one node spacing per step;
    ///   2. convert the B-spline dispersion to a minimal Oscillator (the editor-style auto-oscillator);
    ///   3. fit the oscillators (+ thickness, roughness, eps1 background) to the data to steady state;
    ///   4. try alternate structural models - surface roughness, index grading, and both together -
    ///      keeping whichever fits meaningfully better than the plain stack.
    /// The layer ends as a fitted Oscillator (possibly graded and/or under a roughness layer).
    /// </summary>
    public async Task RunBSplineExtractionAsync(int layerIndex, double spacingEv, Action<string> progress = null, System.Threading.CancellationToken ct = default)
    {
        if (Model == null || layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData) return;
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.25;
        using var op = BeginOperation();
        ct = op.Cancellable(ct);

        var (fullMin, fullMax) = FullMeasuredWavelengthSpan();
        double transparentMinWl = ResolveTransparentEdgeWl(fullMin, fullMax, progress);
        double transparentMaxWl = fullMax;

        CaptureSnapshot("Before B-spline extraction", ComputeCurrentMse());
        var userFit = CaptureFitConfig(Model);

        bool savedTnu = Model.ThicknessNonUniformityEnabled;
        bool savedSpread = Model.AngleSpreadEnabled;
        bool savedBackside = Model.IncludeBacksideReflection;
        bool savedDepol = Model.IncludeDepolarization;
        bool savedMueller = Model.MuellerModeling;   // the extraction fits N, C, S
        Model.ThicknessNonUniformityEnabled = false;
        Model.AngleSpreadEnabled = false;
        Model.IncludeBacksideReflection = false;
        Model.IncludeDepolarization = false;
        Model.MuellerModeling = false;

        try
        {
            // 0) Pin the thickness with a transparent-range Cauchy fit (see RunMultiStepExtractionAsync
            // stage 0 for the full rationale) - only while the layer is still the starting Cauchy.
            // The thickness gets a GRID SEARCH (±30%, the existing Increment machinery) before the LM:
            // the whole recipe is anchored on this value (it stays frozen through the march), and a
            // transparent Cauchy fit can lock onto a fringe-slipped local minimum a few nm off, which
            // poisons every later stage (seen on TiO2: 208 nm local min vs 212.3 nm true).
            if (Model.Layers[layerIndex].Material is CauchyModel or CauchyFsModel)
            {
                progress?.Invoke("Stage 0: pin thickness (transparent Cauchy fit + grid search)");
                SetLayerThicknessFit(layerIndex, fit: true);

                // Transparent-window fit with a 2-D grid search: thickness (±30%) x Cauchy index
                // amplitude (±15%). Thickness and index are degenerate through n*d (the fringe
                // order), so a 1-D thickness grid with the index frozen just re-finds the same
                // wrong basin (TiO2: A=2.13/d=194 at RMSE 52 scores like the true A=2.03/d=206
                // at RMSE 7 when only d is scanned); scanning both breaks the degeneracy.
                async Task<double> TransparentFitAsync()
                {
                    var th = Model.Layers[layerIndex].Thickness;
                    double d0 = Math.Max(1.0, th.Value);
                    double savedMin = th.Min, savedMax = th.Max, savedInc = th.Increment;
                    th.Min = Math.Max(0.0, 0.7 * d0);
                    th.Max = Math.Max(th.Min + 1.0, 1.3 * d0);
                    th.Increment = Math.Max(0.5, 0.01 * d0);

                    var gridMat = Model.Layers[layerIndex].Material is GradedModel gm ? gm.Inner : Model.Layers[layerIndex].Material;
                    Parameter amp = gridMat switch
                    {
                        CauchyModel c => c.Params.A,
                        CauchyFsModel cf => cf.Params.N633,
                        _ => null,
                    };
                    double aMin = 0, aMax = 0, aInc = 0;
                    if (amp != null)
                    {
                        aMin = amp.Min; aMax = amp.Max; aInc = amp.Increment;
                        amp.Fit = true;
                        amp.Min = Math.Max(1.0, 0.85 * amp.Value);
                        amp.Max = 1.15 * Math.Max(1.0, amp.Value);
                        amp.Increment = 0.02;
                    }

                    ApplyVisibleRange(transparentMinWl, fullMax);
                    double mse = await RunFitStepAsync(maxIter: 40, useRange: true);
                    ApplyVisibleRange(fullMin, fullMax);

                    th.Min = savedMin;
                    th.Max = savedMax;
                    th.Increment = savedInc;
                    if (amp != null)
                    {
                        amp.Min = aMin;
                        amp.Max = aMax;
                        amp.Increment = aInc;
                    }

                    return mse;
                }

                double plainMse = await TransparentFitAsync();
                var plainJson = CaptureModelState();

                // A real film's surface roughness shifts the transparent-window phase enough to strand
                // the plain Cauchy fit in a wrong thickness basin (TiO2: RMSE 51 at 193 nm without
                // roughness vs 7 at 206 nm with it) - and the march FREEZES this thickness, so a bad
                // anchor poisons every later stage. The anchor therefore tries the roughness alternate
                // itself and keeps whichever transparent fit is meaningfully better. Grading is NOT
                // tried here: an index gradient adds enough transparent-window degeneracy to pull the
                // anchor into over-fitted wrong-thickness basins (verified on Si3N4: grading in the
                // anchor slid d to 118 nm vs the true 126 and the whole extraction collapsed) - the
                // grading decision belongs to the try-alternate-models gates at the end.
                if (!ct.IsCancellationRequested && AddPhysicalRoughness(Model, 2.0))
                {
                    foreach (var l in Model.Layers)
                        if (l.Material is EMAModel { IsRoughness: true }) l.Thickness.Fit = true;

                    double roughMse = await TransparentFitAsync();
                    if (double.IsFinite(roughMse) && roughMse < plainMse * 0.97 && plainMse - roughMse > 0.02)
                        progress?.Invoke($"Stage 0: transparent region prefers roughness (RMSE {roughMse:F2} vs {plainMse:F2})");
                    else
                        RestoreModelJson(plainJson);
                }

                progress?.Invoke($"Stage 0: thickness {Model.Layers[layerIndex].Thickness.Value:F2} nm");
            }

            if (ct.IsCancellationRequested) goto finish;

            var anchorJson = CaptureModelState();

            // 1) B-spline march: fixed node grid, transparent nodes pinned at zero, one node at a time.
            progress?.Invoke("Stage 1/4: B-spline march");
            await ExtractBSplineMarchAsync(layerIndex, spacingEv, fullMin, fullMax, progress, ct, transparentMinWl);
            if (ct.IsCancellationRequested) goto finish;

            double splineMse = ComputeCurrentMse();
            var splineJson = CaptureModelState();
            bool dispersionIsBspline = true;

            // 1b) Point-by-point rescue. The joint spline fit can strand in a wrong basin far above
            // what ANY smooth dispersion achieves (the 37nm organic: spline RMSE 11.4 where a
            // point-by-point n,k reaches ~1 - a nearly transparent film whose weak in-range humps the
            // stranded spline replaced with nothing, so every later stage built oscillators from a
            // structureless curve). Two-step inversion from the ANCHORED CAUCHY (not the stranded
            // spline: a local relaxation seeded there stays in its basin - measured 8.2 vs the 1.1
            // the Cauchy-seeded march reaches): the independent per-wavelength march finds the right
            // basin via continuity seeding, then the smoothness-coupled pass (seeded from that
            // result) removes the per-wavelength noise the auto-osc would otherwise chase. Adopted
            // as the oscillator source only when it beats the spline by >= 50% in variance (a
            // healthy spline - TiO2/Si3N4 - ties it, and its KK external nodes are worth keeping
            // for the beyond-the-edge sampling retry).
            if (!ct.IsCancellationRequested && double.IsFinite(splineMse))
            {
                progress?.Invoke("Stage 1b: point-by-point n,k check");
                var holdK = FullWavelengthsSorted().Where(w => w >= transparentMinWl).ToHashSet();

                RestoreModelJson(anchorJson);
                double nkMse = double.NaN;
                ModelUndoState nkJson = null;
                if (await RunWholeSpectrumNkAsync(layerIndex, progress, ct, holdKZeroWls: holdK))
                {
                    nkMse = ComputeCurrentMse();
                    nkJson = CaptureModelState();

                    double nkResEv = Math.Max(0.05, 0.5 * spacingEv);
                    if (await RunWholeSpectrumNkAsync(layerIndex, progress, ct, smoothResEv: nkResEv, holdKZeroWls: holdK))
                    {
                        double smoothMse = ComputeCurrentMse();
                        if (double.IsFinite(smoothMse) && smoothMse < nkMse * 1.2)
                        {
                            nkMse = Math.Min(nkMse, smoothMse);
                            nkJson = CaptureModelState();
                        }
                    }
                }

                progress?.Invoke($"Stage 1b: point-by-point n,k RMSE {nkMse:F2} vs B-spline {splineMse:F2}");
                if (nkJson != null && double.IsFinite(nkMse) && nkMse * nkMse < 0.5 * splineMse * splineMse)
                {
                    progress?.Invoke("Stage 1b: the point-by-point n,k beats the stranded B-spline; using it as the oscillator source");
                    RestoreModelJson(nkJson);
                    await GenerateAsync();
                    splineMse = nkMse;
                    splineJson = nkJson;
                    dispersionIsBspline = false;
                }
                else
                {
                    RestoreModelJson(splineJson);
                    await GenerateAsync();
                }
            }
            if (ct.IsCancellationRequested) goto finish;

            // 2+3) Convert the dispersion to a minimal Oscillator and fit it (one retryable unit).
            // No UV-pole force-seed: the dispersion already carries above-range absorption in its
            // external nodes, and the force-seed drives the eps1 background into the degenerate
            // giant-pole split. The index gradient (if the anchor added one) refits alongside.

            async Task<double> BuildAndFitOscillatorAsync(bool extendBeyondData)
            {
                if (!await BuildAndReplaceOscillatorAsync(layerIndex, spacingEv, transparentMinWl, transparentMaxWl, progress, ct, extendBeyondData)) return double.NaN;
                if (ct.IsCancellationRequested) return double.NaN;
                progress?.Invoke($"Built: {DescribeLayerOscillators(layerIndex)}");

                await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, transparentMinWl, steadyState: true, seedUvPole: false,
                    fitGradient: Model.Layers[layerIndex].Material is GradedModel, holdWeakOscillatorsFirst: true);
                PruneZeroAmplitudeOscillators(layerIndex);
                progress?.Invoke($"After data fit: {DescribeLayerOscillators(layerIndex)}");

                // Far-UV band alternative. A gapped film whose real band peaks ABOVE the measured range
                // (Si3N4: T-L at ~9.3 eV vs a 6.5 eV data edge) has two competing representations: a
                // narrow in-range band with an inflated Einf (where the curve-seeded fit lands) and the
                // physical broad above-range band with a small Einf. They are separate LM basins - the
                // data fit cannot walk between them - so for a band still strong at the data edge the
                // second basin is tried explicitly and kept only if the DATA fit improves.
                if (!ct.IsCancellationRequested)
                {
                    double mseIn = ComputeCurrentMse();
                    var jsonIn = CaptureModelState();
                    var mat3 = Model.Layers[layerIndex].Material is GradedModel g3 ? g3.Inner : Model.Layers[layerIndex].Material;
                    if (mat3 is OscillatorModel osc3
                        && osc3.Params.Oscillators.Count == 1
                        && osc3.Params.Oscillators[0] is TaucLorentzOscillator tl3
                        && BandTruncatedAtUvEdge(osc3, fullMin, fullMax))
                    {
                        const double EvNm = 1239.84193;
                        progress?.Invoke("Stage 3b: far-UV band alternative");
                        tl3.En.Value = Math.Max(tl3.En.Value, EvNm / fullMin + 3.0);
                        tl3.Br.Value = Math.Max(tl3.Br.Value, 5.0);
                        tl3.Amp.Value = Math.Max(tl3.Amp.Value * 1.5, 30.0);
                        // The auto-osc pins Eg to ±0.3 eV around the onset it detects on the (node-spacing
                        // smeared) B-spline edge - typically HIGH. A broad far-UV band has a long soft rise,
                        // so the true gap sits lower; free Eg downward so the data can place it.
                        tl3.Eg.Min = Math.Max(0.5, tl3.Eg.Min - 1.5);
                        tl3.Eg.Value = Math.Max(tl3.Eg.Min, tl3.Eg.Value - 0.8);
                        osc3.Params.Background.Einf.Value = Math.Min(osc3.Params.Background.Einf.Value, 1.3);
                        osc3.Params.Background.UVAmp.Value = 0.0;

                        await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, transparentMinWl, steadyState: true, seedUvPole: false,
                            fitGradient: Model.Layers[layerIndex].Material is GradedModel);

                        double mseAlt = ComputeCurrentMse();
                        progress?.Invoke($"Far-UV alternative: RMSE {mseAlt:F3} vs in-range {mseIn:F3}");
                        if (!(double.IsFinite(mseAlt) && mseAlt < mseIn))
                            RestoreModelJson(jsonIn);
                    }
                }

                return ComputeCurrentMse();
            }

            progress?.Invoke("Stage 2/4: oscillator from B-spline");
            progress?.Invoke("Stage 3/4: fit oscillators");
            double mse3 = await BuildAndFitOscillatorAsync(extendBeyondData: false);
            if (ct.IsCancellationRequested || !double.IsFinite(mse3)) goto finish;

            // Retry with sampling beyond the data edge when the oscillator UNDERPERFORMS the very
            // B-spline it was built from - the signature of a band truncated by the measured range
            // (Si3N4: unextended 54 vs spline 43; retry with the external nodes in view reaches 43).
            // A healthy in-range build (synthetic film: 0.01 vs spline 85) never triggers the retry,
            // which protects it from the loosely-constrained external nodes' noise. Only meaningful
            // when the source dispersion IS a B-spline (a tabulated n,k has no external nodes).
            if (!ct.IsCancellationRequested && dispersionIsBspline && double.IsFinite(splineMse) && mse3 > splineMse * 1.1)
            {
                var jsonUnextended = CaptureModelState();
                RestoreModelJson(splineJson);
                progress?.Invoke("Stage 2 retry: sampling the dispersion beyond the data edge");
                double mseExt = await BuildAndFitOscillatorAsync(extendBeyondData: true);
                if (!(double.IsFinite(mseExt) && mseExt < mse3))
                    RestoreModelJson(jsonUnextended);
            }

            double bestMse = ComputeCurrentMse();
            var bestJson = CaptureModelState();
            progress?.Invoke($"Oscillator fit: RMSE {bestMse:F3}");

            // 3c) Misfit-guided oscillator refine - the "too few oscillators" catcher. When the fitted
            // oscillator set clearly underperforms the dispersion it was built from (variance > 2x),
            // a real band the curve-space build missed is still in the data; add a Gaussian at the
            // worst data-misfit wavelength, refit, keep only significant improvements (integrated-eps2
            // gate + keep-best/revert, so "too many" cannot happen - a noise-level add is reverted).
            // A healthy build (oscillators ~ dispersion) skips this entirely.
            if (!ct.IsCancellationRequested && double.IsFinite(splineMse) && double.IsFinite(bestMse)
                && bestMse * bestMse > 2.0 * splineMse * splineMse)
            {
                progress?.Invoke($"Stage 3c: misfit-guided refine (oscillators {bestMse:F2} vs dispersion {splineMse:F2})");
                (bestMse, bestJson) = await RefineByMisfitCoreAsync(
                    layerIndex, spacingEv, MisfitRefineMaxAdd, fullMin, fullMax, bestMse, bestJson, progress, ct,
                    absorbingMaxWl: transparentMinWl, seedUvPole: false, holdWeakOscillatorsFirst: true);
                progress?.Invoke($"After misfit refine: {DescribeLayerOscillators(layerIndex)} (RMSE {bestMse:F2})");
            }

            // 4) Try alternate structural models; ends with the best variant (or the plain stack) restored.
            if (!ct.IsCancellationRequested)
            {
                progress?.Invoke("Stage 4/4: try alternate models");
                await TryAlternateModelsAsync(layerIndex, fullMin, fullMax, transparentMinWl, bestMse, bestJson, progress, ct);
            }
        }
        finally
        {
            Model.ThicknessNonUniformityEnabled = savedTnu;
            Model.AngleSpreadEnabled = savedSpread;
            Model.IncludeBacksideReflection = savedBackside;
            Model.IncludeDepolarization = savedDepol;
            Model.MuellerModeling = savedMueller;
            RestoreFitConfigOutsideLayer(userFit, layerIndex);
        }

    finish:
        // Every run ends here, a cancelled one or one that built no oscillator too: the stages leave a restored copy of
        // the model, which the layer rows must rebind to.
        AlignSamplesToLiveModel();   // the other samples get the switches back before the RMSE is taken
        CaptureSnapshot(ct.IsCancellationRequested ? "After B-spline extraction (cancelled)" : "After B-spline extraction", ComputeCurrentMse());
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
        RequestVisibleRange(fullMin, fullMax);
    }

    /// <summary>
    /// "Try alternate models" with explicit acceptance gates. From a clean baseline (any roughness /
    /// grading stripped and refit - stage 0 may have added roughness for the anchor, and it must now
    /// justify itself), each structural variant has to earn its keep:
    ///   roughness alone:     kept only if it cuts the baseline RMSE by at least 25%;
    ///   grading alone:       kept only if it cuts the baseline RMSE by at least 25%;
    ///   roughness + grading: kept only if together they cut the baseline RMSE by at least 50%.
    /// The winner is the best-fitting variant among those that passed their gate (the plain baseline
    /// otherwise). A small absolute floor keeps noise-level "wins" on near-perfect fits from adding
    /// structure.
    /// </summary>
    private async Task<(double Mse, ModelUndoState Json)> TryAlternateModelsAsync(
        int layerIndex, double fullMin, double fullMax, double absorbingMaxWl,
        double baseMse, ModelUndoState baseJson, Action<string> progress, System.Threading.CancellationToken ct)
    {
        // Gates are applied on the VARIANCE (chi-squared) scale - RMSE is an RMS, so "cuts the
        // RMSE by 25% / 50%" is evaluated as cutting the SQUARED RMSE (the residual variance)
        // by that fraction. This is the scale on which the reference percentages
        // transfer: verified on both calibration films (TiO2: roughness passes 25%, grading and the
        // combo correctly rejected; Si3N4: the roughness+grading combo's 44.8->28.2 = 60% variance
        // cut passes its 50% gate, while in raw-RMS terms it would misleadingly read as 37%).
        const double SingleGate = 0.25;   // roughness or grading alone: >= 25% variance reduction
        const double ComboGate = 0.50;    // roughness + grading together: >= 50% variance reduction
        const double MinAbsGain = 0.02;

        // The incoming stack may already carry roughness (stage 0's anchor) and is fully converged;
        // remember it so the variant with the SAME structure can warm-start from it instead of being
        // rebuilt cold from the stripped baseline (a cold rebuild loses a converged optimum to LM
        // path dependence - seen on TiO2: warm 18.59 vs cold 19.86 across a 18.79 gate).
        var incomingJson = baseJson;
        double incomingMse = baseMse;
        RestoreModelJson(baseJson);
        bool incomingRough = Model.Layers.Any(l => l.Material is EMAModel { IsRoughness: true });
        bool incomingGrade = Model.Layers[layerIndex].Material is GradedModel;
        bool incomingNegative = HasNegativeRoughness(Model);   // never kept: negative roughness is unphysical

        // Clean baseline: strip roughness and grading, refit.
        bool stripped = false;
        if (incomingRough) { LayerFactory.RemoveRoughness(Model); stripped = true; }
        if (Model.Layers[layerIndex].Material is GradedModel graded0) { Model.Layers[layerIndex].Material = graded0.Inner; stripped = true; }
        if (stripped)
        {
            progress?.Invoke("Alternate models: baseline (no roughness, no grading)...");
            await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl, steadyState: true, seedUvPole: false, holdWeakOscillatorsFirst: true);
            baseMse = ComputeCurrentMse();
            baseJson = CaptureModelState();
        }

        progress?.Invoke($"Alternate models: baseline RMSE {baseMse:F3}");

        var best = (Mse: baseMse, Json: baseJson, Name: "plain stack");
        foreach (var (name, addRough, addGrade, gate) in new[]
        {
            ("roughness", true, false, SingleGate),
            ("grading", false, true, SingleGate),
            ("roughness + grading", true, true, ComboGate),
        })
        {
            if (ct.IsCancellationRequested) break;

            // Warm start: when the incoming (already converged) stack has exactly this variant's
            // structure, refit from IT; otherwise build the variant from the stripped baseline.
            bool matchesIncoming = stripped && addRough == incomingRough && addGrade == incomingGrade;
            RestoreModelJson(matchesIncoming ? incomingJson : baseJson);

            if (!matchesIncoming)
            {
                if (addRough && !AddPhysicalRoughness(Model, addGrade ? 4.0 : 2.0)) continue;
                if (addGrade)
                {
                    if (Model.Layers[layerIndex].Material is not GradedModel)
                        Model.Layers[layerIndex].Material = new GradedModel(Model.Layers[layerIndex].Material);
                    // A non-zero seed: from exactly 0% the gradient's fit signal is weak and LM can
                    // stall at a token value; the sign corrects itself during the fit.
                    ((GradedModel)Model.Layers[layerIndex].Material).Inhomogeneity.Value = 8.0;
                }
            }
            else if (addRough)
            {
                AddPhysicalRoughness(Model, 0);   // a roughness carried in (the user's own) may not go negative either
            }

            progress?.Invoke($"Alternate model: {name}...");
            await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl, steadyState: true, fitGradient: addGrade, seedUvPole: false, holdWeakOscillatorsFirst: true);

            double mse = ComputeCurrentMse();
            var candJson = CaptureModelState();

            // The band and the structure are COUPLED: without the index gradient a far-UV band loses
            // to the squeezed in-range band, and without the far-UV band the gradient cannot show its
            // full improvement (Si3N4: only rough + grading + the ~9.3 eV T-L together reach the reference
            // fit). Give the roughness+grading combo one extra attempt from the physical far-UV seed.
            if (addRough && addGrade && !ct.IsCancellationRequested)
            {
                var matC = Model.Layers[layerIndex].Material is GradedModel gc ? gc.Inner : Model.Layers[layerIndex].Material;
                if (matC is OscillatorModel oscC
                    && oscC.Params.Oscillators.Count == 1
                    && oscC.Params.Oscillators[0] is TaucLorentzOscillator tlC
                    && BandTruncatedAtUvEdge(oscC, fullMin, fullMax))
                {
                    const double EvNm = 1239.84193;
                    progress?.Invoke($"Alternate model: {name} (far-UV band seed)...");
                    tlC.En.Value = Math.Max(tlC.En.Value, EvNm / fullMin + 3.0);
                    tlC.Br.Value = Math.Max(tlC.Br.Value, 5.0);
                    tlC.Amp.Value = Math.Max(tlC.Amp.Value * 1.5, 30.0);
                    // Free the auto-osc's tight Eg pin downward (see Stage 3b): the smeared B-spline
                    // edge over-reads the onset, and the true gap of a broad far-UV band sits lower.
                    tlC.Eg.Min = Math.Max(0.5, tlC.Eg.Min - 1.5);
                    tlC.Eg.Value = Math.Max(tlC.Eg.Min, tlC.Eg.Value - 0.8);
                    oscC.Params.Background.Einf.Value = Math.Min(oscC.Params.Background.Einf.Value, 1.3);
                    oscC.Params.Background.UVAmp.Value = 0.0;

                    await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl, steadyState: true, fitGradient: true, seedUvPole: false);

                    double mseAlt = ComputeCurrentMse();
                    if (double.IsFinite(mseAlt) && mseAlt < mse)
                    {
                        mse = mseAlt;
                        candJson = CaptureModelState();
                    }
                }
            }

            if (matchesIncoming && !incomingNegative && double.IsFinite(incomingMse) && incomingMse < mse)
            {
                mse = incomingMse;      // the refit drifted; the converged incoming model stands
                candJson = incomingJson;
            }

            double required = baseMse * Math.Sqrt(1.0 - gate);
            bool pass = double.IsFinite(mse) && mse <= required && baseMse - mse > MinAbsGain;
            progress?.Invoke($"Alternate model {name}: RMSE {mse:F3} (gate: <= {required:F3}): {(pass ? "PASSES" : "rejected")}");

            if (pass && mse < best.Mse)
                best = (mse, candJson, name);
        }

        RestoreModelJson(best.Json);
        progress?.Invoke(best.Name == "plain stack"
            ? $"Alternate models: no variant passed its gate; keeping the plain stack (RMSE {best.Mse:F3})"
            : $"Alternate models: {best.Name} wins (RMSE {best.Mse:F3})");
        await GenerateAsync();
        return (best.Mse, best.Json);
    }

    /// <summary>Restores the models from a keep-best or rollback point (<see cref="CaptureModelState"/>) — in
    /// multi-sample mode every sample's own model, so a rejected trial's per-sample values go too — and re-aligns
    /// the MSA sample models.</summary>
    private void RestoreModelJson(ModelUndoState st)
    {
        if (st == null) return;
        if (st.Samples is { Length: > 0 })
        {
            RestoreSampleModels(st);
            if (Store.ActiveSample?.Model is not { } active) return;
            Model = active;
        }
        else
        {
            var restored = st.Active == null ? null : JsonConvert.DeserializeObject<ModelObject>(st.Active, ModelJsonSettings);
            if (restored == null) return;
            Model = restored;
            if (Store.ActiveSample != null) Store.ActiveSample.Model = Model;
        }

        EnsureSharedStructureAcrossSamples();
        SyncSharedParametersToAllSamples();
    }

    /// <summary>
    /// Builds a minimal Oscillator from the layer's current dispersion (auto-oscillator) and replaces the
    /// layer's material with it. Returns false if the build produced nothing.
    /// </summary>
    private async Task<bool> BuildAndReplaceOscillatorAsync(int layerIndex, double spacingEv, double transparentMinWl, double transparentMaxWl, Action<string> progress, System.Threading.CancellationToken ct, bool extendBeyondData = false)
    {
        var grid = FullWavelengthsSorted();
        if (grid.Length == 0) { var (a, b) = FullMeasuredWavelengthSpan(); grid = new[] { a, b }; }

        // Build the Oscillator exactly as the dispersion editor's "Auto Oscillator" button does: place
        // oscillators over the absorbing region, then progressively (gated) fit the eps1 background.
        // This is what the manual workflow uses and avoids the runaway UV pole that the older
        // BuildOscillatorFromDispersion path produced.
        // An index-gradient wrapper is unwrapped for the build (the gradient is film structure, not
        // dispersion) and re-applied to the rebuilt oscillator afterwards.
        var layerMat = Model.Layers[layerIndex].Material;
        var gradedWrap = layerMat as GradedModel;
        var src = gradedWrap?.Inner ?? layerMat;

        // A band peaking beyond the measured range is invisible when the dispersion is sampled on the
        // measured grid alone, so the Tauc-Lorentz candidate seeds into a squeezed in-range band the
        // data fit cannot escape (Si3N4: the real T-L sits at ~9.3 eV vs the 6.5 eV data edge). The
        // B-spline's external "basis function" nodes carry FITTED knowledge of that above-range
        // absorption (KK-coupled into the measured data), so - when the caller asks - sample the
        // B-spline out to its top nodes. Opt-in only: for an in-range band the external nodes are
        // loosely constrained and extending the sampling feeds the seed their noise (the caller
        // retries with the extension only when the unextended oscillator fit underperforms the
        // B-spline it was built from).
        if (extendBeyondData && src is BSplineModel bspSrc && bspSrc.Params.NodeEnergies is { Length: > 2 } nodeEn)
        {
            const double EvNm = 1239.84193;
            double eDataMax = EvNm / grid[0];
            double eTop = nodeEn[^1];
            if (eTop > eDataMax + 0.05)
            {
                var extra = new List<double>();
                for (double e = eDataMax + 0.05; e <= eTop; e += 0.05)
                    extra.Add(EvNm / e);
                grid = extra.Concat(grid).ToArray();
            }
        }

        var rebuilt = await Task.Run(() =>
            OpticalConstantExtractor.BuildOscillatorEditorStyle(src, grid, spacingEv, transparentMinWl, transparentMaxWl, progress));
        if (ct.IsCancellationRequested || rebuilt == null) return false;

        if (gradedWrap != null)
        {
            var wrap = new GradedModel(rebuilt)
            {
                Type = gradedWrap.Type,
                Profile = gradedWrap.Profile,
            };
            wrap.Inhomogeneity.Value = gradedWrap.Inhomogeneity.Value;
            wrap.Inhomogeneity.Fit = gradedWrap.Inhomogeneity.Fit;
            wrap.TopPercent.Value = gradedWrap.TopPercent.Value;
            wrap.TopPercent.Fit = gradedWrap.TopPercent.Fit;
            wrap.BottomPercent.Value = gradedWrap.BottomPercent.Value;
            wrap.BottomPercent.Fit = gradedWrap.BottomPercent.Fit;
            wrap.ShapeRate.Value = gradedWrap.ShapeRate.Value;
            wrap.ShapeRate.Fit = gradedWrap.ShapeRate.Fit;
            wrap.ShapePower.Value = gradedWrap.ShapePower.Value;
            wrap.ShapePower.Fit = gradedWrap.ShapePower.Fit;
            wrap.ShapeSteepness.Value = gradedWrap.ShapeSteepness.Value;
            wrap.ShapeSteepness.Fit = gradedWrap.ShapeSteepness.Fit;
            wrap.Slices.Value = gradedWrap.Slices.Value;
            Model.Layers[layerIndex].Material = wrap;
        }
        else
        {
            Model.Layers[layerIndex].Material = rebuilt;
        }

        Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "Oscillator");
        await GenerateAsync();
        return true;
    }

    /// <summary>
    /// Fits a Oscillator layer to the data: every oscillator (Amp/En/Br), the eps1 background (Einf and
    /// the UV pole), the layer thickness, and any surface-roughness (EMA) thickness, over the full
    /// range. This is the "fit all parameters" step after the auto-oscillator build - thickness and
    /// roughness were held fixed through the B-spline extraction and are released here.
    /// </summary>
    private async Task FitOscillatorOscillatorsAsync(int layerIndex, double fullMin, double fullMax, double absorbingMaxWl = double.PositiveInfinity, bool steadyState = false, bool fitGradient = false, bool seedUvPole = true, bool holdWeakOscillatorsFirst = false)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(Model).Values) fp.Ref.Fit = false;

        SetLayerThicknessFit(layerIndex, fit: true);

        // A graded layer wraps its host material; free the gradient when asked and fit the HOST
        // oscillator parameters as usual (the collectors unwrap GradedModel the same way).
        var layerMat = Model.Layers[layerIndex].Material;
        if (layerMat is GradedModel gradedWrap)
        {
            if (fitGradient)
            {
                if (gradedWrap.Type == GradeType.Standard)
                {
                    gradedWrap.TopPercent.Fit = true;
                    gradedWrap.BottomPercent.Fit = true;
                }
                else
                {
                    gradedWrap.Inhomogeneity.Fit = true;
                }
            }

            layerMat = gradedWrap.Inner;
        }

        if (layerMat is OscillatorModel g)
        {
            const double EvNm = 1239.84193;
            g.Params.Background.Einf.Fit = true;
            g.Params.Background.UVAmp.Fit = true;
            g.Params.Background.UVEn.Fit = true;

            // Physical bound: eps1(infinity) >= 1 by definition. Without it the Einf <-> band/pole
            // degeneracy rails Einf to ~0 with an inflated far-UV band - an unphysical split that
            // destabilizes every subsequent structural comparison.
            g.Params.Background.Einf.Min = Math.Max(g.Params.Background.Einf.Min, 1.0);
            if (g.Params.Background.Einf.Value < 1.0) g.Params.Background.Einf.Value = 1.0;

            // Physical bound: the UV POLE energy must sit ABOVE the measured range - absorption
            // inside the range is a discrete oscillator's job, and with UVAmp near zero UVEn is
            // unidentifiable, so the LM can wander it to 0 where the pole term's eps1 contribution
            // flips sign (a nonsense Sellmeier pole at DC). Seen on TiO2: UVAmp 0.04 @ UVEn 0.
            double uvEnFloor = EvNm / fullMin + 0.5;
            g.Params.Background.UVEn.Min = Math.Max(g.Params.Background.UVEn.Min, uvEnFloor);
            if (g.Params.Background.UVEn.Value < uvEnFloor) g.Params.Background.UVEn.Value = uvEnFloor;

            // Lift the UV pole to at least 8 before the data fit (never reducing an already-fitted
            // value). The eps1-only auto-oscillator fit leaves UVAmp ~ 0, and the data LM cannot climb it
            // out of the 0-5 "stuck zone" (the gradient there is ~flat). Seeding it above that zone, with
            // the pole energy just above the measured range, lets the fit pull UVAmp to what the data
            // needs (or back down if there is little above-range absorption). This is the single change
            // that makes the automated result match the manual one - on these organic films the UV pole
            // supplies most of the visible n. Verified: without it the combined ell+refl fit stalls near
            // MSE 12 (UVAmp stuck at ~3); with it UVAmp climbs to ~22 and the fit reaches the user's
            // manual MSE 2.94 with the same 5 oscillators.
            // NOT used by the B-spline pipeline (seedUvPole = false): its dispersion already carries the
            // above-range absorption in the external spline nodes, and force-seeding the pole there just
            // drives the fit into the degenerate giant-pole split (Einf 0.4 + UVAmp 170 @ 10 eV instead
            // of the physical Einf ~2.1 + small pole).
            if (seedUvPole)
            {
                g.Params.Background.UVAmp.Value = Math.Max(g.Params.Background.UVAmp.Value, 8.0);
                g.Params.Background.UVEn.Value = Math.Max(g.Params.Background.UVEn.Value, EvNm / fullMin + 2.0);
            }

            // Constrain Gaussian oscillator energies to (just outside) the measured range so the fit
            // cannot drift one to an absurd IR/UV value (e.g. a 16000 nm oscillator) that does nothing
            // but clutter the model. Above-range absorption is the UV pole's job, not a discrete osc.
            // When the absorbing edge is known (absorbingMaxWl = transparent-region edge), use it as the
            // long-wavelength bound instead: it keeps oscillators OUT of the transparent IR, where one
            // parked at the clamp edge is pure spurious absorption that wrecks the later consolidation.
            double eLo = double.IsFinite(absorbingMaxWl) && absorbingMaxWl < fullMax
                ? EvNm / absorbingMaxWl
                : EvNm / fullMax - 0.3;
            double eHi = EvNm / fullMin + 0.5;
            foreach (var osc in g.Params.Oscillators)
            {
                osc.Fit = true;   // Amp/En/Br
                if (osc is GaussianOscillator ga)
                {
                    ga.En.Min = Math.Max(ga.En.Min, eLo);
                    ga.En.Max = Math.Min(ga.En.Max, eHi);
                    ga.En.Value = Math.Clamp(ga.En.Value, ga.En.Min, ga.En.Max);
                }

                // Physical floor: an electronic transition's broadening cannot be zero - the LM
                // otherwise collapses a band into a razor-thin spike (Br -> 0), a degenerate local
                // minimum that contributes a delta of absorption the data never resolves (seen as
                // TL Br=0.00 parked above the UV edge, doing a Sellmeier pole's job).
                var brP = osc switch
                {
                    GaussianOscillator gg => gg.Br,
                    TaucLorentzOscillator tt => tt.Br,
                    _ => null,
                };
                if (brP != null)
                {
                    brP.Min = Math.Max(brP.Min, 0.05);
                    if (brP.Value < brP.Min) brP.Value = brP.Min;
                }
            }
        }

        foreach (var l in Model.Layers)
            if (l.Material is EMAModel { IsRoughness: true }) l.Thickness.Fit = true;   // roughness released with thickness

        ApplyVisibleRange(fullMin, fullMax);
        EnsureBoundsIncludeValues(Model);
        foreach (var s in Store.Samples) EnsureBoundsIncludeValues(s.Model);

        // Weak bands cannot survive the backbone fit: while Einf / the UV pole / thickness are still
        // wrong, the LM's cheapest move is to zero a weak oscillator and let the pole absorb the
        // difference (measured on the 37nm organic: a free fit kills both weak visible bands and
        // lands at RMSE 3.26; fitting the backbone FIRST with the weak bands held, then
        // releasing everything, keeps all of them and lands at 2.98 - a better minimum AND the
        // physical structure). Hold = any oscillator whose peak in-range eps2 is below 25% of the
        // dominant one's; its parameters rejoin the fit for the final pass below.
        if (holdWeakOscillatorsFirst && layerMat is OscillatorModel gw && gw.Params.Oscillators.Count >= 2)
        {
            const double EvNmW = 1239.84193;
            var gridW = FullWavelengthsSorted();
            if (gridW.Length > 0)
            {
                var energiesW = gridW.Select(w => EvNmW / w).ToArray();
                var peaks = gw.Params.Oscillators
                    .Select(o => energiesW.Select(e => Math.Max(0.0, o.EvaluateEpsilon(e).de2)).DefaultIfEmpty(0.0).Max())
                    .ToArray();
                double maxPk = peaks.Max();
                var savedFlags = new List<(Parameter P, bool Fit)>();
                for (int i = 0; i < peaks.Length; i++)
                {
                    if (!(maxPk > 0) || peaks[i] >= 0.25 * maxPk) continue;
                    foreach (var p in gw.Params.Oscillators[i].Parameters)
                    {
                        savedFlags.Add((p, p.Fit));
                        p.Fit = false;
                    }
                }
                if (savedFlags.Count > 0)
                {
                    await RunFitStepAsync(maxIter: 80, useRange: false);
                    foreach (var (p, fit) in savedFlags) p.Fit = fit;
                }
            }
        }

        // The inner refine passes call this once per cycle (the loop itself supplies the iteration); the
        // final settle (steadyState) re-fits until the MSE plateaus, recovering the correlated eps1
        // background the way the user does by pressing Fit repeatedly.
        if (steadyState)
            await FitToSteadyStateAsync(maxIterPerPass: 80, useRange: false);
        else
            await RunFitStepAsync(maxIter: 80, useRange: false);
        await GenerateAsync();
    }

    /// <summary>
    /// Misfit-guided oscillator placement: fit the Oscillator layer, find the wavelength of largest data
    /// misfit (N/C/S and/or reflectance), add a Gaussian there, refit, and repeat - keeping the best
    /// model. This breaks the nk -> auto-osc -> nk stalemate by adding oscillators where the model
    /// actually misses the DATA (e.g. small visible oscillators the eps2-based auto-osc skips). Stops
    /// when an added oscillator no longer lowers the MSE, or after <paramref name="maxAdd"/> additions.
    /// </summary>
    public async Task RefineByMisfitAsync(int layerIndex, double spacingEv, int maxAdd, Action<string> progress, System.Threading.CancellationToken ct)
    {
        if (layerIndex < 0 || layerIndex >= Model.Layers.Count) return;
        if (Model.Layers[layerIndex].Material is not OscillatorModel) { progress?.Invoke("Misfit refine needs a Oscillator layer."); return; }

        var (fullMin, fullMax) = FullMeasuredWavelengthSpan();
        double brEv = spacingEv > 0 ? spacingEv : 0.3;
        double transparentMinWl = ResolveTransparentEdgeWl(fullMin, fullMax, progress);
        double transparentMaxWl = fullMax;

        using var op = BeginOperation();
        ct = op.Cancellable(ct);
        var userFit = CaptureFitConfig(Model);
        await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, transparentMinWl);
        double bestMse = ComputeCurrentMse();
        var bestJson = CaptureModelState();
        progress?.Invoke($"Misfit refine: start RMSE {bestMse:F2}");
        (bestMse, bestJson) = await RefineByMisfitCoreAsync(
            layerIndex, brEv, maxAdd, fullMin, fullMax, bestMse, bestJson, progress, ct,
            absorbingMaxWl: transparentMinWl);

        // Finish like the multi-step extraction: consolidate the over-placed oscillators to the
        // minimal BIC set (and fit the eps1 background), then settle on the data - keeping the
        // misfit-refined model if the consolidation regresses the fit (it can, on a noisy dispersion).
        // This is what turns a ~5-12 misfit result into the clean ~3 model the user fits by hand.
        if (!ct.IsCancellationRequested)
        {
            progress?.Invoke("Consolidate oscillators + final fit");
            await BuildAndReplaceOscillatorAsync(layerIndex, spacingEv, transparentMinWl, transparentMaxWl, progress, ct);
            if (!ct.IsCancellationRequested)
            {
                await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, transparentMinWl, steadyState: true);
                PruneZeroAmplitudeOscillators(layerIndex);
            }
            if (bestJson != null)
            {
                double afterMse = ComputeCurrentMse();
                if (!double.IsFinite(afterMse) || afterMse > Math.Max(4.0, bestMse + 1.0))
                {
                    progress?.Invoke($"Consolidation regressed (RMSE {afterMse:F2} vs best {bestMse:F2}); restoring misfit model");
                    RestoreModelJson(bestJson);
                }
            }
        }

        RestoreFitConfigOutsideLayer(userFit, layerIndex);
        CaptureSnapshot("After misfit refine", ComputeCurrentMse());
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        await GenerateAsync();
        RequestVisibleRange(fullMin, fullMax);
    }

    /// <summary>
    /// Core of the misfit-guided refine: repeatedly adds a Gaussian at the worst-misfit wavelength and
    /// refits, keeping the best model. Assumes the layer is an already-fitted Oscillator and the CALLER
    /// holds the operation (<see cref="BeginOperation"/>), snapshots and the secondary-effect toggles. Leaves the
    /// best model installed and returns its MSE and serialized form.
    /// </summary>
    private async Task<(double bestMse, ModelUndoState bestJson)> RefineByMisfitCoreAsync(
        int layerIndex, double brEv, int maxAdd, double fullMin, double fullMax,
        double bestMse, ModelUndoState bestJson, Action<string> progress, System.Threading.CancellationToken ct,
        double absorbingMaxWl = double.PositiveInfinity, bool seedUvPole = true, bool holdWeakOscillatorsFirst = false)
    {
        const double EvNm = 1239.84193;
        if (Model.Layers[layerIndex].Material is not OscillatorModel) return (bestMse, bestJson);

        // Energies already TRIED this run (not just where oscillators currently sit). The fit drifts a
        // just-added oscillator away from its seed energy, so checking only current oscillator positions
        // lets the next pass re-pick the same misfit wavelength forever; tracking tried energies forces
        // each pass onto a genuinely new feature.
        var triedEnergies = new List<double>();

        for (int pass = 0; pass < maxAdd && !ct.IsCancellationRequested; pass++)
        {
            var misfit = ComputePerWavelengthMisfit();
            if (misfit.Count == 0) break;

            // Worst-misfit wavelength, but EXCLUDE any wavelength within MinSepEv of an existing
            // oscillator. Without this the loop stacks several oscillators on the single largest misfit
            // (e.g. the UV band) and never reaches the smaller, distinct features (the organic's vibronic
            // peaks at 350-400 nm). The exclusion forces each pass onto a NEW feature, so one pass lands
            // on each peak. 0.15 eV resolves features ~0.17 eV apart (the vibronic spacing) while merging
            // a single broad band that the fit happened to split. A later auto-osc pass (Stage 7)
            // BIC-consolidates whatever the fit over-split.
            //
            // ALSO exclude the transparent region (wl > absorbingMaxWl). A misfit deep in the transparent
            // IR (e.g. 945 nm on a film that only absorbs in the UV-blue) is NOT missing absorption - it
            // is a thickness / Einf / backside-reflection error. Placing an oscillator there "fixes" the
            // residual with spurious sub-gap absorption that then corrupts the Stage-7 auto-oscillator
            // rebuild (the dispersion now has IR eps2 the consolidation can't reconcile with a transparent
            // region). Keeping additions in the absorbing band is what lets the consolidation converge.
            const double MinSepEv = 0.15;
            var g = (OscillatorModel)Model.Layers[layerIndex].Material;
            var oscEn = g.Params.Oscillators.OfType<GaussianOscillator>().Select(o => o.En.Value).ToList();
            double worstWl = 0, worstVal = -1;
            foreach (var (w, v) in misfit)
            {
                if (w > absorbingMaxWl) continue;
                double e = EvNm / w;
                if (oscEn.Any(oe => Math.Abs(oe - e) < MinSepEv)) continue;
                if (triedEnergies.Any(te => Math.Abs(te - e) < MinSepEv)) continue;
                if (v > worstVal) { worstVal = v; worstWl = w; }
            }
            if (worstWl <= 0) break;   // every misfit region already has an oscillator nearby
            double enEv = EvNm / worstWl;
            triedEnergies.Add(enEv);

            // Seed the new oscillator NARROW (<= 0.15 eV) so two closely-spaced features (the vibronic
            // peaks ~0.17 eV apart) stay resolved instead of fusing under one broad seed; the fit then
            // refines the width upward if the feature is actually broad (e.g. the UV band).
            double seedBr = Math.Min(brEv, 0.15);
            var seeded = OpticalConstantExtractor.MakeGaussian(amp: 0.05, brEv: seedBr, enEv: enEv);
            // resolvability floor: the fit may sharpen the seed but never below what the data's
            // grid can resolve — an unbounded Br collapses into a one-point noise needle
            double brFloor = LocalEnergySpacingEv(enEv);
            if (brFloor > 0) seeded.Br.Min = Math.Max(seeded.Br.Min, brFloor);
            g.Params.Oscillators.Add(seeded);
            // The just-added oscillator's list index. The refit shifts its parameters but not its position
            // (the fit never adds/removes oscillators), so this index still points at it afterwards.
            int addedIdx = g.Params.Oscillators.Count - 1;
            EnsureSharedStructureAcrossSamples();
            SyncSharedParametersToAllSamples();

            await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl,
                seedUvPole: seedUvPole, holdWeakOscillatorsFirst: holdWeakOscillatorsFirst);
            double mse = ComputeCurrentMse();
            progress?.Invoke($"Misfit refine: +osc @ {worstWl:F0} nm ({enEv:F2} eV) -> RMSE {mse:F2}");

            // Significance gate. PRIMARY = the MSE-improvement test. SECONDARY (necessary) = the added
            // oscillator's INTEGRATED eps2 strength (area, not peak) must be a meaningful fraction of the
            // total AND clear an absolute floor - otherwise the MSE gain is fitting noise, not a real band.
            double aNew = 0, aTotal = 0;
            if (Model.Layers[layerIndex].Material is OscillatorModel gPost && addedIdx < gPost.Params.Oscillators.Count)
                aNew = OscillatorIntegratedStrength(gPost, gPost.Params.Oscillators[addedIdx], out aTotal);
            bool significant = aTotal > 1e-12 && (aNew / aTotal) >= MisfitMinFractionalStrength && aNew >= MisfitMinAbsStrength;

            if (double.IsFinite(mse) && mse < bestMse - 1e-6 && significant)
            {
                bestMse = mse;
                bestJson = CaptureModelState();
            }
            else if (bestJson != null)
            {
                // Either the MSE didn't improve, or it did but the added oscillator's eps2 contribution is
                // insignificant (a noise-level band). Revert it (and the fit drift it caused) and try a
                // DIFFERENT feature next pass (triedEnergies now excludes it). Reverting instead of breaking
                // is what lets the search keep finding the smaller oscillators after the first easy win, the
                // way the manual fitter keeps probing the residual.
                if (double.IsFinite(mse) && mse < bestMse - 1e-6 && !significant)
                    progress?.Invoke($"osc @ {worstWl:F0}nm dropped: insignificant eps2 (f={(aTotal > 0 ? aNew / aTotal : 0):P1})");
                RestoreModelJson(bestJson);
            }
        }

        if (bestJson != null && ComputeCurrentMse() > bestMse + 1e-9)
            RestoreModelJson(bestJson);

        // Prune negligible oscillators, but KEEP the prune only if it did not worsen the fit. The
        // amplitude floor is RELATIVE to the largest oscillator, so a single spurious large oscillator
        // (e.g. an IR one parked at the energy-clamp edge) inflates the floor and prunes real,
        // contributing oscillators - which detonates the MSE (observed: a 4.2 model pruned down to 2
        // oscillators jumped to >200). Revert to the un-pruned model in that case.
        var prePruneJson = CaptureModelState();
        double prePruneMse = ComputeCurrentMse();
        if (PruneZeroAmplitudeOscillators(layerIndex) > 0 &&
            ComputeCurrentMse() > Math.Max(prePruneMse, bestMse) + 1e-6)
            RestoreModelJson(prePruneJson);

        // Physical-contribution prune (needle Br, invisible eps2, off-spectrum centers) — each
        // removal refit-validated. The pruned model BECOMES the result (bestJson must not
        // resurrect the junk later), accepting the small tolerated RMSE cost by design.
        if (await PruneUnphysicalOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl,
                progress, ct, seedUvPole, holdWeakOscillatorsFirst) > 0)
        {
            bestMse = ComputeCurrentMse();
            bestJson = CaptureModelState();
        }
        return (bestMse, bestJson);
    }

    /// <summary>One-line progress description of the layer's oscillator set (type, energy, amplitude,
    /// broadening) plus the eps1 background - the extraction pipeline's per-stage trace.</summary>
    private string DescribeLayerOscillators(int layerIndex)
    {
        if (layerIndex < 0 || layerIndex >= Model.Layers.Count) return "-";
        var mat = Model.Layers[layerIndex].Material is GradedModel g ? g.Inner : Model.Layers[layerIndex].Material;
        if (mat is not OscillatorModel osc) return mat?.GetType().Name ?? "-";

        var parts = osc.Params.Oscillators.Select(o => o switch
        {
            GaussianOscillator ga => $"G(A={ga.Amp.Value:G3},En={ga.En.Value:F2},Br={ga.Br.Value:F2})",
            TaucLorentzOscillator t => $"TL(A={t.Amp.Value:G3},En={t.En.Value:F2},Br={t.Br.Value:F2},Eg={t.Eg.Value:F2})",
            _ => o.GetType().Name,
        });
        return $"{string.Join(" ", parts)}  Einf={osc.Params.Background.Einf.Value:F2} UVAmp={osc.Params.Background.UVAmp.Value:F2}";
    }

    /// <summary>Removes the layer's oscillators whose peak eps2 over the measured range is negligible (below an absolute
    /// floor or a small fraction of the dominant band, which always stays): the misfit refine and the fit can leave such
    /// oscillators behind (they contribute ~nothing but inflate the count and clutter the model). Returns the number
    /// removed.</summary>
    private int PruneZeroAmplitudeOscillators(int layerIndex)
    {
        if (layerIndex < 0 || layerIndex >= Model.Layers.Count) return 0;
        var pruneMat = Model.Layers[layerIndex].Material is GradedModel pg ? pg.Inner : Model.Layers[layerIndex].Material;
        if (pruneMat is not OscillatorModel g) return 0;
        if (g.Params.Oscillators.Count <= 1) return 0;

        // Physics: an oscillator is a real absorption band only if it contributes a non-negligible
        // fraction of the absorption. Rank each oscillator by its PEAK eps2 contribution over the measured
        // range (NOT its raw "Amp": a Gaussian amplitude and a Tauc-Lorentz amplitude are different units,
        // so the old max-Gaussian-amp floor let a near-zero Gaussian survive next to a dominant T-L). Drop
        // anything below max(absolute floor, 0.7% of the dominant band) - those are fitting residual noise,
        // not a physical band - but never the dominant oscillator. The absolute floor is eps2 = 0.01
        // (k ~ 0.004): a weakly-absorbing organic's REAL vibronic bands peak at eps2 ~ 0.02-0.04 and
        // ellipsometry resolves them clearly - the old 0.04 floor pruned physical bands there.
        const double EvNm = 1239.84193;
        var grid = FullWavelengthsSorted();
        if (grid.Length == 0) { var (a, b) = FullMeasuredWavelengthSpan(); grid = new[] { a, b }; }
        var energies = grid.Select(w => EvNm / w).ToArray();

        var peak = g.Params.Oscillators
            .Select(o => energies.Select(e => Math.Max(0.0, o.EvaluateEpsilon(e).de2)).DefaultIfEmpty(0.0).Max())
            .ToArray();
        double maxPeak = peak.Max();
        if (maxPeak <= 0) return 0;
        double floor = Math.Max(0.01, 0.007 * maxPeak);
        int dominant = Array.IndexOf(peak, maxPeak);   // kept even below the absolute floor

        int removed = 0;
        for (int i = g.Params.Oscillators.Count - 1; i >= 0 && g.Params.Oscillators.Count > 1; i--)
            if (i != dominant && peak[i] < floor) { g.Params.Oscillators.RemoveAt(i); removed++; }

        if (removed > 0)
        {
            EnsureSharedStructureAcrossSamples();
            SyncSharedParametersToAllSamples();
        }

        return removed;
    }

    /// <summary>
    /// Integrated eps2 oscillator strength (trapezoidal area under ε₂ over the measured energy grid,
    /// eps2·eV) of <paramref name="target"/>, and (via <paramref name="total"/>) the same integral summed
    /// over every enabled oscillator. The energy grid is the measured wavelengths mapped to eV and sorted
    /// ascending (the same grid <see cref="PruneZeroAmplitudeOscillators"/> uses). Negative ε₂ excursions
    /// are clipped to 0 so they cannot cancel real area. Used by the misfit-refine significance gate: an
    /// added oscillator is kept only if its area is a meaningful fraction of (and an absolute floor on) the
    /// total - AREA, not peak, so a tall narrow noise spike cannot pass.
    /// </summary>
    private double OscillatorIntegratedStrength(OscillatorModel g, OscillatorBase target, out double total)
    {
        const double EvNm = 1239.84193;
        var grid = FullWavelengthsSorted();
        if (grid.Length == 0) { var (a, b) = FullMeasuredWavelengthSpan(); grid = new[] { a, b }; }
        var energies = grid.Select(w => EvNm / w).OrderBy(e => e).ToArray();

        var enabled = g.Params.Oscillators.Where(o => o.Enabled).ToList();
        double targetArea = 0, totalArea = 0;
        for (int i = 1; i < energies.Length; i++)
        {
            double dE = energies[i] - energies[i - 1];
            if (!(dE > 0)) continue;

            double tLo = Math.Max(0.0, target.EvaluateEpsilon(energies[i - 1]).de2);
            double tHi = Math.Max(0.0, target.EvaluateEpsilon(energies[i]).de2);
            targetArea += 0.5 * (tLo + tHi) * dE;

            double aLo = 0, aHi = 0;
            foreach (var o in enabled)
            {
                aLo += Math.Max(0.0, o.EvaluateEpsilon(energies[i - 1]).de2);
                aHi += Math.Max(0.0, o.EvaluateEpsilon(energies[i]).de2);
            }
            totalArea += 0.5 * (aLo + aHi) * dE;
        }

        total = totalArea;
        return targetArea;
    }

    // ---- Unphysical-oscillator prune -------------------------------------------------------
    // The integrated-strength gate cannot catch everything: a Lorentz's eps2 AREA is independent
    // of Br (a 0.0001 eV needle scores like a real band once the fit parks its spike ON a grid
    // point), its eps1 wings mimic an Einf offset (which is why the fit keeps it), and an
    // oscillator centered beyond the data contributes nothing the data can see.
    private const double UnphysicalBrSpacingFactor = 1.0;   // Br below the local grid spacing = unresolvable
    private const double UnphysicalMinRelEps2 = 0.01;       // in-range eps2 peak below 1% of the total…
    private const double UnphysicalMinAbsEps2 = 1e-4;       // …or below this absolute floor = invisible
    private const double UnphysicalPruneMseTolerance = 1.02; // removal may cost ≤2% RMSE (non-physics is not worth 2%)

    private static (double En, double Br, bool HasCenter) OscillatorCenter(OscillatorBase o) => o switch
    {
        GaussianOscillator g => (g.En.Value, g.Br.Value, true),
        LorentzOscillator l => (l.En.Value, l.Br.Value, true),
        TaucLorentzOscillator t => (t.En.Value, t.Br.Value, true),
        CodyLorentzOscillator c => (c.En.Value, c.Br.Value, true),
        _ => (0.0, 0.0, false),
    };

    /// <summary>Median energy spacing of the measured grid near <paramref name="enEv"/> — the finest
    /// spectral feature the data can actually resolve there.</summary>
    private double LocalEnergySpacingEv(double enEv)
    {
        const double EvNm = 1239.84193;
        var grid = FullWavelengthsSorted();
        if (grid.Length < 3) return 0.0;
        var energies = grid.Select(w => EvNm / w).OrderBy(e => e).ToArray();
        int k = Array.BinarySearch(energies, enEv);
        if (k < 0) k = ~k;
        int lo = Math.Max(1, Math.Min(k - 2, energies.Length - 5));
        var d = new List<double>();
        for (int i = lo; i < Math.Min(lo + 5, energies.Length); i++)
            d.Add(energies[i] - energies[i - 1]);
        d.Sort();
        return d.Count > 0 ? d[d.Count / 2] : 0.0;
    }

    /// <summary>
    /// Removes oscillators that cannot represent physics the DATA can see, validating every removal
    /// with a refit so anything the oscillator was faking (a needle Lorentz's eps1 wings are just an
    /// Einf offset) gets reabsorbed before judging. Suspects: (a) broadening narrower than the local
    /// measurement spacing — an unresolvable needle can only impale one noisy point; (b) no visible
    /// in-range eps2; (c) centered beyond the measured range with tails that never reach it. A removal
    /// is kept only when the refit lands within <see cref="UnphysicalPruneMseTolerance"/> of the
    /// pre-removal fit. Returns the number of oscillators removed.
    /// </summary>
    public async Task<int> PruneUnphysicalOscillatorsAsync(int layerIndex, Action<string> progress = null,
        System.Threading.CancellationToken ct = default)
    {
        using var op = BeginOperation();
        ct = op.Cancellable(ct);
        var (mn, mx) = FullMeasuredWavelengthSpan();
        return await PruneUnphysicalOscillatorsAsync(layerIndex, mn, mx, double.PositiveInfinity, progress, ct);
    }

    private async Task<int> PruneUnphysicalOscillatorsAsync(int layerIndex, double fullMin, double fullMax,
        double absorbingMaxWl, Action<string> progress, System.Threading.CancellationToken ct,
        bool seedUvPole = true, bool holdWeakOscillatorsFirst = false)
    {
        const double EvNm = 1239.84193;
        if (layerIndex < 0 || layerIndex >= Model.Layers.Count) return 0;

        OscillatorModel Gen() =>
            (Model.Layers[layerIndex].Material is GradedModel gr ? gr.Inner : Model.Layers[layerIndex].Material) as OscillatorModel;
        if (Gen() == null) return 0;

        var grid = FullWavelengthsSorted();
        if (grid.Length < 3) return 0;
        var energies = grid.Select(w => EvNm / w).OrderBy(e => e).ToArray();
        double eMin = energies[0], eMax = energies[^1];

        int removedKept = 0;
        bool changed = true;
        while (changed && !ct.IsCancellationRequested)
        {
            changed = false;
            var g = Gen();

            double totalPeak = 0;
            foreach (var e in energies)
            {
                double s = 0;
                foreach (var o in g.Params.Oscillators)
                    if (o.Enabled) s += Math.Max(0.0, o.EvaluateEpsilon(e).de2);
                totalPeak = Math.Max(totalPeak, s);
            }

            for (int idx = g.Params.Oscillators.Count - 1; idx >= 0 && !ct.IsCancellationRequested; idx--)
            {
                var osc = g.Params.Oscillators[idx];
                if (!osc.Enabled) continue;
                var (en, br, hasCenter) = OscillatorCenter(osc);
                if (!hasCenter) continue;   // Drude etc. — no resonance center to judge

                double peakInRange = 0;
                foreach (var e in energies)
                    peakInRange = Math.Max(peakInRange, Math.Max(0.0, osc.EvaluateEpsilon(e).de2));

                double spacing = LocalEnergySpacingEv(en);
                string reason =
                    spacing > 0 && br < UnphysicalBrSpacingFactor * spacing
                        ? $"broadening {br:G3} eV is narrower than the data spacing ({spacing:G3} eV)"
                    : peakInRange < Math.Max(UnphysicalMinRelEps2 * totalPeak, UnphysicalMinAbsEps2)
                        ? "no visible eps2 contribution in the measured range"
                    : en < eMin - 3 * br || en > eMax + 3 * br
                        ? $"centered at {en:F2} eV, outside the measured range"
                    : null;
                if (reason == null) continue;

                var preJson = CaptureModelState();
                double preMse = ComputeCurrentMse();
                g.Params.Oscillators.RemoveAt(idx);
                EnsureSharedStructureAcrossSamples();
                SyncSharedParametersToAllSamples();
                await FitOscillatorOscillatorsAsync(layerIndex, fullMin, fullMax, absorbingMaxWl,
                    seedUvPole: seedUvPole, holdWeakOscillatorsFirst: holdWeakOscillatorsFirst);
                double postMse = ComputeCurrentMse();

                if (double.IsFinite(postMse) && postMse <= preMse * UnphysicalPruneMseTolerance + 1e-9)
                {
                    removedKept++;
                    changed = true;
                    progress?.Invoke($"Pruned unphysical oscillator @ {en:F2} eV: {reason}; RMSE {preMse:F2} → {postMse:F2}");
                    break;   // totals and indices changed — rescan
                }

                RestoreModelJson(preJson);   // the data genuinely used it — keep it
                g = Gen();                   // the restore replaced Model; the old g is an orphan
            }
        }
        return removedKept;
    }

    /// <summary>
    /// Public wrapper around <see cref="ResolveTransparentEdgeWl"/> over the full measured wavelength
    /// span, so the Oscillator editor can seed its draggable fit window from the Cauchy transparent edge.
    /// Returns NaN when there is no measured data.
    /// </summary>
    public double GetTransparentEdgeWl()
    {
        bool hasData = MeasuredData != null || Store.Count > 0;
        if (!hasData) return double.NaN;
        var (fullMin, fullMax) = FullMeasuredWavelengthSpan();
        if (!(fullMin > 0) || !(fullMax > fullMin)) return double.NaN;
        return ResolveTransparentEdgeWl(fullMin, fullMax);
    }

    /// <summary>
    /// Resolves the film's transparent edge wavelength (nm) - the short-wavelength boundary of the
    /// non-absorbing region, where the n,k / B-spline node march starts. Prefers the user's visible/zoom
    /// range; otherwise DETECTS it from the data. The old fallback was a blind range-MIDPOINT, which for a
    /// UV-absorbing dielectric like TiO2 (transparent down to ~380 nm) sat ~945 nm deep inside the
    /// transparent visible and let the march lay spurious eps2 across the whole visible -> over-population
    /// + bad MSE. Falls back to the midpoint only when no clear edge is found.
    /// </summary>
    private double ResolveTransparentEdgeWl(double dataMinWl, double dataMaxWl, Action<string> progress = null)
    {
        // The plot's X range is always set (unzoomed it is the axis's nice bounds clamped to the data), so it
        // marks the transparent region only when its short end is clearly inside the data.
        var wls = FullWavelengthsSorted();
        double second = wls.Length > 1 ? wls[1] : dataMinWl;
        double zoomFloor = Math.Max(dataMinWl + 0.01 * (dataMaxWl - dataMinWl), second);
        double edge = double.IsFinite(VisibleRangeMin) && VisibleRangeMin > zoomFloor
            ? Math.Clamp(VisibleRangeMin, dataMinWl, dataMaxWl)
            : DetectTransparentEdgeWl(dataMinWl, dataMaxWl);
        if (progress != null && edge <= second)
        {
            const string note = "No absorption edge found: the whole spectrum is treated as transparent. " +
                                "Zoom the plot to the transparent region and run it again to set the edge.";
            AppLog.Warn(note);
            progress(note);
        }
        return edge;
    }

    /// <summary>
    /// Detects the absorption onset (transparent edge, nm) from the current (transparent Cauchy) model:
    /// marches the per-wavelength data misfit from the red/transparent end blue-ward and returns the
    /// longest wavelength at which the misfit rises and stays well above the transparent baseline (where
    /// the Cauchy stops fitting = absorption begins). Returns the range midpoint when no clear edge is
    /// found (whole range absorbs, or the starting fit is poor - in which case the old behaviour stands).
    /// </summary>
    private double DetectTransparentEdgeWl(double dataMinWl, double dataMaxWl)
    {
        double midpoint = dataMinWl + (dataMaxWl - dataMinWl) * 0.5;
        List<(double wl, double misfit)> mf;
        try { mf = ComputePerWavelengthMisfit(); }
        catch { return midpoint; }
        if (mf == null || mf.Count < 8) return midpoint;
        mf.Sort((a, b) => a.wl.CompareTo(b.wl));            // ascending wavelength
        int n = mf.Count;

        // Transparent floor = 25th-percentile misfit over ALL points. The transparent region is the
        // majority of the spectrum and the lowest-misfit, so a low percentile robustly captures its floor
        // - without assuming WHICH red window is cleanest (the far-IR can be a noisier shelf than the
        // near-IR), which a fixed reddest-N% median got wrong.
        var sorted = mf.Select(x => x.misfit).Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (sorted.Length == 0) return midpoint;
        double baseline = sorted[(int)(sorted.Length * 0.25)];
        double thresh = Math.Max(baseline * 4.0, 1e-9);

        // Edge = the REDDEST wavelength that is over-threshold AND whose blue side is MAJORITY
        // over-threshold (a sustained absorbing region, not a lone fringe-noise spike). Robust to sparse
        // data: it does not require adjacent over-threshold points the way a 2-consecutive gate did.
        for (int i = n - 1; i >= 0; i--)
        {
            if (mf[i].misfit <= thresh) continue;
            int bluerHigh = 0;
            for (int j = 0; j < i; j++) if (mf[j].misfit > thresh) bluerHigh++;
            if (i == 0 || bluerHigh >= 0.5 * i)
                return Math.Clamp(mf[i].wl, dataMinWl, midpoint);   // onset is in the blue half
        }

        return midpoint;
    }

    /// <summary>
    /// Per-wavelength data misfit (sum of squared residuals over N/C/S channels and/or reflectance,
    /// across every selected sample/angle), used by <see cref="RefineByMisfitAsync"/> to locate the
    /// worst-fit wavelength. Wavelengths are keyed exactly; samples on different grids accumulate
    /// independently and the global worst is taken. Over the live model and samples.
    /// </summary>
    private List<(double wl, double misfit)> ComputePerWavelengthMisfit()
    {
        var acc = new Dictionary<double, double>();

        void AccEll(EllipsometryData d, ModelObject m)
        {
            if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
            Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc;
            try { calc = new Optimize(d, m, maxIter: 1).ComputeModel(); } catch { return; }
            var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
            foreach (var ang in angles)
            {
                int ai = d.AnglesOfIncidence.IndexOf(ang); if (ai < 0) ai = 0;
                if (!calc.TryGetValue(ang, out var c)) continue;
                for (int w = 0; w < d.Wavelengths.Length; w++)
                {
                    double s = 0;
                    void Add(List<double[]> ch, double mod) { if (ch != null && ai < ch.Count && w < ch[ai].Length) { double diff = mod - ch[ai][w]; if (double.IsFinite(diff)) s += diff * diff; } }
                    Add(d.N, c.Nmod[w]); Add(d.C, c.Cmod[w]); Add(d.S, c.Smod[w]);
                    double wl = d.Wavelengths[w]; acc[wl] = acc.TryGetValue(wl, out var p) ? p + s : s;
                }
            }
        }

        void AccRefl(IntensityData d, ModelObject m)
        {
            if (d?.Wavelengths == null || d.Wavelengths.Length == 0) return;
            var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
            Dictionary<double, double[]> calc;
            try { calc = Optimize.ComputeReflectance(m, d.Wavelengths, angles, m.LedCorrectionEnabled, d.LedLineshapes); } catch { return; }
            foreach (var ang in angles)
            {
                int ai = d.AnglesOfIncidence.IndexOf(ang); if (ai < 0) ai = 0;
                if (!calc.TryGetValue(ang, out var R) || ai >= d.Values.Count) continue;
                var meas = d.Values[ai];
                for (int w = 0; w < d.Wavelengths.Length && w < R.Length && w < meas.Length; w++)
                {
                    double diff = R[w] - meas[w];
                    if (double.IsFinite(diff)) { double wl = d.Wavelengths[w]; acc[wl] = acc.TryGetValue(wl, out var p) ? p + diff * diff : diff * diff; }
                }
            }
        }

        if (UseMsaPath)
        {
            foreach (var s in FitSampleSet())
            {
                var m = s.Model ?? Model;
                if (s.DataType == SampleDataType.Reflection && s.Intensity != null) AccRefl(s.Intensity, m);
                else if (s.Data != null) AccEll(s.Data, m);
            }
        }
        else if (MeasuredData != null) AccEll(MeasuredData, Model);

        return acc.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>
    /// Sparse Gaussian basis pursuit fit directly to the measured data (FS-8 ellipsometry and/or
    /// reflectance, fit jointly through <see cref="OptimizeMSA"/>) - no point-by-point n,k intermediate,
    /// so it is immune to noisy/unphysical n,k. Three stages:
    ///   (1) a DENSE Gaussian basis is fit to the data with the proven marching builder (windowed data
    ///       + amplitude smoothness keep the overlapping basis well-conditioned), but with the eps1
    ///       background seeded to the Cauchy dispersion, fit over the transparent region, then FROZEN -
    ///       so eps1 cannot diverge while the oscillators are added (floating the UV pole alongside many
    ///       oscillators is what blew the fit up);
    ///   (2) oscillators are removed one at a time - smallest amplitude first, re-fitting the rest each
    ///       time (still eps1-fixed) - walking a complexity path. Each removal is kept only while it is
    ///       BIC-justified (the data chi-square rises by less than the parameters it saves are worth),
    ///       so the path stops automatically at the minimum-BIC model - no count knob to tune;
    ///   (3) the survivors' amplitude, energy AND broadening (plus thickness) are floated for a final
    ///       joint refit; the eps1 background stays fixed at its transparent-region values.
    /// The result is a minimal, Kramers-Kronig-consistent Oscillator model (every Gaussian carries its
    /// KK-paired eps1) fit straight to the raw spectra. The layer ends as a Oscillator model.
    /// </summary>
    private async Task ExtractSparsePursuitAsync(int layerIndex, double spacingEv, double dataMinWl, double dataMaxWl, Action<string> progress, System.Threading.CancellationToken ct = default)
    {
        if (!double.IsFinite(spacingEv) || spacingEv <= 0) spacingEv = 0.3;
        double brEv = spacingEv;
        const int ParamsPerOsc = 3; // amplitude, energy, broadening

        // Stage 1: dense Gaussian basis fit to the combined data using the proven *marching* builder
        // (windowed data + amplitude smoothness keep the heavily-overlapping basis well-conditioned),
        // but with the eps1 background FROZEN after it is fit to the transparent region. The background
        // is seeded to the Cauchy dispersion and fit over the transparent window, then pinned, so eps1
        // stays at the Cauchy values and cannot diverge while the oscillators are added.
        progress?.Invoke("Sparse pursuit 1/3: dense basis (eps1 fixed)");
        await ExtractGaussianBasisAsync(layerIndex, spacingEv, dataMinWl, dataMaxWl, progress, ct, freezeBackground: true);
        if (ct.IsCancellationRequested) return;
        if (Model.Layers[layerIndex].Material is not OscillatorModel gen) return;

        // BIC bookkeeping. The dense fit's MSE is taken as the noise floor (chi-square ~ N there), so
        // removing an oscillator is worthwhile while the chi-square it adds back stays below the
        // ParamsPerOsc * ln(N) that its parameters cost in the BIC.
        int nData = Math.Max(ParamsPerOsc + 2, CountFittedDataPoints());
        double lnN = Math.Log(nData);
        double mseFloor = ComputeCurrentMse();
        if (!(mseFloor > 0) || double.IsNaN(mseFloor)) mseFloor = 1.0;
        double floor2 = mseFloor * mseFloor;
        double Chi2(double mse) => nData * (mse * mse) / floor2;

        // Stage 2: BIC-stopped backward elimination (smallest amplitude first; eps1 + thickness FROZEN).
        progress?.Invoke("Sparse pursuit 2/3: pruning");
        double prevMse = mseFloor;
        while (!ct.IsCancellationRequested)
        {
            var gaussians = gen.Params.Oscillators.OfType<GaussianOscillator>().ToList();
            if (gaussians.Count <= 1) break;

            GaussianOscillator victim = null;
            double smallest = double.PositiveInfinity;
            foreach (var ga in gaussians)
            {
                double a = Math.Abs(ga.Amp.Value);
                if (a < smallest) { smallest = a; victim = ga; }
            }

            if (victim == null) break;
            int vidx = gen.Params.Oscillators.IndexOf(victim);
            gen.Params.Oscillators.Remove(victim);

            // Refit the surviving amplitudes only (eps1 background and thickness stay fixed).
            SetGaussianBuildFitFlags(layerIndex, fitThickness: false, activeAmplitudeWindow: -1, fitBackground: false, fitEinf: false, fitPole: false);
            EnsureBoundsIncludeValues(Model);
            EnforceGaussianBroadening(layerIndex, brEv);
            await RunFitStepAsync(maxIter: 40, useRange: false, smoothLayerIndex: layerIndex, smoothWeight: GaussianSmoothWeight);
            double mseAfter = ComputeCurrentMse();

            // Removing one oscillator saves ParamsPerOsc parameters; keep the leaner model only if the
            // chi-square it adds back is less than that BIC saving.
            double dChi2 = Chi2(mseAfter) - Chi2(prevMse);
            if (dChi2 < ParamsPerOsc * lnN)
            {
                prevMse = mseAfter;
                int kept = gen.Params.Oscillators.OfType<GaussianOscillator>().Count();
                progress?.Invoke($"Sparse pursuit: {kept} oscillators (RMSE {mseAfter:G4})");
                await GenerateAsync();
            }
            else
            {
                // Not BIC-justified: restore the oscillator, refit once, and stop the path.
                gen.Params.Oscillators.Insert(Math.Clamp(vidx, 0, gen.Params.Oscillators.Count), victim);
                SetGaussianBuildFitFlags(layerIndex, fitThickness: false, activeAmplitudeWindow: -1, fitBackground: false, fitEinf: false, fitPole: false);
                EnsureBoundsIncludeValues(Model);
                EnforceGaussianBroadening(layerIndex, brEv);
                await RunFitStepAsync(maxIter: 30, useRange: false, smoothLayerIndex: layerIndex, smoothWeight: GaussianSmoothWeight);
                break;
            }
        }

        // Stage 3: final joint refit - oscillator amp/en/br (+ thickness) float; eps1 background fixed.
        if (!ct.IsCancellationRequested)
        {
            progress?.Invoke("Sparse pursuit 3/3: final joint fit");
            SetSparsePolishFitFlags(layerIndex);
            EnsureBoundsIncludeValues(Model);
            await RunFitStepAsync(maxIter: 80, useRange: false, smoothLayerIndex: layerIndex, smoothWeight: GaussianSmoothWeight);
            await GenerateAsync();
        }

        RequestVisibleRange(dataMinWl, dataMaxWl);
    }

    /// <summary>
    /// Final-polish fit flags for sparse pursuit: thickness and every surviving Gaussian's amplitude,
    /// energy and broadening float together. The eps1 background (Einf + UV pole + IR) stays FIXED at
    /// its transparent-region values - floating it alongside the oscillators is what made the fit
    /// diverge - so the oscillators (with their KK-paired eps1) carry the absorbing-region dispersion.
    /// </summary>
    private void SetSparsePolishFitFlags(int layerIndex)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(Model).Values)
            fp.Ref.Fit = false;

        SetLayerThicknessFit(layerIndex, fit: true);
        if (Model.Layers[layerIndex].Material is OscillatorModel g)
        {
            foreach (var ga in g.Params.Oscillators.OfType<GaussianOscillator>())
            {
                ga.Amp.Fit = true;
                ga.En.Fit = true;
                ga.Br.Fit = true;
            }
        }
    }

    /// <summary>
    /// Approximate count of measured data points entering the current fit, used only for the BIC
    /// penalty (ln N) in sparse pursuit. Reflectance contributes one value per wavelength; ellipsometry
    /// contributes Psi and Delta per angle and wavelength.
    /// </summary>
    private int CountFittedDataPoints()
    {
        int n = 0;
        if (UseMsaPath)
        {
            foreach (var s in FitSampleSet())
            {
                if (s.IsIntensity && s.Intensity != null)
                    n += s.Intensity.Wavelengths?.Length ?? 0;
                else if (s.Data != null)
                {
                    int a = Math.Max(1, s.Data.AnglesOfIncidence?.Count ?? 1);
                    int w = s.Data.Wavelengths?.Length ?? 0;
                    n += 2 * a * w;
                }
            }
        }
        else if (MeasuredData != null)
        {
            int a = Math.Max(1, MeasuredData.AnglesOfIncidence?.Count ?? 1);
            int w = MeasuredData.Wavelengths?.Length ?? 0;
            n += 2 * a * w;
        }

        return n;
    }

    /// <summary>
    /// Additional open ellipsometry datasets (beyond <paramref name="primary"/>), each paired with a
    /// CLONE of its own sample model, so the n,k extraction fits ALL open data jointly (one shared n,k;
    /// per-sample thickness etc. from each sample's model). The clones get the depolarizing forward
    /// features disabled, mirroring the extraction contract applied to the primary working model.
    /// </summary>
    private List<(EllipsometryData Data, ModelObject Model)> ExtraEllForExtraction(EllipsometryData primary, ModelObject fallbackModel)
    {
        var extras = new List<(EllipsometryData, ModelObject)>();
        foreach (var s in Store.Samples)
        {
            if (s.IsIntensity || s.Data == null || ReferenceEquals(s.Data, primary)) continue;
            var m = s.Model != null ? ModelClone.DeepClone(s.Model) : fallbackModel;
            if (!ReferenceEquals(m, fallbackModel))
            {
                m.ThicknessNonUniformityEnabled = false;
                m.AngleSpreadEnabled = false;
                m.IncludeBacksideReflection = false;
                m.IncludeDepolarization = false;
                m.MuellerModeling = false;
            }
            extras.Add((s.Data, m));
        }

        return extras;
    }

    /// <summary>The point-by-point n,k extractors (<see cref="OpticalConstantExtractor"/>) have their own reflection-only
    /// forward model, so they refuse a transmission-ellipsometry model rather than return wrong n,k.</summary>
    private void RequireReflectionEllipsometry()
    {
        if (Model?.IsTransmissionEllipsometry == true)
            throw new InvalidOperationException(
                "Point-by-point n,k extraction supports reflection ellipsometry only. With transmission ellipsometry data, " +
                "fit a dispersion model (e.g. Cauchy or oscillators) instead.");
    }

    /// <summary>
    /// Point-by-point n,k extraction of one layer over the whole measured spectrum (with every other open ellipsometry
    /// dataset fitted jointly). Installs the tabulated result on the layer and returns true on success.
    /// </summary>
    private async Task<bool> RunWholeSpectrumNkAsync(int layerIndex, Action<string> progress, System.Threading.CancellationToken ct, double selMin = double.NaN, double selMax = double.NaN, double smoothResEv = double.NaN, IReadOnlyCollection<double> holdKZeroWls = null)
    {
        RequireReflectionEllipsometry();
        var ell = MeasuredData ?? Store.Samples.FirstOrDefault(s => !s.IsIntensity)?.Data;
        var refls = Store.Samples
            .Where(s => s.DataType == SampleDataType.Reflection && s.Intensity != null)
            .Select(s => s.Intensity)
            .ToList();
        if (ell == null && refls.Count == 0) return false;

        // selMin/selMax define the "trusted" sub-range: inside it each wavelength is a normal fit
        // seeded from the model; outside it the inversion extrapolates from the edge with continuity
        // seeding (a transparent -> UV march). NaN/NaN => the whole spectrum is treated as in-range.
        // When smoothResEv > 0 the smoothness-coupled solver is used instead (curvature penalty at that
        // spectral resolution), which is better-conditioned at reflectance-only wavelengths.
        var working = ModelClone.DeepClone(Model);
        var extraEll = ExtraEllForExtraction(ell, working);   // ALL other open ellipsometry samples join the fit
        bool smooth = double.IsFinite(smoothResEv) && smoothResEv > 0;
        var tab = await Task.Run(() => smooth
            ? OpticalConstantExtractor.ExtractPointByPointSmooth(working, ell, refls, layerIndex, smoothResEv, 8, progress, ct, holdKZeroWls, extraEll)
            : OpticalConstantExtractor.ExtractPointByPointCombined(working, ell, refls, layerIndex, selMin, selMax, progress, ct, holdKZeroWls, extraEll));
        if (tab == null) return false;

        Model.Layers[layerIndex].Material = tab;
        Model.Layers[layerIndex].Name = LayerFactory.FormatName(Model.Layers[layerIndex].IsSubstrate, "Tabulated");
        await GenerateAsync();
        return true;
    }

    private void AddGaussianOscillator(int layerIndex, double amp, double brEv, double enEv)
    {
        if (Model.Layers[layerIndex].Material is not OscillatorModel gen)
            return;

        gen.Params.Oscillators.Add(OpticalConstantExtractor.MakeGaussian(amp, brEv, enEv));
    }

    /// <summary>Amplitude of the most recently added Gaussian oscillator on the layer (continuity seed), or null.</summary>
    private double? LastGaussianAmplitude(int layerIndex)
    {
        if (layerIndex >= 0 && layerIndex < Model.Layers.Count
            && Model.Layers[layerIndex].Material is OscillatorModel gen)
        {
            var last = gen.Params.Oscillators.OfType<GaussianOscillator>().LastOrDefault();
            if (last != null) return last.Amp.Value;
        }

        return null;
    }

    /// <summary>Keeps every Gaussian oscillator at the extraction broadening (2 x spacing).</summary>
    private void EnforceGaussianBroadening(int layerIndex, double brEv)
    {
        EnforceGaussianBroadeningOnModel(Model, layerIndex, brEv);
        foreach (var sample in Store.Samples)
            EnforceGaussianBroadeningOnModel(sample.Model, layerIndex, brEv);
    }

    private static void EnforceGaussianBroadeningOnModel(ModelObject model, int layerIndex, double brEv)
    {
        if (model == null || layerIndex < 0 || layerIndex >= model.Layers.Count) return;
        if (model.Layers[layerIndex].Material is not OscillatorModel gen) return;

        foreach (var osc in gen.Params.Oscillators)
        {
            if (osc is GaussianOscillator ga)
                ga.Br.SetValueSilently(brEv);
        }
    }

    /// <summary>Runs one progressive background fit step over the current window (only the chosen real-background terms; thickness stays fixed).</summary>
    private async Task FitBackgroundStepAsync(int layerIndex, bool einf, bool uvAmp, bool uvEn, bool irAmp, string label, Action<string> progress)
    {
        SetBackgroundFitFlags(layerIndex, einf, uvAmp, uvEn, irAmp);
        EnsureBoundsIncludeValues(Model);
        progress?.Invoke(label);
        await RunFitStepAsync(maxIter: 40, useRange: true);
    }

    /// <summary>Sets fit flags for a background-only step: only the chosen Einf/UVAmp/UVEn/IRAmp terms (thickness fixed).</summary>
    private void SetBackgroundFitFlags(int layerIndex, bool einf, bool uvAmp, bool uvEn, bool irAmp)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(Model).Values)
            fp.Ref.Fit = false;

        SetLayerThicknessFit(layerIndex, fit: false);
        var layer = Model.Layers[layerIndex];
        if (layer.Material is OscillatorModel g)
        {
            g.Params.Background.Einf.Fit = einf;
            g.Params.Background.UVAmp.Fit = uvAmp;
            g.Params.Background.UVEn.Fit = uvEn;
            g.Params.Background.IRAmp.Fit = irAmp;
        }
    }

    /// <summary>
    /// Number of most-recently-added Gaussian amplitudes that float during the cumulative build.
    /// Limiting the active set keeps the heavily-overlapping basis well-conditioned (so the fit
    /// tracks the data instead of chasing noise, especially in the absorbing UV) and is faster.
    /// </summary>
    private const int GaussianActiveWindow = 5;

    /// <summary>
    /// Strength of the Gaussian-amplitude smoothness penalty during the basis build (0 = off).
    /// Scaled internally relative to the data residuals, so ~1 means "comparable to the data" per
    /// unit amplitude curvature; smooth absorption is unaffected while noise is strongly damped.
    /// </summary>
    private const double GaussianSmoothWeight = 1.0;

    /// <summary>
    /// Sets fit flags for the cumulative Gaussian build: optionally the full real background, or
    /// just Einf (<paramref name="fitEinf"/>) and/or the UV pole UVAmp/UVEn (<paramref name="fitPole"/>),
    /// plus a sliding window of the <paramref name="activeAmplitudeWindow"/> most recently added
    /// Gaussian amplitudes (older amplitudes stay locked at their fitted values). A window of -1
    /// frees all amplitudes; 0 freezes them all. Thickness and background are optional.
    /// </summary>
    private void SetGaussianBuildFitFlags(int layerIndex, bool fitThickness, int activeAmplitudeWindow, bool fitBackground, bool fitEinf = false, bool fitPole = false)
    {
        foreach (var fp in Optimize.CollectAllParamsForModel(Model).Values)
            fp.Ref.Fit = false;

        SetLayerThicknessFit(layerIndex, fit: fitThickness);
        var layer = Model.Layers[layerIndex];
        if (layer.Material is OscillatorModel g)
        {
            g.Params.Background.Einf.Fit = fitBackground || fitEinf;
            g.Params.Background.UVAmp.Fit = fitBackground || fitPole;
            g.Params.Background.UVEn.Fit = fitBackground || fitPole;
            g.Params.Background.IRAmp.Fit = fitBackground;

            // Oscillators are appended in ascending energy, so the last entries are the newest
            // (deepest into the absorbing region). Only those within the active window float.
            var gaussians = g.Params.Oscillators.OfType<GaussianOscillator>().ToList();
            int firstActive = activeAmplitudeWindow < 0
                ? 0
                : Math.Max(0, gaussians.Count - activeAmplitudeWindow);
            for (int i = 0; i < gaussians.Count; i++)
                gaussians[i].Amp.Fit = activeAmplitudeWindow < 0 || i >= firstActive;
        }
    }

    /// <summary>Sets thickness Fit on the active model and every MSA sample model for one layer index.</summary>
    private void SetLayerThicknessFit(int layerIndex, bool fit)
    {
        void Apply(ModelObject m)
        {
            if (m == null || layerIndex < 0 || layerIndex >= m.Layers.Count) return;
            m.Layers[layerIndex].Thickness.Fit = fit;
        }

        Apply(Model);
        foreach (var sample in Store.Samples)
            Apply(sample.Model);
    }

    private void RequestVisibleRange(double minNm, double maxNm)
    {
        if (double.IsFinite(minNm) && double.IsFinite(maxNm) && maxNm > minNm)
            VisibleRangeRequested?.Invoke(this, (minNm, maxNm));
    }

    /// <summary>All measured wavelengths (ellipsometry + intensity) across all datasets, sorted ascending.</summary>
    private double[] FullWavelengthsSorted()
    {
        var set = new SortedSet<double>();
        void Add(double[] wls) { if (wls != null) foreach (var w in wls) if (double.IsFinite(w) && w > 0) set.Add(w); }
        if (MeasuredData != null) Add(MeasuredData.Wavelengths);
        foreach (var s in Store.Samples)
        {
            if (s.Data != null) Add(s.Data.Wavelengths);
            if (s.Intensity != null) Add(s.Intensity.Wavelengths);
        }

        return set.ToArray();
    }

    /// <summary>Sorted union of every loaded dataset's wavelengths (nm) — used to tabulate a layer at the measured points.</summary>
    public double[] GetDatasetWavelengths() => FullWavelengthsSorted();

    /// <summary>Full measured wavelength span (nm) ignoring any zoom/visible range.</summary>
    public (double MinNm, double MaxNm) FullMeasuredWavelengthSpan()
    {
        var wls = FullWavelengthsSorted();
        if (wls.Length == 0) return (350.0, 850.0);
        return (wls[0], wls[^1]);
    }

    /// <summary>
    /// Wavelength grid (nm) for dispersion/optical plots: 2 nm steps over the widest measured span
    /// across all loaded samples and intensity datasets.
    /// </summary>
    public double[] BuildDispersionWavelengthGrid()
    {
        var (min, max) = FullMeasuredWavelengthSpan();
        var wls = FullWavelengthsSorted();
        if (wls.Length == 0)
            return BuildDefaultGrid();
        return BuildGrid(min, max, 2.0);
    }

    /// <summary>
    /// Runs one fit on the current model/datasets (joint LM for combined data), returning the MSE.
    /// When <paramref name="smoothLayerIndex"/> is set, the joint (MSA) fit applies an
    /// amplitude-curvature smoothness penalty to that layer's Gaussian oscillators.
    /// <paramref name="gridSearchStart"/>: false for a later pass of a multi-pass fit (no new grid search).
    /// </summary>
    private async Task<double> RunFitStepAsync(int maxIter, bool useRange, int smoothLayerIndex = -1, double smoothWeight = 0,
        bool gridSearchStart = true)
    {
        if (UseMsaPath)
        {
            EnsureSharedStructureAcrossSamples();
            SyncSharedParametersToAllSamples();
            var fitSamples = FitSampleSet();
            if (fitSamples.Count == 0) return double.NaN;   // nothing is fitted (only R/T data, intensity fit off)
            var all = Store.Samples.ToList();
            foreach (var s in all)
                if (s.Model == null) s.Model = ModelClone.DeepClone(Model);
            return await Task.Run(() =>
            {
                var msa = JointFit(all, fitSamples, maxIter, useRange);
                msa.SmoothLayerIndex = smoothLayerIndex;
                msa.SmoothWeight = smoothWeight;
                return msa.RunFit(gridSearchStart).Item2;
            });
        }

        var data = MeasuredData;
        var model = Model;
        if (data == null) return double.NaN;
        return await Task.Run(() => new Optimize(data, model, maxIter: maxIter, useRangeFilter: useRange).RunFit(gridSearchStart).Item2);
    }

    /// <summary>
    /// Repeats the data fit until the MSE stops improving (steady state) - the same thing the user does
    /// by pressing Fit several times and watching the MSE settle. A single Levenberg-Marquardt pass does
    /// NOT converge correlated parameters: the eps1 background especially (EpsInf and the UV pole's
    /// amplitude/energy trade off against each other and against the oscillator amplitudes), so the first
    /// pass leaves MSE on the table and LM has to re-linearise from the new point to recover the rest.
    /// Each pass keeps the best model seen; the loop stops when a pass improves the relative MSE by less
    /// than <paramref name="relTol"/>, when a pass fails to improve at all, or after
    /// <paramref name="maxPasses"/> passes. Returns the best MSE.
    /// </summary>
    private async Task<double> FitToSteadyStateAsync(int maxIterPerPass, bool useRange,
        int maxPasses = 8, double relTol = 0.003, Action<string> progress = null,
        System.Threading.CancellationToken ct = default)
    {
        double best = ComputeCurrentMse();
        var bestJson = CaptureModelState();

        for (int pass = 0; pass < maxPasses; pass++)
        {
            if (ct.IsCancellationRequested) break;

            double mse = await RunFitStepAsync(maxIterPerPass, useRange, gridSearchStart: pass == 0);
            if (!double.IsFinite(mse)) { RestoreModelJson(bestJson); break; }

            if (mse < best - 1e-12)
            {
                double rel = (best - mse) / Math.Max(1e-9, best);
                best = mse;
                bestJson = CaptureModelState();
                progress?.Invoke($"Fit pass {pass + 1}: RMSE {mse:F3}");
                if (rel < relTol) break;            // settled - further passes would not move it
            }
            else
            {
                // This pass did not help (LM has converged or wandered laterally): keep the best state.
                RestoreModelJson(bestJson);
                break;
            }
        }

        return best;
    }

    // ---- Model history (snapshots) --------------------------------------

    public void CaptureSnapshot(string label, double mse)
    {
        if (Model == null) return;
        AlignSamplesToLiveModel();   // the snapshot and the undo baseline record states the samples can be in
        try
        {
            var json = JsonConvert.SerializeObject(Model, ModelJsonSettings);
            string change = History.Count > 0 ? DescribeModelChange(History[^1].ModelJson, Model) : string.Empty;
            History.Add(new ModelSnapshot { Label = label, Mse = mse, ModelJson = json, Change = change, SampleModelJsons = CaptureSampleModelJsons() });
            while (History.Count > MaxHistory) History.RemoveAt(0);
            SetResetCursor(-1);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            AppendStepLog(label, mse, json);
        }
        catch
        {
            // Ignore snapshot failures.
        }

        // Global undo (Ctrl+Z): a "Before X" snapshot marks the start of operation X — resync
        // the baseline to the pre-operation state and remember the name; "After X" pushes the
        // operation's undo entry (fits mutate parameter values without raising ModelChanged
        // from every site, so this is the reliable completion signal).
        if (label.StartsWith("Before ", StringComparison.OrdinalIgnoreCase))
        {
            _undoBaseline = CaptureModelUndoState();
            _pendingUndoLabel = label.Substring("Before ".Length);
        }
        else
        {
            RecordUndoPoint();
        }
    }

    // ---- Global undo (Ctrl+Z / Ctrl+Y) -----------------------------------

    /// <summary>
    /// The models as JSON (an undo state, or a pipeline's keep-best / rollback point). With a sample store: every
    /// sample's model by store index (the active sample's is the live model) and the samples they belong to, so each
    /// model goes back into its own sample — never into whichever sample is active now. Without a store (and for a
    /// System Model chip): the live model.
    /// </summary>
    private sealed class ModelUndoState
    {
        public string Active;
        public string[] Samples;

        /// <summary>The store's samples when recorded: an undo entry restores only into the same samples, in the same
        /// order.</summary>
        public SampleEntry[] Owners;

        /// <summary>System Model mode: the beam-splitter chip <see cref="Active"/> belongs to (-1 = the System chip);
        /// -2 outside the mode. An entry only restores into the chip it was recorded on.</summary>
        public int SystemChip = -2;
    }

    private object _undoBaseline;
    private bool _restoringUndo;
    private string _pendingUndoLabel;
    private int _undoSampleSet;   // counts the sets of samples undo has seen (rapid edits coalesce only within one)

    private object CaptureModelUndoState() => CaptureModelState();

    private ModelUndoState CaptureModelState()
    {
        var st = new ModelUndoState
        {
            Owners = Store.Samples.ToArray(),
            SystemChip = IsSystemMode ? SystemActiveChip : -2,
        };
        int active = Store.ActiveSampleIndex;
        if (st.Owners.Length == 0 || active < 0 || active >= st.Owners.Length)
            st.Active = JsonConvert.SerializeObject(Model, ModelJsonSettings);
        else
            st.Samples = st.Owners
                .Select((s, i) => i == active ? JsonConvert.SerializeObject(Model, ModelJsonSettings)
                    : s.Model == null ? null : JsonConvert.SerializeObject(s.Model, ModelJsonSettings))
                .ToArray();
        return st;
    }

    /// <summary>Two recorded sample sets are the same samples (the same objects, in the same order).</summary>
    private static bool SameSamples(IReadOnlyList<SampleEntry> a, IReadOnlyList<SampleEntry> b)
    {
        int n = a?.Count ?? 0;
        if (n != (b?.Count ?? 0)) return false;
        for (int i = 0; i < n; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    /// <summary>Puts each recorded sample model back into its own sample (the samples still loaded).</summary>
    private void RestoreSampleModels(ModelUndoState st)
    {
        var owners = st.Owners ?? Array.Empty<SampleEntry>();
        for (int i = 0; i < Store.Samples.Count; i++)
        {
            int j = Array.IndexOf(owners, Store.Samples[i]);
            if (j >= 0 && j < st.Samples.Length && st.Samples[j] != null
                && JsonConvert.DeserializeObject<ModelObject>(st.Samples[j], ModelJsonSettings) is { } m)
                Store.Samples[i].Model = m;
        }
    }

    /// <summary>
    /// Multi-sample: the other samples take the live model's structure and shared values now, as the next generate gives
    /// them. Done before every undo state (and snapshot) is taken, so each recorded state is one the samples can be in and
    /// undoing it restores it exactly — a state taken before that sync made every Ctrl+Z push the sync as a new entry and
    /// undo it, never reaching the real one.
    /// </summary>
    private void AlignSamplesToLiveModel()
    {
        if (IsSystemMode || IsElementMode || !UseMsaPath || Model == null || Model.Layers.Count == 0
            || (MeasuredData == null && Store.Count == 0))
            return;
        EnsureSharedStructureAcrossSamples();
        SyncSharedParametersToAllSamples();
    }

    private void RestoreModelUndoState(object state)
    {
        // Never alongside a running fit or extraction: it would keep fitting the models this replaces.
        if (state is not ModelUndoState st || Model == null || !MayChangeModel) return;

        // Recorded with another set of samples (other data opened, a sample added or removed since): there is nothing
        // to restore it into. Throwing drops the entry; UndoService then tries the next one.
        if (!SameSamples(st.Owners, Store.Samples))
            throw new InvalidOperationException("The samples have changed since this step.");

        _restoringUndo = true;
        try
        {
            if (st.SystemChip != (IsSystemMode ? SystemActiveChip : -2))
            {
                // Recorded on another beam-splitter chip: restore that chip's plate (the edited chip is unchanged).
                if (st.Active != null && CurrentSystemModel is { } sys && st.SystemChip >= 0 && st.SystemChip < sys.BeamSplitters.Count
                    && JsonConvert.DeserializeObject<ModelObject>(st.Active, ModelJsonSettings) is { } plate)
                {
                    sys.BeamSplitters[st.SystemChip].Model = plate;
                    GenerateSystem();
                }
                return;
            }

            ModelObject model;
            if (st.Samples is { Length: > 0 })
            {
                RestoreSampleModels(st);   // each sample's own model; the active one's becomes the live model
                model = Store.ActiveSample?.Model;
            }
            else
            {
                model = st.Active == null ? null : JsonConvert.DeserializeObject<ModelObject>(st.Active, ModelJsonSettings);
            }
            if (model == null) return;

            SetModel(model);
            if (!IsSystemMode && !IsElementMode) EnsureSharedStructureAcrossSamples();
            SyncSharedParametersToAllSamples();
            // The state as applied (the samples aligned to it) is the new baseline: the generate below records nothing.
            _undoBaseline = CaptureModelState();
            _ = GenerateAsync();
        }
        catch
        {
            // A failed restore must never crash Ctrl+Z.
        }
        finally
        {
            _restoringUndo = false;
        }
    }

    /// <summary>
    /// Records the current model state as an undo point when it differs from the baseline.
    /// Called from ModelChanged (structural edits, fit completion) and from GenerateAsync
    /// (debounced parameter edits, which regenerate without raising ModelChanged). Diff-based,
    /// so double notifications are harmless; rapid edits coalesce into one entry. Switching the
    /// active sample changes no model, so it records nothing.
    /// </summary>
    internal void RecordUndoPoint()
    {
        // From outside a running operation (Ctrl+Z, a timed generate): its half-done state is no undo point, and aligning
        // the samples would write into models it is fitting. The operation records its own steps.
        if (_restoringUndo || Model == null || !MayChangeModel) return;
        try
        {
            AlignSamplesToLiveModel();
            var current = CaptureModelState();
            if (_undoBaseline is not ModelUndoState baseline || !SameSamples(baseline.Owners, current.Owners))
            {
                // First sighting, or another set of samples (an entry with the old ones could not be undone into
                // these): nothing to diff against yet, and the next edit starts a new burst.
                if (_undoBaseline != null) _undoSampleSet++;
                _undoBaseline = current;
                return;
            }

            if (baseline.Active == current.Active && SampleJsonsEqual(baseline.Samples, current.Samples))
                return;

            string desc = _pendingUndoLabel ?? "model edit";
            _pendingUndoLabel = null;
            // System Model mode: the entry's redo state is ITS chip's plate, whichever chip is edited when it is undone.
            // Ctrl+Z / Ctrl+Y pressed while an operation runs restores nothing (RestoreModelUndoState): the entry it moves
            // keeps the state from before that operation, never a half-done one.
            int chip = SystemActiveChip;
            Func<object> capture = IsSystemMode ? () => CaptureSystemChipUndoState(chip)
                : () => MayChangeModel ? CaptureModelUndoState() : _undoBaseline;
            // Edits coalesce only within one set of samples: merged into an entry of the old set, an edit could not be
            // undone (that entry no longer restores).
            Services.UndoService.Instance.Push(
                desc, baseline, capture, RestoreModelUndoState,
                coalesceKey: desc == "model edit" ? $"model-edit:{_undoSampleSet}" : null);
            _undoBaseline = current;
        }
        catch
        {
            // Undo bookkeeping must never disrupt the session.
        }
    }

    private object CaptureSystemChipUndoState(int chip)
    {
        var model = CurrentSystemModel is { } s && chip >= 0 && chip < s.BeamSplitters.Count ? s.BeamSplitters[chip].Model : null;
        if (model == null) throw new InvalidOperationException("The System Model chip is no longer open.");   // drops the entry
        return new ModelUndoState
        {
            Active = JsonConvert.SerializeObject(model, ModelJsonSettings),
            Samples = Array.Empty<string>(),
            SystemChip = chip,
        };
    }

    private static bool SampleJsonsEqual(string[] a, string[] b)
    {
        if ((a?.Length ?? 0) == 0 || (b?.Length ?? 0) == 0) return (a?.Length ?? 0) == (b?.Length ?? 0);
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>
    /// Brief, human-readable note describing how the model STRUCTURE changed vs the previous snapshot:
    /// added/removed layers, added roughness (EMA) / grading / anisotropy (uniaxial), a layer's material
    /// type change, or a change in a Oscillator layer's oscillator count. Returns empty when only parameter
    /// values changed (e.g. a fit) - the snapshot's label already conveys that. Many simultaneous changes
    /// are summarized ("…, +N more").
    /// </summary>
    private static string DescribeModelChange(string prevJson, ModelObject now)
    {
        if (string.IsNullOrEmpty(prevJson) || now == null) return string.Empty;
        ModelObject prev;
        try { prev = JsonConvert.DeserializeObject<ModelObject>(prevJson, ModelJsonSettings); }
        catch { return string.Empty; }
        if (prev?.Layers == null || now.Layers == null) return string.Empty;

        var notes = new List<string>();

        if (HasMaterial<EMAModel>(now) && !HasMaterial<EMAModel>(prev)) notes.Add("Added roughness");
        else if (!HasMaterial<EMAModel>(now) && HasMaterial<EMAModel>(prev)) notes.Add("Removed roughness");
        if (HasMaterial<GradedModel>(now) && !HasMaterial<GradedModel>(prev)) notes.Add("Added grading");
        if (HasMaterial<UniaxialModel>(now) && !HasMaterial<UniaxialModel>(prev)) notes.Add("Added anisotropy");

        int dl = now.Layers.Count - prev.Layers.Count;
        if (dl > 0) notes.Add($"+{dl} layer{(dl > 1 ? "s" : "")}");
        else if (dl < 0) notes.Add($"-{-dl} layer{(-dl > 1 ? "s" : "")}");

        int common = Math.Min(prev.Layers.Count, now.Layers.Count);
        for (int i = 0; i < common; i++)
        {
            var a = prev.Layers[i].Material;
            var b = now.Layers[i].Material;
            if (a == null || b == null) continue;
            if (a.GetType() != b.GetType())
                notes.Add($"L{i}: {MaterialTag(a)}→{MaterialTag(b)}");
            else if (a is OscillatorModel ga && b is OscillatorModel gb)
            {
                int d = gb.Params.Oscillators.Count - ga.Params.Oscillators.Count;
                if (d != 0) notes.Add($"L{i}: {(d > 0 ? "+" : "")}{d} osc");
            }
        }

        if (notes.Count == 0) return string.Empty;
        if (notes.Count > 3) return string.Join(", ", notes.Take(2)) + $", +{notes.Count - 2} more";
        return string.Join(", ", notes);
    }

    private static bool HasMaterial<T>(ModelObject m) where T : class =>
        m.Layers.Any(l => l.Material is T || (l.Material is GradedModel g && g.Inner is T));

    private static string MaterialTag(IMaterialModel mat) => mat switch
    {
        OscillatorModel => "Oscillator",
        CauchyModel => "Cauchy",
        CauchyFsModel => "Cauchy FS",
        BSplineModel => "B-Spline",
        EMAModel => "EMA",
        GradedModel => "Graded",
        UniaxialModel { Biaxial: true } => "Biaxial",
        UniaxialModel => "Uniaxial",
        VoidModel => "Void",
        TabulatedModel => "Tabulated",
        _ => mat?.GetType().Name.Replace("Model", "") ?? "?",
    };

    /// <summary>Append-only review log so EVERY step (manual or automated) - each fit, extraction,
    /// oscillator-editor apply, layer/material change or manual parameter edit - is persisted to disk
    /// with its full model and MSE, for offline review. Path: session_steps.jsonl in the host's local data folder
    /// (<see cref="AppPaths.LocalDataFolder"/>, read at each write: a host sets it after the engine has loaded).
    /// The packaged Windows app keeps it in the LocalState folder of its package under %LOCALAPPDATA%\Packages,
    /// beside FilmSenseStudio.log; an unpackaged run keeps it in %LOCALAPPDATA%\FilmSenseStudio.
    /// Delete the file to start a fresh log.</summary>
    private static string StepLogPath => System.IO.Path.Combine(AppPaths.LocalDataFolder, "session_steps.jsonl");

    private string _lastLoggedJson = string.Empty;

    private void AppendStepLog(string label, double mse, string modelJson)
    {
        if (string.IsNullOrEmpty(modelJson) || modelJson == _lastLoggedJson) return; // dedup identical states
        _lastLoggedJson = modelJson;
        AppendStepLogRaw(label, mse, modelJson);
    }

    private static readonly object StepLogLock = new();

    /// <summary>Past this size the step log starts over; the previous one is kept beside it (".1.jsonl").</summary>
    private const long StepLogMaxBytes = 20L * 1024 * 1024;

    /// <summary>Appends without deduplication (caller already deduped); safe from any thread.</summary>
    private void AppendStepLogRaw(string label, double mse, string modelJson)
    {
        try
        {
            var rec = JsonConvert.SerializeObject(
                new { time = DateTime.Now.ToString("o"), label, mse, layer = OpticalPropertiesLayerIndex, file = LastFileName, model = modelJson },
                Formatting.None);
            lock (StepLogLock)
            {
                string path = StepLogPath;   // once per write: the folder is the host's to change
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var info = new System.IO.FileInfo(path);
                if (info.Exists && info.Length > StepLogMaxBytes)
                    System.IO.File.Move(path, System.IO.Path.ChangeExtension(path, ".1.jsonl"), overwrite: true);
                System.IO.File.AppendAllText(path, rec + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never disrupt the session.
        }
    }

    /// <summary>Logs any model change not already captured by a labelled <see cref="CaptureSnapshot"/>
    /// (manual parameter edits, oscillator-editor applies, layer/material changes), so the review log
    /// reflects every step. Deduped against the last logged state; MSE is computed for the new model.</summary>
    private void LogOnModelChanged()
    {
        if (Model == null) return;
        try
        {
            var json = JsonConvert.SerializeObject(Model, ModelJsonSettings);
            if (json == _lastLoggedJson) return;
            _lastLoggedJson = json;

            // The MSE is a FULL forward-model evaluation and the append is file IO — far too
            // slow for the UI thread (it made every model change, undo included, feel laggy).
            // Compute from a private clone in the background; data arrays are never mutated.
            var data = MeasuredData ?? Store.ActiveSample?.Data;
            _ = Task.Run(() =>
            {
                double mse = double.NaN;
                try
                {
                    var clone = JsonConvert.DeserializeObject<ModelObject>(json, ModelJsonSettings);
                    if (clone != null && clone.Layers.Count > 0 && data != null)
                    {
                        var opt = new Optimize(data, clone, maxIter: 1);
                        mse = opt.ComputeMSE(opt.ComputeModel());
                    }
                }
                catch
                {
                    // Log MSE is best-effort.
                }

                AppendStepLogRaw("(model changed)", mse, json);
            });
        }
        catch
        {
            // never disrupt the session
        }
    }

    public void RestoreSnapshot(ModelSnapshot snapshot)
    {
        if (snapshot == null || !MayChangeModel) return;   // a running fit or extraction finishes first
        if (IsSystemMode || !string.IsNullOrEmpty(snapshot.SystemSetupJson))
        {
            if (IsSystemMode)
            {
                RestoreSystemSnapshot(snapshot);
                SetResetCursor(History.IndexOf(snapshot));   // as below: a left-click reset continues back from here
            }
            return;
        }
        try
        {
            // Reset reverts parameter VALUES (and structure) but must KEEP the user's fit setup: which
            // parameters are marked to fit and their grid-search step. Capture that from the current
            // model and re-apply it to the restored model (matched by parameter key) so reset never
            // silently turns fit parameters off.
            var fitConfig = CaptureFitConfig(Model);

            var model = JsonConvert.DeserializeObject<ModelObject>(snapshot.ModelJson, ModelJsonSettings);
            if (model == null) return;
            ApplyFitConfig(model, fitConfig);

            // Multi-sample: every OTHER sample's model goes back too (its MSA values are its own; the shared sync
            // below would leave them as they were fit). Each keeps its own fit setup, as the active model does.
            var samples = Store.Samples;
            if (snapshot.SampleModelJsons is { } all && all.Length == samples.Count && samples.Count > 1)
            {
                int active = Store.ActiveSampleIndex;
                for (int i = 0; i < samples.Count; i++)
                {
                    if (i == active || string.IsNullOrEmpty(all[i])) continue;
                    var sm = JsonConvert.DeserializeObject<ModelObject>(all[i], ModelJsonSettings);
                    if (sm == null) continue;
                    ApplyFitConfig(sm, CaptureFitConfig(samples[i].Model));
                    samples[i].Model = sm;
                }
                // The active sample's own values, when the snapshot was taken with another sample active.
                if (active >= 0 && active < all.Length && !string.IsNullOrEmpty(all[active])
                    && JsonConvert.DeserializeObject<ModelObject>(all[active], ModelJsonSettings) is { } am)
                {
                    ApplyFitConfig(am, fitConfig);
                    model = am;
                }
            }

            SetModel(model);
            SyncSharedParametersToAllSamples();
            SetResetCursor(History.IndexOf(snapshot));   // a left-click reset after a list pick continues back from here
            _ = GenerateAsync();
        }
        catch
        {
            // Ignore restore failures.
        }
    }

    /// <summary>Every sample's model as JSON, by sample index (the active one is the live model); null for one sample.</summary>
    private string[] CaptureSampleModelJsons()
    {
        var samples = Store.Samples;
        if (samples.Count < 2) return null;
        int active = Store.ActiveSampleIndex;
        var all = new string[samples.Count];
        for (int i = 0; i < samples.Count; i++)
        {
            var m = i == active ? Model : samples[i].Model;
            all[i] = m == null ? null : JsonConvert.SerializeObject(m, ModelJsonSettings);
        }
        return all;
    }

    /// <summary>Captures each parameter's Fit flag and grid-search Increment, keyed by parameter name (a Mueller element
    /// model's by term and parameter).</summary>
    private static Dictionary<string, (bool Fit, double Increment)> CaptureFitConfig(ModelObject model)
    {
        var map = new Dictionary<string, (bool, double)>();
        if (model == null) return map;
        foreach (var kv in Optimize.CollectAllParamsForModel(model))
            map[kv.Key] = (kv.Value.Ref.Fit, kv.Value.Ref.Increment);
        foreach (var (key, p) in ElementParameters(model))
            map[key] = (p.Fit, p.Increment);
        return map;
    }

    /// <summary>Re-applies captured Fit/Increment to the model's matching parameters (by key).</summary>
    private static void ApplyFitConfig(ModelObject model, Dictionary<string, (bool Fit, double Increment)> map)
    {
        if (model == null || map == null) return;
        var parameters = Optimize.CollectAllParamsForModel(model).Select(kv => (kv.Key, P: kv.Value.Ref)).Concat(ElementParameters(model));
        foreach (var (key, p) in parameters)
            if (map.TryGetValue(key, out var cfg))
            {
                p.Fit = cfg.Fit;
                p.Increment = cfg.Increment;
            }
    }

    /// <summary>A Mueller element model's parameters (every mode of every term, so the modes not in use keep their setup
    /// too), keyed "Element.{term}.{parameter}"; none for a layer model.</summary>
    private static IEnumerable<(string Key, Parameter P)> ElementParameters(ModelObject model)
    {
        if (model?.Element?.Terms is not { } terms) yield break;
        foreach (var t in terms)
        {
            for (int i = 0; i < t.PerLed.Count; i++) yield return ($"Element.{t.Key}.PerLed{i}", t.PerLed[i]);
            foreach (var (name, p) in new[] { ("Constant", t.Constant), ("C0", t.C0), ("C1", t.C1), ("C2", t.C2),
                                              ("Amplitude", t.Amplitude), ("Peaks", t.Peaks), ("Phase", t.Phase) })
                if (p != null) yield return ($"Element.{t.Key}.{name}", p);
        }
    }

    /// <summary>A model's JSON without its fit setup (every parameter's Fit flag and grid step), which a reset keeps: two
    /// states that differ only there restore to the same model.</summary>
    private static string WithoutFitSetup(string json)
    {
        if (string.IsNullOrEmpty(json)) return json;
        try
        {
            var root = Newtonsoft.Json.Linq.JToken.Parse(json);
            if (root is Newtonsoft.Json.Linq.JContainer c)
                foreach (var p in c.Descendants().OfType<Newtonsoft.Json.Linq.JProperty>().Where(p => p.Name is "Fit" or "Increment").ToList())
                    p.Remove();
            return root.ToString(Formatting.None);
        }
        catch
        {
            return json;
        }
    }

    /// <summary>End of an extraction: the fit setup captured at its start comes back for every parameter outside the
    /// extracted layer and the surface roughness (which the extraction decides). Its fits clear every Fit flag and a
    /// History reset keeps the current ones, so an under-layer or the angle offset would otherwise stop fitting.</summary>
    private void RestoreFitConfigOutsideLayer(Dictionary<string, (bool Fit, double Increment)> map, int layerIndex)
    {
        if (Model == null || map == null) return;
        foreach (var kv in Optimize.CollectAllParamsForModel(Model))
        {
            int li = kv.Value.LayerIndex;
            if (li == layerIndex || li >= 0 && li < Model.Layers.Count && Model.Layers[li].Material is EMAModel { IsRoughness: true })
                continue;
            if (map.TryGetValue(kv.Key, out var cfg))
            {
                kv.Value.Ref.Fit = cfg.Fit;
                kv.Value.Ref.Increment = cfg.Increment;
            }
        }
    }

    /// <summary>Renames the newest history entry when it is <paramref name="expected"/> (e.g. the AI fit's "After fit"
    /// becomes "AI result: ...", so the list says which state is the AI's).</summary>
    public void RelabelLatestSnapshot(string expected, string label)
    {
        if (History.Count == 0 || History[^1].Label != expected) return;
        var s = History[^1];
        History[^1] = new ModelSnapshot
        {
            Label = label, Mse = s.Mse, Time = s.Time, ModelJson = s.ModelJson, SystemSetupJson = s.SystemSetupJson,
            SampleModelJsons = s.SampleModelJsons, Change = s.Change,
        };
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Left-click reset: revert to the most recent snapshot whose model DIFFERS from the current one.
    /// After an operation the newest snapshot (e.g. "After fit") equals the current model, so restoring
    /// it would be a no-op (the bug the user saw); this skips such snapshots and reverts to the prior
    /// distinct state. Repeated calls walk further back through the history: the search starts below the
    /// snapshot the previous click restored (it used to restart at the newest one, so the second click went
    /// FORWARD again and clicks bounced between the two newest states). Returns false if nothing to do.
    /// </summary>
    public bool RestoreMostRecent()
    {
        if (History.Count == 0 || Model == null || !MayChangeModel) return false;
        int cursor = ValidResetCursor;
        int start = cursor > 0 ? cursor - 1 : History.Count - 1;
        if (cursor == 0) return false;   // already at the oldest state
        // The fit setup is left out of the comparison: the restore keeps it (RestoreSnapshot), so a state that differs from
        // the current one only in Fit flags or grid steps would restore to what is there now — a click that does nothing.
        string current;
        string[] currentSamples = null;
        try
        {
            current = IsSystemMode ? CaptureSystemSetupJson(CurrentSystemModel) : WithoutFitSetup(JsonConvert.SerializeObject(Model, ModelJsonSettings));
            if (!IsSystemMode) currentSamples = CaptureSampleModelJsons()?.Select(WithoutFitSetup).ToArray();
        }
        catch { current = null; }

        for (int i = start; i >= 0; i--)
        {
            string saved = IsSystemMode ? History[i].SystemSetupJson : WithoutFitSetup(History[i].ModelJson);
            // Multi-sample: a state differs when ANY sample's model does (an MSA fit moves the others' values too).
            bool samplesDiffer = !IsSystemMode && currentSamples != null && History[i].SampleModelJsons is { } hs
                && (hs.Length != currentSamples.Length || !hs.Select(WithoutFitSetup).SequenceEqual(currentSamples, StringComparer.Ordinal));
            if (current == null || samplesDiffer || !string.Equals(saved, current, StringComparison.Ordinal))
            {
                var target = History[i];
                RestoreSnapshot(target);
                SetResetCursor(History.IndexOf(target));
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Wavelengths (nm) left out of the fit although inside the range: the LEDs unticked in Data Info
    /// for Film Sense data. Session-level so they survive dynamic/map slices (fresh data objects) and
    /// are pushed with the range onto every ellipsometry dataset and LED reflectance/transmittance (not
    /// onto spectrophotometer R/T). Cleared when a new dataset is opened.
    /// </summary>
    public List<double> ExcludedWavelengths { get; private set; } = new();

    private void ApplyVisibleRange(double min, double max)
    {
        void Apply(EllipsometryData d)
        {
            if (d?.SelectedRange == null) return;
            d.SelectedRange.MinWavelength = min;
            d.SelectedRange.MaxWavelength = max;
            d.SelectedRange.ExcludedWavelengths = ExcludedWavelengths;
        }

        void ApplyIntensity(IntensityData d)
        {
            if (d?.SelectedRange == null) return;
            d.SelectedRange.MinWavelength = min;
            d.SelectedRange.MaxWavelength = max;
            // The unticked LEDs, for LED data only: a spectrophotometer grid point can sit at an LED wavelength.
            if (d.LedLineshapes is { Count: > 0 }) d.SelectedRange.ExcludedWavelengths = ExcludedWavelengths;
        }

        Apply(MeasuredData);
        ApplyIntensity(MeasuredData?.Reflectance);
        ApplyIntensity(MeasuredData?.Transmittance);
        foreach (var s in Store.Samples)
        {
            Apply(s.Data);
            ApplyIntensity(s.Intensity);
        }
    }

    /// <summary>
    /// Data Info panel: restrict the analysis (fit) window to [minNm, maxNm] across every loaded dataset,
    /// leaving out <paramref name="excludedNm"/> (unticked Film Sense LEDs; null = keep none out), then
    /// zoom and regenerate. Every point in the window that is not excluded is fit.
    /// </summary>
    public async Task SetAnalysisRangeAsync(double minNm, double maxNm, IEnumerable<double>? excludedNm = null)
    {
        if (!(double.IsFinite(minNm) && double.IsFinite(maxNm) && maxNm > minNm)) return;
        ExcludedWavelengths = excludedNm?.ToList() ?? new List<double>();
        VisibleRangeMin = minNm;
        VisibleRangeMax = maxNm;
        ApplyVisibleRange(minNm, maxNm);

        RequestVisibleRange(minNm, maxNm);
        await GenerateAsync();
    }

    /// <summary>Data Info panel: re-render after the user changes which angles are selected (the optimizers
    /// and the measured-data plot both read each dataset's SelectedAngles).</summary>
    public async Task RefreshMeasurementViewAsync() => await GenerateAsync();

    // ---- Optical properties (n/k) ---------------------------------------

    public void ComputeOpticalProperties()
    {
        if (Model == null || Model.Layers.Count == 0)
        {
            RefractiveIndex = null;
            return;
        }

        int idx = OpticalLayerIndex();
        var material = Model.Layers[idx].Material;

        double[] wl = OpticalGrid(MeasuredWavelengths);
        double[] dataWl = DataPointWavelengths();

        string layerName = Model.Layers[idx].Name;
        try
        {
            // Anisotropic layers can be plotted as an overlay of every direction (XY and Z; X, Y and Z when biaxial),
            // or a single direction on request.
            if (material is UniaxialModel uni)
            {
                (double[] n, double[] k) Ordinary(double[] w) { var (a, b, _) = uni.CalculateOpticalConstants(w); return (a, b); }
                (double[] n, double[] k) Extraordinary(double[] w) { var (a, b, _) = uni.CalculateExtraordinaryOpticalConstants(w); return (a, b); }
                (double[] n, double[] k) AlongY(double[] w) { var (a, b, _) = uni.CalculateYOpticalConstants(w); return (a, b); }
                if (OpticalPropertiesAxis == OpticalAxis.XY)
                {
                    var (nx, kx, _) = uni.CalculateOpticalConstants(wl);
                    RefractiveIndex = new RefractiveIndexData((double[])wl.Clone(), nx, kx) { LayerLabel = $"{layerName} ({(uni.Biaxial ? "X" : "XY")})" };
                    AttachDataPoints(RefractiveIndex, dataWl, Ordinary);
                }
                else if (OpticalPropertiesAxis == OpticalAxis.Z)
                {
                    var (nz1, kz1, _) = uni.CalculateExtraordinaryOpticalConstants(wl);
                    RefractiveIndex = new RefractiveIndexData((double[])wl.Clone(), nz1, kz1) { LayerLabel = $"{layerName} (Z)" };
                    AttachDataPoints(RefractiveIndex, dataWl, Extraordinary);
                }
                else if (OpticalPropertiesAxis == OpticalAxis.Y && uni.Biaxial)
                {
                    var (ny1, ky1, _) = uni.CalculateYOpticalConstants(wl);
                    RefractiveIndex = new RefractiveIndexData((double[])wl.Clone(), ny1, ky1) { LayerLabel = $"{layerName} (Y)" };
                    AttachDataPoints(RefractiveIndex, dataWl, AlongY);
                }
                else
                {
                    var (n0, k0, _) = uni.CalculateOpticalConstants(wl);
                    var (nz, kz, _) = uni.CalculateExtraordinaryOpticalConstants(wl);
                    var all = new RefractiveIndexData((double[])wl.Clone(), n0, k0)
                    {
                        LayerLabel = layerName,
                        NZ = nz,
                        KZ = kz,
                    };
                    if (uni.Biaxial) (all.NY, all.KY, _) = uni.CalculateYOpticalConstants(wl);
                    RefractiveIndex = all;
                    AttachDataPoints(RefractiveIndex, dataWl, Ordinary);
                }

                return;
            }

            // Compute THROUGH the stack with a context so materials that read other layers' constants
            // (a coupled layer, the EMA roughness) plot correctly instead of blanking the n/k view.
            // Simple materials ignore the context, so this is equivalent for them. Cross-sample coupled
            // layers need their target-model references bound first.
            if (Store.Count > 0)
                Optimize.BindCrossSampleLayerCouplings(Store.Samples.Select(s => s.Model).ToList());
            var (n, k) = ComputeLayerNkWithContext(Model, idx, wl);
            if (material is CoupledModel cmDisp && cmDisp.TargetLayerIndex >= 0)
            {
                if (cmDisp.TargetSampleIndex >= 0 && cmDisp.TargetSampleIndex < Store.Count
                    && cmDisp.TargetLayerIndex < (Store.Samples[cmDisp.TargetSampleIndex].Model?.Layers.Count ?? 0))
                    layerName = $"{layerName} (= {Store.Samples[cmDisp.TargetSampleIndex].Label}: {Store.Samples[cmDisp.TargetSampleIndex].Model.Layers[cmDisp.TargetLayerIndex].Name})";
                else if (cmDisp.TargetSampleIndex < 0 && cmDisp.TargetLayerIndex < Optimize.TotalLayerCount(Model))
                    layerName = $"{layerName} (= {Optimize.LayerAt(Model, cmDisp.TargetLayerIndex).Name})";
            }
            var riData = new RefractiveIndexData((double[])wl.Clone(), n, k) { LayerLabel = layerName };
            if (material is GradedModel graded && graded.HasVisibleGradient)
            {
                // The index right at each interface: a linear gradient scales the host
                // (+I/2 % top, -I/2 % bottom); a Standard gradient Bruggeman-mixes the host
                // with the top/bottom void percentages.
                int len = wl.Length;
                var tN = new double[len]; var tK = new double[len];
                var bN = new double[len]; var bK = new double[len];
                for (int w = 0; w < len; w++)
                {
                    var host = new System.Numerics.Complex(n[w], -k[w]);
                    var top = graded.InterfaceIndex(host, top: true);
                    var bot = graded.InterfaceIndex(host, top: false);
                    tN[w] = top.Real; tK[w] = -top.Imaginary;
                    bN[w] = bot.Real; bK[w] = -bot.Imaginary;
                }

                riData.GradientTopN = tN; riData.GradientTopK = tK;
                riData.GradientBottomN = bN; riData.GradientBottomK = bK;
            }
            AttachDataPoints(riData, dataWl, w => ComputeLayerNkWithContext(Model, idx, w));
            RefractiveIndex = riData;
        }
        catch
        {
            RefractiveIndex = null;
        }
    }

    /// <summary>Where the n/k plot's dots go: the loaded data's wavelengths (sorted), or the FS-8's eight LED
    /// wavelengths when no data is loaded.</summary>
    private double[] DataPointWavelengths()
    {
        var measured = MeasuredWavelengths;
        return (measured is { Length: > 0 } ? measured : AnalysisDefaults.Fs8LedWavelengths)
            .Where(double.IsFinite).Distinct().OrderBy(w => w).ToArray();
    }

    /// <summary>Sets the layer's n and k at the data's wavelengths on <paramref name="ri"/>. A material that can't be
    /// computed there leaves them null; the curve still shows.</summary>
    private static void AttachDataPoints(RefractiveIndexData ri, double[] wavelengths, Func<double[], (double[] n, double[] k)> nk)
    {
        if (ri == null || wavelengths is not { Length: > 0 }) return;
        try
        {
            var (n, k) = nk(wavelengths);
            if (n?.Length != wavelengths.Length || k?.Length != wavelengths.Length) return;
            ri.DataWavelengths = wavelengths;
            ri.DataN = n;
            ri.DataK = k;
        }
        catch
        {
            // the dots are an extra; the curve is enough
        }
    }

    /// <summary>Optical constants of layer <paramref name="idx"/> computed through an optical context, so
    /// context-dependent materials (Coupled, EMA) resolve their referenced layers, wherever they sit.</summary>
    private static (double[] n, double[] k) ComputeLayerNkWithContext(ModelObject model, int idx, double[] wl)
    {
        var N = FilmSenseStudio.Model.Context.LayerChain.For(model, wl).Get(idx);
        return (Array.ConvertAll(N, z => z.Real), Array.ConvertAll(N, z => -z.Imaginary));
    }

    /// <summary>
    /// Presentation name for a fit-result parameter key. The raw key stays functional everywhere
    /// ("Thickness.Layer2 [sample label]" — Layer indices are LIST positions, substrate first), but the
    /// user sees the LAYER NAME they gave the stack: "SiO2 — Thickness (L2)   [sample label]". Keys that
    /// don't reference a layer (RMSE, BacksidePct, AngleOffset…) pass through unchanged.
    /// </summary>
    public string FriendlyParameterName(string raw)
    {
        if (string.IsNullOrEmpty(raw) || Model?.Layers == null || Model.Layers.Count == 0) return raw;

        // Split off a trailing " [sample label]" (per-sample MSA entries).
        string name = raw, suffix = string.Empty;
        int br = raw.LastIndexOf(" [", StringComparison.Ordinal);
        if (br > 0 && raw.EndsWith("]", StringComparison.Ordinal))
        {
            name = raw.Substring(0, br);
            suffix = "   " + raw.Substring(br + 1);
        }

        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<p>.+)\.Layer(?<i>\d+)$");
        if (!m.Success) return raw;
        if (!int.TryParse(m.Groups["i"].Value, out int li) || li < 0 || li >= Model.Layers.Count) return raw;

        string layerName = Model.Layers[li].Name;
        if (string.IsNullOrWhiteSpace(layerName)) layerName = $"Layer {li}";
        return $"{layerName} — {m.Groups["p"].Value} (L{li}){suffix}";
    }

    /// <summary>
    /// COMPACT result name for the Results panel: "{Param}{unit#}.{sample#}", where unit# is the
    /// 1-BASED oscillator number for oscillator parameters ("Amp1.2" = oscillator 1, sample 2) or the
    /// stack layer index for other layer parameters ("Thickness2.4" = layer 2, sample 4). The sample
    /// number matches the numbered sample chips; shared (no-sample) entries drop the ".{sample#}".
    /// The full descriptive form (<see cref="FriendlyParameterName"/>) belongs in the row tooltip.
    /// </summary>
    public string CompactParameterName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;

        // Split off a trailing " [sample label]" and translate it to the chip number.
        string name = raw, sampleSuffix = string.Empty;
        int br = raw.LastIndexOf(" [", StringComparison.Ordinal);
        if (br > 0 && raw.EndsWith("]", StringComparison.Ordinal))
        {
            name = raw.Substring(0, br);
            string label = raw.Substring(br + 2, raw.Length - br - 3);
            int idx = -1;
            for (int i = 0; i < Store.Samples.Count; i++)
                if (Store.Samples[i].Label == label) { idx = i; break; }
            sampleSuffix = idx >= 0 ? $".{idx + 1}" : $" [{label}]";   // unknown label: keep the bracket
        }

        var mo = System.Text.RegularExpressions.Regex.Match(name, @"^(?<p>.+)\.Osc(?<o>\d+)\.Layer(?<l>\d+)$");
        if (mo.Success)
            return $"{mo.Groups["p"].Value}{int.Parse(mo.Groups["o"].Value) + 1}{sampleSuffix}";

        var ml = System.Text.RegularExpressions.Regex.Match(name, @"^(?<p>.+)\.Layer(?<l>\d+)$");
        if (ml.Success)
            return $"{ml.Groups["p"].Value}{ml.Groups["l"].Value}{sampleSuffix}";

        return name + sampleSuffix;
    }

    /// <summary>Recomputes the optical-properties (n/k) curve and notifies the plots. Cheap; no forward model.</summary>
    public void RefreshOpticalProperties()
    {
        ComputeOpticalProperties();
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Dynamic (time-series) model results ----------------------------

    /// <summary>Per-point analysis-model fit results across a loaded dynamic series. <paramref name="FitModel"/> is a
    /// copy of the model the fit started from (its fit flags); with a point's values applied it is that point's model.</summary>
    public sealed record DynamicAnalysisResults(
        IReadOnlyList<string> Names,
        IReadOnlyDictionary<string, double[]> Series,
        int Count,
        ModelObject FitModel = null);

    /// <summary>True when a multi-point dynamic series is loaded (the full series lives on
    /// <see cref="CurrentDynamic"/>; <see cref="MeasuredData"/> is just the selected slice).</summary>
    public bool HasDynamicData => CurrentDynamic?.N is { Count: > 1 };

    private DynamicAnalysisResults _dynamicFitResults;

    /// <summary>Per-time-point fit results from the most recent dynamic fit (forward/backward), or null.
    /// Persists so the Dynamic-tab results dropdown reads it without re-fitting.</summary>
    public DynamicAnalysisResults DynamicFitResults => _dynamicFitResults;

    /// <summary>Raised when <see cref="DynamicFitResults"/> changes (a dynamic fit completed or cleared).</summary>
    public event EventHandler DynamicResultsChanged;

    /// <summary>Builds a single-time-point slice of the loaded dynamic series on the session's fit window (the Model
    /// Report's dynamic point).</summary>
    public EllipsometryData BuildDynamicSlice(EllipsometryData full, int i) =>
        SliceDynamicDataset(full, i, VisibleRangeMin, VisibleRangeMax);

    /// <summary>
    /// Sequentially fits the current model to every time point of the loaded dynamic series, warm-starting
    /// each point from the previous point's fit (<see cref="SeedGuard"/>). When
    /// <paramref name="backwards"/> is true it walks last→first instead of first→last. All fit-parameter
    /// values + MSE are stored per time point on <see cref="DynamicFitResults"/>; the model is left at the
    /// final fitted point and that point becomes the active slice.
    /// </summary>
    public async Task<int> FitDynamicAsync(bool backwards, Action<string> progress = null,
        System.Threading.CancellationToken ct = default)
    {
        var full = CurrentDynamic;
        if (full?.DynamicTimes is not { Length: > 1 })
            throw new InvalidOperationException("No dynamic time series is loaded.");
        if (Model == null || Model.Layers.Count == 0)
            throw new InvalidOperationException("Load a model before fitting dynamic data.");
        using var op = BeginOperation();
        ct = op.Cancellable(ct);

        // One time point at a time: end multi-sample mode up front (see FitMapAsync).
        if (Store.Count > 1) ClearStoreForSingle();

        int n = full.DynamicTimes.Length;
        double rmin = VisibleRangeMin, rmax = VisibleRangeMax;
        bool useRange = !double.IsNaN(rmin) && !double.IsNaN(rmax) && rmax > rmin;

        CaptureSnapshot("Before dynamic fit", ComputeCurrentMse(VisibleRangeSet));
        var names = new List<string>();
        var perPoint = new double[n][];
        var mseArr = new double[n];
        for (int i = 0; i < n; i++) mseArr[i] = double.NaN;
        var fitModel = ModelClone.DeepClone(Model);
        var guard = new SeedGuard();

        long lastCursor = 0;
        int done = 0, lastDone = -1, startSel = _selectedDynamicIndex;
        for (int step = 0; step < n; step++)
        {
            if (ct.IsCancellationRequested) break;
            int i = backwards ? n - 1 - step : step;

            progress?.Invoke($"Fitting time point {step + 1} / {n}  (t = {full.DynamicTimes[i]:0.##} s)...");

            // Throttled cursor move so the user can watch the fit walk the time axis (cheap: no re-slice).
            long nowTick = Environment.TickCount64;
            if (nowTick - lastCursor >= 50)
            {
                lastCursor = nowTick;
                _selectedDynamicIndex = i;
                DynamicSelectionChanged?.Invoke(this, EventArgs.Empty);
            }

            int idx = i;
            var model = Model; // fit the LIVE model in place => point i warm-starts from point i-1's result
            var (result, mse) = await Task.Run(() =>
            {
                // A point whose fit throws (a degenerate slice) is stored as NaN and the walk goes on from the last
                // good point, instead of one bad point discarding every result.
                Tuple<Dictionary<string, double>, double> FitPoint()
                {
                    try
                    {
                        var slice = SliceDynamicDataset(full, idx, rmin, rmax);
                        return new Optimize(slice, model, maxIter: 100, useRangeFilter: useRange).RunFit();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error($"Dynamic fit of time point {idx + 1} failed", ex);
                        return Tuple.Create(new Dictionary<string, double>(), double.NaN);
                    }
                }

                return guard.Fit(model, FitPoint, r => r.Item2);
            }, System.Threading.CancellationToken.None);

            if (names.Count == 0 && result.Count > 0)
                names.AddRange(result.Keys);

            var vals = new double[names.Count];
            for (int k = 0; k < vals.Length; k++)
                vals[k] = result.TryGetValue(names[k], out double v) ? v : double.NaN;
            perPoint[i] = vals;
            mseArr[i] = mse;
            done++;
            lastDone = i;
        }

        // Reshape into name -> per-time-point series (+ MSE).
        var series = new Dictionary<string, double[]>(StringComparer.Ordinal);
        for (int k = 0; k < names.Count; k++)
        {
            var arr = new double[n];
            for (int i = 0; i < n; i++)
                arr[i] = (perPoint[i] != null && k < perPoint[i].Length) ? perPoint[i][k] : double.NaN;
            series[names[k]] = arr;
        }
        series["RMSE"] = mseArr;
        var resultNames = new List<string>(names) { "RMSE" };
        _dynamicFitResults = new DynamicAnalysisResults(resultNames, series, n, fitModel);

        DynamicResultsChanged?.Invoke(this, EventArgs.Empty);
        NotifyParameterValuesChanged();
        ModelChanged?.Invoke(this, EventArgs.Empty);
        // the selection goes to the last point fitted (a cancelled walk stops early), so the data matches the model
        SetSelectedDynamicPoint(lastDone >= 0 ? lastDone : startSel);
        CaptureSnapshot(done < n ? "After dynamic fit (cancelled)" : "After dynamic fit", ComputeCurrentMse(VisibleRangeSet));
        await GenerateAsync();
        return done;
    }

    private EllipsometryData SliceDynamicDataset(EllipsometryData data, int i, double rmin, double rmax)
    {
        double[] At(List<double[]> list) => i < list.Count ? list[i] : new double[data.Wavelengths.Length];
        var angles = data.AnglesOfIncidence.Count > 0 ? data.AnglesOfIncidence : new List<double> { 0.0 };

        return new EllipsometryData
        {
            Wavelengths = data.Wavelengths,
            AnglesOfIncidence = new List<double>(angles),
            SelectedAngles = new List<double>(angles),
            LedLineshapes = data.LedLineshapes,
            ZoneAveraged = data.ZoneAveraged,
            Psi = new List<double[]> { At(data.Psi) },
            Delta = new List<double[]> { At(data.Delta) },
            N = new List<double[]> { At(data.N) },
            C = new List<double[]> { At(data.C) },
            S = new List<double[]> { At(data.S) },
            Depolarization = new List<double[]> { At(data.Depolarization) },
            Intensity = data.Intensity != null ? new List<double[]> { At(data.Intensity) } : null,
            SelectedRange = new DisplayedRange { MinWavelength = rmin, MaxWavelength = rmax, ExcludedWavelengths = ExcludedWavelengths },
        };
    }

    /// <summary>List index of the layer whose optical properties are shown/copied.</summary>
    public int OpticalLayerIndex()
    {
        int idx = OpticalPropertiesLayerIndex;
        if (idx < 0 || idx >= Model.Layers.Count)
            idx = Model.Layers.Count - 1; // default: topmost film
        return idx;
    }

    /// <summary>Builds tab-delimited optical-property text (wavelength + n/k or e1/e2) at the given wavelengths (nm).</summary>
    public string BuildOpticalCopyText(double[] wavelengthsNm)
    {
        if (Model == null || Model.Layers.Count == 0 || wavelengthsNm == null || wavelengthsNm.Length == 0)
            return string.Empty;

        // As the n/k plot computes them: through the stack (a coupled layer or the EMA roughness reads its target), an
        // anisotropic layer by the direction plotted (all of them: the ordinary, then the extraordinary columns; a
        // biaxial layer's X, Y, then Z).
        int idx = OpticalLayerIndex();
        double[] n, k, nz = null, kz = null, ny = null, ky = null;
        try
        {
            if (Model.Layers[idx].Material is UniaxialModel uni)
            {
                if (OpticalPropertiesAxis == OpticalAxis.Z) (n, k, _) = uni.CalculateExtraordinaryOpticalConstants(wavelengthsNm);
                else if (OpticalPropertiesAxis == OpticalAxis.Y && uni.Biaxial) (n, k, _) = uni.CalculateYOpticalConstants(wavelengthsNm);
                else (n, k, _) = uni.CalculateOpticalConstants(wavelengthsNm);
                if (OpticalPropertiesAxis == OpticalAxis.Both || (OpticalPropertiesAxis == OpticalAxis.Y && !uni.Biaxial))
                {
                    (nz, kz, _) = uni.CalculateExtraordinaryOpticalConstants(wavelengthsNm);
                    if (uni.Biaxial) (ny, ky, _) = uni.CalculateYOpticalConstants(wavelengthsNm);
                }
            }
            else
            {
                if (Store.Count > 0)
                    Optimize.BindCrossSampleLayerCouplings(Store.Samples.Select(s => s.Model).ToList());
                (n, k) = ComputeLayerNkWithContext(Model, idx, wavelengthsNm);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"The optical constants of {Model.Layers[idx].Name} could not be computed: {ex.Message}", ex);
        }

        var (primary, secondary) = Services.UnitConverter.OpticalToDisplay(n, k);
        var (primaryZ, secondaryZ) = nz != null ? Services.UnitConverter.OpticalToDisplay(nz, kz) : (null, null);
        var (primaryY, secondaryY) = ny != null ? Services.UnitConverter.OpticalToDisplay(ny, ky) : (null, null);

        var sb = new System.Text.StringBuilder();
        sb.Append("Wavelength_").Append(Services.UnitConverter.WavelengthSuffix)
          .Append('\t').Append(Services.UnitConverter.PrimaryOpticalLabel)
          .Append('\t').Append(Services.UnitConverter.SecondaryOpticalLabel);
        if (primaryY != null)
            sb.Append('\t').Append(Services.UnitConverter.PrimaryOpticalLabel).Append(" (Y)")
              .Append('\t').Append(Services.UnitConverter.SecondaryOpticalLabel).Append(" (Y)");
        if (primaryZ != null)
            sb.Append('\t').Append(Services.UnitConverter.PrimaryOpticalLabel).Append(" (Z)")
              .Append('\t').Append(Services.UnitConverter.SecondaryOpticalLabel).Append(" (Z)");
        sb.AppendLine();

        for (int i = 0; i < wavelengthsNm.Length; i++)
        {
            double wlDisp = Services.UnitConverter.WavelengthToDisplay(wavelengthsNm[i]);
            sb.Append(wlDisp.ToString("G", System.Globalization.CultureInfo.InvariantCulture))
              .Append('\t').Append(Services.UnitConverter.Format(primary[i]))
              .Append('\t').Append(Services.UnitConverter.Format(secondary[i]));
            if (primaryY != null)
                sb.Append('\t').Append(Services.UnitConverter.Format(primaryY[i]))
                  .Append('\t').Append(Services.UnitConverter.Format(secondaryY[i]));
            if (primaryZ != null)
                sb.Append('\t').Append(Services.UnitConverter.Format(primaryZ[i]))
                  .Append('\t').Append(Services.UnitConverter.Format(secondaryZ[i]));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>The measured wavelength grid (nm), or null when no data is loaded.</summary>
    public double[] MeasuredWavelengths =>
        MeasuredData?.Wavelengths is { Length: > 0 } w ? w
        : (MeasuredIntensity?.Wavelengths is { Length: > 0 } iw ? iw : null);

    private static double[] BuildOpticalGrid()
    {
        double lo = AnalysisDefaults.MinWavelength;
        double hi = AnalysisDefaults.MaxWavelength;
        return BuildGrid(lo, hi, 2.0);
    }

    public static double[] BuildGrid(double lo, double hi, double step)
    {
        if (hi <= lo || step <= 0) return new[] { lo };
        int count = (int)Math.Floor((hi - lo) / step) + 1;
        var grid = new double[count];
        for (int i = 0; i < count; i++)
            grid[i] = lo + i * step;
        return grid;
    }

    private static double[] BuildDefaultGrid() => BuildGrid(AnalysisDefaults.MinWavelength, AnalysisDefaults.MaxWavelength, AnalysisDefaults.WavelengthStep);

    // ---- Project save / open --------------------------------------------

    /// <summary>Writes a file through a temp file beside it, then moves that over the old file: a write that fails (a full
    /// disk, a locked file) leaves the old file as it was.</summary>
    private static void WriteFileReplacing(string filePath, byte[] bytes)
    {
        string temp = filePath + ".tmp";
        try
        {
            using (var fs = new System.IO.FileStream(temp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            System.IO.File.Move(temp, filePath, overwrite: true);
        }
        catch
        {
            try { System.IO.File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary><see cref="WriteFileReplacing(string, byte[])"/> for text (UTF-8, as File.WriteAllText writes it).</summary>
    private static void WriteFileReplacing(string filePath, string text) =>
        WriteFileReplacing(filePath, new System.Text.UTF8Encoding(false).GetBytes(text));

    public void SaveProject(string filePath)
    {
        var project = new ProjectData
        {
            Version = "1.1",   // the models' intensity-fit flag is the user's (see OpenProject)
            LastFileName = LastFileName,
            ActiveSampleIndex = Store.Count > 0 ? Store.ActiveSampleIndex : 0,
            FitAngleEnabled = FitAngleEnabled,
            OpticalPropertiesLayerIndex = OpticalPropertiesLayerIndex,
            LastFitMse = _lastOutcome?.Mse ?? double.NaN,
            LastFitParameters = _lastOutcome?.Parameters.Select(p => new ProjectParam { Name = p.Name, Value = p.Value }).ToList() ?? new(),
            MsaHistory = MsaHistory.ToList(),
            MuellerText = CurrentMueller != null ? MuellerFile.Write(CurrentMueller) : null,   // the matrix, not only its N, C, S
            BacksideBeforeStraightThrough = _beforeStraightThrough?.Backside,
            TransmissionBeforeStraightThrough = _beforeStraightThrough?.Transmission,
        };

        if (IsSystemMode)
        {
            project.SystemAnalysis = CaptureSystemProject();
        }
        else if (Store.Count > 0)
        {
            foreach (var s in Store.Samples)
                project.Samples.Add(new ProjectSample
                {
                    Label = s.Label,
                    FileName = s.FileName,
                    IsSelected = s.IsSelected,
                    DataType = s.DataType,
                    Data = s.Data,
                    MuellerText = s.Data?.Mueller != null ? MuellerFile.Write(s.Data.Mueller) : null,   // the data don't save their matrix
                    Intensity = s.Intensity,
                    ModelJson = JsonConvert.SerializeObject(s.Model ?? new ModelObject(), ModelJsonSettings),
                    IncludeInFit = s.IncludeInFit,
                    FitWeightPercent = s.FitWeightPercent,
                });
        }
        else
        {
            project.Samples.Add(new ProjectSample
            {
                Label = LastFileName,
                FileName = LastFileName,
                IsSelected = true,
                DataType = SampleDataType.Ellipsometry,
                Data = MeasuredData,
                ModelJson = JsonConvert.SerializeObject(Model, ModelJsonSettings),
            });
        }

        WriteFileReplacing(filePath, JsonConvert.SerializeObject(project, Formatting.Indented));
    }

    public void OpenProject(string filePath)
    {
        var json = System.IO.File.ReadAllText(filePath);
        var project = JsonConvert.DeserializeObject<ProjectData>(json);
        if (project?.SystemAnalysis != null)
        {
            if (DeferLoad(() => OpenProject(filePath))) return;   // read again once the running fit has ended
            OpenSystemProject(project);
            SetResetCursor(-1);
            if (double.IsNaN(project.LastFitMse)) LastFitCleared?.Invoke(this, EventArgs.Empty);   // the last fit was other data's
            NewModelLoaded?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (project == null || project.Samples.Count == 0) return;

        // Everything is read first: a project that can't be read (a material of a newer FS Studio) leaves the analysis
        // as it was.
        var models = project.Samples.Select(s =>
        {
            var m = JsonConvert.DeserializeObject<ModelObject>(s.ModelJson, ModelJsonSettings) ?? new ModelObject();
            m.AnchorRoughnessToLayerBelow();   // heal stale roughness coupling from older project saves
            return m;
        }).ToList();
        if (project.Samples.Any(s => s.DataType != SampleDataType.Ellipsometry && s.Intensity == null))
            throw new System.IO.InvalidDataException("A reflectance or transmittance sample in the project has no data.");
        var mueller = string.IsNullOrEmpty(project.MuellerText) ? null
            : MuellerFile.Parse(project.MuellerText) ?? throw new System.IO.InvalidDataException("The project's Mueller matrix measurement could not be read.");
        if (DeferLoad(() => OpenProject(filePath))) return;   // read again once the running fit has ended

        // The previous analysis goes: its samples and multi-sample record, its map or dynamic series (and their fit
        // results), System Model mode, the Mueller view, the model curves, comparisons, history and last fit.
        Store.Clear();   // the project brings its own model and fit flags (nothing to fix on the old model)
        _msaFitInMultiSample = false;
        MsaFixedKeys = null;
        ClearMap();
        ClearGeneratedCurves();
        ClearNkComparisonsSilently();
        History.Clear();
        SetResetCursor(-1);
        ForgetLastFit();

        bool useStore = project.Samples.Count > 1 || project.Samples[0].DataType != SampleDataType.Ellipsometry;
        if (useStore)
        {
            for (int i = 0; i < project.Samples.Count; i++)
            {
                var s = project.Samples[i];
                if (s.DataType == SampleDataType.Ellipsometry)
                {
                    // a Mueller matrix measurement's N, C, S get their matrix back (a fit to its elements needs it)
                    if (s.Data != null && !string.IsNullOrEmpty(s.MuellerText)) MuellerFile.Parse(s.MuellerText)?.Relink(s.Data);
                    Store.AddSample(s.Data, s.FileName ?? s.Label ?? string.Empty, models[i]);
                }
                else
                    Store.AddIntensitySample(s.Intensity, s.FileName ?? s.Label ?? string.Empty, models[i]);

                var entry = Store.Samples[^1];
                entry.IsSelected = s.IsSelected;
                entry.IncludeInFit = s.IncludeInFit;
                entry.FitWeightPercent = s.FitWeightPercent;
                if (!string.IsNullOrEmpty(s.Label)) entry.Label = s.Label;   // its own name (a map point's position), not the file's
            }

            int idx = Math.Clamp(project.ActiveSampleIndex, 0, Store.Count - 1);
            Store.ActiveSampleIndex = idx;
            MeasuredData = Store.ActiveSample?.Data;
            Model = Store.ActiveSample?.Model ?? new ModelObject();
        }
        else
        {
            MeasuredData = project.Samples[0].Data;
            Model = models[0];
        }

        LastFileName = project.LastFileName ?? string.Empty;
        FitAngleEnabled = project.FitAngleEnabled;
        OpticalPropertiesLayerIndex = project.OpticalPropertiesLayerIndex;
        MsaHistory.Clear();
        if (project.MsaHistory != null) MsaHistory.AddRange(project.MsaHistory);

        // Intensity (R/T) data is fit when present, unless the saved model said otherwise. Projects before 1.1 predate
        // the flag (it reads off), so their intensity samples are fit.
        if (HasIntensitySamples && !IntensityFitEnabled && (string.IsNullOrEmpty(project.Version) || project.Version == "1.0"))
            SetIntensityFitEnabled(true);

        // The fit as saved: the active dataset's window and unticked LEDs (the data carries them from its last fit).
        var range = MeasuredData?.SelectedRange ?? Store.ActiveSample?.Intensity?.SelectedRange;
        ExcludedWavelengths = range?.ExcludedWavelengths?.ToList() ?? new List<double>();
        bool window = range != null && double.IsFinite(range.MinWavelength) && double.IsFinite(range.MaxWavelength)
                      && range.MaxWavelength > range.MinWavelength;
        if (window)
        {
            VisibleRangeMin = range.MinWavelength;
            VisibleRangeMax = range.MaxWavelength;
        }

        // A Mueller matrix measurement comes back with its matrix view (its N, C, S are the project's data): in a
        // multi-sample project the active sample's (each sample brought its own, above).
        mueller = MeasuredData?.Mueller ?? mueller;
        if (mueller != null)
        {
            _muellerModelChoice = null;
            MuellerPolarizerFit = null;
            MuellerWaveplateFit = null;
            MuellerWaveplateAxisDispersion = false;
            CurrentMueller = mueller;
            if (MeasuredData is { Mueller: null }) mueller.Relink(MeasuredData);   // its N, C, S get their matrix back
        }

        // The project's modeling and geometry are its own: what its model says is the choice for its kind of data.
        _dataIsMueller = MeasuredData != null ? MeasuredData.Mueller != null : null;
        _modelingChoice = _dataIsMueller is { } kind && Model.MuellerModeling != kind ? Model.MuellerModeling : null;
        _beforeStraightThrough = MeasuredData?.Mueller is { IsStraightThrough: true } && project.BacksideBeforeStraightThrough is { } backside
            ? (backside, project.TransmissionBeforeStraightThrough ?? false) : null;

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        ModelChanged?.Invoke(this, EventArgs.Empty);
        NewModelLoaded?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        if (mueller != null)
        {
            MuellerChanged?.Invoke(this, EventArgs.Empty);
            if (IsElementMode) GenerateElement();
        }

        if (!double.IsNaN(project.LastFitMse))
        {
            var pars = project.LastFitParameters.Select(p => (p.Name, p.Value)).ToList();
            var outcome = new FitOutcome(true, project.LastFitMse, pars);
            _lastOutcome = outcome;
            FitCompleted?.Invoke(this, outcome);
        }

        if (window) RequestVisibleRange(VisibleRangeMin, VisibleRangeMax);   // the plots zoom to the saved fit window
        _ = GenerateAsync();
    }
}
