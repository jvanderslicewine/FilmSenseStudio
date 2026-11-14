using System;
using System.Threading.Tasks;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Alignment pop-up shown before every measurement: starts live alignment and shows the bullseye. The
/// action button measures at once when AlignX/AlignY are within ±0.02 with a usable signal; pressed while
/// NOT aligned, the first press only warns and a second press measures anyway (deliberate override).
/// Live alignment is always stopped when the pop-up closes (the measurement needs the instrument).
/// </summary>
public sealed partial class AlignmentDialog : ContentDialog
{
    private readonly MeasurementViewModel _meas;
    private readonly AlignmentGateViewModel _gate;
    private readonly string _actionText;
    private bool _overrideArmed;   // first press while not aligned arms it; the second press measures anyway

    private AlignmentDialog(MeasurementViewModel meas, string actionText)
    {
        InitializeComponent();
        _meas = meas;
        _gate = new AlignmentGateViewModel(meas, $"Aligned. Press {actionText} to continue.");
        DataContext = _gate;
        Monitor.DataContext = meas;
        _actionText = actionText;
        PrimaryButtonText = actionText;
        PrimaryButtonClick += OnPrimaryClick;
        _gate.Changed += (_, _) => UpdateStatusColor();
        UpdateStatusColor();
    }

    /// <summary>
    /// Shows the pop-up and returns true when the user aligned and pressed the action button (live
    /// alignment already stopped), false when cancelled. <paramref name="note"/> is shown at the top
    /// (why the stage's Z align didn't do it), or nothing when null.
    /// </summary>
    public static async Task<bool> AlignAsync(MeasurementViewModel meas, XamlRoot root, string actionText = "Measure", string? note = null)
    {
        var dialog = new AlignmentDialog(meas, actionText) { XamlRoot = root };
        if (!string.IsNullOrEmpty(note))
        {
            dialog.NoteText.Text = note;
            dialog.NoteText.Visibility = Visibility.Visible;
        }
        meas.IsAligning = true;   // live alignment (homes the polarizer first)
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            AppLog.Error("Alignment pop-up failed", ex);
            return false;
        }
        finally
        {
            dialog._gate.Detach();
            await meas.StopAlignmentIfActiveAsync();
        }
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_gate.AlignmentOk || _overrideArmed) return;   // aligned, or second press: go
        args.Cancel = true;                               // first press while not aligned: warn, stay open
        _overrideArmed = true;
        PrimaryButtonText = $"{_actionText} anyway";
        OverrideText.Text = $"Not aligned yet — press {_actionText} anyway to measure without good alignment.";
        OverrideText.Visibility = Visibility.Visible;
        AppLog.Info("Alignment pop-up: measure-anyway armed (not aligned).");
    }

    private void UpdateStatusColor()
    {
        string key = !string.IsNullOrEmpty(_meas.AlignError) ? "SystemFillColorCriticalBrush"
            : _gate.AlignmentOk ? "SystemFillColorSuccessBrush"
            : "TextFillColorPrimaryBrush";
        StatusText.Foreground = (Brush)Application.Current.Resources[key];
    }
}
