#nullable enable
using System.ComponentModel;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>The Signal Display (a flyout from the Measurement panel): the LEDs' live signal and the alignment monitor (DataContext: the
/// <see cref="MeasurementViewModel"/>). It says, over the empty chart, why there is nothing to show yet.</summary>
public sealed partial class SignalDisplayPanel : UserControl
{
    private MeasurementViewModel? _vm;

    public SignalDisplayPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm = DataContext as MeasurementViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
            UpdateNote();
        };
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeasurementViewModel.ConnectionState) or nameof(MeasurementViewModel.IsAligning)
            or nameof(MeasurementViewModel.IsAlignPreparing) or nameof(MeasurementViewModel.LedIntensities)
            or nameof(MeasurementViewModel.AveIntensity) or nameof(MeasurementViewModel.IsBusy))
            UpdateNote();
    }

    private void UpdateNote()
    {
        string note = _vm switch
        {
            null => string.Empty,
            { IsConnected: false } => "Connect to an instrument to see its signal.",
            { LedIntensities: { Length: > 0 } } => string.Empty,
            { IsBusy: true } => "The signal comes back when the measurement ends.",
            { IsAligning: false } => "The live signal starts when the instrument is free.",
            { IsAlignPreparing: true } => "Starting the live signal…",
            // Readings arrive, but without the LEDs' intensities: firmware before 9.08.
            _ => "Each LED's intensity needs instrument firmware 9.08 or later. The average signal and alignment show at the right.",
        };
        NoteText.Text = note;
        NoteText.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
