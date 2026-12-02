#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using FilmSenseStudio.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>The beam ellipse: center (U, V) and semi-axes, as fractions of the image width and height.</summary>
public readonly record struct BeamMark(double U, double V, double Ru, double Rv);

/// <summary>A box around a feature: center (U, V) and size, as fractions of the image width and height, turned by Angle (radians, in the image).</summary>
public readonly record struct BoxMark(double U, double V, double W, double H, double Angle = 0);

/// <summary>
/// The camera's live image (<see cref="CameraService"/>), or a fixed picture (<see cref="ShowStill"/>), with marks over it. Image positions are fractions
/// of the frame's width and height, matching <see cref="Analysis.Mapping.CameraCalibration"/>. While
/// <see cref="EditBeam"/> is on, the beam ellipse is drawn with handles, as the oscillator editor's: the
/// center dot moves it, the box on top sets its height and the box on the right its width.
/// </summary>
public sealed partial class CameraView : UserControl
{
    private const double KnobSize = 14;
    private static readonly Color BeamColor = Color.FromArgb(255, 255, 90, 82);
    private static readonly Color BoxColor = Color.FromArgb(255, 120, 210, 140);
    private static readonly Color MarkColor = Color.FromArgb(255, 80, 200, 255);
    private static readonly Color ExpectedColor = Color.FromArgb(255, 255, 196, 0);

    private enum Drag { None, Move, Height, Width }

    private Drag _drag;
    private FrameworkElement? _dragKnob;
    private BeamMark? _beam;
    private bool _editBeam;
    private BoxMark? _box;
    private Point? _boxStart;   // where a box drag began (overlay coordinates)
    private Rectangle? _rubber;
    private (double U, double V)? _spot, _expected;
    private bool _stillMode;
    private CameraStill? _still;
    private string? _label;

    public CameraView()
    {
        InitializeComponent();
    }

