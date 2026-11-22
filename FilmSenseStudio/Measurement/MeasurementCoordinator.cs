using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.Measurement;

/// <summary>Result of a single acquisition: returned parameters and the raw data-file bytes.</summary>
public sealed record SingleAcquisition(IReadOnlyList<FsParameter> Parameters, byte[]? DataBytes);

/// <summary>
/// Bridges the instrument (<see cref="IFsApiService"/>) to the <see cref="AnalysisSession"/>:
/// runs single/dynamic acquisitions, pulls the resulting data via "Save External", loads it into
/// the analysis pipeline, and accumulates a live <see cref="DynamicSeries"/> for plotting/stats.
/// </summary>
public sealed class MeasurementCoordinator
{
    private readonly IFsApiService _api;
    private readonly AnalysisSession _session;

    // Wavelength grid / lineshapes / AOI captured once at the start of a dynamic scan, used to rebuild
    // the live dataset in memory (the stream itself carries no nm values).
    private double[] _wavelengths;
    private List<LedLineshape> _lineshapes;
    private double _nominalAoi = 65.0;

    // Live-point rebuild throttle + first-point logging.
    private DispatcherQueue _dispatcher;
    private long _lastLiveRebuildTick;
    private bool _streamLogged;

    /// <summary>Minimum interval between live current-point rebuilds (ms), so a fast stream can't flood the UI thread.</summary>
    private const long LiveRebuildIntervalMs = 350;

    public MeasurementCoordinator(IFsApiService api, AnalysisSession session)
    {
        _api = api;
        _session = session;
        _api.DynamicPointReceived += OnDynamicPointReceived;
        // A new Single Point or map: the last Real Time run's points go too (the Statistics and Dynamic tiles and the
        // Real Time point count show them). A Real Time start has cleared them already (BeginDynamic).
        _session.ClearedForNewMeasurement += (_, _) => { if (!IsCapturing) ResetDynamicSeries(); };
        // The next connection may be another instrument: measure its grid again (a calibration on this connection calls
        // ForgetInstrumentGrid).
        _api.ConnectionStateChanged += (_, s) => { if (s != FsConnectionState.Connected) _instrumentGrid = null; };
    }

    /// <summary>The connected instrument's own grid (wavelengths, LED lineshapes, nominal AOI), from a single measurement
    /// on this connection. A Real Time stream carries no nm values, so its points are rebuilt with this. Loaded data is
    /// never used for it: it may be a file from another instrument, or a Fast Mode run, whose file holds only the LEDs
    /// that run scanned.</summary>
    private volatile InstrumentGrid? _instrumentGrid;

    private sealed record InstrumentGrid(double[] Wavelengths, List<LedLineshape> Lineshapes, double Aoi);

    /// <summary>The connected instrument's measurement wavelengths (nm), once known on this connection; empty until then.</summary>
    public double[] InstrumentWavelengths => _instrumentGrid?.Wavelengths ?? Array.Empty<double>();

    /// <summary>A calibration ran on this connection (new LED lineshapes, or a System/Off-Sample Calibration's angle): the
    /// next Real Time start measures the grid again instead of reusing the one from before it.</summary>
    public void ForgetInstrumentGrid() => _instrumentGrid = null;

    /// <summary>Keeps a single measurement's grid as the instrument's (a full, finite grid only).</summary>
    private void RememberGrid(EllipsometryData? single)
    {
        if (single is not { Wavelengths: { Length: > 0 } w } || single.DynamicTimes is { Length: > 1 }) return;
        if (!w.All(double.IsFinite)) return;
        _instrumentGrid = new InstrumentGrid(w, single.LedLineshapes,
            single.AnglesOfIncidence.Count > 0 ? single.AnglesOfIncidence[0] : 65.0);
    }

    public DynamicSeries Dynamic { get; } = new();

    // ---- Live per-point auto-fit (active only when a model is loaded during a scan) -----
    private int _liveFitInFlight;                       // Interlocked guard: 1 while a fit runs
    private readonly object _liveFitGate = new();
    private List<string> _liveFitNames;                 // model-param names (+ "RMSE"); established on first fit
    private readonly Dictionary<string, List<double>> _liveFitSeries = new(StringComparer.Ordinal);
    private int _liveFitCount;

