#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using FilmSenseStudio.Services.StellarNet;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>One fitted LED in the wavelength-calibration results table.</summary>
public sealed class LedCalRow
{
    public required int LedNumber { get; init; }
    public required LedFitResult Fit { get; init; }
    public required Windows.UI.Color Color { get; init; }
    /// <summary>Fitted curve A·GE(λ)+B cached on the spectrometer axis (for the capture plot).</summary>
    public required double[] Curve { get; init; }

    /// <summary>Unit-amplitude fitted shape GE(λ) on the spectrometer axis, plus its support
    /// window and Σ GE² — the live overlay re-scales this to the streaming spectrum every frame
    /// (least-squares amplitude over the window) so the fit tracks LED intensity fluctuations.</summary>
    public required double[] UnitShape { get; init; }
    public required int WindowStart { get; init; }
    public required int WindowEnd { get; init; }
    public required double SumShapeSq { get; init; }

    /// <summary>Least-squares amplitude of this LED's fitted shape in a (background-corrected)
    /// live spectrum: amp = Σ y·GE / Σ GE² over the LED's window.</summary>
    public double TrackAmplitude(double[] y)
    {
        if (SumShapeSq <= 0 || y.Length != UnitShape.Length) return 0;
        double s = 0;
        for (int p = WindowStart; p <= WindowEnd; p++) s += y[p] * UnitShape[p];
        return Math.Max(0, s / SumShapeSq);
    }

    public string Label => $"LED {LedNumber}";
    public string PText => Fit.Shape.P.ToString("F2");
    public string WText => Fit.Shape.W.ToString("F2");
    public string ELText => Fit.Shape.E_L.ToString("F2");
    public string ERText => Fit.Shape.E_R.ToString("F2");
    public string EL2Text => Fit.Shape.E_L2.ToString("F3");
    public string ER2Text => Fit.Shape.E_R2.ToString("F3");
    public string SText => Fit.Shape.S.ToString("+0.000;-0.000");
    public string FitDiffText => Fit.Amplitude > 0 && double.IsFinite(Fit.FitDiff)
        ? Fit.FitDiff.ToString("F2") : "-";
    public string StatusGlyph => Fit.Ok && Fit.Warning == null ? "" : "";   // check / warning glyph
    public string StatusTip => Fit.Warning ?? "Fit OK";
}

/// <summary>
/// Factory Setup → Wavelength Calibration. Owns the StellarNet spectrometer for the lifetime of
/// the tool view (opened in InitializeAsync, disposed in CleanupAsync — the hardware never
/// outlives the page), streams a live spectrum, and runs the per-LED calibration sequence over
/// the instrument's legacy cal service (port 4010, via the shared IFsApiService):
/// one dark for the whole run (dark state → 5 scans keep-last → all LEDs (state 10) → 10 flush scans), then per
/// LED: on → 2 scans keep-last → all LEDs → 10 flush scans → dark-subtract → lineshape fit.
/// An alternative Continuous mode (<see cref="CalModeIndex"/> = 1) keeps the same dark, then
/// leaves the LEDs on in the normal operating state (cal state 10, every wavelength running),
/// averages a configurable number of frames, and fits every LED from that mean spectrum.
/// The procedure replicates the original factory tool (CDemo.cpp) EXACTLY, timing included, and
/// is regression-locked to a recorded factory cal (fwdtest wvlcal). Real hardware only: the spectrometer hard-errors when
/// the SDK or device is missing, and the sequence requires a live FS connection.
/// </summary>
public sealed partial class WavelengthCalibrationViewModel : ObservableObject
{
    // Live spectrum in white (user: the red LED curves were interfering with a red spectrum trace).
    private static readonly Windows.UI.Color LiveColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    // Model/fit curves are white, matching the standard ellipsometry generated-vs-measured plots
    // (GraphsViewModel.GeneratedColor).
    private static readonly Windows.UI.Color FitColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    /// <summary>Approximate visible color of an LED from its peak wavelength — the per-LED curves
    /// read like the LEDs themselves. UV renders violet; the two IR LEDs render as grays (user:
    /// representative — the eye can't see them — and differentiated from the deep-red 735 nm LED;
    /// charcoal instead of true black so the 944 nm curve stays visible on the dark plot).</summary>
    private static Windows.UI.Color LedColorFor(double nm)
    {
        double r, g, b;
        if (nm < 380) { r = 0.55; g = 0.10; b = 0.85; }               // UV -> violet
        else if (nm < 440) { r = (440 - nm) / 60.0 * 0.55; g = 0; b = 1; }
        else if (nm < 490) { r = 0; g = (nm - 440) / 50.0; b = 1; }   // blue -> cyan
        else if (nm < 510) { r = 0; g = 1; b = (510 - nm) / 20.0; }   // cyan -> green
        else if (nm < 580) { r = (nm - 510) / 70.0; g = 1; b = 0; }   // green -> yellow
        else if (nm < 645) { r = 1; g = (645 - nm) / 65.0; b = 0; }   // yellow -> red
        else if (nm <= 700) { r = 1; g = 0; b = 0; }                  // red
        else if (nm <= 800) { r = 0.72; g = 0; b = 0; }               // deep red (735 nm LED)
        else if (nm <= 900) { r = g = b = 0.70; }                     // near-IR (851 nm) -> gray
        else { r = g = b = 0.42; }                                    // IR (944 nm) -> charcoal
        return Windows.UI.Color.FromArgb(255, (byte)(255 * r), (byte)(255 * g), (byte)(255 * b));
    }

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly IFsApiService _fs = AppServices.FsApi;

    private ISpectrumSource? _spec;
    private CancellationTokenSource? _liveCts;
    private Task? _liveTask;
    private CancellationTokenSource? _seqCts;
    private bool _plotBusy;
    private int _settingsRevision;

    /// <summary>After a successful Continuous cal the capture-breakdown plot is HELD: the
    /// finally-block skips the live restart once so the first live frame doesn't immediately
    /// erase it. Any settings change, background capture, or the next calibration resumes the
    /// live view (all of those paths call StartLive unconditionally).</summary>
    private bool _holdPlot;

    /// <summary>The Continuous breakdown's captured-frame series + final average, kept so the
    /// held plot can re-render when Normalize / Raw frames / Load previous cal change what
    /// overlays it.</summary>
    private List<PlotSeries>? _breakdownFrames;
    private double[]? _breakdownAverage;

    /// <summary>Renders the held Continuous breakdown: the frame average plus the fitted
    /// lineshapes, in counts on one axis ("Raw frames" adds the individual captured frames).
    /// With Normalize checked, the fitted (and any loaded-cal) curves draw ÷ amplitude on the
    /// secondary axis instead — normalized curves appear on Y2 only when a calibration is done
    /// AND the checkbox is checked (user design; the always-on Y2 overlay was too hard to
    /// read).</summary>
    private void PushContinuousBreakdown(double[] axis)
    {
        if (_breakdownFrames == null || _breakdownAverage == null) return;
        var series = new List<PlotSeries>();
        if (ShowRawFrames) series.AddRange(_breakdownFrames);
        series.Add(new PlotSeries
        {
            X = axis, Y = _breakdownAverage, Name = $"Average of {_breakdownFrames.Count}",
            Color = LiveColor, Thickness = 2.2, YAxisId = "Primary", YAxisLabel = "Counts",
        });
        bool norm = NormalizePlot;

        if (ShowFits)
        {
            foreach (var r in Results)
            {
                if (r.Curve.Length != axis.Length) continue;
                double[] y = r.Curve;
                if (norm && r.Fit.Amplitude > 0)
                {
                    // Unit amplitude (A·GE ÷ A = GE) — shape only.
                    var scaled = new double[y.Length];
                    for (int p = r.WindowStart; p <= r.WindowEnd; p++) scaled[p] = r.UnitShape[p];
                    y = scaled;
                }

                series.Add(new PlotSeries
                {
                    X = axis, Y = y,
                    Name = $"{r.Label} fit ({r.Fit.Shape.P:F1} nm)",
                    Color = r.Color, Thickness = 1.8, IsDashed = true,
                    YAxisId = norm ? "Secondary" : "Primary",
                    YAxisLabel = norm ? "Normalized" : "Counts",
                });
            }
        }

        AppendLoadedCalSeries(series);
        PlotUpdate?.Invoke(series, "Wavelength [nm]", "Continuous cal — frames + fits");
    }

    /// <summary>Most recent dark/background spectrum at the CURRENT settings; the live view shows
    /// counts − dark once it exists. Captured by the Background button and refreshed by every
    /// calibration dark; invalidated whenever acquisition settings change (the dark level scales
    /// with integration time). STATIC so a captured background survives leaving and returning to
    /// Factory Setup (the VM is recreated on navigation) — restored on open if it still matches the
    /// spectrometer's pixel count. Same persistence as the loaded cal / camera settings.</summary>
    private static double[]? _darkReference;

    /// <summary>TEMPORARY comparison aid (user request): a PREVIOUS cal's per-LED curves, loaded
    /// from a parameter file and overlaid on the live plot as static curves (at their recorded
    /// amplitudes) — visual comparison against the live spectrum and/or a fresh cal's fits.</summary>
    private sealed record LoadedCalLed(double[] Axis, double[] Curve, string Name, Windows.UI.Color Color, double Amp);

    // STATIC so a loaded comparison cal survives leaving and returning to Factory Setup (the VM is
    // recreated on every navigation) — same persistence as the completed-cal results below.
    private static List<LoadedCalLed>? _loadedCal;
    private static string? _loadedCalName;

    /// <summary>Acquisition (camera) settings the technician last chose, kept STATIC so they
    /// survive leaving and returning to Factory Setup. Instrument is included so a saved set only
    /// restores onto the instrument it was made for.</summary>
    private readonly record struct CamSettings(int Instrument, double IntegrationMs, double Scans, int Smooth, int XTiming, int Pinhole);
    private static CamSettings? _persistedCam;

    /// <summary>Suppresses persistence + hardware-apply while settings are being programmatically
    /// restored or preset (so the restore isn't overwritten by its own property-change handlers).</summary>
    private bool _restoringCam;

    private CamSettings CurrentCam() => new(InstrumentIndex, IntegrationTimeMs, ScansToAvg, SmoothIndex, XTimingIndex, PinholeIndex);

    // ---- bindable state --------------------------------------------------

    [ObservableProperty] private string _statusText = "Opening spectrometer…";
    [ObservableProperty] private string _spectrometerInfo = "";
    [ObservableProperty] private bool _spectrometerReady;
    [ObservableProperty] private string _coeff1 = "1.0924037";
    [ObservableProperty] private string _coeff2 = "-2.1646E-004";
    [ObservableProperty] private string _coeff3 = "185.64";
    [ObservableProperty] private string _coeff4 = "";
    [ObservableProperty] private int _instrumentIndex = 1;      // 0 = FS-4, 1 = FS-8 (default)

    /// <summary>Source pinhole (FS-4 and FS-8): 0 = 500 µm (standard, per the G4 source assembly
    /// document), 1 = 200 µm (reduced beam size option). It sets the integration time (see
    /// <see cref="ApplyInstrumentPreset"/>).</summary>
    [ObservableProperty] private int _pinholeIndex;

    public string PinholeText => PinholeIndex == 1 ? SmallPinhole : StandardPinhole;

    /// <summary>The pinhole dropdown is locked mid-calibration.</summary>
    public bool CanChoosePinhole => !IsRunning;
    [ObservableProperty] private int _lineshapeIndex;           // 0 = New Fit (only enabled option)

    /// <summary>0 = Standard (the legacy factory sequence: each LED lit and measured alone).
    /// 1 = Continuous (all LEDs on): one dark, then the LEDs stay on in the instrument's normal
    /// operating state (every wavelength running) while <see cref="ContinuousFrames"/> frames
    /// are captured and averaged; all lineshapes are fitted from that mean combined spectrum —
    /// the LEDs as they behave under normal drive conditions.</summary>
    [ObservableProperty] private int _calModeIndex;

    /// <summary>Continuous mode: number of all-on frames averaged into the fitted spectrum. The
    /// mean smooths shot noise and the beat between the LED modulation/duty cycle and the
    /// spectrometer integration window.</summary>
    [ObservableProperty] private double _continuousFrames = 10;

    public bool IsContinuousMode => CalModeIndex == 1;

    partial void OnCalModeIndexChanged(int value) => OnPropertyChanged(nameof(IsContinuousMode));
    [ObservableProperty] private double _integrationTimeMs = 144;
    [ObservableProperty] private double _scansToAvg = 2;
    [ObservableProperty] private int _smoothIndex;              // 0..4 = None/5/9/17/33 px
    [ObservableProperty] private int _xTimingIndex = 2;         // 0=Low(1) 1=Medium(2) 2=High(3)
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _showFits = true;

    /// <summary>Draw the SIMULATED curves (current fits + loaded previous cal) ÷ their amplitude
    /// — unit peak, on the secondary axis — so calibrations compare by SHAPE alone; the measured
    /// spectrum stays in counts. Amplitude is a per-capture nuisance (integration time, coupling,
    /// LED drive), not part of the calibration (see <see cref="Data.LedFitResult"/>).</summary>
    [ObservableProperty] private bool _normalizePlot;

    /// <summary>Continuous mode: also draw each captured raw frame behind the running average
    /// (during capture and on the held result plot).</summary>
    [ObservableProperty] private bool _showRawFrames;

    partial void OnShowRawFramesChanged(bool value)
    {
        if (_liveTask is { IsCompleted: false }) return;   // capture loop reads it per frame
        if (_holdPlot && _breakdownFrames != null && _spec is { } spec)
            PushContinuousBreakdown(spec.WavelengthAxis);
    }
    [ObservableProperty] private bool _hasBackground;

