using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.Setup;

public enum SetupStepKind
{
    Welcome,
    UnpackParts,
    ConnectCables,
    PowerUp,
    ConnectInstrument,
    MountReference,
    CoarseAlign,
    SampleAlign,
    AutoCalibration,
    VerifyMeasure,
    QcPads,
    Complete,
}

/// <summary>Guided sub-phases within the sample-alignment step.</summary>
public enum AlignPhase
{
    XTilt,
    YTilt,
    ZHeight,
    Complete,
}

public enum SetupStepStatus
{
    Pending,
    Current,
    Passed,
    Failed,
    Skipped,
}

public sealed class SetupStepItem : ObservableObject
{
    public SetupStepKind Kind { get; init; }
    public string Title { get; init; } = string.Empty;

    private SetupStepStatus _status = SetupStepStatus.Pending;
    public SetupStepStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }
}

/// <summary>View model for the first-time instrument setup wizard.</summary>
public sealed partial class SetupWizardViewModel : ObservableObject
{
    private readonly SetupWizardCoordinator _coordinator;
    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _stepCts;
    private int _currentPadIndex;

    public MeasurementViewModel Measurement { get; }

    public ObservableCollection<SetupStepItem> Steps { get; } = new();

    [ObservableProperty]
    private int _currentStepIndex;

    [ObservableProperty]
    private string _stepTitle = string.Empty;

    [ObservableProperty]
    private string _stepBody = string.Empty;

    [ObservableProperty]
    private bool _isInstructionStep;

    [ObservableProperty]
    private bool _isWelcomeStep;

    [ObservableProperty]
    private bool _isConnectionStep;

    [ObservableProperty]
    private bool _isAlignmentStep;

    [ObservableProperty]
    private bool _isCalibrationStep;

    [ObservableProperty]
    private bool _isVerifyMeasureStep;

    [ObservableProperty]
    private bool _isQcPadsStep;

    [ObservableProperty]
    private bool _isCompleteStep;

    [ObservableProperty]
    private bool _isBusy;

    // Steps under way in any wizard (the page builds a new view model per visit, and a step goes on after leaving it): the
    // Simulation switch waits for them, as it disconnects the instrument (App.CanSwitchSimulation). Counted per step rather
    // than from IsBusy, which the first of two overlapping steps clears (Connect pressed during the step-entry check).
    private static int _stepsUnderWay;
    internal static bool AnyStepRunning => _stepsUnderWay > 0;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _connectionDetail = string.Empty;

    [ObservableProperty]
    private string _hardwareDetail = string.Empty;

    [ObservableProperty]
    private string _qcFilePath = string.Empty;

    [ObservableProperty]
    private string _alignGuidanceText = string.Empty;

    [ObservableProperty]
    private bool _alignShowSignalMaximizedButton;

    private AlignPhase _alignPhase = AlignPhase.XTilt;
    private bool _sampleAlignComplete;

    /// <summary>Guided-alignment tolerance: dot must sit within the large (outer) ring, ±0.02°.</summary>
    private const double GuidedAlignTol = 0.02;

    [ObservableProperty]
    private string _measurementResultText = string.Empty;

    [ObservableProperty]
    private string _calibrationResultText = string.Empty;

    [ObservableProperty]
    private string _currentPadName = string.Empty;

    [ObservableProperty]
    private string _padComparisonText = string.Empty;

    public ObservableCollection<QcPadMeasurementResult> QcPadResults { get; } = new();

    public SetupStepKind CurrentKind => Steps.Count > 0 && CurrentStepIndex >= 0 && CurrentStepIndex < Steps.Count
        ? Steps[CurrentStepIndex].Kind
        : SetupStepKind.Welcome;

    public bool CanGoBack => CurrentStepIndex > 0 && !IsBusy;
    public bool CanSkip => IsInstructionStep && !IsBusy;
    public bool CanGoNext => !IsBusy && CanAdvanceFromCurrentStep();

    public SetupWizardViewModel()
        : this(AppServices.MeasurementViewModel, AppServices.Measurement)
    {
    }

