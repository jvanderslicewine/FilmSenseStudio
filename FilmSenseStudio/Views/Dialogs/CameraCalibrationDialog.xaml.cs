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
/// follows a boxed feature; the user clicks it when it cannot). The stage's known moves also give the image's
/// field of view in mm. The marked feature is found again in every new frame, so its box follows it as the stage
/// moves: that shows the tracking works. Saved with <see cref="CameraCalibrationStore"/>.
/// </summary>
public sealed partial class CameraCalibrationDialog : ContentDialog
{
    private enum ClickMode { Pick, Locate, Test }

    private static readonly double[] Identity = { 1, 0, 0, 1 };

    private readonly IFsApiService _api;
    private readonly string _instrument;
    private readonly DispatcherQueue _dispatcher;
    private CameraCalibration _cal;
    private ClickMode _mode = ClickMode.Pick;
    private BoxMark? _pick;
    private (double U, double V)? _spot;   // the exact spot within the box that is followed (the box center unless dragged)
    private string? _pickProblem;   // why the boxed feature can't be followed; null = it can (or not checked yet)
    private bool _pickChecked;
    private int _pickSerial;        // the latest box, so an older box's check doesn't overwrite it
    private CancellationTokenSource? _run;
    private TaskCompletionSource<(double U, double V)?>? _locate;
    private readonly DispatcherQueueTimer _poll;   // the expected-spot ring and the feature's tracking
    private bool _ticking;
    private int _frameW, _frameH;
    private bool _loading = true;
    private string? _alignNote;
    private bool _closeWhenStopped;
    private bool _closed;   // closed while something was still loading: it must not start the poll or take the camera's stream

    // Following the marked feature: its picture when marked, where the stage was then, and where it was last found.
    private FeatureTemplate? _trackTpl;
    private (double X, double Y)? _trackStage0;
    private bool _trackRTheta;
    private (double U, double V) _trackBox0;        // the box center when marked (fractions)
    private (double X, double Y) _trackOff;         // the spot's offset from the box center, as marked (pixels)
    private (double X, double Y)? _trackAt;         // the box center last found (pixels)
    private double[] _trackMap = Identity;          // how the feature looked last (image map since marked)
    private (double X, double Y)? _trackSample;     // calibrated: the box center's place on the sample (mm)
    private bool _trackLost;
    private (double X, double Y)? _ioStage;         // while calibrating or moving: where the stage was last put
    private bool _nearCenter;                       // an R-θ stage at the chuck's center: it can't be calibrated from there

    /// <summary>The calibration as saved (after Save).</summary>
    public CameraCalibration Calibration => _cal;

