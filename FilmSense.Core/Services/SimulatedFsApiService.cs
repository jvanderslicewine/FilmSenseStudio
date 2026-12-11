using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Setup;

namespace FilmSenseStudio.Services;

/// <summary>
/// Software simulation of an FS-1 instrument. Implements the full <see cref="IFsApiService"/>
/// surface without hardware: it fabricates plausible single-measurement data, drifting alignment
/// signals, and a live dynamic time-series (a film growing over time). Used for development and
/// when "Use simulation" is enabled in Options.
/// </summary>
public sealed class SimulatedFsApiService : IFsApiService
{
    private static readonly IReadOnlyList<FsModel> SampleModels = new[]
    {
        new FsModel(0, "(none)"),
        new FsModel(1, "SiO2 on Si"),
        new FsModel(2, "Si3N4 on Si"),
        new FsModel(3, "Photoresist on Si"),
        new FsModel(4, "Pseudo Substrate", "Process"),
    };

    private readonly Random _rng = new();
    private readonly object _gate = new();

    private FsConnectionState _state = FsConnectionState.Disconnected;
    private double _acqSeconds = 2.5;
    private int _modelIndex = 1;

    // Simulated film state.
    private double _currentThickness = 100.0;
    private double _currentFitDiff = 0.0014;
    private double _alignX;
    private double _alignY;
    private double _aveInt = 23.0;

    // Auto-calibration simulation.
    private int _calStatus = 0;
    private int _calPollCount;

    // Dynamic acquisition state.
    private Timer? _dynamicTimer;
    private bool _dynamicRunning;
    private bool _dynamicPaused;
    private bool _fastMode;
    private int _dynamicRun;   // counts Start Dynamic: a tick of an earlier run's timer emits nothing
    private int _dynamicIndex;
    private double _dynamicThickness;
    private readonly List<double> _dynamicThicknesses = new();

    // Optional model-driven dynamic stream: when set, the dynamic timer replays these precomputed frames
    // (per-wavelength Psi/Delta + scalars generated from the analysis model's swept Min/Max/Increment
    // parameters) instead of the built-in film growth. Null for alignment and model-free simulation.
    private IReadOnlyList<IReadOnlyList<FsParameter>>? _dynamicScript;

    public FsConnectionState ConnectionState => _state;

    public string? LastConnectError => null;   // the simulator always connects

    public string Host { get; private set; } = "";

    public event EventHandler<FsConnectionState>? ConnectionStateChanged;
    public event EventHandler<IReadOnlyList<FsParameter>>? ParametersReceived;
    public event EventHandler<FsDynamicPoint>? DynamicPointReceived;

    public async Task<bool> ConnectAsync(string host, int port = 4000, CancellationToken cancellationToken = default)
    {
        Host = host;
        SetState(FsConnectionState.Connecting);
        await Task.Delay(250, cancellationToken);
        Advance();
        // As the instrument detects its rotator when its software starts: the setting applies from this connect. A change
        // stands for an fs-1 restart, which ends whatever was under way.
        bool waveplate = InstrumentSettings.Current.SimulateSourceWaveplate;
        if (waveplate != _simWaveplate) EndSimProcedures();
        _simWaveplate = waveplate;
        if (!_simWaveplate) _simCalPlateMode = false;   // its System Calibrations are the normal ones again
        SetState(FsConnectionState.Connected);
        return true;
    }

    /// <summary>An fs-1 restart: every procedure under way is gone (none, not cancelled), and the plate is released.</summary>
    private void EndSimProcedures()
    {
        StopDynamicTimer();
        _simAlignStart = null;
        if (_simMuStart is not null) { _simMuStart = null; _simMuState = FsMuellerState.None; }
        if (_simCalStart is not null) { _simCalStart = null; _simCalState = FsSystemCalState.None; }
        if (SimStCalRunning) _simStState = FsSystemCalState.None;
        if (SimWpCalRunning) _simWpState = FsSystemCalState.None;
        _simPlateHeld = false;
    }

    /// <summary>Moves every simulated procedure on to where its time says it is, finishing it when due (with its data), as the
    /// instrument's threads run whether or not anything asks: the first thing each method does that reads or gates on them.
    /// The status builders it calls don't call it.</summary>
    private void Advance()
    {
        if (_simMuStart is { } mu && SimMuDone(mu) >= SimMuCount) FinishSimMueller();
        if (_simCalStart is not null) _ = _simCalPlateMode ? SimPlateSystemCalStatus() : SimSystemCalStatus();
        if (SimStCalRunning) SimStCalStatus();
        if (SimWpCalRunning) SimWaveplateCalStatus();
    }

    /// <summary>As the firmware's ApiBusyExceptAlign: a single measurement or a Mueller run, a Real Time run, or a calibration
    /// under way. Read after <see cref="Advance"/>.</summary>
    private bool SimBusyExceptAlign => _simMeasuring || _dynamicRunning || _simMuStart is not null || _simCalStart is not null
        || SimStCalRunning || SimWpCalRunning;

    /// <summary>As ApiBusy: also the alignment loop.</summary>
    private bool SimBusy => SimBusyExceptAlign || _simAlignStart is not null;

    private volatile bool _simMeasuring;   // a single measurement is under way

    public async Task DisconnectAsync()
    {
        UserDisconnects++;
        CarryRun = false;
        StopDynamicTimer();
        await Task.Delay(30);
        SetState(FsConnectionState.Disconnected);
    }