    /// <summary>OFF (default) = the legacy tool's two-stage cold-start fit (reproduces historical
    /// cals bit-for-bit); ON = single pass seeded from the factory lineshape table (can settle
    /// marginally deeper on dim LEDs — slightly different tail parameters).</summary>
    [ObservableProperty] private bool _useSeededFitStart;

    // Which lineshape shape parameters the fit varies vs holds fixed. Static-backed so the choice
    // persists as the technician moves between screens (like the other cal settings). Defaults fit
    // everything (unchanged historical behavior). Symmetry S is held at 0; the two Gaussian/exponential
    // mixing exponents E_L2/E_R2 are held (together) at 1.5.
    // Defaults: fit the asymmetry S; hold the mixing terms E_L2/E_R2 fixed (at MixingFixValue, 1.5).
    private static bool _fitMixingStatic = false;
    private static bool _fitSymmetryStatic = true;
    private static double _mixingFixStatic = 1.5;
    private static double _symmetryFixStatic = 0.0;

    /// <summary>Fit the two Gaussian/exponential mixing exponents (E_L2, E_R2). When off, both are held
    /// at <see cref="MixingFixValue"/>.</summary>
    public bool FitMixing
    {
        get => _fitMixingStatic;
        set { if (_fitMixingStatic != value) { _fitMixingStatic = value; OnPropertyChanged(); OnPropertyChanged(nameof(MixingFixEnabled)); } }
    }

    /// <summary>Fit the symmetry term S. When off, it is held at <see cref="SymmetryFixValue"/>.</summary>
    public bool FitSymmetry
    {
        get => _fitSymmetryStatic;
        set { if (_fitSymmetryStatic != value) { _fitSymmetryStatic = value; OnPropertyChanged(); OnPropertyChanged(nameof(SymmetryFixEnabled)); } }
    }

    /// <summary>Value E_L2/E_R2 are held at when <see cref="FitMixing"/> is off (default 1.5).</summary>
    public double MixingFixValue
    {
        get => _mixingFixStatic;
        set { if (_mixingFixStatic != value) { _mixingFixStatic = value; OnPropertyChanged(); } }
    }

    /// <summary>Value S is held at when <see cref="FitSymmetry"/> is off (default 0).</summary>
    public double SymmetryFixValue
    {
        get => _symmetryFixStatic;
        set { if (_symmetryFixStatic != value) { _symmetryFixStatic = value; OnPropertyChanged(); } }
    }

    /// <summary>The fixed-value box is only editable when its term is held fixed (not being fit).</summary>
    public bool MixingFixEnabled => !FitMixing;
    public bool SymmetryFixEnabled => !FitSymmetry;

    private Data.LedFitOptions BuildFitOptions() =>
        new(FitMixing, MixingFixValue, FitSymmetry, SymmetryFixValue);

    [ObservableProperty] private string _captureStatsText = "";

    private long _captureCount;

    public bool IsNotRunning => !IsRunning;

    // Runs under way in any instance (Factory Setup builds a new one per visit): the Simulation switch waits for them, or the
    // rest of a run's LED commands would go to the other backend (App.CanSwitchSimulation).
    private static int _runsUnderWay;
    internal static bool AnyRunning => _runsUnderWay > 0;

    partial void OnIsRunningChanged(bool value)
    {
        _runsUnderWay += value ? 1 : -1;
        OnPropertyChanged(nameof(IsNotRunning));
        OnPropertyChanged(nameof(CanChoosePinhole));
        CaptureBackgroundCommand.NotifyCanExecuteChanged();
        ClearBackgroundCommand.NotifyCanExecuteChanged();
    }
    // Factory default is the mDNS name: the technician clicks after "fs" and types the unit
    // number (fs40.local). The main app's InstrumentSettings default is not used here.
    [ObservableProperty] private string _fsAddress = "fs.local";
    [ObservableProperty] private FsConnectionState _fsState = FsConnectionState.Disconnected;

    public ObservableCollection<LedCalRow> Results { get; } = new();

    public bool IsFs8 => InstrumentIndex == 1;
    public bool IsFsConnected => FsState == FsConnectionState.Connected;
    public string FsStatusText => FsState switch
    {
        FsConnectionState.Connected when AppServices.Instrument.UseSimulation => "Simulation (not a real instrument)",
        FsConnectionState.Connected => $"Connected — {InstrumentSettings.Current.Address}",
        FsConnectionState.Connecting => "Connecting...",
        FsConnectionState.Error => "Connection error",
        _ => "Disconnected",
    };

    /// <summary>Factory truth-light: GREEN only for a REAL instrument connection; ORANGE when the
    /// routed backend is the simulator (connected, but not to hardware); RED when disconnected or
    /// errored — never green without a live unit. (The shared converter shows gray when
    /// disconnected, too easy to misread on the factory floor.)</summary>
    public Microsoft.UI.Xaml.Media.SolidColorBrush FsLightBrush => new(FsState switch
    {
        FsConnectionState.Connected when AppServices.Instrument.UseSimulation
            => Windows.UI.Color.FromArgb(255, 230, 145, 56),   // orange: simulator
        FsConnectionState.Connected => Windows.UI.Color.FromArgb(255, 63, 185, 80),
        FsConnectionState.Connecting => Windows.UI.Color.FromArgb(255, 227, 179, 65),
        _ => Windows.UI.Color.FromArgb(255, 248, 81, 73),      // red: disconnected / error
    });

    /// <summary>The view renders these on its ScatterPlot (series, x-axis label, title).</summary>
    public event Action<List<PlotSeries>, string, string>? PlotUpdate;

    /// <summary>Hard spectrometer failure: the view shows the technician dialog (with Retry).</summary>
    public event Action<StellarNetException>? HardwareError;

    // ---- lifecycle -------------------------------------------------------

    // The view (and this VM) are recreated every time the Factory Setup screen is shown, but a
    // completed calibration must SURVIVE leaving the screen (user: results vanished on
    // navigation). The last completed cal parks here and is restored on Initialize; cleared when
    // a new cal starts; gone at app exit (in-memory only — a cal never outlives the session).
    private static IReadOnlyList<LedCalRow>? _lastResults;
    private static int _lastInstrumentIndex;
    private static string? _lastResultsStatus;

