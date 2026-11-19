using System.Text;
using System.Text.RegularExpressions;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;

namespace FilmSense.Sdk.Graphics;

/// <summary>
/// FS Studio's model stack diagram (the Analysis panel's Copy Model Image and the report's model figure): a card with
/// one band per layer, top layer first: a color stripe, "Layer 2 · SiO2", the thickness on the right, then one line
/// per parameter group. Fitted values are drawn in Film Sense red. Same content (<see cref="ModelStackLines"/>), sizes,
/// colors and fonts as the app.
/// </summary>
internal static partial class ModelDiagram
{
    private const string Ink = "#1A1A1A", Dim = "#6E6E6E", FitRed = "#A6192E", Divider = "#E2E2E2", CardStroke = "#CDCDCD";
    private const double Width = 470, CardPad = 8, RowPadX = 10, RowPadY = 7, Stripe = 6, Gap = 10;
    private const double TitleSize = 13, SubtitleSize = 11, ParamSize = 10.5, ParamTopMargin = 1.5;

    public static string Svg(ModelObject model, int significantDigits)
    {
        var head = SvgCanvas.HeadingFont;
        var text = SvgCanvas.TextFont;
        var layers = ModelStackLines.Build(model, significantDigits);

        double titleH = SvgCanvas.LineHeight(head, TitleSize);
        double paramH = SvgCanvas.LineHeight(text, ParamSize);

        // ---- layout ----
        var rows = new List<RowLayout>();
        foreach (var layer in layers)
        {
            List<TextRun>? thickness = null;
            double thickW = 0;
            if (layer.Thickness is { } th)
            {
                thickness = new() { new("d = ", head, TitleSize, Ink), Value(th, head, TitleSize), new(" nm", head, TitleSize, Ink) };
                thickW = SvgCanvas.Measure(thickness);
            }
            double contentW = Width - 2 * RowPadX - Stripe - 2 * Gap - thickW;

            var title = new List<TextRun> { new($"{layer.Subtitle}  ·  ", head, SubtitleSize, Dim), new(layer.Name, head, TitleSize, Ink, Bold: true) };
            Trim(title, contentW);

            var blocks = new List<List<List<TextRun>>>();   // per parameter line: its wrapped lines
            foreach (var line in layer.Lines)
                blocks.Add(Wrap(ParamRuns(line, text), contentW));

            double contentH = titleH + blocks.Sum(b => ParamTopMargin + b.Count * paramH);
            double innerH = Math.Max(contentH, thickness != null ? titleH : 0);
            rows.Add(new RowLayout(layer.ColorHex, title, blocks, thickness, thickW, innerH));
        }

        double rowsH = rows.Select((r, i) => r.InnerH + 2 * RowPadY + (i < rows.Count - 1 ? 1 : 0)).Sum();
        double cardW = Width + 2 * CardPad + 2, cardH = rowsH + 2 * CardPad + 2;

        // ---- draw ----
        var c = new SvgCanvas { Title = "Optical model: " + string.Join(" / ", layers.Select(l => l.Name)) };
        c.Rect(0.5, 0.5, cardW - 1, cardH - 1, "#FFFFFF", CardStroke, 1, 6);
        double x0 = 1 + CardPad, y = 1 + CardPad;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            double top = y + RowPadY;
            c.Rect(x0 + RowPadX, top, Stripe, r.InnerH, Color(r.ColorHex), radius: 2);
            double cx = x0 + RowPadX + Stripe + Gap;
            c.Draw(r.Title, cx, top + head.Ascent * TitleSize);
            double ly = top + titleH;
            foreach (var block in r.Blocks)
            {
                ly += ParamTopMargin;
                foreach (var line in block)
                {
                    c.Draw(line, cx, ly + text.Ascent * ParamSize);
                    ly += paramH;
                }
            }
            if (r.Thickness != null)
                c.Draw(r.Thickness, x0 + Width - RowPadX - r.ThicknessW, top + head.Ascent * TitleSize);

            y += r.InnerH + 2 * RowPadY;
            if (i < rows.Count - 1)
            {
                c.Line(x0, y + 0.5, x0 + Width, y + 0.5, Divider, 1);
                y += 1;
            }
        }
        return c.ToSvg(cardW, cardH);
    }

    /// <summary>The same content as plain text, top layer first (fitted values marked with *).</summary>
    public static string Text(ModelObject model, int significantDigits)
    {
        var sb = new StringBuilder();
        foreach (var layer in ModelStackLines.Build(model, significantDigits))
        {
            sb.Append(layer.Subtitle).Append(": ").Append(layer.Name);
            if (layer.Thickness is { } th) sb.Append("   d = ").Append(th.Value).Append(th.Fit ? "*" : "").Append(" nm");
            sb.AppendLine();
            foreach (var line in layer.Lines)
            {
                sb.Append("    ");
                if (line.Prefix.Length > 0) sb.Append(line.Prefix).Append(": ");
                sb.Append(string.Join(", ", line.Items.Select(it => $"{it.Name} = {it.Value}{(it.Fit ? "*" : "")}")));
                if (!string.IsNullOrEmpty(line.Plain)) sb.Append(line.Items.Count > 0 ? ", " : "").Append(line.Plain);
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------------

    private sealed record RowLayout(string ColorHex, List<TextRun> Title, List<List<List<TextRun>>> Blocks,
        List<TextRun>? Thickness, double ThicknessW, double InnerH);

    private static TextRun Value(ModelStackLines.StackItem item, TrueTypeFont font, double size) =>
        new(item.Value, font, size, item.Fit ? FitRed : Ink, Bold: item.Fit);

    /// <summary>"Background:  Einf = 1.5,  UVAmp = 0" as runs (the prefix and plain text gray).</summary>
    private static List<TextRun> ParamRuns(ModelStackLines.StackLine line, TrueTypeFont font)
    {
        var runs = new List<TextRun>();
        if (line.Prefix.Length > 0) runs.Add(new($"{line.Prefix}:  ", font, ParamSize, Dim));
        for (int i = 0; i < line.Items.Count; i++)
        {
            runs.Add(new($"{line.Items[i].Name} = ", font, ParamSize, Ink));
            runs.Add(Value(line.Items[i], font, ParamSize));
            if (i < line.Items.Count - 1) runs.Add(new(",  ", font, ParamSize, Ink));
        }
        if (!string.IsNullOrEmpty(line.Plain))
        {
            if (line.Items.Count > 0) runs.Add(new(",  ", font, ParamSize, Ink));
            runs.Add(new(line.Plain, font, ParamSize, Dim));
        }
        return runs;
    }

    /// <summary>Word-wraps runs to <paramref name="width"/> (breaks after spaces, as the app's text does).</summary>
    private static List<List<TextRun>> Wrap(List<TextRun> runs, double width)
    {
        var lines = new List<List<TextRun>> { new() };
        double x = 0;
        foreach (var run in runs)
        {
            foreach (Match m in Words().Matches(run.Text))
            {
                string word = m.Value;
                var piece = run with { Text = word };
                double ink = SvgCanvas.Measure(run with { Text = word.TrimEnd(' ') });
                if (x > 0 && x + ink > width)
                {
                    lines.Add(new());
                    x = 0;
                    piece = run with { Text = word.TrimStart(' ') };
                    if (piece.Text.Length == 0) continue;
                }
                lines[^1].Add(piece);
                x += SvgCanvas.Measure(piece);
            }
        }
        return lines;
    }

    /// <summary>Ends the title with "…" when it is wider than <paramref name="width"/>.</summary>
    private static void Trim(List<TextRun> title, double width)
    {
        if (SvgCanvas.Measure(title) <= width) return;
        var name = title[^1];
        string s = name.Text;
        while (s.Length > 0 && SvgCanvas.Measure(title.Take(title.Count - 1).Append(name with { Text = s + "…" })) > width)
            s = s[..^1];
        title[^1] = name with { Text = s + "…" };
    }

    /// <summary>"#RRGGBB" from the layer's "#RRGGBB" / "#AARRGGBB" color (the app ignores alpha here too).</summary>
    private static string Color(string hex)
    {
        string h = (hex ?? "").TrimStart('#');
        if (h.Length == 8) h = h[2..];
        return h.Length == 6 && h.All(Uri.IsHexDigit) ? "#" + h.ToUpperInvariant() : "#6E7681";
    }

    [GeneratedRegex(@"[^ ]+ *| +")]
    private static partial Regex Words();
}
