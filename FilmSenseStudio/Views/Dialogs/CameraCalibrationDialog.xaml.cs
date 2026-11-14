#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis.Mapping;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Calibrates the USB camera for Map mode, for one instrument: the camera (fixed once calibrated), the beam
/// ellipse in its image, and how the image moves with the stage (<see cref="CameraStageCalibrator"/>, which
/// follows a picked feature; the user clicks it when it cannot). Saved with <see cref="CameraCalibrationStore"/>.
/// </summary>
public sealed partial class CameraCalibrationDialog : ContentDialog
{
    private enum ClickMode { Pick, Locate, Test }

    private readonly IFsApiService _api;
    private readonly string _instrument;
    private readonly DispatcherQueue _dispatcher;
    private CameraCalibration _cal;
    private ClickMode _mode = ClickMode.Pick;
    private (double U, double V)? _pick;
    private CancellationTokenSource? _run;
    private TaskCompletionSource<(double U, double V)?>? _locate;
    private int _frameW, _frameH;
    private bool _loading = true;
    private string? _alignNote;
    private bool _closeWhenStopped;

    /// <summary>The calibration as saved (after Save).</summary>
    public CameraCalibration Calibration => _cal;

    public CameraCalibrationDialog(IFsApiService api, string instrument, CameraCalibration? existing)
    {
        InitializeComponent();
        _api = api;
        _instrument = instrument;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _cal = existing?.Clone() ?? new CameraCalibration();
        if (_cal.HasStage) _mode = ClickMode.Test;
        CameraService.Current.StateChanged += OnCameraStateChanged;
        Closed += (_, _) => CameraService.Current.StateChanged -= OnCameraStateChanged;
        Loaded += async (_, _) => await LoadCamerasAsync();
        View.Beam = Beam();
        Refresh();
    }

    /// <summary>The "None" entry: Map mode without a camera.</summary>
    private static readonly CameraInfo NoCamera = new(string.Empty, "None");

    private BeamMark? Beam() => _cal.HasBeam ? new BeamMark(_cal.BeamU!.Value, _cal.BeamV!.Value, _cal.BeamRu!.Value, _cal.BeamRv!.Value) : null;

    private bool Locked => !string.IsNullOrEmpty(_cal.CameraId) && (_cal.HasBeam || _cal.HasStage);

    private bool Running => _run is not null;

    private async Task LoadCamerasAsync()
    {
        var list = (await CameraService.ListAsync()).ToList();
        // A calibrated camera that is unplugged still shows, so the lock is visible.
        if (!string.IsNullOrEmpty(_cal.CameraId) && list.All(c => c.Id != _cal.CameraId))
            list.Insert(0, new CameraInfo(_cal.CameraId, $"{_cal.CameraName} (not connected)"));
        list.Insert(0, NoCamera);
        CameraCombo.ItemsSource = list;
        CameraCombo.SelectedItem = list.FirstOrDefault(c => c.Id == _cal.CameraId) ?? NoCamera;
        _loading = false;
        if (CameraCombo.SelectedItem is CameraInfo { Id.Length: > 0 } cam) await CameraService.Current.OpenAsync(cam.Id);
        View.AttachPlayer();
        Refresh();
    }

