using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The picture of the model that the Analysis panel's Copy Model Image puts on the clipboard: the stack as the panel
/// shows it. The roughness slot and one row per layer (its colour strip, its name over its place and kind, its
/// thickness), every layer with its parameters under it as when it is open, then a card for each model option that is
/// on. A fitted value carries the fit star and is semibold. The live controls (the roughness switch, the fold arrows,
/// the Options button, the number boxes) are left out; what they say is in the picture (<see cref="ModelStackCards"/>,
/// which the SDK's model picture draws too, with the same measures). The picture has no background: only the cards
/// are drawn, and it is clear around and between them.
/// </summary>
internal static class ModelStackPicture
{
    /// <summary>The picture is copied at three times the panel's size, so its text stays crisp on a slide.</summary>
    public const double CopyScale = 3;

    /// <summary>The look of the theme the app is on (a copied picture uses the light look whatever the theme: see
    /// the Analysis panel's CopyModelImageAsync).</summary>
    public static ModelStackCards.Palette AppLook =>
        Services.ThemeService.CurrentTheme == ElementTheme.Light
        || (Services.ThemeService.CurrentTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light)
            ? ModelStackCards.Palette.Light
            : ModelStackCards.Palette.Dark;

    /// <summary>
    /// Renders the picture off screen and puts it on the clipboard twice over: as a PNG with its transparency, for the
    /// programs that read the clipboard's "PNG" format (Office, browsers, image editors), and laid on white as the
    /// clipboard's plain bitmap, which has no transparency (a clear pixel would arrive black), for those that take
    /// only that. <paramref name="host"/>: a panel of the window, which holds the picture, unseen, while it is drawn.
    /// </summary>
    public static async Task CopyAsync(Panel host, ModelObject model, ModelStackCards.Palette look)
    {
        var (png, onWhite) = await RenderAsync(host, model, look, CopyScale);
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetData("PNG", png);
        package.SetBitmap(RandomAccessStreamReference.CreateFromStream(onWhite));
        Clipboard.SetContent(package);
    }

