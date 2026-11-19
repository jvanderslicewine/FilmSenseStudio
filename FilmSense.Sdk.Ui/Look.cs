using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.Text;

namespace FilmSense.Sdk.Ui;

/// <summary>
/// FS Studio's layer-stack look: row shades, the colour strip (shaded through a graded film), the fit star, fitted
/// values in the main text colour and semibold, the rest secondary.
/// </summary>
internal static class Look
{
    public static bool IsLight(FrameworkElement e) => e.ActualTheme == ElementTheme.Light;

    public static Brush Resource(string key, Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b ? b : new SolidColorBrush(fallback);

    public static Brush TextPrimary => Resource("TextFillColorPrimaryBrush", Colors.White);
    public static Brush TextSecondary => Resource("TextFillColorSecondaryBrush", Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF));
    public static Brush TextTertiary => Resource("TextFillColorTertiaryBrush", Color.FromArgb(0x87, 0xFF, 0xFF, 0xFF));
    public static Brush CardBackground => Resource("CardBackgroundFillColorSecondaryBrush", Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF));
    public static Brush CardStroke => Resource("CardStrokeColorDefaultBrush", Color.FromArgb(0x19, 0x00, 0x00, 0x00));
    public static Brush SubtleHover => Resource("SubtleFillColorSecondaryBrush", Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));

    /// <summary>FS Studio's accent (the fit star): #FF5A52 on the dark theme, #C62828 on the light one.</summary>
    public static Brush Accent(FrameworkElement e) => new SolidColorBrush(IsLight(e) ? Color.FromArgb(255, 0xC6, 0x28, 0x28) : Color.FromArgb(255, 0xFF, 0x5A, 0x52));

    public static Brush Value(bool fit) => fit ? TextPrimary : TextSecondary;
    public static FontWeight Weight(bool fit) => fit ? FontWeights.SemiBold : FontWeights.Normal;

    /// <summary>Neighbouring layers alternate between two faint shades; the selected one is clearly lighter (darker on
    /// the light theme).</summary>
    public static Brush Shade(FrameworkElement e, int index, bool selected) =>
        selected ? Overlay(e, 0x1C, 0x12) : Overlay(e, index % 2 == 0 ? (byte)0x12 : (byte)0x08, index % 2 == 0 ? (byte)0x0B : (byte)0x05);

    public static Brush Slot(FrameworkElement e, bool enabled, bool selected) =>
        selected ? Shade(e, 0, true) : enabled ? Shade(e, 0, false) : new SolidColorBrush(Colors.Transparent);

    private static Brush Overlay(FrameworkElement e, byte darkAlpha, byte lightAlpha) =>
        new SolidColorBrush(IsLight(e) ? Color.FromArgb(lightAlpha, 0, 0, 0) : Color.FromArgb(darkAlpha, 255, 255, 255));

    public static Color ParseHex(string? hex, Color fallback)
    {
        string h = (hex ?? "").TrimStart('#');
        try
        {
            if (h.Length == 6) return Color.FromArgb(255, Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16));
            if (h.Length == 8) return Color.FromArgb(Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16), Convert.ToByte(h[6..8], 16));
        }
        catch (FormatException) { }
        return fallback;
    }

    /// <summary>A layer's strip: solid, or for a graded layer shaded with the index change through the film.</summary>
    public static Brush Strip(string? colorHex, IReadOnlyList<double>? shades)
    {
        var color = ParseHex(colorHex, Color.FromArgb(255, 0x6E, 0x76, 0x81));
        if (shades is not { Count: > 1 }) return new SolidColorBrush(color);
        var brush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        for (int i = 0; i < shades.Count; i++)
            brush.GradientStops.Add(new GradientStop { Color = Shaded(color, shades[i]), Offset = i / (double)(shades.Count - 1) });
        return brush;
    }

    private static Color Shaded(Color c, double s)
    {
        s = Math.Clamp(s, -1, 1);
        byte target = s < 0 ? (byte)255 : (byte)0;
        double a = Math.Abs(s) * (s < 0 ? 0.8 : 0.7);
        byte Mix(byte v) => (byte)Math.Round(v + (target - v) * a);
        return Color.FromArgb(c.A, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    /// <summary>The fit star (the AI button's sparkle), 9×9, in the accent colour; invisible when not fitted (its space
    /// is kept, so names don't shift).</summary>
    public static FrameworkElement Star(FrameworkElement owner, bool fit)
    {
        var fig = new PathFigure { StartPoint = new Windows.Foundation.Point(5, 0), IsClosed = true, IsFilled = true };
        void C(double x1, double y1, double x2, double y2, double x, double y) =>
            fig.Segments.Add(new BezierSegment { Point1 = new(x1, y1), Point2 = new(x2, y2), Point3 = new(x, y) });
        C(5.35, 3.15, 6.85, 4.65, 10, 5);
        C(6.85, 5.35, 5.35, 6.85, 5, 10);
        C(4.65, 6.85, 3.15, 5.35, 0, 5);
        C(3.15, 4.65, 4.65, 3.15, 5, 0);
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        var star = new Microsoft.UI.Xaml.Shapes.Path
        {
            Width = 9, Height = 9, Data = geo, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Fill = Accent(owner), Opacity = fit ? 1 : 0,
        };
        return new Microsoft.UI.Xaml.Controls.Grid { Width = 15, VerticalAlignment = VerticalAlignment.Center, Children = { star } };
    }

    /// <summary>Monospaced digits for values (Consolas on Windows, Menlo on the Mac).</summary>
    public static FontFamily Mono { get; } = new(OperatingSystem.IsWindows() ? "Consolas" : "Menlo");

    /// <summary>A value as FS Studio's layer editor shows it: 5 significant figures, trailing zeros dropped.</summary>
    public static string FormatValue(double v)
    {
        if (!double.IsFinite(v)) return "-";
        double a = Math.Abs(v);
        if (a == 0) return "0";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (a >= 1e5 || a < 1e-3) return v.ToString("0.####E+0", inv);
        int decimals = Math.Clamp(4 - (int)Math.Floor(Math.Log10(a)), 0, 7);
        return v.ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), inv);
    }

    /// <summary>A thickness on a layer row: to 0.01 nm.</summary>
    public static string FormatThickness(double nm) =>
        double.IsFinite(nm) ? nm.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " nm" : "-";
}
