using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>The mode pages available in the Measurement panel's selector bar: Measure (<see cref="Map"/>: by recipe,
/// Single Point or a map) and Real Time (<see cref="Dynamic"/>). The Single page went: Measure's Single Point does it.</summary>
public enum MeasurementPanelMode
{
    Dynamic,
    Map,
}

/// <summary>
/// Umbrella view model for the Measurement panel. Owns the shared header state (connection,
/// model, acquisition time, alignment) and the per-mode child view models (<see cref="Single"/>,
/// <see cref="Dynamic"/>). The panel switches content via a SelectorBar.
/// </summary>
public sealed partial class MeasurementViewModel : ObservableObject
{
    private readonly IFsApiService _api;
    private readonly MeasurementCoordinator _coordinator;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _alignTimer;
    private bool _alignmentActive;
    private bool _alignPollInFlight;
    // FS-API v2 alignment (firmware 9.x+): StartAlign / GetAlign / StopAlign instead of dynamic + fast mode.
    private bool _alignViaApi2;
    private uint _lastAlignSeq;
    private readonly System.Diagnostics.Stopwatch _alignStartWatch = new();
    private readonly SemaphoreSlim _alignGate = new(1, 1);
    private Task? _connectTask;
    private bool _modelsLoaded;           // the instrument's model list was read on this connection
    private bool _autoReconnecting;       // an auto-reconnect loop is in flight
    private bool _wasConnected;           // a connect handshake settled, so an unexpected drop should auto-reconnect
    private string? _connectedHost;       // the host of the connection that last settled (the automatic reconnect's)
    private int _disconnectsAtConnect;    // the service's UserDisconnects when the last connect settled
    private int _disconnectsSeen;         // the service's UserDisconnects at the last connection-state change
    private int _refusalRetry;            // the pending retry after a refused claim (a newer refusal replaces it)
    private bool _retryingAfterRefusal;   // that retry's connect is running (its own refusal schedules no further retry)
    private const int MaxAutoReconnects = 3;
    // Firmware 9.09 and earlier crash, and restart, at Start Dynamic when no web page has been opened since power-up: the
    // instruments where a Start Dynamic did that (live alignment isn't started there again until the page has been opened),
    // and the note that says so until the next connect.
    private readonly System.Collections.Generic.HashSet<string> _noDynamicEngine = new(StringComparer.OrdinalIgnoreCase);
    private string? _restartNote;
    private bool _alignReconnecting;      // live alignment reconnects after a refused Fast Mode: that drop doesn't end it

    [ObservableProperty]
    private double _acquisitionTimeSeconds = 2.5;

    // ---- Measurement-time display (whole-ish numbers + auto-ranging unit) ----------------------------
    // AcquisitionTimeSeconds is the canonical value (seconds, what cmd 18 needs). The UI shows it as a
    // number + a unit (s / ms / µs) chosen so the number stays readable: typing a value auto-switches to
    // the unit that reads cleanest (0.001 s -> 1 ms; 3000 ms -> 3 s; 0.0003 s -> 300 µs). The fastest
    // measurement (0.0003 s = 300 µs) drives why µs is needed to keep whole numbers.
    private const double MinAcqSeconds = 0.0003; // the instrument's fastest measurement time
    private const double MaxAcqSeconds = 300.0;  // the instrument's longest (cmd 18 clamps there)
    private static readonly double[] TimeUnitFactors = { 1.0, 1e-3, 1e-6 }; // 0=s, 1=ms, 2=µs
    private bool _syncingTime; // guards the MeasTimeValue <-> MeasTimeUnitIndex round-trip

    /// <summary>Measurement-time display unit: 0=s, 1=ms, 2=µs (bound to the unit selector on the right).</summary>
    [ObservableProperty]
    private int _measTimeUnitIndex = 1;

    /// <summary>The measurement time as shown in the box, in the currently selected unit.</summary>
    [ObservableProperty]
    private double _measTimeValue = 2.5;

    // User typed a value: convert it to seconds (canonical), then auto-switch to the cleanest unit and
    // re-display the value in it (0.001 s -> 1 ms; 3000 ms -> 3 s; 0.0003 s -> 300 µs).
    partial void OnMeasTimeValueChanged(double value)
    {
        if (_syncingTime) return;
        // A cleared box (NaN) or no time: the last time comes back, in its unit.
        if (!double.IsFinite(value) || value <= 0)
        {
            SyncTimeDisplay(MeasTimeUnitIndex);
            return;
        }
        double seconds = Math.Clamp(value * TimeUnitFactors[MeasTimeUnitIndex], MinAcqSeconds, MaxAcqSeconds);
        AcquisitionTimeSeconds = seconds;
        SyncTimeDisplay(BestTimeUnitIndex(seconds));
    }

    // User changed the UNIT: keep the same physical time and CONVERT the displayed number (1000 ms -> 1 s,
    // never 1000 s). The canonical AcquisitionTimeSeconds is unchanged here.
    partial void OnMeasTimeUnitIndexChanged(int value)
    {
        if (_syncingTime) return;
        SyncTimeDisplay(value);
    }

    /// <summary>Re-displays AcquisitionTimeSeconds in <paramref name="unitIndex"/>, setting the unit and the
    /// boxed number together (guarded so neither setter re-enters and corrupts the canonical value).</summary>
    private void SyncTimeDisplay(int unitIndex)
    {
        _syncingTime = true;
        MeasTimeUnitIndex = unitIndex;
        InstrumentSettings.Current.AcquisitionTimeUnitIndex = unitIndex;   // remembered across restarts
        int decimals = unitIndex == 2 ? 1 : unitIndex == 1 ? 2 : 3;
        MeasTimeValue = Math.Round(AcquisitionTimeSeconds / TimeUnitFactors[unitIndex], decimals);
        _syncingTime = false;
    }

    /// <summary>Largest unit (s &gt; ms &gt; µs) for which the value reads >= 1 — keeps the number clean.</summary>
    private static int BestTimeUnitIndex(double seconds)
        => seconds >= 1.0 ? 0 : seconds >= 1e-3 ? 1 : 2;

    [ObservableProperty]
    private FsModel? _selectedModel;

    [ObservableProperty]
    private FsConnectionState _connectionState;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private MeasurementPanelMode _selectedPanelMode = MeasurementPanelMode.Map;

    [ObservableProperty]
    private bool _isAligning;

    [ObservableProperty]
    private double _alignX;

    [ObservableProperty]
    private double _alignY;

    [ObservableProperty]
    private double _aveIntensity;

    /// <summary>Each LED's intensity from the latest live-alignment reading (firmware 9.08), in LED order; null before one.</summary>
    [ObservableProperty]
    private float[]? _ledIntensities;

    /// <summary>The connected instrument's LED lineshapes (its wavelength calibration), read once per connection as live
    /// alignment starts: the Signal Display draws each LED's shape scaled by its intensity.</summary>
    [ObservableProperty]
    private Data.LedLineshape[]? _ledLineshapes;

    // ---- Live signal on request: the Signal Display and Motor Movement show it while they are open. Live alignment
    // then runs, and comes back (shortly after, so a burst of jogs re-homes the polarizer once) when a measurement or
    // a stage move has stopped it.
    private int _liveSignalWanted;
    private bool _liveSignalStarted;   // live alignment was started for them (not by the user's Live Align)
    private bool _liveSignalResuming;  // inside ResumeLiveSignal's own start of it: the last measurement's note stays
    private DispatcherQueueTimer? _liveSignalTimer;

    /// <summary>A view showing the live signal opened (<paramref name="on"/>) or closed.</summary>
    public void WantLiveSignal(bool on)
    {
        _liveSignalWanted = Math.Max(0, _liveSignalWanted + (on ? 1 : -1));
        if (on) ResumeLiveSignalSoon(immediately: true);
        else if (_liveSignalWanted == 0 && _liveSignalStarted)
        {
            _liveSignalStarted = false;
            if (IsAligning) IsAligning = false;
        }
    }

    /// <summary>Something that stopped live alignment has finished: start it again if a view still wants it.</summary>
    private void ResumeLiveSignalSoon(bool immediately = false)
    {
        if (_liveSignalWanted == 0) return;
        if (_liveSignalTimer is null)
        {
            _liveSignalTimer = _dispatcher.CreateTimer();
            _liveSignalTimer.IsRepeating = false;
            _liveSignalTimer.Tick += (_, _) => ResumeLiveSignal();
        }
        _liveSignalTimer.Stop();
        _liveSignalTimer.Interval = TimeSpan.FromMilliseconds(immediately ? 50 : 1500);
        _liveSignalTimer.Start();
    }

    private void ResumeLiveSignal()
    {
        if (_liveSignalWanted == 0 || IsAligning || !IsConnected || IsBusy || Map.StageBusy || Map.IsRunning || Dynamic.IsRunning) return;
        // Not before the connect handshake is through: it reads the firmware's command list (which picks the FS-API
        // alignment), and its cleanup would stop the alignment (141) or answer it busy.
        if (!_api.ControlSettled)
        {
            ResumeLiveSignalSoon();
            return;
        }
        _liveSignalStarted = true;
        _liveSignalResuming = true;
        try { IsAligning = true; }
        finally { _liveSignalResuming = false; }
    }

    // ---- Angle Detector (the front-align detector: senses the angle of incidence / sample tilt) ----
    // Units with the detector report it with every v2 alignment reading. A two-channel (Y-only) detector
    // gives a unitless value in about ±0.9; a four-quadrant one gives X and Y beam angles in degrees.
    // From firmware 9.25 the reading also carries the angle of incidence the instrument works out from it (the angle
    // a measurement taken now reports). On a Y-only unit the readouts show that angle, named AOI, in place of the
    // unitless number.
    private double _angleDetectorX, _angleDetectorY;
    private double? _angleOfIncidence;   // null: not reported (older firmware), or no signal in this reading
    private bool _angleDetectorReading;
    private bool? _hasAngleDetector;   // per connection: null = not asked yet (cmd 60 bit 14)

    /// <summary>Shown while aligning through FS-API v2 on a unit that has the detector.</summary>
    public bool ShowAngleDetector => IsConnected && _hasAngleDetector == true && _alignViaApi2 && _angleDetectorReading;

    /// <summary>A Y-only detector reports FrontX as exactly 0 (FS-API cap bit 3 says so on newer firmware).</summary>
    private bool AngleDetectorYOnly => (_api.Api2Info?.Capabilities & 8) != 0 || _angleDetectorX == 0;