    /// <summary>Raised (on a background thread) when a new live per-point fit result is appended.</summary>
    public event EventHandler LiveFitUpdated;

    /// <summary>Per-point live MODEL-PARAMETER fit results (+ MSE) accumulated during the active scan, or
    /// null when none yet. Shaped like the analysis batch results so the Dynamic tab can list/plot them.</summary>
    public AnalysisSession.DynamicAnalysisResults LiveFitResults
    {
        get
        {
            lock (_liveFitGate)
            {
                if (_liveFitNames == null || _liveFitCount == 0) return null;
                var series = new Dictionary<string, double[]>(StringComparer.Ordinal);
                foreach (var nm in _liveFitNames) series[nm] = _liveFitSeries[nm].ToArray();
                return new AnalysisSession.DynamicAnalysisResults(
                    new List<string>(_liveFitNames), series, _liveFitCount);
            }
        }
    }

    /// <summary>Measurement wavelengths (nm) of the active dynamic scan (captured at start); empty until set.</summary>
    public double[] Wavelengths => _wavelengths ?? Array.Empty<double>();

    /// <summary>LED lineshapes parallel to <see cref="Wavelengths"/> (captured at start); may be null.</summary>
    public List<LedLineshape> Lineshapes => _lineshapes;

    /// <summary>Nominal angle of incidence (deg) of the active dynamic scan.</summary>
    public double NominalAoi => _nominalAoi;

    /// <summary>
    /// True only while a dynamic *measurement* is recording. Live-alignment also streams dynamic
    /// points (via Fast Mode), but those must not be accumulated into the measurement series.
    /// </summary>
    public bool IsCapturing { get; private set; }

    /// <summary>The run being recorded uses Fast Mode: the FS-1 streams nothing during it, and the points arrive at Stop.</summary>
    public bool IsFastModeRun { get; private set; }

    /// <summary>A Fast Mode run's progress as the instrument reports it ("12,345 points in 0:06 …"), or null.</summary>
    public string? FastModeProgress { get; private set; }

    /// <summary>Raised when <see cref="FastModeProgress"/> changes (on the UI thread).</summary>
    public event EventHandler? FastModeProgressChanged;

