#nullable enable
using System;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Data;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The live signal of each LED drawn spectrally (the Signal Display): each LED's lineshape from its wavelength
/// calibration (peak, width, tails, asymmetry) scaled by its intensity, so the shapes show and their heights move
/// with the signal, each in its own colour; the value above each peak, faint intensity gridlines, labelled axes, in the
/// Film Sense font. The intensity axis is scaled to each reading (on 1-2-5 steps). Hover an LED for its wavelength and value.
/// </summary>
public sealed partial class LedSpectrumChart : UserControl
{
    private readonly Canvas _canvas = new();
    private double _scale;   // the intensity axis' top

    /// <summary>The Film Sense font, as on the graphs.</summary>
    private static readonly FontFamily FsFont = new("ms-appx:///Assets/Fonts/FilmSense-LightStandard.ttf#FilmSense Light");

    public LedSpectrumChart()
    {
        Content = _canvas;
        SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();

        var studio = new MenuFlyoutItem { Text = "Add to Plot Studio" };
        ToolTipService.SetToolTip(studio, "Adds the LEDs' signal as it is now to the Plot Studio workspace (each LED a shaded curve). Hold Shift while clicking to also open Plot Studio.");
        studio.Click += (_, _) =>
        {
            bool shift = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            AddToPlotStudio(shift);
        };
        // shown from RightTapped at the pointer (the chart sits inside the Signal Display flyout); the canvas needs a
        // background to be hit-tested at all -- without one only the drawn shapes take the click
        var menu = new MenuFlyout { Items = { studio } };
        _canvas.Background = new SolidColorBrush(Colors.Transparent);
        RightTapped += (_, e) =>
        {
            e.Handled = true;
            menu.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(this) });
        };
    }

    /// <summary>A snapshot of the chart in Plot Studio: each LED's shape times its intensity, in its colour, shaded under
    /// the line as here; without calibration, the intensities as points per LED number.</summary>
    private void AddToPlotStudio(bool open)
    {
        var values = Intensities;
        if (values is not { Length: > 0 }) return;
        var shapes = Lineshapes is { } given && given.Length == values.Length && given.All(s => s.W > 0) ? given : null;
        var series = new System.Collections.Generic.List<PlotSeries>();
        if (shapes is not null)
        {
            const int n = 240;
            for (int i = 0; i < values.Length; i++)
            {
                var s = shapes[i];
                double v = Math.Max(0, values[i]), a = s.P - Reach(s, left: true), b = s.P + Reach(s, left: false);
                var x = Enumerable.Range(0, n + 1).Select(k => a + (b - a) * k / n).ToArray();
                series.Add(new PlotSeries
                {
                    Name = $"LED {s.P:0} nm", X = x, Y = x.Select(xx => v * s.Evaluate(xx)).ToArray(),
                    Color = WavelengthColor(s.P), Thickness = 2, FillOpacity = FillAlpha / 255.0, YAxisLabel = "Intensity",
                });
            }
        }
        else
        {
            series.Add(new PlotSeries
            {
                Name = "LED signal", X = Enumerable.Range(1, values.Length).Select(i => (double)i).ToArray(),
                Y = values.Select(v => (double)Math.Max(0, v)).ToArray(), Color = LedColor, IsScatter = true, YAxisLabel = "Intensity",
            });
        }
        ViewModels.PlotStudioState.AddSeries(series, shapes is not null ? "Wavelength (nm)" : "LED", "add LED signal", open);
    }

    /// <summary>The shading under each LED's line (alpha).</summary>
    private const byte FillAlpha = 0x40;

    public static readonly DependencyProperty LineshapesProperty = DependencyProperty.Register(
        nameof(Lineshapes), typeof(LedLineshape[]), typeof(LedSpectrumChart), new PropertyMetadata(null, (d, _) => ((LedSpectrumChart)d).Redraw()));

    /// <summary>Each LED's lineshape, in LED order.</summary>
    public LedLineshape[]? Lineshapes
    {
        get => (LedLineshape[]?)GetValue(LineshapesProperty);
        set => SetValue(LineshapesProperty, value);
    }

    public static readonly DependencyProperty IntensitiesProperty = DependencyProperty.Register(
        nameof(Intensities), typeof(float[]), typeof(LedSpectrumChart), new PropertyMetadata(null, (d, _) => ((LedSpectrumChart)d).Redraw()));

    /// <summary>Each LED's intensity, in LED order.</summary>
    public float[]? Intensities
    {
        get => (float[]?)GetValue(IntensitiesProperty);
        set => SetValue(IntensitiesProperty, value);
    }

    private const double Left = 60, Right = 12, Top = 22, Bottom = 42;

    /// <summary>The colour without calibration to place it (a bar per LED).</summary>
    private static readonly Color LedColor = Color.FromArgb(255, 0x4F, 0x8D, 0xF7);

    /// <summary>
    /// An LED's colour from its centre wavelength: the visible spectrum (violet 380 nm to red 700 nm); UV LEDs violet,
    /// near-infrared ones past red toward brown (800 nm) and then gray (950 nm: invisible light). Kept bright enough to
    /// read on the dark theme.
    /// </summary>
    internal static Color WavelengthColor(double nm)
    {
        double r, g, b;
        if (nm < 380) (r, g, b) = (0.55, 0.25, 1.0);                       // UV
        else if (nm < 440) (r, g, b) = (0.55 * (440 - nm) / 60, 0.2 * (440 - nm) / 60, 1.0);
        else if (nm < 490) (r, g, b) = (0, (nm - 440) / 50, 1.0);
        else if (nm < 510) (r, g, b) = (0, 1.0, (510 - nm) / 20);
        else if (nm < 580) (r, g, b) = ((nm - 510) / 70, 1.0, 0);
        else if (nm < 645) (r, g, b) = (1.0, (645 - nm) / 65, 0);
        else if (nm <= 700) (r, g, b) = (1.0, 0, 0);
        else if (nm <= 800) (r, g, b) = Mix((1.0, 0, 0), Brown, (nm - 700) / 100);  // near IR: red to brown...
        else (r, g, b) = Mix(Brown, Gray, Math.Min(1, (nm - 800) / 150));           // ...to gray (850 brownish, 950 gray)
        // Pure blue is hard to see on a dark background: lift every colour a little toward white.
        byte C(double v) => (byte)Math.Round(255 * (0.15 + 0.85 * Math.Clamp(v, 0, 1)));
        return Color.FromArgb(255, C(r), C(g), C(b));
    }

    private static readonly (double R, double G, double B) Brown = (0.62, 0.36, 0.20), Gray = (0.58, 0.58, 0.58);

    private static (double, double, double) Mix((double R, double G, double B) a, (double R, double G, double B) b, double t)
        => (a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);

    // Text and grid ink from this control's own theme (it can sit in a flyout or a window of its own).
    private Brush Ink(byte alpha) => new SolidColorBrush(ActualTheme == ElementTheme.Light
        ? Color.FromArgb(alpha, 0, 0, 0) : Color.FromArgb(alpha, 255, 255, 255));

    private void Redraw()
    {
        _canvas.Children.Clear();
        double w = ActualWidth, h = ActualHeight;
        var values = Intensities;
        if (w < 120 || h < 80 || values is not { Length: > 0 }) return;
        var shapes = Lineshapes is { } given && given.Length == values.Length && given.All(s => s.W > 0) ? given : null;
        double plotW = w - Left - Right, plotH = h - Top - Bottom;

        // Intensity axis: scaled to this reading (the tallest LED with room for its label), on a 1-2-5 top so it only
        // changes when the signal crosses one.
        double max = values.Max();
        _scale = NiceCeiling(max > 0 ? max * 1.15 : 1);
        double step = _scale / 4;
        string tickFormat = "0." + new string('#', Math.Clamp((int)Math.Ceiling(-Math.Log10(step)) + 2, 0, 4));

        // Wavelength axis: each LED's shape out to where it has faded, in 50 nm steps (LED numbers without shapes).
        double x0, x1;
        if (shapes is not null)
        {
            x0 = Math.Floor(shapes.Min(s => s.P - Reach(s, left: true)) / 50) * 50;
            x1 = Math.Ceiling(shapes.Max(s => s.P + Reach(s, left: false)) / 50) * 50;
        }
        else
        {
            x0 = 0.5;
            x1 = values.Length + 0.5;
        }
        double X(double v) => Left + (v - x0) / (x1 - x0) * plotW;
        double Y(double v) => Top + plotH - Math.Min(v, _scale) / _scale * plotH;

        var grid = Ink(0x30);
        var muted = Ink(0x9E);
        var ink = Ink(0xE4);

        // Gridlines and intensity labels (4 steps), recessive.
        for (int i = 0; i <= 4; i++)
        {
            double v = _scale * i / 4, y = Y(v);
            _canvas.Children.Add(new Line { X1 = Left, X2 = Left + plotW, Y1 = y, Y2 = y, Stroke = grid, StrokeThickness = i == 0 ? 1 : 0.5 });
            Place(Label(v.ToString(tickFormat, CultureInfo.CurrentCulture), muted), 20, y - 8, Left - 26, TextAlignment.Right);
        }
        if (shapes is not null)
        {
            for (double t = Math.Ceiling(x0 / 100) * 100; t <= x1; t += 100)
                Place(Label(t.ToString("0", CultureInfo.CurrentCulture), muted), X(t) - 20, Top + plotH + 4, 40, TextAlignment.Center);
        }

        // Axis titles: intensity up the left side, wavelength (or the LED number) along the bottom.
        Place(Label(shapes is not null ? "Wavelength (nm)" : "LED", ink, 12), Left, Top + plotH + 20, plotW, TextAlignment.Center);
        var yTitle = Label("Intensity", ink, 12);
        yTitle.RenderTransform = new RotateTransform { Angle = -90 };
        Place(yTitle, 0, Top + plotH, plotH, TextAlignment.Center);

        for (int i = 0; i < values.Length; i++)
        {
            double v = Math.Max(0, values[i]);
            double peakX;
            if (shapes is not null)
            {
                // The LED's shape (peak 1) times its intensity, in the LED's own colour: a filled area with a 2 px outline.
                var s = shapes[i];
                var color = WavelengthColor(s.P);
                var line = new SolidColorBrush(color);
                var fill = new SolidColorBrush(Color.FromArgb(FillAlpha, color.R, color.G, color.B));
                double a = Math.Max(x0, s.P - Reach(s, left: true)), b = Math.Min(x1, s.P + Reach(s, left: false));
                var outline = new PointCollection();
                var area = new PointCollection { new Point(X(a), Y(0)) };
                const int n = 120;
                for (int k = 0; k <= n; k++)
                {
                    double x = a + (b - a) * k / n;
                    var p = new Point(X(x), Y(v * s.Evaluate(x)));
                    outline.Add(p);
                    area.Add(p);
                }
                area.Add(new Point(X(b), Y(0)));
                var shape = new Polygon { Points = area, Fill = fill };
                ToolTipService.SetToolTip(shape, $"{s.P:0} nm: {v.ToString("0.000", CultureInfo.CurrentCulture)}");
                _canvas.Children.Add(shape);
                _canvas.Children.Add(new Polyline { Points = outline, Stroke = line, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
                peakX = X(s.P);
            }
            else
            {
                // No calibration to draw from: a plain bar per LED.
                peakX = X(i + 1);
                double barW = Math.Clamp(plotW / (values.Length * 2.4), 6, 26);
                var bar = new Border { Width = barW, Height = Math.Max(1, Top + plotH - Y(v)), Background = new SolidColorBrush(LedColor), CornerRadius = new CornerRadius(4, 4, 0, 0) };
                Canvas.SetLeft(bar, peakX - barW / 2);
                Canvas.SetTop(bar, Y(v));
                _canvas.Children.Add(bar);
                Place(Label((i + 1).ToString(CultureInfo.CurrentCulture), muted), peakX - 12, Top + plotH + 4, 24, TextAlignment.Center);
            }
            Place(Label(v.ToString(v >= 100 ? "0.00" : v >= 1 ? "0.000" : "0.0000", CultureInfo.CurrentCulture), ink), peakX - 30, Y(v) - 17, 60, TextAlignment.Center);
        }
    }

    /// <summary>How far from its peak an LED's shape is drawn on one side (nm): its half width and four tail lengths.</summary>
    private static double Reach(LedLineshape s, bool left)
    {
        double half = 0.5 * s.W * (1 + (left ? -s.S : s.S));
        double tail = Math.Max(1, left ? s.E_L : s.E_R);
        return Math.Clamp(half + 4 * tail, 10, 200);
    }

    private static TextBlock Label(string text, Brush brush, double size = 11) => new() { Text = text, FontSize = size, Foreground = brush, FontFamily = FsFont };

    private void Place(TextBlock t, double left, double top, double width, TextAlignment align)
    {
        t.Width = width;
        t.TextAlignment = align;
        Canvas.SetLeft(t, left);
        Canvas.SetTop(t, top);
        _canvas.Children.Add(t);
    }

    /// <summary>1, 2 or 5 × a power of ten at or above <paramref name="v"/>.</summary>
    private static double NiceCeiling(double v)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (double m in new[] { 1.0, 2.0, 5.0, 10.0 })
            if (m * p >= v) return m * p;
        return 10 * p;
    }
}