    /// <summary>The readouts show the angle of incidence: the instrument gives it with each reading (firmware 9.25)
    /// and the detector is the Y-only one.</summary>
    private bool ShowsAngleOfIncidence => _api.Api2Info?.ReportsAlignAngle == true && AngleDetectorYOnly;

    private string AngleOfIncidenceText => _angleOfIncidence is { } aoi ? $"{aoi:0.000}°" : "—";

    /// <summary>The name of the angle readout in the Signal Display and Motor Movement.</summary>
    public string AngleLabel => ShowsAngleOfIncidence ? "AOI" : "Angle";

    /// <summary>Its name in the alignment monitor, and the tooltip there.</summary>
    public string AngleDetectorLabel => ShowsAngleOfIncidence ? "AOI" : "Angle Detector";

    public string AngleDetectorTip => ShowsAngleOfIncidence
        ? "The angle of incidence at the sample, from the angle detector. A measurement taken now is analyzed at this angle. " +
          "It follows tilt in the plane of incidence; tilt out of the plane is handled by high accuracy measurements."
        : "The angle detector (front-align detector) senses the angle of incidence and sample tilt; the instrument uses it to correct the angle of incidence.";

    public string AngleDetectorText => IsAlignPreparing ? string.Empty
        : ShowsAngleOfIncidence ? AngleOfIncidenceText
        : AngleDetectorYOnly ? $"{_angleDetectorY:0.000}"
        : $"X {_angleDetectorX:0.000}°  Y {_angleDetectorY:0.000}°";

    // ---- Motor Movement's bare numbers: "—" until a live reading ----

    private bool HasLiveReading => IsConnected && IsAligning && !IsAlignPreparing;

    public string SignalValueText => HasLiveReading ? $"{AveIntensity:0.00}" : "—";

    public string AlignXValueText => HasLiveReading ? $"{AlignX:0.000}" : "—";

    public string AlignYValueText => HasLiveReading ? $"{AlignY:0.000}" : "—";

    public string AngleValueText => !HasLiveReading || !_angleDetectorReading ? "—"
        : ShowsAngleOfIncidence ? AngleOfIncidenceText
        : AngleDetectorYOnly ? $"{_angleDetectorY:0.000}"
        : $"{_angleDetectorX:0.000}°, {_angleDetectorY:0.000}°";

    /// <summary>The unit has the angle detector (Motor Movement shows its number).</summary>
    public bool HasAngleDetector => IsConnected && _hasAngleDetector == true;

    private void RaiseLiveNumbers()
    {
        OnPropertyChanged(nameof(SignalValueText));
        OnPropertyChanged(nameof(AlignXValueText));
        OnPropertyChanged(nameof(AlignYValueText));
        OnPropertyChanged(nameof(AngleValueText));
        OnPropertyChanged(nameof(HasAngleDetector));
        RaiseAngleNames();
    }

    /// <summary>Angle or AOI: set by the connected unit's firmware and detector.</summary>
    private void RaiseAngleNames()
    {
        OnPropertyChanged(nameof(AngleLabel));
        OnPropertyChanged(nameof(AngleDetectorLabel));
        OnPropertyChanged(nameof(AngleDetectorTip));
    }

    private void SetAngleDetector(double x, double y, double? angleOfIncidence)
    {
        bool showedAoi = ShowsAngleOfIncidence;
        _angleDetectorX = x;
        _angleDetectorY = y;
        _angleOfIncidence = angleOfIncidence;
        _angleDetectorReading = true;
        OnPropertyChanged(nameof(AngleDetectorText));
        OnPropertyChanged(nameof(AngleValueText));
        OnPropertyChanged(nameof(ShowAngleDetector));
        if (ShowsAngleOfIncidence != showedAoi) RaiseAngleNames();   // a four-quadrant unit's first reading: its two angles, not AOI
    }

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _alignError = string.Empty;

    /// <summary>Measurement type dropdown: 0 = Ellipsometry (default), 1 = Transmission Intensity, 2 = Mueller Matrix.</summary>
    [ObservableProperty]
    private int _measurementTypeIndex;

    public bool IsTransmissionMeasurement => MeasurementTypeIndex == 1;

    /// <summary>A Mueller matrix measurement (Single Point only): the instrument measures at each of its calibrated
    /// polarizer positions for the time set, and the matrix shows on the Graphs panel's Mueller tab; a reflection
    /// measurement also loads its N, C, S as the measured data (Auto-Fit as after Single Point).</summary>
    public bool IsMuellerMeasurement => MeasurementTypeIndex == 2;

    /// <summary>Mueller matrix: the source and detector face each other with the sample between them. Measured and
    /// computed as in reflection, in the same frame; it skips the alignment step and is recorded with the data.</summary>
    [ObservableProperty]
    private bool _straightThrough;

    /// <summary>Single Point's Straight-through checkbox, in place of High accuracy, for a Mueller matrix measurement.</summary>
    public bool ShowStraightThrough => IsMapSinglePoint && IsMuellerMeasurement;

    /// <summary>Single and Real Time measure with high accuracy (the FS-1's Zone Average; Map mode's recipes set their own).</summary>
    [ObservableProperty]
    private bool _highAccuracy;

    partial void OnHighAccuracyChanged(bool value) => InstrumentSettings.Current.HighAccuracy = value;

    /// <summary>The instrument can measure high accuracy (firmware 9.02 and a polarizer motor), or isn't connected (not
    /// known yet): the options stay in place when the connection drops (a drop clears the firmware's command list) and
    /// hide only on a connected unit that can't do it.</summary>
    private bool HighAccuracyPossible => !IsConnected || HighAccuracyScope.IsAvailable(_api);

    /// <summary>Single Point's checkbox under the type/time row (Map recipes carry their own; Real Time has its own switch).</summary>
    public bool ShowHighAccuracy => IsMapSinglePoint && HighAccuracyPossible && !IsMuellerMeasurement;

    /// <summary>Real Time's High accuracy switch, in its block above Fast Mode.</summary>
    public bool ShowRealTimeHighAccuracy => HighAccuracyPossible;

    /// <summary>The instrument has a mapping stage FS Studio can drive: measurements start with its Z auto-align.</summary>
    public bool HasStage => Map.HasStage;

