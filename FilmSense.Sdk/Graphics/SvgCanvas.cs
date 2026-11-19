using System.Globalization;
using System.Net;
using System.Text;

namespace FilmSense.Sdk.Graphics;

/// <summary>A piece of text in one font, size and color. <see cref="Bold"/> thickens the strokes (the app's semibold
/// on these single-weight fonts).</summary>
internal sealed record TextRun(string Text, TrueTypeFont Font, double Size, string Color, bool Bold = false);

/// <summary>
/// Builds an SVG drawing: rectangles, lines and text. Text becomes glyph outlines (each glyph defined once and reused),
/// so the drawing needs no fonts and renders the same everywhere.
/// </summary>
internal sealed class SvgCanvas
{
    /// <summary>FS Studio's heading font (layer names, thickness).</summary>
    public static TrueTypeFont HeadingFont => Heading.Value;
    /// <summary>FS Studio's compact font for parameter rows.</summary>
    public static TrueTypeFont TextFont => Text.Value;

    private static readonly Lazy<TrueTypeFont> Heading = new(() => TrueTypeFont.FromResource("FilmSense-LightStandard.ttf"));
    private static readonly Lazy<TrueTypeFont> Text = new(() => TrueTypeFont.FromResource("GoogleSansFlex_24pt-Regular.ttf"));

    private readonly StringBuilder _body = new();
    private readonly StringBuilder _defs = new();
    private readonly Dictionary<(TrueTypeFont, int), string> _glyphIds = new();
    private readonly Dictionary<TrueTypeFont, int> _fontIds = new();

    public void Rect(double x, double y, double w, double h, string fill, string? stroke = null, double strokeWidth = 0, double radius = 0)
    {
        _body.Append("<rect x=\"").Append(F(x)).Append("\" y=\"").Append(F(y)).Append("\" width=\"").Append(F(w))
             .Append("\" height=\"").Append(F(h)).Append('"');
        if (radius > 0) _body.Append(" rx=\"").Append(F(radius)).Append('"');
        _body.Append(" fill=\"").Append(fill).Append('"');
        if (stroke != null) _body.Append(" stroke=\"").Append(stroke).Append("\" stroke-width=\"").Append(F(strokeWidth)).Append('"');
        _body.Append("/>\n");
    }

    public void Line(double x1, double y1, double x2, double y2, string stroke, double width)
    {
        _body.Append("<line x1=\"").Append(F(x1)).Append("\" y1=\"").Append(F(y1)).Append("\" x2=\"").Append(F(x2))
             .Append("\" y2=\"").Append(F(y2)).Append("\" stroke=\"").Append(stroke).Append("\" stroke-width=\"").Append(F(width)).Append("\"/>\n");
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
                if (run.Bold)
                    _body.Append(" stroke=\"").Append(run.Color).Append("\" stroke-width=\"").Append(F(0.045 * font.UnitsPerEm, 1))
                         .Append("\" stroke-linejoin=\"round\"");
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

    /// <summary>The glyphs of a run; a character the run's font lacks is taken from the other font when it has it.</summary>
    private static IEnumerable<(TrueTypeFont Font, int Glyph)> Glyphs(TextRun run)
    {
        foreach (var rune in run.Text.EnumerateRunes())
        {
            int cp = rune.Value;
            int g = run.Font.Glyph(cp);
            if (g == 0)
            {
                var other = ReferenceEquals(run.Font, HeadingFont) ? TextFont : HeadingFont;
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
