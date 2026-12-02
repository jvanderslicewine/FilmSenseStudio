using System;
using System.ComponentModel;
using System.Linq;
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
/// Where live alignment is off (<see cref="MeasurementViewModel.LiveAlignOff"/>: its Start Dynamic restarted the instrument
/// software), it says why and offers the action without live alignment, or Try live alignment once the web page is open.
/// </summary>
public sealed partial class AlignmentDialog : ContentDialog
{
    private readonly MeasurementViewModel _meas;
    private readonly AlignmentGateViewModel _gate;
    private readonly string _actionText;
    private readonly string? _note;           // why the stage's Z align didn't do it, or null
    private readonly UIElement[] _liveParts;  // the instruction line and the bullseye: hidden while live alignment is off
    private bool _overrideArmed;   // first press while not aligned arms it; the second press measures anyway

    private AlignmentDialog(MeasurementViewModel meas, string actionText, string? note)
    {
        InitializeComponent();
        _meas = meas;
        _gate = new AlignmentGateViewModel(meas, $"Aligned. Press {actionText} to continue.");
        DataContext = _gate;
        Monitor.DataContext = meas;
        _actionText = actionText;
        _note = string.IsNullOrEmpty(note) ? null : note;
        _liveParts = (Content as Panel)?.Children
            .Where(c => c is Viewbox || (c is TextBlock t && t != NoteText && t != StatusText && t != OverrideText)).ToArray()
            ?? Array.Empty<UIElement>();
        PrimaryButtonText = actionText;
        PrimaryButtonClick += OnPrimaryClick;
        SecondaryButtonClick += OnSecondaryClick;
        _gate.Changed += (_, _) => UpdateStatusColor();
        _meas.PropertyChanged += OnMeasurementChanged;
        UpdateLiveAlignOff();
        UpdateStatusColor();
    }

    /// <summary>
    /// Shows the pop-up and returns true when the user aligned and pressed the action button (live
    /// alignment already stopped), false when cancelled. <paramref name="note"/> is shown at the top
    /// (why the stage's Z align didn't do it), or nothing when null.
    /// </summary>
    public static async Task<bool> AlignAsync(MeasurementViewModel meas, XamlRoot root, string actionText = "Measure", string? note = null)
    {
        var dialog = new AlignmentDialog(meas, actionText, note) { XamlRoot = root };
        if (!meas.LiveAlignOff) meas.IsAligning = true;   // live alignment (homes the polarizer first)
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
            meas.PropertyChanged -= dialog.OnMeasurementChanged;
            await meas.StopAlignmentIfActiveAsync();
        }
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Aligned, the second press, or live alignment is off here: go.
        if (_gate.AlignmentOk || _overrideArmed || _meas.LiveAlignOff) return;
        args.Cancel = true;                               // first press while not aligned: warn, stay open
        _overrideArmed = true;
        PrimaryButtonText = $"{_actionText} anyway";
        OverrideText.Text = $"Not aligned yet — press {_actionText} anyway to measure without good alignment.";
        OverrideText.Visibility = Visibility.Visible;
        AppLog.Info("Alignment pop-up: measure-anyway armed (not aligned).");
    }

    /// <summary>Try live alignment (shown while it is off): the user has opened the instrument's web page.</summary>
    private void OnSecondaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;   // stays open: live alignment starts here
        AppLog.Info("Alignment pop-up: Try live alignment.");
        _meas.RetryLiveAlignment();
        UpdateLiveAlignOff();
    }

    private void OnMeasurementChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeasurementViewModel.LiveAlignOff) or nameof(MeasurementViewModel.IsConnected)
            or nameof(MeasurementViewModel.AlignError))
            UpdateLiveAlignOff();
    }

    /// <summary>While live alignment is off: the action without it (a single measurement doesn't use the dynamic engine) and
    /// Try live alignment, with the note saying why (unless an error, such as the lost connection, says more).</summary>
    private void UpdateLiveAlignOff()
    {
        bool off = _meas.LiveAlignOff, error = !string.IsNullOrEmpty(_meas.AlignError);
        PrimaryButtonText = off ? $"{_actionText} without live alignment" : _overrideArmed ? $"{_actionText} anyway" : _actionText;
        SecondaryButtonText = off ? "Try live alignment" : string.Empty;
        IsPrimaryButtonEnabled = !off || _meas.IsConnected;
        IsSecondaryButtonEnabled = _meas.IsConnected;
        string? note = off && !error ? _meas.LiveAlignOffNote : _note;
        NoteText.Text = note ?? string.Empty;
        NoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Visibility = off && !error ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in _liveParts) part.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        OverrideText.Visibility = !off && _overrideArmed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStatusColor()
    {
        string key = !string.IsNullOrEmpty(_meas.AlignError) ? "SystemFillColorCriticalBrush"
            : _gate.AlignmentOk ? "SystemFillColorSuccessBrush"
            : "TextFillColorPrimaryBrush";
        StatusText.Foreground = (Brush)Application.Current.Resources[key];
    }
}