    public CameraCalibrationDialog(IFsApiService api, string instrument, CameraCalibration? existing)
    {
        InitializeComponent();
        _api = api;
        _instrument = instrument;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _cal = existing?.Clone() ?? new CameraCalibration();
        if (_cal.HasStage)
        {
            _mode = ClickMode.Test;
            ShowResult(InfoBarSeverity.Success, "Calibrated", $"{_cal.StageCalibrated:yyyy-MM-dd} · field of view {FieldOfView()}");
        }
        CameraService.Current.StateChanged += OnCameraStateChanged;
        _poll = _dispatcher.CreateTimer();
        _poll.Interval = TimeSpan.FromMilliseconds(400);
        _poll.Tick += async (_, _) => await TickAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            CameraService.Current.StateChanged -= OnCameraStateChanged;
            _poll.Stop();
        };
        Loaded += async (_, _) =>
        {
            await LoadCamerasAsync();
            if (!_closed) _poll.Start();   // closed while the camera opened: nothing more to poll
        };
        View.Beam = Beam();
        Refresh();
    }

    /// <summary>The "None" entry: Map mode without a camera.</summary>
    private static readonly CameraInfo NoCamera = new(string.Empty, "None");

    private BeamMark? Beam() => _cal.HasBeam ? new BeamMark(_cal.BeamU!.Value, _cal.BeamV!.Value, _cal.BeamRu!.Value, _cal.BeamRv!.Value) : null;

    private bool Locked => !string.IsNullOrEmpty(_cal.CameraId) && (_cal.HasBeam || _cal.HasStage);

    private bool Running => _run is not null;

    private bool CameraOpen => CameraService.Current.IsOpen && CameraService.Current.OpenId == _cal.CameraId;

    private async Task LoadCamerasAsync()
    {
        var list = (await CameraService.ListAsync()).ToList();
        if (_closed) return;
        // A calibrated camera that is unplugged still shows, so the lock is visible.
        if (!string.IsNullOrEmpty(_cal.CameraId) && list.All(c => c.Id != _cal.CameraId))
            list.Insert(0, new CameraInfo(_cal.CameraId, $"{_cal.CameraName} (not connected)"));
        list.Insert(0, NoCamera);
        CameraCombo.ItemsSource = list;
        CameraCombo.SelectedItem = list.FirstOrDefault(c => c.Id == _cal.CameraId) ?? NoCamera;
        _loading = false;
        if (CameraCombo.SelectedItem is CameraInfo { Id.Length: > 0 } cam) await CameraService.Current.OpenAsync(cam.Id);
        if (_closed) return;   // the Map panel has the stream back by now
        View.AttachPlayer();
        Refresh();
    }

    private void OnCameraStateChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_closed) return;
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
            ClearPick();
            View.Beam = null;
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
        ClearPick();
        _mode = ClickMode.Pick;
        View.Beam = null;
        View.ExpectedMark = null;
        MarkBeamToggle.IsChecked = false;
        View.EditBeam = false;
        HideResult();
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
                _alignNote = "Searching for signal…";
                Refresh();
                r = await _api.StageAutoAlignAsync(fromNominal: true, searchIfNoSignal: true);
            }
            _alignNote = r.Ok && r.Value is { Aligned: true } ? "Z aligned."
                : r.Value is { NoSignal: true } ? "No signal."
                : "Z align failed.";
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

    /// <summary>"Mark Beam" opens the ellipse for editing; the same button, now "Accept Beam Location", closes it.</summary>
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
                // A plain click outside the box boxes a square around the spot (inside the box the view drags the
                // crosshair instead).
                int fw = CameraService.Current.FrameWidth, fh = CameraService.Current.FrameHeight;
                if (fw <= 0 || fh <= 0) return;
                double side = 2 * TemplateMatcher.SuggestedHalfSize(fw, fh) + 1;
                await SetPickAsync(new BoxMark(p.U, p.V, side / fw, side / fh));
                break;
            case ClickMode.Test when !Running:
                await MoveUnderBeamAsync(p.U, p.V);
                break;
        }
    }

    /// <summary>The check: the clicked spot to the beam, by the calibration and then the camera's feedback.</summary>
    private async Task MoveUnderBeamAsync(double u, double v)
    {
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        Refresh();
        try
        {
            var st = await _api.GetStageAsync();
            if (st is null || !_cal.HasStage) return;
            _ioStage = (st.X, st.Y);
            var (x, y) = _cal.SampleAt(st.X, st.Y, u, v);
            if (!st.Reaches(x, y)) { ShowResult(InfoBarSeverity.Warning, "Not moved", "Out of the stage's reach."); return; }
            string how = st.Type == FsStageType.RTheta ? CameraCalibration.RThetaMoveText(st.X, st.Y, x, y) : $"to ({x:0.00}, {y:0.00}) mm";
            ShowResult(InfoBarSeverity.Informational, "Moving", $"{how}…");
            var io = new IO(this);
            var o = await CameraStageServo.CenterAsync(io, _cal, st.X, st.Y, u, v, ct);
            // An R-θ stage checks its own reach (Reaches is always true there): it refuses a move beyond it as BadArgument.
            if (o is null && io.LastStatus == FsApiStatus.BadArgument) ShowResult(InfoBarSeverity.Warning, "Not moved", "Out of the stage's reach.");
            else if (o is null) ShowResult(InfoBarSeverity.Error, "Not moved", "The stage did not move.");
            else if (o.Note is null)
                ShowResult(InfoBarSeverity.Success, "On the beam", $"{o.ErrorPx:0.0} px from the beam mark"
                    + (o.Corrections > 0 ? $", {o.Corrections} correction{(o.Corrections == 1 ? "" : "s")}" : "") + ".");
            else ShowResult(InfoBarSeverity.Warning, "Moved", o.Note);
        }
        catch (OperationCanceledException)
        {
            ShowResult(InfoBarSeverity.Informational, "Stopped", "The move was stopped.");
        }
        catch (Exception ex)
        {
            ShowResult(InfoBarSeverity.Error, "Not moved", ex.Message);
        }
        finally
        {
            _run?.Dispose();
            _run = null;
            Refresh();
            CloseIfAsked();
        }
    }

    private async void View_BoxDrawn(object? sender, BoxMark box)
    {
        if (_mode != ClickMode.Pick || Running) return;
        await SetPickAsync(box);
    }

    private void View_SpotMoved(object? sender, (double U, double V) p)
    {
        if (_mode != ClickMode.Pick || Running || _pick is not { } pick) return;
        _spot = p;
        // The spot's offset from the box, carried back to how the feature looked when marked.
        int w = CameraService.Current.FrameWidth, h = CameraService.Current.FrameHeight;
        double dx = (p.U - pick.U) * w, dy = (p.V - pick.V) * h, a = _trackMap[0], b = _trackMap[1], c = _trackMap[2], d = _trackMap[3];
        double det = a * d - b * c;
        _trackOff = Math.Abs(det) < 1e-9 ? (dx, dy) : ((d * dx - b * dy) / det, (-c * dx + a * dy) / det);
        Refresh();
    }

    /// <summary>
    /// The boxed feature, checked at once on a fresh frame (enough contrast, no copy elsewhere in the image); when it
    /// passes, its picture is kept so it can be found again as the stage moves.
    /// </summary>
    private async Task SetPickAsync(BoxMark box)
    {
        int serial = ++_pickSerial;
        ClearTracking();
        _pick = box;
        _spot = (box.U, box.V);
        _pickProblem = null;
        _pickChecked = false;
        View.PickBox = box;
        View.SpotMark = _spot;
        View.ExpectedMark = null;
        Refresh();
        string? problem;
        GrayFrame? f = null;
        try
        {
            f = await CameraService.Current.GrabGrayAsync(1, CancellationToken.None);
            problem = f is null ? "No camera image."
                : await Task.Run(() => CameraStageCalibrator.CheckFeature(f, Pixels(box, f.Width, f.Height)));
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }
        if (serial != _pickSerial) return;   // boxed again meanwhile
        _pickProblem = problem;
        _pickChecked = true;
        if (problem is null && f is not null && TemplateMatcher.Extract(f, Pixels(box, f.Width, f.Height)) is { } tpl)
        {
            var st = await SafeStageAsync();
            if (serial != _pickSerial) return;
            if (st is not null)
            {
                _trackTpl = tpl;
                _trackStage0 = (st.X, st.Y);
                _trackRTheta = st.Type == FsStageType.RTheta;
                _trackBox0 = (box.U, box.V);
                _trackAt = (box.U * f.Width, box.V * f.Height);
            }
        }
        Refresh();
    }

    private static FeatureBox Pixels(BoxMark b, int w, int h) => new(b.U * w, b.V * h, b.W * w, b.H * h);

    private void ClearPick()
    {
        _pickSerial++;
        _pick = null;
        _spot = null;
        _pickProblem = null;
        _pickChecked = false;
        View.PickBox = null;
        View.SpotMark = null;
        ClearTracking();
    }

    private void ClearTracking()
    {
        _trackTpl = null;
        _trackStage0 = null;
        _trackAt = null;
        _trackOff = (0, 0);
        _trackMap = Identity;
        _trackSample = null;
        _trackLost = false;
    }

    private void PickAgain_Click(object sender, RoutedEventArgs e)
    {
        _mode = ClickMode.Pick;
        ClearPick();
        View.ExpectedMark = null;
        HideResult();
        Refresh();
    }

    /// <summary>"8.24 × 6.18 mm": the image's span on the sample, from the stage calibration.</summary>
    private string FieldOfView()
    {
        if (_cal.FieldOfViewMm is not { } fov) return string.Empty;
        string F(double v) => v < 10 ? v.ToString("0.00") : v.ToString("0.0");
        return $"{F(fov.Width)} × {F(fov.Height)} mm";
    }

    private async Task<FsStageState?> SafeStageAsync()
    {
        try { return await _api.GetStageAsync(); }
        catch { return null; }
    }

    // ---------------- Following the feature ----------------

    /// <summary>Every 0.4 s: the ring where the calibration expects its spot, and the marked feature found again.</summary>
    private async Task TickAsync()
    {
        if (_ticking || _closed) return;
        _ticking = true;
        try
        {
            // While the stage is being moved here, where it was last put (the instrument is busy with the move).
            (double X, double Y)? st = _ioStage;
            if (!Running && await SafeStageAsync() is { } s)
            {
                st = (s.X, s.Y);
                bool near = s.Type == FsStageType.RTheta && CameraStageCalibrator.NearChuckCenter(s.X, s.Y);
                if (near != _nearCenter) { _nearCenter = near; Refresh(); }
            }
            // Not while the beam is being marked: redrawing the marks would end a handle drag part way.
            if (!Running && !View.EditBeam && _mode == ClickMode.Test && _cal.HasStage && _cal.FeatureX is double fx && _cal.FeatureY is double fy && st is { } p)
            {
                var (u, v) = _cal.ImageOf(p.X, p.Y, fx, fy);
                View.ExpectedMark = u >= 0 && u <= 1 && v >= 0 && v <= 1 ? (u, v) : null;
            }
            await TrackAsync(st);
        }
        catch { /* the next tick tries again */ }
        finally { _ticking = false; }
    }

    /// <summary>
    /// The marked feature in a fresh frame: searched around where it was last (or, calibrated, where the stage puts
    /// it), turned with the chuck on an R-θ stage. Its box and crosshair follow it; out of view, they hide.
    /// </summary>
    private async Task TrackAsync((double X, double Y)? st)
    {
        if (_trackTpl is not { } tpl || _trackStage0 is not { } s0 || _pick is not { } pick || View.EditBeam
            || _mode == ClickMode.Locate || !CameraOpen)
            return;
        var f = await CameraService.Current.GrabGrayAsync(1, CancellationToken.None);
        if (f is null || _trackTpl != tpl) return;
        int w = f.Width, h = f.Height;
        double turn = _trackRTheta && st is { } q ? Wrap(Math.Atan2(q.X, q.Y) - Math.Atan2(s0.X, s0.Y)) : 0;
        var maps = new List<double[]>();
        double cx, cy, radius;
        if (_mode == ClickMode.Test && _cal.HasStage && _trackSample is { } F && st is { } p)
        {
            var (u, v) = _cal.ImageOf(p.X, p.Y, F.X, F.Y);
            (cx, cy, radius) = (u * w, v * h, 0.2 * Math.Max(w, h));
            maps.Add(ImageTurn(_cal, w, h, _cal.Rotation * turn));
        }
        else
        {
            (cx, cy) = _trackAt ?? (pick.U * w, pick.V * h);
            radius = 0.35 * Math.Max(w, h);
            if (Math.Abs(turn) < 0.5 * Math.PI / 180) maps.Add(Identity);
            else foreach (double a in new[] { turn, -turn }) maps.Add(new[] { Math.Cos(a), -Math.Sin(a), Math.Sin(a), Math.Cos(a) });
        }
        var hit = await Task.Run(() =>
        {
            (double X, double Y, double Score, double[] A)? best = null;
            foreach (var m in maps)
                if (TemplateMatcher.Find(f, m == Identity ? tpl : tpl.Warped(m), cx, cy, radius) is { } r && (best is null || r.Score > best.Value.Score))
                    best = (r.X, r.Y, r.Score, m);
            return best;
        });
        if (_trackTpl != tpl) return;   // marked again meanwhile

        if (hit is not { Score: >= CameraStageCalibrator.MinScore } b)
        {
            if (!_trackLost)
            {
                _trackLost = true;
                View.PickBox = null;
                View.SpotMark = null;
                Refresh();
            }
            return;
        }
        var A = b.A;
        double sx = b.X + A[0] * _trackOff.X + A[1] * _trackOff.Y, sy = b.Y + A[2] * _trackOff.X + A[3] * _trackOff.Y;
        var box = pick with { U = b.X / w, V = b.Y / h, Angle = Math.Atan2(A[2] - A[1], A[0] + A[3]) };
        bool moved = _trackLost || View.PickBox is not { } shown
            || Math.Abs((shown.U - box.U) * w) > 1 || Math.Abs((shown.V - box.V) * h) > 1 || Math.Abs(shown.Angle - box.Angle) > 0.01;
        _trackAt = (b.X, b.Y);
        _trackMap = A;
        if (!moved) return;   // still: leave the marks alone (the crosshair may be being dragged)
        _trackLost = false;
        View.PickBox = box;
        View.SpotMark = (sx / w, sy / h);
        // Before calibrating, the marked box itself follows: Calibrate starts from where the feature is now.
        if (_mode == ClickMode.Pick && !Running)
        {
            _pick = box;
            _spot = (sx / w, sy / h);
        }
        Refresh();
    }

    /// <summary>How a small patch's picture changes when the chuck turns by t: M·R(t)·M⁻¹, M in pixels per mm.</summary>
    private static double[] ImageTurn(CameraCalibration cal, int w, int h, double t)
    {
        var mf = cal.Matrix!;
        double[] m = { mf[0] * w, mf[1] * w, mf[2] * h, mf[3] * h };
        double c = Math.Cos(t), s = Math.Sin(t), det = m[0] * m[3] - m[1] * m[2];
        double r00 = m[0] * c + m[1] * s, r01 = -m[0] * s + m[1] * c, r10 = m[2] * c + m[3] * s, r11 = -m[2] * s + m[3] * c;
        return new[] { (r00 * m[3] - r01 * m[2]) / det, (-r00 * m[1] + r01 * m[0]) / det, (r10 * m[3] - r11 * m[2]) / det, (-r10 * m[1] + r11 * m[0]) / det };
    }

    private static double Wrap(double t)
    {
        while (t > Math.PI) t -= 2 * Math.PI;
        while (t <= -Math.PI) t += 2 * Math.PI;
        return t;
    }

    // ---------------- Stage calibration ----------------

    /// <summary>R-θ at the chuck's center: the sample 1 mm off center, where the feature is then marked and calibrated.</summary>
    private async void OffCenter_Click(object sender, RoutedEventArgs e)
    {
        if (Running) return;
        _run = new CancellationTokenSource();
        ClearPick();   // a box drawn here would be on the image as it was
        HideResult();
        Refresh();
        try
        {
            var at = await new IO(this).MoveToAsync(0, 2 * CameraStageCalibrator.MinThetaRadius, alignZ: true, _run.Token);
            if (at is { } p) _nearCenter = CameraStageCalibrator.NearChuckCenter(p.X, p.Y);
            else ShowResult(InfoBarSeverity.Error, "Not moved", "The stage did not move.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Moving off the chuck's center failed", ex);
            ShowResult(InfoBarSeverity.Error, "Not moved", ex.Message);
        }
        finally
        {
            _run?.Dispose();
            _run = null;
            Refresh();
            CloseIfAsked();
        }
    }

    private async void Calibrate_Click(object sender, RoutedEventArgs e)
    {
        if (_pick is not { } pick || _spot is not { } spot || !_cal.HasBeam || Running || _pickProblem is not null) return;
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        View.EditBeam = false;
        MarkBeamToggle.IsChecked = false;
        View.ExpectedMark = null;
        ShowResult(InfoBarSeverity.Informational, "Calibrating", "Starting…");
        Refresh();
        FsStageState? start = null;
        bool done = false;
        try
        {
            start = await _api.GetStageAsync();
            if (start is null) { ShowResult(InfoBarSeverity.Error, "Not calibrated", "The stage position could not be read."); return; }
            _ioStage = (start.X, start.Y);
            var first = await CameraService.Current.GrabGrayAsync(1, ct);
            if (first is null) { ShowResult(InfoBarSeverity.Error, "Not calibrated", "No camera image."); return; }
            _frameW = first.Width;
            _frameH = first.Height;

            var outcome = await CameraStageCalibrator.RunAsync(new IO(this), start.X, start.Y,
                Pixels(pick, _frameW, _frameH), (spot.U * _frameW, spot.V * _frameH),
                _cal.BeamU!.Value * _frameW, _cal.BeamV!.Value * _frameH, start.Type == FsStageType.RTheta, ct);

            if (outcome.Fit is { } fit)
            {
                CameraStageCalibrator.Apply(_cal, fit, _frameW, _frameH);
                done = true;
                _mode = ClickMode.Test;
                // The feature keeps being followed; now the calibration also says where to look for it.
                if (_trackStage0 is { } s0) _trackSample = _cal.SamplePointAt(s0.X, s0.Y, _trackBox0.U, _trackBox0.V);
                double loose = Math.Max(2, 0.01 * Math.Min(_frameW, _frameH));
                if (fit.ResidualPx <= loose)
                    ShowResult(InfoBarSeverity.Success, "Calibrated", $"Field of view {FieldOfView()} · fit {fit.ResidualPx:0.0} px. Click a spot to test.");
                else
                    ShowResult(InfoBarSeverity.Warning, "Calibrated, loosely",
                        $"Fit {fit.ResidualPx:0.0} px (about {fit.ResidualPx / _cal.PixelsPerMm!.Value:0.00} mm). Try a sharper feature.");
            }
            else
            {
                View.PickBox = _pick;   // as marked, to try again
                View.SpotMark = _spot;
                ShowResult(InfoBarSeverity.Error, "Not calibrated", outcome.Error ?? "The calibration did not finish.");
            }
        }
        catch (OperationCanceledException)
        {
            ShowResult(InfoBarSeverity.Informational, "Not calibrated", "Stopped.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Camera stage calibration failed", ex);
            ShowResult(InfoBarSeverity.Error, "Not calibrated", ex.Message);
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
            CloseIfAsked();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _run?.Cancel();
        _locate?.TrySetResult(null);
    }

    /// <summary>
    /// At the end of every run (test move, off-center move, calibration): the dialog was closed during it, so it closes
    /// now, without saving. Posted: a run can end inside Dialog_Closing's Cancel(), where Hide() would be re-entrant.
    /// </summary>
    private void CloseIfAsked()
    {
        if (!_closeWhenStopped) return;
        _closeWhenStopped = false;
        _dispatcher.TryEnqueue(Hide);
    }

    /// <summary>The calibration's state over the image: progress, then the result.</summary>
    private void ShowResult(InfoBarSeverity severity, string title, string message)
    {
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private void HideResult() => ResultBar.IsOpen = false;

    /// <summary>The routine's stage, camera and user, on this dialog.</summary>
    private sealed class IO : ICameraStageIO
    {
        private readonly CameraCalibrationDialog _d;

        public IO(CameraCalibrationDialog d) => _d = d;

        /// <summary>The last move's answer (BadArgument: beyond the stage's reach).</summary>
        public FsApiStatus LastStatus { get; private set; } = FsApiStatus.Ok;

        public async Task<(double X, double Y)?> MoveToAsync(double x, double y, bool alignZ, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var r = await _d._api.StageMoveToAsync((float)x, (float)y);   // a move always finishes
            LastStatus = r.Status;
            if (!r.Ok || r.Value is not { } s) return null;
            _d._ioStage = (s.X, s.Y);
            // A sample that isn't flat sits at another height here, which moves where the oblique beam lands; the Z
            // align brings it back to the height the beam mark was set at. No signal here: carry on without it.
            if (alignZ && _d.AlignCheck.IsChecked == true)
                await ViewModels.MapMeasurementViewModel.AlignZOrRestoreAsync(_d._api, s, "Camera calibration");
            return (s.X, s.Y);
        }

        public async Task<GrayFrame?> GrabAsync(CancellationToken ct)
        {
            await Task.Delay(250, ct);   // let the image settle after the move
            return await CameraService.Current.GrabGrayAsync(3, ct, average: 4);
        }

        public async Task<(double X, double Y)?> AskForSpotAsync(string message, CancellationToken ct)
        {
            _d._mode = ClickMode.Locate;
            _d._locate = new TaskCompletionSource<(double U, double V)?>();
            _d.ShowResult(InfoBarSeverity.Warning, "Feature lost", message);
            _d.Refresh();
            using (ct.Register(() => _d._locate?.TrySetResult(null)))
            {
                var p = await _d._locate.Task;
                _d._mode = ClickMode.Pick;
                _d._locate = null;
                if (p is { } q) _d.View.SpotMark = q;   // where it was placed
                _d.Refresh();
                return p is { } r ? (r.U * _d._frameW, r.V * _d._frameH) : null;
            }
        }

        public void Report(string message, (double X, double Y)? found, FoundBox? box, (double X, double Y)? expected)
        {
            _d.ShowResult(InfoBarSeverity.Informational, "Calibrating", message);
            double w = _d._frameW, h = _d._frameH;
            // Where the routine found it; between sightings the tracking keeps the marks on the feature.
            if (found is { } f) _d.View.SpotMark = (f.X / w, f.Y / h);
            if (box is { } b && _d._pick is { } pick) _d.View.PickBox = new BoxMark(b.X / w, b.Y / h, pick.W, pick.H, b.Angle);
            _d.View.ExpectedMark = expected is { } x ? (x.X / w, x.Y / h) : null;
        }
    }

    // ---------------- State ----------------

    private void Refresh()
    {
        bool open = CameraOpen;
        CameraCombo.IsEnabled = !Locked && !Running;
        ChangeCameraButton.Visibility = Locked ? Visibility.Visible : Visibility.Collapsed;
        ChangeCameraButton.IsEnabled = !Running;
        CameraNote.Text = CameraService.Current.Error is { } err && !open ? err : string.Empty;
        CameraNote.Visibility = string.IsNullOrEmpty(CameraNote.Text) ? Visibility.Collapsed : Visibility.Visible;

        AlignButton.IsEnabled = !Running;
        MarkBeamToggle.IsEnabled = open && !Running;
        MarkBeamToggle.Content = MarkBeamToggle.IsChecked == true ? "Accept Beam Location" : "Mark Beam";
        BeamStatus.Text = (_cal.HasBeam ? "Marked." : "Not marked.") + (_alignNote is { } note ? "  " + note : "");

        CalibrateButton.IsEnabled = open && _cal.HasBeam && _pick is not null && _pickChecked && _pickProblem is null && !_trackLost
            && !Running && _mode != ClickMode.Test && !View.EditBeam && !_nearCenter;
        StopButton.IsEnabled = Running;
        PickAgainButton.Visibility = _mode == ClickMode.Test && !Running ? Visibility.Visible : Visibility.Collapsed;
        OffCenterButton.Visibility = _nearCenter && _mode == ClickMode.Pick && !Running ? Visibility.Visible : Visibility.Collapsed;
        StageStatus.Text = _cal.HasStage ? $"Calibrated {_cal.StageCalibrated:yyyy-MM-dd} · {FieldOfView()}" : string.Empty;

        View.DrawBox = open && _cal.HasBeam && _mode == ClickMode.Pick && !Running && !View.EditBeam;
        View.EditSpot = View.DrawBox && _pick is not null;
        ClickHint.Text = !open ? "No camera image."
            : View.EditBeam ? "Fit the ellipse to the beam."
            : _mode == ClickMode.Locate ? "Click the feature."
            : Running ? string.Empty
            : _trackLost ? "Feature out of view."
            : _mode == ClickMode.Test ? "Click a spot to bring it to the beam."
            : !_cal.HasBeam ? "Mark the beam first."
            : _nearCenter ? "The stage can't be calibrated at the chuck's center. Move Off Center, then box a feature there."
            : _pick is null ? "Drag a box around a distinct feature."
            : !_pickChecked ? "Checking…"
            : _pickProblem ?? "Drag the crosshair to the exact spot, then Calibrate.";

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
            ShowResult(InfoBarSeverity.Error, "Not saved", ex.Message);
            args.Cancel = true;
        }
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!Running) return;
        // Stop first; the dialog closes once the stage is back (CloseIfAsked). Asked before Cancel(): a run can end
        // inside it.
        _closeWhenStopped = true;
        _run?.Cancel();
        _locate?.TrySetResult(null);
        args.Cancel = true;
    }
}
