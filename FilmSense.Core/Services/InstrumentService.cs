using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Services;

/// <summary>
/// Routes <see cref="IFsApiService"/> calls to either the real TCP/IP client
/// (<see cref="RealFsApiService"/>) or the <see cref="SimulatedFsApiService"/>, depending on
/// <see cref="UseSimulation"/>. Forwards all events from the active backend so consumers can bind
/// once and never care which backend is live. Switching backends disconnects the old one.
/// </summary>
public sealed class InstrumentService : IFsApiService
{
    private readonly RealFsApiService _real = new();
    private readonly SimulatedFsApiService _sim = new();

    private IFsApiService _active;
    private bool _useSimulation;
    private bool _requestedSimulation;   // the latest SetUseSimulationAsync request
    private readonly SemaphoreSlim _switchGate = new(1, 1);

    public InstrumentService()
    {
        // Honor the persisted choice from the start. Booting hard-wired to the simulator meant a
        // Factory-Setup-first launch silently talked to the sim until a measurement-page connect
        // reconciled the flag.
        _useSimulation = InstrumentSettings.Current.UseSimulation;
        _active = _useSimulation ? _sim : _real;
        Subscribe(_active);
    }

    /// <summary>True when routing to the software simulator (vs. the real TCP/IP client).</summary>
    public bool UseSimulation => _useSimulation;

    public FsConnectionState ConnectionState => _active.ConnectionState;

    public string? LastConnectError => _active.LastConnectError;

    public string Host => _active.Host;

    public event EventHandler<FsConnectionState>? ConnectionStateChanged;
    public event EventHandler<IReadOnlyList<FsParameter>>? ParametersReceived;
    public event EventHandler<FsDynamicPoint>? DynamicPointReceived;
    public event EventHandler? ControlStateChanged;
    public event EventHandler<string>? InstrumentRestarted;
    public event EventHandler? DataStreamEnded;

    /// <summary>The real instrument's connect handshake claims control (firmware 9.10). Set before connecting.</summary>
    public bool ClaimControl
    {
        get => _real.ClaimControl;
        set => _real.ClaimControl = value;
    }

    /// <summary>The name the instrument shows for this program while it holds control. Set before connecting.</summary>
    public string ClientName
    {
        get => _real.ClientName;
        set => _real.ClientName = value;
    }