    partial void OnMeasurementTypeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTransmissionMeasurement));
        OnPropertyChanged(nameof(IsMuellerMeasurement));
        OnPropertyChanged(nameof(ShowHighAccuracy));
        OnPropertyChanged(nameof(ShowStraightThrough));
        StatusNote = string.Empty;
    }

    /// <summary>One-off note for the status line (e.g. why a measurement didn't start); cleared on the next state change.</summary>
    private string _statusNote = string.Empty;
    public string StatusNote
    {
        get => _statusNote;
        set { if (_statusNote != value) { _statusNote = value; NotifyHardwareStatus(); } }
    }

    /// <summary>
    /// The hardware status line at the top of the Instrument panel: what the instrument is doing now
    /// ("Connecting to the instrument…", "Aligning…", "Measuring…", "Dynamic measurement running"),
    /// an instrument error, or "Ready".
    /// </summary>
    public string HardwareStatusText
    {
        get
        {
            // A step under way says what it is doing (stopping a run, reconnecting after a drop, fetching the run),
            // ahead of the connection error a drop leaves behind and of "running".
            if (IsBusy && !string.IsNullOrEmpty(_busyText)) return _busyText;
            if (!string.IsNullOrEmpty(AlignError)) return AlignError;
            switch (ConnectionState)
            {
                case FsConnectionState.Connecting: return "Connecting to the instrument…";
                case FsConnectionState.Error: return "Connection error — press Connect to retry.";
                case FsConnectionState.Disconnected: return "Not connected.";
            }
            // A note outranks "Aligning…": with the Signal Display or Motor Movement open, live alignment comes back by
            // itself 1.5 s after a measurement and covered why it failed, and a note set while aligning never showed
            // (2026-12-09). Starting alignment clears the note (OnIsAligningChanged).
            if (IsAligning && string.IsNullOrEmpty(StatusNote)) return IsAlignPreparing ? "Preparing alignment…" : "Aligning…";
            if (Dynamic?.IsRunning == true) return Dynamic.IsPaused ? "Dynamic measurement paused." : "Dynamic measurement running…";
            if (IsBusy) return string.IsNullOrEmpty(_busyText) ? "Measuring…" : _busyText;
            if (CalibrationRequiredNow) return "Calibration Required";
            if (!string.IsNullOrEmpty(StatusNote)) return StatusNote;
            return "Ready.";
        }
    }

    /// <summary>True when the status line reports a problem (shown in red).</summary>
    public bool HardwareStatusIsError =>
        !string.IsNullOrEmpty(AlignError) || ConnectionState == FsConnectionState.Error
        || (!string.IsNullOrEmpty(StatusNote) && !IsBusy && ConnectionState == FsConnectionState.Connected)
        || (CalibrationRequiredNow && !IsBusy && !IsAligning);

    /// <summary>The connected instrument's factory Wavelength Calibration was cancelled: measuring is disabled
    /// and the status line says "Calibration Required" until a System Calibration succeeds (or the procedure
    /// completes). See <see cref="CalibrationRequired"/>.</summary>
    public bool CalibrationRequiredNow => IsConnected && CalibrationRequired.IsRequiredForConnected;

    /// <summary>What the instrument is doing while busy, when it isn't measuring yet (the stage's Z align); null = "Measuring…".</summary>
    private string? _busyText;
    internal string? BusyText
    {
        get => _busyText;
        set { _busyText = value; NotifyHardwareStatus(); }
    }

    public void NotifyHardwareStatus()
    {
        OnPropertyChanged(nameof(HardwareStatusText));
        OnPropertyChanged(nameof(HardwareStatusIsError));
    }

    public ObservableCollection<FsModel> Models { get; } = new();

    public ObservableCollection<double> AcquisitionPresets { get; } = new() { 1.0, 2.5, 5.0, 10.0, 30.0 };

    public SingleMeasurementViewModel Single { get; }

    /// <summary>The automatic measurement history shown under the measure controls.</summary>
    public MeasurementLogViewModel Log { get; } = new();

    /// <summary>
    /// Asks the user to name a just-captured measurement (set by the Measurement panel; shows the rename
    /// dialog). Used only when "Name file at measurement time" is on.
    /// </summary>
    public Func<Services.MeasurementLogEntry, Task>? NameMeasurementRequested { get; set; }

    /// <summary>Stores a measurement in the history (always) and returns its entry.</summary>
    internal Services.MeasurementLogEntry? LogMeasurement(byte[]? bytes, string kind, string detail, string? imagesFrom = null)
    {
        var entry = Services.MeasurementLog.Add(bytes, kind, detail, imagesFrom: imagesFrom);
        if (entry != null) Log.SetActive(entry.Id);   // the new measurement is what Analysis now shows
        return entry;
    }

    /// <summary><see cref="LogMeasurement"/> with the file written off the UI thread (a long Real Time run is a big file).</summary>
    internal async Task<Services.MeasurementLogEntry?> LogMeasurementAsync(byte[]? bytes, string kind, string detail, string? imagesFrom = null)
    {
        var entry = await Task.Run(() => Services.MeasurementLog.Add(bytes, kind, detail, imagesFrom: imagesFrom));
        if (entry != null) Log.SetActive(entry.Id);
        return entry;
    }

    /// <summary>"Name file at measurement time": prompt for the new entry's name (Skip keeps the timestamp name).</summary>
    internal async Task PromptNameAsync(Services.MeasurementLogEntry? entry)
    {
        if (entry is null || !InstrumentSettings.Current.NameAtMeasurement || NameMeasurementRequested is null) return;
        try { await NameMeasurementRequested(entry); }
        catch (Exception ex) { AppLog.Error("Naming the new measurement failed", ex); }
    }

    /// <summary>Log-entry description: measurement type, time, high accuracy when used, and Simulation when simulated.</summary>
    internal string MeasurementLogDetail(bool highAccuracy = false)
    {
        string type = IsTransmissionMeasurement ? "Transmission Intensity"
            : IsMuellerMeasurement ? (StraightThrough ? "Mueller Matrix (straight-through)" : "Mueller Matrix")
            : "Ellipsometry";
        string unit = MeasTimeUnitIndex switch { 0 => "s", 1 => "ms", _ => "µs" };
        string t = $"{MeasTimeValue.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture)} {unit}";
        return MeasurementLogDetail(type, t, highAccuracy);
    }

    internal string MeasurementLogDetail(string type, string time, bool highAccuracy) =>
        $"{type}  ·  {time}" + (highAccuracy ? "  ·  High accuracy" : "") + (IsSimulation ? "  ·  Simulation" : "");

    public DynamicMeasurementViewModel Dynamic { get; }

    public MapMeasurementViewModel Map { get; }

    public bool IsConnected => ConnectionState == FsConnectionState.Connected;

    public bool IsSimulation => AppServices.Instrument.UseSimulation;

    public bool IsDynamicMode => SelectedPanelMode == MeasurementPanelMode.Dynamic;

    public bool IsMapMode => SelectedPanelMode == MeasurementPanelMode.Map;

    /// <summary>Camera Setup / Calibration sits by System Calibration, on the Measure page, for an instrument with a mapping
    /// stage (the camera belongs to the stage: an instrument without one has none).</summary>
    public bool ShowCameraCalibration => IsMapMode && IsConnected && Map.HasStage;

    /// <summary>Camera Calibration and System Calibration may open (they drive the stage and the instrument): connected, the
    /// connect handshake through, and no measurement, map, Mueller run, Real Time run or stage move under way.</summary>
    public bool CanCalibrate => IsConnected && _api.ControlSettled && !IsBusy && !Map.IsRunning && !Map.IsMuellerRunning
                                && !Map.StageBusy && !Dynamic.IsRunning;

    /// <summary>Map's Single Point recipe: one measurement where the stage is, set up as the Single page's (the same
    /// measurement type, time and high accuracy).</summary>
    public bool IsMapSinglePoint => IsMapMode && Map.SelectedRecipe is { IsSinglePoint: true };

    /// <summary>Measurement type and time: Map mode takes them from its recipe, except Single Point (as Single).</summary>
    public bool ShowAcquisitionRow => !IsMapMode || IsMapSinglePoint;

    /// <summary>The instrument address comes from the Connections settings in Options.</summary>
    public string Host => InstrumentSettings.Current.Address;

    /// <summary>Short instrument name derived from the host (e.g. "fs44.local" → "FS44").</summary>
    public string InstrumentName
    {
        get
        {
            var host = Host ?? string.Empty;
            int dot = host.IndexOf('.');
            var name = (dot > 0 ? host[..dot] : host).Trim();
            return string.IsNullOrEmpty(name) ? "Instrument" : name.ToUpperInvariant();
        }
    }

    /// <summary>Tooltip on the header address: connection state plus firmware/serial when known.</summary>
    public string HostToolTip => $"{Host} — {ConnectionStatusText}"
        + (InControl ? "\n" + ProtectedToolTip : "")
        + (string.IsNullOrEmpty(VersionText) ? "" : "\n" + VersionText);

    /// <summary>Small detail line under the instrument name: address plus firmware/serial (and control, when connected).</summary>
    public string DetailText => string.Join("  •  ",
        new[] { Host, VersionText, ControlText }.Where(s => !string.IsNullOrEmpty(s)));

    public string ConnectionStatusText => ConnectionState switch
    {
        FsConnectionState.Connected when IsSimulation => "Simulation",
        FsConnectionState.Connected => string.IsNullOrEmpty(ControlText) ? "Connected" : $"Connected · {ControlText}",
        FsConnectionState.Connecting => "Connecting...",
        FsConnectionState.Error => string.IsNullOrEmpty(_api.LastConnectError) ? "Connection error" : _api.LastConnectError!,
        _ => "Disconnected",
    };

    /// <summary>FS Studio controls the real instrument (firmware 9.10): its web page is locked, other programs blocked.</summary>
    private bool InControl => IsConnected && !IsSimulation && _api.ControlSettled && _api.HoldsControl;

    public const string ProtectedToolTip =
        "Protected: the instrument's web page is locked and other programs are blocked while FS Studio is connected.";

    /// <summary>"In control", or why the connection isn't protected; empty when neither applies, and until the connect
    /// handshake has settled (before that, a 9.10 unit would read "Not protected").</summary>
    private string ControlText => !IsConnected || IsSimulation || !_api.ControlSettled ? ""
        : _api.HoldsControl ? "In control"
        : !_api.ControlSupported ? "Not protected (needs firmware 9.10 or later)"
        : "";

    private void OnControlStateChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        // Raised as each connect handshake settles: only now is the link a working one (a refused claim never gets here),
        // so only now should a later drop reconnect.
        if (_api.ConnectionState == FsConnectionState.Connected && _api.ControlSettled)
        {
            _wasConnected = true;
            _connectedHost = _api.Host;
            _disconnectsAtConnect = _api.UserDisconnects;
        }
        OnPropertyChanged(nameof(ConnectionStatusText));
        OnPropertyChanged(nameof(HostToolTip));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(LiveAlignOff));   // the firmware's API info is known now
        OnPropertyChanged(nameof(CanCalibrate));
    });

    /// <summary>The user pressed Disconnect (or closed the app) since the connection last came up: nothing may reconnect
    /// on its own.</summary>
    internal bool DisconnectedByUser => _api.UserDisconnects != _disconnectsAtConnect;

    public string ConnectButtonText => "Connect";

    /// <summary>Live-align toggle label: invites the action the press will take.</summary>
    public string AlignButtonText => IsAligning ? "Stop Align" : "Live Align";

    // ---- Alignment target (zoomed) -------------------------------------------------
    // The 120 px box is zoomed to span ±AlignViewHalf in AlignX/AlignY so small adjustments are
    // visible; the reference ring marks a 0.02-unit diameter. X is inverted so the dot tracks the
    // physical alignment-adjust direction. When the reading is outside the view, a hollow marker on
    // the border shows its direction instead of clamping the dot to a misleading corner.
    private const double AlignBoxSize = 120.0;
    private const double AlignBoxCenter = 60.0;
    private const double AlignBoxHalf = 54.0;             // px from center to inner edge
    private const double AlignViewHalf = 0.20;            // view spans ±0.20 align units (scaled out so reading jitter looks small; 0.15 looked jumpy on the FS-300, user 2026-12-09)
    private const double AlignCircleDiameterUnits = 0.02;  // inner ring = ±0.01 tolerance (0.02 diameter)
    private const double AlignCircle2DiameterUnits = 0.04; // outer ring = ±0.02 tolerance (0.04 diameter)

    private double AlignNormX => AlignViewHalf > 0 ? AlignX / AlignViewHalf : 0.0;
    private double AlignNormY => AlignViewHalf > 0 ? AlignY / AlignViewHalf : 0.0;

    /// <summary>True when the reading is inside the zoomed view (show the filled dot).</summary>
    public bool IsAlignDotOnScreen => Math.Abs(AlignNormX) <= 1.0 && Math.Abs(AlignNormY) <= 1.0;
    public bool IsAlignDotOffScreen => !IsAlignDotOnScreen;

    public double AlignDotX => AlignBoxCenter - Math.Clamp(AlignNormX, -1.0, 1.0) * AlignBoxHalf;
    public double AlignDotY => AlignBoxCenter - Math.Clamp(AlignNormY, -1.0, 1.0) * AlignBoxHalf;

    // Off-screen indicator: project the out-of-view position onto the square border.
    public double AlignEdgeX => AlignBoxCenter - AlignEdgeDir().bx * AlignBoxHalf;
    public double AlignEdgeY => AlignBoxCenter - AlignEdgeDir().by * AlignBoxHalf;

    private (double bx, double by) AlignEdgeDir()
    {
        double nx = AlignNormX, ny = AlignNormY;
        double m = Math.Max(Math.Abs(nx), Math.Abs(ny));
        if (m < 1e-9) return (0.0, 0.0);
        return (nx / m, ny / m);
    }

    // Reference rings: tolerance circles expressed in pixels at the current zoom.
    public double AlignRingDiameter => AlignCircleDiameterUnits / (2.0 * AlignViewHalf) * (2.0 * AlignBoxHalf);
    public double AlignRingLeft => AlignBoxCenter - AlignRingDiameter / 2.0;
    public double AlignRingTop => AlignRingLeft;

    public double AlignRing2Diameter => AlignCircle2DiameterUnits / (2.0 * AlignViewHalf) * (2.0 * AlignBoxHalf);
    public double AlignRing2Left => AlignBoxCenter - AlignRing2Diameter / 2.0;
    public double AlignRing2Top => AlignRing2Left;

    // ---- Signal bar: peaking display (the Z-height search) ----------------------------------------------
    // The bar must move whenever the screw is turned, in BOTH directions, so its scale must not move with
    // the signal. It is a window around a reference level R: 70 % to 120 % of R. R holds still and only
    // re-anchors when the bar would peg: at the top (R = signal, so there is room to climb again) or below
    // the bottom (the signal then sits near the bottom, so falls still show).
    // The yellow line is a FIXED maximum: the highest signal seen while AlignX and AlignY are both within
    // ±SignalMaxTrackWindow (before that the tilt is too far off for the maximum to mean anything, so none
    // is tracked). It never decays and nothing moves it down; it restarts only with a new alignment session
    // or a tap on the bar. "% of max" = signal / maximum.
    private const double SignalBoxHeight = 120.0;
    private const double SignalZone = 5.0;            // provisional scale top before the first sample
    private const double SignalScaleLow = 0.70;       // bar bottom, as a fraction of the reference
    private const double SignalScaleHigh = 1.20;      // bar top, as a fraction of the reference
    private const double SignalRescaleAt = 1.17;      // re-anchor when the signal reaches this (near the top)
    private const double SignalMaxTrackWindow = 0.1;  // track the maximum only within ±0.1 AlignX and AlignY
    // The first readings can be spuriously high while the acquisition settles (fast-mode path): no maximum
    // is taken from the first few samples.
    private const int SignalPeakWarmupSamples = 3;
    private int _signalSampleCount;
    private double _signalRef;    // the scale's reference level R
    private double _signalPeak;   // the fixed maximum (yellow line); 0 = none yet

    private bool SignalMaxTracking =>
        Math.Abs(AlignX) <= SignalMaxTrackWindow && Math.Abs(AlignY) <= SignalMaxTrackWindow;

    private double SignalScaleBottom => _signalRef > 0 ? _signalRef * SignalScaleLow : 0.0;
    private double SignalScaleTop => _signalRef > 0 ? _signalRef * SignalScaleHigh : SignalZone;

    public double SignalRangeLow => SignalScaleBottom;
    public double SignalRangeHigh => SignalScaleTop;
    public string SignalRangeLowText => SignalScaleBottom.ToString("0");
    public string SignalRangeHighText => SignalScaleTop.ToString("0");
    public string SignalRangeText =>
        $"Signal (Z height). The bar follows the signal as you adjust; the scale ({SignalScaleBottom:0}–{SignalScaleTop:0}) " +
        $"only changes when the bar reaches the top or bottom. The yellow line is the maximum " +
        (_signalPeak > 0 ? $"({_signalPeak:0.0}) " : "") +
        $"reached while AlignX and AlignY are within ±{SignalMaxTrackWindow:0.0}; it stays fixed. Tap the bar to restart it.";

    /// <summary>The live signal as a percentage of the maximum, or why there isn't one yet.</summary>
    public string SignalPercentText =>
        _signalPeak > 0 && AveIntensity > 0 ? $"{100.0 * AveIntensity / _signalPeak:0}% of max"
        : AveIntensity > 0 && !SignalMaxTracking ? $"max: align to ±{SignalMaxTrackWindow:0.0}"
        : "";

    /// <summary>The maximum line is shown once there is a maximum.</summary>
    public bool SignalPeakVisible => _signalPeak > 0;

    /// <summary>Filled height (px) of the live signal on the reference scale.</summary>
    public double SignalBarHeight => SignalValueToHeight(AveIntensity);

    /// <summary>Top offset (px) of the live fill (Canvas grows from the bottom).</summary>
    public double SignalBarTop => SignalBoxHeight - SignalBarHeight;

    /// <summary>Top offset (px) of the maximum line.</summary>
    public double SignalPeakTop => Math.Max(0.0, SignalBoxHeight - SignalValueToHeight(_signalPeak) - 1.0);

    private double SignalValueToHeight(double value)
    {
        double span = SignalScaleTop - SignalScaleBottom;
        if (span <= 0) return 0.0;
        double f = (value - SignalScaleBottom) / span;
        return Math.Clamp(f, 0.0, 1.0) * SignalBoxHeight;
    }

    private void RecomputeSignalRange()
    {
        double v = Math.Max(0.0, AveIntensity);
        _signalSampleCount++;

        // Scale: holds still; re-anchors only when the bar would peg at the top or bottom.
        if (_signalRef <= 0 || _signalSampleCount <= SignalPeakWarmupSamples || v >= _signalRef * SignalRescaleAt)
            _signalRef = v;
        else if (v < _signalRef * SignalScaleLow)
            _signalRef = v / (SignalScaleLow + 0.1);   // the signal lands just above the bottom

        // Fixed maximum: only from readings within ±SignalMaxTrackWindow, after the warm-up.
        if (_signalSampleCount > SignalPeakWarmupSamples && SignalMaxTracking && v > _signalPeak)
            _signalPeak = v;
    }

    /// <summary>Tap on the bar: restarts the maximum (from the current signal if within ±0.1) and the scale.</summary>
    public void ResetSignalPeak()
    {
        double v = Math.Max(0.0, AveIntensity);
        _signalRef = v;
        _signalPeak = SignalMaxTracking ? v : 0.0;
        RaiseSignalBarChanged();
    }

    private void RaiseSignalBarChanged()
    {
        OnPropertyChanged(nameof(SignalBarHeight));
        OnPropertyChanged(nameof(SignalBarTop));
        OnPropertyChanged(nameof(SignalPeakTop));
        OnPropertyChanged(nameof(SignalRangeLow));
        OnPropertyChanged(nameof(SignalRangeHigh));
        OnPropertyChanged(nameof(SignalRangeLowText));
        OnPropertyChanged(nameof(SignalRangeHighText));
        OnPropertyChanged(nameof(SignalRangeText));
        OnPropertyChanged(nameof(SignalPercentText));
        OnPropertyChanged(nameof(SignalPeakVisible));
    }

    /// <summary>True from pressing Live align until the first reading arrives — the ~2 s while the alignment loop homes
    /// the polarizer (FS-API v2), or cmd 67 / 4001 / Start Dynamic spin up (Fast Mode). Blanks the X/Y/signal readouts
    /// (they'd otherwise show a stale or zero value) and shows a "Preparing…" note on the alignment box.</summary>
    [ObservableProperty]
    private bool _isAlignPreparing;

    partial void OnIsAlignPreparingChanged(bool value)
    {
        NotifyHardwareStatus();
        RaiseLiveNumbers();
        OnPropertyChanged(nameof(AlignXyText));
        OnPropertyChanged(nameof(IntensityText));
        OnPropertyChanged(nameof(AngleDetectorText));
    }

    // A start failure (Set Fast Mode / 4001 / Start Dynamic rejected) surfaces as an error and
    // never reaches the first poll, so drop the "Preparing…" state here too — the error shows instead.
    partial void OnAlignErrorChanged(string value)
    {
        NotifyHardwareStatus();
        if (!string.IsNullOrEmpty(value)) IsAlignPreparing = false;
    }

    /// <summary>Why live alignment didn't start, or stopped (shown as <see cref="AlignError"/>); null when none shows.</summary>
    private string? _liveAlignError;

    /// <summary>Shows a live alignment error. Unlike a connection error it goes once live alignment ends or a measurement
    /// starts, so it can't stand in for their status.</summary>
    private void SetLiveAlignError(string text)
    {
        _liveAlignError = text;
        AlignError = text;
    }

    private void ClearLiveAlignError()
    {
        if (_liveAlignError is not null && AlignError == _liveAlignError) AlignError = string.Empty;   // not a newer error
        _liveAlignError = null;
    }

    public string AlignXyText => !IsConnected ? "—" : IsAlignPreparing ? string.Empty : $"X {AlignX:0.00}     Y {AlignY:0.00}";
    public string IntensityText => !IsConnected || IsAlignPreparing ? string.Empty : $"Signal {AveIntensity:0.00}";

    public MeasurementViewModel()
        : this(AppServices.FsApi, AppServices.Measurement)
    {
    }

    public MeasurementViewModel(IFsApiService api, MeasurementCoordinator coordinator)
    {
        _api = api;
        _coordinator = coordinator;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _connectionState = api.ConnectionState;

        var settings = InstrumentSettings.Current;
        double savedTime = settings.AcquisitionTimeSeconds;   // within the instrument's range (an older one may be past 300 s)
        _acquisitionTimeSeconds = double.IsFinite(savedTime) && savedTime > 0 ? Math.Clamp(savedTime, MinAcqSeconds, MaxAcqSeconds) : 2.5;
        _highAccuracy = settings.HighAccuracy;
        // Restore the unit the user last had (1000 ms stays "1000 ms", not "1 s"); auto-pick only on first run.
        _measTimeUnitIndex = settings.AcquisitionTimeUnitIndex is >= 0 and <= 2 and var savedUnit
            ? savedUnit
            : BestTimeUnitIndex(_acquisitionTimeSeconds);
        int timeDecimals = _measTimeUnitIndex == 2 ? 1 : _measTimeUnitIndex == 1 ? 2 : 3;
        _measTimeValue = Math.Round(_acquisitionTimeSeconds / TimeUnitFactors[_measTimeUnitIndex], timeDecimals);

        _api.ConnectionStateChanged += OnConnectionStateChanged;
        _api.ControlStateChanged += OnControlStateChanged;
        CalibrationRequired.Changed += () => _dispatcher.TryEnqueue(() =>
        {
            NotifyHardwareStatus();
            RaiseChildCanExecuteChanged();
        });

        Single = new SingleMeasurementViewModel(this, coordinator);
        Dynamic = new DynamicMeasurementViewModel(this, api, coordinator);
        Map = new MapMeasurementViewModel(this, api, AppServices.Analysis);
        Map.IsActive = IsMapMode;   // Measure is the first page (the mode's change handler doesn't run for its first value)
        Map.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MapMeasurementViewModel.StageBusy) or nameof(MapMeasurementViewModel.IsRunning)
                or nameof(MapMeasurementViewModel.IsMuellerRunning))
                OnPropertyChanged(nameof(CanCalibrate));
            if (e.PropertyName is nameof(MapMeasurementViewModel.StageBusy) or nameof(MapMeasurementViewModel.IsRunning)
                && !Map.StageBusy && !Map.IsRunning)
                ResumeLiveSignalSoon();   // a stage move or a map stopped live alignment
            if (e.PropertyName is nameof(MapMeasurementViewModel.HasStage) or nameof(MapMeasurementViewModel.HasCamera))
                OnPropertyChanged(nameof(ShowCameraCalibration));
            if (e.PropertyName != nameof(MapMeasurementViewModel.SelectedRecipe)) return;
            OnPropertyChanged(nameof(IsMapSinglePoint));
            OnPropertyChanged(nameof(ShowAcquisitionRow));
            OnPropertyChanged(nameof(ShowHighAccuracy));
            OnPropertyChanged(nameof(ShowStraightThrough));
        };

        // Live alignment's readings, every 200 ms: the FS-API alignment loop's (GetAlign), or on older firmware "Get Parms"
        // (cmd 14) during the Fast Mode run, which gives its AlignX, AlignY and Intensity without driving the motor (Fast
        // Mode streams nothing on 4001: DynMeas.cpp sends points only outside it).
        _alignTimer = _dispatcher.CreateTimer();
        _alignTimer.Interval = TimeSpan.FromMilliseconds(200);
        _alignTimer.Tick += async (_, _) => await PollSignalAsync();

        // Only the primary instance auto-connects. A stray second copy must not grab the instrument
        // session (the ellipsometer allows a single controlling FS-API client). A factory-first
        // launch (Factory Setup opens on startup) also skips auto-connect: the persisted address
        // is a competing unit there — the technician connects explicitly from the Factory screen.
        // (Auto-connect itself is a user option: Options → Connections → "Connect on startup".)
        bool factoryFirst = FactorySetupSettings.Current.ModeEnabled && FactorySetupSettings.Current.OpenOnStartup;
        if (settings.AutoConnect && SingleInstance.IsPrimary && !factoryFirst)
            _ = ConnectAutoAsync();
        else if (settings.AutoConnect && !SingleInstance.IsPrimary)
            AlignError = "Another FS Studio window is connected to the instrument. Close it, then press Connect.";
    }

    internal IFsApiService Api => _api;

    /// <summary>The automatic reconnect after a dropped connection is trying (a second connect must not run alongside).</summary>
    internal bool IsReconnecting => _autoReconnecting;

    private void OnConnectionStateChanged(object? sender, FsConnectionState state)
    {
        if (_dispatcher.HasThreadAccess) ConnectionState = state;
        else _dispatcher.TryEnqueue(() => ConnectionState = state);
    }

    partial void OnConnectionStateChanged(FsConnectionState value)
    {
        // A Disconnect since the last change: nothing reconnects on its own until a connect settles again.
        if (_api.UserDisconnects != _disconnectsSeen)
        {
            _disconnectsSeen = _api.UserDisconnects;
            _wasConnected = false;
        }
        // A connect to another instrument leaves the connected one: a later failed connect to it is no drop either, and its
        // firmware and serial are no longer the header's.
        if (value == FsConnectionState.Connecting && !string.Equals(_api.Host, _connectedHost, StringComparison.OrdinalIgnoreCase))
        {
            _wasConnected = false;
            VersionText = string.Empty;
        }
        if (value != FsConnectionState.Connected)
        {
            _hasAngleDetector = null;   // ask the next unit again
            _angleDetectorX = 0;        // (its detector may be the other kind)
            _angleOfIncidence = null;
            _modelsLoaded = false;
            LedLineshapes = null;
            LedIntensities = null;
        }
        else
        {
            ResumeLiveSignalSoon();
            _ = FinishOutsideConnectAsync();
        }
        RaiseLiveNumbers();
        OnPropertyChanged(nameof(ShowAngleDetector));
        NotifyHardwareStatus();
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(LiveAlignOff));
        OnPropertyChanged(nameof(ShowCameraCalibration));
        OnPropertyChanged(nameof(CanCalibrate));
        OnPropertyChanged(nameof(ShowHighAccuracy));
        OnPropertyChanged(nameof(ShowStraightThrough));
        OnPropertyChanged(nameof(ShowRealTimeHighAccuracy));
        OnPropertyChanged(nameof(IsSimulation));
        OnPropertyChanged(nameof(ConnectionStatusText));
        OnPropertyChanged(nameof(HostToolTip));
        OnPropertyChanged(nameof(ConnectButtonText));
        // Host reads live from InstrumentSettings.Current.Address; a connect initiated elsewhere
        // (Factory Setup persists the address it dialed) must refresh the displayed address here —
        // otherwise this screen keeps showing the previous address as "connected".
        OnPropertyChanged(nameof(Host));
        OnPropertyChanged(nameof(InstrumentName));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(AlignXyText));
        OnPropertyChanged(nameof(IntensityText));
        ConnectCommand.NotifyCanExecuteChanged();
        RaiseChildCanExecuteChanged();

        if (ConnectionState == FsConnectionState.Connected)
        {
            // A working connection (instrument or simulator) supersedes a stale connect error such as
            // "Could not reach the instrument at …" left over from an earlier failed attempt. (It counts as working, for
            // the automatic reconnect, once its handshake has settled: OnControlStateChanged.)
            AlignError = string.Empty;
            _restartNote = null;
        }
        else if (ConnectionState == FsConnectionState.Error)
        {
            AppLog.Warn("Connection entered Error state.");
            // The instrument software restarted at live alignment's Start Dynamic: that says why, and what to do. Otherwise
            // prefer the service's specific reason (e.g. "instrument held by another connection").
            AlignError = _restartNote ?? (!string.IsNullOrEmpty(_api.LastConnectError)
                ? _api.LastConnectError!
                : "Connection error — see the diagnostic log (Options ▸ Diagnostics).");
            // Another program's orphaned claim refused it: one more try at that instrument once that claim expires, not
            // three right away. Only one: the retry's own refusal (raised inside it) schedules no further try.
            if (_api.ClaimRefusedUntil is { } freeAt) { if (!_retryingAfterRefusal) _ = RetryAfterRefusalAsync(freeAt, _api.Host); }
            // Only after a real drop of the connection that settled: not after an initial connect failure, nor after a
            // failed connect to another instrument.
            else if (_wasConnected && string.Equals(_api.Host, _connectedHost, StringComparison.OrdinalIgnoreCase))
                _ = TryAutoReconnectAsync();
        }

        if (!IsConnected)
        {
            if (!_alignReconnecting) IsAligning = false;   // live alignment's own reconnect goes on with it
            // A run can't go on without the instrument: Real Time keeps it through a reconnect within the lease (control
            // held), or ends it. Stop skips the instrument's commands while disconnected, reconnects after a drop (not
            // after a Disconnect), loads what arrived and clears IsBusy.
            if (Dynamic is { IsRunning: true } d) _ = d.OnConnectionLostAsync();
        }
    }

    /// <summary>
    /// A connect made outside this panel (the status bar, Factory Setup) never read the instrument's model list, and
    /// Connected is raised before the handshake reads the firmware's API info, which decides the high accuracy options.
    /// Once the handshake is through, read the list (it re-raises those options), unless this panel's connect or the
    /// automatic reconnect is doing it.
    /// </summary>
    private async Task FinishOutsideConnectAsync()
    {
        while (IsConnected && !_api.ControlSettled) await Task.Delay(100);
        if (!IsConnected || _modelsLoaded || _connectTask is { IsCompleted: false } || _autoReconnecting) return;
        await LoadModelsAsync();
    }

    /// <summary>
    /// Reconnects after the instrument closed the session during a Real Time run or at its Stop, whatever the "Connect on
    /// startup" option says, so the run can go on (a resumed claim) or its data can still be fetched; waits for an
    /// automatic reconnect already trying. Never after the user pressed Disconnect.
    /// </summary>
    internal async Task<bool> ReconnectAfterDropAsync()
    {
        while (_autoReconnecting) await Task.Delay(200);
        if (DisconnectedByUser) return false;
        if (_api.ConnectionState != FsConnectionState.Connected) await TryAutoReconnectAsync(force: true);
        return _api.ConnectionState == FsConnectionState.Connected;
    }

    /// <summary>
    /// Best-effort auto-reconnect after an UNEXPECTED drop (the FS-API spec recommends a reconnect
    /// loop). Bounded, real-instrument-only (never silently falls back to the simulator), and skipped
    /// for a stray secondary window so it can't grab the single instrument session. Only with "Connect on
    /// startup" on, unless <paramref name="force"/> (a Real Time run's data is waiting) or the drop came while
    /// FS Studio held control: the instrument then keeps the claim, and a run, for its lease, and this program's
    /// key resumes them, so it tries every 2 s until then. A user Disconnect (or app exit) stops it at once. It dials the
    /// instrument whose connection dropped, and gives way once another instrument has been dialed (that connect decides).
    /// </summary>
    private async Task TryAutoReconnectAsync(bool force = false)
    {
        if (_autoReconnecting) return;
        int disconnects = _api.UserDisconnects;
        string host = _connectedHost ?? Host;
        bool resuming = _api.ControlResumableUntil is not null;
        if (InstrumentSettings.Current.UseSimulation || (!force && !resuming && !InstrumentSettings.Current.AutoConnect)
            || !SingleInstance.IsPrimary)
            return;

        _autoReconnecting = true;
        try
        {
            for (int attempt = 1; resuming || attempt <= MaxAutoReconnects; attempt++)
            {
                if (IsConnected) return;
                int delayMs = resuming ? 2000 : 1000 * attempt;   // every 2 s to resume; else 1s, 2s, 3s backoff
                AppLog.Info(resuming
                    ? $"Auto-reconnect attempt {attempt} in {delayMs} ms (resuming control until {_api.ControlResumableUntil?.ToLocalTime():HH:mm:ss})."
                    : $"Auto-reconnect attempt {attempt}/{MaxAutoReconnects} in {delayMs} ms.");
                await Task.Delay(delayMs);
                if (IsConnected || InstrumentSettings.Current.UseSimulation || _api.UserDisconnects != disconnects
                    || !string.Equals(_api.Host, host, StringComparison.OrdinalIgnoreCase))   // another instrument dialed since
                    return;
                // Re-read each time: the window ends when the lease would run out, or sooner (a release, a refused claim).
                if (resuming && _api.ControlResumableUntil is null) break;

                if (await _api.ConnectAsync(host))   // real instrument only — no simulator fallback
                {
                    AlignError = string.Empty;
                    await LoadModelsAsync();
                    return;
                }
                if (_api.UserDisconnects != disconnects || !string.Equals(_api.Host, host, StringComparison.OrdinalIgnoreCase)) return;
                if (_api.ClaimRefusedUntil is not null) break;   // refused: one retry once it frees (OnConnectionStateChanged)
            }

            _wasConnected = false;   // give up until the next successful connect, so we don't loop forever
            if (_api.ClaimRefusedUntil is null)   // a refusal keeps its "In use" text (and a restart its note)
                AlignError = _restartNote ?? (resuming
                    ? "Lost the connection and couldn't reconnect — press Connect to retry."
                    : $"Lost the connection and couldn't reconnect after {MaxAutoReconnects} tries — press Connect to retry.");
        }
        finally
        {
            _autoReconnecting = false;
        }
    }

    /// <summary>A connect to <paramref name="host"/> was refused: another program's claim holds that instrument until
    /// <paramref name="freeAtUtc"/> (it lost its connection; the instrument waits out its lease). Connect to it once more
    /// just after that. A user Disconnect, a newer refusal, any connection meanwhile or another instrument picked or dialed
    /// cancels it.</summary>
    private async Task RetryAfterRefusalAsync(DateTime freeAtUtc, string host)
    {
        int id = ++_refusalRetry, disconnects = _api.UserDisconnects;
        var wait = freeAtUtc.AddSeconds(2) - DateTime.UtcNow;
        AppLog.Info($"Another program's claim refused the connection; trying again in {Math.Max(0, wait.TotalSeconds):0} s.");
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        if (id != _refusalRetry || _api.UserDisconnects != disconnects || ConnectionState is FsConnectionState.Connected or FsConnectionState.Connecting
            || _autoReconnecting || InstrumentSettings.Current.UseSimulation || !SingleInstance.IsPrimary
            || !string.Equals(Host, host, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_api.Host, host, StringComparison.OrdinalIgnoreCase))
            return;
        _retryingAfterRefusal = true;
        try { await ConnectAutoAsync(); }   // dials Host, the refused instrument
        finally { _retryingAfterRefusal = false; }
    }

    partial void OnAcquisitionTimeSecondsChanged(double value)
    {
        InstrumentSettings.Current.AcquisitionTimeSeconds = value;
    }

    partial void OnVersionTextChanged(string value)
    {
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(HostToolTip));
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (value)
        {
            StatusNote = string.Empty;   // a new measurement supersedes the last note
            ClearLiveAlignError();
        }
        else ResumeLiveSignalSoon();
        NotifyHardwareStatus();
        ConnectCommand.NotifyCanExecuteChanged();
        RaiseChildCanExecuteChanged();
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(CanCalibrate));
    }

    /// <summary>True while a measurement is underway — connecting/starting (<see cref="IsBusy"/>) OR a
    /// dynamic scan running. Drives the progress bar so it stays visible the whole time data is being
    /// measured (notably in Fast Mode, where nothing is plotted live).</summary>
    public bool ShowProgress => IsBusy || (Dynamic?.IsRunning ?? false);

    /// <summary>Re-raises <see cref="ShowProgress"/>; called when the dynamic run state changes.</summary>
    public void NotifyShowProgress()
    {
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(CanCalibrate));
        if (!Dynamic.IsRunning) ResumeLiveSignalSoon();
        NotifyHardwareStatus();
    }

    partial void OnSelectedPanelModeChanged(MeasurementPanelMode value)
    {
        OnPropertyChanged(nameof(IsDynamicMode));
        OnPropertyChanged(nameof(IsMapMode));
        OnPropertyChanged(nameof(ShowCameraCalibration));
        OnPropertyChanged(nameof(IsMapSinglePoint));
        OnPropertyChanged(nameof(ShowAcquisitionRow));
        OnPropertyChanged(nameof(ShowHighAccuracy));
        OnPropertyChanged(nameof(ShowStraightThrough));
        Map.IsActive = value == MeasurementPanelMode.Map;
    }

    partial void OnIsAligningChanged(bool value)
    {
        // Alignment started by the user or a procedure is the next state: the last note goes. Not when it only came back
        // by itself for an open Signal Display or Motor Movement (the note then stays on the status line).
        if (value && !_liveSignalResuming) StatusNote = string.Empty;
        NotifyHardwareStatus();
        OnPropertyChanged(nameof(AlignButtonText));
        RaiseLiveNumbers();
        if (value && IsConnected)
        {
            AveIntensity = 0;              // clear the signal bar too, so nothing stale shows while preparing
            _signalPeak = 0.0;            // then a fresh maximum and scale for this alignment session (after the clear,
            _signalRef = 0.0;             // which counts as a reading: the warm-up skips the first real ones)
            _signalSampleCount = 0;
            RaiseSignalBarChanged();
            IsAlignPreparing = true;       // spinning up (~2 s); readouts blank until the first reading
            _ = StartAlignmentAsync();
        }
        else
        {
            IsAlignPreparing = false;
            ClearLiveAlignError();
            _ = StopAlignmentAsync();
        }
    }

    /// <summary>Live alignment runs through FS-API v2 (firmware 9.x): the instrument's own loop, no dynamic run.</summary>
    private bool AlignViaApi2Available => _api.Api2Info is { } api && api.Supports(140) && api.Supports(142) && api.Supports(141);

    /// <summary>Live alignment is off on this instrument: its Start Dynamic restarted the instrument software (firmware 9.09
    /// and earlier, no web page opened since power-up). The alignment pop-up then goes ahead without it, or tries again once
    /// the page has been opened.</summary>
    public bool LiveAlignOff => !string.IsNullOrEmpty(_api.Host) && _noDynamicEngine.Contains(_api.Host) && !AlignViaApi2Available;

    /// <summary>Why live alignment is off (<see cref="LiveAlignOff"/>), and what to do, as the alignment pop-up says it.</summary>
    public string LiveAlignOffNote => LiveAlignOffText("press Try live alignment");

    /// <summary>Why live alignment is off; <paramref name="then"/> says where to try again.</summary>
    private string LiveAlignOffText(string then) =>
        "Live alignment is off: starting it restarted the instrument software. " + DynamicEngineNote(then);

    /// <summary>Why firmware 9.09 and earlier restart at Start Dynamic, and what to do (live alignment and Real Time);
    /// <paramref name="then"/> is the step after opening the web page.</summary>
    internal string DynamicEngineNote(string then) =>
        "Firmware 9.09 and earlier start the dynamic engine (live alignment and Real Time) only after the instrument's web page " +
        $"has been opened since power-up. Open http://{(string.IsNullOrEmpty(_api.Host) ? Host : _api.Host)}/ in a browser once, " +
        $"then {then}, or install firmware 9.10.";

    /// <summary>A Start Dynamic on this instrument restarted its software (<paramref name="missing"/>), or ran: live alignment
    /// stays off there, or may start again.</summary>
    internal void NoteDynamicEngine(bool missing)
    {
        string host = _api.Host;
        if (string.IsNullOrEmpty(host) || !(missing ? _noDynamicEngine.Add(host) : _noDynamicEngine.Remove(host))) return;
        OnPropertyChanged(nameof(LiveAlignOff));
    }

    /// <summary>The alignment pop-up's Try live alignment: the instrument's web page has been opened, so live alignment starts
    /// again (if the instrument software restarts again, it goes back off).</summary>
    internal void RetryLiveAlignment()
    {
        NoteDynamicEngine(missing: false);
        AlignError = string.Empty;
        IsAligning = false;   // after a refused start (nothing runs then), so that the next line starts it
        IsAligning = true;
    }

    /// <summary>Firmware 9.09 and earlier crash, and restart, at Start Dynamic when no web page has been opened since
    /// power-up: the data stream ends at once and the command connection with it (the service checks it as the stream
    /// ends). True when the connection dropped within the first second after Start Dynamic's OK (<paramref name="okUtc"/>),
    /// or soon after the stream ended in it; a stream that ends while commands still go through is no restart.</summary>
    private async Task<bool> RestartedAtStartAsync(DateTime okUtc)
    {
        for (int i = 0; i <= 30; i++)
        {
            bool ended = _api.DataStreamEndedUtc is { } e && e <= okUtc.AddSeconds(1);
            var state = _api.ConnectionState;
            if (state == FsConnectionState.Error) return ended || i <= 10;
            if (state != FsConnectionState.Connected || (i >= 10 && !ended)) return false;
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>
    /// Starts live alignment so that the polarizer does NOT move per capture (user requirement): on FS-API v2 firmware the
    /// instrument's own alignment loop (it homes the polarizer once); otherwise in FAST MODE. The Fast Mode sequence,
    /// hardware-verified against fs40.local (firmware 4.10) via raw-socket probes:
    /// <list type="number">
    /// <item>release any stale 4001 listener (the Dynamic page stops its stream fire-and-forget);</item>
    /// <item>"Set Fast Mode" (cmd 67) over ALL LED wavelengths — 0.4 ms, no dark, unity gain;</item>
    /// <item>open + await the 4001 data socket BEFORE Start Dynamic, as in the verified sequence (Fast Mode sends no
    /// points on it: the readings come from cmd 14);</item>
    /// <item>"Start Dynamic" (cmd 17), then the 200 ms timer polls "Get Parms" (cmd 14), which
    /// reads the running fast acquisition's AlignX/AlignY/Intensity WITHOUT driving the polarizer.</item>
    /// </list>
    /// <para>ALL wavelengths, not just UV: probed intensity is the AVERAGE over the scanned LEDs —
    /// UV alone reads ~46, all eight read ~60, matching the company software's alignment intensity
    /// (and the all-LED AlignX/AlignY match cmd 31's +45 reference). Scanning one LED was why the
    /// reading was low.</para>
    /// <para>NO cmd 31 seat: "Get Signal Parms" does a full polarizer sweep that ENDS at −45 (the
    /// 2nd position), which fast mode then held — the double-move, the ~4 s pause, and the wrong
    /// position the user saw. Dropped entirely.</para>
    /// <para>The earlier "connection error" was cmd 31 reading 64 bytes when the firmware sends 16,
    /// blocking to the 5 s timeout and desyncing the socket (fixed in
    /// <see cref="RealFsApiService.GetSignalParmsAsync"/>).</para>
    /// </summary>
    private async Task StartAlignmentAsync()
    {
        await _alignGate.WaitAsync();
        bool armed = false;   // this start armed Fast Mode: disarmed at the end unless its run started
        try
        {
            if (!IsConnected || _alignmentActive) return;
            // Not before the connect handshake is through: it reads the firmware's API info, which picks the protocol below.
            while (IsConnected && IsAligning && !_api.ControlSettled) await Task.Delay(100);
            if (!IsConnected || !IsAligning) return;
            _alignStartWatch.Restart();

            // FS-API v2 (firmware 9.x+): the instrument's own alignment loop. It homes the polarizer (the same
            // physical position every time), then measures like its Align mode: dark-corrected, one command
            // connection, no dynamic run, no fast mode, no port 4001.
            if (AlignViaApi2Available && _api.Api2Info is { } api)
            {
                // Whether the unit has the angle (front-align) detector: cmd 60 bit 14, once per connection.
                if (_hasAngleDetector is null)
                    _hasAngleDetector = (api.Capabilities & 4) != 0 || (await _api.GetHardwareStatusAsync())?.HasAngleDetector == true;
                _angleDetectorReading = false;
                OnPropertyChanged(nameof(ShowAngleDetector));
                OnPropertyChanged(nameof(HasAngleDetector));
                RaiseAngleNames();

                // The LEDs' lineshapes, for the Signal Display (legacy cmd 42, read before the loop starts).
                LedLineshapes ??= await _api.GetLedLineshapesAsync();

                var status = await _api.StartAlignAsync();
                AppLog.Info($"Live align (FS-API): StartAlign -> {status} after {_alignStartWatch.ElapsedMilliseconds} ms.");
                if (status == FsApiStatus.Ok)
                {
                    _alignViaApi2 = true;
                    _lastAlignSeq = 0;
                    _alignmentActive = true;
                    AlignError = string.Empty;
                    _alignTimer.Start();
                }
                else
                {
                    SetLiveAlignError(status == FsApiStatus.Busy
                        ? "Live align didn't start: the instrument is busy (measuring or calibrating)."
                        : IsConnected ? $"Live align didn't start ({status}). See log." : "Connection lost starting live align.");
                }
                return;
            }

            _alignViaApi2 = false;
            // Its Start Dynamic restarted the instrument software last time (no web page opened since power-up): not again
            // until the page has been opened.
            if (LiveAlignOff)
            {
                AppLog.Info("Live align: off on this instrument (its software restarted at the last Start Dynamic); not started.");
                SetLiveAlignError(LiveAlignOffText("press Measure and choose Try live alignment"));   // that button is in the pop-up only
                return;
            }
            AppLog.Info("Live align: starting (all-LED Fast Mode -> 4001 -> Start Dynamic; polarizer parked, no cmd 31 sweep).");

            // 1) Clean slate on 4001 (a leaked listener attached at Start Dynamic wedges the instrument).
            await _api.StopDataStreamAsync();

            // 2) LED count from the instrument's wavelength calibration (cmd 42 lists the LEDs it measures, in any state), so
            //    fast mode scans them all like the company software's alignment (intensity ~60); 4, the fewest any unit has,
            //    when it can't be read. Firmware before 9.0 refuses more LEDs than it has without reading their numbers,
            //    and then closes the connection.
            int ledCount = (LedLineshapes ??= await _api.GetLedLineshapesAsync())?.Length is int n and > 0 ? Math.Min(n, 8) : 4;
            long tParms = _alignStartWatch.ElapsedMilliseconds;

            if (!IsAligning) return;

            // 3) Fast mode over all LEDs: no dark correction, fastest acq time (0.4 ms), unity gain.
            Task<bool> ArmFastModeAsync() => _api.SetFastModeAsync(noDarkCorrection: true, acqTimeIndex: 4, gainIndex: 0,
                wavelengthIndices: Enumerable.Range(0, ledCount).ToArray());
            bool fastOk = await ArmFastModeAsync();
            if (!fastOk && _api.Api2Info is null && IsConnected)
            {
                // Refused by firmware before 9.0: it left the LED numbers unread and closes the connection, so nothing more
                // goes on it (not even the disarm). Reconnect at once, then try once more with 4 LEDs.
                AppLog.Warn($"Live align: Set Fast Mode refused ({ledCount} LEDs); reconnecting.");
                SetLiveAlignError("The instrument refused live alignment's Fast Mode and closed the connection. Reconnecting…");
                bool back;
                _alignReconnecting = true;
                try { back = await _api.ConnectAsync(_api.Host); }
                finally { _alignReconnecting = false; }
                if (!back)
                {
                    IsAligning = false;   // the failed connect says why
                    return;
                }
                AppLog.Info("Live align: reconnected after the refused Fast Mode.");
                if (!IsAligning) return;
                IsAlignPreparing = true;   // the error cleared it; readouts blank until the first reading
                if (ledCount > 4)
                {
                    ledCount = 4;
                    fastOk = await ArmFastModeAsync();
                }
            }
            if (!fastOk)
            {
                SetLiveAlignError(IsConnected ? "Live align didn't start (Set Fast Mode rejected). See log." : "Connection lost starting live align.");
                return;
            }
            armed = true;
            long tFast = _alignStartWatch.ElapsedMilliseconds;

            await Task.Delay(300);
            if (!IsAligning) return;

            // 4) 4001 open and CONNECTED before Start Dynamic.
            if (!await _api.StartDataStreamAsync())
            {
                SetLiveAlignError("Live align didn't start (data socket 4001 wouldn't open). See log.");
                return;
            }
            long t4001 = _alignStartWatch.ElapsedMilliseconds;

            // 5) Start the continuous fast acquisition, then poll cmd 14.
            bool started = await _api.StartDynamicAsync();
            var startedUtc = DateTime.UtcNow;
            AppLog.Info($"Live align: StartDynamic -> {started} ({ledCount} LEDs). Timing (ms from start): " +
                        $"parameter list {tParms}, Set Fast Mode {tFast}, 4001 open {t4001}, Start Dynamic {_alignStartWatch.ElapsedMilliseconds}.");
            _lastAlignSeq = 0;
            if (!started)
            {
                await _api.StopDataStreamAsync();
                SetLiveAlignError(IsConnected ? "Live align didn't start (Start Dynamic rejected). See log." : "Connection lost starting live align.");
                return;
            }
            _alignmentActive = true;
            AlignError = string.Empty;
            _alignTimer.Start();
            if (!_api.ControlSupported && await RestartedAtStartAsync(startedUtc))
            {
                // Firmware 9.09 and earlier with no web page opened since power-up: the instrument software crashed and is
                // restarting, and the connection is gone. Live alignment stays off on this instrument until the page has
                // been opened (the alignment pop-up then measures without it).
                AppLog.Warn("Live align: the instrument software restarted at Start Dynamic (firmware 9.09 and earlier with no web " +
                            "page opened since power-up); live alignment is off on this instrument until the page has been opened.");
                _alignmentActive = false;
                _alignTimer.Stop();
                armed = false;   // nothing is armed after the restart
                _restartNote = "The instrument software restarted when live alignment started. " + DynamicEngineNote("reconnect");
                AlignError = _restartNote;
                NoteDynamicEngine(missing: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Live align start failed", ex);
            SetLiveAlignError($"Live align error: {ex.Message}");
        }
        finally
        {
            // Fast Mode armed for a run that didn't start (closed meanwhile, 4001 or Start Dynamic failed): cmd 67 with no
            // LEDs disarms it (the FS-1 answers 1). Stop Dynamic can't, and every measurement would scan only its LEDs.
            if (armed && !_alignmentActive && _api.ConnectionState == FsConnectionState.Connected)
            {
                try { await _api.SetFastModeAsync(false, 0, 0, Array.Empty<int>()); }
                catch (Exception ex) { AppLog.Warn($"Live align: disarming Fast Mode failed: {ex.Message}"); }
            }
            _alignGate.Release();
        }
    }

    private async Task StopAlignmentAsync()
    {
        await _alignGate.WaitAsync();
        try
        {
            if (!_alignmentActive) return;
            _alignmentActive = false;
            _alignTimer.Stop();
            if (_alignViaApi2)
            {
                _alignViaApi2 = false;
                OnPropertyChanged(nameof(ShowAngleDetector));
                await _api.StopAlignAsync();   // answers after at most ~3 s, even while the loop is still homing
                // The loop's thread sets the shared Cancelled flag as it exits (ending a run started meanwhile with no
                // points), and Start Dynamic would join it: wait until the instrument says the loop has really stopped.
                for (int i = 0; i < 100 && _api.ConnectionState == FsConnectionState.Connected
                                && (await _api.GetAlignAsync())?.Aligning == true; i++)
                    await Task.Delay(100);
                AppLog.Info("Live align (FS-API): stopped.");
                return;
            }
            // Stop the fast-mode acquisition (cmd 21 also auto-clears Fast Mode), THEN await full
            // 4001 teardown — the awaited stop keeps rapid Align on/off toggles from leaking the
            // listener. An in-flight cmd-14 poll just finishes and its result is discarded (the
            // _alignmentActive / IsAligning guards in PollSignalAsync drop the stale update).
            await _api.StopDynamicAsync();
            await _api.StopDataStreamAsync();
            AppLog.Info("Live align: stopped (dynamic stopped, Fast Mode cleared, 4001 released).");
        }
        catch (Exception ex)
        {
            AppLog.Error("Live align stop failed", ex);
        }
        finally
        {
            _alignGate.Release();
        }
    }

    /// <summary>
    /// Shows the alignment pop-up before a measurement (set by the Measurement panel; the arguments are
    /// the action button text and a note to show, or null). Returns true to go ahead (aligned; live alignment
    /// stopped), false if the user cancelled. Unset (no UI) = measure without the pop-up.
    /// </summary>
    public Func<string, string?, Task<bool>>? AlignmentRequested { get; set; }

    /// <summary>
    /// Every measurement starts here. With a mapping stage, a sample at the load position goes to the center, the stage's
    /// Z auto-align runs and the measurement goes ahead; if it can't align, or without a stage, the user aligns in the
    /// pop-up (see <see cref="AlignmentRequested"/>).
    /// </summary>
    internal async Task<bool> EnsureAlignedAsync(string actionText)
    {
        StatusNote = string.Empty;   // a new measurement supersedes the last note (without a stage nothing is busy before the pop-up closes)
        string? note = null;
        if (HasStage)
        {
            bool aligned;
            IsBusy = true;
            BusyText = "Aligning Z…";
            try
            {
                // At the load position nothing is under the beam: the sample goes to the center first.
                if (await Map.MoveOffLoadAsync(s => BusyText = s) is { } stuck)
                {
                    StatusNote = stuck;
                    return false;
                }
                BusyText = "Aligning Z…";
                (aligned, note) = await Map.ZAlignAsync(s => BusyText = s);
            }
            catch (Exception ex)
            {
                (aligned, note) = (false, $"The stage did not respond: {ex.Message}");
            }
            finally
            {
                BusyText = null;
                IsBusy = false;
            }
            if (aligned) return true;
            AppLog.Info($"Measure: the stage's Z align failed ({note}); opening the alignment pop-up.");
        }
        return await (AlignmentRequested?.Invoke(actionText, note) ?? Task.FromResult(true));
    }

    /// <summary>Called by the Dynamic measurement page so it can take over the dynamic engine.</summary>
    internal async Task StopAlignmentIfActiveAsync()
    {
        IsAligning = false;
        await StopAlignmentAsync();
    }

    private async Task PollSignalAsync()
    {
        if (!_alignmentActive || _alignPollInFlight) return;
        _alignPollInFlight = true;
        try
        {
            if (_alignViaApi2)
            {
                // FS-API v2: the latest reading of the instrument's alignment loop; show it only when new.
                var a = await _api.GetAlignAsync();
                if (a is null || !_alignmentActive || !IsAligning) return;
                if (!a.Aligning && _lastAlignSeq != 0)
                {
                    // The instrument ended its loop (another command used the motors, a source waveplate move say): its last
                    // reading would stay on screen as if live.
                    AppLog.Warn("Live align (FS-API): the instrument's alignment loop stopped; live alignment ends.");
                    IsAligning = false;
                    SetLiveAlignError("Live alignment stopped: the instrument ended its alignment loop.");
                    return;
                }
                if (a.Sequence == 0 || a.Sequence == _lastAlignSeq) return;
                if (_lastAlignSeq == 0)
                {
                    AppLog.Info($"Live align (FS-API): first reading {_alignStartWatch.ElapsedMilliseconds} ms after start " +
                                $"(AlignX {a.AlignX:F4}, AlignY {a.AlignY:F4}, intensity {a.Intensity:F2}).");
                    if (await _api.GetPolarizerAsync() is { } pol)
                        AppLog.Info($"Live align (FS-API): polarizer {pol.AngleDeg:F1}° ({pol.Position}), homed {pol.Homed}, home check {pol.HomeCheck:F1}.");
                }
                _lastAlignSeq = a.Sequence;
                AlignX = a.AlignX;
                AlignY = a.AlignY;
                AveIntensity = a.Intensity;
                if (a.LedIntensities is { Length: > 0 } leds) LedIntensities = leds;
                if (_hasAngleDetector == true)   // (measure result 2 or 3: no signal, so no angle either)
                    SetAngleDetector(a.FrontX, a.FrontY, a.MeasureResult is 2 or 3 ? null : a.AngleOfIncidence);
                IsAlignPreparing = false;
                return;
            }

            // "Get Parms" (cmd 14) returns the running fast-mode acquisition's latest results
            // WITHOUT triggering a new acquisition, so the polarizer never moves. In fast mode it
            // returns AlignX/AlignY/Intensity as named single values (verified on fs40.local).
            var parms = await _api.GetParmsAsync();
            if (parms is null || parms.Count == 0 || !_alignmentActive || !IsAligning) return;

            float? x = FindParam(parms, "AlignX");
            float? y = FindParam(parms, "AlignY");
            float? intensity = FindIntensity(parms);
            if (x is float vx) AlignX = vx;
            if (y is float vy) AlignY = vy;
            if (intensity is float vi) AveIntensity = vi;

            // The first real reading is in — reveal the live readouts.
            if (IsAlignPreparing) AppLog.Info($"Live align: first reading {_alignStartWatch.ElapsedMilliseconds} ms after start.");
            IsAlignPreparing = false;
        }
        catch (OperationCanceledException)
        {
            // Alignment stopped mid-poll.
        }
        catch (Exception ex)
        {
            AppLog.Error("Live align poll failed", ex);
        }
        finally
        {
            _alignPollInFlight = false;
        }
    }

    /// <summary>Fills the alignment readout (X/Y/signal) from a completed measurement's parameters.</summary>
    public void UpdateAlignmentFromParameters(System.Collections.Generic.IReadOnlyList<FsParameter> parms)
    {
        if (parms is null || parms.Count == 0) return;
        if (FindParam(parms, "AlignX") is float vx) AlignX = vx;
        if (FindParam(parms, "AlignY") is float vy) AlignY = vy;
        if (FindIntensity(parms) is float vi) AveIntensity = vi;
    }

    private static float? FindParam(System.Collections.Generic.IReadOnlyList<FsParameter> parms, string name)
    {
        foreach (var p in parms)
        {
            if (p.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                return p.Value;
        }

        return null;
    }

    private static float? FindIntensity(System.Collections.Generic.IReadOnlyList<FsParameter> parms)
    {
        // The signal level is reported under a few possible names depending on firmware.
        foreach (var candidate in new[] { "AveInt", "Intensity", "Signal", "AvgInt" })
        {
            var value = FindParam(parms, candidate);
            if (value is float v) return v;
        }

        return null;
    }

    partial void OnAlignXChanged(double value)
    {
        OnPropertyChanged(nameof(AlignDotX));
        OnPropertyChanged(nameof(AlignEdgeX));
        OnPropertyChanged(nameof(AlignEdgeY));
        OnPropertyChanged(nameof(IsAlignDotOnScreen));
        OnPropertyChanged(nameof(IsAlignDotOffScreen));
        OnPropertyChanged(nameof(AlignXyText));
        OnPropertyChanged(nameof(AlignXValueText));
    }

    partial void OnAlignYChanged(double value)
    {
        OnPropertyChanged(nameof(AlignDotY));
        OnPropertyChanged(nameof(AlignEdgeX));
        OnPropertyChanged(nameof(AlignEdgeY));
        OnPropertyChanged(nameof(IsAlignDotOnScreen));
        OnPropertyChanged(nameof(IsAlignDotOffScreen));
        OnPropertyChanged(nameof(AlignXyText));
        OnPropertyChanged(nameof(AlignYValueText));
    }

    partial void OnAveIntensityChanged(double value)
    {
        RecomputeSignalRange();
        OnPropertyChanged(nameof(IntensityText));
        OnPropertyChanged(nameof(SignalValueText));
        RaiseSignalBarChanged();
    }

    internal void RaiseChildCanExecuteChanged()
    {
        Dynamic.NotifyCanExecuteChanged();
        Map?.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync() => await ConnectAutoAsync();

    private bool CanConnect() => !IsBusy && !IsConnected;

    /// <summary>
    /// Connects honoring the user's preference: if "Use simulation" is set, connect the simulator;
    /// otherwise the real instrument only (unreachable: it says so and stays disconnected, never the simulator).
    /// Reentrant-safe: concurrent callers (e.g. the constructor auto-connect and the setup wizard)
    /// share the single in-flight attempt instead of starting competing connections, which would
    /// otherwise disconnect each other's socket mid-connect.
    /// </summary>
    public Task ConnectAutoAsync()
    {
        if (_connectTask is { IsCompleted: false })
            return _connectTask;

        _connectTask = ConnectAutoCoreAsync();
        return _connectTask;
    }

    private async Task ConnectAutoCoreAsync()
    {
        IsBusy = true;
        _wasConnected = false;   // a fresh user/startup connect; only a later drop should auto-reconnect
        try
        {
            OnPropertyChanged(nameof(Host));
            OnPropertyChanged(nameof(InstrumentName));
            OnPropertyChanged(nameof(DetailText));

            // Already connected (e.g. returning to the dashboard): just refresh, don't reconnect.
            if (IsConnected)
            {
                if (Models.Count == 0) await LoadModelsAsync();
                return;
            }

            bool preferSimulation = InstrumentSettings.Current.UseSimulation;

            await AppServices.Instrument.SetUseSimulationAsync(preferSimulation);
            bool connected = await _api.ConnectAsync(Host);
            string? connectError = _api.LastConnectError;   // capture before a sim fallback can mask it

            if (!connected && !preferSimulation)
            {
                // NO silent simulator fallback (it reported "Connected" for any address, hiding
                // that the real instrument was never reached — the user chased phantom
                // connections/disconnections for days). Unreachable = say so and stay
                // disconnected; the simulator runs only when explicitly enabled in Options.
                AlignError = !string.IsNullOrEmpty(connectError)
                    ? connectError
                    : $"Could not reach the instrument at {Host}. Check the address, then press Connect.";
            }

            OnPropertyChanged(nameof(IsSimulation));
            OnPropertyChanged(nameof(ConnectionStatusText));
            OnPropertyChanged(nameof(HostToolTip));

            if (connected) await LoadModelsAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadModelsAsync()
    {
        _modelsLoaded = true;
        var models = await _api.GetModelsAsync();
        Models.Clear();
        foreach (var model in models)
            Models.Add(model);

        // Default to "none" — only auto-select a model if the user configured a default by name.
        string preferred = InstrumentSettings.Current.DefaultModel;
        SelectedModel = !string.IsNullOrWhiteSpace(preferred)
            ? Models.FirstOrDefault(m => string.Equals(m.Name, preferred, StringComparison.OrdinalIgnoreCase))
            : Models.FirstOrDefault(m => m.Name.Contains("none", StringComparison.OrdinalIgnoreCase));

        // The firmware's command list arrives during the connect, after the state turns Connected.
        OnPropertyChanged(nameof(ShowHighAccuracy));
        OnPropertyChanged(nameof(ShowStraightThrough));
        OnPropertyChanged(nameof(ShowRealTimeHighAccuracy));

        // The header's firmware and serial, for every connection that comes up (this panel's, the automatic reconnect, or one
        // made elsewhere): the instrument may be another one, or have new firmware.
        if (await _api.GetVersionAsync() is { } version)
            VersionText = $"FW {version.SoftwareVersion}  •  S/N {version.SerialNumber}";
    }
}