    public SetupWizardViewModel(MeasurementViewModel measurement, MeasurementCoordinator coordinator)
    {
        Measurement = measurement;
        _coordinator = new SetupWizardCoordinator(measurement, coordinator);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Measurement.PropertyChanged += OnMeasurementPropertyChanged;
        BuildSteps();
        ApplyStepContent();
    }

    private void OnMeasurementPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (CurrentKind != SetupStepKind.SampleAlign) return;
        if (e.PropertyName is nameof(MeasurementViewModel.AlignX)
            or nameof(MeasurementViewModel.AlignY)
            or nameof(MeasurementViewModel.AveIntensity))
        {
            EvaluateAlignPhase();
        }
    }

    /// <summary>Advances the guided alignment phase based on the live AlignX/AlignY readings.</summary>
    private void EvaluateAlignPhase()
    {
        double ax = Math.Abs(Measurement.AlignX);
        double ay = Math.Abs(Measurement.AlignY);

        switch (_alignPhase)
        {
            case AlignPhase.XTilt when ax <= GuidedAlignTol:
                SetAlignPhase(AlignPhase.YTilt);
                break;
            case AlignPhase.YTilt when ay <= GuidedAlignTol:
                SetAlignPhase(AlignPhase.ZHeight);
                break;
        }
    }

    private void SetAlignPhase(AlignPhase phase)
    {
        _alignPhase = phase;
        AlignShowSignalMaximizedButton = phase == AlignPhase.ZHeight;
        _sampleAlignComplete = phase == AlignPhase.Complete;

        AlignGuidanceText = phase switch
        {
            AlignPhase.XTilt =>
                "Step 1 of 3 — X tilt\n\nTurn the X-knob (back of the base) to move the green dot into the large circle (toward the center crosshair).",
            AlignPhase.YTilt =>
                "Good job — X is centered!\n\nStep 2 of 3 — Y tilt\n\nNow turn the Y-knob (right-hand side) to bring the dot into the large circle.",
            AlignPhase.ZHeight =>
                "Good job — Y is centered!\n\nStep 3 of 3 — Height / signal\n\nTurn the height screw above the stage to make the signal bar as tall as possible. Adjusting height may shift Y — that's expected. Click \u201CSignal maximized\u201D when the signal is at its peak.",
            AlignPhase.Complete =>
                "Alignment complete — X, Y, and signal are all good. Click Continue.",
            _ => string.Empty,
        };

        NotifyNavigationChanged();
    }

    [RelayCommand]
    private void ConfirmSignalMaximized()
    {
        double ay = Math.Abs(Measurement.AlignY);
        if (ay > GuidedAlignTol)
        {
            // Height adjustment pulled Y out of tolerance: send the user back to re-center Y, then
            // they'll re-maximize the signal (YTilt auto-advances back to ZHeight).
            AlignShowSignalMaximizedButton = false;
            _alignPhase = AlignPhase.YTilt;
            AlignGuidanceText =
                $"Adjusting the height shifted Y to {Measurement.AlignY:0.000}\u00B0 (target \u00B1{GuidedAlignTol:0.##}\u00B0).\n\n" +
                "Re-center the dot with the Y-knob (right side); then we'll re-check the signal.";
            NotifyNavigationChanged();
            return;
        }

        SetAlignPhase(AlignPhase.Complete);
    }

    public async Task InitializeAsync()
    {
        await _coordinator.EnterWizardAsync();
        QcFilePath = QcReportLoader.ExpectedFilePath("serial");
    }

    public async Task CleanupAsync() => await _coordinator.ExitWizardAsync();

    private void BuildSteps()
    {
        Steps.Clear();
        AddStep(SetupStepKind.Welcome, "Welcome");
        AddStep(SetupStepKind.UnpackParts, "1. Unpack parts");
        AddStep(SetupStepKind.ConnectCables, "2. Connect cables");
        AddStep(SetupStepKind.PowerUp, "3. Power up");
        AddStep(SetupStepKind.ConnectInstrument, "4. Connect software");
        AddStep(SetupStepKind.MountReference, "5. Mount reference sample");
        AddStep(SetupStepKind.CoarseAlign, "6A. Coarse alignment");
        AddStep(SetupStepKind.SampleAlign, "6B. Sample alignment");
        AddStep(SetupStepKind.AutoCalibration, "7. Auto calibration");
        AddStep(SetupStepKind.VerifyMeasure, "8. Verify measurement");
        AddStep(SetupStepKind.QcPads, "9. QC reference pads");
        AddStep(SetupStepKind.Complete, "10. Complete");
        if (Steps.Count > 0)
            Steps[0].Status = SetupStepStatus.Current;
    }

    private void AddStep(SetupStepKind kind, string title) =>
        Steps.Add(new SetupStepItem { Kind = kind, Title = title });

    partial void OnCurrentStepIndexChanged(int value)
    {
        ApplyStepContent();
        NotifyNavigationChanged();
    }

    partial void OnIsBusyChanged(bool value) => NotifyNavigationChanged();

    private void ApplyStepContent()
    {
        if (Steps.Count == 0) return;

        for (int i = 0; i < Steps.Count; i++)
        {
            if (Steps[i].Status == SetupStepStatus.Current && i != CurrentStepIndex)
                Steps[i].Status = SetupStepStatus.Pending;
        }

        if (Steps[CurrentStepIndex].Status != SetupStepStatus.Passed &&
            Steps[CurrentStepIndex].Status != SetupStepStatus.Skipped)
            Steps[CurrentStepIndex].Status = SetupStepStatus.Current;

        var kind = CurrentKind;
        IsWelcomeStep = kind == SetupStepKind.Welcome;
        IsInstructionStep = kind is SetupStepKind.UnpackParts or SetupStepKind.ConnectCables
            or SetupStepKind.PowerUp or SetupStepKind.MountReference or SetupStepKind.CoarseAlign;
        IsConnectionStep = kind == SetupStepKind.ConnectInstrument;
        IsAlignmentStep = kind == SetupStepKind.SampleAlign;
        IsCalibrationStep = kind == SetupStepKind.AutoCalibration;
        IsVerifyMeasureStep = kind == SetupStepKind.VerifyMeasure;
        IsQcPadsStep = kind == SetupStepKind.QcPads;
        IsCompleteStep = kind == SetupStepKind.Complete;

        (StepTitle, StepBody) = kind switch
        {
            SetupStepKind.Welcome => ("Welcome to Film Sense", "This guided setup walks you through unpacking, connecting, aligning, and verifying your ellipsometer."),
            SetupStepKind.UnpackParts => ("Unpack parts", "Verify all shipping contents are present: ellipsometer system, reference sample, link cable, Ethernet cable, power supply, USB flash drive, and tool box."),
            SetupStepKind.ConnectCables => ("Connect cables", "Connect the link cable (Source to Detector, flat side up), Ethernet cable (Detector to PC or network), and power supply (Detector to wall outlet)."),
            SetupStepKind.PowerUp => ("Power up", "Press the black On/Off button on the back of the Detector. Wait until the Ready light is solid (~15–25 s). A white beam should be visible from the Source aperture."),
            SetupStepKind.ConnectInstrument => ("Connect to instrument", "FS Studio will connect to the ellipsometer over the local network. Default address: fs.local or fs44.local."),
            SetupStepKind.MountReference => ("Mount reference sample", "Open the reference sample case, handle by the edges only, and center the Native Ox pad on the base using the fiducial lines."),
            SetupStepKind.CoarseAlign => ("Coarse beam alignment", "Turn the height knob to visually center the reflected beam on the detector aperture. View from the left side of the frame; dim room lights if needed."),
            SetupStepKind.SampleAlign => ("Sample alignment", "Follow the on-screen prompts below to center the alignment dot (X then Y) and maximize the signal. The app senses each step and guides you through it."),
            SetupStepKind.AutoCalibration => ("Calibration",
                "Perform an Off-Sample calibration on the mounted native-oxide sample using the Film Sense web interface:\n\n" +
                "1. Open a browser to http://169.254.1.1\n" +
                "2. Go to Screen: Calibration & Testing\n" +
                "3. Make sure \u201CWindows in Beam Path\u201D and \u201CFocus Probes Installed\u201D are unchecked\n" +
                "4. Click Off-Sample (or Calibrate) and wait for \u201CCalibration is SUCCESSFUL!\u201D\n\n" +
                "The polarizer will rotate during calibration. Click Continue when calibration succeeds."),
            SetupStepKind.VerifyMeasure => ("Verify measurement", "A single measurement on the Native Ox pad verifies the system. Expected thickness: 1.5–3.5 nm."),
            SetupStepKind.QcPads => ("QC reference pads", "Measure each reference pad and compare to the factory QC report."),
            SetupStepKind.Complete => ("Setup complete", "Your Film Sense system is ready. It is recommended to leave the instrument powered on."),
            _ => ("", ""),
        };

        if (kind == SetupStepKind.QcPads && _coordinator.LoadedQc?.ReferenceSample.Pads is { Count: > 0 } pads)
        {
            CurrentPadName = pads[Math.Min(_currentPadIndex, pads.Count - 1)].Name;
            PadComparisonText = BuildPadInstruction(pads[Math.Min(_currentPadIndex, pads.Count - 1)]);
        }

        // Auto-start live align when entering the alignment step (helpful for first-time users), and
        // stop it when leaving. Reset the guided phase to the start (X tilt). The _alignGate/
        // _alignmentActive guards in MeasurementViewModel keep repeated start/stop calls safe.
        if (IsAlignmentStep && Measurement.IsConnected)
        {
            _sampleAlignComplete = false;
            SetAlignPhase(AlignPhase.XTilt);
            Measurement.IsAligning = true;
        }
        else if (!IsAlignmentStep)
        {
            Measurement.IsAligning = false;
        }

        StatusMessage = string.Empty;
        NotifyNavigationChanged();

        // Entering the connection step: reflect the current connection automatically, and only
        // DIAL unbidden if the user's auto-connect option allows it (same rule as the dashboard —
        // with "Connect on startup" off, nothing in the app initiates a connection by itself).
        if (kind == SetupStepKind.ConnectInstrument && !IsBusy)
            _ = ConnectAndVerifyCoreAsync(allowDial: InstrumentSettings.Current.AutoConnect);

    }

    private string BuildPadInstruction(QcPadSpec pad) =>
        $"Center the beam on the \"{pad.Name}\" pad, align, then click Measure Pad.\n" +
        $"Factory: Fit_Diff {pad.FitDiff:0.####} ±{pad.FitDiffTolerance:0.####}, " +
        $"Thickness {pad.ThicknessNm:0.##} ±{pad.ThicknessToleranceNm:0.##} nm";

    private bool CanAdvanceFromCurrentStep()
    {
        return CurrentKind switch
        {
            SetupStepKind.Welcome => true,
            // Instruction-only steps: pressing Continue implies the user completed them.
            SetupStepKind.UnpackParts or SetupStepKind.ConnectCables or SetupStepKind.PowerUp
                or SetupStepKind.MountReference or SetupStepKind.CoarseAlign => true,
            SetupStepKind.ConnectInstrument => Measurement.IsConnected,
            SetupStepKind.SampleAlign => _sampleAlignComplete,
            // Calibration is performed in the instrument web UI on this hardware (the FS-API auto-cal
            // requires source auto-align, which this unit lacks). Pressing Continue implies it's done.
            SetupStepKind.AutoCalibration => true,
            SetupStepKind.VerifyMeasure => !string.IsNullOrEmpty(MeasurementResultText) &&
                MeasurementResultText.Contains("PASS", StringComparison.OrdinalIgnoreCase),
            SetupStepKind.QcPads => QcPadResults.Count >= (_coordinator.LoadedQc?.ReferenceSample.Pads.Count ?? 3) &&
                QcPadResults.All(r => r.Pass),
            SetupStepKind.Complete => true,
            _ => true,
        };
    }

    private void NotifyNavigationChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(CanGoNext));
        BackCommand.NotifyCanExecuteChanged();
        SkipCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        FinishCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back()
    {
        if (CurrentStepIndex <= 0) return;
        MarkStepStatus(CurrentStepIndex, SetupStepStatus.Pending);
        CurrentStepIndex--;
    }

    [RelayCommand(CanExecute = nameof(CanSkip))]
    private void Skip()
    {
        MarkStepStatus(CurrentStepIndex, SetupStepStatus.Skipped);
        if (CurrentStepIndex < Steps.Count - 1)
            CurrentStepIndex++;
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        MarkStepStatus(CurrentStepIndex, SetupStepStatus.Passed);

        if (CurrentStepIndex >= Steps.Count - 1) return;
        CurrentStepIndex++;
        // The connect and calibration steps auto-run on entry (see ApplyStepContent).
    }

    // The button press is an EXPLICIT request — always dial. The step-entry auto-run
    // (ApplyStepContent) instead defers to the user's "Connect on startup" option: with it off,
    // no part of the app initiates a connection on its own (on a fresh install the persisted
    // address is the 169.254.1.1 factory default, and an unbidden dial to it fights the
    // technician's real connect from Factory Setup).
    [RelayCommand]
    private Task ConnectAndVerifyAsync() => ConnectAndVerifyCoreAsync(allowDial: true);

    private async Task ConnectAndVerifyCoreAsync(bool allowDial)
    {
        IsBusy = true;
        StatusMessage = allowDial ? "Connecting…" : "Checking connection…";
        _stepsUnderWay++;
        try
        {
            bool ok = await _coordinator.VerifyConnectionAsync(allowDial);
            var hw = _coordinator.LastHardwareStatus;
            ConnectionDetail = Measurement.IsConnected
                ? $"Connected to {Measurement.Host}. {Measurement.VersionText}"
                : allowDial
                    ? "Could not connect. Check Ethernet cable and address in Options."
                    : $"Not connected. Verify the address in Options ({Measurement.Host}), then press Connect.";

            HardwareDetail = hw is null
                ? "Hardware status unavailable."
                : hw.HasErrors
                    ? $"Hardware errors detected (0x{hw.ErrorsRaw:X}). Contact Film Sense support."
                    : hw.IsInitialized
                        ? $"Hardware initialized (config 0x{hw.ConfigRaw:X})."
                        : "Hardware still initializing — wait for Ready light and retry.";

            var qc = _coordinator.LoadedQc ?? QcReportLoader.TryLoadBundledSample();
            QcFilePath = qc is not null
                ? QcReportLoader.ExpectedFilePath(qc.SerialNumber)
                : SetupSettings.Current.QcReportsFolder;

            StatusMessage = ok ? "Connection verified."
                : !allowDial && !Measurement.IsConnected ? "Not connected."
                : "Connection or hardware check failed.";
            if (ok && IsAlignmentStep == false && CurrentKind == SetupStepKind.ConnectInstrument)
                MarkStepStatus(CurrentStepIndex, ok ? SetupStepStatus.Passed : SetupStepStatus.Failed);
        }
        finally
        {
            _stepsUnderWay--;
            IsBusy = false;
            NotifyNavigationChanged();
        }
    }

    [RelayCommand]
    private async Task RunCalibrationAsync()
    {
        IsBusy = true;
        CalibrationResultText = string.Empty;
        StatusMessage = "Running auto calibration…";
        _stepCts?.Cancel();
        _stepCts = new CancellationTokenSource();
        _stepsUnderWay++;
        try
        {
            bool ok = await _coordinator.RunAutoCalibrationAsync(_stepCts.Token);
            var results = _coordinator.LastCalibrationResults;
            if (ok && results is not null)
            {
                CalibrationResultText =
                    $"Calibration successful.\nFit_Diff {results.FitDiff:0.####}, Angle {results.Angle:0.###}°, " +
                    $"AlignX {results.AlignX:0.###}°, AlignY {results.AlignY:0.###}°.";
                MarkStepStatus(CurrentStepIndex, SetupStepStatus.Passed);
            }
            else
            {
                CalibrationResultText = "Calibration failed. Repeat sample alignment (Step 6) and try again.";
                MarkStepStatus(CurrentStepIndex, SetupStepStatus.Failed);
            }
        }
        catch (Exception ex)
        {
            CalibrationResultText = $"Calibration error: {ex.Message}";
        }
        finally
        {
            _stepsUnderWay--;
            IsBusy = false;
            NotifyNavigationChanged();
        }
    }

    [RelayCommand]
    private async Task RunVerificationMeasureAsync()
    {
        IsBusy = true;
        _stepsUnderWay++;
        try
        {
            var parms = await _coordinator.MeasureWithModelAsync("SiO2 on Si");
            var (fit, thick) = SetupWizardCoordinator.ParseMeasurement(parms);
            bool pass = SetupValidationService.IsNativeOxVerificationPass(fit, thick);
            MeasurementResultText = pass
                ? $"PASS — Fit_Diff {fit:0.####}, Thickness {thick:0.##} nm."
                : $"FAIL — Fit_Diff {fit:0.####}, Thickness {thick:0.##} nm (expected 1.5–3.5 nm).";
            MarkStepStatus(CurrentStepIndex, pass ? SetupStepStatus.Passed : SetupStepStatus.Failed);
        }
        catch (Exception ex)
        {
            MeasurementResultText = $"Measurement failed: {ex.Message}";
        }
        finally
        {
            _stepsUnderWay--;
            IsBusy = false;
            NotifyNavigationChanged();
        }
    }

    [RelayCommand]
    private async Task MeasureCurrentPadAsync()
    {
        var qc = _coordinator.LoadedQc ?? QcReportLoader.TryLoadBundledSample();
        if (qc?.ReferenceSample.Pads is not { Count: > 0 } pads) return;
        if (_currentPadIndex >= pads.Count) return;

        var pad = pads[_currentPadIndex];
        IsBusy = true;
        _stepsUnderWay++;
        try
        {
            if (!Measurement.IsAligning)
                Measurement.IsAligning = true;

            var parms = await _coordinator.MeasureQcPadAsync(pad);
            var (fit, thick) = SetupWizardCoordinator.ParseMeasurement(parms);
            var result = SetupValidationService.EvaluatePad(pad, fit, thick);

            var existing = QcPadResults.FirstOrDefault(r => r.Spec.Name == pad.Name);
            if (existing is not null)
            {
                int idx = QcPadResults.IndexOf(existing);
                QcPadResults[idx] = result;
            }
            else
            {
                QcPadResults.Add(result);
            }

            PadComparisonText = result.Pass
                ? $"PASS — {pad.Name}: Fit_Diff {fit:0.####} (±{pad.FitDiffTolerance}), Thick {thick:0.##} nm (±{pad.ThicknessToleranceNm})."
                : $"FAIL — {pad.Name}: Fit_Diff {fit:0.####}, Thick {thick:0.##} nm. Re-align and retry.";

            if (result.Pass && _currentPadIndex < pads.Count - 1)
            {
                _currentPadIndex++;
                CurrentPadName = pads[_currentPadIndex].Name;
                PadComparisonText += $"\n\nNext: {BuildPadInstruction(pads[_currentPadIndex])}";
            }
        }
        catch (Exception ex)
        {
            PadComparisonText = $"Measurement failed: {ex.Message}";
        }
        finally
        {
            _stepsUnderWay--;
            IsBusy = false;
            NotifyNavigationChanged();
        }
    }

    [RelayCommand]
    private void Finish()
    {
        SetupSettings.Current.HasCompletedSetup = true;
        MarkStepStatus(CurrentStepIndex, SetupStepStatus.Passed);
        WizardCompleted?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? WizardCompleted;

    private void MarkStepStatus(int index, SetupStepStatus status)
    {
        if (index >= 0 && index < Steps.Count)
            Steps[index].Status = status;
    }
}
