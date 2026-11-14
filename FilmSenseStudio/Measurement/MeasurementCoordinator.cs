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
    }

    public DynamicSeries Dynamic { get; } = new();

    // ---- Live per-point auto-fit (active only when a model is loaded during a scan) -----
    private int _liveFitInFlight;                       // Interlocked guard: 1 while a fit runs
    private readonly object _liveFitGate = new();
    private List<string> _liveFitNames;                 // model-param names (+ "Fit Diff"); established on first fit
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
            _session.LoadMeasuredBytes(bytes, "Measurement");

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
    public void BeginDynamic()
    {
        Dynamic.Clear();
        lock (_liveFitGate) { _liveFitNames = null; _liveFitSeries.Clear(); _liveFitCount = 0; }
        _liveFitInFlight = 0;
        IsCapturing = true;
        _streamLogged = false;
        _lastLiveRebuildTick = 0;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>
    /// Captures the wavelength grid, LED lineshapes and nominal AOI once for the scan, so the live
    /// stream (which carries no nm values) can be rebuilt into a dataset in memory. Reuses the
    /// session's already-loaded data when present; otherwise takes a single measurement and parses its
    /// "Save External" file WITHOUT overwriting the session's MeasuredData. Best-effort: on failure the
    /// builder falls back to parsing wavelengths from the LED labels.
    /// </summary>
    public async Task CaptureDynamicGridAsync(CancellationToken ct = default)
    {
        _wavelengths = null;
        _lineshapes = null;
        _nominalAoi = 65.0;

        // Prefer the wavelengths/lineshapes already loaded in the session (e.g. a prior measurement).
        var existing = _session.MeasuredData;
        if (existing is { Wavelengths.Length: > 0 })
        {
            _wavelengths = existing.Wavelengths;
            _lineshapes = existing.LedLineshapes;
            if (existing.AnglesOfIncidence.Count > 0) _nominalAoi = existing.AnglesOfIncidence[0];
            return;
        }

        try
        {
            if (!await _api.SingleMeasurementAsync(ct)) return;
            var bytes = await _api.SaveSingleMeasurementExternalAsync(ct);
            if (bytes is not { Length: > 0 }) return;

            // Parse the bytes directly so we DON'T disturb the session's MeasuredData.
            var single = FsDataParser.OpenText(System.Text.Encoding.UTF8.GetString(bytes));
            if (single is { Wavelengths.Length: > 0 })
            {
                _wavelengths = single.Wavelengths;
                _lineshapes = single.LedLineshapes;
                if (single.AnglesOfIncidence.Count > 0) _nominalAoi = single.AnglesOfIncidence[0];
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Dynamic grid capture (single measurement) failed; will infer wavelengths from LED labels: {ex.Message}");
        }
    }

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
    }

    /// <summary>Stops accumulating streamed points into the measurement series.</summary>
    public void EndDynamicCapture() => IsCapturing = false;

    /// <summary>
    /// Loads the FULL dynamic acquisition into the analysis session. The series is rebuilt IN MEMORY
    /// from the streamed parameters (<see cref="DynamicSeries"/>) so we never depend on the instrument's
    /// "Save External" file - which on the FS-8 comes back as unparseable BINARY. The binary save is
    /// only attempted as a last resort if nothing was streamed (and it fails gracefully on binary).
    /// </summary>
    public async Task<bool> LoadDynamicIntoAnalysisAsync(CancellationToken ct = default)
    {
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

            // Points DID stream but couldn't be assembled - do NOT fall through to the binary Save-External
            // (it returns "Film_Sense_Dyn_Bin_Data", unparseable on the FS-8, which only confuses). Report.
            AppLog.Warn($"Dynamic: {snapshot.Times.Length} points streamed but no dataset could be built. " +
                        $"Stream params: {string.Join(", ", snapshot.Values.Keys)}");
            return false;
        }

        // Fallback ONLY when nothing streamed: try the instrument's saved file (binary on FS-8 -> will throw,
        // caught by the caller, but ASCII Film_Sense_Dyn_Data still works for older instruments).
        var bytes = await _api.SaveDynamicMeasurementsExternalAsync(ct);
        if (bytes is not { Length: > 0 }) return false;
        _session.LoadMeasuredBytes(bytes, "Dynamic");
        return true;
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
                        _liveFitNames = new List<string>(values.Keys) { "Fit Diff" };
                        foreach (var nm in _liveFitNames) _liveFitSeries[nm] = new List<double>();
                    }
                    foreach (var nm in _liveFitNames)
                    {
                        double val = nm == "Fit Diff" ? mse : (values.TryGetValue(nm, out var x) ? x : double.NaN);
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
