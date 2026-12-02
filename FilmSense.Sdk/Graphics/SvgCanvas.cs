using System.Globalization;
using System.Net;
using System.Text;

namespace FilmSense.Sdk.Graphics;

/// <summary>A piece of text in one font, size and color; <see cref="Opacity"/> lets what is behind it show through
/// (the app's secondary text is its text color at part strength).</summary>
internal sealed record TextRun(string Text, TrueTypeFont Font, double Size, string Color, double Opacity = 1);

/// <summary>
/// Builds an SVG drawing: rectangles, lines, shapes and text. Text becomes glyph outlines (each glyph defined once and
/// reused), so the drawing needs no fonts and renders the same everywhere.
/// </summary>
internal sealed class SvgCanvas
{
    /// <summary>The text font of FS Studio's model view (names, parameter names) and its semibold.</summary>
    public static TrueTypeFont UiFont => Ui.Value;
    public static TrueTypeFont UiSemiboldFont => UiSemibold.Value;
    /// <summary>Its font for values, and the bold a fitted value is set in.</summary>
    public static TrueTypeFont MonoFont => Mono.Value;
    public static TrueTypeFont MonoBoldFont => MonoBold.Value;

    private static readonly Lazy<TrueTypeFont> Ui = new(() => TrueTypeFont.FromResource("Selawik-Regular.ttf"));
    private static readonly Lazy<TrueTypeFont> UiSemibold = new(() => TrueTypeFont.FromResource("Selawik-SemiBold.ttf"));
    private static readonly Lazy<TrueTypeFont> Mono = new(() => TrueTypeFont.FromResource("CascadiaMono-Regular.ttf"));
    private static readonly Lazy<TrueTypeFont> MonoBold = new(() => TrueTypeFont.FromResource("CascadiaMono-Bold.ttf"));

    private readonly StringBuilder _body = new();
    private readonly StringBuilder _defs = new();
    private readonly Dictionary<(TrueTypeFont, int), string> _glyphIds = new();
    private readonly Dictionary<TrueTypeFont, int> _fontIds = new();
    private readonly HashSet<string> _shapes = new();
    private int _gradients;

    /// <summary>A rectangle. <paramref name="fill"/> is a color, a gradient from <see cref="VerticalGradient"/>, or
    /// "none" for an outline alone.</summary>
    public void Rect(double x, double y, double w, double h, string fill, double opacity = 1, string? stroke = null,
        double strokeWidth = 0, double strokeOpacity = 1, double radius = 0)
    {
        _body.Append("<rect x=\"").Append(F(x)).Append("\" y=\"").Append(F(y)).Append("\" width=\"").Append(F(w))
             .Append("\" height=\"").Append(F(h)).Append('"');
        if (radius > 0) _body.Append(" rx=\"").Append(F(radius)).Append('"');
        _body.Append(" fill=\"").Append(fill).Append('"');
        if (opacity < 1) _body.Append(" fill-opacity=\"").Append(F(opacity, 3)).Append('"');
        if (stroke != null)
        {
            _body.Append(" stroke=\"").Append(stroke).Append("\" stroke-width=\"").Append(F(strokeWidth)).Append('"');
            if (strokeOpacity < 1) _body.Append(" stroke-opacity=\"").Append(F(strokeOpacity, 3)).Append('"');
        }
        _body.Append("/>\n");
    }

    /// <summary>A fill that runs through <paramref name="colors"/> from top to bottom, evenly spaced.</summary>
    public string VerticalGradient(IReadOnlyList<string> colors)
    {
        string id = $"v{_gradients++}";
        _defs.Append("<linearGradient id=\"").Append(id).Append("\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\">\n");
        for (int i = 0; i < colors.Count; i++)
            _defs.Append("<stop offset=\"").Append(F(i / (double)Math.Max(1, colors.Count - 1), 4)).Append("\" stop-color=\"").Append(colors[i]).Append("\"/>\n");
        _defs.Append("</linearGradient>\n");
        return $"url(#{id})";
    }

    /// <summary>
    /// Draws a shape given as path data, its top-left corner at (x, y), scaled. The outline is defined once under
    /// <paramref name="id"/> and reused.
    /// </summary>
    public void Shape(string id, string pathData, double x, double y, double scale, string fill, double opacity = 1)
    {
        if (_shapes.Add(id)) _defs.Append("<path id=\"").Append(id).Append("\" d=\"").Append(pathData).Append("\"/>\n");
        _body.Append("<use xlink:href=\"#").Append(id).Append("\" transform=\"matrix(").Append(F(scale, 5)).Append(" 0 0 ")
             .Append(F(scale, 5)).Append(' ').Append(F(x)).Append(' ').Append(F(y)).Append(")\" fill=\"").Append(fill).Append('"');
        if (opacity < 1) _body.Append(" fill-opacity=\"").Append(F(opacity, 3)).Append('"');
        _body.Append("/>\n");
    }

