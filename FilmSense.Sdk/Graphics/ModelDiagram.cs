using System.Text;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using Cards = FilmSenseStudio.Analysis.ModelStackCards;

namespace FilmSense.Sdk.Graphics;

/// <summary>
/// FS Studio's picture of a model (the Analysis panel's Copy Model Image), in the look of the panel's model view on
/// its light or dark theme: the roughness slot and one row per layer, top layer first, each with its colour strip
/// (shaded through a graded layer), its name over its place and kind, and its thickness on the right; under a layer
/// its parameters, in the groups and columns they have when the layer is open; then a card for each model option that
/// is on. A fitted value carries the red star and is bold. The picture has no background: only these cards are drawn,
/// and what is around and between them is left clear. Same content (<see cref="ModelStackCards"/>), measures and
/// colours as the app; the text is set in the open-source stand-ins for the panel's fonts and drawn as outlines.
/// </summary>
internal static class ModelDiagram
{
    // The Analysis panel's measures (AnalysisPanel.xaml, LayerEditorView.xaml), in px. The width is that of the
    // panel's rows where three values stand across, an oscillator's too. SectionGap: the 8 px between the panel's
    // parts and the 1 px a layer row keeps around itself (RowGap: that 1 px of two neighbours).
    private const double Width = 466, SectionGap = 9;
    private const double RowPadX = 6, RowPadY = 3, RowGap = 2, RowRadius = 4, HeaderHeight = 32;
    private const double Strip = 6, StripRadius = 2, ColumnGap = 8;
    private const double NameSize = 13, SubtitleSize = 11, ThicknessSize = 12;
    private const double StarBox = 15, StarSize = 9, SecondStar = 6, ThicknessStarGap = 5;
    private const double EditorTop = 4, EditorBottom = 2, EditorPad = 8, EditorRadius = 6, GroupTop = 2;
    private const double ParamSize = 13, CellPadX = 4, CellPadY = 3, CellGap = 4, CellSpacing = 6, CellMin = 120, CellMinWide = 180;
    private const int MaxColumns = 5;
    private const double HeadingSize = 12, SymbolSize = 17, BarWidth = 3, BarGap = 6, FaintOscillator = 0.45;
    /// <summary>Where a heading starts when the panel has its fold arrow before it: after the arrow's place (20 px and
    /// its 2 px gap), which a picture leaves empty, so headings stand where they do in the panel.</summary>
    private const double HeadingIndent = 22;
    /// <summary>An oscillator's name, in a row as tall as the panel's (where its buttons stand beside the name).</summary>
    private const double OscillatorHeadingSize = 11, OscillatorHeadingRow = 22;
    /// <summary>An option card; each of its lines is as tall as the panel's title row (where the card's × stands).</summary>
    private const double OptionPadX = 8, OptionPadY = 6, OptionGap = 6, OptionRadius = 4, OptionLine = 24, OptionSize = 12;
    private const double LinkSize = 11;

    /// <summary>The fit star: the four-pointed sparkle of the AI button, in a 10 × 10 box.</summary>
    private const string StarPath = "M5 0C5.35 3.15 6.85 4.65 10 5C6.85 5.35 5.35 6.85 5 10C4.65 6.85 3.15 5.35 0 5C3.15 4.65 4.65 3.15 5 0Z";
    /// <summary>The mark of a value that follows another parameter: two chain links, in an 11 × 11 box.</summary>
    private const string LinkPath =
        "M2.5 3H4.5A2.5 2.5 0 0 1 4.5 8H2.5A2.5 2.5 0 0 1 2.5 3ZM2.5 4.2A1.3 1.3 0 0 0 2.5 6.8H4.5A1.3 1.3 0 0 0 4.5 4.2Z" +
        "M6.5 3H8.5A2.5 2.5 0 0 1 8.5 8H6.5A2.5 2.5 0 0 1 6.5 3ZM6.5 4.2A1.3 1.3 0 0 0 6.5 6.8H8.5A1.3 1.3 0 0 0 8.5 4.2Z";

