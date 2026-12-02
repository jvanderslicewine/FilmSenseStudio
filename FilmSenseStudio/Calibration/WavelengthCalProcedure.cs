#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using FilmSenseStudio.Setup;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Calibration;

/// <summary>One row of the procedure's step list.</summary>
public sealed partial class ProcedureStepItem : ObservableObject
{
    public ProcedureStepItem(WvlProcStep step, string title) { Step = step; Title = title; }
    public WvlProcStep Step { get; }
    public string Title { get; }
    [ObservableProperty] private SetupStepStatus _status = SetupStepStatus.Pending;
}

public enum WvlProcStep
{
    Setup, FiberSetup, LightCheck, SpectrometerCal, DetectorSetup, StraightThrough, OffSampleSetup,
    SystemCal, PadMeasure, WvlFit, FinalCal, Summary,
}

/// <summary>
/// The factory WAVELENGTH CALIBRATION procedure (Factory Setup ▸ Instrument ▸ Wavelength Calibration), one
/// guided sequence for a new system:
///  1. spectrometer (LED lineshape) calibration through the fiber-coupled detector mount — after a check that
///     the expected 4 or 8 LEDs are lit — sent to the instrument;
///  2. straight-through calibration with the waveplate in positions A, B, C, D, then removed;
///  3. System Calibration in off-sample mode on the clean calibration wafer (aligned to ±0.02 first);
///  4. the 1–5 µm thermal-oxide pads measured (aligned once on the 3 µm pad), fit to the wavelength-cal model,
///     then refit with the selected LED lineshape values free (<see cref="WvlCalFit"/>); the final lineshapes are
///     sent to the instrument;
///  5. the final System Calibration.
/// Every result is logged as it comes in one production-history record (<see cref="ProductionRecord.Stages"/>).
/// An RMSE over its limit (<see cref="ProductionAlarms"/>) or a value outside the production limits is
/// flagged and the operator chooses Continue or Cancel. A real run sets <see cref="CalibrationRequired"/>
/// (measuring disabled, "Calibration Required") when it starts, so a cancel, closing FS Studio or a crash leaves it
/// set until the procedure completes or a System Calibration succeeds.
/// A singleton: a run survives navigating away from Factory Setup (the views are rebuilt on every visit).
/// In Simulation mode the spectrometer steps and the pads are simulated (no hardware needed).
/// </summary>
public sealed partial class WavelengthCalProcedure : ObservableObject
{
    public static WavelengthCalProcedure Current { get; } = new();

    public const string Name = "Wavelength Calibration";
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    private readonly IFsApiService _fs = AppServices.FsApi;

    private WavelengthCalProcedure()
    {
        foreach (var (step, title) in new[]
        {
            (WvlProcStep.Setup, "System type and pinhole"),
            (WvlProcStep.FiberSetup, "Fiber-coupled detector"),
            (WvlProcStep.LightCheck, "Light check"),
            (WvlProcStep.SpectrometerCal, "Spectrometer calibration"),
            (WvlProcStep.DetectorSetup, "Detector straight-through"),
            (WvlProcStep.StraightThrough, "Straight-through calibration"),
            (WvlProcStep.OffSampleSetup, "Off-sample mode"),
            (WvlProcStep.SystemCal, "System Calibration"),
            (WvlProcStep.PadMeasure, "Thermal-oxide pads"),
            (WvlProcStep.WvlFit, "Wavelength-cal fit"),
            (WvlProcStep.FinalCal, "Final System Calibration"),
            (WvlProcStep.Summary, "Summary"),
        })
            Steps.Add(new ProcedureStepItem(step, title));
        ShowSetupScreen();
    }

    // ---- what the view shows ----

    public ObservableCollection<ProcedureStepItem> Steps { get; } = new();

