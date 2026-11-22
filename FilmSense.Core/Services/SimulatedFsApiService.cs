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
        SetState(FsConnectionState.Connected);
        return true;
    }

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
        // The simulator has no physical analyzer; just acknowledge and run a fast tick rate.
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
        await Task.Delay(Math.Min(2000, (int)(_acqSeconds * 250)), ct);
        _currentThickness = NextThickness(_currentThickness);
        ParametersReceived?.Invoke(this, BuildParameters(_currentThickness));
        return true;
    }

    public Task<bool> SingleMeasurementStartAsync(CancellationToken ct = default)
    {
        _ = SingleMeasurementAsync(CancellationToken.None);
        return Task.FromResult(true);
    }

    public Task<bool> SingleMeasurementInProgressAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<bool> StartContinuousAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> StopContinuousAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<bool> StartDynamicAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            _dynamicRunning = true;
            _dynamicPaused = false;
            _dynamicIndex = 0;
            _dynamicThickness = 5.0;
            _dynamicThicknesses.Clear();
            int periodMs = _fastMode ? 60 : Math.Max(200, (int)(_acqSeconds * 400));
            _dynamicTimer = new Timer(OnDynamicTick, null, periodMs, periodMs);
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
    public Task<bool> TriggerDynamicAsync(CancellationToken ct = default) { EmitDynamicPoint(); return Task.FromResult(true); }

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

    // ---- FS-API v2: a simulated instrument with a polarizer motor, an R-theta mapping stage and a Y-only angle detector ----

    private static readonly FsApiInfo SimApiInfo =
        new(1, "4.00 (sim)", "260507", Capabilities: 1 | 2 | 4 | 8 | 16, MaxPayload: 99995, Gen2: 4, LedCount: 8,
            CalPolarizerPositions: 8,
            Commands: new[] { 100, 101, 102, 103, 104, 105, 130, 131, 132, 133, 135, 136, 137, 138, 139, 140, 141, 142, 143, 150, 151,
                155, 156, 157, 160, 161, 162, 163, 164 });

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

    private bool StageBusy => _dynamicRunning || _simCalStart is not null || SimStCalRunning;

    public Task<FsStageState?> GetStageAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? SimStage() : null);

    public async Task<FsApiResult<FsStageState>> StageMoveToAsync(float x, float y, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!float.IsFinite(x) || !float.IsFinite(y) || Math.Sqrt(x * x + y * y) > SimStageRMax) return new(FsApiStatus.BadArgument, null);
        _simAlignStart = null;
        if (StageBusy) return new(FsApiStatus.Busy, null);
        if (!_stageHomed) { await Task.Delay(1500, ct); _stageHomed = true; }
        double d = Math.Sqrt((x - _stageX) * (x - _stageX) + (y - _stageY) * (y - _stageY));
        await Task.Delay((int)Math.Min(4000, 150 + 12 * d), ct);
        _stageX = x;
        _stageY = y;
        return new(FsApiStatus.Ok, SimStage());
    }

    public async Task<FsApiResult<FsStageState>> StageMoveZAsync(float z, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!float.IsFinite(z) || z < 0 || z > 10) return new(FsApiStatus.BadArgument, null);
        if (StageBusy) return new(FsApiStatus.Busy, null);
        await Task.Delay((int)Math.Min(2000, 100 + 300 * Math.Abs(z - _stageZ)), ct);
        _stageZ = z;
        return new(FsApiStatus.Ok, SimStage());
    }

    public async Task<FsApiResult<FsStageState>> StageHomeAsync(FsStageHome what, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (StageBusy) return new(FsApiStatus.Busy, null);
        _simAlignStart = null;
        await Task.Delay(what == FsStageHome.HomeZ ? 800 : 2000, ct);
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
        if (StageBusy) return new(FsApiStatus.Busy, null);
        _simAlignStart = null;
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
        return new(FsApiStatus.Ok, new FsStageAlignResult(0, (float)_alignY, (float)_aveInt, SimStage(), searched));
    }

    private int _zoneAverage = 2;   // the FS-1 default: single and dynamic

    public Task<int?> ZoneAverageAsync(int? set = null, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected || set is > 2 or < 0) return Task.FromResult<int?>(null);
        if (set is int m) _zoneAverage = m;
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

    public FsApiInfo? Api2Info => _state == FsConnectionState.Connected ? SimApiInfo : null;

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
        var flags = _dynamicRunning ? FsStateFlags.DynamicAcquiring | FsStateFlags.Busy : FsStateFlags.None;
        if (_fastMode) flags |= FsStateFlags.FastMode;
        string model = SampleModels.FirstOrDefault(m => m.Index == _modelIndex)?.Name ?? "(none)";
        return Task.FromResult<FsInstrumentState?>(new FsInstrumentState(
            _dynamicRunning ? FsInstrumentMode.Dynamic : FsInstrumentMode.Single, flags,
            (float)(25 + 0.05 * _rng.NextDouble()), (float)_acqSeconds, SimPolarizer(), 0, model, ""));
    }

    public async Task<bool?> AbortAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return null;
        bool wasBusy = _dynamicRunning || _simAlignStart is not null || _simCalStart is not null || SimStCalRunning;
        if (_dynamicRunning) await StopDynamicAsync(ct);
        _simAlignStart = null;
        if (_simCalStart is not null)
        {
            _simCalStart = null;
            _simCalState = FsSystemCalState.Cancelled;
        }
        if (SimStCalRunning) _simStState = FsSystemCalState.Cancelled;
        return wasBusy;
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerHomeAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (_dynamicRunning) return new(FsApiStatus.Busy, null);
        await Task.Delay(800, ct);
        _polarizerAngle = 45;
        return new(FsApiStatus.Ok, SimPolarizer());
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerMoveToAsync(float angleDeg, CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        if (!(angleDeg >= -360 && angleDeg <= 360)) return new(FsApiStatus.BadArgument, null);
        if (_dynamicRunning) return new(FsApiStatus.Busy, null);
        double target = 45 + Math.Round((angleDeg - 45) / SimPolarizerStepDeg) * SimPolarizerStepDeg;
        await Task.Delay((int)Math.Min(1500, 200 + 6 * Math.Abs(target - _polarizerAngle)), ct);
        _polarizerAngle = target;
        return new(FsApiStatus.Ok, SimPolarizer());
    }

    public Task<FsPolarizerState?> GetPolarizerAsync(CancellationToken ct = default)
        => Task.FromResult(_state == FsConnectionState.Connected ? SimPolarizer() : null);

    // Simulated alignment: ~1 s polarizer home, then a reading every ~120 ms that starts off-center and
    // settles toward zero over several seconds (so the ±0.02 gate can be seen working).
    private DateTime? _simAlignStart;
    private double _simAlignX0, _simAlignY0;

    public Task<FsApiStatus> StartAlignAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult(FsApiStatus.NotAvailable);
        if (_dynamicRunning || _simCalStart is not null || SimStCalRunning) return Task.FromResult(FsApiStatus.Busy);
        if (_simAlignStart is null)
        {
            _simAlignStart = DateTime.UtcNow;
            _simAlignX0 = 0.06 + 0.08 * _rng.NextDouble();
            _simAlignY0 = -(0.04 + 0.06 * _rng.NextDouble());
            _polarizerAngle = 45;
        }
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
        // Each LED's intensity: a typical FS-8 spread (weak UV and IR) around the average, which leaves the UV LED out.
        var leds = SimLedShape.Select(f => (float)(_aveInt * f * (1 + (_rng.NextDouble() - 0.5) * 0.01))).ToArray();
        return Task.FromResult<FsAlignReading?>(new FsAlignReading(true, seq, (float)_alignX, (float)_alignY,
            (float)_aveInt, 0, frontY, (float)(25 + 0.05 * _rng.NextDouble()), 0, leds));
    }

    /// <summary>The simulated LEDs' intensities relative to the average (LEDs 2–8 average 1).</summary>
    private static readonly double[] SimLedShape = { 0.45, 0.95, 1.25, 1.10, 1.15, 1.00, 0.85, 0.70 };

    // Simulated System Calibration: polarizer home calibration, NP positions, fitting — on a timer.
    private DateTime? _simCalStart;
    private FsSystemCalState _simCalState = FsSystemCalState.None;

    public async Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return new(FsApiStatus.NotAvailable, null);
        _simAlignStart = null;
        if (_dynamicRunning || _simCalStart is not null || SimStCalRunning) return new(FsApiStatus.Busy, null);
        await Task.Delay(300, ct);   // the check measurement
        float x = (float)_alignX, y = (float)_alignY, intensity = (float)_aveInt;
        var (result, message) = Math.Abs(x) > 0.026 ? (2, "AlignX exceeds spec (&plusmn0.02), System Calibration Cancelled")
            : Math.Abs(y) > 0.026 ? (3, "AlignY exceeds spec (&plusmn0.02), System Calibration Cancelled")
            : (0, "");
        if (result == 0)
        {
            _simCalStart = DateTime.UtcNow;
            _simCalState = FsSystemCalState.Running;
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
        return Task.FromResult<FsSystemCalStatus?>(new FsSystemCalStatus(_simCalState, step, positions, stepText,
            done ? $"Sys. Cal. RMSE.={_simSysCalFitDiff:0.0000}, System Calibration is SUCCESSFUL!" : "",
            done ? $"Off-Samp. Cal. RMSE.={_simOffSampleFitDiff:0.0000}, SrcRot=-0.010, DetRot=-0.005<br/><font color=\"green\">Off-Sample Calibration is SUCCESSFUL!</font>" : "",
            done ? _simSysCalFitDiff : null, done ? _simOffSampleFitDiff : null));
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
        _simAlignStart = null;
        if (_dynamicRunning || _simCalStart is not null || SimStCalRunning) return Task.FromResult(FsApiStatus.Busy);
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
        if (!SimStCalRunning || !_simStWaiting) return Task.FromResult<bool?>(false);
        _simStWaiting = false;
        _simStPhaseStart = DateTime.UtcNow;
        return Task.FromResult<bool?>(true);
    }

    public Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken ct = default)
    {
        if (_state != FsConnectionState.Connected) return Task.FromResult<FsStraightThroughCalStatus?>(null);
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
        return Task.FromResult<FsStraightThroughCalStatus?>(new FsStraightThroughCalStatus(
            _simStState, step, positions, SimStCalRunning && _simStWaiting, SimStCalRunning ? stepText : "", result,
            done ? _simStFitDiff : null, 0,
            done ? (float)(0.002 * (_rng.NextDouble() - 0.5)) : 0, done ? (float)(0.002 * (_rng.NextDouble() - 0.5)) : 0,
            0.005f, perWvl));
    }

    /// <summary>
    /// Loads a model-driven dynamic stream the next dynamic run will replay (one frame per time point), or
    /// null to revert to the built-in film growth. Set just before Start Dynamic; auto-cleared on Stop.
    /// </summary>
    public void SetDynamicScript(IReadOnlyList<IReadOnlyList<FsParameter>>? frames)
    {
        lock (_gate) _dynamicScript = frames;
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

    private void OnDynamicTick(object? _)
    {
        if (_dynamicPaused || !_dynamicRunning) return;
        EmitDynamicPoint();
    }

    private void EmitDynamicPoint()
    {
        IReadOnlyList<FsParameter> parms;
        int index;
        lock (_gate)
        {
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