    public async Task InitializeAsync()
    {
        _fs.ConnectionStateChanged += OnFsConnectionStateChanged;
        FsState = _fs.ConnectionState;
        SyncAddressFromApp();

        // Restore the instrument choice first (it drives the preset); guarded so its change handler
        // doesn't reset the acquisition settings we're about to restore in OpenSpectrometerAsync.
        _restoringCam = true;
        if (_persistedCam is { } pc) { InstrumentIndex = pc.Instrument; PinholeIndex = pc.Pinhole; }
        else if (_lastResults is { Count: > 0 }) InstrumentIndex = _lastInstrumentIndex;
        _restoringCam = false;

        if (_lastResults is { Count: > 0 })
        {
            foreach (var r in _lastResults) Results.Add(r);   // the rows belong to this LED set
            SendToInstrumentCommand.NotifyCanExecuteChanged();
        }

        ProductionHistory.Changed += OnProductionChanged;
        ProductionAlarms.Changed += OnProductionChanged;
        WvlCalArchive.Changed += OnProductionChanged;
        RefreshCalCheck();

        // Self-healing state display: the panel was observed showing "Disconnected" while a
        // calibration was actively running (= the shared connection was fine but a state event
        // was missed/mis-ordered around page changes). Reconcile against the LIVE state every
        // second and log when the cached copy was wrong — the log then identifies the emitter.
        _stateWatchdog = _dispatcher.CreateTimer();
        _stateWatchdog.Interval = TimeSpan.FromSeconds(1);
        _stateWatchdog.Tick += (_, _) => RefreshFsState();
        _stateWatchdog.Start();

        await OpenSpectrometerAsync();

        // Re-show the completion status with the restored rows (OpenSpectrometer overwrote it
        // with "Live"); the live plot re-overlays the restored fits automatically via Results.
        if (Results.Count > 0 && _lastResultsStatus is { } restoredStatus)
            StatusText = restoredStatus;

        // Restore the loaded comparison cal overlay after navigation. With a live loop it re-appears
        // on the next frame (RedrawLive → AppendLoadedCalSeries); without one (no spectrometer), push
        // it directly so the technician's loaded cal is not silently lost.
        if (_loadedCal != null && _liveTask is not { IsCompleted: false })
        {
            var series = new List<PlotSeries>();
            AppendLoadedCalSeries(series);
            if (series.Count > 0)
                PlotUpdate?.Invoke(series, "Wavelength [nm]", $"Previous cal — {_loadedCalName}");
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _stateWatchdog;

    private void RefreshFsState()
    {
        var live = _fs.ConnectionState;
        if (live == FsState) return;
        AppLog.Warn($"Factory cal: connection display was stale (showed {FsState}, actual {live}) — reconciled.");
        FsState = live;
    }

    /// <summary>When the app already holds a REAL connection (e.g. auto-connect to fs40.local on
    /// the home screen), the address box must show that address — not the typing-convenience
    /// default (user: "if it connects to fs40, it should say that").</summary>
    private void SyncAddressFromApp()
    {
        if (FsState != FsConnectionState.Connected || AppServices.Instrument.UseSimulation) return;
        string address = InstrumentSettings.Current.Address;
        if (!string.IsNullOrWhiteSpace(address)) FsAddress = address;
    }

    public async Task CleanupAsync()
    {
        _fs.ConnectionStateChanged -= OnFsConnectionStateChanged;
        ProductionHistory.Changed -= OnProductionChanged;
        ProductionAlarms.Changed -= OnProductionChanged;
        WvlCalArchive.Changed -= OnProductionChanged;
        _stateWatchdog?.Stop();
        _stateWatchdog = null;
        _seqCts?.Cancel();
        await StopLiveAsync();
        _spec?.Dispose();
        _spec = null;
        SpectrometerReady = false;
    }

    /// <summary>The panel's Retry button (shown while no spectrometer is open): re-attempts the
    /// open. Replaces the retry that previously lived only inside the hardware-error modal, which
    /// no longer appears for the ordinary "nothing plugged in" case.</summary>
    [RelayCommand]
    private Task RetrySpectrometerAsync() => OpenSpectrometerAsync();

    /// <summary>Opens (or re-opens, on Retry) the StellarNet spectrometer and starts the live
    /// view. Hardware failures surface through <see cref="HardwareError"/> — there is no
    /// simulated fallback. "No spectrometer connected" is NOT a failure: it just sets the status
    /// and leaves the panel idle with Retry available.</summary>
    public async Task OpenSpectrometerAsync()
    {
        await StopLiveAsync();
        _spec?.Dispose();
        _spec = null;
        SpectrometerReady = false;
        HasBackground = false;   // re-shown below if the persisted background still fits this device
        StatusText = "Opening spectrometer…";

        try
        {
            _spec = await Task.Run(() => StellarNetSpectrometer.TryOpen());
            if (_spec == null)
            {
                // Nothing plugged in is a normal state, not a hardware fault: no exception is thrown
                // (so the debugger doesn't halt here) and no modal dialog. The panel stays usable —
                // loaded results, FS connection — and the Retry button reconnects once it's attached.
                // The finally below still refreshes can-execute so Run Calibration stays disabled.
                SpectrometerInfo = "";
                StatusText = "No spectrometer connected — attach the StellarNet and press Retry";
                return;
            }

            SpectrometerInfo = $"{_spec.DeviceId}  S/N {_spec.SerialNumber}  ·  {_spec.PixelCount} px  ·  SDK {_spec.SdkVersion}";
            Coeff1 = _spec.Coefficients[0].ToString("G8");
            Coeff2 = _spec.Coefficients[1].ToString("G6");
            Coeff3 = _spec.Coefficients[2].ToString("G6");
            Coeff4 = _spec.Coefficients[3] == 0 ? "" : _spec.Coefficients[3].ToString("G6");

            // Restore a background captured before navigating away, if it still fits this
            // spectrometer's pixel axis. (Integration-time changes already null it, so a surviving
            // dark is valid for the restored settings.)
            if (_darkReference is { } saved && saved.Length == _spec.PixelCount)
                HasBackground = true;
            else
                _darkReference = null;

            // Restore the technician's last acquisition settings if they were made for THIS
            // instrument; otherwise fall back to the instrument's factory preset. Guarded so the
            // property sets don't re-persist/re-apply mid-restore (ApplyCurrentSettingsAsync does
            // the one hardware apply right after).
            _restoringCam = true;
            if (_persistedCam is { } cam && cam.Instrument == InstrumentIndex && cam.Pinhole == PinholeIndex)
            {
                IntegrationTimeMs = cam.IntegrationMs;
                ScansToAvg = cam.Scans;
                SmoothIndex = cam.Smooth;
                XTimingIndex = cam.XTiming;
            }
            else
            {
                ApplyInstrumentPreset();
                _persistedCam = CurrentCam();
            }

            _restoringCam = false;
            await ApplyCurrentSettingsAsync();

            SpectrometerReady = true;
            StatusText = "Live";
            StartLive();
        }
        catch (StellarNetException ex)
        {
            StatusText = "Spectrometer error — see message";
            HardwareError?.Invoke(ex);
        }
        finally
        {
            // Runs on every exit — success, hardware error, and the no-device early return — so
            // Run Calibration / Capture Background reflect whether a spectrometer is actually open.
            RunCalibrationCommand.NotifyCanExecuteChanged();
            CaptureBackgroundCommand.NotifyCanExecuteChanged();
        }
    }

    // ---- spectrometer settings -------------------------------------------

    /// <summary>Integration time by instrument and pinhole (factory values): FS-4 → 79 ms with the
    /// standard 500 µm pinhole, 286 ms with 200 µm; FS-8 → 144 ms standard, 288 ms with 200 µm. The
    /// 79/144 ms standard values match the legacy factory tool's G4/G8 settings (CDemo.cpp). All:
    /// temp-comp ON, 2 scans, no smoothing, XTiming High.</summary>
    private void ApplyInstrumentPreset()
    {
        bool smallPin = PinholeIndex == 1;
        IntegrationTimeMs = IsFs8 ? (smallPin ? 288 : 144) : (smallPin ? 286 : 79);
        ScansToAvg = 2;
        SmoothIndex = 0;
        XTimingIndex = 2;
    }

    partial void OnInstrumentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsFs8));
        SendToInstrumentCommand.NotifyCanExecuteChanged();
        if (_restoringCam) return;   // restoring on navigation — keep the saved settings
        ApplyHardwareConfigChange();
    }

    /// <summary>A different pinhole is a different light level: new integration time, recalibrate.</summary>
    partial void OnPinholeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(PinholeText));
        if (_restoringCam) return;
        ApplyHardwareConfigChange();
    }

    /// <summary>
    /// A genuine instrument or pinhole change dictates the spectrometer settings (and, for the
    /// instrument, the LED set): clear the old results, reset to the configuration's factory preset,
    /// and persist that as the new saved state.
    /// </summary>
    private void ApplyHardwareConfigChange()
    {
        Results.Clear();
        ClearSimulated();
        RefreshCalCheck();   // no results = no check
        _restoringCam = true;
        ApplyInstrumentPreset();      // sets the 4 props without per-property persist/apply
        _restoringCam = false;
        _persistedCam = CurrentCam();
        InvalidateBackground();       // the preset changes integration time → dark no longer valid
        QueueApplySettings();
    }

    /// <summary>Live frames pick the toggle up on the next redraw; when the live view is paused
    /// (held Continuous breakdown, or no spectrometer) the static plot must re-render.</summary>
    partial void OnNormalizePlotChanged(bool value)
    {
        if (_liveTask is { IsCompleted: false }) return;

        if (_holdPlot && _breakdownFrames != null && _spec is { } spec)
        {
            PushContinuousBreakdown(spec.WavelengthAxis);
        }
        else if (_loadedCal != null)
        {
            var series = new List<PlotSeries>();
            AppendLoadedCalSeries(series);
            PlotUpdate?.Invoke(series, "Wavelength [nm]", $"Previous cal — {_loadedCalName}");
        }
    }

    // Only integration time and XTiming change the dark LEVEL, so only those invalidate a captured
    // background. Scans-to-average (same mean) and smoothing (negligible on a near-flat dark) do not.
    partial void OnIntegrationTimeMsChanged(double value) => OnCamSettingChanged(invalidatesDark: true);
    partial void OnScansToAvgChanged(double value) => OnCamSettingChanged(invalidatesDark: false);
    partial void OnSmoothIndexChanged(int value) => OnCamSettingChanged(invalidatesDark: false);
    partial void OnXTimingIndexChanged(int value) => OnCamSettingChanged(invalidatesDark: true);

    /// <summary>A user (not restore/preset) tweak of an acquisition setting: remember it across
    /// navigation, invalidate the background only if this setting changed the dark, and re-apply.</summary>
    private void OnCamSettingChanged(bool invalidatesDark)
    {
        if (_restoringCam) return;
        _persistedCam = CurrentCam();
        if (invalidatesDark) InvalidateBackground();
        QueueApplySettings();
    }

    /// <summary>Drops a captured background when it is no longer valid (integration/XTiming change,
    /// instrument change). No-op when there is no background.</summary>
    private void InvalidateBackground()
    {
        if (_darkReference == null) return;
        _darkReference = null;
        HasBackground = false;
        StatusText = "Background cleared — no longer valid after the acquisition change; re-capture if needed.";
    }

    /// <summary>Coalesced fire-and-forget apply: pause the live loop, push setParams(clear:1),
    /// resume. A revision counter drops superseded applies (rapid NumberBox spins). Background
    /// invalidation is decided per-setting by the callers (see <see cref="InvalidateBackground"/>),
    /// NOT here — averaging/smoothing changes leave a captured dark valid.</summary>
    private async void QueueApplySettings()
    {
        if (_spec == null || !SpectrometerReady || IsRunning) return;
        int revision = ++_settingsRevision;
        try
        {
            await Task.Delay(250);                       // settle burst edits
            if (revision != _settingsRevision || _spec == null) return;
            await StopLiveAsync();
            if (revision != _settingsRevision || _spec == null) return;
            await ApplyCurrentSettingsAsync();
            if (IsRunning) return;                       // sequence owns the device right now
            StartLive();
        }
        catch (StellarNetException ex)
        {
            SpectrometerReady = false;
            HardwareError?.Invoke(ex);
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: apply settings failed", ex);
        }
    }

    private Task ApplyCurrentSettingsAsync(CancellationToken ct = default)
    {
        uint intTime = (uint)Math.Max(1, Math.Round(IntegrationTimeMs));
        uint scans = (uint)Math.Max(1, Math.Round(ScansToAvg));
        byte smooth = (byte)Math.Clamp(SmoothIndex, 0, 4);
        byte xtiming = (byte)(Math.Clamp(XTimingIndex, 0, 2) + 1);   // Low/Medium/High -> 1/2/3
        return _spec!.ApplySettingsAsync(intTime, scans, smooth, xtiming, tempComp: true, ct);
    }

    // ---- live view -------------------------------------------------------

    private void StartLive()
    {
        if (_liveTask is { IsCompleted: false }) return;
        _liveCts = new CancellationTokenSource();
        _liveTask = LiveLoopAsync(_liveCts.Token);
    }

    private async Task StopLiveAsync()
    {
        _liveCts?.Cancel();
        if (_liveTask != null)
        {
            try { await _liveTask; }
            catch (OperationCanceledException) { }
        }

        _liveTask = null;
    }

    /// <summary>The acquisition itself paces the loop (~6 Hz FS-4 / ~3.5 Hz FS-8); frames are
    /// coalesced so a slow redraw never backlogs the dispatcher queue. Every capture is verified
    /// and reported (<see cref="CaptureStatsText"/>) so a technician can CONFIRM the spectrometer
    /// is really reading and see each setting's effect (duration tracks integration × scans,
    /// baseline σ drops with averaging/smoothing, saturation flags long integrations).</summary>
    private async Task LiveLoopAsync(CancellationToken ct)
    {
        var spec = _spec;
        if (spec == null) return;

        var sw = new System.Diagnostics.Stopwatch();
        while (!ct.IsCancellationRequested)
        {
            double[] y;
            sw.Restart();
            try
            {
                y = await spec.AcquireAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (StellarNetException ex)
            {
                _dispatcher.TryEnqueue(() =>
                {
                    SpectrometerReady = false;
                    StatusText = "Spectrometer error — see message";
                    HardwareError?.Invoke(ex);
                });
                return;
            }

            sw.Stop();
            string stats = DescribeCapture("Live", spec, y, sw.ElapsedMilliseconds);

            if (_plotBusy) continue;
            _plotBusy = true;
            _dispatcher.TryEnqueue(() =>
            {
                CaptureStatsText = stats;
                RedrawLive(spec, y);
                _plotBusy = false;
            });
        }
    }

    /// <summary>
    /// Verifies a capture actually delivered a spectrum (right length, finite, not a flat/dead
    /// read) and summarizes it: duration, peak + its wavelength, mean, baseline noise σ (std of
    /// the quietest 20% of pixels), saturation. Shown live and after every calibration capture.
    /// </summary>
    private string DescribeCapture(string context, ISpectrumSource spec, double[] y, long elapsedMs)
    {
        long n = System.Threading.Interlocked.Increment(ref _captureCount);

        if (y.Length != spec.PixelCount)
            return $"{context} #{n} · {elapsedMs} ms · ⚠ READ FAILED: {y.Length} px (expected {spec.PixelCount})";

        double max = double.NegativeInfinity, min = double.PositiveInfinity, sum = 0;
        int maxIdx = 0;
        foreach (double v in y)
        {
            if (!double.IsFinite(v))
                return $"{context} #{n} · {elapsedMs} ms · ⚠ READ FAILED: non-finite counts";
            sum += v;
        }

        for (int p = 0; p < y.Length; p++)
        {
            if (y[p] > max) { max = y[p]; maxIdx = p; }
            if (y[p] < min) min = y[p];
        }

        if (max - min < 1e-9)
            return $"{context} #{n} · {elapsedMs} ms · ⚠ SUSPECT: flat read (all pixels {max:0.#}) — dead or disconnected detector?";

        // Baseline noise: std of the quietest 20% of pixels (robust to however many LEDs are on).
        var sorted = (double[])y.Clone();
        Array.Sort(sorted);
        int q = Math.Max(8, sorted.Length / 5);
        double qMean = 0;
        for (int p = 0; p < q; p++) qMean += sorted[p];
        qMean /= q;
        double qVar = 0;
        for (int p = 0; p < q; p++) qVar += (sorted[p] - qMean) * (sorted[p] - qMean);
        double sigma = Math.Sqrt(qVar / q);

        string sat = max >= 65000 ? " · ⚠ SATURATED — reduce integration time" : "";
        return $"{context} #{n} · {elapsedMs} ms · read OK · peak {max:0} @ {spec.WavelengthAxis[maxIdx]:0.0} nm · " +
               $"mean {sum / y.Length:0} · baseline σ {sigma:0.0}{sat}";
    }

    /// <summary>
    /// Live spectrum + (after calibration) the fitted lineshape curves tracking in real time.
    /// The stream is shown BACKGROUND-CORRECTED once a dark reference exists (Background button
    /// or any calibration dark) — a non-zero baseline on screen means no background has been
    /// taken yet. Each overlay's amplitude is re-fit to the current frame (least-squares scale of
    /// the fitted shape over its window), so the curves follow the LEDs' intensity fluctuations.
    /// </summary>
    private void RedrawLive(ISpectrumSource spec, double[] y)
    {
        double[] display = y;
        bool corrected = false;
        if (_darkReference is { } dark && dark.Length == y.Length)
        {
            display = new double[y.Length];
            for (int p = 0; p < y.Length; p++) display[p] = y[p] - dark[p];
            corrected = true;
        }

        string name = corrected ? "Spectrum (background-corrected)" : "Spectrum (no background)";

        var series = new List<PlotSeries>
        {
            new()
            {
                X = spec.WavelengthAxis, Y = display, Name = name,
                Color = LiveColor, Thickness = 2.0,
                YAxisId = "Primary", YAxisLabel = "Counts",
            },
        };

        // Normalize (user design): only the SIMULATED curves normalize — each fitted/loaded
        // lineshape draws ÷ its amplitude (A·GE/A = GE, unit peak) on the secondary axis, so
        // multiple calibrations compare by shape alone; the measured spectrum stays in counts.
        bool norm = NormalizePlot;

        if (ShowFits && Results.Count > 0)
        {
            foreach (var r in Results)
            {
                // Restored results from a prior visit could, in principle, sit on a different
                // pixel axis (spectrometer swapped between visits) — skip rather than mis-index.
                if (r.UnitShape.Length != display.Length) continue;

                // Normalized: the unit-amplitude shape itself (no intensity tracking — the
                // curve IS the calibration). Otherwise track this LED's current intensity:
                // re-scale the fitted unit shape to the frame.
                double amp = norm ? 1.0 : r.TrackAmplitude(display);
                var curve = new double[display.Length];
                for (int p = r.WindowStart; p <= r.WindowEnd; p++)
                    curve[p] = amp * r.UnitShape[p];

                series.Add(new PlotSeries
                {
                    X = spec.WavelengthAxis, Y = curve,
                    Name = $"{r.Label} fit ({r.Fit.Shape.P:F1} nm)",
                    Color = r.Color, Thickness = 1.8, IsDashed = true,
                    YAxisId = norm ? "Secondary" : "Primary",
                    YAxisLabel = norm ? "Normalized" : "Counts",
                });
            }
        }

        AppendLoadedCalSeries(series);

        PlotUpdate?.Invoke(series, "Wavelength [nm]",
            _loadedCalName != null ? $"Live spectrum vs {_loadedCalName}" : "Live spectrum");
    }

    /// <summary>Previous-cal overlays: SOLID thin curves at their recorded amplitudes (the
    /// current fit overlays are DASHED and amplitude-tracked — style tells them apart).</summary>
    private void AppendLoadedCalSeries(List<PlotSeries> series)
    {
        if (!ShowFits || _loadedCal == null) return;
        foreach (var l in _loadedCal)
        {
            // Normalized: ÷ the recorded amplitude (unit peak) — the recorded amplitude is that
            // capture's brightness, not calibration, so shapes from different cals overlay.
            bool norm = NormalizePlot && l.Amp > 0;
            double[] y = l.Curve;
            if (norm)
            {
                var scaled = new double[y.Length];
                for (int p = 0; p < y.Length; p++) scaled[p] = y[p] / l.Amp;
                y = scaled;
            }

            series.Add(new PlotSeries
            {
                X = l.Axis, Y = y, Name = l.Name,
                Color = l.Color, Thickness = 1.4,
                YAxisId = norm ? "Secondary" : "Primary",
                YAxisLabel = norm ? "Normalized" : "Counts",
            });
        }
    }

    /// <summary>
    /// TEMPORARY comparison aid (user request, replaces the diff-table "Compare cals"): load a
    /// previous cal's parameters (WvlCal.txt / "WvlCal nc.txt" / WvlCalData.txt last line) and
    /// overlay its per-LED curves on the live plot for visual comparison. 6-column files carry
    /// no tail exponents/asymmetry — those default to 1 / 0 (pure-exponential tails, symmetric).
    /// </summary>
    public bool LoadPreviousCal(string path)
    {
        try
        {
            var leds = WvlCalRecording.LoadParameterFile(path);

            // Prefer the real spectrometer axis (aligned with the live spectrum); without a
            // spectrometer, a dense synthetic axis over the legacy fit range still plots fine.
            double[] axis = _spec?.WavelengthAxis
                ?? Enumerable.Range(0, 1601).Select(i => 250.0 + i * 0.5).ToArray();

            var list = new List<LoadedCalLed>();
            foreach (var r in leds)
            {
                var shape = new LedLineshape
                {
                    P = r.En, W = r.Br, E_L = r.ExpL, E_R = r.ExpR,
                    E_L2 = r.MixL ?? 1.0, E_R2 = r.MixR ?? 1.0, S = r.Asym ?? 0.0,
                };
                var curve = new double[axis.Length];
                for (int p = 0; p < axis.Length; p++) curve[p] = r.Amp * shape.Evaluate(axis[p]);
                list.Add(new LoadedCalLed(axis, curve, $"prev {r.En:F1} nm", LedColorFor(r.En), r.Amp));
            }

            _loadedCal = list;
            _loadedCalName = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path) is { Length: > 0 } d
                ? System.IO.Path.Combine(System.IO.Path.GetFileName(d), System.IO.Path.GetFileName(path))
                : path);
            StatusText = $"Loaded previous cal ({leds.Length} LEDs) from {_loadedCalName} — overlaid on the plot.";

            // No live loop running: re-render the held Continuous breakdown with the loaded cal
            // overlaid, or (no spectrometer attached) push the overlays on their own.
            if (_liveTask is not { IsCompleted: false })
            {
                if (_holdPlot && _breakdownFrames != null && _spec is { } heldSpec)
                {
                    PushContinuousBreakdown(heldSpec.WavelengthAxis);
                }
                else
                {
                    var series = new List<PlotSeries>();
                    AppendLoadedCalSeries(series);
                    PlotUpdate?.Invoke(series, "Wavelength [nm]", $"Previous cal — {_loadedCalName}");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Loading previous cal failed: {ex.Message}";
            AppLog.Error("Wavelength calibration: load previous cal failed", ex);
            return false;
        }
    }

    // ---- background (dark) reference -------------------------------------

    /// <summary>Discards a couple of acquisitions after an LED state change: the read in flight
    /// when the LEDs switch can straddle the old lighting (the legacy factory tool waits and
    /// flushes extra scans at every switch for the same reason).</summary>
    private static async Task SettleAsync(ISpectrumSource spec, CancellationToken ct = default)
    {
        for (int n = 0; n < 2; n++) await spec.AcquireAsync(ct);
    }

    /// <summary>Acquires <paramref name="count"/> spectra and returns the LAST — the legacy
    /// tool's flush-then-keep pattern (the earlier scans purge the previous optical state from
    /// the LED/detector pipeline; only the final scan is representative).</summary>
    private async Task<double[]> AcquireLastOfAsync(ISpectrumSource spec, int count, string label, CancellationToken ct)
    {
        double[] data = Array.Empty<double>();
        var sw = new System.Diagnostics.Stopwatch();
        for (int n = 0; n < count; n++)
        {
            sw.Restart();
            data = await spec.AcquireAsync(ct);
            CaptureStatsText = DescribeCapture($"{label} {n + 1}/{count}", spec, data, sw.ElapsedMilliseconds);
        }
        return data;
    }

    /// <summary>Set by the view: shows a confirm dialog (title, message, primary-button text — null = "OK",
    /// close-button text — null = the default) and returns true when the primary button is chosen.</summary>
    public Func<string, string, string?, string?, Task<bool>>? ConfirmAsync;

    /// <summary>Set by the view: after Simulate…, lists the fitted recordings (unit, date, type) with a
    /// pinhole choice per unit — edits <see cref="ProductionRecord.Pinhole"/> in place — plus an optional
    /// note; returns true to add them to the production history.</summary>
    public Func<List<ProductionRecord>, string?, Task<bool>>? ReviewSimulatedAsync;

    /// <summary>The standard source pinhole, and the smaller option.</summary>
    public const string StandardPinhole = "500 µm", SmallPinhole = "200 µm";

    // Scope use only needs the spectrometer — no FS connection required (the user blocks the light).
    private bool CanCaptureBackground() => SpectrometerReady && !IsRunning;

    /// <summary>Scope-style dark: prompts the technician to remove/block the light source, then
    /// averages a few spectrometer scans and keeps that as the live view's background reference
    /// (the plotted baseline then sits at ~0). Independent of the FS LEDs — the user controls the
    /// light, so this works with the spectrometer used as a plain scope.</summary>
    [RelayCommand(CanExecute = nameof(CanCaptureBackground))]
    private async Task CaptureBackgroundAsync()
    {
        if (_spec == null) return;
        var spec = _spec;

        // Ask the user to make it dark first. Without a view-provided dialog, capture immediately.
        if (ConfirmAsync is { } confirm)
        {
            bool ok = await confirm("Capture background",
                "Remove or block the light source so the spectrometer sees dark, then press OK.", null, null);
            if (!ok) return;
        }

        await StopLiveAsync();
        StatusText = "Capturing background…";
        try
        {
            await SettleAsync(spec);   // discard a couple of scans so the light change has settled

            const int Averages = 5;
            double[]? sum = null;
            var swBg = new System.Diagnostics.Stopwatch();
            for (int n = 0; n < Averages; n++)
            {
                swBg.Restart();
                double[] dark = await spec.AcquireAsync();
                CaptureStatsText = DescribeCapture($"Background {n + 1}/{Averages}", spec, dark, swBg.ElapsedMilliseconds);
                sum ??= new double[dark.Length];
                for (int p = 0; p < dark.Length; p++) sum[p] += dark[p];
            }

            for (int p = 0; p < sum!.Length; p++) sum[p] /= Averages;
            _darkReference = sum;
            HasBackground = true;
            StatusText = "Background captured — restore the light source; the live view is now background-corrected.";
        }
        catch (StellarNetException ex)
        {
            SpectrometerReady = false;
            StatusText = "Spectrometer error — see message";
            HardwareError?.Invoke(ex);
        }
        catch (Exception ex)
        {
            StatusText = $"Background capture failed: {ex.Message}";
            AppLog.Error("Spectrometer background capture failed", ex);
        }
        finally
        {
            if (SpectrometerReady) StartLive();
        }
    }

    private bool CanClearBackground() => HasBackground && !IsRunning;

    /// <summary>Discards the captured background so the live view shows raw counts again.</summary>
    [RelayCommand(CanExecute = nameof(CanClearBackground))]
    private void ClearBackground()
    {
        _darkReference = null;
        HasBackground = false;
        StatusText = "Background cleared — live view shows raw counts.";
    }

    partial void OnHasBackgroundChanged(bool value) => ClearBackgroundCommand.NotifyCanExecuteChanged();

    // ---- FilmSense connection --------------------------------------------

    [RelayCommand]
    private async Task ConnectFsAsync()
    {
        // Deliberately no already-connected guard: the existing connection may be to the wrong
        // address — or to the SIMULATOR (demo mode left on in Options showed "Connected" on the
        // measurement page while this page truthfully reported no real instrument). Connect
        // always (re)connects to the typed address.
        string address = string.IsNullOrWhiteSpace(FsAddress) ? InstrumentSettings.Current.Address : FsAddress.Trim();
        InstrumentSettings.Current.Address = address;   // remember for the rest of the app
        try
        {
            // Factory setup always targets REAL hardware: leave simulation mode app-wide and
            // PERSIST that (otherwise the next measurement-page auto-connect flips back to the
            // sim). The router is shared, so connecting here connects the whole app — one
            // instrument connection, exactly like the legacy tool's single global socket. Not while
            // a run goes on in the simulation: leaving it would cut the run off.
            if (!await App.SwitchSimulationAsync(false))
            {
                StatusText = "A measurement or calibration is running in the simulation: stop it, then connect.";
                return;
            }
            await _fs.ConnectAsync(address);
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: FS connect failed", ex);
        }
    }

    private void OnFsConnectionStateChanged(object? sender, FsConnectionState state)
    {
        if (_dispatcher.HasThreadAccess) FsState = state;
        else _dispatcher.TryEnqueue(() => FsState = state);
    }

    /// <summary>Everything the connection state drives, raised on EVERY FsState assignment
    /// (event, init snapshot, watchdog reconcile). This used to live in a separate helper that
    /// only the event path called — a direct <c>FsState = …</c> (as Initialize does on each
    /// re-navigation) updated the raw property but left the status text, light, and button
    /// CanExecutes stale, so the panel kept showing "Disconnected" after screen flips.</summary>
    partial void OnFsStateChanged(FsConnectionState value)
    {
        SyncAddressFromApp();
        OnPropertyChanged(nameof(IsFsConnected));
        OnPropertyChanged(nameof(FsStatusText));
        OnPropertyChanged(nameof(FsLightBrush));
        SendToInstrumentCommand.NotifyCanExecuteChanged();
        RunCalibrationCommand.NotifyCanExecuteChanged();
        CaptureBackgroundCommand.NotifyCanExecuteChanged();
    }

    // ---- Wavelength Calibration procedure hooks ---------------------------------------------------
    // The factory procedure (Factory Setup ▸ Instrument ▸ Wavelength Calibration) drives this tool's
    // calibration without its view: it sets the system type and pinhole, checks the light, calibrates and
    // sends, and owns the replace prompt and the production-history record (ProcedureRecordId).

    /// <summary>Records the procedure chose to replace (asked once at its start) — used instead of the
    /// replace prompt while <see cref="ProcedureRecordId"/> is set.</summary>
    public List<string> ProcedureReplaceIds { get; set; } = new();

    /// <summary>Sets the instrument type and pinhole (and so their spectrometer presets) and applies the
    /// spectrometer settings NOW, superseding the debounced apply those changes queue.</summary>
    public async Task ConfigureForProcedureAsync(bool fs8, bool smallPinhole)
    {
        InstrumentIndex = fs8 ? 1 : 0;
        PinholeIndex = smallPinhole ? 1 : 0;
        ++_settingsRevision;   // the queued apply sees a newer revision and stands down
        await StopLiveAsync();
        if (_spec != null) await ApplyCurrentSettingsAsync();
    }

    /// <summary>The procedure's light check: the LEDs found lit (peak wavelengths) and how many the system
    /// type expects. <see cref="Brightest"/> is the strongest LED's peak above the dark (counts).</summary>
    public sealed record LightCheck(int Lit, int Expected, double[] LitNm, double Brightest);

    /// <summary>
    /// One dark frame (LED state 9: all off) and one all-LEDs frame (state 10: every LED cycling, the normal
    /// idle), then counts the LEDs lit: a peak in an LED's window (±20 nm of its nominal wavelength) at least 1 %
    /// of the brightest — the rule Simulate uses — and clearly above the dark. All 8 nominal windows are checked,
    /// so a 4-LED system calibrated as an FS-8 (or the reverse) shows up as the wrong count.
    /// </summary>
    public async Task<LightCheck> CheckLightAsync(CancellationToken ct)
    {
        if (_spec is not { } spec) throw new InvalidOperationException("No spectrometer is open.");
        if (!IsFsConnected) throw new InvalidOperationException("The instrument is not connected.");
        IsRunning = true;
        try
        {
            await StopLiveAsync();
            try
            {
                await _fs.StopDynamicAsync(ct);
                await _fs.StopContinuousAsync(ct);
                await _fs.StopDataStreamAsync();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Warn($"Light check: could not quiesce the instrument: {ex.Message}"); }

            StatusText = "Light check: dark…";
            if (!await _fs.SetCalibrationLedAsync(null, dark: true, ct))
                throw new InvalidOperationException(_fs.LastCalError ?? "The instrument refused the dark-state command.");
            var dark = await AcquireLastOfAsync(spec, 3, "Dark", ct);
            StatusText = "Light check: all LEDs…";
            if (!await _fs.SetCalibrationLedAsync(null, cancellationToken: ct))
                throw new InvalidOperationException(_fs.LastCalError ?? "The instrument refused the all-LEDs command.");
            var on = await AcquireLastOfAsync(spec, 3, "All LEDs", ct);

            var axis = spec.WavelengthAxis;
            var nominal = FsLedDefaults.Fs8Table.Select(l => l.P).ToArray();
            var peaks = nominal.Select(p =>
            {
                double best = 0;
                for (int i = 0; i < axis.Length && i < on.Length && i < dark.Length; i++)
                    if (Math.Abs(axis[i] - p) <= 20) best = Math.Max(best, on[i] - dark[i]);
                return best;
            }).ToArray();
            double brightest = peaks.Max();
            // "Clearly above the dark": 50 counts, or 10× the dark frame's pixel-to-pixel noise.
            var diffs = new List<double>();
            for (int i = 1; i < dark.Length; i++) diffs.Add(dark[i] - dark[i - 1]);
            double noise = diffs.Count > 1 ? Math.Sqrt(diffs.Sum(d => d * d) / diffs.Count / 2) : 0;
            double floor = Math.Max(50, 10 * noise);
            var lit = nominal.Where((p, j) => peaks[j] >= floor && peaks[j] >= 0.01 * brightest).ToArray();
            StatusText = $"Light check: {lit.Length} LED(s) lit.";
            return new LightCheck(lit.Length, IsFs8 ? 8 : 4, lit, brightest);
        }
        finally
        {
            IsRunning = false;
        }
    }

    // ---- calibration sequence --------------------------------------------

    private bool CanRunCalibration() => SpectrometerReady && !IsRunning && IsFsConnected;

    [RelayCommand(CanExecute = nameof(CanRunCalibration))]
    private async Task RunCalibrationAsync()
    {
        if (_spec == null) return;
        if (!IsFsConnected)
        {
            StatusText = "Connect to the instrument first — the calibration drives its LEDs.";
            return;
        }

        await AskReplaceRecentAsync();

        IsRunning = true;
        RunCalibrationCommand.NotifyCanExecuteChanged();
        _seqCts = new CancellationTokenSource();
        var ct = _seqCts.Token;

        Results.Clear();
        ClearSimulated();    // a real calibration replaces any simulated one
        RefreshCalCheck();   // no results = no check
        _lastResults = null;
        _lastResultsStatus = null;
        _runDir = null;
        _holdPlot = false;
        _breakdownFrames = null;
        _breakdownAverage = null;
        ProgressPercent = 0;

        await StopLiveAsync();
        var spec = _spec;
        var leds = FsLedDefaults.LedsFor(IsFs8);   // ascending P = UV first
        var measuredByLed = new List<double[]>();  // dark-subtracted spectra for the cal files

        try
        {
            // Take the FS instrument OUT of any run/dynamic / continuous (pulsed multiplexing) mode that a
            // prior live alignment or measurement may have left running. While the instrument is running its
            // multiplex, that mode OWNS the LEDs and OVERRIDES the cal service's per-LED "Set LED" — so the
            // instrument "stays pulsed" and never lights one wavelength at a time. Best-effort + idempotent
            // (a no-op when already idle); mirrors the live-align teardown order (Stop Dynamic → Stop stream).
            if (IsFsConnected)
            {
                StatusText = "Preparing instrument (leaving run mode)…";
                try
                {
                    await _fs.StopDynamicAsync(ct);
                    await _fs.StopContinuousAsync(ct);
                    await _fs.StopDataStreamAsync();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppLog.Warn($"Cal: could not quiesce the instrument before the LED sequence: {ex.Message}"); }
            }

            // ONE dark for the entire run, replicating the legacy tool's sequence EXACTLY
            // (CDemo TimerProc, WCmode==0): dark state (LED 9) → 5 scans keeping the last as
            // the dark → all LEDs (10) → 10 flush scans. (An earlier version took a fresh dark
            // per LED to ride out detector drift — the user requires the factory timing.)
            StatusText = "Dark reference (dark state)…";
            if (!await _fs.SetCalibrationLedAsync(null, dark: true, ct))
                throw new InvalidOperationException(_fs.LastCalError ?? "The instrument refused the dark-state command.");
            double[] dark = await AcquireLastOfAsync(spec, 5, "Dark", ct);
            _darkReference = dark;                 // doubles as the live-view background
            HasBackground = true;

            if (!await _fs.SetCalibrationLedAsync(null, cancellationToken: ct))
                throw new InvalidOperationException(_fs.LastCalError ?? "The instrument refused the all-LEDs command.");
            await AcquireLastOfAsync(spec, 10, "Flush", ct);

            if (CalModeIndex == 1)
            {
                // ---- Continuous mode (all LEDs on) ---------------------------------------
                // The LEDs stay ON in the instrument's normal operating state (cal state 10 —
                // every wavelength running, as in a normal measurement; the flush scans above
                // already ran in that state, so the LEDs are settled). A configurable number
                // of frames is captured and AVERAGED — the mean smooths shot noise and the
                // beat between the LED modulation/duty cycle and the spectrometer integration
                // window — then every LED is fitted from that single combined spectrum in its
                // own window. Neighboring LEDs' tails overlap where bands adjoin, so expect a
                // somewhat higher RMSE there than the one-at-a-time sequence gives.
                int frames = Math.Max(1, (int)Math.Round(ContinuousFrames));
                StatusText = $"Continuous (all LEDs): averaging {frames} frames…";
                double[]? sum = null;                      // dark-subtracted running sum
                var audit = new List<PlotSeries>();        // capture-breakdown plot, built up stage by stage
                var swAll = new System.Diagnostics.Stopwatch();

                for (int n = 0; n < frames; n++)
                {
                    ct.ThrowIfCancellationRequested();
                    swAll.Restart();
                    double[] frame = await spec.AcquireAsync(ct);
                    CaptureStatsText = DescribeCapture($"All LEDs {n + 1}/{frames}", spec, frame, swAll.ElapsedMilliseconds);

                    var frameSub = new double[frame.Length];
                    for (int p = 0; p < frame.Length; p++) frameSub[p] = frame[p] - dark[p];
                    sum ??= new double[frame.Length];
                    for (int p = 0; p < frame.Length; p++) sum[p] += frameSub[p];

                    // Capture display (user design): the RUNNING AVERAGE is the live trace;
                    // the individual raw frames stack behind the "Raw frames" checkbox.
                    audit.Add(new PlotSeries
                    {
                        X = spec.WavelengthAxis, Y = frameSub, Name = $"Frame {n + 1}",
                        Color = Windows.UI.Color.FromArgb(255, 0x8A, 0x9B, 0xB0),
                        Thickness = 1.2, YAxisId = "Primary", YAxisLabel = "Counts",
                    });
                    var runAvg = new double[sum.Length];
                    for (int p = 0; p < sum.Length; p++) runAvg[p] = sum[p] / (n + 1);
                    var view = new List<PlotSeries>();
                    if (ShowRawFrames) view.AddRange(audit);
                    view.Add(new PlotSeries
                    {
                        X = spec.WavelengthAxis, Y = runAvg, Name = $"Average of {n + 1}",
                        Color = LiveColor, Thickness = 2.2, YAxisId = "Primary", YAxisLabel = "Counts",
                    });
                    PlotUpdate?.Invoke(view, "Wavelength [nm]",
                        $"Continuous capture — {n + 1}/{frames} frames");

                    ProgressPercent = 30.0 * (n + 1) / frames;   // capture ≈ first 30% of the bar
                }

                // Plain mean. In steady-state operation the duty-cycle aliasing moves only each
                // frame's per-LED AMPLITUDE — every complete pulse is thermally identical, so
                // the shape is frame-invariant, and scaling copies of one shape cannot change
                // it: mean(aₖ·S) = ā·S. A straight average is therefore exactly correct. (No
                // saturation guard: the cal operating point stays well below the ADC limit.)
                var combined = new double[sum!.Length];
                for (int p = 0; p < sum.Length; p++) combined[p] = sum[p] / frames;

                // SIMULTANEOUS seeded fit of every lineshape (sum-of-components model).
                // Fitting the combined spectrum one LED at a time mislabeled LEDs — each
                // window's peak search grabbed the brightest nearby band. The joint fit keeps
                // every component on its own LED (see LedLineshapeFitter.FitAll).
                StatusText = $"Fitting all {leds.Count} lineshapes simultaneously…";
                var fitOpts = BuildFitOptions();
                var fits = await Task.Run(
                    () => LedLineshapeFitter.FitAll(spec.WavelengthAxis, combined, leds, fitOpts), ct);

                for (int i = 0; i < leds.Count; i++)
                {
                    measuredByLed.Add(combined);   // Spectra.txt: every LED pairs with the combined capture
                    AddResultRow(spec.WavelengthAxis, i, fits[i], combined, showPlot: false);
                }

                // Hold the breakdown on screen: the average + fitted curves in counts on one
                // axis ("Raw frames" adds the individual frames; Normalize re-renders the
                // curves at unit amplitude on the secondary axis — see PushContinuousBreakdown).
                _breakdownFrames = audit;
                _breakdownAverage = combined;
                _holdPlot = true;
                PushContinuousBreakdown(spec.WavelengthAxis);

                ProgressPercent = 100;
            }
            else
            {
                for (int i = 0; i < leds.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var seed = leds[i];

                    // Per LED, again legacy-exact: LED on → 2 scans keeping the 2nd (the old
                    // tool's capture tick took the second live scan after switching) → all LEDs →
                    // 10 flush scans (LED afterglow / detector purge) before the next LED.
                    StatusText = $"LED {i + 1}/{leds.Count} ({seed.P:F0} nm): capturing…";
                    if (!await _fs.SetCalibrationLedAsync(i, cancellationToken: ct))
                        throw new InvalidOperationException(_fs.LastCalError ?? $"The instrument refused the LED {i} command.");
                    double[] raw = await AcquireLastOfAsync(spec, 2, $"LED {i + 1}", ct);
                    if (!await _fs.SetCalibrationLedAsync(null, cancellationToken: ct))
                        throw new InvalidOperationException(_fs.LastCalError ?? "The instrument refused the all-LEDs command.");
                    await AcquireLastOfAsync(spec, 10, "Flush", ct);

                    var measured = new double[raw.Length];
                    for (int p = 0; p < raw.Length; p++) measured[p] = raw[p] - dark[p];
                    measuredByLed.Add(measured);

                    StatusText = $"LED {i + 1}/{leds.Count} ({seed.P:F0} nm): fitting lineshape…";
                    await FitAndAddRowAsync(spec, i, seed, measured, ct);
                    ProgressPercent = 100.0 * (i + 1) / leds.Count;
                }
            }

            string? savedTo = SaveCalFiles(spec.WavelengthAxis, measuredByLed, continuous: CalModeIndex == 1);
            RefreshCalCheck();   // immediate production check (this unit is excluded from its own reference)
            StatusText = (savedTo != null
                ? $"Calibration complete — files saved to {savedTo}. Review, then Send to instrument."
                : "Calibration complete — review the results, then Send to instrument. (Saving the cal files FAILED — see log.)")
                + (CalCheck is { } fc ? $" Production check: {fc.Summary}." : "")
                + (ReplaceText() is { Length: > 0 } rt ? $" When sent, this calibration {rt}." : "");
            if (_holdPlot)
                StatusText += " Live view is paused to keep the capture breakdown — change a setting or recalibrate to resume.";

            // Park the completed cal so it survives leaving the screen (restored in InitializeAsync).
            _lastResults = Results.ToList();
            _lastInstrumentIndex = InstrumentIndex;
            _lastResultsStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Calibration cancelled.";
        }
        catch (StellarNetException ex)
        {
            SpectrometerReady = false;
            StatusText = "Spectrometer error — see message";
            HardwareError?.Invoke(ex);
        }
        catch (Exception ex)
        {
            StatusText = $"Calibration failed: {ex.Message}";
            AppLog.Error("Wavelength calibration sequence failed", ex);
        }
        finally
        {
            try { await _fs.SetCalibrationLedAsync(null, cancellationToken: CancellationToken.None); }
            catch { /* restoring normal LED operation is best-effort */ }

            _seqCts = null;
            IsRunning = false;
            RunCalibrationCommand.NotifyCanExecuteChanged();
            SendToInstrumentCommand.NotifyCanExecuteChanged();
            if (SpectrometerReady && !_holdPlot) StartLive();
        }
    }

    /// <summary>Fits one LED's lineshape to <paramref name="measured"/> (dark-subtracted) and
    /// adds the result row. Standard (one-at-a-time) mode only — Continuous mode fits all LEDs
    /// simultaneously via <see cref="LedLineshapeFitter.FitAll"/> and adds rows directly.</summary>
    private async Task FitAndAddRowAsync(ISpectrumSource spec, int ledIndex, LedLineshape seed,
        double[] measured, CancellationToken ct)
    {
        bool legacyStart = !UseSeededFitStart;
        var fitOpts = BuildFitOptions();
        var fit = await Task.Run(
            () => LedLineshapeFitter.Fit(spec.WavelengthAxis, measured, seed, legacyStart, fitOpts), ct);
        AddResultRow(spec.WavelengthAxis, ledIndex, fit, measured);
    }

    /// <summary>Adds one fitted LED's result row (fitted curve + unit shape/window/Σshape² for
    /// the live overlay) and optionally shows the per-LED capture plot (Standard mode; the
    /// Continuous mode shows its own capture-breakdown plot instead).</summary>
    private void AddResultRow(double[] axis, int ledIndex, LedFitResult fit, double[] measured,
        bool showPlot = true)
    {
        var color = LedColorFor(fit.Shape.P);

        // Unit-amplitude fitted shape + its support window (Σshape² for the live
        // amplitude tracking; window = where the shape is non-negligible).
        var unit = new double[axis.Length];
        int wStart = -1, wEnd = -1;
        double sumSq = 0;
        double wLo = fit.Shape.P - 8 * Math.Max(1, fit.Shape.W);
        double wHi = fit.Shape.P + 8 * Math.Max(1, fit.Shape.W);
        var curve = new double[axis.Length];
        for (int p = 0; p < axis.Length; p++)
        {
            if (axis[p] >= wLo && axis[p] <= wHi)
            {
                unit[p] = fit.Shape.Evaluate(axis[p]);
                sumSq += unit[p] * unit[p];
                if (wStart < 0) wStart = p;
                wEnd = p;
            }

            curve[p] = fit.Amplitude * unit[p] + fit.Baseline;
        }

        if (wStart < 0) { wStart = 0; wEnd = axis.Length - 1; }

        Results.Add(new LedCalRow
        {
            LedNumber = ledIndex + 1, Fit = fit, Color = color, Curve = curve,
            UnitShape = unit, WindowStart = wStart, WindowEnd = wEnd, SumShapeSq = sumSq,
        });
        if (showPlot) ShowCapturePlot(axis, measured, curve, color, fit.Shape.P);
    }

    /// <summary>The unit being calibrated, as its archive folder name: the instrument address without
    /// ".local" (fs40.local → fs40). A simulated calibration belongs to the unit it was replayed from.</summary>
    private string CurrentUnitName() => _simulatedUnit ?? ConnectedUnitName();

    /// <summary>The connected instrument's archive folder name (fs40.local → fs40).</summary>
    private static string ConnectedUnitName() => ConnectedUnit.Name;

    // ---- re-calibration within 2 weeks: replace the earlier record? ------------------------------
    // STATIC like the results, so the choice and the run folder survive leaving and returning to the page.

    /// <summary>History records the current calibration REPLACES when it is sent (chosen at Calibrate).</summary>
    private static List<string> _replaceIds = new();
    /// <summary>The run folder the current calibration's files were saved to (the record's source file).</summary>
    private static string? _runDir;

    /// <summary>At Calibrate: when this unit was calibrated with the same instrument type and pinhole within
    /// the last 2 weeks (e.g. that calibration failed), ask up front whether this one replaces that
    /// production-history record. Nothing changes until this calibration is SENT; the earlier run files stay.</summary>
    private async Task AskReplaceRecentAsync()
    {
        _replaceIds = new();
        if (ProcedureRecordId != null)
        {
            _replaceIds = ProcedureReplaceIds.ToList();   // the procedure asked at its start
            return;
        }
        string unit = ConnectedUnitName(), instrument = IsFs8 ? "FS-8" : "FS-4";
        var recent = ProductionHistory.RecentSameConfig(unit, instrument, PinholeText, DateTime.Now);
        if (recent.Count == 0 || ConfirmAsync is not { } confirm) return;

        var last = recent[0];
        int days = (int)(DateTime.Now - last.Date).TotalDays;
        string ago = days <= 0 ? "today" : days == 1 ? "yesterday" : $"{days} days ago";
        bool several = recent.Count > 1;
        bool replace = await confirm("Replace the recent calibration?",
            $"{unit} ({instrument}, {PinholeText} pinhole) was already calibrated {ago} ({last.Date:yyyy-MM-dd HH:mm})" +
            (several ? $", and {recent.Count - 1} more time(s) in the last {ProductionHistory.ReplaceWindowDays} days" : "") + ".\n\n" +
            $"Should this calibration replace {(several ? "those records" : "that record")} in the production history " +
            "(e.g. the earlier calibration failed)? The replacement happens only when this calibration is sent to the " +
            "instrument; the earlier run files are kept.",
            "Replace", "Keep both");
        if (replace) _replaceIds = recent.Select(r => r.Id).ToList();
    }

    /// <summary>"replaces the fs20 record of 2026-09-20 14:32" — empty when nothing is replaced.</summary>
    private static string ReplaceText()
    {
        var old = ProductionHistory.Records.Where(r => _replaceIds.Contains(r.Id)).ToList();
        return old.Count switch
        {
            0 => "",
            1 => $"replaces the {old[0].Unit} record of {old[0].Date:yyyy-MM-dd HH:mm} in the production history",
            _ => $"replaces {old.Count} recent {old[0].Unit} records in the production history",
        };
    }

    // ---- production check (Production section) --------------------------------------------------
    // The history itself (viewing, references, delete) and the alarm settings live in Factory Setup ▸
    // Production History; this tool checks its results against it and adds the calibrations it sends.

    /// <summary>The production check of the current results against the production history (null = no results).</summary>
    [ObservableProperty] private ProductionCheck.CheckResult? _calCheck;

    /// <summary>The Wavelength Cal folder: each run's files (one subfolder per unit) AND the production
    /// history file (ProductionHistory.json). Changing it switches to the history in the new folder.
    /// Simulate… starts browsing there.</summary>
    public string ArchiveRoot
    {
        get => WvlCalArchive.ArchiveRoot;
        set
        {
            if (string.Equals(WvlCalArchive.ArchiveRoot, value, StringComparison.OrdinalIgnoreCase)) return;
            WvlCalArchive.ArchiveRoot = value;
            OnPropertyChanged();
            RefreshCalCheck();
        }
    }

    /// <summary>The history or the alarm settings changed (another tool, the procedure, a tolerance edit):
    /// re-check the results. Subscribed while the tool is open (InitializeAsync … CleanupAsync).</summary>
    private void OnProductionChanged() => _dispatcher.TryEnqueue(RefreshCalCheck);

    /// <summary>The current results as a calibration run (per LED: P Amp W E_L E_R E_L2 E_R2 S Err).</summary>
    private ProductionCheck.CalRun CandidateRun() => new(CurrentUnitName(), Results.Select(r =>
    {
        var s = r.Fit.Shape;
        return new[] { s.P, r.Fit.Amplitude, s.W, s.E_L, s.E_R, s.E_L2, s.E_R2, s.S, r.Fit.ErrOverAmp };
    }).ToArray());

    /// <summary>The current results as the 9 values per LED kept in the production history.</summary>
    public List<double[]> ResultLeds() => CandidateRun().Leds.ToList();

    /// <summary>Re-checks the current results against the other units in the production history.</summary>
    private void RefreshCalCheck()
    {
        if (Results.Count == 0) { CalCheck = null; return; }
        try
        {
            // A real calibration is checked as of now; a simulated one as of its recording, so the record
            // it was seeded from counts as its own system (left out), not as another unit.
            CalCheck = ProductionCheck.Check(CurrentUnitName(), CandidateRun(), ProductionHistory.Records,
                _simulatedUnit != null ? _simulatedWhen : DateTime.Now);
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: production check failed", ex);
            CalCheck = null;
        }
    }

    /// <summary>Applies a change to the history file; a failure (folder unreachable, file unreadable)
    /// is reported in the status line rather than lost.</summary>
    private bool ChangeHistory(Action change, string what)
    {
        bool ok = true;
        try { change(); }
        catch (Exception ex)
        {
            ok = false;
            AppLog.Error($"Production history: {what} failed", ex);
            StatusText = $"Production history: {what} FAILED — {ex.Message}";
        }
        RefreshCalCheck();
        return ok;
    }

    /// <summary>The production-check result recorded with a sent calibration.</summary>
    public string CheckLogText() => CalCheck is not { } c ? "not checked"
        : c.AnyOutside ? $"OUTSIDE ({ProductionAlarms.ToleranceText}; sent anyway): {c.OutsideList}"
        : c.Cells.Any(x => x.State == ProductionCheck.CheckState.Within) ? $"PASS ({ProductionAlarms.ToleranceText})"
        : "no production limits yet";

    /// <summary>The fit settings in words (kept with each history record for provenance).</summary>
    private string FitSettingsText() =>
        $"mixing {(FitMixing ? "fitted" : $"held {MixingFixValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}")}; " +
        $"S {(FitSymmetry ? "fitted" : $"held {SymmetryFixValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}")}";

    // ---- simulated calibration (refit recorded spectra — preview, and building the history) --------

    /// <summary>Unit whose recorded spectra the current results were replayed from; null for a real
    /// calibration. Static like the parked results, so it survives navigating away and back.</summary>
    private static string? _simulatedUnit;
    /// <summary>When the simulated recording was measured (its file time) — the date it is checked as.</summary>
    private static DateTime _simulatedWhen;

    /// <summary>The results are a SIMULATION: no run files were saved and Send is a dry run.</summary>
    public bool IsSimulatedResult => _simulatedUnit != null;

    private void ClearSimulated()
    {
        if (_simulatedUnit == null) return;
        _simulatedUnit = null;
        OnPropertyChanged(nameof(IsSimulatedResult));
        SendToInstrumentCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The archive unit a Spectra.txt belongs to: its folder (the parent when it sits in a
    /// date-stamped run folder, or an "OLD" or "Continuous" subfolder).</summary>
    private static string UnitFromPath(string spectraPath)
    {
        string dir = System.IO.Path.GetDirectoryName(spectraPath) ?? "";
        string name = System.IO.Path.GetFileName(dir);
        if (WvlCalArchive.IsRunFolder(name) || name.Equals("OLD", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Continuous", StringComparison.OrdinalIgnoreCase))
            name = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(dir) ?? "");
        return string.IsNullOrWhiteSpace(name) ? "simulated" : name;
    }

    /// <summary>Fits every LED of a recorded Spectra.txt with the PRODUCTION fit method (mixing held at
    /// 1.5, S fitted, standard start) — regardless of the Fit Settings panel — so a loaded spectra file
    /// always compares with the production history. Runs off the UI thread.</summary>
    private async Task<(WvlCalRecording Rec, LedFitResult[] Fits)> FitRecordingAsync(string spectraPath)
    {
        var rec = await Task.Run(() => WvlCalRecording.Load(spectraPath));

        // Fit only the LEDs that are actually LIT. A column whose peak is under 1% of the brightest LED
        // is noise (the weakest real LED seen, 944 nm, is ~6%); fitting noise yields nonsense. E.g. fs46
        // (Aug 17): an FS-4 unit recorded in 8-LED mode — its 4 lit LEDs are the FS-4 set, columns 5-8
        // are dark — so it loads as the 4-LED calibration it is.
        var peaks = rec.Raw.Select(col => col.Max()).ToArray();
        double brightest = peaks.Max();
        var lit = Enumerable.Range(0, peaks.Length).Where(j => peaks[j] >= 0.01 * brightest).ToArray();
        if (lit.Length != rec.LedCount)
        {
            if (lit.Length != 4 && lit.Length != 8)
                throw new System.IO.InvalidDataException(
                    $"{lit.Length} of {rec.LedCount} LEDs are lit — not a 4- or 8-LED calibration recording");
            rec = new WvlCalRecording
            {
                Wavelengths = rec.Wavelengths,
                Raw = lit.Select(j => rec.Raw[j]).ToArray(),
                TheirCurves = lit.Select(j => rec.TheirCurves[j]).ToArray(),
            };
        }

        var seeds = FsLedDefaults.LedsFor(isFs8: rec.LedCount >= 8);
        const bool legacyStart = true;
        var opts = LedFitOptions.Production;
        var fits = await Task.Run(() =>
        {
            var arr = new LedFitResult[rec.LedCount];
            for (int j = 0; j < rec.LedCount; j++)
            {
                int iPeak = 0;   // seed by the spectrum's own peak (as Verify file… does)
                for (int i = 1; i < rec.Raw[j].Length; i++)
                    if (rec.Raw[j][i] > rec.Raw[j][iPeak]) iPeak = i;
                var seed = seeds.OrderBy(s => Math.Abs(s.P - rec.Wavelengths[iPeak])).First();
                arr[j] = LedLineshapeFitter.Fit(rec.Wavelengths, rec.Raw[j], seed, legacyStart, opts);
            }
            return arr;
        });
        return (rec, fits);
    }

    /// <summary>
    /// Replays recorded Spectra.txt files (each a unit's last calibration run) through the real lineshape
    /// fitter with the CURRENT fit settings — no spectrometer or instrument. The LAST file is shown exactly
    /// like a finished calibration (results, plot, production check; that unit is left out of its own
    /// reference, as a real recalibration would be). Then the fits can be ADDED TO THE PRODUCTION HISTORY —
    /// how the first references are built. No run files are saved, and Send stays a dry run (a simulated
    /// calibration never reaches an instrument).
    /// </summary>
    public async Task SimulateCalibrationsAsync(IReadOnlyList<string> spectraPaths)
    {
        if (IsRunning || spectraPaths.Count == 0) return;
        await StopLiveAsync();

        var fitted = new List<(string Path, WvlCalRecording Rec, LedFitResult[] Fits)>();
        var failed = new List<string>();
        for (int k = 0; k < spectraPaths.Count; k++)
        {
            StatusText = $"Simulating {k + 1}/{spectraPaths.Count}: {UnitFromPath(spectraPaths[k])} — fitting recorded spectra…";
            try
            {
                var (rec, fits) = await FitRecordingAsync(spectraPaths[k]);
                fitted.Add((spectraPaths[k], rec, fits));
            }
            catch (Exception ex)
            {
                AppLog.Error($"Wavelength calibration: simulation from '{spectraPaths[k]}' failed", ex);
                failed.Add($"{UnitFromPath(spectraPaths[k])}: {ex.Message}");
            }
        }

        if (fitted.Count == 0)
        {
            StatusText = "Simulation failed: " + string.Join("; ", failed);
            return;
        }

        // Show the LAST one as the current (simulated) calibration.
        var (shownPath, shownRec, shownFits) = fitted[^1];
        bool fs8 = shownRec.LedCount >= 8;
        if (fs8 != IsFs8) InstrumentIndex = fs8 ? 1 : 0;   // the LED set follows the recording
        Results.Clear();
        _simulatedUnit = UnitFromPath(shownPath);
        _simulatedWhen = System.IO.File.GetLastWriteTime(shownPath);
        _replaceIds = new();   // a simulation is never sent (dry run), so it replaces nothing
        _runDir = null;
        for (int j = 0; j < shownFits.Length; j++)
            AddResultRow(shownRec.Wavelengths, j, shownFits[j], shownRec.Raw[j], showPlot: false);

        var series = new List<PlotSeries>();
        foreach (var r in Results)
        {
            int j = r.LedNumber - 1;
            series.Add(new PlotSeries
            {
                X = shownRec.Wavelengths, Y = shownRec.Raw[j], Name = $"{r.Label} recorded",
                Color = r.Color, Thickness = 1.6, YAxisId = "Primary", YAxisLabel = "Counts",
            });
            series.Add(new PlotSeries
            {
                X = shownRec.Wavelengths, Y = r.Curve, Name = $"{r.Label} fit ({r.Fit.Shape.P:F1} nm)",
                Color = FitColor, Thickness = 1.4, IsDashed = true, YAxisId = "Primary", YAxisLabel = "Counts",
            });
        }
        PlotUpdate?.Invoke(series, "Wavelength [nm]", $"SIMULATED — {_simulatedUnit} recorded spectra + fits");

        OnPropertyChanged(nameof(IsSimulatedResult));
        SendToInstrumentCommand.NotifyCanExecuteChanged();
        RefreshCalCheck();

        // Offer to add every fitted recording to the production history. The instrument type comes from
        // the recording (the LEDs lit: 8 = FS-8, 4 = FS-4); the pinhole is set by the user in the review
        // (default: the run's CalInfo.txt, else the standard 500 µm).
        const string fit = "production method: mixing held 1.5; S fitted";
        var records = fitted.Select(f => new ProductionRecord
        {
            Unit = UnitFromPath(f.Path),
            Instrument = ProductionHistory.InstrumentFor(f.Fits.Length),
            Pinhole = WvlCalArchive.ReadRunInfo(System.IO.Path.GetDirectoryName(f.Path) ?? "").Pinhole ?? StandardPinhole,
            Date = System.IO.File.GetLastWriteTime(f.Path),   // when the recording was measured
            Source = "Simulated from recorded spectra",
            SourceFile = f.Path,
            Fit = fit,
            Leds = f.Fits.Select(x => new[]
            {
                x.Shape.P, x.Amplitude, x.Shape.W, x.Shape.E_L, x.Shape.E_R, x.Shape.E_L2, x.Shape.E_R2, x.Shape.S, x.ErrOverAmp,
            }).ToList(),
        }).ToList();

        bool added = false;
        if (ReviewSimulatedAsync is { } review
            && await review(records, failed.Count > 0 ? $"Could not simulate: {string.Join("; ", failed)}." : null))
            added = ChangeHistory(() => { foreach (var r in records) ProductionHistory.Add(r); }, "adding the simulated calibrations");

        StatusText = $"SIMULATED calibration of {_simulatedUnit} (recorded spectra refit with the production fit method)" +
                     (added ? $"; {records.Count} record(s) added to the production history" : "; not added to the history") +
                     $". Send is a dry run. Production check: {CalCheck?.Summary ?? "n/a"}.";
        _lastResults = Results.ToList();
        _lastInstrumentIndex = InstrumentIndex;
        _lastResultsStatus = StatusText;
    }

    /// <summary>
    /// Writes the just-completed calibration to disk in the LEGACY tool's exact file formats
    /// (&lt;archive&gt;\&lt;unit&gt;, default Documents\FS Studio\Wavelength Cal): Spectra.txt (λ + per-LED
    /// measured/fitted pairs over the 250–1050 nm fit range, overwritten per run), WvlCal.txt +
    /// "WvlCal nc.txt" (per-LED en br expL expR amp err + E_L2 E_R2 S, overwritten; identical files —
    /// FS-8 has no correction offsets), and WvlCalData.txt (APPENDED history line: en amp br expL expR
    /// mixL mixR asym err per LED). Same semantics as the old tool: written on completion, BEFORE any
    /// send to the instrument — so every run is archived and comparable (Verify file… / Compare cals…).
    /// Returns the folder, or null on failure (file trouble never fails the calibration).
    /// Continuous-mode (all LEDs on) runs save to a "Continuous" subfolder so the standard
    /// one-at-a-time cal files are never overwritten by the alternative mode.
    /// </summary>
    private string? SaveCalFiles(double[] axis, List<double[]> measuredByLed, bool continuous)
    {
        try
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;

            // <archive>\<unit>\<yyyy-MM-dd HHmm>[ Continuous] (default archive Documents\FS Studio\Wavelength
            // Cal): user-visible and archival (the install dir is read-only for a packaged app; LocalState is
            // hidden under a GUID and wiped on uninstall). Per-unit subfolder so a factory PC calibrating many
            // instruments keeps each unit's files apart, and a date-stamped run folder so a re-calibration
            // never overwrites an earlier run. WvlCalData.txt (every run appended) stays at the unit level
            // (unit\Continuous for continuous-mode runs), as with the legacy tool.
            var now = DateTime.Now;
            string unit = CurrentUnitName();
            string unitDir = System.IO.Path.Combine(WvlCalArchive.ArchiveRoot, unit);
            string logDir = continuous ? System.IO.Path.Combine(unitDir, "Continuous") : unitDir;
            string dir = WvlCalArchive.NewRunFolder(unitDir, now, continuous);
            System.IO.Directory.CreateDirectory(dir);
            System.IO.Directory.CreateDirectory(logDir);

            // What was calibrated: Simulate… reads the instrument type and pinhole back from here.
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, WvlCalArchive.RunInfoFileName),
                $"Unit: {unit}\r\n" +
                $"Instrument: {(IsFs8 ? "FS-8" : "FS-4")}\r\n" +
                $"Pinhole: {PinholeText}\r\n" +
                $"Mode: {(continuous ? "Continuous" : "Step")}\r\n" +
                $"Integration time: {IntegrationTimeMs.ToString(ci)} ms\r\n" +
                $"Date: {now.ToString("yyyy-MM-dd HH:mm:ss", ci)}\r\n" +
                $"Software: FS Studio {typeof(WvlCalArchive).Assembly.GetName().Version}\r\n");

            var results = Results.ToList();

            var sb = new System.Text.StringBuilder();
            for (int p = 0; p < axis.Length; p++)
            {
                if (axis[p] <= 250 || axis[p] > 1050) continue;
                sb.Append(axis[p].ToString("F6", ci));
                for (int j = 0; j < results.Count; j++)
                    sb.Append('\t').Append(measuredByLed[j][p].ToString("F6", ci))
                      .Append('\t').Append(results[j].Curve[p].ToString("F6", ci));
                sb.Append("\r\n");
            }

            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "Spectra.txt"), sb.ToString());

            var cal = new System.Text.StringBuilder();
            var data = new System.Text.StringBuilder();
            foreach (var r in results)
            {
                var s = r.Fit.Shape;
                // Shape params to F5 (nm / dimensionless), amplitude F2, fit-quality F6 — the fit resolves
                // well below the old F2/F3, and the saved file is the archival record, so keep the digits.
                // All 7 lineshape parameters + RMSE are recorded: the legacy 6 columns first (en br
                // expL expR amp err — position-compatible with the old tool's readers), then E_L2 E_R2 S,
                // then RMSE (= err × 1000, the Results-table value) so the file reads like the table.
                cal.Append(s.P.ToString("F5", ci)).Append('\t').Append(s.W.ToString("F5", ci)).Append('\t')
                   .Append(s.E_L.ToString("F5", ci)).Append('\t').Append(s.E_R.ToString("F5", ci)).Append('\t')
                   .Append(r.Fit.Amplitude.ToString("F2", ci)).Append('\t')
                   .Append(r.Fit.ErrOverAmp.ToString("F6", ci)).Append('\t')
                   .Append(s.E_L2.ToString("F5", ci)).Append('\t')
                   .Append(s.E_R2.ToString("F5", ci)).Append('\t')
                   .Append(s.S.ToString("F5", ci)).Append('\t')
                   .Append(r.Fit.FitDiff.ToString("F4", ci)).Append("\r\n");
                data.Append(s.P.ToString("F5", ci)).Append('\t').Append(r.Fit.Amplitude.ToString("F2", ci)).Append('\t')
                    .Append(s.W.ToString("F5", ci)).Append('\t').Append(s.E_L.ToString("F5", ci)).Append('\t')
                    .Append(s.E_R.ToString("F5", ci)).Append('\t').Append(s.E_L2.ToString("F5", ci)).Append('\t')
                    .Append(s.E_R2.ToString("F5", ci)).Append('\t').Append(s.S.ToString("F5", ci)).Append('\t')
                    .Append(r.Fit.ErrOverAmp.ToString("F6", ci)).Append('\t');
            }

            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "WvlCal.txt"), cal.ToString());
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "WvlCal nc.txt"), cal.ToString());
            System.IO.File.AppendAllText(System.IO.Path.Combine(logDir, "WvlCalData.txt"), data.Append("\r\n").ToString());

            AppLog.Info($"Wavelength cal files saved to {dir}.");
            _runDir = dir;
            return dir;
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: saving cal files failed", ex);
            return null;
        }
    }

    /// <summary>During the sequence: the captured (dark-subtracted) LED spectrum drawn in the
    /// LED's own color, and the fitted curve in white, matching the ellipsometry
    /// measured-vs-model convention.</summary>
    private void ShowCapturePlot(double[] axis, double[] measured,
        double[] curve, Windows.UI.Color ledColor, double peakNm)
    {
        var series = new List<PlotSeries>
        {
            new()
            {
                X = axis, Y = measured,
                Name = "Captured (dark-subtracted)",
                Color = ledColor, Thickness = 2.0,
                YAxisId = "Primary", YAxisLabel = "Counts",
            },
        };

        series.Add(new PlotSeries
        {
            X = axis, Y = curve, Name = "Lineshape fit",
            Color = FitColor, Thickness = 2.2, IsDashed = true,
            YAxisId = "Primary", YAxisLabel = "Counts",
        });

        PlotUpdate?.Invoke(series, "Wavelength [nm]", $"LED @ {peakNm:F1} nm");
    }

    [RelayCommand]
    private void CancelCalibration() => _seqCts?.Cancel();

    // ---- send to instrument ----------------------------------------------

    private bool CanSendToInstrument()
        => (IsFsConnected || IsSimulatedResult)   // a simulated cal's Send is a dry run (no instrument needed)
           && !IsRunning && Results.Count > 0 && Results.Count == (IsFs8 ? 8 : 4);

    /// <summary>Raised after a send attempt so the view can show an explicit verification dialog
    /// (ok, message). The status line alone was too easy to miss for a factory-critical write.</summary>
    public event Action<bool, string>? SendCompleted;

    /// <summary>Set by the Wavelength Calibration procedure: an acknowledged send fills in this production-history
    /// record (the procedure's run) instead of adding a new one. Null for the stand-alone tool.</summary>
    public string? ProcedureRecordId { get; set; }

    /// <summary>The last send's outcome: true = the instrument acknowledged it, false = failed or dry run,
    /// null = nothing sent (e.g. "Send anyway" declined).</summary>
    public bool? LastSendOk { get; private set; }

    [RelayCommand(CanExecute = nameof(CanSendToInstrument))]
    private async Task SendToInstrumentAsync()
    {
        LastSendOk = null;
        // Out-of-limit values warn (never block): a genuinely different LED batch is legitimate.
        if (CalCheck is { AnyOutside: true } check && ConfirmAsync is { } confirm
            && !await confirm("Beyond the production limits",
                $"This calibration has values outside the production limits ({ProductionAlarms.ToleranceText}) " +
                $"of the other units' calibrations:\n\n" +
                $"{check.OutsideList}\n\nThe values outside the limits are shown in red on the Results tab (hover for the range). " +
                "Send it to the instrument anyway, or Cancel to review or recalibrate.",
                "Send anyway", null))
            return;

        // A SIMULATED calibration is never written to an instrument: dry run only. (Simulated fits enter
        // the production history through Simulate…'s own "Add to history" prompt, not through Send.)
        if (IsSimulatedResult)
        {
            StatusText = "Dry run: the simulated calibration was NOT sent to the instrument.";
            LastSendOk = false;
            SendCompleted?.Invoke(false,
                "This is a simulated calibration (recorded spectra refit), so Send was a dry run: nothing was " +
                "written to the instrument and nothing was added to the production history.");
            return;
        }

        var fits = Results.Select(r => r.Fit).ToList();
        bool ok = false;
        try
        {
            ok = await _fs.SendLedLineshapesAsync(fits);
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: send lineshapes failed", ex);
        }
        // New LED peaks, even after a failed send (the FS-1 applies each LED before acknowledging it): Real Time measures
        // its grid again.
        AppServices.Measurement.ForgetInstrumentGrid();

        StatusText = ok
            ? $"Sent {fits.Count} LED lineshapes to the instrument."
            : $"Sending lineshapes to the instrument FAILED. {_fs.LastCalError}".TrimEnd();
        _lastResultsStatus = StatusText;   // keep the send outcome if the user navigates away
        LastSendOk = ok;

        // Production history: every calibration the instrument ACKNOWLEDGED is recorded (with the fit
        // settings and the production-check outcome it was sent under) and becomes that unit's reference.
        // If the user chose Replace at Calibrate, the recent same-configuration record(s) go now.
        string replaced = "";
        if (ok)
        {
            try
            {
                var rec = new ProductionRecord
                {
                    Unit = CurrentUnitName(),
                    Instrument = IsFs8 ? "FS-8" : "FS-4",
                    Pinhole = PinholeText,
                    Date = DateTime.Now,
                    Source = "Sent to instrument",
                    SourceFile = _runDir,
                    Fit = FitSettingsText(),
                    Check = CheckLogText(),
                    Leds = CandidateRun().Leds.ToList(),
                };
                replaced = ReplaceText();
                foreach (var old in ProductionHistory.Records.Where(r => _replaceIds.Contains(r.Id)
                             && string.Equals(r.Unit, rec.Unit, StringComparison.OrdinalIgnoreCase)
                             && r.InstrumentType == rec.Instrument && r.Pinhole == rec.Pinhole))
                    ProductionHistory.Delete(old.Id);
                _replaceIds = new();
                if (ProcedureRecordId is { } id)
                    ProductionHistory.Update(id, r =>
                    {
                        r.Instrument = rec.Instrument; r.Pinhole = rec.Pinhole; r.Source = rec.Source;
                        r.SourceFile = rec.SourceFile; r.Fit = rec.Fit; r.Check = rec.Check; r.Leds = rec.Leds;
                    });
                else ProductionHistory.Add(rec);
                RefreshCalCheck();
            }
            catch (Exception ex)
            {
                AppLog.Error("Wavelength calibration: recording the calibration in the production history failed", ex);
            }
        }

        SendCompleted?.Invoke(ok, ok
            ? $"All {fits.Count} LED lineshapes were written to the instrument, and the instrument " +
              "acknowledged every record.\n\nThe new wavelength calibration is now stored on the instrument." +
              (replaced.Length > 0 ? $"\n\nIn the production history, this calibration {replaced}." : "")
            : "The calibration was NOT stored on the instrument.\n\n" +
              (_fs.LastCalError ?? "See the diagnostic log (Options ▸ Diagnostics) for the failure detail."));
    }

    // ---- TEMPORARY: verify the fitter against a recorded legacy-tool cal -------------------

    /// <summary>
    /// TEMPORARY bring-up aid (planned for removal once trust is established): opens a
    /// Spectra.txt recorded by the OLD factory tool, fits its raw spectra with OUR fitter, and
    /// compares against the recorded results (companion files in the same folder, parsed by
    /// <see cref="WvlCalRecording"/>). Returns the comparison report for the view's dialog, or
    /// null on failure (StatusText says why). Leaves the live view STOPPED so the overlay plot
    /// stays visible; the view resumes it when the report dialog closes.
    /// </summary>
    public async Task<string?> VerifyRecordedCalAsync(string spectraPath)
    {
        if (IsRunning) return null;
        await StopLiveAsync();
        try
        {
            var rec = await Task.Run(() => WvlCalRecording.Load(spectraPath));
            var seeds = FsLedDefaults.LedsFor(isFs8: rec.LedCount >= 8);
            bool legacyStart = !UseSeededFitStart;

            var fits = await Task.Run(() =>
            {
                var arr = new LedFitResult[rec.LedCount];
                for (int j = 0; j < rec.LedCount; j++)
                {
                    // Seed by the spectrum's own peak (column order is LED order, but
                    // nearest-peak matching keeps this robust for any recording vintage).
                    int iPeak = 0;
                    for (int i = 1; i < rec.Raw[j].Length; i++)
                        if (rec.Raw[j][i] > rec.Raw[j][iPeak]) iPeak = i;
                    double peakNm = rec.Wavelengths[iPeak];
                    var seed = seeds.OrderBy(s => Math.Abs(s.P - peakNm)).First();
                    arr[j] = LedLineshapeFitter.Fit(rec.Wavelengths, rec.Raw[j], seed, legacyStart);
                }

                return arr;
            });

            // Tab-delimited so the report pastes straight into Excel: a header row, then per LED
            // a "fit" row (our result) and a "recorded" row (the legacy tool's result).
            var report = new System.Text.StringBuilder();
            var series = new List<PlotSeries>();
            double maxAbsDp = 0, worstCurve = 0;

            report.AppendLine($"Recorded cal\t{System.IO.Path.GetFileName(spectraPath)}\t{rec.LedCount} LEDs\treference: {rec.ReferenceSource}\tfit: {(legacyStart ? "legacy staged" : "seeded")}");
            report.AppendLine("LED\tSource\tP\tW\tA\tE_L\tE_R\tE_L2\tE_R2\tS\terr\tcurveRMS/A\twarning");

            string N(double v, string fmt) => v.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture);

            for (int j = 0; j < rec.LedCount; j++)
            {
                var fit = fits[j];
                var s = fit.Shape;

                // Our fitted curve on the recorded axis + RMS against THEIR recorded curve.
                var curve = new double[rec.Wavelengths.Length];
                double sumSq = 0;
                for (int i = 0; i < curve.Length; i++)
                {
                    curve[i] = fit.Amplitude * s.Evaluate(rec.Wavelengths[i]);
                    double d = curve[i] - rec.TheirCurves[j][i];
                    sumSq += d * d;
                }

                double curveRms = fit.Amplitude > 0 ? Math.Sqrt(sumSq / curve.Length) / fit.Amplitude : double.NaN;
                worstCurve = Math.Max(worstCurve, curveRms);

                var r = rec.Reference?[j];

                // Round our values to the SAME decimal count the file used for each column (the
                // legacy tool wrote different precision per column and per file), so a true match
                // shows a diff of exactly zero.
                int enDp = r?.EnDp ?? 3, brDp = r?.BrDp ?? 3, ampDp = r?.AmpDp ?? 1;
                int elDp = r?.ExpLDp ?? 3, erDp = r?.ExpRDp ?? 3, errDp = r?.ErrDp ?? 4;
                int mlDp = r?.MixLDp ?? 3, mrDp = r?.MixRDp ?? 3, aDp = r?.AsymDp ?? 4;
                string R(double v, int dp)
                {
                    v = Math.Round(v, dp);
                    if (v == 0) v = 0;   // never print "-0.000"
                    return v.ToString("F" + dp, System.Globalization.CultureInfo.InvariantCulture);
                }

                report.AppendLine(
                    $"{j}\tfit\t{R(s.P, enDp)}\t{R(s.W, brDp)}\t{R(fit.Amplitude, ampDp)}\t" +
                    $"{R(s.E_L, elDp)}\t{R(s.E_R, erDp)}\t{R(s.E_L2, mlDp)}\t{R(s.E_R2, mrDp)}\t" +
                    $"{R(s.S, aDp)}\t{R(fit.ErrOverAmp, errDp)}\t{N(curveRms, "E2")}\t{fit.Warning ?? ""}");

                if (r != null)
                {
                    maxAbsDp = Math.Max(maxAbsDp, Math.Abs(s.P - r.En));
                    report.AppendLine(
                        $"{j}\trecorded\t{R(r.En, enDp)}\t{R(r.Br, brDp)}\t{R(r.Amp, ampDp)}\t" +
                        $"{R(r.ExpL, elDp)}\t{R(r.ExpR, erDp)}\t" +
                        $"{(r.MixL is double ml ? R(ml, mlDp) : "")}\t{(r.MixR is double mr ? R(mr, mrDp) : "")}\t" +
                        $"{(r.Asym is double a ? R(a, aDp) : "")}\t{R(r.Err, errDp)}\t\t");
                    report.AppendLine(
                        $"{j}\tdiff\t{R(Math.Round(s.P, enDp) - r.En, enDp)}\t{R(Math.Round(s.W, brDp) - r.Br, brDp)}\t{R(Math.Round(fit.Amplitude, ampDp) - r.Amp, ampDp)}\t" +
                        $"{R(Math.Round(s.E_L, elDp) - r.ExpL, elDp)}\t{R(Math.Round(s.E_R, erDp) - r.ExpR, erDp)}\t" +
                        $"{(r.MixL is double ml2 ? R(Math.Round(s.E_L2, mlDp) - ml2, mlDp) : "")}\t{(r.MixR is double mr2 ? R(Math.Round(s.E_R2, mrDp) - mr2, mrDp) : "")}\t" +
                        $"{(r.Asym is double a2 ? R(Math.Round(s.S, aDp) - a2, aDp) : "")}\t{R(Math.Round(fit.ErrOverAmp, errDp) - r.Err, errDp)}\t\t");
                }

                report.AppendLine();   // blank row between LEDs

                var color = LedColorFor(s.P);
                series.Add(new PlotSeries
                {
                    X = rec.Wavelengths, Y = rec.Raw[j], Name = $"LED{j} recorded ({s.P:F0} nm)",
                    Color = color, Thickness = 1.6, YAxisId = "Primary", YAxisLabel = "Counts",
                });
                // Blue-gray, not gray: the IR LEDs themselves now render gray/charcoal.
                series.Add(new PlotSeries
                {
                    X = rec.Wavelengths, Y = rec.TheirCurves[j], Name = $"LED{j} legacy fit",
                    Color = Windows.UI.Color.FromArgb(255, 0x7A, 0x9C, 0xC6), Thickness = 1.2,
                    YAxisId = "Primary", YAxisLabel = "Counts",
                });
                series.Add(new PlotSeries
                {
                    X = rec.Wavelengths, Y = curve, Name = $"LED{j} our fit",
                    Color = FitColor, Thickness = 1.6, IsDashed = true,
                    YAxisId = "Primary", YAxisLabel = "Counts",
                });
            }

            report.AppendLine(rec.Reference != null
                ? $"max |dP|\t{N(maxAbsDp, "F3")} nm\tworst curveRMS/A\t{N(worstCurve, "E2")}"
                : "No recorded parameter files found (WvlCal nc.txt / WvlCal.txt / WvlCalData.txt in the same folder) — " +
                  $"curve comparison only; worst curveRMS/A {N(worstCurve, "E2")}");

            PlotUpdate?.Invoke(series, "Wavelength [nm]",
                $"Recorded cal replay — {System.IO.Path.GetFileName(spectraPath)}");
            StatusText = rec.Reference != null
                ? $"Recorded cal replayed: max |ΔP| {maxAbsDp:F3} nm vs {rec.ReferenceSource}."
                : "Recorded cal replayed (no parameter files found — curve comparison only).";
            return report.ToString();
        }
        catch (Exception ex)
        {
            StatusText = $"Recorded-cal verify failed: {ex.Message}";
            AppLog.Error("Wavelength calibration: recorded-cal verify failed", ex);
            return null;
        }
    }

    /// <summary>Resumes the live view after the verification report dialog closes.</summary>
    public void ResumeLiveAfterVerify()
    {
        if (SpectrometerReady && !IsRunning) StartLive();
    }

    /// <summary>
    /// TEMPORARY analysis aid (user request): compare TWO wavelength-cal parameter sets — e.g.
    /// the spectrometer-based cal vs the parameters later determined from an off-sample
    /// measurement — LED by LED, plus a systematic-error analysis of the peak positions:
    /// mean shift and a linear λ-trend (offset + scale), which is exactly what a spectrometer
    /// wavelength-axis error would produce. Accepts WvlCal.txt / "WvlCal nc.txt" /
    /// WvlCalData.txt (last line) formats. Tab-delimited for Excel.
    /// </summary>
    public string? CompareCalFiles(string pathA, string pathB)
    {
        try
        {
            var a = WvlCalRecording.LoadParameterFile(pathA);
            var b = WvlCalRecording.LoadParameterFile(pathB);

            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string N(double v, string fmt) => v.ToString(fmt, ci);

            // Pair by nearest peak (handles differing LED counts / orders).
            var pairs = new List<(WvlCalRecordedRef A, WvlCalRecordedRef B)>();
            foreach (var ra in a)
            {
                var rb = b.OrderBy(x => Math.Abs(x.En - ra.En)).First();
                if (Math.Abs(rb.En - ra.En) <= 30) pairs.Add((ra, rb));
            }

            if (pairs.Count == 0)
            {
                StatusText = "Cal comparison: no LEDs could be matched between the two files.";
                return null;
            }

            var report = new System.Text.StringBuilder();
            report.AppendLine($"Cal comparison\tA = {System.IO.Path.GetFileName(pathA)}\tB = {System.IO.Path.GetFileName(pathB)}\tdiff = B − A");
            report.AppendLine("LED\tSource\tP\tW\tE_L\tE_R\tE_L2\tE_R2\tS\tA\terr");

            string M(double? v, string fmt) => v is double d ? N(d, fmt) : "";
            for (int j = 0; j < pairs.Count; j++)
            {
                var (ra, rb) = pairs[j];
                report.AppendLine($"{j}\tA\t{N(ra.En, "F3")}\t{N(ra.Br, "F3")}\t{N(ra.ExpL, "F3")}\t{N(ra.ExpR, "F3")}\t" +
                    $"{M(ra.MixL, "F3")}\t{M(ra.MixR, "F3")}\t{M(ra.Asym, "F4")}\t{N(ra.Amp, "F1")}\t{N(ra.Err, "F4")}");
                report.AppendLine($"{j}\tB\t{N(rb.En, "F3")}\t{N(rb.Br, "F3")}\t{N(rb.ExpL, "F3")}\t{N(rb.ExpR, "F3")}\t" +
                    $"{M(rb.MixL, "F3")}\t{M(rb.MixR, "F3")}\t{M(rb.Asym, "F4")}\t{N(rb.Amp, "F1")}\t{N(rb.Err, "F4")}");
                report.AppendLine($"{j}\tdiff\t{N(rb.En - ra.En, "F3")}\t{N(rb.Br - ra.Br, "F3")}\t{N(rb.ExpL - ra.ExpL, "F3")}\t{N(rb.ExpR - ra.ExpR, "F3")}\t" +
                    $"{M(rb.MixL - ra.MixL, "F3")}\t{M(rb.MixR - ra.MixR, "F3")}\t{M(rb.Asym - ra.Asym, "F4")}\t{N(rb.Amp - ra.Amp, "F1")}\t{N(rb.Err - ra.Err, "F4")}");
                report.AppendLine();
            }

            // Systematic ΔP analysis: mean ± std, and the linear trend ΔP = offset + slope·(λ − 600)
            // — a pure wavelength-axis OFFSET shows as the offset term, a SCALE error as the slope.
            double[] lam = pairs.Select(p => p.A.En).ToArray();
            double[] dP = pairs.Select(p => p.B.En - p.A.En).ToArray();
            double mean = dP.Average();
            double std = Math.Sqrt(dP.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, dP.Length - 1));
            double mx = lam.Average();
            double sxx = lam.Sum(x => (x - mx) * (x - mx));
            double slope = sxx > 0 ? lam.Zip(dP, (x, y) => (x - mx) * (y - mean)).Sum() / sxx : 0;
            double offAt600 = mean + slope * (600 - mx);

            report.AppendLine($"ΔP mean\t{N(mean, "F3")} nm\tstd\t{N(std, "F3")} nm");
            report.AppendLine($"ΔP trend\toffset at 600 nm\t{N(offAt600, "F3")} nm\tslope\t{N(slope * 100, "F3")} nm per 100 nm");
            report.AppendLine($"ΔW mean\t{N(pairs.Average(p => p.B.Br - p.A.Br), "F3")} nm");
            report.AppendLine("Interpretation: a nonzero ΔP offset with ~zero slope = spectrometer wavelength-axis shift; " +
                "a nonzero slope = axis scale error; scattered ΔP with no trend = per-LED effects, not the axis.");

            StatusText = $"Cal comparison: ΔP mean {mean:F3} nm (std {std:F3}), trend {slope * 100:F3} nm/100 nm over {pairs.Count} LEDs.";
            return report.ToString();
        }
        catch (Exception ex)
        {
            StatusText = $"Cal comparison failed: {ex.Message}";
            AppLog.Error("Wavelength calibration: cal comparison failed", ex);
            return null;
        }
    }
}
