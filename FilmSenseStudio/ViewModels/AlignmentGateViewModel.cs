using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// The "aligned enough to proceed" gate shared by every alignment pop-up (before a measurement, and
/// System Calibration's align step): AlignX and AlignY both within ±<see cref="Tolerance"/> with a
/// usable signal, read from the measurement panel's live alignment. Where the instrument aligns and checks
/// the sample itself (System Calibration on a mapping stage) the gate shows that status and is open or closed as
/// <see cref="SetInstrumentStatus"/> says. Call <see cref="Detach"/> when the pop-up closes.
/// </summary>
public sealed partial class AlignmentGateViewModel : ObservableObject
{
    public const double Tolerance = 0.02;

    private readonly MeasurementViewModel _meas;
    private readonly string _readyText;
    private string? _instrumentText;
    private bool _instrumentOk = true;

    /// <param name="readyText">Status shown once aligned, e.g. "Aligned. Press Measure to continue."</param>
    /// <param name="instrumentText">The instrument aligns and checks the sample itself (and says why when it refuses): the
    /// gate is open and this is its status, until <see cref="SetInstrumentStatus"/> changes either. Null: the
    /// ±<see cref="Tolerance"/> gate.</param>
    public AlignmentGateViewModel(MeasurementViewModel meas, string readyText, string? instrumentText = null)
    {
        _meas = meas;
        _readyText = readyText;
        _instrumentText = instrumentText;
        _meas.PropertyChanged += OnMeasurementChanged;
    }

    public MeasurementViewModel Measurement => _meas;

    public bool AlignReady => _meas.IsAligning && !_meas.IsAlignPreparing;
    public bool XWithin => AlignReady && Math.Abs(_meas.AlignX) <= Tolerance;
    public bool YWithin => AlignReady && Math.Abs(_meas.AlignY) <= Tolerance;
    public bool SignalOk => AlignReady && _meas.AveIntensity >= 1;
    public bool AlignmentOk => _instrumentText != null ? _instrumentOk : XWithin && YWithin && SignalOk;

    /// <summary>Where the instrument aligns the sample itself: its status line, and whether the action may go ahead (not
    /// while it is aligning, nor when it could not).</summary>
    public void SetInstrumentStatus(string text, bool ok)
    {
        _instrumentText = text;
        _instrumentOk = ok;
        Raise();
    }

    public string StatusText =>
        !string.IsNullOrEmpty(_meas.AlignError) ? _meas.AlignError
        : _instrumentText != null ? _instrumentText
        : !_meas.IsAligning ? "Starting alignment…"
        : _meas.IsAlignPreparing ? "Homing the polarizer and starting alignment…"
        : !SignalOk ? "The signal is too low. Check that the sample is in place and the beam reaches it."
        : AlignmentOk ? _readyText
        : $"Adjust the sample stage until the dot is inside the outer ring (X and Y both within ±{Tolerance:0.00}).";

    /// <summary>Raised whenever the gate's state may have changed (any reading or status update).</summary>
    public event EventHandler? Changed;

    private void OnMeasurementChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeasurementViewModel.AlignX) or nameof(MeasurementViewModel.AlignY)
            or nameof(MeasurementViewModel.AveIntensity) or nameof(MeasurementViewModel.IsAligning)
            or nameof(MeasurementViewModel.IsAlignPreparing) or nameof(MeasurementViewModel.AlignError))
            Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(AlignReady));
        OnPropertyChanged(nameof(XWithin));
        OnPropertyChanged(nameof(YWithin));
        OnPropertyChanged(nameof(SignalOk));
        OnPropertyChanged(nameof(AlignmentOk));
        OnPropertyChanged(nameof(StatusText));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Follows the live alignment again after <see cref="Detach"/> (e.g. only while a dialog shows), catching up at once.</summary>
    public void Attach()
    {
        _meas.PropertyChanged -= OnMeasurementChanged;   // never twice
        _meas.PropertyChanged += OnMeasurementChanged;
        Raise();
    }

    public void Detach() => _meas.PropertyChanged -= OnMeasurementChanged;
}
