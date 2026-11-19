using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FilmSense.Sdk.Ui;

/// <summary>
/// FS Studio's spectral graph of N, C and S against wavelength: N and C on the left axis, S on the right, the
/// measurement as dots in N / C / S colours (measured points are never joined). With <see cref="Smooth"/> on (FS
/// Studio's Smooth plot, the default) the model is a smooth DOTTED curve on a 1 nm grid in each channel's colour, so you
/// see the model between the LED wavelengths; off, the model is drawn dashed in white at the measured wavelengths.
/// <code>
/// var plot = new SpectrumPlot();
/// plot.Show(data, model);                          // again whenever the model changes (model.Changed)
/// </code>
/// </summary>
public sealed class SpectrumPlot : UserControl
{
    private static readonly Color NColor = Colors.DeepSkyBlue, CColor = Colors.MediumSpringGreen, SColor = Colors.Orange;
    private const double Left = 52, Right = 52, Top = 10, Bottom = 42;

    private readonly Canvas _canvas = new();
    private readonly StackPanel _legend = new() { Orientation = Orientation.Horizontal, Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock _title = new()
    {
        FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4),
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private Measurement? _data;
    private FilmModel? _model;
    private int _angle;
    private bool _smooth = true;
    private (double[] Wl, double[] N, double[] C, double[] S)? _measured, _curve;

    public SpectrumPlot()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(_title);
        Grid.SetRow(_legend, 1);
        grid.Children.Add(_legend);
        Grid.SetRow(_canvas, 2);
        grid.Children.Add(_canvas);
        Content = grid;
        MinHeight = 200;
        _canvas.SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
    }

    /// <summary>The title above the graph (none when empty).</summary>
    public string Title
    {
        get => _title.Text;
        set { _title.Text = value ?? ""; _title.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible; }
    }

    /// <summary>FS Studio's Smooth plot: the model as a smooth curve, the data as dots (on by default).</summary>
    public bool Smooth
    {
        get => _smooth;
        set { _smooth = value; Recompute(); }
    }

    /// <summary>Shows a measurement and, when given, the model on it (angle <paramref name="angleIndex"/>). Call again
    /// when either changes; the model is calculated here (quick).</summary>
    public void Show(Measurement? data, FilmModel? model, int angleIndex = 0)
    {
        _data = data;
        _model = model;
        _angle = angleIndex;
        Recompute();
    }

    private void Recompute()
    {
        _measured = null;
        _curve = null;
        if (_data is { } d && _angle < d.AnglesOfIncidence.Count)
        {
            var (n, c, s) = d.Ncs(_angle);
            _measured = (d.Wavelengths.ToArray(), n, c, s);
            if (_model is { } m && m.Layers.Count > 0)
            {
                try
                {
                    if (_smooth && Fitting.CalculateSmooth(m, d, _angle) is { } sc) _curve = (sc.Wavelengths, sc.N, sc.C, sc.S);
                    else
                    {
                        var (mn, mc, ms) = Fitting.Calculate(m, d, _angle);
                        _curve = (d.Wavelengths.ToArray(), mn, mc, ms);
                    }
                }
                catch
                {
                    // no model curve (for example a model that can't be calculated yet)
                }
            }
        }
        Draw();
    }

    // ---- drawing --------------------------------------------------------------------------------------------------------

    private void Draw()
    {
        _canvas.Children.Clear();
        _legend.Children.Clear();
        double w = _canvas.ActualWidth, h = _canvas.ActualHeight;
        if (w < 120 || h < 100) return;
        double x0 = Left, x1 = w - Right, y0 = Top, y1 = h - Bottom;
        bool light = ActualTheme == ElementTheme.Light;
        var grid = new SolidColorBrush(light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255));
        var frame = new SolidColorBrush(light ? Color.FromArgb(90, 0, 0, 0) : Color.FromArgb(70, 255, 255, 255));
        var modelBrush = new SolidColorBrush(light ? Color.FromArgb(255, 0x1A, 0x1A, 0x1A) : Colors.White);

        _canvas.Children.Add(Positioned(new Rectangle { Width = x1 - x0, Height = y1 - y0, Stroke = frame, StrokeThickness = 1 }, x0, y0));
        if (_measured is not { } meas)
        {
            _canvas.Children.Add(Positioned(new TextBlock { Text = "No measurement", Foreground = Look.TextTertiary }, (x0 + x1) / 2 - 50, (y0 + y1) / 2 - 10));
            return;
        }

        // ranges: x from the data, N and C on the left axis, S on the right
        var curve = _curve;
        var (xlo, xhi, xstep) = Nice(meas.Wl.Min() - 20, meas.Wl.Max() + 20, 7);
        var primary = meas.N.Concat(meas.C).Concat(curve is { } c1 ? c1.N.Concat(c1.C) : Array.Empty<double>()).Where(double.IsFinite).ToList();
        var secondary = meas.S.Concat(curve is { } c2 ? c2.S : Array.Empty<double>()).Where(double.IsFinite).ToList();
        var (plo, phi, pstep) = Nice(primary.Min(), primary.Max(), 6);
        var (slo, shi, sstep) = Nice(secondary.Min(), secondary.Max(), 6);
        double X(double v) => x0 + (v - xlo) / (xhi - xlo) * (x1 - x0);
        double YP(double v) => y1 - (v - plo) / (phi - plo) * (y1 - y0);
        double YS(double v) => y1 - (v - slo) / (shi - slo) * (y1 - y0);

