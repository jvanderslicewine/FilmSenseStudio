using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// The "aligned enough to proceed" gate shared by every alignment pop-up (before a measurement, and
/// System Calibration's align step): AlignX and AlignY both within ±<see cref="Tolerance"/> with a
/// usable signal, read from the measurement panel's live alignment. Call <see cref="Detach"/> when
/// the pop-up closes.
/// </summary>
public sealed partial class AlignmentGateViewModel : ObservableObject
{
    public const double Tolerance = 0.02;

    private readonly MeasurementViewModel _meas;
    private readonly string _readyText;

    /// <param name="readyText">Status shown once aligned, e.g. "Aligned. Press Measure to continue."</param>
    public AlignmentGateViewModel(MeasurementViewModel meas, string readyText)
    {
        _meas = meas;
        _readyText = readyText;
        _meas.PropertyChanged += OnMeasurementChanged;
    }

    public MeasurementViewModel Measurement => _meas;

    public bool AlignReady => _meas.IsAligning && !_meas.IsAlignPreparing;
    public bool XWithin => AlignReady && Math.Abs(_meas.AlignX) <= Tolerance;
    public bool YWithin => AlignReady && Math.Abs(_meas.AlignY) <= Tolerance;
    public bool SignalOk => AlignReady && _meas.AveIntensity >= 1;
    public bool AlignmentOk => XWithin && YWithin && SignalOk;

    public string StatusText =>
        !string.IsNullOrEmpty(_meas.AlignError) ? _meas.AlignError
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
        {
            OnPropertyChanged(nameof(AlignReady));
            OnPropertyChanged(nameof(XWithin));
            OnPropertyChanged(nameof(YWithin));
            OnPropertyChanged(nameof(SignalOk));
            OnPropertyChanged(nameof(AlignmentOk));
            OnPropertyChanged(nameof(StatusText));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Detach() => _meas.PropertyChanged -= OnMeasurementChanged;
}
