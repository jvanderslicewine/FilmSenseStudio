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
/// AlignY are both within ±<see cref="AlignTolerance"/> (on a mapping stage the instrument aligns the sample when the
/// step opens, <see cref="StageAlignAsync"/>, and the live display then shows the result with its angle of
/// incidence); 3. the instrument's System Calibration with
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
    private readonly bool _stageDrive;   // a mapping stage FS Studio can drive: the align step aligns the sample itself
    private bool _closed;

    public SystemCalibrationViewModel(MeasurementViewModel meas, DispatcherQueue dispatcher)
    {
        _meas = meas;
        PlateMode = SystemCalRunner.CalibratesWithWaveplate(_fs.Api2Info);
        CanChooseReference = !PlateMode && _fs.Api2Info?.SystemCalTakesReference == true;
        // On a mapping stage (its tilt can't be adjusted) the instrument aligns the sample: the stage to the center, then Z.
        // Its own calibration start does that too and checks the alignment to its limits (AlignX ±0.2); a refusal comes back
        // here with the reason. Where FS Studio can drive the stage, the align step does it when it opens (StageAlignAsync),
        // so the display shows the sample as the calibration will see it; a reading before that (perhaps at the load
        // position, or at another sample's height) says nothing.
        bool stage = _fs.Api2Info?.HasMappingStage == true;
        _stageDrive = _fs.Api2Info?.SupportsStage == true;
        Gate = new AlignmentGateViewModel(meas, "Aligned. Press Continue to start the calibration.", stage ? StageAlignText : null);
        Gate.Changed += (_, _) => OnPropertyChanged(nameof(CanPrimary));
        AlignInstruction = _stageDrive
            ? "The instrument aligns the sample: the stage moves to the center and Z is aligned. The display then shows the result."
            : stage
            ? "Live alignment is on."
            : "Live alignment is on. Adjust the sample stage until the dot sits inside the outer ring (AlignX and AlignY both within ±0.02).";
    }

    /// <summary>The align step's instruction (a mapping stage is aligned by the instrument itself: <see cref="StageAlignText"/>).</summary>
    public string AlignInstruction { get; }

    /// <summary>The align step's status on a mapping stage FS Studio can't drive.</summary>
    private const string StageAlignText =
        "The instrument moves the stage to the center, aligns Z and checks the alignment itself when the calibration starts. " +
        "Press Continue.";

    // The align step's status on a mapping stage FS Studio drives: while the instrument aligns, once it has, and when it could not.
    private const string StageAligningText = "Moving the stage to the center and aligning Z…";
    private const string StageAlignedText = "Aligned by the instrument. Press Continue to start the calibration.";
    private const string StageNotAlignedText = "The sample is not aligned. Check that it sits flat under the beam, then press Align again.";

    /// <summary>First step, on a mapping stage FS Studio drives: what Continue does (the stage moves); empty otherwise.</summary>
    public string LoadStageNote => _stageDrive ? "Continue moves the stage to the center and aligns the sample." : "";

    /// <summary>The align step has its Align again button (a mapping stage FS Studio drives).</summary>
    public bool ShowAlignAgain => _stageDrive;

    public bool CanAlignAgain => !Busy;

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
        : ThermalOxide ? "Calibrating on the thermal oxide reference. Don't touch the instrument or the sample until it finishes."
        : "Calibrating. Don't touch the instrument or the wafer until it finishes.";

    /// <summary>The instrument lets the reference sample be chosen (firmware 9.26, a test; not with the source waveplate).</summary>
    public bool CanChooseReference { get; }

    /// <summary>The reference sample (first step, the "Reference sample" drop-down): 0 the calibration wafer's native oxide,
    /// 1 a 25 nm thermal oxide on silicon. Every dialog starts on the native oxide.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThermalOxide), nameof(LoadTitle), nameof(LoadText), nameof(CalibratingText))]
    private int _referenceIndex;

    /// <summary>This run's reference sample is the thermal oxide: the instrument fits it with Herzinger Si, its 1 nm interface
    /// and Herzinger thermal SiO2 (thickness fitted, 5 to 50 nm accepted) in place of the native oxide model.</summary>
    public bool ThermalOxide => CanChooseReference && ReferenceIndex == 1;

    /// <summary>The first step's warning: which sample to load.</summary>
    public string LoadTitle => ThermalOxide ? "A clean 25 nm oxide sample must be loaded" : "A clean calibration wafer must be loaded";

    public string LoadText => ThermalOxide
        ? "Load a clean 25 nm thermal oxide on silicon sample (5 to 50 nm is accepted) on the sample stage. Every " +
          "measurement made afterwards uses this calibration. To go back, run the System Calibration again on the " +
          "calibration wafer with Native oxide on Si."
        : "Load the clean calibration wafer (native oxide on silicon, the reference wafer supplied with the instrument) on the " +
          "sample stage. A dirty, scratched or wrong wafer gives a bad calibration and degrades the accuracy of every " +
          "measurement made afterwards.";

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
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanPrimary), nameof(CloseText), nameof(CanAlignAgain))]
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
                if (_stageDrive) _ = StageAlignAsync();   // the instrument aligns the sample; the live display follows
                else _meas.IsAligning = true;   // live alignment (homes the polarizer first)
                return false;
            case SystemCalStep.Align:
                _ = CalibrateAsync();
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    /// On a mapping stage the instrument aligns the sample, as its own calibration start does: the stage goes to the center
    /// and Z is auto-aligned from the Nominal Sample Thickness. Live alignment then shows the result (with the angle of
    /// incidence at this sample's tilt, where the instrument reports it) and Continue opens. A failure says why and leaves
    /// Align again. Also the Align again button.
    /// </summary>
    public async Task StageAlignAsync()
    {
        if (!_stageDrive || Busy || Step != SystemCalStep.Align) return;
        Busy = true;
        AlignMessage = "";
        Gate.SetInstrumentStatus(StageAligningText, ok: false);
        try
        {
            string? failure;
            try
            {
                await _meas.StopAlignmentIfActiveAsync();
                var move = await _fs.StageMoveToAsync(0, 0);
                if (!move.Ok) failure = "The stage did not go to the center. " + MapMeasurementViewModel.Describe(move.Status);
                else
                {
                    var z = await _fs.StageAutoAlignAsync(fromNominal: true);
                    failure = !z.Ok ? "Z was not aligned. " + MapMeasurementViewModel.Describe(z.Status)
                        : z.Value!.Aligned ? null
                        : z.Value.Result == 2 ? "Z align was cancelled."
                        : "Z align failed: check that the sample is on the stage under the beam, and that the Nominal Sample Thickness is right for it.";
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("System Calibration: aligning the sample on the stage failed", ex);
                failure = ex.Message;
            }
            if (_closed || Step != SystemCalStep.Align) return;   // closed, or moved on, meanwhile
            if (failure == null)
            {
                Gate.SetInstrumentStatus(StageAlignedText, ok: true);
                AppLog.Info("System Calibration: the stage is at the center and Z is aligned.");
            }
            else
            {
                AlignMessage = failure;
                Gate.SetInstrumentStatus(StageNotAlignedText, ok: false);
                AppLog.Warn($"System Calibration: the sample was not aligned on the stage: {failure}");
            }
            _meas.IsAligning = true;   // the live display: the sample as it sits now
        }
        finally
        {
            Busy = false;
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
            bool thermal = ThermalOxide;   // this run's reference sample, as chosen on the first step
            var outcome = await SystemCalRunner.RunAsync(_fs, progress, cts.Token, thermal);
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
            ShowResults(outcome, thermal);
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
    /// <param name="thermal">The run's reference sample was the thermal oxide (a test: its report is shown in full, and it
    /// stays out of the production history and leaves "Calibration Required" as it was).</param>
    private void ShowResults(SystemCalOutcome o, bool thermal)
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
              + (plate && o.Succeeded ? "\nSaved separately from the normal System Calibration, which is unchanged." : "")
              // The thermal oxide test: the instrument's own report, with the fitted oxide thickness and angle.
              + (thermal ? "\nThermal oxide reference (test)\n\n" + o.Report : "");

        string message = o.ContactLost ? SystemCalRunner.ContactLostText
            : o.State == FsSystemCalState.Cancelled ? "The calibration was cancelled. " + cancelled
            : o.Report;
        SystemCalibrationRecord.Record(new SystemCalibrationRun(DateTime.Now,
            plate ? $"{outcome} (with the source waveplate)" : thermal ? $"{outcome} (thermal oxide reference)" : outcome, message));

        bool simulated = AppServices.Instrument.UseSimulation;
        // Not one with the source waveplate: saved apart, it leaves the normal calibration (measured without the rotator) as it was.
        // Nor one on the thermal oxide reference: a test, which does not stand in for the standard calibration.
        if (o.Succeeded && !o.PlateMode && !thermal && !simulated) CalibrationRequired.Clear(ConnectedUnit.Name, "System Calibration succeeded");
        // A System Calibration with the source waveplate is R&D work: never in the production history (user, 2026-11-25).
        // Nor is one whose outcome is unknown (contact lost), nor one on the thermal oxide reference (R&D as well).
        if (FactorySetupSettings.Current.ModeEnabled && o.State != FsSystemCalState.Cancelled && !o.ContactLost && !o.PlateMode && !thermal)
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
        _closed = true;
        _calCts?.Cancel();
        Gate.Detach();
        await _meas.StopAlignmentIfActiveAsync();
    }
}