    /// <summary>A comment-free, invisible title for accessibility and search.</summary>
    public string? Title { get; set; }

    /// <summary>Width of a run, in pixels.</summary>
    public static double Measure(TextRun run)
    {
        double w = 0;
        foreach (var (font, glyph) in Glyphs(run)) w += font.Advance(glyph) * run.Size;
        return w;
    }

    public static double Measure(IEnumerable<TextRun> runs) => runs.Sum(Measure);

    /// <summary>Line height of a font at a size (ascent + descent + line gap), in pixels.</summary>
    public static double LineHeight(TrueTypeFont font, double size) => (font.Ascent + font.Descent + font.LineGap) * size;

    /// <summary>Draws a run with its baseline at <paramref name="baseline"/>; returns the x after it.</summary>
    public double Draw(TextRun run, double x, double baseline)
    {
        double s = run.Size;
        foreach (var (font, glyph) in Glyphs(run))
        {
            string id = GlyphId(font, glyph);
            if (id.Length > 0)
            {
                double k = s / font.UnitsPerEm;
                _body.Append("<use xlink:href=\"#").Append(id).Append("\" transform=\"matrix(").Append(F(k, 5)).Append(" 0 0 ")
                     .Append(F(-k, 5)).Append(' ').Append(F(x)).Append(' ').Append(F(baseline)).Append(")\" fill=\"").Append(run.Color).Append('"');
                if (run.Opacity < 1) _body.Append(" fill-opacity=\"").Append(F(run.Opacity, 3)).Append('"');
                _body.Append("/>\n");
            }
            x += font.Advance(glyph) * s;
        }
        return x;
    }

    public double Draw(IEnumerable<TextRun> runs, double x, double baseline)
    {
        foreach (var r in runs) x = Draw(r, x, baseline);
        return x;
    }

    public string ToSvg(double width, double height)
    {
        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" width=\"")
          .Append(F(width)).Append("\" height=\"").Append(F(height)).Append("\" viewBox=\"0 0 ").Append(F(width)).Append(' ')
          .Append(F(height)).Append("\">\n");
        if (Title != null) sb.Append("<title>").Append(WebUtility.HtmlEncode(Title)).Append("</title>\n");
        if (_defs.Length > 0) sb.Append("<defs>\n").Append(_defs).Append("</defs>\n");
        sb.Append(_body).Append("</svg>\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The glyphs of a run. A character the run's font lacks (the text font has no ε, ∞ or subscript digits) is taken
    /// from the font of the other kind in the same weight, when that one has it.
    /// </summary>
    private static IEnumerable<(TrueTypeFont Font, int Glyph)> Glyphs(TextRun run)
    {
        foreach (var rune in run.Text.EnumerateRunes())
        {
            int cp = rune.Value;
            int g = run.Font.Glyph(cp);
            if (g == 0)
            {
                var other = ReferenceEquals(run.Font, UiFont) ? MonoFont
                    : ReferenceEquals(run.Font, UiSemiboldFont) ? MonoBoldFont
                    : ReferenceEquals(run.Font, MonoBoldFont) ? UiSemiboldFont
                    : UiFont;
                int og = other.Glyph(cp);
                if (og != 0) { yield return (other, og); continue; }
            }
            yield return (run.Font, g);
        }
    }

    private string GlyphId(TrueTypeFont font, int glyph)
    {
        if (_glyphIds.TryGetValue((font, glyph), out var id)) return id;
        string d = font.OutlinePath(glyph);
        if (d.Length == 0) return _glyphIds[(font, glyph)] = "";
        if (!_fontIds.TryGetValue(font, out int fi)) _fontIds[font] = fi = _fontIds.Count;
        id = $"f{fi}g{glyph}";
        _defs.Append("<path id=\"").Append(id).Append("\" d=\"").Append(d).Append("\"/>\n");
        return _glyphIds[(font, glyph)] = id;
    }

    internal static string F(double v, int digits = 2) => Math.Round(v, digits).ToString(CultureInfo.InvariantCulture);
}
