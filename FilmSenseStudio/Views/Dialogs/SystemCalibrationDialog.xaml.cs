using System;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Guided System Calibration: load a clean calibration wafer, align (Continue only within ±0.02),
/// calibrate on the instrument, results. Closing during the calibration aborts it on the instrument.
/// </summary>
public sealed partial class SystemCalibrationDialog : ContentDialog
{
    private readonly SystemCalibrationViewModel _vm;
    private bool _closing;

    public SystemCalibrationDialog(MeasurementViewModel measurement)
    {
        InitializeComponent();
        _vm = new SystemCalibrationViewModel(measurement, DispatcherQueue);
        DataContext = _vm;
        Monitor.DataContext = measurement;
        _vm.PropertyChanged += (_, _) => UpdateColors();
        _vm.Gate.Changed += (_, _) => UpdateColors();
        PrimaryButtonClick += OnPrimary;
        Closing += OnClosing;
        UpdateColors();
    }

    private void UpdateColors()
    {
        AlignStatusTextBlock.Foreground = Theme(
            !string.IsNullOrEmpty(_vm.Measurement.AlignError) ? "SystemFillColorCriticalBrush"
            : _vm.Gate.AlignmentOk ? "SystemFillColorSuccessBrush"
            : "TextFillColorPrimaryBrush");
        ResultTitleText.Foreground = Theme(_vm.Succeeded ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
    }

    private static Brush Theme(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>Results step: the centered Done button closes the dialog (alignment is already off).</summary>
    private void Done_Click(object sender, RoutedEventArgs e) => Hide();

    // async void event handlers must never let an exception escape (dispatcher UnhandledException).
    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (await _vm.PrimaryAsync())
            {
                _closing = true;
                await _vm.CloseAsync();
            }
            else
            {
                args.Cancel = true;   // next step; stay open
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("System Calibration step failed", ex);
            args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_closing || args.Result == ContentDialogResult.Primary) return;
        var deferral = args.GetDeferral();
        try
        {
            if (await _vm.CancelAsync()) _closing = true;
            else args.Cancel = true;   // a running calibration is being aborted; results follow
        }
        catch (Exception ex)
        {
            AppLog.Error("System Calibration cancel failed", ex);
        }
        finally
        {
            deferral.Complete();
        }
    }
}