    /// <summary>Switches the active backend, disconnecting the previous one. Safe to await. One switch at a time, and the
    /// latest request wins: one made while an earlier switch is disconnecting decides where it ends.</summary>
    public async Task SetUseSimulationAsync(bool useSimulation)
    {
        _requestedSimulation = useSimulation;
        await _switchGate.WaitAsync();
        try
        {
            if (_useSimulation == _requestedSimulation) return;

            await _active.DisconnectAsync();
            if (_useSimulation == _requestedSimulation) return;   // asked back meanwhile: it stays (disconnected)
            Unsubscribe(_active);

            _useSimulation = _requestedSimulation;
            _active = _useSimulation ? _sim : _real;
            Subscribe(_active);
            ConnectionStateChanged?.Invoke(this, _active.ConnectionState);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private void Subscribe(IFsApiService backend)
    {
        backend.ConnectionStateChanged += OnConnectionStateChanged;
        backend.ParametersReceived += OnParametersReceived;
        backend.DynamicPointReceived += OnDynamicPointReceived;
        backend.ControlStateChanged += OnControlStateChanged;
        backend.InstrumentRestarted += OnInstrumentRestarted;
        backend.DataStreamEnded += OnDataStreamEnded;
    }

    private void Unsubscribe(IFsApiService backend)
    {
        backend.ConnectionStateChanged -= OnConnectionStateChanged;
        backend.ParametersReceived -= OnParametersReceived;
        backend.DynamicPointReceived -= OnDynamicPointReceived;
        backend.ControlStateChanged -= OnControlStateChanged;
        backend.InstrumentRestarted -= OnInstrumentRestarted;
        backend.DataStreamEnded -= OnDataStreamEnded;
    }

    private void OnConnectionStateChanged(object? sender, FsConnectionState state)
    {
        // Breadcrumb for "who dropped the connection?" reports: every transition of the shared
        // app-wide connection lands in the log with the active backend.
        AppLog.Info($"Instrument connection → {state} (backend: {(_useSimulation ? "simulation" : "real")})");
        ConnectionStateChanged?.Invoke(this, state);
    }
    private void OnParametersReceived(object? sender, IReadOnlyList<FsParameter> p) => ParametersReceived?.Invoke(this, p);
    private void OnDynamicPointReceived(object? sender, FsDynamicPoint p) => DynamicPointReceived?.Invoke(this, p);
    private void OnControlStateChanged(object? sender, EventArgs e) => ControlStateChanged?.Invoke(this, e);
    private void OnInstrumentRestarted(object? sender, string detail) => InstrumentRestarted?.Invoke(this, detail);
    private void OnDataStreamEnded(object? sender, EventArgs e) => DataStreamEnded?.Invoke(this, e);

    public Task<bool> ConnectAsync(string host, int port = 4000, CancellationToken ct = default) => _active.ConnectAsync(host, port, ct);
    public Task DisconnectAsync() => _active.DisconnectAsync();
    public Task<bool> CommunicationCheckAsync(CancellationToken ct = default) => _active.CommunicationCheckAsync(ct);
    public Task<FsVersionInfo?> GetVersionAsync(CancellationToken ct = default) => _active.GetVersionAsync(ct);

    public Task<double?> GetNominalAoiAsync(CancellationToken ct = default) => _active.GetNominalAoiAsync(ct);
    public Task<Data.LedLineshape[]?> GetLedLineshapesAsync(CancellationToken ct = default) => _active.GetLedLineshapesAsync(ct);
    public Task<FsHardwareStatus?> GetHardwareStatusAsync(CancellationToken ct = default) => _active.GetHardwareStatusAsync(ct);
    public Task<bool> SetLockAsync(bool locked, CancellationToken ct = default) => _active.SetLockAsync(locked, ct);
    public Task<IReadOnlyList<FsModel>> GetModelsAsync(CancellationToken ct = default) => _active.GetModelsAsync(ct);
    public Task<bool> SetModelAsync(int modelIndex, CancellationToken ct = default) => _active.SetModelAsync(modelIndex, ct);
    public Task<bool> SetAcquisitionTimeAsync(float seconds, CancellationToken ct = default) => _active.SetAcquisitionTimeAsync(seconds, ct);
    public Task<bool> SetFastModeAsync(bool noDarkCorrection, int acqTimeIndex, int gainIndex, IReadOnlyList<int> wavelengthIndices, CancellationToken ct = default) => _active.SetFastModeAsync(noDarkCorrection, acqTimeIndex, gainIndex, wavelengthIndices, ct);
    public Task<FsSignalParms?> GetSignalParmsAsync(CancellationToken ct = default) => _active.GetSignalParmsAsync(ct);
    public Task<int> DrainCommandChannelAsync(int quietMs = 250, int maxWaitMs = 1000, CancellationToken ct = default) => _active.DrainCommandChannelAsync(quietMs, maxWaitMs, ct);
    public Task<bool> SetCalibrationLedAsync(int? ledIndex, bool dark = false, CancellationToken ct = default) => _active.SetCalibrationLedAsync(ledIndex, dark, ct);
    public Task<bool> SendLedLineshapesAsync(IReadOnlyList<Data.LedFitResult> fits, CancellationToken ct = default) => _active.SendLedLineshapesAsync(fits, ct);
    public string? LastCalError => _active.LastCalError;
    public Task<bool> SingleMeasurementAsync(CancellationToken ct = default) => _active.SingleMeasurementAsync(ct);
    public Task<bool> SingleMeasurementStartAsync(CancellationToken ct = default) => _active.SingleMeasurementStartAsync(ct);
    public Task<bool> SingleMeasurementInProgressAsync(CancellationToken ct = default) => _active.SingleMeasurementInProgressAsync(ct);
    public Task<bool> StartContinuousAsync(CancellationToken ct = default) => _active.StartContinuousAsync(ct);
    public Task<bool> StopContinuousAsync(CancellationToken ct = default) => _active.StopContinuousAsync(ct);
    public Task<bool> StartDynamicAsync(CancellationToken ct = default) => _active.StartDynamicAsync(ct);
    public Task<FsStopResult> StopDynamicAsync(CancellationToken ct = default) => _active.StopDynamicAsync(ct);
    public Task<bool> PauseDynamicAsync(CancellationToken ct = default) => _active.PauseDynamicAsync(ct);
    public Task<bool> ResumeDynamicAsync(CancellationToken ct = default) => _active.ResumeDynamicAsync(ct);
    public Task<bool> TriggerDynamicAsync(CancellationToken ct = default) => _active.TriggerDynamicAsync(ct);
    public Task<FsDynamicStatus?> GetDynamicStatusAsync(CancellationToken ct = default) => _active.GetDynamicStatusAsync(ct);
    public Task<IReadOnlyList<FsParameter>> GetDynamicParameterResultsAsync(int pointIndex, CancellationToken ct = default) => _active.GetDynamicParameterResultsAsync(pointIndex, ct);
    public Task<IReadOnlyList<FsParameter>> GetParmsAsync(CancellationToken ct = default) => _active.GetParmsAsync(ct);
    public Task<bool> SaveSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default) => _active.SaveSingleMeasurementAsync(folder, fileName, ct);
    public Task<bool> OpenSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default) => _active.OpenSingleMeasurementAsync(folder, fileName, ct);
    public Task<byte[]?> SaveSingleMeasurementExternalAsync(CancellationToken ct = default) => _active.SaveSingleMeasurementExternalAsync(ct);
    public Task<byte[]?> SaveDynamicMeasurementsExternalAsync(CancellationToken ct = default) => _active.SaveDynamicMeasurementsExternalAsync(ct);