        // grid and ticks
        for (double v = xlo; v <= xhi + xstep / 2; v += xstep)
        {
            double x = X(v);
            _canvas.Children.Add(new Line { X1 = x, Y1 = y0, X2 = x, Y2 = y1, Stroke = grid });
            Label(Format(v, xstep), x, y1 + 4, center: true);
        }
        for (double v = plo; v <= phi + pstep / 2; v += pstep)
        {
            double y = YP(v);
            _canvas.Children.Add(new Line { X1 = x0, Y1 = y, X2 = x1, Y2 = y, Stroke = grid });
            Label(Format(v, pstep), x0 - 6, y - 8, alignRight: true);
        }
        for (double v = slo; v <= shi + sstep / 2; v += sstep)
            Label(Format(v, sstep), x1 + 6, YS(v) - 8);
        Label("Wavelength [nm]", (x0 + x1) / 2, y1 + 22, center: true);
        Rotated("N, C", 6, (y0 + y1) / 2);
        Rotated("S", w - 18, (y0 + y1) / 2);

        // the model behind the data points, as FS Studio draws it: Smooth plot dotted in each channel's colour, else
        // dashed white at the measured wavelengths
        if (curve is { } cv)
        {
            foreach (var (ys, color, map) in new[] { (cv.N, NColor, (Func<double, double>)YP), (cv.C, CColor, YP), (cv.S, SColor, YS) })
                _canvas.Children.Add(_smooth
                    ? Polyline(cv.Wl, ys, X, map, new SolidColorBrush(color), 2.2, dotted: true)
                    : Polyline(cv.Wl, ys, X, map, modelBrush, 2.2, dashed: true));
        }
        // measured points are never joined: the model connects them
        foreach (var (ys, color, map) in new[] { (meas.N, NColor, (Func<double, double>)YP), (meas.C, CColor, YP), (meas.S, SColor, YS) })
        {
            var brush = new SolidColorBrush(color);
            double d = meas.Wl.Length > 60 ? 4 : meas.Wl.Length > 25 ? 6 : 9;
            for (int i = 0; i < ys.Length; i++)
            {
                if (!double.IsFinite(ys[i])) continue;
                _canvas.Children.Add(Positioned(new Ellipse { Width = d, Height = d, Fill = brush }, X(meas.Wl[i]) - d / 2, map(ys[i]) - d / 2));
            }
        }

        // legend, above the plot (it never covers the data)
        void Entry(string text, Color color, bool line)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(line
                ? new Rectangle { Width = 18, Height = 2.2, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center }
                : new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, FontSize = 11.5, Foreground = Look.TextSecondary });
            _legend.Children.Add(row);
        }
        Entry("N", NColor, false);
        Entry("C", CColor, false);
        Entry("S (right axis)", SColor, false);
        // (the smooth model is dotted in each channel's colour: its entry names the line style, in grey)
        if (curve != null) Entry(_smooth ? "Model (dotted)" : "Model (dashed)", _smooth ? Colors.Gray : ((SolidColorBrush)modelBrush).Color, true);
    }
    private static Polyline Polyline(double[] xs, double[] ys, Func<double, double> X, Func<double, double> Y, Brush brush, double thickness,
        bool dashed = false, bool dotted = false)
    {
        var p = new Polyline { Stroke = brush, StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round };
        if (dashed) p.StrokeDashArray = new DoubleCollection { 4, 3 };
        if (dotted) p.StrokeDashArray = new DoubleCollection { 1, 2.5 };   // FS Studio's dotted style
        for (int i = 0; i < xs.Length; i++)
            if (double.IsFinite(ys[i])) p.Points.Add(new Windows.Foundation.Point(X(xs[i]), Y(ys[i])));
        return p;
    }

    private void Label(string text, double x, double y, bool center = false, bool alignRight = false)
    {
        var t = new TextBlock { Text = text, FontSize = 11, Foreground = Look.TextSecondary };
        t.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        double left = center ? x - t.DesiredSize.Width / 2 : alignRight ? x - t.DesiredSize.Width : x;
        _canvas.Children.Add(Positioned(t, left, y));
    }

    private void Rotated(string text, double x, double yCenter)
    {
        var t = new TextBlock { Text = text, FontSize = 12, Foreground = Look.TextSecondary };
        t.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        t.RenderTransform = new RotateTransform { Angle = -90 };
        _canvas.Children.Add(Positioned(t, x, yCenter + t.DesiredSize.Width / 2));
    }

    private static T Positioned<T>(T e, double x, double y) where T : UIElement
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        return e;
    }

    /// <summary>A round axis range and tick step around [min, max] with about <paramref name="ticks"/> ticks.</summary>
    private static (double Lo, double Hi, double Step) Nice(double min, double max, int ticks)
    {
        if (!(max > min)) { min -= 0.5; max += 0.5; }
        double pad = 0.04 * (max - min);
        min -= pad; max += pad;
        double raw = (max - min) / ticks, mag = Math.Pow(10, Math.Floor(Math.Log10(raw))), norm = raw / mag;
        double step = (norm < 1.5 ? 1 : norm < 3 ? 2 : norm < 7 ? 5 : 10) * mag;
        return (Math.Floor(min / step) * step, Math.Ceiling(max / step) * step, step);
    }

    private static string Format(double v, double step)
    {
        int decimals = Math.Max(0, (int)Math.Ceiling(-Math.Log10(step) - 1e-9));
        if (Math.Abs(v) < step / 1e6) v = 0;
        return v.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture);
    }
}
