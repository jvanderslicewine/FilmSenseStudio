using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// How the Analysis panel draws its layers (x:Bind functions). A parameter that is fit has a small four-pointed star (the AI button's sparkle) before it
/// and its value in the main text colour, semibold; one that isn't is plain secondary text. The same goes everywhere it
/// is shown: a layer's thickness on its row, each parameter in the open layer.
/// </summary>
public static class LayerLook
{
    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>A value: the main text colour when fit, else the secondary one.</summary>
    public static Brush Value(bool fit) => Resource(fit ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");

    public static FontWeight Weight(bool fit) => fit ? FontWeights.SemiBold : FontWeights.Normal;

    /// <summary>The fit star: shown when fit; its space is kept either way, so names don't shift.</summary>
    public static double Dot(bool fit) => fit ? 1 : 0;

    /// <summary>The first star: fit = solid; a multi-sample (MSA) parameter that is not fit = faint.</summary>
    public static double Star(bool fit, bool msa) => fit ? 1 : msa ? 0.4 : 0;

    /// <summary>The second star (MSA: a double star), as solid as the first.</summary>
    public static double MsaStar(bool fit, bool msa) => msa ? Star(fit, msa) : 0;

    /// <summary>
    /// A layer row's shade: neighbouring layers alternate between two faint shades, so they stay apart when none is
    /// selected; the selected one is clearly lighter (darker on the light theme). No outline: it was the accent red.
    /// </summary>
    public static Brush Shade(int index, bool selected) =>
        selected ? SelectedShade : Overlay(index % 2 == 0 ? (byte)0x12 : (byte)0x08, index % 2 == 0 ? (byte)0x0B : (byte)0x05);

    /// <summary>The selected layer's shade (also the roughness slot's when it is selected).</summary>
    public static Brush SelectedShade => Overlay(0x1C, 0x12);

    /// <summary>The roughness slot: the even-row shade when on, the selected shade when selected, nothing when off.</summary>
    public static Brush Slot(bool enabled, bool selected) =>
        selected ? SelectedShade : enabled ? Shade(0, false) : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    // White over the dark theme, black over the light one, at the given opacity.
    private static Brush Overlay(byte darkAlpha, byte lightAlpha) => new SolidColorBrush(IsLight
        ? Windows.UI.Color.FromArgb(lightAlpha, 0, 0, 0) : Windows.UI.Color.FromArgb(darkAlpha, 255, 255, 255));

    private static bool IsLight => Services.ThemeService.CurrentTheme == ElementTheme.Light
        || (Services.ThemeService.CurrentTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);

    /// <summary>Shown when both are true (the MSA tag: the parameter is MSA, in a multi-sample session).</summary>
    public static Visibility Both(bool a, bool b) => a && b ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// A layer's colour strip: solid, or for a graded layer the colour shaded with the index change through the
    /// film (<paramref name="shades"/>, top to bottom, −1..1): toward white where the index is lower, toward a darker
    /// colour where it is higher.
    /// </summary>
    public static Brush Strip(string colorHex, double[] shades)
    {
        var color = Converters.HexToBrushConverter.ParseHex(colorHex);
        if (shades is not { Length: > 1 }) return new SolidColorBrush(color);
        var brush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        for (int i = 0; i < shades.Length; i++)
            brush.GradientStops.Add(new GradientStop { Color = Shaded(color, shades[i]), Offset = i / (double)(shades.Length - 1) });
        return brush;
    }

    // Toward white (s < 0) or black (s > 0), never all the way, so the layer's own colour still shows.
    private static Windows.UI.Color Shaded(Windows.UI.Color c, double s)
    {
        s = System.Math.Clamp(s, -1, 1);
        byte target = s < 0 ? (byte)255 : (byte)0;
        double a = System.Math.Abs(s) * (s < 0 ? 0.8 : 0.7);
        byte Mix(byte v) => (byte)System.Math.Round(v + (target - v) * a);
        return Windows.UI.Color.FromArgb(c.A, Mix(c.R), Mix(c.G), Mix(c.B));
    }
}