    public void ReportFastModeProgress(string? text)
    {
        if (text == FastModeProgress) return;
        FastModeProgress = text;
        FastModeProgressChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stop is fetching and loading the run that just ended (a reconnect, the whole-run transfer): the views
    /// stay on its live view until it is in.</summary>
    public bool IsLoadingRun { get; set; }

    /// <summary>Latest parameters reported by the instrument (single or dynamic).</summary>
    public event EventHandler<IReadOnlyList<FsParameter>>? Measured;

    public IReadOnlyList<FsParameter> LastParameters { get; private set; } = Array.Empty<FsParameter>();

    /// <summary>
    /// Runs a single measurement: sets acquisition time and model, triggers the measurement, pulls
    /// the captured data file ("Single Measurement Save External", cmd 44), loads it into the
    /// analysis session, and returns the parameters together with the raw data-file bytes.
    /// </summary>
    public async Task<SingleAcquisition> AcquireSingleAsync(
        int? modelIndex,
        double acqSeconds,
        CancellationToken ct = default)
    {
        if (acqSeconds > 0)
            await _api.SetAcquisitionTimeAsync((float)acqSeconds, ct);
        if (modelIndex is int idx && idx >= 0)
            await _api.SetModelAsync(idx, ct);

        bool ok = await _api.SingleMeasurementAsync(ct);
        if (!ok) return new SingleAcquisition(Array.Empty<FsParameter>(), null);

        var bytes = await _api.SaveSingleMeasurementExternalAsync(ct);
        if (IsStaleInstrumentMap(bytes)) throw new InvalidOperationException(StaleInstrumentMapMessage);
        if (bytes is { Length: > 0 })
        {
            _session.LoadMeasuredBytes(bytes, "Measurement");
            RememberGrid(_session.MeasuredData);   // the next Real Time start reuses this instrument's grid
        }

        var parms = await _api.GetParmsAsync(ct);
        LastParameters = parms;
        Measured?.Invoke(this, parms);

        // Auto-Fit: fit the model currently in the Analysis window to the new data.
        if (AnalysisSettings.Current.AutoFit && bytes is { Length: > 0 } && (_session.Model?.Layers.Count ?? 0) > 0)
        {
            try
            {
                await _session.FitAsync(_session.VisibleRangeMin, _session.VisibleRangeMax);
            }
            catch
            {
                // Auto-fit is best-effort; ignore fit failures here.
            }
        }

        return new SingleAcquisition(parms, bytes);
    }

    /// <summary>
    /// After a single measurement (cmd 13), "Save Single Measurement External" (cmd 44) returned the instrument's
    /// own last map instead: the FS-1 writes its map whenever it holds one (SaveDataFile's hasTrans), and only its
    /// own Measure button (or opening a data file) clears that; cmd 13 measures without clearing it.
    /// </summary>
    public static bool IsStaleInstrumentMap(byte[]? bytes)
    {
        ReadOnlySpan<byte> tag = "Film_Sense_TranslationData"u8;
        return bytes is { Length: > 0 } && bytes.AsSpan().StartsWith(tag);
    }

    public const string StaleInstrumentMapMessage =
        "The instrument sent back the map from its own last scan instead of this measurement (it keeps that map " +
        "until its own Measure button is pressed). On the instrument's web page, set Scan Pattern to (none) and press " +
        "Measure once, then measure again here.";

    /// <summary>Prepares for a dynamic run (clears the series, starts capturing); does not start acquisition.</summary>
    public void BeginDynamic(bool fastMode = false)
    {
        _liveFitInFlight = 0;
        IsFastModeRun = fastMode;
        IsCapturing = true;
        _streamLogged = false;
        _lastLiveRebuildTick = 0;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        ResetDynamicSeries();   // last: the views redraw it empty, already in live mode
    }

    /// <summary>Drops the series and its live fits; the live fits first, since the series' Updated makes the views re-read both.</summary>
    private void ResetDynamicSeries()
    {
        lock (_liveFitGate) { _liveFitNames = null; _liveFitSeries.Clear(); _liveFitCount = 0; }
        Dynamic.Clear();
    }

    /// <summary>
    /// Sets the wavelength grid, LED lineshapes and nominal AOI for the scan, so the live stream (which carries no nm
    /// values) can be rebuilt into a dataset in memory: the instrument's own grid from this connection (a Single Point
    /// measured here, or this capture's earlier measurement), or else one single measurement now, parsed WITHOUT
    /// touching the session's data. Best-effort: on failure the builder falls back to the LED labels.
    /// </summary>
    public async Task CaptureDynamicGridAsync(CancellationToken ct = default)
    {
        _wavelengths = null;
        _lineshapes = null;
        _nominalAoi = 65.0;
        HasExactGrid = false;

        if (_instrumentGrid is null)
        {
            try
            {
                // With a scan pattern selected on the instrument, cmd 13 runs its whole map (Single Point guards the same way).
                if (_api.Api2Info?.SupportsStage == true) await _api.SetScanPatternAsync(0, ct);
                if (await _api.SingleMeasurementAsync(ct)
                    && await _api.SaveSingleMeasurementExternalAsync(ct) is { Length: > 0 } bytes
                    && !IsStaleInstrumentMap(bytes))
                    RememberGrid(FsDataParser.OpenText(System.Text.Encoding.UTF8.GetString(bytes)));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Dynamic grid capture (single measurement) failed; will infer wavelengths from LED labels: {ex.Message}");
            }
        }

        if (_instrumentGrid is { } grid)
        {
            _wavelengths = grid.Wavelengths;
            _lineshapes = grid.Lineshapes;
            _nominalAoi = grid.Aoi;
            HasExactGrid = true;
        }
    }

    /// <summary>The scan's grid is the instrument's measured one (with its LED lineshapes), not wavelengths inferred from
    /// the stream's LED labels: without it, Stop loads the instrument's own copy of the run, which carries them.</summary>
    public bool HasExactGrid { get; private set; }

    /// <summary>
    /// Overrides the dynamic wavelength grid / lineshapes / AOI directly, instead of capturing them from a
    /// measurement. Used by the software simulator, which supplies the exact grid its model-driven frames
    /// were generated at, so the live rebuild maps "W{i}" labels to the right wavelengths.
    /// </summary>
    public void SetDynamicGrid(double[] wavelengths, List<LedLineshape> lineshapes = null, double aoiDeg = 65.0)
    {
        _wavelengths = wavelengths;
        _lineshapes = lineshapes;
        _nominalAoi = aoiDeg;
        HasExactGrid = true;
    }

    /// <summary>Stops accumulating streamed points into the measurement series.</summary>
    public void EndDynamicCapture() => IsCapturing = false;

    /// <summary>
    /// Loads the FULL dynamic acquisition into the analysis session. The series is rebuilt IN MEMORY
    /// from the streamed parameters (<see cref="DynamicSeries"/>) so we never depend on the instrument's
    /// "Save External" file - which on the FS-8 comes back as unparseable BINARY. The binary save is
    /// only attempted as a last resort if nothing was streamed (and it fails gracefully on binary).
    /// </summary>
    /// <param name="preferInstrument">Load the instrument's copy of the run first, and the streamed points only if that
    /// fails: the session dropped mid-run, so the stream may have stopped before the run did.</param>
    /// <param name="allowInstrument">False: never the instrument's copy (it may hold another program's run).</param>
    public async Task<bool> LoadDynamicIntoAnalysisAsync(bool preferInstrument = false, bool allowInstrument = true, CancellationToken ct = default)
    {
        if (!allowInstrument) preferInstrument = false;
        if (preferInstrument && await LoadInstrumentCopyAsync(quiet: true, ct)) return true;

        var snapshot = Dynamic.GetSnapshot();
        if (snapshot.Times.Length > 0)
        {
            var data = DynamicDataBuilder.BuildFromSnapshot(
                snapshot, _wavelengths, _lineshapes, _nominalAoi, latestPointOnly: false);
            if (data != null)
            {
                // Load as a selectable time series: the full series is retained and a single time-point
                // slice becomes the active fit target, so the user can pick + fit ANY point after Stop.
                _session.LoadDynamicSeries(data, "Dynamic");
                return true;
            }

            AppLog.Warn($"Dynamic: {snapshot.Times.Length} points streamed but no dataset could be built; loading the instrument's copy. " +
                        $"Stream params: {string.Join(", ", snapshot.Values.Keys)}");
        }

        // Nothing streamed (Fast Mode never streams) or it couldn't be assembled: the whole run in one transfer.
        return allowInstrument && !preferInstrument && await LoadInstrumentCopyAsync(quiet: false, ct);
    }

    /// <summary>The whole run from the instrument in one transfer (cmd 46, "Save Dynamic Measurements External": binary
    /// on the FS-8, which <see cref="AnalysisSession.LoadMeasuredBytes"/> parses), instead of a round trip per point.</summary>
    /// <param name="quiet">A failure returns false (logged) instead of throwing, so another source can be tried.</param>
    private async Task<bool> LoadInstrumentCopyAsync(bool quiet, CancellationToken ct)
    {
        try
        {
            var bytes = await _api.SaveDynamicMeasurementsExternalAsync(ct);
            if (bytes is not { Length: > 0 }) return false;
            AppLog.Info($"Dynamic: loaded the instrument's copy of the run ({bytes.Length:N0} bytes).");
            // Parsed off the UI thread (a long run is tens of MB), then loaded on it.
            var data = await Task.Run(() => FsDataParser.IsBinaryDynamic(bytes)
                ? FsDataParser.OpenDynamicBinary(bytes)
                : FsDataParser.OpenText(System.Text.Encoding.UTF8.GetString(bytes)));
            if (data == null) return false;
            if (data.DynamicTimes is { Length: > 1 }) _session.LoadDynamicSeries(data, "Dynamic");
            else _session.LoadMeasuredData(data, "Dynamic");
            return true;
        }
        catch (Exception ex) when (quiet)
        {
            AppLog.Warn($"Dynamic: the instrument's copy of the run didn't load ({ex.Message}); using the streamed points.");
            return false;
        }
    }

    private void OnDynamicPointReceived(object? sender, FsDynamicPoint point)
    {
        if (!IsCapturing) return; // Ignore alignment-mode streaming.
        Dynamic.Add(point);
        LastParameters = point.Parameters;
        Measured?.Invoke(this, point.Parameters);

        UpdateLiveCurrentPoint();
    }

    /// <summary>
    /// Throttled rebuild of the CURRENT-point spectrum from the in-memory stream, pushed to the session on
    /// the UI thread so the user can fit the current point mid-scan. Logs the streamed param names and the
    /// resolved LED→wavelength mapping once per scan (first point) so the mapping can be verified.
    /// </summary>
    private void UpdateLiveCurrentPoint()
    {
        long now = Environment.TickCount64;
        bool firstPoint = !_streamLogged;
        if (!firstPoint && now - _lastLiveRebuildTick < LiveRebuildIntervalMs) return;
        _lastLiveRebuildTick = now;

        var snapshot = Dynamic.GetSnapshot();
        if (snapshot.Times.Length == 0) return;

        // Log the streamed parameter names ONCE per scan, BEFORE building, so the names are captured even
        // when the build yields no spectrum (e.g. a model-driven run streams fit parameters, not Psi/Delta,
        // so BuildFromSnapshot finds no per-wavelength channel). This is the diagnostic that reveals whether
        // a run carried ellipsometric channels at all.
        if (firstPoint)
        {
            _streamLogged = true;
            var names = snapshot.Values.Keys.ToList();
            AppLog.Info($"Dynamic stream params ({names.Count}, model layers={_session.Model?.Layers.Count ?? 0}): {string.Join(", ", names)}");
        }

        EllipsometryData data;
        try
        {
            data = DynamicDataBuilder.BuildFromSnapshot(
                snapshot, _wavelengths, _lineshapes, _nominalAoi, latestPointOnly: true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Live dynamic-point rebuild failed", ex);
            return;
        }

        if (data == null) return;

        if (firstPoint)
            AppLog.Info($"Dynamic LED→wavelength mapping (inferred): [{string.Join(", ", data.Wavelengths)}] nm" +
                        $"  (exact grid {(_wavelengths is { Length: > 0 } ? "from single measurement" : "PARSED FROM LED LABELS - verify")})");
        // No grid captured: the live plots use the one parsed from the LED labels, when every label gave a wavelength.
        if (_wavelengths is not { Length: > 0 } && data.Wavelengths is { Length: > 0 } inferred && inferred.All(double.IsFinite))
            _wavelengths = inferred;

        // When a model is loaded, fit this latest point in the background (live results dropdown).
        TryLiveFit(data);

        var d = _dispatcher;
        if (d != null) d.TryEnqueue(() => _session.SetMeasuredData(data, "Dynamic (live)"));
        else _session.SetMeasuredData(data, "Dynamic (live)");
    }

    /// <summary>
    /// Fires a non-blocking single-point fit of the latest slice against a CLONE of the session model (the
    /// displayed model is never touched), accumulating per-point n/k/Thickness/MSE for the live results
    /// dropdown. Skipped when no model is loaded or a previous live fit is still running, so a slow fit can
    /// never stall the instrument stream.
    /// </summary>
    private void TryLiveFit(EllipsometryData slice)
    {
        var model = _session.Model;
        if (model == null || model.Layers.Count == 0) return;
        if (System.Threading.Interlocked.CompareExchange(ref _liveFitInFlight, 1, 0) != 0) return;

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var (values, mse) = AnalysisSession.FitSliceParams(slice, model, maxIter: 30);
                lock (_liveFitGate)
                {
                    if (_liveFitNames == null)
                    {
                        _liveFitNames = new List<string>(values.Keys) { "RMSE" };
                        foreach (var nm in _liveFitNames) _liveFitSeries[nm] = new List<double>();
                    }
                    foreach (var nm in _liveFitNames)
                    {
                        double val = nm == "RMSE" ? mse : (values.TryGetValue(nm, out var x) ? x : double.NaN);
                        _liveFitSeries[nm].Add(val);
                    }
                    _liveFitCount++;
                }
                LiveFitUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                AppLog.Error("Live per-point fit failed", ex);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _liveFitInFlight, 0);
            }
        });
    }
}