    /// <summary>Takes the full width it is given and the height the camera's aspect ratio needs.</summary>
    public bool FitWidth { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!FitWidth || !double.IsFinite(availableSize.Width)) return base.MeasureOverride(availableSize);
        double fw = CameraService.Current.FrameWidth, fh = CameraService.Current.FrameHeight;
        if (fw <= 0 || fh <= 0) { fw = 4; fh = 3; }
        var size = new Size(availableSize.Width, availableSize.Width * fh / fw);
        base.MeasureOverride(size);
        return size;
    }

    /// <summary>The beam ellipse of a calibration, or null when it has none.</summary>
    public static BeamMark? BeamOf(Analysis.Mapping.CameraCalibration? c) =>
        c is { HasBeam: true } ? new BeamMark(c.BeamU!.Value, c.BeamV!.Value, c.BeamRu!.Value, c.BeamRv!.Value) : null;

    /// <summary>A click on the image, at (U, V).</summary>
    public event EventHandler<(double U, double V)>? ImageClicked;

    /// <summary>The beam ellipse was moved or resized with its handles.</summary>
    public event EventHandler<BeamMark>? BeamEdited;

    /// <summary>A box was dragged out on the image (only while <see cref="DrawBox"/> is on; a plain click stays a click).</summary>
    public event EventHandler<BoxMark>? BoxDrawn;

    /// <summary>A drag on the image draws a box (<see cref="BoxDrawn"/>) instead of clicking.</summary>
    public bool DrawBox { get; set; }

    /// <summary>While <see cref="DrawBox"/> is on: pressing inside <see cref="PickBox"/> drags the crosshair (<see cref="SpotMark"/>) within it.</summary>
    public bool EditSpot { get; set; }

    /// <summary>The crosshair was dragged to a new spot inside the box.</summary>
    public event EventHandler<(double U, double V)>? SpotMoved;

    private bool _spotDrag;

    // The marks redraw only when they change: a redraw rebuilds the beam's handles, which ends a handle drag.
    public BeamMark? Beam
    {
        get => _beam;
        set
        {
            if (_beam == value) return;
            _beam = value;
            Redraw();
        }
    }

    public bool EditBeam
    {
        get => _editBeam;
        set
        {
            if (_editBeam == value) return;
            _editBeam = value;
            Redraw();
        }
    }

    /// <summary>The boxed feature, or null.</summary>
    public BoxMark? PickBox
    {
        get => _box;
        set
        {
            if (_box == value) return;
            _box = value;
            Redraw();
        }
    }

    /// <summary>The followed spot, where it is now (a crosshair), or null.</summary>
    public (double U, double V)? SpotMark
    {
        get => _spot;
        set
        {
            if (_spot == value) return;
            _spot = value;
            Redraw();
        }
    }

    /// <summary>Where the calibration expects the spot to be now (a ring), or null.</summary>
    public (double U, double V)? ExpectedMark
    {
        get => _expected;
        set
        {
            if (_expected == value) return;
            _expected = value;
            Redraw();
        }
    }

    /// <summary>A caption at the image's bottom left (a still's place, a map run's step on the live image); null or empty: none.</summary>
    public string? Label
    {
        get => _label;
        set
        {
            if (_label == value) return;
            _label = value;
            Redraw();
        }
    }

    /// <summary>Shows the camera's stream, with no label (call again after another view showed it, or after <see cref="ShowStill"/>).</summary>
    public void AttachPlayer()
    {
        _stillMode = false;
        _still = null;
        _label = null;
        StillImage.Source = null;
        StillImage.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Visible;
        try { Preview.SetMediaPlayer(CameraService.Current.Player); }
        catch (Exception ex) { AppLog.Error("Camera preview could not attach", ex); }
        if (FitWidth) InvalidateMeasure();   // the frame size is known once the camera is open
        Redraw();
    }

    public void DetachPlayer()
    {
        try { Preview.SetMediaPlayer(null); }
        catch { /* nothing shown */ }
    }

    /// <summary>
    /// A fixed picture in place of the live stream (a selected map point's picture), labeled at its bottom left.
    /// A null picture leaves the image dark. Clicks are ignored meanwhile: the picture isn't where the stage is now.
    /// </summary>
    public void ShowStill(CameraStill? still, string? label)
    {
        if (!_stillMode)
        {
            DetachPlayer();
            Preview.Visibility = Visibility.Collapsed;
            StillImage.Visibility = Visibility.Visible;
            _stillMode = true;
        }
        if (!ReferenceEquals(still, _still))
        {
            _still = still;
            StillImage.Source = still is null ? null : ToBitmap(still);
        }
        _label = label;
        Redraw();
    }

    private static WriteableBitmap ToBitmap(CameraStill s)
    {
        var bitmap = new WriteableBitmap(s.Width, s.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(s.Bgra, 0, s.Bgra.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>Where the frame is drawn inside the control (Uniform: letterboxed).</summary>
    private Rect VideoRect()
    {
        double w = Root.ActualWidth, h = Root.ActualHeight;
        double fw = _still?.Width ?? CameraService.Current.FrameWidth, fh = _still?.Height ?? CameraService.Current.FrameHeight;
        if (fw <= 0 || fh <= 0) { fw = 4; fh = 3; }
        double scale = Math.Min(w / fw, h / fh);
        double dw = fw * scale, dh = fh * scale;
        return new Rect((w - dw) / 2, (h - dh) / 2, dw, dh);
    }

    private Point ToScreen(Rect r, double u, double v) => new(r.X + u * r.Width, r.Y + v * r.Height);

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        EndBeamDrag();   // the handles are rebuilt: a drag on the old ones is over
        Overlay.Children.Clear();
        if (Root.ActualWidth < 10 || Root.ActualHeight < 10) return;
        var r = VideoRect();

        if (_expected is { } ex)
        {
            var p = ToScreen(r, ex.U, ex.V);
            Add(new Ellipse { Width = 18, Height = 18, Stroke = new SolidColorBrush(ExpectedColor), StrokeThickness = 2, IsHitTestVisible = false }, p.X - 9, p.Y - 9);
        }
        if (_spot is { } sp)
        {
            // A crosshair with an open center, so the spot itself stays visible.
            var p = ToScreen(r, sp.U, sp.V);
            var brush = new SolidColorBrush(MarkColor);
            foreach (var (x1, y1, x2, y2) in new[] { (-12.0, 0.0, -4.0, 0.0), (4.0, 0.0, 12.0, 0.0), (0.0, -12.0, 0.0, -4.0), (0.0, 4.0, 0.0, 12.0) })
                Overlay.Children.Add(new Line { X1 = p.X + x1, Y1 = p.Y + y1, X2 = p.X + x2, Y2 = p.Y + y2, Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false });
        }
        if (_box is { } bx)
        {
            // Turned with the chuck when it was found turned (the frame is drawn at one scale, so turning on screen
            // is turning in the image).
            var c = ToScreen(r, bx.U, bx.V);
            double hw = Math.Max(1, bx.W * r.Width / 2), hh = Math.Max(1, bx.H * r.Height / 2);
            double cs = Math.Cos(bx.Angle), sn = Math.Sin(bx.Angle);
            var corners = new PointCollection();
            foreach (var (dx, dy) in new[] { (-hw, -hh), (hw, -hh), (hw, hh), (-hw, hh) })
                corners.Add(new Point(c.X + cs * dx - sn * dy, c.Y + sn * dx + cs * dy));
            Overlay.Children.Add(new Polygon { Points = corners, Stroke = new SolidColorBrush(MarkColor), StrokeThickness = 2, IsHitTestVisible = false });
        }
        _rubber = null;   // cleared with the overlay; a drag in progress makes a new one
        if (!string.IsNullOrEmpty(_label))
        {
            // At the bottom left (user); the top left has the Live view button.
            var label = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                IsHitTestVisible = false,
                Child = new TextBlock { Text = _label, FontSize = 12, Foreground = new SolidColorBrush(Colors.White) },
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Add(label, r.X + 6, r.Y + r.Height - 6 - label.DesiredSize.Height);
        }

        _beamRing = null;
        _knobs.Clear();
        if (_beam is null) return;
        _beamRing = new Ellipse { Stroke = new SolidColorBrush(BeamColor), StrokeThickness = 2, IsHitTestVisible = false };
        Overlay.Children.Add(_beamRing);
        if (_editBeam)
        {
            _knobs.Add(Knob(new Ellipse(), BeamColor, Drag.Move, "Drag to move the beam"));
            _knobs.Add(Knob(new Rectangle { RadiusX = 2, RadiusY = 2 }, BoxColor, Drag.Height, "Drag to set the beam's height"));
            _knobs.Add(Knob(new Rectangle { RadiusX = 2, RadiusY = 2 }, BoxColor, Drag.Width, "Drag to set the beam's width"));
            foreach (var k in _knobs) Overlay.Children.Add(k);
        }
        PlaceBeam();
    }

    private Ellipse? _beamRing;
    private readonly List<Shape> _knobs = new();

    /// <summary>Positions the ring and its handles (also during a drag, which must keep the dragged knob and its capture).</summary>
    private void PlaceBeam()
    {
        if (_beam is not { } b || _beamRing is null) return;
        var r = VideoRect();
        var c = ToScreen(r, b.U, b.V);
        double rx = b.Ru * r.Width, ry = b.Rv * r.Height;
        _beamRing.Width = 2 * rx;
        _beamRing.Height = 2 * ry;
        Canvas.SetLeft(_beamRing, c.X - rx);
        Canvas.SetTop(_beamRing, c.Y - ry);
        foreach (var k in _knobs)
        {
            var (x, y) = (Drag)k.Tag switch
            {
                Drag.Move => (c.X, c.Y),
                Drag.Height => (c.X, c.Y - ry),
                _ => (c.X + rx, c.Y),
            };
            Canvas.SetLeft(k, x - KnobSize / 2);
            Canvas.SetTop(k, y - KnobSize / 2);
        }
    }

    private void Add(UIElement el, double left, double top)
    {
        Canvas.SetLeft(el, left);
        Canvas.SetTop(el, top);
        Overlay.Children.Add(el);
    }

    private Shape Knob(Shape s, Color fill, Drag kind, string tip)
    {
        s.Width = KnobSize;
        s.Height = KnobSize;
        s.Fill = new SolidColorBrush(fill);
        s.Stroke = new SolidColorBrush(Colors.White);
        s.StrokeThickness = 2;
        s.Tag = kind;
        ToolTipService.SetToolTip(s, tip);
        s.PointerPressed += Knob_PointerPressed;
        s.PointerMoved += Knob_PointerMoved;
        s.PointerReleased += Knob_PointerReleased;
        s.PointerCaptureLost += Knob_PointerCaptureLost;
        return s;
    }

    private void Knob_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement k || k.Tag is not Drag kind) return;
        _drag = kind;
        _dragKnob = k;
        k.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Knob_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Only while pressed: hovering over a handle never moves the beam.
        if (_drag == Drag.None || !e.Pointer.IsInContact || _beam is not { } b) return;
        var r = VideoRect();
        if (r.Width <= 0 || r.Height <= 0) return;
        var pos = e.GetCurrentPoint(Overlay).Position;
        double u = Math.Clamp((pos.X - r.X) / r.Width, 0, 1), v = Math.Clamp((pos.Y - r.Y) / r.Height, 0, 1);
        double minU = 3 / r.Width, minV = 3 / r.Height;
        _beam = _drag switch
        {
            Drag.Move => b with { U = u, V = v },
            Drag.Height => b with { Rv = Math.Max(minV, Math.Abs(b.V - v)) },
            _ => b with { Ru = Math.Max(minU, Math.Abs(u - b.U)) },
        };
        PlaceBeam();
        e.Handled = true;
    }

    private void Knob_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var knob = _dragKnob;
        EndBeamDrag();
        knob?.ReleasePointerCapture(e.Pointer);
        Redraw();
        e.Handled = true;
    }

    /// <summary>The handle lost the pointer (another window, the system) before it was released: the drag ends there.</summary>
    private void Knob_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _dragKnob)) EndBeamDrag();
    }

    /// <summary>
    /// A handle drag ends (released, its capture lost, or the handles redrawn). The beam as dragged is the new one, so
    /// the owner keeps the beam that is drawn.
    /// </summary>
    private void EndBeamDrag()
    {
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        _dragKnob = null;
        if (_beam is { } b) BeamEdited?.Invoke(this, b);
    }

    private void Overlay_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || _stillMode) return;
        var r = VideoRect();
        var pos = e.GetCurrentPoint(Overlay).Position;
        if (!r.Contains(pos) || r.Width <= 0) return;
        if (DrawBox && EditSpot && _box is { } bx && Math.Abs((pos.X - r.X) / r.Width - bx.U) <= bx.W / 2 && Math.Abs((pos.Y - r.Y) / r.Height - bx.V) <= bx.H / 2)
        {
            // Inside the box: the crosshair jumps here and follows the drag.
            _spotDrag = true;
            _spot = InBox(r, pos);
            Overlay.CapturePointer(e.Pointer);
            Redraw();
            e.Handled = true;
            return;
        }
        if (DrawBox)
        {
            // Decided on release: a drag is a box, a press without one a click.
            _boxStart = pos;
            Overlay.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }
        ImageClicked?.Invoke(this, ((pos.X - r.X) / r.Width, (pos.Y - r.Y) / r.Height));
    }

    private Point Inside(Rect r, Point p) => new(Math.Clamp(p.X, r.X, r.X + r.Width), Math.Clamp(p.Y, r.Y, r.Y + r.Height));

    /// <summary>A point on the overlay as image fractions, kept inside the box.</summary>
    private (double U, double V) InBox(Rect r, Point pos)
    {
        var bx = _box!.Value;
        return (Math.Clamp((pos.X - r.X) / r.Width, bx.U - bx.W / 2, bx.U + bx.W / 2),
                Math.Clamp((pos.Y - r.Y) / r.Height, bx.V - bx.H / 2, bx.V + bx.H / 2));
    }

    private void Overlay_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_spotDrag && _box is not null)
        {
            _spot = InBox(VideoRect(), e.GetCurrentPoint(Overlay).Position);
            Redraw();
            e.Handled = true;
            return;
        }
        if (_boxStart is not { } a) return;
        var b = Inside(VideoRect(), e.GetCurrentPoint(Overlay).Position);
        if (_rubber is null)
        {
            _rubber = new Rectangle { Stroke = new SolidColorBrush(MarkColor), StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false };
            Overlay.Children.Add(_rubber);
        }
        _rubber.Width = Math.Abs(b.X - a.X);
        _rubber.Height = Math.Abs(b.Y - a.Y);
        Canvas.SetLeft(_rubber, Math.Min(a.X, b.X));
        Canvas.SetTop(_rubber, Math.Min(a.Y, b.Y));
        e.Handled = true;
    }

    private void Overlay_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_spotDrag)
        {
            _spotDrag = false;
            Overlay.ReleasePointerCapture(e.Pointer);
            if (_box is not null) _spot = InBox(VideoRect(), e.GetCurrentPoint(Overlay).Position);
            Redraw();
            if (_spot is { } s) SpotMoved?.Invoke(this, s);
            e.Handled = true;
            return;
        }
        if (_boxStart is not { } a) return;
        _boxStart = null;
        Overlay.ReleasePointerCapture(e.Pointer);
        if (_rubber is not null) { Overlay.Children.Remove(_rubber); _rubber = null; }
        var r = VideoRect();
        if (r.Width <= 0 || r.Height <= 0) return;
        var b = Inside(r, e.GetCurrentPoint(Overlay).Position);
        e.Handled = true;
        if (Math.Abs(b.X - a.X) < 6 && Math.Abs(b.Y - a.Y) < 6)
        {
            ImageClicked?.Invoke(this, ((a.X - r.X) / r.Width, (a.Y - r.Y) / r.Height));
            return;
        }
        double u0 = (Math.Min(a.X, b.X) - r.X) / r.Width, u1 = (Math.Max(a.X, b.X) - r.X) / r.Width;
        double v0 = (Math.Min(a.Y, b.Y) - r.Y) / r.Height, v1 = (Math.Max(a.Y, b.Y) - r.Y) / r.Height;
        BoxDrawn?.Invoke(this, new BoxMark((u0 + u1) / 2, (v0 + v1) / 2, u1 - u0, v1 - v0));
    }

    private void Overlay_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_spotDrag)
        {
            _spotDrag = false;
            if (_spot is { } s) SpotMoved?.Invoke(this, s);
            return;
        }
        if (_boxStart is null) return;
        _boxStart = null;
        if (_rubber is not null) { Overlay.Children.Remove(_rubber); _rubber = null; }
    }
}