    public static string Svg(ModelObject model, DiagramTheme theme, int? significantDigits)
    {
        var stack = Cards.Build(model, significantDigits);
        // the layers as the picture lists them: top layer first, then the films on the substrate's back
        var names = model.Layers.AsEnumerable().Reverse().Concat(model.BacksideLayers).Select(l => l.Name);

        // Each part is laid out by the routine that draws it: without a canvas it only measures. The picture is as
        // tall as its cards, so they are measured first.
        var look = theme == DiagramTheme.Dark ? Cards.Palette.Dark : Cards.Palette.Light;
        double height = new Painter(null, look).Stack(stack, 0, 0, Width);

        var canvas = new SvgCanvas { Title = "Optical model: " + string.Join(" / ", names) };
        new Painter(canvas, look).Stack(stack, 0, 0, Width);
        return canvas.ToSvg(Width, height);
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

    /// <summary>Lays the picture's parts out and, given a canvas, draws them. Every routine returns the height it took.</summary>
    private sealed class Painter(SvgCanvas? canvas, Cards.Palette look)
    {
        private static TrueTypeFont Ui => SvgCanvas.UiFont;
        private static TrueTypeFont UiSemibold => SvgCanvas.UiSemiboldFont;

        /// <summary>The roughness slot, the layer rows, then the option cards.</summary>
        public double Stack(Cards.Stack stack, double x, double top, double width)
        {
            double y = top;
            int place = 0;   // a row's place in the list: neighbouring rows get different shades
            for (int i = 0; i < stack.Cards.Count; i++)
            {
                var card = stack.Cards[i];
                // the slot is shaded as a first row and stands a little apart from the list
                string fill = card.Slot || place % 2 == 0 ? look.RowEven : look.RowOdd;
                if (!card.Slot) place++;
                y += Row(card, x, y, width, fill);
                if (i < stack.Cards.Count - 1) y += card.Slot ? SectionGap : RowGap;
            }

            if (stack.Options.Count > 0 && stack.Cards.Count > 0) y += SectionGap;
            for (int i = 0; i < stack.Options.Count; i++)
            {
                y += Option(stack.Options[i], x, y, width);
                if (i < stack.Options.Count - 1) y += OptionGap;
            }

            return y - top;
        }

        /// <summary>A layer: its row in its shade, the colour strip down its whole height, its name and kind, its
        /// thickness, and under them its parameters.</summary>
        private double Row(Cards.Card card, double x, double top, double width, string fill)
        {
            double contentX = x + RowPadX + Strip + ColumnGap, contentWidth = width - 2 * RowPadX - Strip - ColumnGap;
            double height = RowContent(null, card, contentX, top + RowPadY, contentWidth) + 2 * RowPadY;
            if (canvas == null) return height;

            canvas.Rect(x, top, width, height, fill, radius: RowRadius);
            var colors = StripColors(card.ColorHex, card.Shades);
            canvas.Rect(x + RowPadX, top + RowPadY, Strip, height - 2 * RowPadY, colors.Count == 1 ? colors[0] : canvas.VerticalGradient(colors), radius: StripRadius);
            RowContent(canvas, card, contentX, top + RowPadY, contentWidth);
            return height;
        }

        private double RowContent(SvgCanvas? c, Cards.Card card, double x, double top, double width)
        {
            double thicknessWidth = card.Thickness is { } th ? ThicknessCell(c, th, x + width, top, HeaderHeight, ThicknessSize) : 0;

            // the name over the place and kind, the two centred in the header
            double nameHeight = LineHeight(UiSemibold, NameSize), subtitleHeight = LineHeight(Ui, SubtitleSize);
            double labelTop = top + (HeaderHeight - nameHeight - subtitleHeight) / 2;
            double labelWidth = width - (thicknessWidth > 0 ? thicknessWidth + ColumnGap : 0);
            if (c != null)
            {
                c.Draw(Trimmed(new TextRun(card.Name, UiSemibold, NameSize, look.Ink, look.Primary), labelWidth), x, labelTop + UiSemibold.Ascent * NameSize);
                var subtitle = card.Missing
                    ? new TextRun(card.Subtitle, Ui, SubtitleSize, look.Error)
                    : new TextRun(card.Subtitle, Ui, SubtitleSize, look.Ink, look.Secondary);
                c.Draw(Trimmed(subtitle, labelWidth), x, labelTop + nameHeight + Ui.Ascent * SubtitleSize);
            }

            double height = HeaderHeight;
            if (card.Groups.Count > 0) height += EditorTop + Editor(c, card.Groups, x, top + HeaderHeight + EditorTop, width) + EditorBottom;
            return height;
        }

        /// <summary>A value at the right of a row: its fit star, then the value in the value font, ending at
        /// <paramref name="right"/> and centred in the row's height. Returns its width.</summary>
        private double ThicknessCell(SvgCanvas? c, Cards.Value value, double right, double top, double height, double size)
        {
            var run = ValueRun(value, size);
            double textWidth = SvgCanvas.Measure(run), width = StarBox + ThicknessStarGap + textWidth + (value.Coupled ? CellSpacing + LinkSize : 0);
            if (c == null) return width;

            double x = right - width;
            Star(c, value, x, top + height / 2);
            c.Draw(run, x + StarBox + ThicknessStarGap, ValueBaseline(size, top, height));
            if (value.Coupled) c.Shape("link", LinkPath, right - LinkSize, top + (height - LinkSize) / 2, 1, look.Link);
            return width;
        }

        /// <summary>The card under a layer's header with its parameters, group after group.</summary>
        private double Editor(SvgCanvas? c, IReadOnlyList<Cards.Group> groups, double x, double top, double width)
        {
            double innerX = x + 1 + EditorPad, innerWidth = width - 2 * (1 + EditorPad);
            double Body(SvgCanvas? target)
            {
                double y = top + 1 + EditorPad;
                foreach (var group in groups)
                    y += GroupTop + Group(target, group, innerX, y + GroupTop, innerWidth);
                return y + EditorPad + 1 - top;
            }

            double height = Body(null);
            if (c == null) return height;
            c.Rect(x + 0.5, top + 0.5, width - 1, height - 1, look.Inset, look.InsetOpacity, "#000000", 1, look.StrokeOpacity, EditorRadius);
            Body(c);
            return height;
        }

        /// <summary>A group: its heading, then its values in equal columns on each of its lines.</summary>
        private double Group(SvgCanvas? c, Cards.Group group, double x, double top, double width)
        {
            double fade = group.Enabled ? 1 : FaintOscillator;
            double y = top;
            if (group.Heading == Cards.Heading.Oscillator)
            {
                // room for the bar of the oscillator's colour, which runs beside the whole group (drawn last, below,
                // once the group's height is known)
                x += BarWidth + BarGap;
                width -= BarWidth + BarGap;
            }

            y += Heading(c, group, x, y, fade);
            double min = group.Wide ? CellMinWide : CellMin;
            foreach (var line in group.Lines)
                y += Line(c, line, x, y, width, min, fade);
            if (group.Note is { Length: > 0 } note)
            {
                // where the parameter names start, in their colour
                double indent = CellPadX + StarBox + CellSpacing;
                var run = Trimmed(new TextRun(note, Ui, ParamSize, look.Ink, look.Secondary * fade), width - indent - CellPadX);
                c?.Draw(run, x + indent, y + CellPadY + Ui.Ascent * ParamSize);
                y += LineHeight(Ui, ParamSize) + 2 * CellPadY;
            }

            if (c != null && group.Heading == Cards.Heading.Oscillator && group.AccentHex is { } accent && y - top > 4)
                c.Rect(x - BarWidth - BarGap, top + 2, BarWidth, y - top - 4, Color(accent), radius: BarWidth / 2);
            return y - top;
        }

        private double Heading(SvgCanvas? c, Cards.Group group, double x, double top, double fade)
        {
            if (group.Folds) x += HeadingIndent;
            switch (group.Heading)
            {
                case Cards.Heading.Plain:
                {
                    // "Real Component, ε₁": the symbol after the comma is set larger, its index as a subscript
                    int at = group.Title.LastIndexOf(", ε", StringComparison.Ordinal);
                    string text = at < 0 ? group.Title : group.Title[..(at + 2)], symbol = at < 0 ? "" : group.Title[(at + 2)..];
                    double size = symbol.Length > 0 ? SymbolSize : HeadingSize;
                    double baseline = top + 2 + UiSemibold.Ascent * size;
                    if (c != null)
                    {
                        double after = c.Draw(new TextRun(text, UiSemibold, HeadingSize, look.Ink, look.Secondary * fade), x, baseline);
                        foreach (char ch in symbol)
                        {
                            bool index = ch is >= '₀' and <= '₉';   // drawn from the text font's own digits, smaller and lower
                            after = index
                                ? c.Draw(new TextRun(((char)('0' + (ch - '₀'))).ToString(), UiSemibold, SymbolSize * 0.62, look.Ink, look.Secondary * fade), after, baseline + SymbolSize * 0.16)
                                : c.Draw(new TextRun(ch.ToString(), UiSemibold, SymbolSize, look.Ink, look.Secondary * fade), after, baseline);
                        }
                    }
                    return 2 + LineHeight(UiSemibold, size) + 2;
                }

                case Cards.Heading.Link:
                    // the panel's link button: 2 above it, then its 1 px edge and 2 px of padding on every side
                    c?.Draw(new TextRun(group.Title, UiSemibold, HeadingSize, look.Link, fade), x + 1, top + 5 + UiSemibold.Ascent * HeadingSize);
                    return 5 + LineHeight(UiSemibold, HeadingSize) + 3;

                case Cards.Heading.Oscillator:
                {
                    // the name with its margins (2 above, 1 below), centred in the row
                    double textTop = top + (OscillatorHeadingRow - (2 + LineHeight(UiSemibold, OscillatorHeadingSize) + 1)) / 2 + 2;
                    c?.Draw(new TextRun(group.Title, UiSemibold, OscillatorHeadingSize, Color(group.AccentHex), fade), x, textTop + UiSemibold.Ascent * OscillatorHeadingSize);
                    return OscillatorHeadingRow;
                }

                default:
                    return 0;
            }
        }

        /// <summary>
        /// One line of values: as many equal columns as fit at <paramref name="minCell"/> px each (five at most), the
        /// values filling them row by row. Where a value would run into its neighbour, the line takes fewer columns.
        /// </summary>
        private double Line(SvgCanvas? c, IReadOnlyList<Cards.Value> values, double x, double top, double width, double minCell, double fade)
        {
            if (values.Count == 0) return 0;
            double CellWidth(int n) => (width - (n - 1) * CellGap) / n;
            double widest = values.Max(v => NaturalWidth(v)) + 2 * CellPadX;
            int columns = Math.Clamp((int)Math.Floor((width + CellGap) / (minCell + CellGap)), 1, MaxColumns);
            while (columns > 1 && widest > CellWidth(columns)) columns--;

            double cellWidth = CellWidth(columns), cellHeight = LineHeight(Ui, ParamSize) + 2 * CellPadY;
            int rows = (values.Count + columns - 1) / columns;
            if (c != null)
                for (int i = 0; i < values.Count; i++)
                    Cell(c, values[i], x + (i % columns) * (cellWidth + CellGap) + CellPadX, top + (i / columns) * cellHeight, cellHeight, fade);
            return rows * cellHeight;
        }

        private double NaturalWidth(Cards.Value value) =>
            StarBox + CellSpacing + SvgCanvas.Measure(LabelRun(value, 1)) + CellSpacing + SvgCanvas.Measure(ValueRun(value, ParamSize))
            + (value.Coupled ? CellSpacing + LinkSize : 0);

        /// <summary>A parameter: the fit star, its name, then its value right beside it.</summary>
        private void Cell(SvgCanvas c, Cards.Value value, double x, double top, double height, double fade)
        {
            Star(c, value, x, top + height / 2, fade);
            var label = LabelRun(value, fade);
            double after = c.Draw(label, x + StarBox + CellSpacing, Baseline(label.Font, ParamSize, top, height));
            var run = ValueRun(value, ParamSize, fade);
            after = c.Draw(run, after + CellSpacing, ValueBaseline(ParamSize, top, height));
            if (value.Coupled) c.Shape("link", LinkPath, after + CellSpacing, top + (height - LinkSize) / 2, 1, look.Link, fade);
        }

        /// <summary>A model option's card: each line its name and, at the right, its value with its fit star.</summary>
        private double Option(Cards.Option option, double x, double top, double width)
        {
            double height = 2 * (1 + OptionPadY) + option.Lines.Count * OptionLine;
            if (canvas == null) return height;

            // the card in its solid colour, then its outline over that colour (nothing is behind a card to show through)
            canvas.Rect(x, top, width, height, look.Option, radius: OptionRadius);
            canvas.Rect(x + 0.5, top + 0.5, width - 1, height - 1, "none", stroke: "#000000", strokeWidth: 1, strokeOpacity: look.StrokeOpacity, radius: OptionRadius - 0.5);
            double left = x + 1 + OptionPadX, right = x + width - 1 - OptionPadX, y = top + 1 + OptionPadY;
            foreach (var line in option.Lines)
            {
                double valueWidth = line.Value is { } value ? ThicknessCell(canvas, value, right, y, OptionLine, OptionSize) : 0;
                var title = new TextRun(line.Title, UiSemibold, OptionSize, look.Ink, look.Primary);
                canvas.Draw(Trimmed(title, right - left - (valueWidth > 0 ? valueWidth + ColumnGap : 0)), left, Baseline(UiSemibold, OptionSize, y, OptionLine));
                y += OptionLine;
            }

            return height;
        }

        // ---- the pieces -------------------------------------------------------------------------------------------

        /// <summary>The fit star at the left of its box, centred on <paramref name="centerY"/>: solid when the value is
        /// fit; a multi-sample value has a second star, and both are faint when it is not fit.</summary>
        private void Star(SvgCanvas c, Cards.Value value, double x, double centerY, double fade = 1)
        {
            double opacity = (value.Fit ? 1 : value.Msa ? 0.4 : 0) * fade;
            if (opacity <= 0) return;
            c.Shape("star", StarPath, x, centerY - StarSize / 2, StarSize / 10, look.Accent, opacity);
            if (value.Msa) c.Shape("star", StarPath, x + SecondStar, centerY - StarSize / 2, StarSize / 10, look.Accent, opacity);
        }

        /// <summary>"A =" before its value, in the secondary text colour.</summary>
        private TextRun LabelRun(Cards.Value value, double fade) => new($"{value.Label} =", Ui, ParamSize, look.Ink, look.Secondary * fade);

        /// <summary>A value: bold in the main text colour when it is fit, plain in the secondary one when it is not. Its
        /// font (Cascadia Mono) is set at the share of the size at which its digits are as wide and as tall as those of
        /// the app's value font (Consolas), so a value takes the room it takes in the app.</summary>
        private TextRun ValueRun(Cards.Value value, double size, double fade = 1) => value.Fit
            ? new(value.Text, SvgCanvas.MonoBoldFont, size * ValueScale, look.Ink, look.Primary * fade)
            : new(value.Text, SvgCanvas.MonoFont, size * ValueScale, look.Ink, look.Secondary * fade);

        /// <summary>Consolas's digits are 0.550 em wide, Cascadia Mono's 0.586 em.</summary>
        private const double ValueScale = 0.938;

        /// <summary>The baseline of a value centred in a box: where the app's value font has it, 0.334 of the size below
        /// the middle of its line.</summary>
        private static double ValueBaseline(double size, double top, double height) => top + height / 2 + 0.334 * size;

        /// <summary>The height of a line of text: what its font says, rounded up to whole pixels as the app lays text out
        /// at 100 % scale, which keeps every edge of the picture on a pixel.</summary>
        private static double LineHeight(TrueTypeFont font, double size) => Math.Ceiling(SvgCanvas.LineHeight(font, size));

        /// <summary>The baseline of a line of text centred in a box.</summary>
        private static double Baseline(TrueTypeFont font, double size, double top, double height) =>
            top + (height - LineHeight(font, size)) / 2 + font.Ascent * size;

        /// <summary>The run, ended with "…" when it is wider than <paramref name="width"/>.</summary>
        private static TextRun Trimmed(TextRun run, double width)
        {
            if (SvgCanvas.Measure(run) <= width) return run;
            string s = run.Text;
            while (s.Length > 0 && SvgCanvas.Measure(run with { Text = s + "…" }) > width) s = s[..^1];
            return run with { Text = s.TrimEnd() + "…" };
        }
    }

    /// <summary>
    /// A layer's colour strip from top to bottom: one colour, or for a graded layer the colour shaded with the index
    /// change through the film, as the panel shades it: toward white where the index is lower, toward black where it is
    /// higher, never all the way, so the layer's own colour still shows.
    /// </summary>
    private static IReadOnlyList<string> StripColors(string hex, IReadOnlyList<double>? shades)
    {
        string color = Color(hex);
        if (shades is not { Count: > 1 }) return new[] { color };
        int r = Convert.ToInt32(color[1..3], 16), g = Convert.ToInt32(color[3..5], 16), b = Convert.ToInt32(color[5..7], 16);
        return shades.Select(shade =>
        {
            double s = Math.Clamp(shade, -1, 1);
            int target = s < 0 ? 255 : 0;
            double amount = Math.Abs(s) * (s < 0 ? 0.8 : 0.7);
            int Mix(int v) => (int)Math.Round(v + (target - v) * amount);
            return $"#{Mix(r):X2}{Mix(g):X2}{Mix(b):X2}";
        }).ToList();
    }

    /// <summary>"#RRGGBB" from a layer's "#RRGGBB" / "#AARRGGBB" color (the app ignores alpha here too).</summary>
    private static string Color(string? hex)
    {
        string h = (hex ?? "").TrimStart('#');
        if (h.Length == 8) h = h[2..];
        return h.Length == 6 && h.All(Uri.IsHexDigit) ? "#" + h.ToUpperInvariant() : "#6E7681";
    }
}
