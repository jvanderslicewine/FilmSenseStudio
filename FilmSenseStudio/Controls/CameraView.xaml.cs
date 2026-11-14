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

    private enum Drag { None, Move, Height, Width }

    private Drag _drag;
    private FrameworkElement? _dragKnob;
    private BeamMark? _beam;
    private bool _editBeam;
    private (double U, double V)? _pick;
    private IReadOnlyList<(double U, double V)> _marks = Array.Empty<(double, double)>();
    private bool _stillMode;
    private CameraStill? _still;
    private string? _stillLabel;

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

    public BeamMark? Beam
    {
        get => _beam;
        set { _beam = value; Redraw(); }
    }

    public bool EditBeam
    {
        get => _editBeam;
        set { _editBeam = value; Redraw(); }
    }

    /// <summary>The picked feature (a crosshair), or null.</summary>
    public (double U, double V)? Pick
    {
        get => _pick;
        set { _pick = value; Redraw(); }
    }

    /// <summary>Where the feature has been found (small rings).</summary>
    public IReadOnlyList<(double U, double V)> Marks
    {
        get => _marks;
        set { _marks = value ?? Array.Empty<(double, double)>(); Redraw(); }
    }

    /// <summary>Shows the camera's stream (call again after another view showed it, or after <see cref="ShowStill"/>).</summary>
    public void AttachPlayer()
    {
        _stillMode = false;
        _still = null;
        _stillLabel = null;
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
    /// A fixed picture in place of the live stream (a map run shows each point's picture), labeled at its top left.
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
        _stillLabel = label;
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
        Overlay.Children.Clear();
        if (Root.ActualWidth < 10 || Root.ActualHeight < 10) return;
        var r = VideoRect();

        foreach (var (u, v) in _marks)
        {
            var p = ToScreen(r, u, v);
            Add(new Ellipse { Width = 10, Height = 10, Stroke = new SolidColorBrush(MarkColor), StrokeThickness = 1.5, IsHitTestVisible = false }, p.X - 5, p.Y - 5);
        }
        if (_pick is { } pk)
        {
            var p = ToScreen(r, pk.U, pk.V);
            var brush = new SolidColorBrush(MarkColor);
            Overlay.Children.Add(new Line { X1 = p.X - 9, Y1 = p.Y, X2 = p.X + 9, Y2 = p.Y, Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false });
            Overlay.Children.Add(new Line { X1 = p.X, Y1 = p.Y - 9, X2 = p.X, Y2 = p.Y + 9, Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false });
        }
        if (_stillMode && !string.IsNullOrEmpty(_stillLabel))
        {
            Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                IsHitTestVisible = false,
                Child = new TextBlock { Text = _stillLabel, FontSize = 12, Foreground = new SolidColorBrush(Colors.White) },
            }, r.X + 6, r.Y + 6);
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
        if (_drag == Drag.None || _beam is not { } b) return;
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
        _dragKnob?.ReleasePointerCapture(e.Pointer);
        _dragKnob = null;
        bool was = _drag != Drag.None;
        _drag = Drag.None;
        Redraw();
        if (was && _beam is { } b) BeamEdited?.Invoke(this, b);
        e.Handled = true;
    }

    private void Overlay_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || _stillMode) return;
        var r = VideoRect();
        var pos = e.GetCurrentPoint(Overlay).Position;
        if (!r.Contains(pos) || r.Width <= 0) return;
        ImageClicked?.Invoke(this, ((pos.X - r.X) / r.Width, (pos.Y - r.Y) / r.Height));
    }
}