    private void OnCameraStateChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        View.AttachPlayer();
        Refresh();
    });

    private async void CameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CameraCombo.SelectedItem is not CameraInfo cam) return;
        if (cam == NoCamera)
        {
            // No camera: nothing to calibrate; Save clears this instrument's camera.
            _cal = new CameraCalibration();
            _pick = null;
            View.Beam = null;
            View.Pick = null;
            await CameraService.Current.CloseAsync();
            View.AttachPlayer();
            Refresh();
            return;
        }
        _cal.CameraId = cam.Id;
        _cal.CameraName = cam.Name;
        await CameraService.Current.OpenAsync(cam.Id);
        Refresh();
    }

    private void ChangeCameraConfirm_Click(object sender, RoutedEventArgs e)
    {
        ChangeCameraFlyout.Hide();
        _cal = new CameraCalibration { CameraId = _cal.CameraId, CameraName = _cal.CameraName };
        _pick = null;
        _mode = ClickMode.Pick;
        View.Beam = null;
        View.Pick = null;
        View.Marks = Array.Empty<(double, double)>();
        MarkBeamToggle.IsChecked = false;
        View.EditBeam = false;
        StageStatus.Text = string.Empty;
        Refresh();
    }

    // ---------------- Beam ----------------

    private async void AlignZ_Click(object sender, RoutedEventArgs e)
    {
        AlignButton.IsEnabled = false;
        _alignNote = "Aligning Z…";
        Refresh();
        try
        {
            var r = await _api.StageAutoAlignAsync(fromNominal: false);
            if (r.Ok && r.Value is { Aligned: false, Result: 1 })
            {
                _alignNote = "Aligning Z from the sample position (searching the Z range if there is no signal)…";
                Refresh();
                r = await _api.StageAutoAlignAsync(fromNominal: true, searchIfNoSignal: true);
            }
            _alignNote = r.Ok && r.Value is { Aligned: true } ? "Z aligned."
                : r.Value is { NoSignal: true } ? "No signal anywhere in the Z range: is something under the beam?"
                : "Z align failed: is something under the beam?";
        }
        catch (Exception ex)
        {
            _alignNote = $"Z align failed: {ex.Message}";
        }
        finally
        {
            AlignButton.IsEnabled = true;
            Refresh();
        }
    }

    private void MarkBeam_Click(object sender, RoutedEventArgs e)
    {
        bool on = MarkBeamToggle.IsChecked == true;
        if (on && !_cal.HasBeam) SetBeam(new BeamMark(0.5, 0.5, 0.08, 0.06));
        View.EditBeam = on;
        Refresh();
    }

    private void View_BeamEdited(object? sender, BeamMark b) => SetBeam(b);

    private void SetBeam(BeamMark b)
    {
        _cal.BeamU = b.U;
        _cal.BeamV = b.V;
        _cal.BeamRu = b.Ru;
        _cal.BeamRv = b.Rv;
        View.Beam = b;
        Refresh();
    }

    // ---------------- Clicks ----------------

    private async void View_ImageClicked(object? sender, (double U, double V) p)
    {
        if (View.EditBeam && _cal.HasBeam)
        {
            SetBeam(Beam()!.Value with { U = p.U, V = p.V });   // a click centers the beam there
            return;
        }
        switch (_mode)
        {
            case ClickMode.Locate:
                _locate?.TrySetResult(p);
                break;
            case ClickMode.Pick when !Running:
                _pick = p;
                View.Pick = p;
                View.Marks = Array.Empty<(double, double)>();
                Refresh();
                break;
            case ClickMode.Test when !Running:
                await MoveUnderBeamAsync(p.U, p.V);
                break;
        }
    }

    private async Task MoveUnderBeamAsync(double u, double v)
    {
        try
        {
            var st = await _api.GetStageAsync();
            if (st is null || !_cal.HasStage) return;
            var (x, y) = _cal.SampleAt(st.X, st.Y, u, v);
            if (!st.Reaches(x, y)) { StageStatus.Text = "That spot is beyond the stage's reach."; return; }
            var r = await _api.StageMoveToAsync((float)x, (float)y);
            StageStatus.Text = r.Ok ? $"Moved to ({x:0.00}, {y:0.00}) mm. The spot clicked should now be in the beam." : "The stage did not move.";
        }
        catch (Exception ex)
        {
            StageStatus.Text = $"The stage did not move: {ex.Message}";
        }
    }

    private void PickAgain_Click(object sender, RoutedEventArgs e)
    {
        _mode = ClickMode.Pick;
        _pick = null;
        View.Pick = null;
        View.Marks = Array.Empty<(double, double)>();
        Refresh();
    }

    // ---------------- Stage calibration ----------------

    private async void Calibrate_Click(object sender, RoutedEventArgs e)
    {
        if (_pick is not { } pick || !_cal.HasBeam || Running) return;
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        View.EditBeam = false;
        MarkBeamToggle.IsChecked = false;
        Refresh();
        FsStageState? start = null;
        bool done = false;
        try
        {
            start = await _api.GetStageAsync();
            if (start is null) { StageStatus.Text = "The stage position could not be read."; return; }
            var first = await CameraService.Current.GrabGrayAsync(1, ct);
            if (first is null) { StageStatus.Text = "No camera image."; return; }
            _frameW = first.Width;
            _frameH = first.Height;

            var outcome = await CameraStageCalibrator.RunAsync(new IO(this), start.X, start.Y,
                pick.U * _frameW, pick.V * _frameH, _cal.BeamU!.Value * _frameW, _cal.BeamV!.Value * _frameH,
                start.Type == FsStageType.RTheta, ct);

            View.Marks = outcome.Sightings.Select(s => (s.ImageX / _frameW, s.ImageY / _frameH)).ToList();
            if (outcome.Fit is { } fit)
            {
                CameraStageCalibrator.Apply(_cal, fit, _frameW, _frameH);
                done = true;
                _mode = ClickMode.Test;
                StageStatus.Text = $"Calibrated: {_cal.PixelsPerMm:0} camera pixels per mm, the moves fit within {_cal.ResidualPx:0.0} pixels. " +
                                   "Click a spot in the image to check that it comes under the beam.";
            }
            else
            {
                StageStatus.Text = outcome.Error ?? "The calibration did not finish.";
            }
        }
        catch (OperationCanceledException)
        {
            StageStatus.Text = "Calibration stopped.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Camera stage calibration failed", ex);
            StageStatus.Text = $"The calibration failed: {ex.Message}";
        }
        finally
        {
            _run?.Dispose();
            _run = null;
            _locate = null;
            if (_mode == ClickMode.Locate) _mode = ClickMode.Pick;
            // Back where it started (the routine ends there unless it stopped part way).
            if (start is not null && !done)
                try { await _api.StageMoveToAsync(start.X, start.Y); } catch { }
            Refresh();
            if (_closeWhenStopped) Hide();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _run?.Cancel();
        _locate?.TrySetResult(null);
    }

    /// <summary>The routine's stage, camera and user, on this dialog.</summary>
    private sealed class IO : ICameraStageIO
    {
        private readonly CameraCalibrationDialog _d;

        public IO(CameraCalibrationDialog d) => _d = d;

        public async Task<(double X, double Y)?> MoveToAsync(double x, double y, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var r = await _d._api.StageMoveToAsync((float)x, (float)y);   // a move always finishes
            return r.Ok && r.Value is { } s ? (s.X, s.Y) : null;
        }

        public async Task<GrayFrame?> GrabAsync(CancellationToken ct)
        {
            await Task.Delay(250, ct);   // let the image settle after the move
            return await CameraService.Current.GrabGrayAsync(3, ct);
        }

        public async Task<(double X, double Y)?> AskForFeatureAsync(string message, CancellationToken ct)
        {
            _d._mode = ClickMode.Locate;
            _d._locate = new TaskCompletionSource<(double U, double V)?>();
            _d.StageStatus.Text = message;
            _d.Refresh();
            using (ct.Register(() => _d._locate?.TrySetResult(null)))
            {
                var p = await _d._locate.Task;
                _d._mode = ClickMode.Pick;
                _d._locate = null;
                _d.Refresh();
                return p is { } q ? (q.U * _d._frameW, q.V * _d._frameH) : null;
            }
        }

        public void Report(string message, IReadOnlyList<(double X, double Y)> seen)
        {
            _d.StageStatus.Text = message;
            _d.View.Marks = seen.Select(s => (s.X / _d._frameW, s.Y / _d._frameH)).ToList();
        }
    }

    // ---------------- State ----------------

    private void Refresh()
    {
        bool open = CameraService.Current.IsOpen && CameraService.Current.OpenId == _cal.CameraId;
        CameraCombo.IsEnabled = !Locked && !Running;
        ChangeCameraButton.Visibility = Locked ? Visibility.Visible : Visibility.Collapsed;
        ChangeCameraButton.IsEnabled = !Running;
        CameraNote.Text = CameraService.Current.Error is { } err && !open ? err
            : Locked ? "The calibration belongs to this camera."
            : string.IsNullOrEmpty(_cal.CameraId) ? "Choose the camera that looks at the measurement spot, or None for no camera."
            : string.Empty;

        AlignButton.IsEnabled = !Running;
        MarkBeamToggle.IsEnabled = open && !Running;
        BeamStatus.Text = (_cal.HasBeam ? "Beam marked." : "Beam not marked yet.") + (_alignNote is { } note ? "  " + note : "");

        CalibrateButton.IsEnabled = open && _cal.HasBeam && _pick is not null && !Running && _mode != ClickMode.Test;
        StopButton.IsEnabled = Running;
        PickAgainButton.Visibility = _mode == ClickMode.Test && !Running ? Visibility.Visible : Visibility.Collapsed;
        if (string.IsNullOrEmpty(StageStatus.Text) && _cal.HasStage)
            StageStatus.Text = $"Calibrated {_cal.StageCalibrated:yyyy-MM-dd}: {_cal.PixelsPerMm:0} camera pixels per mm.";

        ClickHint.Text = !open ? "No camera image."
            : View.EditBeam ? "Drag the handles to fit the ellipse around the beam; a click centers it there."
            : _mode == ClickMode.Locate ? "Click the feature where it is now."
            : Running ? "Calibrating…"
            : _mode == ClickMode.Test ? "Click a spot: the stage brings it under the beam."
            : _cal.HasBeam ? (_pick is null ? "Click a distinct feature to follow." : "Feature picked: press Calibrate, or click another.")
            : "Mark the beam first (step 2).";

        IsPrimaryButtonEnabled = !Running;
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        try
        {
            CameraCalibrationStore.Save(_instrument, string.IsNullOrEmpty(_cal.CameraId) ? null : _cal);
        }
        catch (Exception ex)
        {
            AppLog.Error("Saving the camera calibration failed", ex);
            StageStatus.Text = $"The calibration could not be saved: {ex.Message}";
            args.Cancel = true;
        }
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!Running) return;
        _run?.Cancel();   // stop first; the dialog closes once the stage is back
        _locate?.TrySetResult(null);
        _closeWhenStopped = true;
        args.Cancel = true;
    }
}
