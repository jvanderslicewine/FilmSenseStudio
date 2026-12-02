#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Calibration;

/// <summary>
/// Factory Setup ▸ Instrument (FS-API) ▸ Status ▸ Source waveplate (firmware 9.15, an instrument with the source waveplate rotator):
/// the rotator's state (cmd 173), its straight-through calibration (cmd 155 mode 1 through <see cref="WaveplateCalibrationRunner"/>,
/// with progress and the result from cmd 157's tail) and its moves (cmd 174). A singleton, so a calibration under way, its
/// progress and the last result stay as the user clicks around (Factory Setup rebuilds its views on every visit).
/// </summary>
public sealed partial class WaveplateCalibrationSession : ObservableObject
{
    public static WaveplateCalibrationSession Current { get; } = new();

    private readonly IFsApiService _fs = AppServices.FsApi;
    private CancellationTokenSource? _cts;
    private int _refreshes;   // the last calibration is read again every few refreshes (it may have run elsewhere)
    private IReadOnlyList<double>? _wavelengths;
    private FsWaveplateState? _state;   // the rotator's last state (cmd 173)
    private string? _fittedText;        // the last fitted plate calibration read (this connection), described

    private WaveplateCalibrationSession()
    {
        _fs.ConnectionStateChanged += (_, state) =>
        {
            if (state == FsConnectionState.Connected) return;
            _refreshes = 0;
            _wavelengths = null;
            _state = null;
            _fittedText = null;   // the instrument may restart meanwhile
        };
    }

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(CancelCommand), nameof(ReturnToStartCommand),
        nameof(ReleaseCommand), nameof(HoldCommand), nameof(MoveByCommand))]
    private bool _isRunning;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(ReturnToStartCommand), nameof(ReleaseCommand),
        nameof(HoldCommand), nameof(MoveByCommand))]
    private bool _working;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(ReturnToStartCommand), nameof(ReleaseCommand),
        nameof(HoldCommand), nameof(MoveByCommand))]
    private bool _available;

    [ObservableProperty] private string _stateText = "—";
    [ObservableProperty] private string _positionText = "—";
    [ObservableProperty] private string _orientationsText = "—";
    [ObservableProperty] private string _messageText = "—";
    [ObservableProperty] private string _resultText = "No source waveplate calibration has been read yet.";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum = 1;
    [ObservableProperty] private string _progressText = "";

    /// <summary>The time per position for the calibration (s); NaN (an empty box) = the instrument's standard
    /// straight-through time.</summary>
    [ObservableProperty] private double _secondsPerPosition = double.NaN;

    /// <summary>"Move by" (motor units of 7.2°; a test).</summary>
    [ObservableProperty] private double _moveUnits = 1;

    /// <summary>Reads the rotator's state, and every few calls the last plate calibration (it may have run from the instrument's
    /// web page) and once per connection the LEDs' peaks; called by the Instrument tool's refresh (about once a second) while its
    /// Status tab shows.</summary>
    public async Task RefreshAsync()
    {
        Available = WaveplateCalibrationRunner.IsAvailable(_fs) && _fs.Api2Info?.Supports(173) == true;
        if (!Available) return;
        if (_wavelengths is null)
        {
            try { _wavelengths = (await _fs.GetLedLineshapesAsync())?.Select(l => l.P).ToArray(); }
            catch (Exception ex) { AppLog.Warn($"Source waveplate: reading the LEDs failed: {ex.Message}"); }
            _wavelengths ??= Array.Empty<double>();
        }
        ShowState(await _fs.GetWaveplateAsync());
        if (!IsRunning && _refreshes++ % 5 == 0 && await _fs.GetStraightThroughCalibrationAsync() is { } st)
        {
            // One under way that this card didn't start (from the web page, or one that went on after the connection dropped).
            if (st.State == FsSystemCalState.Running && st.Waveplate is { IsWaveplate: true, Steps: > 0 } run)
                ResultText = $"A source waveplate calibration is under way on the instrument ({Math.Min(run.Step, run.Steps)} of " +
                             $"{run.Steps} acquisitions{(run.Fitting ? ", fitting" : "")}).";
            else ShowResult(st.Waveplate, st.CalTolerance);
        }
    }

    private void ShowState(FsWaveplateState? w)
    {
        if (w is null)
        {
            StateText = "No answer to GetWaveplate (see the diagnostic log).";
            return;
        }
        _state = w;
        var c = CultureInfo.CurrentCulture;
        StateText = WaveplateCalibrationRunner.StateText(w);
        // Firmware 9.16 ends plate procedures at the park (the orientation nearest +45°, cmd 173's tail).
        string where = w.PlateMode?.ParkIndex is int k && k < w.CalibrationUnits.Count && w.Count == w.CalibrationUnits[k]
            ? $" (its park, orientation {k + 1})"
            : w.CalibrationUnits.Count > 0 && w.Count == w.CalibrationUnits[0] ? " (the calibration's start)" : "";
        PositionText = $"{w.Count.ToString(c)} units{where} · motor {(w.Held ? "held" : "released")}";
        OrientationsText = w.CalibrationUnits.Count == 0 ? "None (not calibrated)"
            : $"{w.CalibrationUnits.Count} at {string.Join(", ", w.CalibrationUnits.Select(u => u.ToString(c)))} units";
        MessageText = string.IsNullOrWhiteSpace(w.Message) ? "—" : w.Message.Trim();
    }

    /// <summary>The last calibration from cmd 157's tail, which holds one only when the instrument's last plate calibration run
    /// since its software started reached its fit: a later run that stopped before its fit (cancelled, or a move failed) leaves
    /// the one read before. A calibration it loaded from its file at start-up is described by the State and Instrument report
    /// rows (cmd 173). <paramref name="tolerance"/>: cmd 157's straight-through tolerance.</summary>
    private void ShowResult(FsWaveplateCalibration? r, float? tolerance)
    {
        if (r is { HasResult: true }) _fittedText = WaveplateCalibrationRunner.Describe(r, _wavelengths, tolerance);
        ResultText = _fittedText
            ?? (_state is { Present: true, CalibrationUnits.Count: > 0 }
                ? "No source waveplate calibration result: none has run since the instrument software started, or the last one " +
                  "was cancelled or failed before its fit. The instrument uses the one it saved: see State and Instrument report above."
                : "The instrument reports no source waveplate calibration.");
    }

    private bool CanCalibrate() => Available && !IsRunning && !Working;
    private bool CanCancel() => IsRunning;
    private bool CanMove() => Available && !IsRunning && !Working;

    [RelayCommand(CanExecute = nameof(CanCalibrate))]
    private async Task CalibrateAsync()
    {
        if (IsRunning) return;
        double seconds = double.IsFinite(SecondsPerPosition) && SecondsPerPosition > 0 ? SecondsPerPosition : 0;
        // As the instrument's own page asks: a calibration replaces the plate's, even one that doesn't pass (its results are
        // the diagnosis), and Mueller matrix measurements then can't run until one passes. A stray click must not do that.
        string time = seconds > 0 ? $" at {seconds.ToString("0.###", CultureInfo.CurrentCulture)} s each" : " at the standard straight-through time";
        // Firmware 9.16 (the plate-mode model): a passing calibration parks the plate and ordinary measurements are made with it.
        bool plateMode = _fs.Api2Info?.HasPlateModeModel == true;
        if (!await WavelengthCalProcedure.AskAsync("Calibrate the source waveplate?",
                "The source and detector units must be mounted straight-through, with the source waveplate rotator installed and " +
                "no sample in the beam (air; no waveplate knob).\n\n" +
                $"The instrument turns the plate through 8 orientations and measures each at its 8 polarizer positions (64 " +
                $"acquisitions{time}) and fits the plate. " +
                (plateMode
                    ? "When it passes, the plate is parked at the orientation nearest +45° and, while the rotator is installed, " +
                      "measurements are made with it there (the instrument's own straight-through calibration file isn't changed). " +
                      "A System Calibration made with the source waveplate belongs to the plate calibration it was made on: run it again " +
                      "afterwards.\n\n"
                    : "Then it turns the plate back to where it started. Its own calibration isn't changed.\n\n") +
                "The result replaces the source waveplate's calibration, even if it doesn't pass. Mueller matrix measurements can't " +
                "run until a calibration passes.",
                "Calibrate", "Cancel"))
            return;
        if (IsRunning) return;
        IsRunning = true;
        StatusText = "";
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<SystemCalProgress>(p =>
            {
                ProgressMaximum = Math.Max(p.Maximum, 1e-9);
                ProgressValue = Math.Min(p.Value, ProgressMaximum);
                ProgressText = p.Text;
            });
            var o = await WaveplateCalibrationRunner.RunAsync(_fs, seconds, progress, _cts.Token);
            if (o.Waveplate is { } w) ShowState(w);
            if (!o.Started) StatusText = o.StartFailure!;
            else if (o.ConnectionLost) StatusText = WaveplateCalibrationRunner.ConnectionLostText;
            else
            {
                StatusText = o.Finished
                    ? (o.Passed ? "The source waveplate calibration finished: " : "The source waveplate calibration finished, but ")
                      + WaveplateCalibrationRunner.Summary(o.Result!, o.Status?.CalTolerance) + "."
                      // Why it didn't pass (e.g. the brightness came out implausible): the instrument's report says.
                      + (!o.Passed && o.Report.Length > 0 ? $" Instrument: {o.Report.Replace('\n', ' ')}" : "")
                    : o.State == FsSystemCalState.Cancelled ? "The source waveplate calibration was cancelled."
                    : "The source waveplate calibration failed" + (o.Report.Length > 0 ? $": {o.Report.Replace('\n', ' ')}" : ".");
                if (o.Result is not null) ShowResult(o.Result, o.Status?.CalTolerance);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Source waveplate calibration failed", ex);
            StatusText = $"The source waveplate calibration failed: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            ProgressText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task ReturnToStartAsync() => ControlAsync(FsWaveplateOp.ReturnToStart, 0, "Back at the calibration's start, motor released.");

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task ReleaseAsync() => ControlAsync(FsWaveplateOp.Release, 0, "Motor released.");

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task HoldAsync() => ControlAsync(FsWaveplateOp.Hold, 0, "Motor held.");

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task MoveByAsync()
    {
        int n = double.IsFinite(MoveUnits) ? (int)Math.Round(MoveUnits) : 0;
        return n == 0 ? Task.CompletedTask : ControlAsync(FsWaveplateOp.MoveBy, n, $"Moved by {n} units.");
    }

    private async Task ControlAsync(FsWaveplateOp op, int units, string done)
    {
        Working = true;
        try
        {
            var r = await _fs.WaveplateControlAsync(op, units);
            if (r.Value is { } w) ShowState(w);
            StatusText = r.Status switch
            {
                FsApiStatus.Ok => done,
                FsApiStatus.Busy => "The instrument is busy (measuring or calibrating): try again when it's idle.",
                FsApiStatus.BadArgument => "Out of range: a move is at most 50 units either way.",
                FsApiStatus.NotSupported => "The instrument refused it" + (r.Value is { } s && s.Message.Length > 0 ? $": {s.Message}" : "."),
                FsApiStatus.HardwareFault => "The move failed: the plate's position is now unknown. Run the straight-through calibration again.",
                FsApiStatus.NotAvailable => "This instrument's firmware has no source waveplate commands.",
                FsApiStatus.CommFailure => "No answer from the instrument (the connection was lost).",
                _ => $"The instrument answered {r.Status}.",
            };
        }
        finally
        {
            Working = false;
            WaveplateCalibrationRunner.NotifyStateChanged();   // Hardware Status: held, or the position now unknown
        }
    }
}