    public Task<bool> StartAutoCalibrationAsync(float nominalThicknessNm, float nominalAngleDeg, CancellationToken ct = default)
        => _active.StartAutoCalibrationAsync(nominalThicknessNm, nominalAngleDeg, ct);

    public Task<int?> GetCalibrationStatusAsync(CancellationToken ct = default) => _active.GetCalibrationStatusAsync(ct);

    public Task<FsCalibrationResults?> GetCalibrationResultsAsync(CancellationToken ct = default) => _active.GetCalibrationResultsAsync(ct);

    public Task<bool> StartDataStreamAsync() => _active.StartDataStreamAsync();
    public Task StopDataStreamAsync() => _active.StopDataStreamAsync();

    // FS-API v2 (firmware 9.x and later)
    public FsApiInfo? Api2Info => _active.Api2Info;
    public Task<FsInstrumentState?> GetStateAsync(CancellationToken ct = default) => _active.GetStateAsync(ct);
    public Task<bool?> AbortAsync(CancellationToken ct = default) => _active.AbortAsync(ct);
    public Task<FsApiResult<FsPolarizerState>> PolarizerHomeAsync(CancellationToken ct = default) => _active.PolarizerHomeAsync(ct);
    public Task<FsApiResult<FsPolarizerState>> PolarizerMoveToAsync(float angleDeg, CancellationToken ct = default) => _active.PolarizerMoveToAsync(angleDeg, ct);
    public Task<FsPolarizerState?> GetPolarizerAsync(CancellationToken ct = default) => _active.GetPolarizerAsync(ct);
    public Task<FsApiStatus> StartAlignAsync(CancellationToken ct = default) => _active.StartAlignAsync(ct);
    public Task<FsApiStatus> StopAlignAsync(CancellationToken ct = default) => _active.StopAlignAsync(ct);
    public Task<FsAlignReading?> GetAlignAsync(CancellationToken ct = default) => _active.GetAlignAsync(ct);
    public Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(bool thermalOxideReference = false, CancellationToken ct = default) => _active.StartSystemCalibrationAsync(thermalOxideReference, ct);
    public Task<FsSystemCalStatus?> GetSystemCalibrationAsync(CancellationToken ct = default) => _active.GetSystemCalibrationAsync(ct);
    public Task<FsApiStatus> StartStraightThroughCalibrationAsync(CancellationToken ct = default) => _active.StartStraightThroughCalibrationAsync(ct);
    public Task<FsApiResult<string>> StartWaveplateCalibrationAsync(double secondsPerPosition = 0, CancellationToken ct = default) => _active.StartWaveplateCalibrationAsync(secondsPerPosition, ct);
    public Task<bool?> StraightThroughCalibrationNextAsync(CancellationToken ct = default) => _active.StraightThroughCalibrationNextAsync(ct);
    public Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken ct = default) => _active.GetStraightThroughCalibrationAsync(ct);
    public Task<FsApiStatus> StartMuellerAsync(double secondsPerPosition, CancellationToken ct = default) => _active.StartMuellerAsync(secondsPerPosition, ct);
    public Task<FsApiResult<string>> StartMuellerPlateRunAsync(double secondsPerPosition, int polarizerMask = 0, int orientationMask = 0,
        bool reflection = false, CancellationToken ct = default)
        => _active.StartMuellerPlateRunAsync(secondsPerPosition, polarizerMask, orientationMask, reflection, ct);
    public Task<FsMuellerStatus?> GetMuellerAsync(CancellationToken ct = default) => _active.GetMuellerAsync(ct);
    public Task<FsMuellerCalibration?> GetMuellerCalibrationAsync(CancellationToken ct = default) => _active.GetMuellerCalibrationAsync(ct);
    public Task<FsWaveplateState?> GetWaveplateAsync(CancellationToken ct = default) => _active.GetWaveplateAsync(ct);
    public Task<FsApiResult<FsWaveplateState>> WaveplateControlAsync(FsWaveplateOp op, int units = 0, CancellationToken ct = default) => _active.WaveplateControlAsync(op, units, ct);
    public Task<FsStageState?> GetStageAsync(CancellationToken ct = default) => _active.GetStageAsync(ct);
    public Task<FsApiResult<FsStageState>> GetStageResultAsync(CancellationToken ct = default) => _active.GetStageResultAsync(ct);
    public Task<FsApiResult<FsStageState>> StageMoveToAsync(float x, float y, CancellationToken ct = default) => _active.StageMoveToAsync(x, y, ct);
    public Task<FsApiResult<FsStageState>> StageMoveZAsync(float z, CancellationToken ct = default) => _active.StageMoveZAsync(z, ct);
    public Task<FsApiResult<FsStageState>> StageHomeAsync(FsStageHome what, CancellationToken ct = default) => _active.StageHomeAsync(what, ct);
    public Task<FsApiResult<FsStageAlignResult>> StageAutoAlignAsync(bool fromNominal, bool searchIfNoSignal = false, CancellationToken ct = default) => _active.StageAutoAlignAsync(fromNominal, searchIfNoSignal, ct);
    public Task<FsSignals?> GetLastSignalsAsync(CancellationToken ct = default) => _active.GetLastSignalsAsync(ct);
    public Task<FsApiStatus> UploadToInstrumentAsync(IReadOnlyList<(string Name, byte[] Data)> files, FsUploadMode mode,
        IProgress<double>? progress = null, CancellationToken ct = default) => _active.UploadToInstrumentAsync(files, mode, progress, ct);
    public Task<FsUploadState?> GetUploadStateAsync(CancellationToken ct = default) => _active.GetUploadStateAsync(ct);
    public Task<int?> ZoneAverageAsync(int? set = null, CancellationToken ct = default) => _active.ZoneAverageAsync(set, ct);
    public Task<bool> JogStageAsync(float dx, float dy, CancellationToken ct = default) => _active.JogStageAsync(dx, dy, ct);
    public Task<bool> SetScanPatternAsync(int index, CancellationToken ct = default) => _active.SetScanPatternAsync(index, ct);

    // Control claim (firmware 9.10)
    public FsControlState? ControlState => _active.ControlState;
    public bool HoldsControl => _active.HoldsControl;
    public bool ControlSupported => _active.ControlSupported;
    public bool ControlSettled => _active.ControlSettled;
    public DateTime? ControlResumableUntil => _active.ControlResumableUntil;
    public DateTime? ClaimRefusedUntil => _active.ClaimRefusedUntil;
    public int UserDisconnects => _active.UserDisconnects;
    public bool CarryRun
    {
        get => _active.CarryRun;
        set => _active.CarryRun = value;
    }
    public DateTime? DataStreamEndedUtc => _active.DataStreamEndedUtc;
    public Task<FsControlState?> GetControlStateAsync(CancellationToken ct = default) => _active.GetControlStateAsync(ct);
    public Task ReleaseControlAsync() => _active.ReleaseControlAsync();

    /// <summary>Simulation-only: configure the next measurement for a QC pad.</summary>
    public void ConfigureSimulatedPad(string padName, Setup.QcPadSpec? spec)
    {
        if (_active is SimulatedFsApiService sim)
            sim.ConfigureSimulatedPad(padName, spec);
    }

    /// <summary>Simulation-only: the data file the next single measurement returns (generated from the
    /// analysis model), or null for the built-in film response.</summary>
    public void ConfigureSimulatedSingle(string? fileText)
    {
        if (_active is SimulatedFsApiService sim)
            sim.SetNextSingle(fileText);
    }

    /// <summary>Simulation-only: the sample the next Mueller measurement sees (one 4×4 Mueller matrix per simulated
    /// LED), or null for air.</summary>
    public void ConfigureSimulatedMueller(double[][,]? perLed)
    {
        if (_active is SimulatedFsApiService sim)
            sim.SetNextMueller(perLed);
    }
    /// <summary>Simulation-only: load a model-driven dynamic stream the next dynamic run replays (per-point
    /// frames generated from the analysis model), or null to revert to the built-in film growth.</summary>
    public void ConfigureSimulatedDynamic(IReadOnlyList<IReadOnlyList<FsParameter>>? frames)
    {
        if (_active is SimulatedFsApiService sim)
            sim.SetDynamicScript(frames);
    }
}
