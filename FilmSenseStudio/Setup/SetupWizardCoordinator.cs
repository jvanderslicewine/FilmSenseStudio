using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;

namespace FilmSenseStudio.Setup;

/// <summary>Orchestrates instrument lock, connection checks, calibration, and measurements for the setup wizard.</summary>
public sealed class SetupWizardCoordinator
{
    private readonly IFsApiService _api;
    private readonly MeasurementCoordinator _coordinator;
    private readonly MeasurementViewModel _measurement;

    public SetupWizardCoordinator(MeasurementViewModel measurement, MeasurementCoordinator coordinator)
    {
        _measurement = measurement;
        _coordinator = coordinator;
        _api = measurement.Api;
    }

    public QcReport? LoadedQc { get; private set; }
    public FsHardwareStatus? LastHardwareStatus { get; private set; }
    public FsCalibrationResults? LastCalibrationResults { get; private set; }

    public Task EnterWizardAsync()
    {
        QcReportLoader.EnsureDefaultFolderExists();
        // NOTE: We deliberately do NOT lock the web UI (cmd 10) here. Locking puts the instrument
        // in a state where "Start Dynamic" (used by live alignment) causes it to drop the FS-API
        // connection. The dashboard never locks and live align works there, so the wizard mirrors it.
        return Task.CompletedTask;
    }

    public async Task ExitWizardAsync()
    {
        await _measurement.StopAlignmentIfActiveAsync();
    }

    /// <summary>
    /// Verifies (and optionally establishes) the instrument connection for the wizard's connect step.
    /// <paramref name="allowDial"/> = false verifies only — it never initiates a connection. The
    /// wizard's step-entry auto-run passes the user's auto-connect option here: on a fresh install
    /// the persisted address is the factory default (169.254.1.1), and silently dialing it raced
    /// against the technician's explicit Factory Setup connect to the real unit.
    /// </summary>
    public async Task<bool> VerifyConnectionAsync(bool allowDial = true)
    {
        if (!_measurement.IsConnected && allowDial)
            await _measurement.ConnectAutoAsync();
        if (!_measurement.IsConnected) return false;

        bool comm = await _api.CommunicationCheckAsync();
        if (!comm) return false;

        var version = await _api.GetVersionAsync();
        if (version is not null)
            _measurement.VersionText = $"FW {version.SoftwareVersion}  •  S/N {version.SerialNumber}";

        LastHardwareStatus = await _api.GetHardwareStatusAsync();
        LoadedQc = QcReportLoader.TryLoadForSerial(version?.SerialNumber ?? string.Empty)
                   ?? QcReportLoader.TryLoadBundledSample();
        return SetupValidationService.IsHardwareReady(LastHardwareStatus);
    }

    public async Task<bool> RunAutoCalibrationAsync(CancellationToken ct = default)
    {
        float thick = (float)(LoadedQc?.Calibration.NominalNativeOxThicknessNm ?? 1.5);
        float angle = (float)(LoadedQc?.Calibration.NominalAngleDeg ?? 65.0);

        await _measurement.StopAlignmentIfActiveAsync();
        if (!await _api.StartAutoCalibrationAsync(thick, angle, ct))
            return false;
        AppServices.Measurement.ForgetInstrumentGrid();   // a new calibration angle: Real Time measures its grid again

        for (int i = 0; i < 120; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
            int? status = await _api.GetCalibrationStatusAsync(ct);
            if (status is null) continue;
            if (status == -1) continue;

            if (SetupValidationService.IsCalibrationPass(status))
            {
                LastCalibrationResults = await _api.GetCalibrationResultsAsync(ct);
                return true;
            }

            return false;
        }

        return false;
    }

    public async Task<IReadOnlyList<FsParameter>> MeasureWithModelAsync(string modelName, CancellationToken ct = default)
    {
        await _measurement.StopAlignmentIfActiveAsync();

        if (_measurement.Models.Count == 0)
            await ReloadModelsAsync();

        var model = _measurement.Models.FirstOrDefault(m =>
            string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase))
            ?? _measurement.Models.FirstOrDefault(m => m.Name.Contains("SiO2", StringComparison.OrdinalIgnoreCase));

        if (AppServices.Instrument.UseSimulation)
        {
            var native = LoadedQc?.ReferenceSample.Pads.FirstOrDefault(p =>
                p.Name.Contains("Native", StringComparison.OrdinalIgnoreCase));
            if (native is not null)
                AppServices.Instrument.ConfigureSimulatedPad(native.Name, native);
        }

        var result = await _coordinator.AcquireSingleAsync(
            model?.Index,
            _measurement.AcquisitionTimeSeconds,
            ct);

        _measurement.UpdateAlignmentFromParameters(result.Parameters);
        return result.Parameters;
    }

    public async Task<IReadOnlyList<FsParameter>> MeasureQcPadAsync(QcPadSpec pad, CancellationToken ct = default)
    {
        if (AppServices.Instrument.UseSimulation)
            AppServices.Instrument.ConfigureSimulatedPad(pad.Name, pad);

        return await MeasureWithModelAsync("SiO2 on Si", ct);
    }

    public async Task ReloadModelsAsync()
    {
        var models = await _api.GetModelsAsync();
        _measurement.Models.Clear();
        foreach (var m in models)
            _measurement.Models.Add(m);
    }

    public static double? FindParam(IReadOnlyList<FsParameter> parms, params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var p in parms)
            {
                if (p.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                    return p.Value;
            }
        }

        return null;
    }

    public static (double fitDiff, double thickness) ParseMeasurement(IReadOnlyList<FsParameter> parms)
    {
        double fit = FindParam(parms, "Fit_Diff", "Fit Diff") ?? double.NaN;
        double thick = FindParam(parms, "Thick(nm).1", "Thickness#1", "Thick1") ?? double.NaN;
        return (fit, thick);
    }
}
