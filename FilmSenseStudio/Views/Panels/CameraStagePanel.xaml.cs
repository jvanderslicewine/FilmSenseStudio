#nullable enable
using System;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The camera large in the graph window with the stage controls below it (Map mode's "Large view").
/// It shows the stream only while <see cref="MapMeasurementViewModel.CameraInGraphs"/> is on; Close turns it off.
/// </summary>
public sealed partial class CameraStagePanel : UserControl
{
    private MapMeasurementViewModel? _vm;

    public CameraStagePanel()
    {
        InitializeComponent();
        ShiftWheel.Attach(MoveABox, MoveBBox, MoveZBox);
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.CameraChanged -= OnCameraChanged;
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            _vm = DataContext as MapMeasurementViewModel;
            if (_vm is not null)
            {
                _vm.CameraChanged += OnCameraChanged;
                _vm.PropertyChanged += OnVmPropertyChanged;
            }
            OnCameraChanged(null, EventArgs.Empty);
        };
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MapMeasurementViewModel.HasCameraPreview) or nameof(MapMeasurementViewModel.Status)
            or nameof(MapMeasurementViewModel.ProgressText))
            UpdateTexts();
        // Only the label: re-attaching the stream at every step would flash the image.
        else if (e.PropertyName == nameof(MapMeasurementViewModel.RunStep) && _vm is { CameraInGraphs: true, PointImage: null })
            View.Label = _vm.RunStep;
    }

    private void OnCameraChanged(object? sender, EventArgs e)
    {
        UpdateTexts();
        if (_vm?.CameraInGraphs != true) return;
        if (_vm.PointImage is { } still) View.ShowStill(still, _vm.PointImageLabel);   // the selected map point's
        else
        {
            View.AttachPlayer();
            View.Label = _vm.RunStep;   // a map run's step; empty otherwise
        }
        LiveButton.Visibility = !_vm.IsRunning && _vm.ShowingPointImage ? Visibility.Visible : Visibility.Collapsed;
        View.Beam = CameraView.BeamOf(_vm.Calibration);
    }

    private void UpdateTexts()
    {
        string hint = _vm?.Calibration is { HasStage: true } ? "Click the image to bring that spot under the beam" : string.Empty;
        string text = _vm?.Status is { Length: > 0 } status ? status
            : _vm?.ProgressText is { Length: > 0 } progress ? progress
            : hint;
        StatusLine.Text = text;
        ToolTipService.SetToolTip(StatusLine, text);
        StatusLine.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            _vm?.Status is { Length: > 0 } ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush"];
        NoCameraText.Visibility = _vm?.HasCameraPreview == true || _vm?.ShowingPointImage == true ? Visibility.Collapsed : Visibility.Visible;
        View.Visibility = _vm?.HasCameraPreview == true || _vm?.ShowingPointImage == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Live_Click(object sender, RoutedEventArgs e) => _vm?.ShowLiveCameraCommand.Execute(null);

    private async void View_ImageClicked(object? sender, (double U, double V) p)
    {
        try
        {
            if (_vm is not null) await _vm.MoveToImagePointAsync(p.U, p.V);
        }
        catch (Exception ex) { AppLog.Error("Moving to a clicked camera point failed", ex); }
    }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        // A typed value reaches the binding only on Enter or focus loss.
        NumberBoxCommit.Commit(MoveABox);
        NumberBoxCommit.Commit(MoveBBox);
        if (_vm?.MoveToCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    private void GoZ_Click(object sender, RoutedEventArgs e)
    {
        NumberBoxCommit.Commit(MoveZBox);
        if (_vm?.MoveZCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    // Enter in a Move to box moves the stage, as Go does (handled before the box's own Enter, which only commits).
    private void MoveXYBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        Go_Click(sender, e);
    }

    private void MoveZBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        GoZ_Click(sender, e);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.CameraInGraphs = false;
    }
}