    public Task<bool> CommunicationCheckAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected);

    public Task<FsVersionInfo?> GetVersionAsync(CancellationToken ct = default)
        => Task.FromResult<FsVersionInfo?>(new FsVersionInfo("4.00 (sim)", "260507"));

    public Task<FsHardwareStatus?> GetHardwareStatusAsync(CancellationToken ct = default)
        => Task.FromResult<FsHardwareStatus?>(new FsHardwareStatus(0x4162, 0));   // bit 14: angle detector

    public Task<double?> GetNominalAoiAsync(CancellationToken ct = default)
        => Task.FromResult<double?>(_state == FsConnectionState.Connected ? 65.0 : null);   // the simulated data's angle

    public Task<Data.LedLineshape[]?> GetLedLineshapesAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? Analysis.AnalysisSession.SimulatedLedLineshapes : null);

    public Task<bool> SetLockAsync(bool locked, CancellationToken ct = default) => Task.FromResult(true);

    public Task<IReadOnlyList<FsModel>> GetModelsAsync(CancellationToken ct = default) => Task.FromResult(SampleModels);

    public Task<bool> SetModelAsync(int modelIndex, CancellationToken ct = default)
    {
        if (modelIndex < 0 || modelIndex >= SampleModels.Count) return Task.FromResult(false);
        _modelIndex = modelIndex;
        return Task.FromResult(true);
    }

    public Task<bool> SetAcquisitionTimeAsync(float seconds, CancellationToken ct = default)
    {
        if (seconds <= 0) return Task.FromResult(false);
        _acqSeconds = seconds;
        return Task.FromResult(true);
    }

    public Task<bool> SetFastModeAsync(bool noDarkCorrection, int acqTimeIndex, int gainIndex, IReadOnlyList<int> wavelengthIndices, CancellationToken ct = default)
    {
        // The simulator has no physical analyzer: armed, it runs a fast tick rate. As firmware 9.16's cmd 67: no LEDs disarms
        // (answered as a refusal); nothing changes while anything measures; arming stops the alignment loop and refuses LEDs
        // the instrument lacks.
        Advance();
        var leds = wavelengthIndices ?? Array.Empty<int>();
        if (leds.Count == 0)
        {
            if (!SimBusy) _fastMode = false;
            return Task.FromResult(false);
        }
        _simAlignStart = null;
        int n = SimApiInfo.LedCount;
        if (leds.Count > n || leds.Distinct().Count() != leds.Count || leds.Any(i => i < 0 || i >= n) || SimBusy)
            return Task.FromResult(false);
        _fastMode = true;
        return Task.FromResult(true);
    }

    public async Task<bool> SetCalibrationLedAsync(int? ledIndex, bool dark = false, CancellationToken ct = default)
    {
        await Task.Delay(50, ct);   // mimic the command round trip
        return true;
    }

    public async Task<bool> SendLedLineshapesAsync(IReadOnlyList<Data.LedFitResult> fits, CancellationToken ct = default)
    {
        await Task.Delay(50, ct);
        return true;
    }

    public string? LastCalError => null;

    public Task<int> DrainCommandChannelAsync(int quietMs = 250, int maxWaitMs = 1000, CancellationToken ct = default)
        => Task.FromResult(0);   // no socket to desync in simulation

    public Task<FsSignalParms?> GetSignalParmsAsync(CancellationToken ct = default)
    {
        // Random walk to mimic a sample being aligned; drift gently toward zero so the alignment dot
        // hovers near center and the intensity sits in a realistic range for live-align testing.
        _alignX = Math.Clamp(_alignX * 0.9 + (_rng.NextDouble() - 0.5) * 0.02, -1.0, 1.0);
        _alignY = Math.Clamp(_alignY * 0.9 + (_rng.NextDouble() - 0.5) * 0.02, -1.0, 1.0);
        _aveInt = Math.Clamp(_aveInt + (_rng.NextDouble() - 0.5) * 0.3, 1.0, 40.0);
        float temp = (float)(25.0 + (_rng.NextDouble() - 0.5) * 0.2);
        return Task.FromResult<FsSignalParms?>(new FsSignalParms((float)_aveInt, (float)_alignX, (float)_alignY, temp));
    }

    public async Task<bool> SingleMeasurementAsync(CancellationToken ct = default)
    {
        Advance();
        // With a calibrated rotator an ordinary measurement is made with the plate at its park (firmware 9.16).
        if (_simWaveplate && SimPlateValid) _simPlateCount = SimParkUnits();
        _simMeasuring = true;
        try { await Task.Delay(Math.Min(2000, (int)(_acqSeconds * 250)), ct); }
        finally { _simMeasuring = false; }
        _currentThickness = NextThickness(_currentThickness);
        ParametersReceived?.Invoke(this, BuildParameters(_currentThickness));
        return true;
    }

    public Task<bool> SingleMeasurementStartAsync(CancellationToken ct = default)
    {
        _ = SingleMeasurementAsync(CancellationToken.None);
        return Task.FromResult(true);
    }

    // As cmd 39 (MeasuringSample): a caller polling it waits until the unit is no longer busy with the measurement.
    public Task<bool> SingleMeasurementInProgressAsync(CancellationToken ct = default) => Task.FromResult(_simMeasuring);

    public Task<bool> StartContinuousAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> StopContinuousAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<bool> StartDynamicAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            _dynamicTimer?.Dispose();   // started again without a Stop: still one timer
            int run = ++_dynamicRun;
            _dynamicRunning = true;
            _dynamicPaused = false;
            _dynamicIndex = 0;
            _dynamicThickness = 5.0;
            _dynamicThicknesses.Clear();
            int periodMs = _fastMode ? 60 : Math.Max(200, (int)(_acqSeconds * 400));
            _dynamicTimer = new Timer(OnDynamicTick, run, periodMs, periodMs);
        }

        return Task.FromResult(true);
    }

    public Task<FsStopResult> StopDynamicAsync(CancellationToken ct = default)
    {
        bool running = _dynamicRunning;
        StopDynamicTimer();
        return Task.FromResult(running ? FsStopResult.Stopped : FsStopResult.NoRun);
    }

    public Task<bool> PauseDynamicAsync(CancellationToken ct = default) { _dynamicPaused = true; return Task.FromResult(true); }
    public Task<bool> ResumeDynamicAsync(CancellationToken ct = default) { _dynamicPaused = false; return Task.FromResult(true); }
    public Task<bool> TriggerDynamicAsync(CancellationToken ct = default) { EmitDynamicPoint(null); return Task.FromResult(true); }

    public Task<FsDynamicStatus?> GetDynamicStatusAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            int count = _dynamicScript != null ? Math.Min(_dynamicIndex, _dynamicScript.Count) : _dynamicThicknesses.Count;
            return Task.FromResult<FsDynamicStatus?>(new FsDynamicStatus(_dynamicRunning && !_dynamicPaused, count));
        }
    }

    public Task<IReadOnlyList<FsParameter>> GetDynamicParameterResultsAsync(int pointIndex, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (pointIndex < 0 || pointIndex >= _dynamicThicknesses.Count)
                return Task.FromResult<IReadOnlyList<FsParameter>>(Array.Empty<FsParameter>());
            return Task.FromResult(BuildParameters(_dynamicThicknesses[pointIndex]));
        }
    }

    public Task<IReadOnlyList<FsParameter>> GetParmsAsync(CancellationToken ct = default)
        => Task.FromResult(BuildParameters(_currentThickness));

    public Task<bool> SaveSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default)
        => Task.FromResult(true);

    public Task<bool> OpenSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default)
        => Task.FromResult(true);

    // Model-driven single measurement (Film_Sense_Data text generated from the analysis model), used for
    // the next single measurement only; null = the built-in toy film response (QC pads, setup wizard).
    private string? _nextSingleText;

    /// <summary>Sets the data file the next single measurement returns (null = built-in film response).</summary>
    public void SetNextSingle(string? fileText) => _nextSingleText = fileText;

    public Task<byte[]?> SaveSingleMeasurementExternalAsync(CancellationToken ct = default)
    {
        if (_nextSingleText is { } modelText)
        {
            _nextSingleText = null;
            return Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes(modelText));
        }
        string text = SimDataGenerator.BuildSingle(_currentThickness, noise: 0.003);
        return Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes(text));
    }

    public Task<byte[]?> SaveDynamicMeasurementsExternalAsync(CancellationToken ct = default)
    {
        double[] series;
        lock (_gate)
        {
            series = _dynamicThicknesses.Count > 0 ? _dynamicThicknesses.ToArray() : new[] { _currentThickness };
        }

        string text = SimDataGenerator.BuildDynamic(series, noise: 0.003);
        return Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes(text));
    }

    public Task<bool> StartAutoCalibrationAsync(float nominalThicknessNm, float nominalAngleDeg, CancellationToken ct = default)
    {
        _calPollCount = 0;
        _calStatus = -1;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000, ct);
            _calStatus = 0;
            _alignX = 0.002;
            _alignY = 0.001;
        }, ct);
        return Task.FromResult(true);
    }

    public Task<int?> GetCalibrationStatusAsync(CancellationToken ct = default)
    {
        if (_calStatus == -1)
        {
            _calPollCount++;
            if (_calPollCount > 8) _calStatus = 0;
        }

        return Task.FromResult<int?>(_calStatus);
    }

    public Task<FsCalibrationResults?> GetCalibrationResultsAsync(CancellationToken ct = default)
        => Task.FromResult<FsCalibrationResults?>(new FsCalibrationResults(
            0.0003f, -0.01f, -0.005f, 65.166f, (float)_aveInt, (float)_alignX, (float)_alignY,
            0f, 0f, 0.9981f, 0f, 0f, 0f, 1.787f, 0.0003f));

    // The simulator streams dynamic points via its internal timer, so there is no separate data
    // socket to open/close.
    public Task<bool> StartDataStreamAsync() => Task.FromResult(true);
    public Task StopDataStreamAsync() => Task.CompletedTask;

    // ---- FS-API v2: a simulated instrument with a polarizer motor, an R-theta mapping stage and a Y-only angle detector,
    // and optionally the source waveplate rotator (InstrumentSettings.SimulateSourceWaveplate, read at connect); its firmware
    // has the plate-mode model (capability bit 6, as 9.16) ----

    private static readonly int[] SimCommands = { 100, 101, 102, 103, 104, 105, 130, 131, 132, 133, 135, 136, 137, 138, 139, 140, 141,
        142, 143, 150, 151, 155, 156, 157, 160, 161, 162, 163, 164, 170, 171, 172, 173, 174 };

    private static readonly FsApiInfo SimApiInfo =
        new(1, "4.00 (sim)", "260507", Capabilities: 1 | 2 | 4 | 8 | 16 | 64 | 128 | 256, MaxPayload: 99995, Gen2: 4, LedCount: 8,
            CalPolarizerPositions: 8, Commands: SimCommands);

    private static readonly FsApiInfo SimApiInfoWaveplate = SimApiInfo with { Capabilities = 1 | 2 | 4 | 8 | 16 | 32 | 64 | 128 | 256 };

    // ---- Control claim: supported, and this program always holds it while connected ----

    private readonly DateTime _simStart = DateTime.UtcNow;

    public FsControlState? ControlState => _state == FsConnectionState.Connected
        ? new FsControlState(FsClaimState.Held, true, 30, 0, 1, "FS Studio (simulation)", "127.0.0.1", 1,
            (uint)(DateTime.UtcNow - _simStart).TotalSeconds, 1, "")
        : null;
    public bool HoldsControl => _state == FsConnectionState.Connected;
    public bool ControlSupported => true;
    public bool ControlSettled => _state == FsConnectionState.Connected;
    public DateTime? ControlResumableUntil => null;
    public DateTime? ClaimRefusedUntil => null;
    public int UserDisconnects { get; private set; }
    public bool CarryRun { get; set; }
    public DateTime? DataStreamEndedUtc => null;
    public event EventHandler? ControlStateChanged { add { } remove { } }
    public event EventHandler<string>? InstrumentRestarted { add { } remove { } }
    public event EventHandler? DataStreamEnded { add { } remove { } }
    public Task<FsControlState?> GetControlStateAsync(CancellationToken ct = default) => Task.FromResult(ControlState);
    public Task ReleaseControlAsync() => Task.CompletedTask;

    // Simulated R-theta stage (FS-RT300-like): 155 mm reach, load point (0, 155), Z nominal 0.7 mm. Moves take time
    // in proportion to the distance; the auto-align lands Z near a gently tilted "sample surface".
    private const double SimStageRMax = 155, SimStageNominalZ = 0.7;
    private double _stageX, _stageY = 155, _stageZ;
    private bool _stageHomed;

    private FsStageState SimStage() => new(FsStageType.RTheta, _stageHomed, (float)_stageX, (float)_stageY, (float)_stageZ,
        0, (float)SimStageRMax, 0, 0, 0, 10, 0, (float)SimStageRMax, (float)SimStageNominalZ, 0);

    /// <summary>Where the simulated sample surface is (mm): a slight tilt and bow.</summary>
    private double SimSurfaceZ(double x, double y) => SimStageNominalZ + 0.0004 * x - 0.0002 * y + 2e-6 * (x * x + y * y);

    public Task<FsStageState?> GetStageAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? SimStage() : null);

    public Task<FsApiResult<FsStageState>> GetStageResultAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected
            ? new FsApiResult<FsStageState>(FsApiStatus.Ok, SimStage())
            : new FsApiResult<FsStageState>(FsApiStatus.NotAvailable, null));

    // The stage commands stop the alignment loop, then refuse while anything else is busy (the firmware's ApiStageGate).

    public async Task<FsApiResult<FsStageState>> StageMoveToAsync(float x, float y, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!float.IsFinite(x) || !float.IsFinite(y) || Math.Sqrt(x * x + y * y) > SimStageRMax) return new(FsApiStatus.BadArgument, null);
        Advance();
        _simAlignStart = null;
        if (SimBusyExceptAlign) return new(FsApiStatus.Busy, null);
        if (!_stageHomed) { await Task.Delay(1500, ct); _stageHomed = true; }
        double d = Math.Sqrt((x - _stageX) * (x - _stageX) + (y - _stageY) * (y - _stageY));
        await Task.Delay((int)Math.Min(4000, 150 + 12 * d), ct);
        _stageX = x;
        _stageY = y;
        _simZAligned = false;
        return new(FsApiStatus.Ok, SimStage());
    }

    public async Task<FsApiResult<FsStageState>> StageMoveZAsync(float z, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!float.IsFinite(z) || z < 0 || z > 10) return new(FsApiStatus.BadArgument, null);
        Advance();
        _simAlignStart = null;
        if (SimBusyExceptAlign) return new(FsApiStatus.Busy, null);
        await Task.Delay((int)Math.Min(2000, 100 + 300 * Math.Abs(z - _stageZ)), ct);
        _stageZ = z;
        _simZAligned = false;
        return new(FsApiStatus.Ok, SimStage());
    }

    public async Task<FsApiResult<FsStageState>> StageHomeAsync(FsStageHome what, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        Advance();
        _simAlignStart = null;
        if (SimBusyExceptAlign) return new(FsApiStatus.Busy, null);
        await Task.Delay(what == FsStageHome.HomeZ ? 800 : 2000, ct);
        _simZAligned = false;
        switch (what)
        {
            case FsStageHome.Load: _stageX = 0; _stageY = SimStageRMax; _stageHomed = true; break;
            case FsStageHome.HomeXY: _stageX = 0; _stageY = 0; _stageHomed = true; break;
            case FsStageHome.HomeZ: _stageZ = 0; break;
        }

        return new(FsApiStatus.Ok, SimStage());
    }

    public async Task<FsApiResult<FsStageAlignResult>> StageAutoAlignAsync(bool fromNominal, bool searchIfNoSignal = false, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        Advance();
        _simAlignStart = null;
        if (SimBusyExceptAlign) return new(FsApiStatus.Busy, null);
        if (fromNominal) _stageZ = SimStageNominalZ;
        await Task.Delay(fromNominal ? 1200 : 600, ct);
        // More than 1 mm from the surface the simulated detectors see nothing: fail, or search the range as 9.04 does.
        bool searched = false;
        if (Math.Abs(_stageZ - SimSurfaceZ(_stageX, _stageY)) > 1.0)
        {
            if (!searchIfNoSignal) return new(FsApiStatus.Ok, new FsStageAlignResult(1, 0, 0, SimStage()));
            await Task.Delay(3000, ct);
            searched = true;
        }
        _stageZ = SimSurfaceZ(_stageX, _stageY) + (_rng.NextDouble() - 0.5) * 0.002;
        _alignY = (_rng.NextDouble() - 0.5) * 0.008;
        _simZAligned = true;
        return new(FsApiStatus.Ok, new FsStageAlignResult(0, (float)_alignY, (float)_aveInt, SimStage(), searched));
    }

    private int _zoneAverage = 2;   // the FS-1 default: single and dynamic

    public Task<int?> ZoneAverageAsync(int? set = null, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected || set is > 2 or < 0) return Task.FromResult<int?>(null);
        if (set is int m)
        {
            Advance();
            if (SimBusyExceptAlign) return Task.FromResult<int?>(null);   // as the firmware: Busy while anything measures
            _zoneAverage = m;
        }
        return Task.FromResult<int?>(_zoneAverage);
    }

    private FsUploadState? _upload;

    /// <summary>The files "arrive" at about 10 MB/s and are processed at once; nothing restarts.</summary>
    public async Task<FsApiStatus> UploadToInstrumentAsync(IReadOnlyList<(string Name, byte[] Data)> files, FsUploadMode mode,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return FsApiStatus.NotAvailable;
        if (files.Count == 0 || (mode == FsUploadMode.UpdateSoftware
            && (files.Count != 1 || !files[0].Name.Contains("FS-1_update", StringComparison.Ordinal))))
            return FsApiStatus.BadArgument;
        long total = Math.Max(1, files.Sum(f => (long)f.Data.Length)), sent = 0;
        foreach (var (_, data) in files)
            for (int off = 0; off < data.Length; off += 100_000)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(10, CancellationToken.None);
                sent += Math.Min(100_000, data.Length - off);
                progress?.Report((double)sent / total);
            }
        _upload = new FsUploadState(true, false, 10, 0, 0);
        return FsApiStatus.Ok;
    }

    public Task<FsUploadState?> GetUploadStateAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? _upload ?? new FsUploadState(false, false, 0, 0, 0) : null);

    public Task<FsSignals?> GetLastSignalsAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsSignals?>(null);
        float frontY = (float)(0.8 * _alignY + 0.12 + (_rng.NextDouble() - 0.5) * 0.004);
        return Task.FromResult<FsSignals?>(new FsSignals((float)_aveInt, (float)_alignX, (float)_alignY, 50, 0, frontY,
            (float)(25 + 0.05 * _rng.NextDouble()), (float)_stageZ));
    }

    public async Task<bool> JogStageAsync(float dx, float dy, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return false;
        // cmd 43 jogs in the camera frame, which an R-theta stage rotates with theta (theta 0 = +Y axis).
        double theta = -Math.Atan2(_stageX, _stageY);
        double wx = dx * Math.Cos(theta) - dy * Math.Sin(theta), wy = dx * Math.Sin(theta) + dy * Math.Cos(theta);
        var r = await StageMoveToAsync((float)(_stageX + wx), (float)(_stageY + wy), ct);
        return r.Ok;
    }

    public Task<bool> SetScanPatternAsync(int index, CancellationToken ct = default) => Task.FromResult(index >= 0);

    private const double SimPolarizerStepDeg = 1.8;
    private double _polarizerAngle = 45;

    public FsApiInfo? Api2Info => _state == FsConnectionState.Connected ? (_simWaveplate ? SimApiInfoWaveplate : SimApiInfo) : null;

    private FsPolarizerState SimPolarizer()
    {
        double rel = ((_polarizerAngle - 45) % 360 + 360) % 360;
        var pos = Math.Abs(rel) < 1e-6 ? FsPolarizerPosition.Plus45
            : Math.Abs(rel - 270) < 1e-6 ? FsPolarizerPosition.Minus45 : FsPolarizerPosition.Elsewhere;
        return new FsPolarizerState((float)_polarizerAngle, pos, Homed: true, 999, 49.5f, 49f);
    }

    public Task<FsInstrumentState?> GetStateAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsInstrumentState?>(null);
        Advance();
        // As the firmware's flags: a Mueller run measures; the mode stays Single during calibrations.
        var flags = FsStateFlags.None;
        if (_simMeasuring || _simMuStart is not null) flags |= FsStateFlags.Measuring;
        if (_dynamicRunning) flags |= FsStateFlags.DynamicAcquiring;
        if (_simCalStart is not null || SimStCalRunning || SimWpCalRunning) flags |= FsStateFlags.Calibrating;
        if (_simAlignStart is not null) flags |= FsStateFlags.Aligning;
        if (SimBusy) flags |= FsStateFlags.Busy;
        if (_fastMode) flags |= FsStateFlags.FastMode;
        string model = SampleModels.FirstOrDefault(m => m.Index == _modelIndex)?.Name ?? "(none)";
        return Task.FromResult<FsInstrumentState?>(new FsInstrumentState(
            _dynamicRunning ? FsInstrumentMode.Dynamic : FsInstrumentMode.Single, flags,
            (float)(25 + 0.05 * _rng.NextDouble()), (float)_acqSeconds, SimPolarizer(), 0, model, ""));
    }

    public async Task<bool?> AbortAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return null;
        Advance();
        bool wasBusy = SimBusy;
        // The plate procedures (firmware 9.16) end at the park, a cancelled plate calibration back where it started, and
        // release the plate; nothing else moves or releases it (a Hold stays).
        bool parks = (_simMuStart is not null && _simMuPlan is not null) || (_simCalStart is not null && _simCalPlateMode);
        bool plateCal = SimWpCalRunning;
        if (_simMuStart is not null)
        {
            _simMuStart = null;
            _simMuState = FsMuellerState.Cancelled;
        }
        if (_dynamicRunning) await StopDynamicAsync(ct);
        _simAlignStart = null;
        if (_simCalStart is not null)
        {
            _simCalStart = null;
            _simCalState = FsSystemCalState.Cancelled;
        }
        if (SimStCalRunning) _simStState = FsSystemCalState.Cancelled;
        if (SimWpCalRunning) _simWpState = FsSystemCalState.Cancelled;
        if (parks) _simPlateCount = SimParkUnits();
        if (plateCal) _simPlateCount = _simWpStartUnits;
        if (parks || plateCal) _simPlateHeld = false;
        return wasBusy;
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerHomeAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        Advance();
        if (SimBusy) return new(FsApiStatus.Busy, null);
        await Task.Delay(800, ct);
        _polarizerAngle = 45;
        return new(FsApiStatus.Ok, SimPolarizer());
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerMoveToAsync(float angleDeg, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!(angleDeg >= -360 && angleDeg <= 360)) return new(FsApiStatus.BadArgument, null);
        Advance();
        if (SimBusy) return new(FsApiStatus.Busy, null);   // as the firmware: also while the alignment loop runs
        double target = 45 + Math.Round((angleDeg - 45) / SimPolarizerStepDeg) * SimPolarizerStepDeg;
        await Task.Delay((int)Math.Min(1500, 200 + 6 * Math.Abs(target - _polarizerAngle)), ct);
        _polarizerAngle = target;
        return new(FsApiStatus.Ok, SimPolarizer());
    }

    public Task<FsPolarizerState?> GetPolarizerAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? SimPolarizer() : null);

    // Simulated alignment: ~1 s polarizer home, then a reading every ~120 ms that starts off-center and
    // settles toward zero over several seconds (so the ±0.02 gate can be seen working). After the stage's Z auto-align
    // the sample is aligned already, and the reading starts where that left it.
    private DateTime? _simAlignStart;
    private double _simAlignX0, _simAlignY0;
    private bool _simZAligned;   // the stage's Z auto-align left the sample aligned (until the stage moves)

    public Task<FsApiStatus> StartAlignAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult(FsApiStatus.NotAvailable);
        Advance();
        if (_simAlignStart is not null) return Task.FromResult(FsApiStatus.Ok);   // already aligning
        if (SimBusyExceptAlign) return Task.FromResult(FsApiStatus.Busy);
        _simAlignStart = DateTime.UtcNow;
        _simAlignX0 = _simZAligned ? _alignX : 0.06 + 0.08 * _rng.NextDouble();
        _simAlignY0 = _simZAligned ? _alignY : -(0.04 + 0.06 * _rng.NextDouble());
        _polarizerAngle = 45;
        return Task.FromResult(FsApiStatus.Ok);
    }

    public Task<FsApiStatus> StopAlignAsync(CancellationToken ct = default)
    {
        _simAlignStart = null;
        return Task.FromResult(FsApiStatus.Ok);
    }

    public Task<FsAlignReading?> GetAlignAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsAlignReading?>(null);
        if (_simAlignStart is not { } start)
            return Task.FromResult<FsAlignReading?>(new FsAlignReading(false, 0, 0, 0, 0, 0, 0, 25, 0));
        double t = (DateTime.UtcNow - start).TotalSeconds - 1.0;
        uint seq = t <= 0 ? 0 : (uint)(t / 0.12) + 1;
        double decay = Math.Pow(0.97, seq);
        _alignX = _simAlignX0 * decay + (_rng.NextDouble() - 0.5) * 0.004;
        _alignY = _simAlignY0 * decay + (_rng.NextDouble() - 0.5) * 0.004;
        // A Y-only angle detector (FrontX = 0) that follows the tilt a little.
        float frontY = (float)(0.8 * _alignY + 0.12 + (_rng.NextDouble() - 0.5) * 0.004);
        // The angle of incidence the instrument works out from it (firmware 9.25): 65 degrees at the calibration's
        // reading, 0.42 degrees per unit of the detector's reading (about fs17's).
        float angle = (float)(65.0 + 0.42 * (frontY - 0.12));
        // Each LED's intensity: a typical FS-8 spread (weak UV and IR) around the average, which leaves the UV LED out.
        var leds = SimLedShape.Select(f => (float)(_aveInt * f * (1 + (_rng.NextDouble() - 0.5) * 0.01))).ToArray();
        return Task.FromResult<FsAlignReading?>(new FsAlignReading(true, seq, (float)_alignX, (float)_alignY,
            (float)_aveInt, 0, frontY, (float)(25 + 0.05 * _rng.NextDouble()), 0, leds, angle));
    }

    /// <summary>The simulated LEDs' intensities relative to the average (LEDs 2–8 average 1).</summary>
    private static readonly double[] SimLedShape = { 0.45, 0.95, 1.25, 1.10, 1.15, 1.00, 0.85, 0.70 };

    // Simulated System Calibration: polarizer home calibration, NP positions, fitting — on a timer. With the rotator (the
    // plate-mode model, as firmware 9.16) it is the System Calibration with the source waveplate: a plate run on the wafer,
    // the plate calibration's 8 orientations × the 8 polarizer positions (64 acquisitions), saved apart from the normal one.
    private DateTime? _simCalStart;
    private FsSystemCalState _simCalState = FsSystemCalState.None;
    private bool _simCalPlateMode;   // the System Calibration under way (or last run) is the source waveplate's
    private bool _simCalThermal;     // ... its reference sample is the thermal oxide (firmware 9.26)

    public async Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(bool thermalOxideReference = false, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        Advance();
        _simAlignStart = null;
        if (SimBusy) return new(FsApiStatus.Busy, null);
        // The thermal oxide reference is the standard System Calibration's only (result 7, as firmware 9.26).
        if (thermalOxideReference && _simWaveplate)
            return new(FsApiStatus.Ok, new FsSystemCalStart(7, "The thermal oxide reference is not available with the automated source compensator installed.", 0, 0, 0));
        // With the rotator, the System Calibration is made with the plate: it needs the plate's calibration (its orientations).
        // Refused before the check measurement, as firmware 9.16 does (result 5).
        if (_simWaveplate && !SimPlateValid)
            return new(FsApiStatus.Ok, new FsSystemCalStart(5, "The source waveplate rotator is installed: the System Calibration runs in its " +
                "plate mode, which needs a passed source waveplate calibration with its position known. Calibrate the waveplate first.", 0, 0, 0));
        // The simulated instrument has a mapping stage. As the firmware's start does there: the stage goes to the center and
        // Z is auto-aligned before the check measurement, and AlignX may be up to 0.2 (the stage's tilt can't be adjusted).
        _stageX = 0;
        _stageY = 0;
        _stageZ = SimSurfaceZ(0, 0) + (_rng.NextDouble() - 0.5) * 0.002;
        _alignY = (_rng.NextDouble() - 0.5) * 0.008;
        _simZAligned = true;
        await Task.Delay(300, ct);   // the check measurement
        float x = (float)_alignX, y = (float)_alignY, intensity = (float)_aveInt;
        var (result, message) = Math.Abs(x) > 0.2 ? (2, "AlignX exceeds spec (&plusmn0.2), System Calibration Cancelled")
            : Math.Abs(y) > 0.026 ? (3, "AlignY exceeds spec (&plusmn0.02), System Calibration Cancelled")
            : (0, "");
        if (result == 0)
        {
            _simCalStart = DateTime.UtcNow;
            _simCalState = FsSystemCalState.Running;
            _simCalPlateMode = _simWaveplate;
            _simCalThermal = thermalOxideReference;
            if (_simCalPlateMode) _simPlateHeld = true;
            // Raw RMSEs around the production limit (0.0007), so both outcomes can be seen.
            _simSysCalFitDiff = (float)(0.00040 + 0.00035 * _rng.NextDouble());
            _simOffSampleFitDiff = (float)(0.00030 + 0.00030 * _rng.NextDouble());
        }
        return new(FsApiStatus.Ok, new FsSystemCalStart(result, message, x, y, intensity));
    }

    private float _simSysCalFitDiff, _simOffSampleFitDiff;

    public Task<FsSystemCalStatus?> GetSystemCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsSystemCalStatus?>(null);
        Advance();
        return Task.FromResult<FsSystemCalStatus?>(_simCalPlateMode ? SimPlateSystemCalStatus() : SimSystemCalStatus());
    }

    /// <summary>The simulated normal System Calibration's cmd 151 reply (finishing it when due).</summary>
    private FsSystemCalStatus SimSystemCalStatus()
    {
        const int positions = 8;
        int step = positions;
        string stepText = "";
        if (_simCalStart is { } start)
        {
            // Home cal 3 s, 8 positions × 1.2 s, then the fit like the instrument: a preliminary fit
            // (4 iterations × 0.5 s) and 7 fit iterations × 1.5 s, then the polarizer offset 2 s.
            double t = (DateTime.UtcNow - start).TotalSeconds;
            double fit = 3 + positions * 1.2;
            if (t < 3) { step = -1; stepText = "System Calibration"; }
            else if (t < fit) { step = (int)((t - 3) / 1.2); stepText = "System Calibration"; }
            else if (t < fit + 2) stepText = $"Fitting Calibration Data (pre-fit iteration {(int)((t - fit) / 0.5) + 1})";
            else if (t < fit + 2 + 7 * 1.5) stepText = $"Fitting Calibration Data (fit iteration {(int)((t - fit - 2) / 1.5) + 1})";
            else if (t < fit + 2 + 7 * 1.5 + 2) stepText = "Calibrating PolOffset";
            else
            {
                _simCalStart = null;
                _simCalState = FsSystemCalState.Succeeded;
            }
        }
        bool done = _simCalState is FsSystemCalState.Succeeded;
        return new FsSystemCalStatus(_simCalState, step, positions, stepText,
            done ? $"Sys. Cal. RMSE.={_simSysCalFitDiff:0.0000}{(_simCalThermal ? " (thermal oxide reference)" : "")}, System Calibration is SUCCESSFUL!" : "",
            done ? $"Off-Samp. Cal. RMSE.={_simOffSampleFitDiff:0.0000}, SrcRot=-0.010, DetRot=-0.005<br/><font color=\"green\">Off-Sample Calibration is SUCCESSFUL!</font>" : "",
            done ? _simSysCalFitDiff : null, done ? _simOffSampleFitDiff : null);
    }

    /// <summary>The simulated System Calibration with the source waveplate (cmd 151 with its plate-mode tail, as firmware 9.16):
    /// no polarizer home calibration, 8 orientations × 8 polarizer positions × 0.25 s counted k·NP + j (in both step fields; =
    /// 64 while fitting and after), then the fit of the off-sample part (a preliminary fit, 5 iterations), at the end the plate
    /// at its park. The fitted frame rotations are the simulated reflection geometry's plus a little calibration error.</summary>
    private FsSystemCalStatus SimPlateSystemCalStatus()
    {
        const int positions = 8, steps = SimPlateK * positions;
        const double per = 0.25, fit = steps * per;
        int step = steps;
        string stepText = "";
        if (_simCalStart is { } start)
        {
            double t = (DateTime.UtcNow - start).TotalSeconds;
            if (t < fit)
            {
                step = Math.Min(steps - 1, (int)(t / per));
                stepText = SimPlateSysCalName;
                _simPlateCount = _simPlateResult!.Orientations[step / positions].Units;
            }
            else if (t < fit + 2) stepText = $"Fitting Calibration Data (pre-fit iteration {(int)((t - fit) / 0.5) + 1})";
            else if (t < fit + 2 + 5) stepText = $"Fitting Calibration Data (fit iteration {(int)(t - fit - 2) + 1})";
            else
            {
                _simCalStart = null;
                _simCalState = FsSystemCalState.Succeeded;
                var wvl = Analysis.AnalysisSession.SimulatedLedLineshapes;
                _simPlateSysCal = new SimPlateSystemCal(_simPlateResult!, DateTime.Now, _simSysCalFitDiff,
                    SimSourceRotDeg + 0.002 * NormalSample(),
                    Enumerable.Range(0, wvl.Length).Select(_ => SimDetectorRotDeg + 0.002 * NormalSample()).ToArray());
                _simPlateCount = SimParkUnits();
                _simPlateHeld = false;
            }
        }
        bool ok = _simCalState is FsSystemCalState.Succeeded && _simPlateSysCal is not null;
        var c = _simPlateSysCal;
        // In plate mode both RMSEs are the one fit's (as the firmware reports them).
        return new FsSystemCalStatus(_simCalState, step, positions, stepText,
            ok ? $"Sys. Cal. RMSE.={_simSysCalFitDiff:0.0000}, {SimPlateSysCalName} is SUCCESSFUL!" : "",
            ok ? $"Off-Samp. Cal. RMSE.={_simSysCalFitDiff:0.0000}, SrcRot={c!.SrcRotDeg:0.000}, DetRot={c.DetRotDeg.Average():0.000}" +
                 "<br/><font color=\"green\">Off-Sample Calibration is SUCCESSFUL!</font>" : "",
            ok ? _simSysCalFitDiff : null, ok ? _simSysCalFitDiff : null)
        {
            PlateMode = true, PlateStep = step, PlateSteps = steps,
        };
    }

    private const string SimPlateSysCalName = "System Calibration with the source waveplate";

    // The simulated reflection geometry: the source arm turns the plate's states by SimSourceRotDeg into the sample's frame,
    // and the detector sees the sample's frame turned by SimDetectorRotDeg. A reflection plate run (cmd 170 flags bit 1) turns
    // them back with the System Calibration made with the source waveplate (its fitted values, per LED for the detector), as
    // the firmware's calcStokesWP does; a straight-through run has neither.
    private const double SimSourceRotDeg = -0.35, SimDetectorRotDeg = 0.25;

    /// <summary>The System Calibration made with the source waveplate: its fitted frame rotations and the plate calibration it
    /// was made on (a new plate calibration leaves it behind, as the firmware keys WPOScal.txt to WPcal.txt).</summary>
    private sealed record SimPlateSystemCal(FsWaveplateCalibration Plate, DateTime Time, double FitDiff, double SrcRotDeg, double[] DetRotDeg);

    private SimPlateSystemCal? _simPlateSysCal;

    private bool SimPlateSysCalLoaded => _simPlateSysCal is { } c && ReferenceEquals(c.Plate, _simPlateResult);

    /// <summary>A Stokes vector's frame turned by <paramref name="deg"/> (its polarization azimuth + deg).</summary>
    private static double[] Rotate(double[] s, double deg)
    {
        double a = 2 * deg * Math.PI / 180, c = Math.Cos(a), n = Math.Sin(a);
        return new[] { s[0], c * s[1] - n * s[2], n * s[1] + c * s[2], s[3] };
    }

    // Simulated Straight-Through Calibration: polarizer home calibration (3 s), then 5 sets (waveplate A–D,
    // removed) that each wait for STCalNext and acquire 8 positions × 0.6 s, then the fit (~9 s).
    private FsSystemCalState _simStState = FsSystemCalState.None;
    private int _simStSet = -1;               // -1 home cal, 0..4 sets, 5 fitting / done
    private bool _simStWaiting;
    private DateTime _simStPhaseStart;
    private float? _simStFitDiff;
    private bool SimStCalRunning => _simStState == FsSystemCalState.Running;

    public Task<FsApiStatus> StartStraightThroughCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult(FsApiStatus.NotAvailable);
        // With the rotator, the knob calibration is refused (as firmware 9.15 refuses cmd 155 mode 0): its straight-through
        // calibration is the plate's.
        if (_simWaveplate) return Task.FromResult(FsApiStatus.NotSupported);
        Advance();
        _simAlignStart = null;
        if (SimBusy) return Task.FromResult(FsApiStatus.Busy);
        _simLastStMode = 0;
        _simStState = FsSystemCalState.Running;
        _simStSet = -1;
        _simStWaiting = false;
        _simStFitDiff = null;
        _simStPhaseStart = DateTime.UtcNow;
        return Task.FromResult(FsApiStatus.Ok);
    }

    public Task<bool?> StraightThroughCalibrationNextAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<bool?>(null);
        Advance();
        if (!SimStCalRunning || !_simStWaiting) return Task.FromResult<bool?>(false);
        _simStWaiting = false;
        _simStPhaseStart = DateTime.UtcNow;
        return Task.FromResult<bool?>(true);
    }

    public Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsStraightThroughCalStatus?>(null);
        Advance();
        return Task.FromResult<FsStraightThroughCalStatus?>(_simLastStMode == 1 ? SimWaveplateCalStatus() : SimStCalStatus());
    }

    /// <summary>The simulated standard straight-through calibration's cmd 157 reply (moving it on when due).</summary>
    private FsStraightThroughCalStatus SimStCalStatus()
    {
        const int positions = 8;
        string stepText = "";
        if (SimStCalRunning)
        {
            double t = (DateTime.UtcNow - _simStPhaseStart).TotalSeconds;
            if (_simStSet < 0)
            {
                stepText = "Straight-Through Calibration";
                if (t >= 3) { _simStSet = 0; _simStWaiting = true; _simStPhaseStart = DateTime.UtcNow; }
            }
            else if (_simStSet <= 4)
            {
                stepText = "Straight-Through Calibration";
                if (!_simStWaiting && t >= positions * 0.6)
                {
                    _simStSet++;
                    _simStPhaseStart = DateTime.UtcNow;
                    _simStWaiting = _simStSet <= 4;
                }
            }
            else if (t < 2) stepText = $"Fitting Calibration Data (pre-fit iteration {(int)(t / 0.5) + 1})";
            else if (t < 9) stepText = $"Fitting Calibration Data (fit iteration {(int)(t - 2) + 1})";
            else
            {
                // Raw RMSE around the production limit (0.0004), so both outcomes can be seen.
                _simStFitDiff = (float)(0.00020 + 0.00025 * _rng.NextDouble());
                _simStState = FsSystemCalState.Succeeded;
            }
        }

        int step = _simStSet < 0 ? -1
            : _simStSet > 4 ? 5 * positions
            : _simStSet * positions + (_simStWaiting ? 0
                : Math.Min(positions - 1, (int)((DateTime.UtcNow - _simStPhaseStart).TotalSeconds / 0.6)));
        bool done = _simStState == FsSystemCalState.Succeeded && _simStFitDiff is not null;
        string result = done
            ? $"S-T Cal. RMSE.={_simStFitDiff:0.0000}<br/><font color=\"green\">S-T Calibration is SUCCESSFUL!</font>"
            : "";
        var perWvl = done
            ? Enumerable.Range(0, 8).Select(_ => (float)(_simStFitDiff!.Value * (0.6 + 0.8 * _rng.NextDouble()))).ToArray()
            : new float[8];
        return new FsStraightThroughCalStatus(
            _simStState, step, positions, SimStCalRunning && _simStWaiting, SimStCalRunning ? stepText : "", result,
            done ? _simStFitDiff : null, 0,
            done ? (float)(0.002 * (_rng.NextDouble() - 0.5)) : 0, done ? (float)(0.002 * (_rng.NextDouble() - 0.5)) : 0,
            0.005f, perWvl);
    }

    /// <summary>
    /// Loads a model-driven dynamic stream the next dynamic run will replay (one frame per time point), or
    /// null to revert to the built-in film growth. Set just before Start Dynamic; auto-cleared on Stop.
    /// </summary>
    public void SetDynamicScript(IReadOnlyList<IReadOnlyList<FsParameter>>? frames)
    {
        lock (_gate) _dynamicScript = frames;
    }

    // ---- Simulated Mueller matrix measurement: polarizer home (1 s), then 8 positions (time + 0.3 s each) ----

    private DateTime? _simMuStart;
    private FsMuellerState _simMuState = FsMuellerState.None;
    private double _simMuSeconds = 1;
    private FsMuellerRaw? _simMuData;
    private double[][,]? _simMuSample;   // per LED 4×4, set by ConfigureSimulatedMueller; null = air (identity)
    private const int SimMuPositions = 8;
    // A plate run's positions (plate orientation k, polarizer position j) in the order measured; null = a polarizer run.
    private List<(int K, int J)>? _simMuPlan;
    private bool _simMuReflection;       // the plate run is in the reflection frame (cmd 170 flags bit 1)
    private int SimMuCount => _simMuPlan?.Count ?? SimMuPositions;

    /// <summary>The sample the next simulated Mueller measurement sees: one 4×4 Mueller matrix per simulated LED
    /// (the simulator's eight, <see cref="Analysis.AnalysisSession.SimulatedLedLineshapes"/>), or null for air.</summary>
    public void SetNextMueller(double[][,]? perLed) => _simMuSample = perLed;

    /// <summary>A Mueller run starts after stopping the alignment loop, and not while anything else is busy or Fast Mode is
    /// armed (as the firmware's cmd 170).</summary>
    private bool SimBusyForMueller => SimBusy || _fastMode;

    /// <summary>The positions a Mueller run started at <paramref name="start"/> has measured by now.</summary>
    private int SimMuDone(DateTime start)
    {
        double t = (DateTime.UtcNow - start).TotalSeconds - 1;
        return t < 0 ? 0 : Math.Min(SimMuCount, (int)(t / (_simMuSeconds + 0.3)));
    }

    /// <summary>The run's end: its data, and a plate run's plate at its park (firmware 9.16), released.</summary>
    private void FinishSimMueller()
    {
        _simMuStart = null;
        _simMuData = _simMuPlan is { } plan ? SimulatePlateMueller(plan) : SimulateMueller();
        _simMuState = FsMuellerState.Done;
        if (_simMuPlan is null) return;
        _simPlateCount = SimParkUnits();
        _simPlateHeld = false;
    }

    public Task<FsApiStatus> StartMuellerAsync(double secondsPerPosition, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult(FsApiStatus.NotAvailable);
        if (!(secondsPerPosition > 0 && secondsPerPosition <= 60)) return Task.FromResult(FsApiStatus.BadArgument);
        // With the rotator every run is a plate run (as firmware 9.15 refuses cmd 170 without flags bit 0 there).
        if (_simWaveplate) return Task.FromResult(FsApiStatus.NotSupported);
        Advance();
        _simAlignStart = null;
        if (SimBusyForMueller) return Task.FromResult(FsApiStatus.Busy);
        _simMuPlan = null;
        _simMuSeconds = secondsPerPosition;
        _simMuData = null;
        _simMuState = FsMuellerState.Running;
        _simMuStart = DateTime.UtcNow;
        return Task.FromResult(FsApiStatus.Ok);
    }

    public Task<FsApiResult<string>> StartMuellerPlateRunAsync(double secondsPerPosition, int polarizerMask = 0, int orientationMask = 0,
        bool reflection = false, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected || !_simWaveplate || (reflection && Api2Info?.HasPlateModeModel != true))
            return Task.FromResult(new FsApiResult<string>(FsApiStatus.NotAvailable, null));
        if (!(secondsPerPosition > 0 && secondsPerPosition <= 60)) return Task.FromResult(new FsApiResult<string>(FsApiStatus.BadArgument, null));
        Advance();
        if (_simPlateResult is not { Passed: true } cal)
            return Task.FromResult(new FsApiResult<string>(FsApiStatus.NotSupported, _simPlateResult is null
                ? "The source waveplate is not calibrated: run the straight-through calibration."
                : "The source waveplate calibration did not pass: calibrate it again."));
        // The reflection frame (flags bit 1) comes from the System Calibration made with the source waveplate.
        if (reflection && !SimPlateSysCalLoaded)
            return Task.FromResult(new FsApiResult<string>(FsApiStatus.NotSupported, _simPlateSysCal is null
                ? "No System Calibration with the source waveplate: a reflection plate run needs it (run System Calibration)."
                : "The System Calibration with the source waveplate was made on an earlier waveplate calibration: run System Calibration again."));
        int pol = polarizerMask == 0 ? 0xAA : polarizerMask & 0xFF;
        int orient = orientationMask == 0 ? (1 << cal.BestA) | (1 << cal.BestB) : orientationMask & ((1 << SimPlateK) - 1);
        var plan = new List<(int K, int J)>();
        for (int k = 0; k < SimPlateK; k++)
            for (int j = 0; j < SimMuPositions; j++)
                if ((orient >> k & 1) != 0 && (pol >> j & 1) != 0) plan.Add((k, j));
        if (plan.Count == 0) return Task.FromResult(new FsApiResult<string>(FsApiStatus.BadArgument, null));
        _simAlignStart = null;
        if (SimBusyForMueller) return Task.FromResult(new FsApiResult<string>(FsApiStatus.Busy, null));
        _simMuPlan = plan;
        _simMuReflection = reflection;
        _simMuSeconds = secondsPerPosition;
        _simMuData = null;
        _simMuState = FsMuellerState.Running;
        _simMuStart = DateTime.UtcNow;
        _simPlateHeld = true;
        return Task.FromResult(new FsApiResult<string>(FsApiStatus.Ok, null));
    }

    public Task<FsMuellerStatus?> GetMuellerAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsMuellerStatus?>(null);
        Advance();
        int count = SimMuCount;
        int done = _simMuStart is { } start ? SimMuDone(start) : _simMuState == FsMuellerState.Done ? count : 0;
        return Task.FromResult<FsMuellerStatus?>(new FsMuellerStatus(_simMuState, done, count, "",
            _simMuState == FsMuellerState.Done ? _simMuData : null));
    }

    /// <summary>The instrument's view of the sample: per position, the incident state of a slightly imperfect polarizer
    /// (a calibrated azimuth near nominal, a small circular part) and the detected state M·S plus noise.</summary>
    private FsMuellerRaw SimulateMueller()
    {
        // The simulator's LEDs, as its single measurements and its wavelength calibration (cmd 42) have them.
        var wvl = Analysis.AnalysisSession.SimulatedLedLineshapes.Select(l => l.P).ToArray();
        var positions = new List<FsMuellerPosition>(SimMuPositions);
        double noise = 0.0005 / Math.Sqrt(Math.Max(_simMuSeconds, 0.01));
        for (int j = 0; j < SimMuPositions; j++)
        {
            double nominal = -112.5 + 22.5 * j;
            double th = 2 * (nominal + 0.3 * Math.Sin(j)) * Math.PI / 180;   // the calibrated azimuth, near nominal
            var inc = new double[wvl.Length][];
            var det = new double[wvl.Length][];
            for (int m = 0; m < wvl.Length; m++)
            {
                double[] s = { 1, Math.Cos(th), Math.Sin(th), 0.004 * Math.Sin(th) };
                var M = _simMuSample is { } sample && m < sample.Length ? sample[m] : null;
                double scale = 0.8 * SimLedShape[m];
                var x = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    double v = 0;
                    for (int k = 0; k < 4; k++) v += (M is null ? (i == k ? 1 : 0) : M[i, k]) * s[k];
                    x[i] = scale * v + noise * NormalSample();
                }
                inc[m] = s;
                det[m] = x;
            }
            positions.Add(new FsMuellerPosition(nominal, 0.004 * Math.Sin(th), 0.003 * Math.Cos(th), 4.0, false, inc, det));
        }
        return new FsMuellerRaw(wvl, 25.0 + 0.05 * _rng.NextDouble(), _simMuSeconds, positions)
        {
            MmCalibrated = true, Calibration = "Simulated instrument (its source has the same brightness at every polarizer position)",
            AngleOfIncidence = 65.0,   // the simulated sample's angle (SingleMeasurementViewModel.SimulatedMuellerSample)
        };
    }

    public Task<FsMuellerCalibration?> GetMuellerCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsMuellerCalibration?>(null);
        Advance();
        // As the firmware: not known while a calibration or a Mueller run is under way (the plate's table is sent regardless).
        bool known = _simCalStart is null && !SimStCalRunning && !SimWpCalRunning && _simMuStart is null;
        var leds = known ? FilmSenseStudio.Data.FsLedDefaults.Fs8Table.Select(_ => new FsMuellerCalibrationLed(
            Enumerable.Repeat(1.0, SimMuPositions).ToArray(), 0, 0, 0, new[] { 0.89, 0.89, 0.89, 0.89, 1.0 }, new double[5])).ToList()
            : new List<FsMuellerCalibrationLed>();
        var cal = known ? new FsMuellerCalibration(true, "Simulated MM calibration", leds)
            : new FsMuellerCalibration(false, "The MM calibration is re-established when the calibration or Mueller run under way ends.", leds);
        if (_simWaveplate && SimPlateValid)
        {
            int nl = SimLedShape.Length;
            var c = new double[nl][][];
            for (int m = 0; m < nl; m++)
            {
                c[m] = new double[SimPlateK][];
                for (int k = 0; k < SimPlateK; k++)
                    c[m][k] = Enumerable.Range(0, SimMuPositions).Select(j => SimPlateBrightness(m, k, j)).ToArray();
            }
            cal = cal with { Waveplate = new FsWaveplateBrightness(SimPlateK, SimMuPositions, c) };
        }
        return Task.FromResult<FsMuellerCalibration?>(cal);
    }

    // ---- Simulated source waveplate rotator (InstrumentSettings.SimulateSourceWaveplate, read at connect) ----
    // fs50's AutoComp plate: retardance δ(λ) = A/λ·(1 + B/λ²), −84.6° at 369 nm and −30.3° at 950 nm, a small axis dispersion
    // and diattenuation, no rotary power. The plate calibration (cmd 155 mode 1) "acquires" 8 orientations 3 motor units
    // (21.6°) apart from where the plate is (−62.1° at count 0, the rotator's origin; counts are never reset, as on the
    // instrument) × the 8 polarizer positions and reports the plate as fitted: its true values plus a little
    // calibration error. A plate run (cmd 170 flags bit 0) measures with the calibrated states (the instrument's model of the
    // plate) while the detected states come from the true plate, so the calibration error shows as it would. As firmware 9.16
    // (the plate-mode model, cmd 100 bit 6): plate procedures end at the park (the orientation nearest +45°), System
    // Calibration is made with the plate (saved apart from the normal one), cmd 173 and 151 carry their plate-mode tails, and
    // a reflection plate run (flags bit 1) is turned into the sample's frame by that System Calibration.

    private bool _simWaveplate;            // this connection's instrument has the rotator (cmd 100 bit 5)
    private bool _simPlateHeld;
    private int _simPlateCount;            // motor units from the rotator's origin
    // The plate calibration in use (the firmware's wpCal: a failed one only when there was no passed one) and the last one
    // fitted (wpLast, cmd 157's tail; cleared when the next starts).
    private FsWaveplateCalibration? _simPlateResult, _simWpLast;
    private int _simWpStartUnits;          // where the plate calibration under way (or last run) started
    private bool SimPlateValid => _simPlateResult is { Passed: true };   // the firmware's WPCalValid (the position is always known)
    private double[] _simPlateRetCal = Array.Empty<double>(), _simPlateAxisCal = Array.Empty<double>(), _simPlateDiaCal = Array.Empty<double>();
    private double[] _simPlateAzCal = Array.Empty<double>();
    private int _simLastStMode;            // the last straight-through calibration started: 0 standard, 1 the plate's
    private FsSystemCalState _simWpState = FsSystemCalState.None;
    private DateTime _simWpStart;
    private double _simWpSeconds;
    private const int SimPlateK = 8, SimPlateUnitsApart = 3;
    private const double SimPlateAzimuth0 = -62.1, SimPlateUnitDeg = 7.2;
    private bool SimWpCalRunning => _simWpState == FsSystemCalState.Running;

    /// <summary>fs50's plate retardance (deg) at <paramref name="nm"/>: −84.6° at 369 nm, −30.3° at 950 nm.</summary>
    internal static double SimPlateRetardance(double nm) => -28352.4 / nm * (1 + 13770 / (nm * nm));

    private static double SimPlateAxisOffset(int m) => 0.15 * Math.Sin(0.9 * m + 0.4);           // deg, per LED
    private static double SimPlateDiattenuation(int m) => 1.5e-4 * Math.Cos(0.7 * m);
    private static double SimPlateAzimuthAt(int units) => SimPlateAzimuth0 + SimPlateUnitDeg * units;   // the true plate's axis
    private static double SimPlateBrightness(int m, int k, int j) => 1 + 0.01 * Math.Sin(1.3 * m + 0.7 * k + 0.45 * j);

    /// <summary>The source polarizer's state at calibration position j (as the polarizer-only run has it).</summary>
    private static double[] SimPolarizerState(int j)
    {
        double nominal = -112.5 + 22.5 * j;
        double th = 2 * (nominal + 0.3 * Math.Sin(j)) * Math.PI / 180;
        return new[] { 1, Math.Cos(th), Math.Sin(th), 0.004 * Math.Sin(th) };
    }

    private static double[] Apply(double[,] m, double[] v)
    {
        var r = new double[4];
        for (int i = 0; i < 4; i++)
            for (int k = 0; k < 4; k++) r[i] += m[i, k] * v[k];
        return r;
    }

    /// <summary>The state at the sample for LED m, plate orientation k, polarizer position j: the true plate's, or with
    /// <paramref name="calibrated"/> the plate calibration's (as the instrument computes the incident states).</summary>
    private double[] SimPlateState(int m, int k, int j, double nm, bool calibrated)
    {
        double ret = calibrated ? _simPlateRetCal[m] : SimPlateRetardance(nm);
        double axis = calibrated ? _simPlateAzCal[k] + _simPlateAxisCal[m]
            : SimPlateAzimuthAt(_simPlateResult!.Orientations[k].Units) + SimPlateAxisOffset(m);
        double dia = calibrated ? _simPlateDiaCal[m] : SimPlateDiattenuation(m);
        var plate = Data.PolarizerMuellerModel.Matrix(axis, dia, ret);
        var s = Apply(plate, SimPolarizerState(j));
        double c = SimPlateBrightness(m, k, j);
        for (int i = 0; i < 4; i++) s[i] *= c;
        return s;
    }

    public Task<FsApiResult<string>> StartWaveplateCalibrationAsync(double secondsPerPosition = 0, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected || !_simWaveplate) return Task.FromResult(new FsApiResult<string>(FsApiStatus.NotAvailable, null));
        Advance();
        _simAlignStart = null;
        if (SimBusy) return Task.FromResult(new FsApiResult<string>(FsApiStatus.Busy, null));
        _simLastStMode = 1;
        _simWpSeconds = secondsPerPosition > 0 && secondsPerPosition <= 60 ? secondsPerPosition : 0.2;
        _simWpStart = DateTime.UtcNow;
        _simWpStartUnits = _simPlateCount;        // the orientations start where the plate is (firmware: u0 = WPcount)
        _simWpLast = null;                        // cmd 157's tail is empty until this one is fitted (cancelled: it stays empty)
        _simWpState = FsSystemCalState.Running;   // the calibration in use stays until this one finishes (cancelled: it stays)
        _simPlateHeld = true;
        return Task.FromResult(new FsApiResult<string>(FsApiStatus.Ok, null));
    }

    /// <summary>The simulated plate calibration's cmd 157 reply: 8 × 8 acquisitions (the time each + 0.05 s), then 3 s of
    /// fitting; the standard part as the firmware fills it for the plate's mode, and the source waveplate tail.</summary>
    private FsStraightThroughCalStatus SimWaveplateCalStatus()
    {
        const int np = 8;
        int steps = np * SimPlateK, step = steps;
        string stepText = "";
        if (SimWpCalRunning)
        {
            double t = (DateTime.UtcNow - _simWpStart).TotalSeconds, per = _simWpSeconds + 0.05;
            if (t < steps * per)
            {
                step = Math.Min(steps - 1, (int)(t / per));
                stepText = $"Source waveplate calibration: orientation {step / np + 1} of {SimPlateK}, position {step % np + 1} of {np}";
                _simPlateCount = _simWpStartUnits + SimPlateUnitsApart * (step / np);
            }
            else if (t < steps * per + 3) stepText = "Fitting the source waveplate calibration";
            else FinishSimPlateCalibration();
        }
        // As the firmware: the tail is the last calibration fitted this session (a failed one too), empty while one runs and
        // after a cancelled one.
        var r = SimWpCalRunning ? null : _simWpLast;
        bool done = r is not null;
        string result = done
            ? $"WP Cal. RMSE.={r!.FitDiff:0.0000}<br/>" + (r.Passed
                ? "<font color=\"green\">Source waveplate calibration is SUCCESSFUL!</font>"
                : "<font color=\"red\">Source waveplate calibration FAILED: RMSE over the tolerance</font>"
                  + (ReferenceEquals(r, _simPlateResult) ? "" : "; the previous waveplate calibration is still in use"))
            : _simWpState == FsSystemCalState.Cancelled ? "Source waveplate calibration cancelled" : "";
        var perWvl = done ? Enumerable.Range(0, 8).Select(m => (float)(r!.FitDiff * (0.7 + 0.08 * m))).ToArray() : new float[8];
        var tail = r ?? new FsWaveplateCalibration(1, 0, 0, 0, 0, false, Array.Empty<FsWaveplateCalibrationLed>(),
            Array.Empty<FsWaveplateOrientation>(), 0, 0, 0);
        return new FsStraightThroughCalStatus(_simWpState, SimWpCalRunning ? step : steps, np, false, SimWpCalRunning ? stepText : "",
            result, done ? r!.FitDiff : null, 0, done ? 0.0011f : 0, done ? -0.0007f : 0, 0.0004f, perWvl)
        {
            Waveplate = tail with { Mode = 1, Step = SimWpCalRunning ? step : steps, Steps = steps },
        };
    }

    /// <summary>The plate "fitted": its true values plus calibration errors of a few thousandths of a degree (as the design
    /// check expects from a no-air plate fit), the best orientation pair from those states, a Fit Diff near fs50's.</summary>
    private void FinishSimPlateCalibration()
    {
        var wvl = Analysis.AnalysisSession.SimulatedLedLineshapes.Select(l => l.P).ToArray();
        int nl = wvl.Length;
        var kept = (_simPlateRetCal, _simPlateAxisCal, _simPlateDiaCal, _simPlateAzCal);   // the calibration in use
        var units = Enumerable.Range(0, SimPlateK).Select(k => _simWpStartUnits + SimPlateUnitsApart * k).ToArray();
        _simPlateRetCal = Enumerable.Range(0, nl).Select(m => SimPlateRetardance(wvl[m]) + 0.004 * NormalSample()).ToArray();
        _simPlateAxisCal = Enumerable.Range(0, nl).Select(m => SimPlateAxisOffset(m) + 0.003 * NormalSample()).ToArray();
        _simPlateDiaCal = Enumerable.Range(0, nl).Select(m => SimPlateDiattenuation(m) + 2e-5 * NormalSample()).ToArray();
        _simPlateAzCal = units.Select(u => SimPlateAzimuthAt(u) + 0.002 * NormalSample()).ToArray();

        // The default pair: the smallest worst-LED condition number of the 4 × 2 design (j = 1, 3, 5, 7) with these states.
        int bestA = 0, bestB = 1;
        double bestCond = double.PositiveInfinity;
        for (int a = 0; a < SimPlateK; a++)
            for (int b = a + 1; b < SimPlateK; b++)
            {
                double worst = 0;
                for (int m = 0; m < nl; m++)
                {
                    var positions = new List<FsMuellerPosition>();
                    foreach (int k in new[] { a, b })
                        foreach (int j in new[] { 1, 3, 5, 7 })
                        {
                            var s = SimPlateState(m, k, j, wvl[m], calibrated: true);
                            positions.Add(new FsMuellerPosition(0, 0, 0, 1, false, new[] { s }, new[] { s }));
                        }
                    worst = Math.Max(worst, Data.MuellerData.IncidentCondition(new FsMuellerRaw(new[] { wvl[m] }, 25, 1, positions), 0));
                }
                if (worst < bestCond) { bestCond = worst; bestA = a; bestB = b; }
            }

        // A Fit Diff near fs50's, about one in ten over the tolerance (0.0004), so a failed calibration can be seen too.
        float fitDiff = (float)(0.00021 + 0.00021 * _rng.NextDouble());
        var leds = Enumerable.Range(0, nl).Select(m => new FsWaveplateCalibrationLed((float)_simPlateRetCal[m], (float)_simPlateAxisCal[m],
            (float)_simPlateDiaCal[m], 0)).ToList();
        var orientations = Enumerable.Range(0, SimPlateK).Select(k => new FsWaveplateOrientation(units[k], (float)_simPlateAzCal[k])).ToList();
        var fitted = new FsWaveplateCalibration(1, 8 * SimPlateK, 8 * SimPlateK, SimPlateK, fitDiff, fitDiff <= 0.0004f, leds, orientations,
            bestA, bestB, (float)bestCond);
        _simWpLast = fitted;
        // As the firmware's FitWPCal: a failed fit doesn't replace a passed calibration (it is loaded only when there is none).
        if (fitted.Passed || !SimPlateValid) _simPlateResult = fitted;
        else (_simPlateRetCal, _simPlateAxisCal, _simPlateDiaCal, _simPlateAzCal) = kept;
        _simWpState = fitted.Passed ? FsSystemCalState.Succeeded : FsSystemCalState.Failed;
        // At the park of the calibration in use when that one passed (9.16), else back where this one started.
        _simPlateCount = SimPlateValid ? SimParkUnits() : _simWpStartUnits;
        _simPlateHeld = false;
    }

    /// <summary>Where the plate parks for ordinary measurements (firmware 9.16): the calibrated orientation whose fast axis (the
    /// LEDs' mean) is nearest +45° (mod 180°), and that axis; null without a plate calibration.</summary>
    private (int K, double AxisDeg)? SimPark()
    {
        if (_simPlateResult is not { Orientations.Count: > 0 } r) return null;
        double mean = r.Leds.Count > 0 ? r.Leds.Average(l => (double)l.AxisDeg) : 0;
        (int K, double AxisDeg)? best = null;
        for (int k = 0; k < r.Orientations.Count; k++)
        {
            double axis = Wrap90(r.Orientations[k].AzimuthDeg + mean);
            if (best is not { } b || Math.Abs(Wrap90(axis - 45)) < Math.Abs(Wrap90(b.AxisDeg - 45))) best = (k, axis);
        }
        return best;
    }

    /// <summary>The park's motor count (units); 0, the start, without a plate calibration.</summary>
    private int SimParkUnits() => SimPark() is { } p ? _simPlateResult!.Orientations[p.K].Units : 0;

    /// <summary>An axis angle into −90°…+90°.</summary>
    private static double Wrap90(double deg) => deg - 180 * Math.Round(deg / 180);

    public Task<FsWaveplateState?> GetWaveplateAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? SimWaveplateState() : null);

    private FsWaveplateState SimWaveplateState()
    {
        var none = new FsWaveplatePlateMode(null, double.NaN, false, false, "");
        if (!_simWaveplate)
            return new FsWaveplateState(false, false, false, false, 0, Array.Empty<int>(), "No source waveplate rotator.") { PlateMode = none };
        Advance();
        // Calibrated: a passed calibration; its orientations are reported for a loaded failed one too (as the firmware).
        bool calibrated = SimPlateValid;
        var units = _simPlateResult is { } loaded ? loaded.Orientations.Select(o => o.Units).ToArray() : Array.Empty<int>();
        string message = SimWpCalRunning ? "Calibrating." : calibrated ? "Calibrated (simulated plate)."
            : _simPlateResult is not null ? "The last calibration did not pass: calibrate it again."
            : "Not calibrated: run the straight-through calibration.";
        // cmd 173's plate-mode tail (firmware 9.16): the park, the measurement model, the System Calibration made with the plate.
        var park = SimPark();
        string sysText = SimPlateSysCalLoaded
            ? $"System Calibration with the source waveplate of {_simPlateSysCal!.Time:yyyy-MM-dd HH:mm}, RMSE {_simPlateSysCal.FitDiff * 1000:0.00} (×1000), simulated"
            : _simPlateSysCal is not null ? "The last System Calibration with the source waveplate was made on an earlier waveplate calibration: run it again."
            : "No System Calibration with the source waveplate yet.";
        return new FsWaveplateState(true, true, _simPlateHeld || SimWpCalRunning || _simMuStart is not null, calibrated, _simPlateCount, units, message)
        {
            PlateMode = new FsWaveplatePlateMode(park?.K, park?.AxisDeg ?? double.NaN, calibrated, SimPlateSysCalLoaded, sysText),
        };
    }

    public async Task<FsApiResult<FsWaveplateState>> WaveplateControlAsync(FsWaveplateOp op, int units = 0, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        Advance();
        // As firmware 9.16: no rotator, or back to the start without a loaded calibration, is refused; the alignment loop
        // stops, then anything else busy refuses.
        if (!_simWaveplate || (op == FsWaveplateOp.ReturnToStart && _simPlateResult is null))
            return new(FsApiStatus.NotSupported, SimWaveplateState());
        _simAlignStart = null;
        if (SimBusyExceptAlign) return new(FsApiStatus.Busy, SimWaveplateState());
        switch (op)
        {
            case FsWaveplateOp.ReturnToStart:
                int start = _simPlateResult!.Orientations[0].Units;   // the calibration's start
                await Task.Delay(Math.Min(1500, 100 + 20 * Math.Abs(_simPlateCount - start)), ct);
                _simPlateCount = start;
                _simPlateHeld = false;
                break;
            case FsWaveplateOp.Release: _simPlateHeld = false; break;
            case FsWaveplateOp.Hold: _simPlateHeld = true; break;
            case FsWaveplateOp.MoveBy:
                if (Math.Abs(units) > 50) return new(FsApiStatus.BadArgument, SimWaveplateState());
                await Task.Delay(Math.Min(1500, 100 + 20 * Math.Abs(units)), ct);
                _simPlateCount += units;
                _simPlateHeld = true;
                break;
            default: return new(FsApiStatus.BadArgument, SimWaveplateState());
        }
        return new(FsApiStatus.Ok, SimWaveplateState());
    }

    /// <summary>A plate run: at each (orientation, polarizer position) of <paramref name="plan"/>, the calibrated incident state
    /// and the detected M·S of the true plate's state, plus noise. In the reflection frame (cmd 170 flags bit 1) the run is in
    /// reflection: the sample sees the plate's state turned by the source arm, the detector the sample's light turned by the
    /// detector arm, and the reported states are turned back with the System Calibration made with the source waveplate.</summary>
    private FsMuellerRaw SimulatePlateMueller(List<(int K, int J)> plan)
    {
        var wvl = Analysis.AnalysisSession.SimulatedLedLineshapes.Select(l => l.P).ToArray();
        var positions = new List<FsMuellerPosition>(plan.Count);
        double noise = 0.0005 / Math.Sqrt(Math.Max(_simMuSeconds, 0.01));
        var frame = _simMuReflection ? _simPlateSysCal : null;
        foreach (var (k, j) in plan)
        {
            var inc = new double[wvl.Length][];
            var det = new double[wvl.Length][];
            for (int m = 0; m < wvl.Length; m++)
            {
                var M = _simMuSample is { } sample && m < sample.Length ? sample[m] : null;
                var truth = SimPlateState(m, k, j, wvl[m], calibrated: false);
                if (frame is not null) truth = Rotate(truth, SimSourceRotDeg);
                double scale = 0.8 * SimLedShape[m];
                var x = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    double v = 0;
                    for (int q = 0; q < 4; q++) v += (M is null ? (i == q ? 1 : 0) : M[i, q]) * truth[q];
                    x[i] = scale * v + noise * NormalSample();
                }
                var s = SimPlateState(m, k, j, wvl[m], calibrated: true);
                if (frame is not null)
                {
                    x = Rotate(Rotate(x, -SimDetectorRotDeg), frame.DetRotDeg[m]);   // the detector arm's frame, turned back
                    s = Rotate(s, frame.SrcRotDeg);                                         // into the sample's frame
                }
                inc[m] = s;
                det[m] = x;
            }
            double nominal = -112.5 + 22.5 * j, th = 2 * nominal * Math.PI / 180;
            double azimuth = _simPlateAzCal[k] + _simPlateAxisCal.Average();
            positions.Add(new FsMuellerPosition(nominal, 0.004 * Math.Sin(th), 0.003 * Math.Cos(th), 4.0, false, inc, det)
            {
                PlateIndex = k, PolarizerIndex = j, PlateUnits = _simPlateResult!.Orientations[k].Units, PlateAzimuthDeg = azimuth,
            });
        }
        return new FsMuellerRaw(wvl, 25.0 + 0.05 * _rng.NextDouble(), _simMuSeconds, positions)
        {
            MmCalibrated = true,
            Calibration = frame is not null ? "Source waveplate calibration, in the frame of the System Calibration made with it (simulated)"
                : "Source waveplate calibration (simulated)",
            AngleOfIncidence = 65.0,
            PlateRun = true, PlateOrientations = SimPlateK, PlateCalibration = "Simulated source waveplate calibration",
            PlateCalibrationTemperature = 25.0, ReflectionFrame = frame is not null,
        };
    }

    private double NormalSample()
    {
        double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    /// <summary>Configures the next simulated measurement for QC pad workflow.</summary>
    public void ConfigureSimulatedPad(string padName, QcPadSpec? spec)
    {
        if (spec is null) return;
        _currentThickness = spec.ThicknessNm;
        _currentFitDiff = spec.FitDiff;
        _alignX = 0.002;
        _alignY = 0.001;
        _aveInt = 23.0;
        AppLog.Info($"Simulation: configured pad '{padName}' thickness={_currentThickness:F2} nm.");
    }

    // ---- Internals -------------------------------------------------------

    private void OnDynamicTick(object? run) => EmitDynamicPoint((int)run!);

    /// <param name="tickRun">The run whose timer ticked; null for a trigger.</param>
    private void EmitDynamicPoint(int? tickRun)
    {
        IReadOnlyList<FsParameter> parms;
        int index;
        lock (_gate)
        {
            // Checked under the lock: a tick or trigger racing Stop, or a tick of an earlier run's timer, emits nothing.
            if (!_dynamicRunning || tickRun is int run && (run != _dynamicRun || _dynamicPaused)) return;
            var script = _dynamicScript;
            if (script != null)
            {
                // Model-driven dynamic simulation: replay the precomputed per-wavelength frames in order.
                // Once the sweep is exhausted, stop emitting new points (the series holds; the user presses
                // Stop) rather than fabricating extra data.
                if (script.Count == 0 || _dynamicIndex >= script.Count) return;
                index = _dynamicIndex++;
                parms = script[index];
            }
            else
            {
                // Built-in film growth (alignment + model-free simulation).
                _dynamicThickness += 2.0 + (_rng.NextDouble() - 0.5) * 0.5;
                _dynamicThicknesses.Add(_dynamicThickness);
                // Drift the alignment signal so live-align visualization moves in simulation.
                _alignX = Math.Clamp(_alignX + (_rng.NextDouble() - 0.5) * 0.05, -1.0, 1.0);
                _alignY = Math.Clamp(_alignY + (_rng.NextDouble() - 0.5) * 0.05, -1.0, 1.0);
                _aveInt = Math.Clamp(_aveInt + (_rng.NextDouble() - 0.5) * 0.5, 1.0, 40.0);
                index = _dynamicIndex++;
                parms = BuildParameters(_dynamicThickness);
            }
        }

        ParametersReceived?.Invoke(this, parms);
        DynamicPointReceived?.Invoke(this, new FsDynamicPoint(index, parms));
    }

    private double NextThickness(double current)
        => Math.Max(1.0, current + (_rng.NextDouble() - 0.5) * 0.4);

    private IReadOnlyList<FsParameter> BuildParameters(double thicknessNm) => new[]
    {
        new FsParameter("Thick(nm).1", (float)thicknessNm),
        new FsParameter("Thickness#1", (float)thicknessNm),
        new FsParameter("Fit_Diff", (float)(_currentFitDiff + (_rng.NextDouble() - 0.5) * 0.0002)),
        new FsParameter("AlignX", (float)_alignX),
        new FsParameter("AlignY", (float)_alignY),
        new FsParameter("AveInt", (float)_aveInt),
    };

    private void StopDynamicTimer()
    {
        lock (_gate)
        {
            _dynamicRunning = false;
            _dynamicPaused = false;
            _fastMode = false; // Fast Mode auto-clears when dynamic measurements stop.
            _dynamicScript = null; // the model-driven script is per-run; the next run re-supplies it.
            _dynamicTimer?.Dispose();
            _dynamicTimer = null;
        }
    }

    private void SetState(FsConnectionState state)
    {
        if (_state == state) return;
        _state = state;
        ConnectionStateChanged?.Invoke(this, state);
    }
}