    /// <summary>Setup choices: 0 = FS-4, 1 = FS-8; 0 = 500 µm (standard), 1 = 200 µm.</summary>
    [ObservableProperty] private int _instrumentIndex = 1;
    [ObservableProperty] private int _pinholeIndex;
    public bool IsFs8 => InstrumentIndex == 1;
    public string InstrumentText => IsFs8 ? "FS-8" : "FS-4";
    public string PinholeText => PinholeIndex == 1 ? WavelengthCalibrationViewModel.SmallPinhole : WavelengthCalibrationViewModel.StandardPinhole;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(CancelCommand))]
    private bool _isRunning;
    public bool IsIdle => !IsRunning;

    [ObservableProperty] private string _stepTitle = "";
    [ObservableProperty] private string _instruction = "";
    /// <summary>A highlighted warning above the instruction (e.g. the clean-wafer warning); empty = none.</summary>
    [ObservableProperty] private string _warning = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _showSetup;
    [ObservableProperty] private bool _showAlignment;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum = 1;
    [ObservableProperty] private bool _progressIndeterminate;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(PrimaryCommand))] private bool _waitingForOperator;
    [ObservableProperty] private string _primaryText = "Continue";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(PrimaryCommand))] private bool _primaryEnabled = true;

    /// <summary>The alignment gate while an alignment step shows (±0.02 AlignX/AlignY, signal ≥ 1).</summary>
    [ObservableProperty] private AlignmentGateViewModel? _gate;

    /// <summary>The measurement view model the alignment graphic binds to.</summary>
    public MeasurementViewModel Measurement => AppServices.MeasurementViewModel;

    /// <summary>The production-history record of the current (or last) run.</summary>
    public string? RecordId { get; private set; }

    /// <summary>Raised when the run's record changed (the view re-renders the results).</summary>
    public event Action? RecordChanged;

    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _operator;
    private WavelengthCalibrationViewModel? _spec;

    // ---- commands ----

    private bool CanStart() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (IsRunning) return;
        IsRunning = true;
        _cts = new CancellationTokenSource();
        try { await RunAsync(_cts.Token); }
        finally
        {
            IsRunning = false;
            WaitingForOperator = false;
            ShowAlignment = false;
            ShowProgress = false;
            Gate?.Detach();
            Gate = null;
            if (_spec != null) { try { await _spec.CleanupAsync(); } catch { } _spec = null; }
            try { await Measurement.StopAlignmentIfActiveAsync(); } catch { }
        }
    }

    private bool CanPrimary() => WaitingForOperator && PrimaryEnabled;

    private long _waitStarted;   // Environment.TickCount64 when the current wait for the operator began

    [RelayCommand(CanExecute = nameof(CanPrimary))]
    private void Primary()
    {
        // The second click of a double-click must not answer the prompt that follows at once (e.g. skip the clean-wafer warning).
        if (Environment.TickCount64 - _waitStarted < 500) return;
        _operator?.TrySetResult(true);
    }

    private bool CanCancel() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync()
    {
        if (!await AskAsync("Cancel the Wavelength Calibration?",
                "The procedure stops here. The instrument may be left part-calibrated, so measuring is disabled " +
                "(\"Calibration Required\") until it is completed or a System Calibration succeeds. Everything recorded " +
                "so far stays in the production history.", "Cancel the procedure", "Keep going"))
            return;
        _cts?.Cancel();
        _operator?.TrySetCanceled();
    }

    // ---- the run ----

    private async Task RunAsync(CancellationToken ct)
    {
        Simulated = AppServices.Instrument.UseSimulation;
        // The unit connected when it starts: its record and its Calibration Required flag, whatever is connected later.
        string unit = _unit = ConnectedUnit.Name;
        _host = _fs.Host;
        WvlProcStep current = WvlProcStep.Setup;
        foreach (var s in Steps) s.Status = SetupStepStatus.Pending;
        RecordId = null;
        try
        {
            // 0) Setup checks.
            current = Begin(WvlProcStep.Setup);
            if (!(_fs.ConnectionState == FsConnectionState.Connected)) throw new ProcedureError("The instrument is not connected. Connect it on the Measurement panel first.");
            var info = _fs.Api2Info;
            int[] needed = { 140, 141, 142, 150, 151, 155, 156, 157 };
            if (info == null || needed.Any(c => !info.Supports(c)))
                throw new ProcedureError($"The instrument's firmware ({info?.Firmware ?? "older than 9.x"}) does not support this procedure: " +
                                         "it needs firmware 9.01 or later (straight-through and System Calibration commands).");
            if (!info.HasPolarizerMotor) throw new ProcedureError("This instrument has no polarizer motor; the calibrations need it.");
            // The source waveplate rotator is R&D work, which stays out of the production history (user, 2026-11-25).
            if (info.HasSourceWaveplate)
                throw new ProcedureError("The source waveplate rotator is installed. This production procedure records every step in the " +
                                         "production history, and the waveplate work stays out of it: remove the rotator and restart " +
                                         "the instrument first. With the rotator in, calibrate the plate under Factory Setup ▸ " +
                                         "Instrument (FS-API) ▸ Status ▸ Source waveplate and run the System Calibration from the " +
                                         "Measurement panel; neither is recorded in the production history.");
            string modelPath = EnsureModelPath();
            var replaceIds = await AskReplaceAsync(unit);
            // A run of this unit left "In progress" (FS Studio was closed or stopped during it) ended there.
            foreach (var old in ProductionHistory.Records.Where(r => r.Procedure == Name && r.ProcedureStatus == "In progress"
                         && r.Simulated == Simulated && string.Equals(r.Unit, unit, StringComparison.OrdinalIgnoreCase)))
                ProductionHistory.Update(old.Id, r => r.ProcedureStatus = "Cancelled");
            var record = new ProductionRecord
            {
                Unit = unit, Instrument = InstrumentText, Pinhole = PinholeText, Date = DateTime.Now,
                Source = Name + " procedure" + (Simulated ? " (simulated)" : ""), Procedure = Name,
                ProcedureStatus = "In progress", Stages = new(),
                // A simulated run is kept for review but never becomes a production reference.
                Simulated = Simulated, IncludeInReference = !Simulated,
            };
            ProductionHistory.Add(record);
            RecordId = record.Id;
            // Set from the start, so closing FS Studio or a crash mid-run can't leave a part-calibrated unit measurable;
            // completion clears it. The flag is keyed to the address: a simulated run must not lock out the real unit.
            if (!Simulated) CalibrationRequired.Set(unit, "Wavelength Calibration in progress");
            RecordChanged?.Invoke();
            Done(current);

            // 1) Spectrometer calibration.
            current = Begin(WvlProcStep.FiberSetup);
            await WaitAsync("Mount the system straight-through using the fiber-coupled detector mount. Connect the fiber to " +
                            "the spectrometer and plug the spectrometer in.", "OK", ct);
            if (!Simulated) await OpenSpectrometerAsync(ct);
            Done(current);

            current = Begin(WvlProcStep.LightCheck);
            await LightCheckAsync(ct);
            Done(current);

            current = Begin(WvlProcStep.SpectrometerCal);
            var spectrometerLeds = await SpectrometerCalAsync(unit, replaceIds, ct);
            Done(current);

            // 2) Straight-through calibration.
            current = Begin(WvlProcStep.DetectorSetup);
            await WaitAsync("Remove the fiber-coupled detector mount and mount the ellipsometer detector unit in " +
                            "straight-through mode.", "Continue", ct);
            Done(current);

            current = Begin(WvlProcStep.StraightThrough);
            await StraightThroughAsync(ct);
            Done(current);

            // 3) System Calibration.
            current = Begin(WvlProcStep.OffSampleSetup);
            await WaitAsync("Mount the source and detector units in off-sample mode.", "Continue", ct);
            Done(current);

            current = Begin(WvlProcStep.SystemCal);
            await SystemCalAsync(CalStageKind.SystemCal, "Mount a calibration sample (a clean native oxide on Si wafer).", ct);
            Done(current);

            // 4) Thermal-oxide pads and the wavelength-cal fit.
            current = Begin(WvlProcStep.PadMeasure);
            var pads = await MeasurePadsAsync(spectrometerLeds, ct);
            Done(current);

            current = Begin(WvlProcStep.WvlFit);
            await WavelengthFitAsync(pads, modelPath, spectrometerLeds, ct);
            Done(current);

            // 5) Final System Calibration.
            current = Begin(WvlProcStep.FinalCal);
            await SystemCalAsync(CalStageKind.FinalSystemCal, "Load the calibration wafer.", ct);
            Done(current);

            current = Begin(WvlProcStep.Summary);
            Update(r => r.ProcedureStatus = "Completed");
            if (!Simulated) CalibrationRequired.Clear(unit, "Wavelength Calibration completed");
            Done(current);
            Show("Wavelength Calibration complete",
                 "Every step's results are in the production history (Factory Setup ▸ Production History). " +
                 "Values over a limit or outside the production limits are shown in red.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProcedureError)
        {
            bool cancelled = ex is OperationCanceledException;
            Mark(current, SetupStepStatus.Failed);
            string why = cancelled ? $"Cancelled at: {Steps.First(s => s.Step == current).Title}." : ex.Message;
            AppLog.Warn($"Wavelength Calibration {(cancelled ? "cancelled" : "stopped")}: {why}");
            // (Not when another instrument is connected now: its work isn't this run's.)
            try { if (_fs.ConnectionState == FsConnectionState.Connected && IsSameUnit()) await _fs.AbortAsync(); } catch { }
            if (RecordId != null)
            {
                Update(r =>
                {
                    r.ProcedureStatus = "Cancelled";
                    r.Stages ??= new();
                    string kind = StageKindOf(current), note = cancelled ? "cancelled" : why;
                    // The step already recorded its values (its stage is the last, e.g. Cancel at its check prompt): mark that one
                    // rather than add an empty one, which would hide them (the history shows a step's latest record).
                    if (r.Stages.LastOrDefault() is { } done && done.Kind == kind)
                    {
                        done.Cancelled = true;
                        done.Note = string.IsNullOrEmpty(done.Note) ? note : $"{done.Note}; {note}";
                    }
                    else r.Stages.Add(new CalStage { Kind = kind, Time = DateTime.Now, Cancelled = true, Note = note });
                });
                // The flag is keyed to the instrument's address: a simulated run must not lock out the real unit.
                if (!Simulated)
                    CalibrationRequired.Set(unit, $"Wavelength Calibration {(cancelled ? "cancelled" : "stopped")} — {why}");
            }
            Show(cancelled ? "Wavelength Calibration cancelled" : "Wavelength Calibration stopped",
                 why + (RecordId != null && !Simulated ? "\n\nMeasuring is disabled (\"Calibration Required\") until the procedure is completed " +
                                           "or a System Calibration succeeds." : ""));
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength Calibration failed", ex);
            Mark(current, SetupStepStatus.Failed);
            if (RecordId != null)
            {
                Update(r => r.ProcedureStatus = "Cancelled");
                if (!Simulated) CalibrationRequired.Set(unit, $"Wavelength Calibration failed — {ex.Message}");
            }
            Show("Wavelength Calibration failed", ex.Message);
        }
    }

    // ---- steps ----

    private async Task OpenSpectrometerAsync(CancellationToken ct)
    {
        _spec = new WavelengthCalibrationViewModel();
        await _spec.InitializeAsync();
        while (!_spec.SpectrometerReady)
        {
            ct.ThrowIfCancellationRequested();
            if (!await AskAsync("Spectrometer not found",
                    "The StellarNet spectrometer is not connected (or its driver is not installed). Check the USB cable, then Retry.",
                    "Retry", "Cancel the procedure"))
                throw new OperationCanceledException();
            await _spec.OpenSpectrometerAsync();
        }
        await _spec.ConfigureForProcedureAsync(IsFs8, PinholeIndex == 1);
    }

    private async Task LightCheckAsync(CancellationToken ct)
    {
        while (true)
        {
            ProgressStep("Checking that the LEDs are lit…");
            int expected = IsFs8 ? 8 : 4, lit;
            string litText;
            if (Simulated) { lit = expected; litText = "(simulated)"; }
            else
            {
                var r = await _spec!.CheckLightAsync(ct);
                lit = r.Lit;
                litText = r.LitNm.Length > 0 ? string.Join(", ", r.LitNm.Select(p => $"{p:0}")) + " nm" : "none";
            }
            ShowProgress = false;
            if (lit == expected)
            {
                Detail = $"{lit} LEDs lit ({litText}).";
                return;
            }
            string msg = lit == 0
                ? "The spectrometer sees no light from the instrument. Check the fiber, the fiber-coupled detector mount and that the instrument is on."
                : $"The spectrometer sees {lit} LED(s) lit ({litText}), but an {InstrumentText} has {expected}. Check the system type chosen " +
                  "at the start, the fiber and the mount.";
            if (!await AskAsync("Light check failed", msg, "Retry", "Cancel the procedure")) throw new ProcedureError(msg);
        }
    }

    /// <summary>The spectrometer calibration, its production check and the send. Returns the 9 values per LED
    /// (P Amp W E_L E_R E_L2 E_R2 S Err) — the Amp and Err the final lineshapes carry.</summary>
    private async Task<List<double[]>> SpectrometerCalAsync(string unit, List<string> replaceIds, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ProgressStep("Calibrating the LED lineshapes with the spectrometer…");
            List<double[]> leds;
            ProductionCheck.CheckResult check;
            if (Simulated)
            {
                await Task.Delay(1500, ct);
                leds = SimulatedSpectrometerLeds();
                check = ProductionCheck.Check(unit, new ProductionCheck.CalRun(unit, leds.ToArray()),
                    ProductionHistory.Records.Where(r => r.Id != RecordId), DateTime.Now);
            }
            else
            {
                if (!_spec!.SpectrometerReady)
                {
                    await _spec.OpenSpectrometerAsync();
                    if (_spec.SpectrometerReady) await _spec.ConfigureForProcedureAsync(IsFs8, PinholeIndex == 1);
                }
                _spec.ProcedureRecordId = RecordId;
                _spec.ProcedureReplaceIds = replaceIds;
                await _spec.RunCalibrationCommand.ExecuteAsync(null);
                ct.ThrowIfCancellationRequested();
                ShowProgress = false;
                if (_spec.Results.Count != (IsFs8 ? 8 : 4))
                {
                    if (await AskAsync("Spectrometer calibration failed", _spec.StatusText, "Retry", "Cancel the procedure")) continue;
                    throw new ProcedureError("The spectrometer calibration failed: " + _spec.StatusText);
                }
                leds = _spec.ResultLeds();
                check = _spec.CalCheck!;
            }
            ShowProgress = false;

            // Red values: the operator decides whether this calibration goes to the instrument.
            bool continued = false;
            if (check is { AnyOutside: true })
            {
                if (!await AskAsync("Beyond the production limits",
                        $"The spectrometer calibration has values outside the production limits ({ProductionAlarms.ToleranceText}):\n\n" +
                        $"{check.OutsideList}\n\nSend it to the instrument anyway and continue, or cancel the procedure?",
                        "Send anyway", "Cancel the procedure"))
                    throw new OperationCanceledException();
                continued = true;
            }

            // Send (the tool updates this run's record with the LEDs; Simulation: a dry run, recorded here). Never to another
            // instrument connected meanwhile.
            EnsureSameUnit();
            ProgressStep("Writing the LED lineshapes to the instrument…");
            if (Simulated)
            {
                await Task.Delay(500, ct);
                Update(r => { r.Leds = leds; r.Source = Name + " procedure (simulated)"; r.Check = check.Summary; });
                // Checked again, as the stand-alone tool's send does: a simulated run never deletes a real record.
                foreach (var old in ProductionHistory.Records.Where(r => replaceIds.Contains(r.Id) && r.Simulated
                             && string.Equals(r.Unit, unit, StringComparison.OrdinalIgnoreCase)
                             && r.InstrumentType == InstrumentText && r.Pinhole == PinholeText))
                    ProductionHistory.Delete(old.Id);
            }
            else
            {
                _spec!.ConfirmAsync = (_, _, _, _) => Task.FromResult(true);   // already asked above
                await _spec.SendToInstrumentCommand.ExecuteAsync(null);
                if (_spec.LastSendOk != true)
                {
                    ShowProgress = false;
                    if (await AskAsync("Lineshapes NOT written", _spec.StatusText, "Try again", "Cancel the procedure")) continue;
                    throw new ProcedureError("The LED lineshapes could not be written to the instrument: " + _spec.StatusText);
                }
            }
            ShowProgress = false;
            AddStage(new CalStage
            {
                Kind = CalStageKind.SpectrometerCal, Time = DateTime.Now, Alarm = check.AnyOutside, Continued = continued,
                Report = check.Summary,
            });
            Detail = (Simulated ? "Spectrometer calibration: simulated (not written to an instrument)." : "Spectrometer calibration written to the instrument.")
                     + $" Production check: {check.Summary}.";

            if (_spec != null) { await _spec.CleanupAsync(); _spec = null; }
            return leds;
        }
    }

    private static readonly string[] SetPrompts =
    {
        "Mount the waveplate in position A, then press OK.",
        "Move the waveplate to position B, then press OK.",
        "Move the waveplate to position C, then press OK.",
        "Move the waveplate to position D, then press OK.",
        "Remove the waveplate, then press OK.",
    };

    private async Task StraightThroughAsync(CancellationToken ct)
    {
        while (true)
        {
            var status = await _fs.StartStraightThroughCalibrationAsync(ct);
            // Busy with a straight-through calibration waiting for the operator: one an earlier run left when it lost contact (a
            // fresh connection no longer aborts it), which keeps the instrument busy for good. Abort it, wait for it to end and
            // start once more. (Only one started over FS-API reads as running here: the web page's own never does.)
            if (status == FsApiStatus.Busy && await _fs.GetStraightThroughCalibrationAsync(ct) is { State: FsSystemCalState.Running, Waiting: true })
            {
                AppLog.Warn("Wavelength Calibration: a straight-through calibration was left waiting on the instrument; aborting it.");
                ProgressStep("Stopping a straight-through calibration left waiting on the instrument…");
                await _fs.AbortAsync(ct);
                // It ends within seconds (the saved calibration is reloaded, the polarizer may home again).
                for (int i = 0; i < 30; i++)
                {
                    await Task.Delay(1000, ct);
                    if (await _fs.GetStraightThroughCalibrationAsync(ct) is { State: not FsSystemCalState.Running }) break;
                }
                ShowProgress = false;
                status = await _fs.StartStraightThroughCalibrationAsync(ct);
            }
            if (status != FsApiStatus.Ok)
            {
                string msg = status == FsApiStatus.Busy ? "The instrument is busy (measuring or calibrating)." : $"The instrument did not start it ({status}).";
                if (await AskAsync("Straight-through calibration not started", msg, "Retry", "Cancel the procedure")) continue;
                throw new ProcedureError("The straight-through calibration did not start: " + msg);
            }

            FsStraightThroughCalStatus? s = null;
            bool aborted = false, abortReached = false;
            DateTime? lostSince = null;
            while (true)
            {
                if (ct.IsCancellationRequested) aborted = true;
                // Abort on the instrument (true: it was running, so it stops); one that didn't reach it is sent again once the
                // instrument answers.
                if (aborted && !abortReached && lostSince == null) abortReached = await _fs.AbortAsync() is true;
                await Task.Delay(1000);
                var reply = await _fs.GetStraightThroughCalibrationAsync();
                if (reply == null)
                {
                    // Lost contact (FS Studio's automatic reconnect may resume it): cancelled a minute after a Cancel, else
                    // stopped after the lost-contact limit.
                    lostSince ??= DateTime.UtcNow;
                    if (aborted && DateTime.UtcNow - lostSince > TimeSpan.FromSeconds(60)) throw new OperationCanceledException();
                    if (DateTime.UtcNow - lostSince > SystemCalRunner.ContactLostAfter)
                        throw new ProcedureError("The connection to the instrument was lost during the straight-through calibration. " +
                                                 "Reconnect, then start the procedure again.");
                    continue;
                }
                lostSince = null;
                s = reply;
                if (s.State != FsSystemCalState.Running) break;
                if (s.Waiting && !aborted)
                {
                    ShowProgress = false;
                    await WaitAsync(SetPrompts[Math.Clamp(s.Set, 0, 4)], "OK", ct);
                    if (await _fs.StraightThroughCalibrationNextAsync() != true)
                        AppLog.Warn("Straight-through calibration: the instrument did not accept Next.");
                    continue;
                }
                // Progress: home cal, 5 sets × NP positions, then the fit.
                int np = Math.Max(1, s.Positions);
                double max = 2 + 5 * np + 9;
                double value = s.Step < 0 ? 1 : s.Set >= 5 ? 2 + 5 * np + FitProgress(s.StepText) : 2 + s.Step + 0.5;
                string text = s.Step < 0 ? "Calibrating the polarizer home position…"
                    : s.Set >= 5 ? "Fitting the straight-through calibration…"
                    : $"Acquiring: {(s.Set < 4 ? $"waveplate {(char)('A' + s.Set)}" : "no waveplate")}, polarizer position {s.Step % np + 1} of {np}…";
                Progress(value, max, text);
            }
            ShowProgress = false;
            if (aborted || s == null) throw new OperationCanceledException();

            var values = new Dictionary<string, double>();
            if (s.FitDiff is { } fd) values[CalStageKind.FitDiff] = fd;
            values["Overloads"] = s.Overloads;
            values["AlignX"] = s.AlignX;
            values["AlignY"] = s.AlignY;
            for (int i = 0; i < s.FitDiffPerWavelength.Count; i++) values[$"RMSE LED{i + 1}"] = s.FitDiffPerWavelength[i];
            var stage = new CalStage
            {
                Kind = CalStageKind.StraightThrough, Time = DateTime.Now, Values = values,
                Report = SystemCalRunner.Clean(s.Result), Failed = s.State != FsSystemCalState.Succeeded,
            };
            if (s.State == FsSystemCalState.Cancelled) throw new OperationCanceledException();
            await CheckStageAsync(stage, ct);
            return;
        }
    }

    private static double FitProgress(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"(pre-)?fit iteration (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return 0.5;
        int n = int.Parse(m.Groups[2].Value);
        return m.Groups[1].Success ? 2 * (1 - Math.Exp(-n / 4.0)) : 2 + Math.Min(n - 0.5, 7);
    }

    /// <summary>The clean-wafer warning, alignment to ±0.02, then System Calibration (repeated after alignment when
    /// the instrument's own check refuses to start).</summary>
    private async Task SystemCalAsync(string kind, string mountText, CancellationToken ct)
    {
        Warning = "A clean calibration wafer must be loaded. Contamination or a thick native oxide degrades the calibration.";
        await WaitAsync(mountText + " Press Continue when it is mounted.", "Continue", ct);
        Warning = "";
        string? alignNote = null;
        while (true)
        {
            await AlignAsync("Align the sample: adjust until AlignX and AlignY are both within ±0.02, then press Continue.",
                             "Continue", alignNote, ct);
            ProgressStep("System Calibration…");
            var progress = new Progress<SystemCalProgress>(p => Progress(p.Value, p.Maximum, p.Text));
            var o = await SystemCalRunner.RunAsync(_fs, progress, ct);
            if (o.Started) AppServices.Measurement.ForgetInstrumentGrid();   // Real Time measures its grid again
            ShowProgress = false;
            if (!o.Started)
            {
                ct.ThrowIfCancellationRequested();   // cancelled before it started
                alignNote = o.StartFailure;
                continue;
            }
            // Outcome unknown (the instrument may have finished and saved it): the run can't go on from here.
            if (o.ContactLost) throw new ProcedureError(SystemCalRunner.ContactLostText);
            if (o.State == FsSystemCalState.Cancelled) throw new OperationCanceledException();
            var stage = new CalStage
            {
                Kind = kind, Time = DateTime.Now, Values = o.StageValues(), Report = o.Report, Failed = !o.Succeeded,
            };
            await CheckStageAsync(stage, ct);
            if (o.Succeeded && kind == CalStageKind.FinalSystemCal)
                Detail = $"Final System Calibration succeeded (RMSE {o.SystemFitDiff * 1000:0.000}).";
            return;
        }
    }

    private async Task<List<EllipsometryData>> MeasurePadsAsync(List<double[]> spectrometerLeds, CancellationToken ct)
    {
        await WaitAsync("Mount the thermal-oxide pad sample (1–5 µm pads) with the 3 µm pad under the beam. Press Proceed when it is mounted.",
                        "Proceed", ct);
        await AlignAsync("Align on the 3 µm pad: adjust until AlignX and AlignY are both within ±0.02, then press OK.", "OK", null, ct);

        string runDir = RunFolder();
        var pads = new List<EllipsometryData>();
        var sim = Simulated ? new PadSimulator(spectrometerLeds) : null;
        for (int i = 0; i < WvlCalModel.PadNames.Length; i++)
        {
            string pad = WvlCalModel.PadNames[i];
            await WaitAsync($"Move to the {pad} pad, then press OK to measure it.", "OK", ct);
            while (true)
            {
                ProgressStep($"Measuring the {pad} pad…");
                EllipsometryData? data = null;
                string? error = null;
                try
                {
                    if (sim != null)
                    {
                        await Task.Delay(800, ct);
                        data = sim.Measure(i);
                        File.WriteAllText(Path.Combine(runDir, $"Pad {pad.Replace("µm", "um")}.txt"), DataWriter.ToFilmSenseData(data));
                    }
                    else if (!await _fs.SingleMeasurementAsync(ct)) error = "The instrument did not complete the measurement.";
                    else if (await _fs.SaveSingleMeasurementExternalAsync(ct) is not { Length: > 0 } bytes) error = "The instrument did not return the measured data.";
                    else
                    {
                        File.WriteAllBytes(Path.Combine(runDir, $"Pad {pad.Replace("µm", "um")}.txt"), bytes);
                        data = FsDataParser.OpenText(Encoding.UTF8.GetString(bytes));
                        if (data?.LedLineshapes is not { Count: > 0 }) error = "The measured data carries no LED lineshapes.";
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { error = ex.Message; }
                ShowProgress = false;
                if (error == null && data != null) { pads.Add(data); break; }
                if (!await AskAsync($"Measuring the {pad} pad failed", error ?? "No data.", "Retry", "Cancel the procedure"))
                    throw new ProcedureError($"Measuring the {pad} pad failed: {error}");
            }
        }
        Detail = $"Measured the {pads.Count} pads; data saved in {runDir}.";
        return pads;
    }

    private async Task WavelengthFitAsync(List<EllipsometryData> pads, string modelPath, List<double[]> spectrometerLeds, CancellationToken ct)
    {
        ProgressStep("Loading the wavelength-cal model…");
        var model = WvlCalModel.Load(modelPath);
        int film = WvlCalModel.FilmLayer(model);
        int ledCount = pads[0].Wavelengths.Length;
        var terms = WvlCalProcedureSettings.Terms(ledCount);

        // The pads must have been measured with the lineshapes just calibrated (the instrument applies a new
        // WvlCal at the start of each measurement): if not, the operator decides (CheckStageAsync).
        string? note = null;
        var header = pads[0].LedLineshapes!;
        if (header.Count == spectrometerLeds.Count
            && header.Select((l, i) => Math.Abs(l.P - spectrometerLeds[i][ProductionCheck.FEn])).Max() > 0.05)
            note = "the pads' data carry LED lineshapes that differ from the spectrometer calibration";

        var progress = new Progress<string>(t => { ProgressText = t; });
        ProgressIndeterminate = true;
        WvlCalFitResult r;
        try
        {
            r = await Task.Run(() => WvlCalFit.Run(pads, model, film, WvlCalProcedureSettings.PadStartNm, terms, progress, ct), ct);
        }
        finally
        {
            ProgressIndeterminate = false;
            ShowProgress = false;
        }

        // Final lineshapes = fitted shape + the spectrometer's Amp and Err.
        var final = r.FinalLineshapes.Select((s, i) => new[]
        {
            s.P, spectrometerLeds[i][ProductionCheck.FAmp], s.W, s.E_L, s.E_R, s.E_L2, s.E_R2, s.S, spectrometerLeds[i][ProductionCheck.FErr],
        }).ToList();
        var values = new Dictionary<string, double>
        {
            [CalStageKind.PlainFitDiff] = r.PlainFitDiff / 1000.0,
            [CalStageKind.LineshapeFitDiff] = r.LineshapeFitDiff / 1000.0,
        };
        for (int i = 0; i < r.FinalThickness.Length; i++) values[$"Thickness {WvlCalModel.PadNames[i]} (nm)"] = r.FinalThickness[i];
        foreach (var (term, change) in r.Changes) values[$"Δ{term.Label}"] = change;
        var stage = new CalStage
        {
            Kind = CalStageKind.WvlModelFit, Time = DateTime.Now, Values = values, Note = note,
            Report = $"Model: {Path.GetFileName(modelPath)}; {terms.Count} lineshape values fitted.",
        };
        await CheckStageAsync(stage, ct, note == null ? null
            : note + " (the instrument may not be using it, so the final lineshapes would mix the two)");

        // Write the final lineshapes to the instrument and the run folder.
        ProgressStep("Writing the final LED lineshapes to the instrument…");
        bool ok = true;
        if (!Simulated)
        {
            var fits = final.Select(v => new LedFitResult(
                new LedLineshape { P = v[0], W = v[2], E_L = v[3], E_R = v[4], E_L2 = v[5], E_R2 = v[6], S = v[7] },
                v[1], 0, true, null, v[8])).ToList();
            while (!(ok = await _fs.SendLedLineshapesAsync(fits, ct)))
            {
                ShowProgress = false;
                if (!await AskAsync("Final lineshapes NOT written", (_fs.LastCalError ?? "The instrument did not acknowledge them.").Trim(),
                        "Try again", "Cancel the procedure"))
                    throw new ProcedureError("The final LED lineshapes could not be written to the instrument.");
                ProgressStep("Writing the final LED lineshapes to the instrument…");
            }
            AppServices.Measurement.ForgetInstrumentGrid();   // new LED peaks: Real Time measures its grid again
        }
        ShowProgress = false;
        WriteFinalWvlCal(final);
        Update(rec => rec.FinalLeds = final);
        Detail = $"Wavelength-cal fit: RMSE {r.PlainFitDiff:0.000} → {r.LineshapeFitDiff:0.000} with {terms.Count} lineshape values fitted. " +
                 (Simulated ? "Final lineshapes: simulated (not written to an instrument)." : "Final lineshapes written to the instrument.");
    }

    // ---- checks and the Continue / Cancel rule ----

    /// <summary>Records <paramref name="stage"/> with its limit and production-check result. Over the limit, failed, outside the
    /// production limits or with another <paramref name="problem"/>: the operator chooses Continue or Cancel (Cancel throws).</summary>
    private async Task CheckStageAsync(CalStage stage, CancellationToken ct, string? problem = null)
    {
        ct.ThrowIfCancellationRequested();
        EnsureSameUnit();   // the result is the connected instrument's: recorded only as this run's unit
        stage.Limit = ProductionAlarms.Limit(stage.Kind);
        string? limited = Views.Panels.ProductionTables.LimitedValue(stage);
        stage.OverLimit = stage.Limit is { } lim && limited != null && stage.Values.TryGetValue(limited, out double v)
                          && double.IsFinite(v) && v > lim;
        // A value that isn't a number (e.g. from an acquisition with no signal) is a problem of its own, also when there are too
        // few other systems for a production check. Saving the history leaves it out, so the note says what was there.
        var invalid = stage.Values.Where(p => !double.IsFinite(p.Value)).Select(p => p.Key).ToList();
        string? invalidText = invalid.Count > 0 ? "no valid number for " + string.Join(", ", invalid) : null;
        if (invalidText != null) stage.Note = string.IsNullOrEmpty(stage.Note) ? invalidText : $"{stage.Note}; {invalidText}";

        var rec = ProductionHistory.Records.FirstOrDefault(r => r.Id == RecordId);
        var checks = rec != null ? ProductionCheck.CheckStage(rec, stage, ProductionHistory.Records) : new();
        string outside = ProductionCheck.OutsideList(checks.Where(c => double.IsFinite(c.Value)));   // the others: invalidText
        stage.Alarm = outside.Length > 0;

        var problems = new List<string>();
        if (stage.Failed) problems.Add("the instrument reports it FAILED" + (string.IsNullOrWhiteSpace(stage.Report) ? "" : $" ({stage.Report.Replace('\n', ' ')})"));
        if (stage.OverLimit && limited != null)
            problems.Add($"{limited} {stage.Values[limited] * 1000:0.000} is over the limit {stage.Limit * 1000:0.###} (×1000)");
        if (stage.Alarm) problems.Add($"outside the production limits ({ProductionAlarms.ToleranceText}): {outside}");
        if (invalidText != null) problems.Add(invalidText);
        if (problem != null) problems.Add(problem);

        if (problems.Count > 0)
        {
            string title = CalStageKind.Short(stage.Kind);
            if (!await AskAsync($"{title}: check the result",
                    $"{stage.Kind}: {string.Join("; ", problems)}.\n\nContinue the procedure anyway, or cancel it?",
                    "Continue", "Cancel the procedure"))
            {
                stage.Cancelled = true;
                AddStage(stage);
                throw new OperationCanceledException();
            }
            stage.Continued = true;
        }
        AddStage(stage);
        string summary = limited != null && stage.Values.TryGetValue(limited, out double x)
            ? $"{CalStageKind.Short(stage.Kind)}: {limited} {x * 1000:0.000}" + (stage.Limit is { } l ? $" (limit {l * 1000:0.###})" : "")
            : CalStageKind.Short(stage.Kind);
        Detail = summary + (problems.Count > 0 ? " — continued anyway." : " ✓");
    }

    // ---- helpers ----

    /// <summary>This run is simulated: read once when it starts, so switching Simulation meanwhile can't mix real and simulated
    /// records (each step checks that it wasn't switched, <see cref="Begin"/>).</summary>
    private bool Simulated { get; set; }

    /// <summary>The unit this run calibrates (connected when it started), and the address its connection dialed.</summary>
    private string _unit = "", _host = "";

    // Connecting to another instrument changes both the unit's name (the saved address) and the dialed address. Only one changes
    // when the address is edited in Options (the connection stays) or this unit is dialed again as name.local.
    private bool IsSameUnit() => string.Equals(ConnectedUnit.Name, _unit, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(_fs.Host, _host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Stops the run when another instrument was connected meanwhile: what follows would drive it, and be recorded, as
    /// this run's unit. Checked at every step, after every operator wait and before results are recorded or sent.</summary>
    private void EnsureSameUnit()
    {
        if (!IsSameUnit())
            throw new ProcedureError($"The connection was switched to {ConnectedUnit.Name} during the procedure. Connect to {_unit} and start it again.");
    }

    private WvlProcStep Begin(WvlProcStep step)
    {
        // Steps after a Simulation switch would talk to the other instrument while recording as this run.
        if (AppServices.Instrument.UseSimulation != Simulated)
            throw new ProcedureError($"Simulation was switched {(Simulated ? "off" : "on")} during the procedure. Start it again.");
        EnsureSameUnit();
        Mark(step, SetupStepStatus.Current);
        StepTitle = Steps.First(s => s.Step == step).Title;
        Warning = "";
        ShowSetup = false;
        return step;
    }

    private void Done(WvlProcStep step) => Mark(step, SetupStepStatus.Passed);

    private void Mark(WvlProcStep step, SetupStepStatus status)
    {
        var item = Steps.FirstOrDefault(s => s.Step == step);
        if (item != null) item.Status = status;
    }

    private static string StageKindOf(WvlProcStep step) => step switch
    {
        WvlProcStep.Setup or WvlProcStep.FiberSetup or WvlProcStep.LightCheck or WvlProcStep.SpectrometerCal => CalStageKind.SpectrometerCal,
        WvlProcStep.DetectorSetup or WvlProcStep.StraightThrough => CalStageKind.StraightThrough,
        WvlProcStep.OffSampleSetup or WvlProcStep.SystemCal => CalStageKind.SystemCal,
        WvlProcStep.PadMeasure or WvlProcStep.WvlFit => CalStageKind.WvlModelFit,
        _ => CalStageKind.FinalSystemCal,
    };

    private void ShowSetupScreen()
    {
        StepTitle = "Wavelength Calibration";
        Instruction = "Choose the system type and pinhole, then press Start. The procedure calibrates the LED lineshapes with the " +
                      "spectrometer, runs the straight-through calibration and System Calibration, fits the thermal-oxide pads " +
                      "to refine the lineshapes, and finishes with a final System Calibration. Every result is recorded in " +
                      "the production history.";
        ShowSetup = true;
    }

    /// <summary>Shows an instruction with the primary button and waits for it (Cancel throws).</summary>
    private async Task WaitAsync(string instruction, string primary, CancellationToken ct)
    {
        Instruction = instruction;
        PrimaryText = primary;
        PrimaryEnabled = true;
        ShowProgress = false;
        await WaitForOperatorAsync(ct);
    }

    private async Task WaitForOperatorAsync(CancellationToken ct)
    {
        _operator = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waitStarted = Environment.TickCount64;
        WaitingForOperator = true;
        PrimaryCommand.NotifyCanExecuteChanged();
        try
        {
            using (ct.Register(() => _operator.TrySetCanceled()))
                await _operator.Task;
            EnsureSameUnit();   // the operator may have connected to another instrument meanwhile
        }
        finally
        {
            WaitingForOperator = false;
        }
    }

    /// <summary>Live alignment with the ±0.02 gate; the primary button enables once aligned.</summary>
    private async Task AlignAsync(string instruction, string primary, string? note, CancellationToken ct)
    {
        var meas = Measurement;
        Gate?.Detach();
        Gate = new AlignmentGateViewModel(meas, "Aligned. Press " + primary + ".");
        void Sync() => PrimaryEnabled = Gate?.AlignmentOk == true;
        Gate.Changed += (_, _) => Sync();
        Instruction = instruction;
        Detail = note ?? "";
        PrimaryText = primary;
        ShowAlignment = true;
        meas.IsAligning = true;
        Sync();
        try
        {
            await WaitForOperatorAsync(ct);
        }
        finally
        {
            ShowAlignment = false;
            Gate?.Detach();
            Gate = null;
            PrimaryEnabled = true;
            await meas.StopAlignmentIfActiveAsync();
        }
    }

    private void ProgressStep(string text)
    {
        ShowProgress = true;
        ProgressIndeterminate = true;
        ProgressText = text;
    }

    private void Progress(double value, double max, string text)
    {
        ShowProgress = true;
        ProgressIndeterminate = false;
        ProgressMaximum = max;
        ProgressValue = value;
        ProgressText = text;
    }

    private void Show(string title, string text)
    {
        StepTitle = title;
        Instruction = text;
        ShowProgress = false;
        ShowAlignment = false;
        ShowSetup = true;   // Start again
    }

    private void AddStage(CalStage stage) => Update(r => { r.Stages ??= new(); r.Stages.Add(stage); });

    private void Update(Action<ProductionRecord> change)
    {
        if (RecordId == null) return;
        try
        {
            if (!ProductionHistory.Update(RecordId, change))
                AppLog.Warn("Wavelength Calibration: the run's production-history record is gone (deleted meanwhile).");
        }
        catch (Exception ex) { AppLog.Error("Wavelength Calibration: updating the production history failed", ex); }
        RecordChanged?.Invoke();
    }

    /// <summary>The model file in use; the converted FS-1 model is written on first use.</summary>
    private static string EnsureModelPath()
    {
        string path = WvlCalProcedureSettings.ModelPath;
        if (File.Exists(path)) return path;
        if (string.Equals(path, WvlCalModel.DefaultPath, StringComparison.OrdinalIgnoreCase)) return WvlCalModel.EnsureDefaultFile();
        throw new ProcedureError($"The wavelength-cal model file is missing: {path}. Choose it in Procedure settings.");
    }

    /// <summary>The run's folder: the spectrometer calibration's run folder, else a new one.</summary>
    private string RunFolder()
    {
        var rec = ProductionHistory.Records.FirstOrDefault(r => r.Id == RecordId);
        if (rec?.SourceFile is { } dir && Directory.Exists(dir)) return dir;
        string unitDir = Path.Combine(WvlCalArchive.ArchiveRoot, _unit);
        string run = WvlCalArchive.NewRunFolder(unitDir, DateTime.Now, continuous: false);
        Directory.CreateDirectory(run);
        Update(r => r.SourceFile ??= run);
        return run;
    }

    /// <summary>WvlCal final.txt in the run folder: the same 10 columns as WvlCal.txt (P W E_L E_R Amp Err E_L2 E_R2 S FitDiff).</summary>
    private void WriteFinalWvlCal(List<double[]> final)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var v in final)
                sb.Append(v[0].ToString("F5", Ci)).Append('\t').Append(v[2].ToString("F5", Ci)).Append('\t')
                  .Append(v[3].ToString("F5", Ci)).Append('\t').Append(v[4].ToString("F5", Ci)).Append('\t')
                  .Append(v[1].ToString("F2", Ci)).Append('\t').Append(v[8].ToString("F6", Ci)).Append('\t')
                  .Append(v[5].ToString("F5", Ci)).Append('\t').Append(v[6].ToString("F5", Ci)).Append('\t')
                  .Append(v[7].ToString("F5", Ci)).Append('\t').Append((v[8] * 1000).ToString("F4", Ci)).Append("\r\n");
            File.WriteAllText(Path.Combine(RunFolder(), "WvlCal final.txt"), sb.ToString());
        }
        catch (Exception ex) { AppLog.Error("Wavelength Calibration: writing WvlCal final.txt failed", ex); }
    }

    /// <summary>The 14-day replace question, asked once at the start (the records are replaced when the new
    /// spectrometer calibration is sent).</summary>
    private async Task<List<string>> AskReplaceAsync(string unit)
    {
        // A simulated run replaces only simulated runs (the unit name is the last real instrument's), a real run only real ones.
        var recent = ProductionHistory.RecentSameConfig(unit, InstrumentText, PinholeText, DateTime.Now)
            .Where(r => r.Simulated == Simulated).ToList();
        if (recent.Count == 0) return new();
        var last = recent[0];
        int days = (int)(DateTime.Now - last.Date).TotalDays;
        string ago = days <= 0 ? "today" : days == 1 ? "yesterday" : $"{days} days ago";
        bool replace = await AskAsync(Simulated ? "Replace the recent simulated calibration?" : "Replace the recent calibration?",
            $"{unit} ({InstrumentText}, {PinholeText} pinhole) was already calibrated {ago} ({last.Date:yyyy-MM-dd HH:mm})" +
            (recent.Count > 1 ? $", and {recent.Count - 1} more time(s) in the last {ProductionHistory.ReplaceWindowDays} days" : "") +
            ".\n\nShould this calibration replace " + (recent.Count > 1 ? "those records" : "that record") + " in the production " +
            "history (e.g. the earlier calibration failed)? The replacement happens when the new spectrometer calibration is " +
            "sent; the earlier run files are kept.", "Replace", "Keep both");
        return replace ? recent.Select(r => r.Id).ToList() : new();
    }

    /// <summary>A two-button question (true = the primary button). Shown on the main window, so it works whether
    /// or not the procedure's view is open.</summary>
    public static async Task<bool> AskAsync(string title, string message, string primary, string close, int attempt = 0)
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root || attempt > 120) return false;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
                MaxHeight = 420,
            },
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception ex)
        {
            // Another dialog is already open: wait for it (up to a minute), then ask again.
            if (attempt == 0) AppLog.Warn($"Wavelength Calibration: dialog not shown ({ex.Message}); retrying.");
            await Task.Delay(500);
            return await AskAsync(title, message, primary, close, attempt + 1);
        }
    }

    // ---- Simulation mode ----

    /// <summary>Simulation: production-like spectrometer results (mixing held at 1.5) around the nominal LEDs.</summary>
    private List<double[]> SimulatedSpectrometerLeds()
    {
        var rng = new Random();
        return FsLedDefaults.LedsFor(IsFs8).Select(l => new[]
        {
            l.P + 0.3 * (rng.NextDouble() - 0.5), 900 + 200 * rng.NextDouble(), l.W + 0.3 * (rng.NextDouble() - 0.5),
            l.E_L + 0.2 * (rng.NextDouble() - 0.5), l.E_R + 0.2 * (rng.NextDouble() - 0.5), 1.5, 1.5, l.S, 0.002 + 0.001 * rng.NextDouble(),
        }).ToList();
    }

    /// <summary>Simulation: the pads' data from the default wavelength-cal model, with the instrument's "true" LED
    /// lineshapes slightly different from the spectrometer calibration (so the lineshape fit has something to find).</summary>
    private sealed class PadSimulator
    {
        private readonly ModelObject _model = WvlCalModel.BuildAniso();
        private readonly List<LedLineshape> _header, _truth;
        private readonly Random _rng = new();
        private static readonly double[] Thickness = { 1003.2, 2015.7, 3061.4, 3869.9, 5031.3 };

        public PadSimulator(List<double[]> leds)
        {
            _header = leds.Select(v => new LedLineshape { P = v[0], W = v[2], E_L = v[3], E_R = v[4], E_L2 = v[5], E_R2 = v[6], S = v[7] }).ToList();
            _truth = _header.Select(WvlCalFit.Copy).ToList();
            foreach (var t in _truth) { t.E_L += 0.4 * (_rng.NextDouble() - 0.5); t.E_R += 0.4 * (_rng.NextDouble() - 0.5); }
        }

        public EllipsometryData Measure(int pad)
        {
            var d = new EllipsometryData
            {
                Wavelengths = _header.Select(l => l.P).ToArray(),
                AnglesOfIncidence = new List<double> { 65.0 },
            };
            d.SetSelectedAngles(new[] { 65.0 });
            int nw = d.Wavelengths.Length;
            foreach (var list in new[] { d.N, d.C, d.S, d.Psi, d.Delta, d.Depolarization }) list.Add(new double[nw]);
            d.LedLineshapes = _truth;
            var m = ModelClone.DeepClone(_model);
            m.Layers[WvlCalModel.FilmLayer(m)].Thickness.Value = Thickness[pad];
            var calc = new Optimize(d, m, 1, ledQuadrature: LedQuadratureDensity.FilmSense).ComputeModel()[65.0];
            for (int w = 0; w < nw; w++)
            {
                d.N[0][w] = calc.Nmod[w] + 0.0002 * Gauss();
                d.C[0][w] = calc.Cmod[w] + 0.0002 * Gauss();
                d.S[0][w] = calc.Smod[w] + 0.0002 * Gauss();
                double psi = 0.5 * Math.Acos(Math.Clamp(d.N[0][w], -1, 1));
                d.Psi[0][w] = psi * 180 / Math.PI;
                d.Delta[0][w] = Math.Atan2(d.S[0][w], d.C[0][w]) * 180 / Math.PI;
            }
            d.LedLineshapes = _header.Select(WvlCalFit.Copy).ToList();
            return d;
        }

        private double Gauss() => Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());
    }
}

/// <summary>A reason the procedure cannot go on (shown to the operator; the run is recorded as stopped).</summary>
public sealed class ProcedureError : Exception
{
    public ProcedureError(string message) : base(message) { }
}
