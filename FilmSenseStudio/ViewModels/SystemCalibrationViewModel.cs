using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Calibration;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

public enum SystemCalStep
{
    LoadWafer,
    Align,
    Calibrate,
    Results,
}

/// <summary>
/// Guided System Calibration (FS-API v2, firmware 9.x and later):
/// 1. load a clean calibration wafer (warning only); 2. forced live alignment, and Continue only once AlignX and
/// AlignY are both within ±<see cref="AlignTolerance"/>; 3. the instrument's System Calibration with
/// progress (Cancel aborts it; <see cref="SystemCalRunner"/>); 4. pass/fail. Alignment uses the measurement
/// panel's live align through the shared <see cref="AlignmentGateViewModel"/> (the same bullseye and
/// ±0.02 gate as the pre-measurement alignment pop-up). A success clears "Calibration Required"; in Factory
/// Setup mode every run is logged in the production history.
/// </summary>
public sealed partial class SystemCalibrationViewModel : ObservableObject
{
    public const double AlignTolerance = AlignmentGateViewModel.Tolerance;

    private readonly IFsApiService _fs = AppServices.FsApi;
    private readonly MeasurementViewModel _meas;
    private CancellationTokenSource? _calCts;

    public SystemCalibrationViewModel(MeasurementViewModel meas, DispatcherQueue dispatcher)
    {
        _meas = meas;
        Gate = new AlignmentGateViewModel(meas, "Aligned. Press Continue to start the calibration.");
        Gate.Changed += (_, _) => OnPropertyChanged(nameof(CanPrimary));
    }

