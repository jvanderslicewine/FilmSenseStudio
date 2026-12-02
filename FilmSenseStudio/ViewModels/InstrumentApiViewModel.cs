using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Factory Setup → Instrument (FS-API): the instrument's live state and polarizer control through
/// FS-API v2 (firmware 9.x and later). The view polls <see cref="RefreshAsync"/> about once a second
/// while it is shown. On older firmware it only explains that the API isn't available.
/// </summary>
public sealed partial class InstrumentApiViewModel : ObservableObject
{
    private readonly IFsApiService _fs = AppServices.FsApi;

    // Kept across navigation (Factory Setup recreates the view and its view model each time).
    private static double _targetAngle;

    [ObservableProperty] private string _apiText = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(HomeCommand), nameof(MoveToCommand), nameof(MoveToPresetCommand), nameof(AbortCommand))]
    private bool _apiAvailable;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(HomeCommand), nameof(MoveToCommand), nameof(MoveToPresetCommand))]
    private bool _hasPolarizer;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(HomeCommand), nameof(MoveToCommand), nameof(MoveToPresetCommand))]
    private bool _instrumentBusy;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(HomeCommand), nameof(MoveToCommand), nameof(MoveToPresetCommand), nameof(AbortCommand))]
    private bool _working;

    [ObservableProperty] private string _modeText = "—";
    [ObservableProperty] private string _activityText = "—";
    [ObservableProperty] private string _temperatureText = "—";
    [ObservableProperty] private string _acqTimeText = "—";
    [ObservableProperty] private string _modelText = "—";
    [ObservableProperty] private string _lastErrorText = "—";
    [ObservableProperty] private string _hardwareErrorText = "—";

    [ObservableProperty] private string _polAngleText = "—";
    [ObservableProperty] private string _polPositionText = "—";
    [ObservableProperty] private string _polHomedText = "—";
    [ObservableProperty] private string _homeCheckText = "—";

    // Control (firmware 9.10, GetControl): who controls the instrument, and its software's starts and last crash.
    [ObservableProperty] private string _controlHolderText = "—";
    [ObservableProperty] private string _controlLeaseText = "—";
    [ObservableProperty] private string _controlEpochText = "—";
    [ObservableProperty] private string _controlBootIdText = "—";
    [ObservableProperty] private string _controlUptimeText = "—";
    [ObservableProperty] private string _controlStartsText = "—";
    [ObservableProperty] private string _controlLastCrashText = "—";

    [ObservableProperty] private string _statusText = "";

    /// <summary>The instrument has the source waveplate rotator (firmware 9.15): its card shows.</summary>
    [ObservableProperty] private bool _hasWaveplate;

    /// <summary>The source waveplate card: its state, calibration and moves (a singleton: a calibration under way survives
    /// navigation).</summary>
    public Calibration.WaveplateCalibrationSession Waveplate => Calibration.WaveplateCalibrationSession.Current;

    // System Calibration (shown here, not in the calibration dialog): last run + current values.
    [ObservableProperty] private string _calOutcomeText = "No System Calibration run this session.";
    [ObservableProperty] private string _calMessageText = "";
    [ObservableProperty] private string _calValuesText = "—";
    private int _calLoadedFor = -1;   // SystemCalibrationRecord.RunCount the card was loaded for

    /// <summary>Angle for "Move to" (degrees); NaN while the box is empty (Move to then asks for one, never moves to 0°).</summary>
    public double TargetAngle
    {
        get => _targetAngle;
        set => SetProperty(ref _targetAngle, double.IsFinite(value) ? Math.Clamp(value, -360, 360) : double.NaN);
    }

    /// <summary>Reads API availability and, when available, the instrument's state.</summary>
    public async Task RefreshAsync()
    {
        if (_fs.ConnectionState != FsConnectionState.Connected)
        {
            ApiText = "Not connected. Connect to an instrument from the Measure page.";
            SetUnavailable();
            return;
        }
        var info = _fs.Api2Info;
        if (info is null)
        {
            ApiText = "This instrument's firmware doesn't have FS-API v2 (it needs firmware 9.x or later), " +
                      "so FS Studio uses only the original commands with it.";
            SetUnavailable();
            return;
        }

        ApiText = $"FS-API v{info.ApiVersion} · firmware {info.Firmware} · S/N {info.Serial} · " +
                  $"{info.LedCount} LEDs · polarizer motor: {YesNo(info.HasPolarizerMotor)} · mapping stage: {YesNo(info.HasMappingStage)}" +
                  (info.HasSourceWaveplate ? " · source waveplate: yes" : "");
        ApiAvailable = true;
        HasPolarizer = info.HasPolarizerMotor;
        HasWaveplate = info.HasSourceWaveplate && info.Supports(173);
        if (HasWaveplate) await Waveplate.RefreshAsync();

        if (_calLoadedFor != SystemCalibrationRecord.RunCount)   // first refresh, or a run finished since
        {
            _calLoadedFor = SystemCalibrationRecord.RunCount;
            await LoadCalibrationAsync();
        }

        if (info.HasControlClaim) ShowControl(await _fs.GetControlStateAsync());
        else
        {
            SetControlUnavailable();
            ControlHolderText = "Not protected (needs firmware 9.10 or later)";
        }

        var state = await _fs.GetStateAsync();
        if (state is null)
        {
            ActivityText = "No answer to GetState (see the diagnostic log).";
            return;
        }
        ShowState(state);
    }

    /// <summary>The last System Calibration run (this session) and the instrument's current calibration values (cmd 64).</summary>
    private async Task LoadCalibrationAsync()
    {
        if (SystemCalibrationRecord.Last is { } run)
        {
            CalOutcomeText = $"{run.Outcome} · {run.Time:yyyy-MM-dd HH:mm}";
            CalMessageText = run.Message;
        }

        var c = await _fs.GetCalibrationResultsAsync();
        CalValuesText = c is null
            ? "The instrument didn't return calibration results."
            : $"RMSE ×1000 {c.FitDiff * 1000:0.000}   ·   angle {c.Angle:0.000}°\n" +
              $"Source rotation {c.SrcRot:0.000}°   ·   detector rotation {c.DetRot:0.000}°\n" +
              $"Polarizer offset {c.PolOffset:0.000}° (±{c.PolOffsetErr:0.0000})\n" +
              $"Intensity {c.AveInt:0.0}   ·   AlignX {c.AlignX:+0.000;-0.000}   ·   AlignY {c.AlignY:+0.000;-0.000}";
    }

    private void SetUnavailable()
    {
        _calLoadedFor = -1;
        ApiAvailable = false;
        HasPolarizer = false;
        HasWaveplate = false;
        InstrumentBusy = false;
        ModeText = ActivityText = TemperatureText = AcqTimeText = ModelText = LastErrorText = HardwareErrorText = "—";
        PolAngleText = PolPositionText = PolHomedText = HomeCheckText = "—";
        SetControlUnavailable();
    }

    private void SetControlUnavailable() =>
        ControlHolderText = ControlLeaseText = ControlEpochText = ControlBootIdText = ControlUptimeText = ControlStartsText =
            ControlLastCrashText = "—";

    private void ShowControl(FsControlState? c)
    {
        if (c is null)
        {
            SetControlUnavailable();
            ControlHolderText = "No answer to GetControl (see the diagnostic log).";
            return;
        }
        string holder = $"{c.HolderName} ({c.HolderAddress})";
        ControlHolderText = c.State switch
        {
            FsClaimState.Free => "Free",
            FsClaimState.Held => c.YouAreOwner ? $"{holder}: this program" : holder,
            _ => $"{holder}: disconnected, free in {(c.MsUntilFree + 999) / 1000} s",
        };
        ControlLeaseText = $"{c.LeaseSeconds} s";
        ControlEpochText = c.Epoch.ToString(CultureInfo.CurrentCulture);
        ControlBootIdText = c.BootId.ToString("X8", CultureInfo.InvariantCulture);
        var up = TimeSpan.FromSeconds(c.UptimeSeconds);
        ControlUptimeText = up.TotalHours >= 1 ? $"{(int)up.TotalHours} h {up.Minutes} min"
            : up.TotalMinutes >= 1 ? $"{up.Minutes} min {up.Seconds} s" : $"{up.Seconds} s";
        ControlStartsText = c.StartsSinceBoot == 1 ? "1 (no restart)" : c.StartsSinceBoot.ToString(CultureInfo.CurrentCulture);
        ControlLastCrashText = string.IsNullOrEmpty(c.LastCrash) ? "None" : c.LastCrash;
    }

    private void ShowState(FsInstrumentState s)
    {
        InstrumentBusy = s.IsBusy;
        ModeText = s.Mode switch
        {
            FsInstrumentMode.Single => "Single measurement",
            FsInstrumentMode.Continuous => "Continuous",
            FsInstrumentMode.Dynamic => "Dynamic",
            FsInstrumentMode.Analysis => "Analysis",
            FsInstrumentMode.CalTest => "Calibration / test",
            FsInstrumentMode.Settings => "Settings",
            _ => s.Mode.ToString(),
        };

        var doing = new List<string>();
        if (s.Flags.HasFlag(FsStateFlags.Measuring)) doing.Add("measuring");
        if (s.Flags.HasFlag(FsStateFlags.DynamicAcquiring)) doing.Add("dynamic acquisition");
        if (s.Flags.HasFlag(FsStateFlags.Calibrating)) doing.Add("calibrating");
        if (s.Flags.HasFlag(FsStateFlags.Continuous)) doing.Add("continuous");
        string activity = doing.Count == 0 ? "Idle" : Capitalize(string.Join(", ", doing));
        if (s.Flags.HasFlag(FsStateFlags.LockMode)) activity += " · locked";
        if (s.Flags.HasFlag(FsStateFlags.FastMode)) activity += " · fast mode";
        ActivityText = activity;

        TemperatureText = s.Temperature != 0 ? $"{s.Temperature:F2} °C" : "—";
        AcqTimeText = $"{s.AcquisitionTime.ToString("0.###", CultureInfo.CurrentCulture)} s";
        ModelText = string.IsNullOrEmpty(s.Model) ? "—" : s.Model;
        LastErrorText = string.IsNullOrEmpty(s.LastError) ? "None" : s.LastError;
        HardwareErrorText = s.HardwareErrorBits == 0 ? "None" : $"0x{s.HardwareErrorBits:X}";
        ShowPolarizer(s.Polarizer);
    }

    private void ShowPolarizer(FsPolarizerState p)
    {
        PolAngleText = $"{p.AngleDeg:0.0}°";
        PolPositionText = p.Position switch
        {
            FsPolarizerPosition.Plus45 => "+45° (measuring position)",
            FsPolarizerPosition.Minus45 => "−45° (measuring position)",
            _ => "Elsewhere (a measurement moves back to +45° first)",
        };
        PolHomedText = YesNo(p.Homed);
        HomeCheckText = p.HomeCheck >= 998
            ? $"Not crossed in the last move (a measurement's ±90° swing reads ≈{p.HomeCheckCalPlus45:0.#})"
            : $"{p.HomeCheck:0.#} (a measurement's ±90° swing reads ≈{p.HomeCheckCalPlus45:0.#} / {p.HomeCheckCalMinus45:0.#})";
    }

    private bool CanMove() => ApiAvailable && HasPolarizer && !Working && !InstrumentBusy;
    private bool CanAbort() => ApiAvailable && !Working;

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task HomeAsync() => RunMoveAsync("Homing the polarizer…", () => _fs.PolarizerHomeAsync(), "Homed");

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task MoveToAsync()
    {
        // The button stays enabled: clicking it commits a number just typed into an emptied box (Value updates when the
        // box loses focus), which a button disabled while the box was empty would never take.
        if (!double.IsFinite(TargetAngle))
        {
            StatusText = "Type the angle to move to (−360° to 360°).";
            return Task.CompletedTask;
        }
        float target = (float)TargetAngle;
        return RunMoveAsync($"Moving to {target:0.#}°…", () => _fs.PolarizerMoveToAsync(target), "Moved");
    }

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task MoveToPresetAsync(string? angle)
    {
        float target = float.Parse(angle ?? "45", CultureInfo.InvariantCulture);
        return RunMoveAsync($"Moving to {target:+0;−0;0}°…", () => _fs.PolarizerMoveToAsync(target), "Moved");
    }

    private async Task RunMoveAsync(string doing, Func<Task<FsApiResult<FsPolarizerState>>> move, string done)
    {
        Working = true;
        StatusText = doing;
        try
        {
            var r = await move();
            if (r.Value is { } p) ShowPolarizer(p);
            StatusText = r.Status switch
            {
                FsApiStatus.Ok => $"{done}: polarizer at {r.Value?.AngleDeg:0.0}°.",
                FsApiStatus.Busy => "The instrument is busy (measuring, dynamic, continuous or calibrating) — try again when it's idle.",
                FsApiStatus.NotSupported => "This instrument has no polarizer motor.",
                FsApiStatus.HardwareFault => "The polarizer reported a homing error. Check the instrument's error log.",
                FsApiStatus.BadArgument => "That angle is out of range (−360° to 360°).",
                FsApiStatus.NotAvailable => "FS-API v2 isn't available on this connection.",
                FsApiStatus.CommFailure => "No answer from the instrument (the connection was lost).",
                _ => $"The instrument answered {r.Status}.",
            };
        }
        finally
        {
            Working = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAbort))]
    private async Task AbortAsync()
    {
        Working = true;
        try
        {
            bool? wasBusy = await _fs.AbortAsync();
            StatusText = wasBusy switch
            {
                true => "Aborted: the running measurement / acquisition / calibration was cancelled.",
                false => "Nothing was running.",
                null => "Abort was not answered (see the diagnostic log).",
            };
        }
        finally
        {
            Working = false;
        }
        await RefreshAsync();
    }

    private static string YesNo(bool b) => b ? "yes" : "no";
    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];
}
