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
/// AlignY are both within ±<see cref="AlignTolerance"/> (on a mapping stage the instrument aligns and checks it itself:
/// <see cref="StageAlignText"/>); 3. the instrument's System Calibration with
/// progress (Cancel aborts it; <see cref="SystemCalRunner"/>); 4. pass/fail. Alignment uses the measurement
/// panel's live align through the shared <see cref="AlignmentGateViewModel"/> (the same bullseye and
/// ±0.02 gate as the pre-measurement alignment pop-up). A success clears "Calibration Required" (not one with the source
/// waveplate, which leaves the normal calibration as it was); in Factory
/// Setup mode every run is logged in the production history. With the source waveplate rotator and firmware that
/// calibrates with it (9.16, <see cref="SystemCalRunner.CalibratesWithWaveplate"/>) it is the System Calibration with the
/// source waveplate, which the dialog says, and which is saved separately from the normal one.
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
        PlateMode = SystemCalRunner.CalibratesWithWaveplate(_fs.Api2Info);
        // On a mapping stage (its tilt can't be adjusted) the instrument's own start check is the gate: it centers the stage,
        // aligns Z and checks the alignment to its limits (AlignX ±0.2), and a refusal comes back here with the reason. The
        // reading before that (perhaps at the load position) says nothing.
        bool stage = _fs.Api2Info?.HasMappingStage == true;
        Gate = new AlignmentGateViewModel(meas, "Aligned. Press Continue to start the calibration.", stage ? StageAlignText : null);
        Gate.Changed += (_, _) => OnPropertyChanged(nameof(CanPrimary));
        AlignInstruction = stage
            ? "Live alignment is on."
            : "Live alignment is on. Adjust the sample stage until the dot sits inside the outer ring (AlignX and AlignY both within ±0.02).";
    }

    /// <summary>The align step's instruction (a mapping stage is aligned by the instrument itself: <see cref="StageAlignText"/>).</summary>
    public string AlignInstruction { get; }

    /// <summary>The align step's status on a mapping stage.</summary>
    private const string StageAlignText =
        "The instrument moves the stage to the center, aligns Z and checks the alignment itself when the calibration starts. " +
        "Press Continue.";

    /// <summary>True when the connected instrument can run System Calibration from FS Studio.</summary>
    public static bool IsAvailable(IFsApiService fs) => SystemCalRunner.IsAvailable(fs);

    /// <summary>The source waveplate rotator is installed and the firmware calibrates with it: this is the System Calibration
    /// with the source waveplate (saved separately from the normal one).</summary>
    public bool PlateMode { get; }

    public string DialogTitle => PlateMode ? SystemCalRunner.WaveplateName : "System Calibration";

    /// <summary>What the System Calibration with the source waveplate is (shown on the first step).</summary>
    public string PlateModeText => SystemCalRunner.WaveplateText;

    public string CalibratingText => PlateMode
        ? "Calibrating with the source waveplate (it turns through its 8 calibrated orientations). Don't touch the instrument or the wafer until it finishes."
        : "Calibrating. Don't touch the instrument or the wafer until it finishes.";

    /// <summary>Why the calibration can't start yet (first step; e.g. the source waveplate isn't calibrated); empty = none.</summary>
    [ObservableProperty] private string _loadMessage = "";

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
                // With the source waveplate the calibration uses the plate's calibrated orientations: say so before aligning
                // when the plate can't be used (the instrument would refuse it).
                if (PlateMode && await PlateNotReadyAsync() is { } why)
                {
                    LoadMessage = why;
                    return false;
                }
                LoadMessage = "";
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

    /// <summary>Why the System Calibration with the source waveplate can't run (the plate isn't calibrated, or its position is
    /// unknown: cmd 173), and what to do; null when it can, or when the instrument doesn't say (it checks again at the start).</summary>
    private async Task<string?> PlateNotReadyAsync()
    {
        if (_fs.Api2Info?.Supports(173) != true) return null;
        Busy = true;
        try
        {
            var w = await _fs.GetWaveplateAsync();
            return w is { Ready: false } ? WaveplateCalibrationRunner.NotReadyText(w, "the System Calibration with the source waveplate") : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"System Calibration: reading the source waveplate's state failed: {ex.Message}");
            return null;
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task CalibrateAsync()
    {
        Busy = true;
        // Made before the hand-off from alignment, so a Cancel or close during it reaches this run (CloseAsync cancels it).
        var cts = _calCts = new CancellationTokenSource();
        try
        {
            await _meas.StopAlignmentIfActiveAsync();
            if (cts.IsCancellationRequested) return;   // cancelled during the hand-off (the dialog is closing): never start it
            Step = SystemCalStep.Calibrate;
            ProgressValue = 0;
            ProgressMaximum = 10;
            var progress = new Progress<SystemCalProgress>(p =>
            {
                ProgressMaximum = p.Maximum;
                ProgressValue = p.Value;
                ProgressText = p.Text;
                Busy = false;   // started: Cancel now aborts it
            });
            var outcome = await SystemCalRunner.RunAsync(_fs, progress, cts.Token);
            if (outcome.Started) AppServices.Measurement.ForgetInstrumentGrid();   // Real Time measures its grid again
            if (!outcome.Started)
            {
                if (cts.IsCancellationRequested)
                {
                    // Cancelled while it was starting, and it didn't start: nothing changed on the instrument.
                    ResultTitle = $"{DialogTitle} Cancelled";
                    ResultDetail = "The previous calibration is unchanged.";
                    Step = SystemCalStep.Results;
                    return;
                }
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
    /// Ends the run: the dialog shows Succeeded / Failed / Cancelled (Interrupted: contact lost, outcome unknown) and the
    /// Calibration RMSE (×1000); the instrument's messages and calibration values go to the production screens (Factory
    /// Setup ▸ Instrument via <see cref="SystemCalibrationRecord"/>; in Factory Setup mode, the production history) and the log.
    /// </summary>
    private void ShowResults(SystemCalOutcome o)
    {
        Succeeded = o.Succeeded;
        string outcome = o.ContactLost ? "Interrupted" : o.State switch
        {
            FsSystemCalState.Succeeded => "Succeeded",
            FsSystemCalState.Failed => "Failed",
            FsSystemCalState.Cancelled => "Cancelled",
            _ => "Ended",
        };
        bool plate = o.PlateMode;
        // After a cancelled normal System Calibration, instrument software without its fix homes the polarizer without the
        // calibrated offset until it restarts, and FS Studio can't tell which software it has. The plate-mode one restores it.
        // Cancelled once its system fit had passed (the polarizer offset step): that fit is saved and in use, with no offset.
        string cancelled = plate ? "The previous calibration is unchanged."
            : o.SystemResult?.Contains("SUCCESSFUL", StringComparison.Ordinal) == true
            ? "The calibration fit was saved, but its polarizer offset step was cancelled. Run the System Calibration again " +
              "to completion before measuring."
            : "The saved calibration is unchanged. To be sure the instrument uses it, restart the instrument software " +
              "(or run a System Calibration to completion) before measuring.";
        ResultTitle = $"{(plate ? SystemCalRunner.WaveplateName : "System Calibration")} {outcome}";
        ResultDetail = o.ContactLost ? SystemCalRunner.ContactLostText
            : o.State == FsSystemCalState.Cancelled ? cancelled
            : (o.SystemFitDiff is { } fitDiff ? $"Calibration RMSE: {fitDiff * 1000:0.00}" : "")
              + (plate && o.Succeeded ? "\nSaved separately from the normal System Calibration, which is unchanged." : "");

        string message = o.ContactLost ? SystemCalRunner.ContactLostText
            : o.State == FsSystemCalState.Cancelled ? "The calibration was cancelled. " + cancelled
            : o.Report;
        SystemCalibrationRecord.Record(new SystemCalibrationRun(DateTime.Now, plate ? $"{outcome} (with the source waveplate)" : outcome, message));

        bool simulated = AppServices.Instrument.UseSimulation;
        // Not one with the source waveplate: saved apart, it leaves the normal calibration (measured without the rotator) as it was.
        if (o.Succeeded && !o.PlateMode && !simulated) CalibrationRequired.Clear(ConnectedUnit.Name, "System Calibration succeeded");
        // A System Calibration with the source waveplate is R&D work: never in the production history (user, 2026-11-25).
        // Nor is one whose outcome is unknown (contact lost).
        if (FactorySetupSettings.Current.ModeEnabled && o.State != FsSystemCalState.Cancelled && !o.ContactLost && !o.PlateMode)
            LogProduction(o);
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
                        Kind = CalStageKind.SystemCal, Time = DateTime.Now,
                        Values = o.StageValues(), Report = o.Report, Failed = !o.Succeeded,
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
            // Also while it is still starting: the run then aborts it as soon as the start returns.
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