    /// <summary>
    /// The picture at <paramref name="s"/> times the panel's size as two PNG files: with its transparency, and laid on
    /// white. Each stream stands at its start.
    /// </summary>
    public static async Task<(IRandomAccessStream Png, IRandomAccessStream OnWhite)> RenderAsync(
        Panel host, ModelObject model, ModelStackCards.Palette look, double s)
    {
        var visual = Build(model, s, look);
        var holder = new Canvas { Width = 0, Height = 0, Opacity = 0, IsHitTestVisible = false };
        holder.Children.Add(visual);
        host.Children.Add(holder);
        try
        {
            host.UpdateLayout();
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(visual);
            byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();   // BGRA, the colours premultiplied by alpha

            async Task<IRandomAccessStream> Encode(byte[] bgra)
            {
                var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * s, 96 * s, bgra);
                await encoder.FlushAsync();
                stream.Seek(0);
                return stream;
            }

            var png = await Encode(pixels);

            // over opaque white
            var flat = (byte[])pixels.Clone();
            for (int i = 0; i < flat.Length; i += 4)
            {
                int clear = 255 - flat[i + 3];
                flat[i] = (byte)Math.Min(255, flat[i] + clear);
                flat[i + 1] = (byte)Math.Min(255, flat[i + 1] + clear);
                flat[i + 2] = (byte)Math.Min(255, flat[i + 2] + clear);
                flat[i + 3] = 255;
            }

            return (png, await Encode(flat));
        }
        finally
        {
            holder.Children.Clear();
            host.Children.Remove(holder);
        }
    }

    /// <summary>The picture in the colours of <paramref name="look"/>, <paramref name="s"/> times the panel's size.</summary>
    public static FrameworkElement Build(ModelObject model, double s, ModelStackCards.Palette look)
    {
        var stack = ModelStackCards.Build(model);
        var mono = Services.AppFonts.Mono;

        // The panel's measures (AnalysisPanel.xaml and LayerEditorView.xaml), at the picture's scale. The width is
        // that of the panel's rows where three values stand across, an oscillator's too.
        const double Width = 466, CellMin = 120, CellMinWide = 180, CellGap = 4, HeadingIndent = 22, BarSpace = 9;
        const int MaxColumns = 5;
        double editorWidth = Width - 2 * 6 - (6 + 8) - 2 * (1 + 8);   // inside the parameter card

        SolidColorBrush Solid(string hex, double opacity = 1)
        {
            var c = Converters.HexToBrushConverter.ParseHex(hex);
            return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)Math.Round(255 * Math.Clamp(opacity, 0, 1)), c.R, c.G, c.B));
        }

        SolidColorBrush Ink(double opacity) => Solid(look.Ink, opacity);
        var outline = Solid("#000000", look.StrokeOpacity);
        var inset = Solid(look.Inset, look.InsetOpacity);

        // The fit star (the AI button's sparkle): solid when the value is fit; a multi-sample value has a second star,
        // and both are faint when it is not fit. Its space is kept either way, so values line up.
        FrameworkElement Star(ModelStackCards.Value value)
        {
            Microsoft.UI.Xaml.Shapes.Path One(double left)
            {
                var figure = new PathFigure { StartPoint = new Windows.Foundation.Point(5, 0), IsClosed = true, IsFilled = true };
                void Curve(double x1, double y1, double x2, double y2, double x, double y) =>
                    figure.Segments.Add(new BezierSegment { Point1 = new(x1, y1), Point2 = new(x2, y2), Point3 = new(x, y) });
                Curve(5.35, 3.15, 6.85, 4.65, 10, 5);
                Curve(6.85, 5.35, 5.35, 6.85, 5, 10);
                Curve(4.65, 6.85, 3.15, 5.35, 0, 5);
                Curve(3.15, 4.65, 4.65, 3.15, 5, 0);
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                return new Microsoft.UI.Xaml.Shapes.Path
                {
                    Width = 9 * s,
                    Height = 9 * s,
                    Margin = new Thickness(left * s, 0, 0, 0),
                    Data = geometry,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = Solid(look.Accent),
                    Opacity = LayerLook.Star(value.Fit, value.Msa),
                };
            }

            var box = new Grid { Width = 15 * s, VerticalAlignment = VerticalAlignment.Center };
            box.Children.Add(One(0));
            if (value.Msa) box.Children.Add(One(6));
            return box;
        }

        // A value: semibold in the main text colour when it is fit, plain in the secondary one when it is not.
        TextBlock ValueText(ModelStackCards.Value value, double size) => new()
        {
            Text = value.Text,
            FontFamily = mono,
            FontSize = size * s,
            FontWeight = LayerLook.Weight(value.Fit),
            Foreground = Ink(value.Fit ? look.Primary : look.Secondary),
            VerticalAlignment = VerticalAlignment.Center,
        };

        FontIcon LinkMark() => new() { Glyph = "\uE71B", FontSize = 11 * s, Foreground = Solid(look.Link), VerticalAlignment = VerticalAlignment.Center };

        // A value at the right of a row: its star, then the value.
        StackPanel RightValue(ModelStackCards.Value value)
        {
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 * s, VerticalAlignment = VerticalAlignment.Center };
            cell.Children.Add(Star(value));
            cell.Children.Add(ValueText(value, 12));
            if (value.Coupled) cell.Children.Add(LinkMark());
            return cell;
        }

        // A parameter of an open layer: the star, its name, then its value right beside it.
        StackPanel Cell(ModelStackCards.Value value)
        {
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 * s, Padding = new Thickness(4 * s, 3 * s, 4 * s, 3 * s) };
            cell.Children.Add(Star(value));
            cell.Children.Add(new TextBlock { Text = $"{value.Label} =", FontSize = 13 * s, Foreground = Ink(look.Secondary), VerticalAlignment = VerticalAlignment.Center });
            cell.Children.Add(ValueText(value, 13));
            if (value.Coupled) cell.Children.Add(LinkMark());
            return cell;
        }

        // One line of values: as many equal columns as fit (five at most), the values filling them row by row. Where
        // a value would run into its neighbour, the line takes fewer columns.
        Grid Line(IReadOnlyList<ModelStackCards.Value> values, double width, double minCell)
        {
            var cells = values.Select(Cell).ToList();
            double widest = 0;
            foreach (var cell in cells)
            {
                cell.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                widest = Math.Max(widest, cell.DesiredSize.Width / s);
            }

            int columns = Math.Clamp((int)Math.Floor((width + CellGap) / (minCell + CellGap)), 1, MaxColumns);
            while (columns > 1 && widest > (width - (columns - 1) * CellGap) / columns) columns--;

            var grid = new Grid { ColumnSpacing = CellGap * s };
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < (cells.Count + columns - 1) / columns; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < cells.Count; i++)
            {
                Grid.SetColumn(cells[i], i % columns);
                Grid.SetRow(cells[i], i / columns);
                grid.Children.Add(cells[i]);
            }

            return grid;
        }

        // A group of an open layer's parameters: its heading, then its lines; an oscillator has a bar of its colour
        // beside it and is faint when switched off.
        FrameworkElement Group(ModelStackCards.Group group)
        {
            bool oscillator = group.Heading == ModelStackCards.Heading.Oscillator;
            double width = editorWidth - (oscillator ? BarSpace : 0);
            // a heading stands where it does in the panel: after the place of the fold arrow, where the panel has one
            double indent = (group.Folds ? HeadingIndent : 0) * s;
            var body = new StackPanel { Opacity = group.Enabled ? 1 : 0.45 };
            switch (group.Heading)
            {
                case ModelStackCards.Heading.Plain:
                {
                    // "Real Component, ε₁": the symbol after the comma is set larger
                    int at = group.Title.LastIndexOf(", ε", StringComparison.Ordinal);
                    var heading = new TextBlock
                    {
                        Margin = new Thickness(indent, 2 * s, 0, 2 * s),
                        FontSize = 12 * s,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = Ink(look.Secondary),
                    };
                    heading.Inlines.Add(new Run { Text = at < 0 ? group.Title : group.Title[..(at + 2)] });
                    if (at >= 0) heading.Inlines.Add(new Run { Text = group.Title[(at + 2)..], FontSize = 17 * s });
                    body.Children.Add(heading);
                    break;
                }

                case ModelStackCards.Heading.Link:
                    // the panel's link button: 2 above it, then its 1 px edge and 2 px of padding on every side
                    body.Children.Add(new TextBlock
                    {
                        Text = group.Title,
                        Margin = new Thickness(indent + 1 * s, 5 * s, 0, 3 * s),
                        FontSize = 12 * s,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = Solid(look.Link),
                    });
                    break;

                case ModelStackCards.Heading.Oscillator:
                    // in a row as tall as the panel's, where the oscillator's buttons stand beside its name
                    body.Children.Add(new Grid
                    {
                        Height = 22 * s,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = group.Title,
                                Margin = new Thickness(indent, 2 * s, 0, 1 * s),
                                VerticalAlignment = VerticalAlignment.Center,
                                FontSize = 11 * s,
                                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                                Foreground = Solid(group.AccentHex ?? "#6E7681"),
                            },
                        },
                    });
                    break;
            }

            foreach (var line in group.Lines)
                if (line.Count > 0) body.Children.Add(Line(line, width, group.Wide ? CellMinWide : CellMin));
            if (group.Note is { Length: > 0 } note)
                body.Children.Add(new TextBlock   // where the parameter names start, in their colour
                {
                    Text = note,
                    Margin = new Thickness((4 + 15 + 6) * s, 3 * s, 4 * s, 3 * s),
                    FontSize = 13 * s,
                    Foreground = Ink(look.Secondary),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

            var outer = new Grid { Margin = new Thickness(0, 2 * s, 0, 0) };
            outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            outer.ColumnDefinitions.Add(new ColumnDefinition());
            if (oscillator)
                outer.Children.Add(new Border
                {
                    Width = 3 * s,
                    Margin = new Thickness(0, 2 * s, 6 * s, 2 * s),
                    CornerRadius = new CornerRadius(1.5 * s),
                    Background = Solid(group.AccentHex ?? "#6E7681"),
                });
            Grid.SetColumn(body, 1);
            outer.Children.Add(body);
            return outer;
        }

        // A layer: its row in its shade, the colour strip down its whole height, its name over its place and kind,
        // its thickness, and under them its parameters.
        FrameworkElement Row(ModelStackCards.Card card, string shade)
        {
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock
            {
                Text = card.Name,
                FontSize = 13 * s,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Ink(look.Primary),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            label.Children.Add(new TextBlock
            {
                Text = card.Subtitle,
                FontSize = 11 * s,
                Foreground = card.Missing ? Solid(look.Error) : Ink(look.Secondary),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var header = new Grid { Height = 32 * s, ColumnSpacing = 8 * s };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(label);
            if (card.Thickness is { } thickness)
            {
                var cell = RightValue(thickness);
                Grid.SetColumn(cell, 1);
                header.Children.Add(cell);
            }

            var content = new StackPanel();
            content.Children.Add(header);
            if (card.Groups.Count > 0)
            {
                var groups = new StackPanel();
                foreach (var group in card.Groups) groups.Children.Add(Group(group));
                content.Children.Add(new Border
                {
                    Margin = new Thickness(0, 4 * s, 0, 2 * s),
                    Padding = new Thickness(8 * s),
                    Background = inset,
                    BorderBrush = outline,
                    BorderThickness = new Thickness(1 * s),
                    CornerRadius = new CornerRadius(6 * s),
                    Child = groups,
                });
            }

            var row = new Grid
            {
                Padding = new Thickness(6 * s, 3 * s, 6 * s, 3 * s),
                ColumnSpacing = 8 * s,
                CornerRadius = new CornerRadius(4 * s),
                Background = Solid(shade),
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6 * s) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = 6 * s,
                RadiusX = 2 * s,
                RadiusY = 2 * s,
                Fill = LayerLook.Strip(card.ColorHex, card.Shades?.ToArray() ?? Array.Empty<double>()),
                VerticalAlignment = VerticalAlignment.Stretch,
            });
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            return row;
        }

        // A model option that is on: each line its name and, at the right, its value with its fit star. A line is as
        // tall as the card's title row in the panel (where its × stands).
        FrameworkElement Option(ModelStackCards.Option option)
        {
            var lines = new StackPanel();
            foreach (var line in option.Lines)
            {
                var grid = new Grid { Height = 24 * s, ColumnSpacing = 8 * s };
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(new TextBlock
                {
                    Text = line.Title,
                    FontSize = 12 * s,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Ink(look.Primary),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                if (line.Value is { } value)
                {
                    var cell = RightValue(value);
                    Grid.SetColumn(cell, 1);
                    grid.Children.Add(cell);
                }

                lines.Children.Add(grid);
            }

            // the card in its solid colour, its outline over that colour (nothing is behind a card to show through)
            return new Border
            {
                Padding = new Thickness(8 * s, 6 * s, 8 * s, 6 * s),
                Background = Solid(look.Option),
                BackgroundSizing = BackgroundSizing.OuterBorderEdge,
                BorderBrush = outline,
                BorderThickness = new Thickness(1 * s),
                CornerRadius = new CornerRadius(4 * s),
                Child = lines,
            };
        }

        // The roughness slot, the layer rows (neighbours in two faint shades), then the option cards: the cards
        // alone, one under the other, with nothing behind them.
        var parts = new StackPanel { Width = Width * s };
        int place = 0;
        for (int i = 0; i < stack.Cards.Count; i++)
        {
            var card = stack.Cards[i];
            var row = Row(card, card.Slot || place % 2 == 0 ? look.RowEven : look.RowOdd);
            if (!card.Slot) place++;
            // the slot stands a little apart from the list (the panel's 8 between its parts and the 1 a row keeps
            // around itself); neighbouring rows have that 1 each
            if (i < stack.Cards.Count - 1) row.Margin = new Thickness(0, 0, 0, (card.Slot ? 9 : 2) * s);
            parts.Children.Add(row);
        }

        for (int i = 0; i < stack.Options.Count; i++)
        {
            var option = Option(stack.Options[i]);
            option.Margin = new Thickness(0, (i == 0 ? (stack.Cards.Count > 0 ? 9 : 0) : 6) * s, 0, 0);
            parts.Children.Add(option);
        }

        return parts;
    }
}