    /// <summary>True when the connected instrument can run System Calibration from FS Studio.</summary>
    public static bool IsAvailable(IFsApiService fs) => SystemCalRunner.IsAvailable(fs);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoadStep), nameof(IsAlignStep), nameof(IsCalibrateStep), nameof(IsResultsStep),
                              nameof(PrimaryText), nameof(CanPrimary), nameof(CloseText))]
    private SystemCalStep _step = SystemCalStep.LoadWafer;

    [ObservableProperty] private string _alignMessage = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum = 10;
    [ObservableProperty] private bool _succeeded;
    [ObservableProperty] private string _resultTitle = "";
    [ObservableProperty] private string _resultDetail = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanPrimary), nameof(CloseText))]
    private bool _busy;

    public bool IsLoadStep => Step == SystemCalStep.LoadWafer;
    public bool IsAlignStep => Step == SystemCalStep.Align;
    public bool IsCalibrateStep => Step == SystemCalStep.Calibrate;
    public bool IsResultsStep => Step == SystemCalStep.Results;

    /// <summary>Live alignment state + the ±0.02 gate (shared with the pre-measurement pop-up).</summary>
    public AlignmentGateViewModel Gate { get; }

    /// <summary>The measurement view model the alignment graphic binds to.</summary>
    public MeasurementViewModel Measurement => _meas;

    public string PrimaryText => Step switch
    {
        SystemCalStep.LoadWafer => "Continue",
        SystemCalStep.Align => "Continue",
        SystemCalStep.Calibrate => "Calibrating…",
        _ => "",   // results: no built-in buttons; the dialog shows its own centered Done button
    };

    public bool CanPrimary => !Busy && Step switch
    {
        SystemCalStep.LoadWafer => true,   // the align step that follows is the real gate
        SystemCalStep.Align => Gate.AlignmentOk,
        SystemCalStep.Calibrate => false,
        _ => true,
    };

    public string CloseText => Step switch
    {
        SystemCalStep.Results => "",
        SystemCalStep.Calibrate => "Cancel calibration",
        _ => "Cancel",
    };

    /// <summary>The primary button: advance a step. Returns true when the dialog should close.</summary>
    public async Task<bool> PrimaryAsync()
    {
        switch (Step)
        {
            case SystemCalStep.LoadWafer:
                Step = SystemCalStep.Align;
                AlignMessage = "";
                _meas.IsAligning = true;   // live alignment (homes the polarizer first)
                return false;
            case SystemCalStep.Align:
                _ = CalibrateAsync();
                return false;
            default:
                return true;
        }
    }

    private async Task CalibrateAsync()
    {
        Busy = true;
        try
        {
            await _meas.StopAlignmentIfActiveAsync();
            Step = SystemCalStep.Calibrate;
            ProgressValue = 0;
            ProgressMaximum = 10;
            _calCts = new CancellationTokenSource();
            var progress = new Progress<SystemCalProgress>(p =>
            {
                ProgressMaximum = p.Maximum;
                ProgressValue = p.Value;
                ProgressText = p.Text;
                Busy = false;   // started: Cancel now aborts it
            });
            var outcome = await SystemCalRunner.RunAsync(_fs, progress, _calCts.Token);
            if (outcome.Started) AppServices.Measurement.ForgetInstrumentGrid();   // Real Time measures its grid again
            if (!outcome.Started)
            {
                // Not started: back to alignment with the reason.
                AlignMessage = outcome.StartFailure!;
                Step = SystemCalStep.Align;
                _meas.IsAligning = true;
                return;
            }
            ShowResults(outcome);
        }
        catch (Exception ex)
        {
            AppLog.Error("System Calibration failed", ex);
            ResultTitle = "System Calibration Failed";
            ResultDetail = ex.Message;
            Step = SystemCalStep.Results;
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>
    /// Ends the run: the dialog shows Succeeded / Failed / Cancelled and the Calibration RMSE (×1000); the
    /// instrument's messages and calibration values go to the production screens (Factory Setup ▸ Instrument via
    /// <see cref="SystemCalibrationRecord"/>; in Factory Setup mode, the production history) and the log.
    /// </summary>
    private void ShowResults(SystemCalOutcome o)
    {
        Succeeded = o.Succeeded;
        string outcome = o.State switch
        {
            FsSystemCalState.Succeeded => "Succeeded",
            FsSystemCalState.Failed => "Failed",
            FsSystemCalState.Cancelled => "Cancelled",
            _ => "Ended",
        };
        ResultTitle = $"System Calibration {outcome}";
        ResultDetail = o.State == FsSystemCalState.Cancelled ? "The previous calibration is unchanged."
            : o.SystemFitDiff is { } fitDiff ? $"Calibration RMSE: {fitDiff * 1000:0.00}"
            : "";

        string message = o.State == FsSystemCalState.Cancelled
            ? "The calibration was cancelled; the previous calibration is unchanged."
            : o.Report;
        SystemCalibrationRecord.Record(new SystemCalibrationRun(DateTime.Now, outcome, message));

        bool simulated = AppServices.Instrument.UseSimulation;
        if (o.Succeeded && !simulated) CalibrationRequired.Clear(ConnectedUnit.Name, "System Calibration succeeded");
        if (FactorySetupSettings.Current.ModeEnabled && o.State != FsSystemCalState.Cancelled) LogProduction(o);
        Step = SystemCalStep.Results;
    }

    /// <summary>Factory Setup mode: the run joins the production history as a System Calibration record.</summary>
    private void LogProduction(SystemCalOutcome o)
    {
        try
        {
            int leds = _fs.Api2Info?.LedCount ?? 8;
            ProductionHistory.Add(new ProductionRecord
            {
                Unit = ConnectedUnit.Name,
                Instrument = ProductionHistory.InstrumentFor(leds),
                Date = DateTime.Now,
                Source = AppServices.Instrument.UseSimulation ? "System Calibration (simulated)" : "System Calibration",
                Simulated = AppServices.Instrument.UseSimulation,
                IncludeInReference = !AppServices.Instrument.UseSimulation,
                Stages = new List<CalStage>
                {
                    new()
                    {
                        Kind = CalStageKind.SystemCal, Time = DateTime.Now, Values = o.StageValues(), Report = o.Report,
                        Failed = !o.Succeeded,
                    },
                },
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("System Calibration: recording it in the production history failed", ex);
        }
    }

    /// <summary>Cancel / close: stops live alignment, or aborts a running calibration (the dialog stays
    /// open until the instrument reports it cancelled). Returns true when the dialog may close.</summary>
    public async Task<bool> CancelAsync()
    {
        if (Step == SystemCalStep.Calibrate)
        {
            if (Busy) return false;   // still starting; let that finish
            ProgressText = "Cancelling…";
            _calCts?.Cancel();
            return false;             // the run reports Cancelled and moves to the results
        }
        await CloseAsync();
        return true;
    }

    /// <summary>Leaves the instrument idle: alignment off.</summary>
    public async Task CloseAsync()
    {
        _calCts?.Cancel();
        Gate.Detach();
        await _meas.StopAlignmentIfActiveAsync();
    }
}
