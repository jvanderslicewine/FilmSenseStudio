using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Controls;
using FilmSenseStudio.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Newtonsoft.Json;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using IOPath = System.IO.Path;

namespace FilmSenseStudio.Views;

/// <summary>
/// The Plot Studio page — the app's dedicated plot workspace, backed by the shared
/// <see cref="PlotStudioState"/> so its content survives navigation. Curves are numbered for the
/// formula-based curve math ("[1] - [2]"); each row also offers line style / thickness /
/// trendlines (visible range) / math / analysis. Styles capture the current look for reuse;
/// sessions save the whole workspace to a .fsplot file.
/// </summary>
public sealed partial class PlotStudioPage : Page
{
    private List<StudioSeriesModel> SeriesList => PlotStudioState.Series;

    private static readonly Color[] ImportPalette =
    {
        Color.FromArgb(255, 245, 158, 11),   // amber
        Color.FromArgb(255, 168, 85, 247),   // violet
        Color.FromArgb(255, 20, 184, 166),   // teal
        Color.FromArgb(255, 236, 72, 153),   // pink
        Color.FromArgb(255, 132, 204, 22),   // lime
        Color.FromArgb(255, 96, 165, 250),   // sky
    };

    private bool _bakingColors;

    public PlotStudioPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        StudioPlot.SeriesColorOverridesChanged += OnPlotColorsChanged;
        StudioPlot.LegendItemToggled += OnLegendItemToggled;
        // Shift+drag selects calibration-log records while such curves are shown (see PlotStudioPage.CalibrationLog.cs).
        StudioPlot.RangeSelected += OnStudioRangeSelected;

        // ALL drop handling lives on the panel (rows are not drop targets), so the whole column —
        // rows, the gaps between them, and the space above/below the list — is one continuous
        // drop surface: the insertion point is computed from the pointer position against the
        // row bounds. Dropping above every row moves to the top; below every row, to the end.
        SeriesPanel.AllowDrop = true;
        SeriesPanel.DragOver += (_, e) =>
        {
            if (_dragIndex < 0) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.IsGlyphVisible = false;
            e.Handled = true;
            ShowDropIndicatorAt(DropInsertIndex(e.GetPosition(SeriesPanel)));
        };
        SeriesPanel.DragLeave += (_, _) => ClearDropIndicator();
        SeriesPanel.Drop += (_, e) =>
        {
            if (_dragIndex < 0) return;
            e.Handled = true;
            MoveDraggedRows(DropInsertIndex(e.GetPosition(SeriesPanel)));
        };
    }

    /// <summary>Insertion index for a pointer at <paramref name="pos"/> (panel coordinates):
    /// before the first row whose MIDPOINT lies below the pointer; past the end otherwise.</summary>
    private int DropInsertIndex(Windows.Foundation.Point pos)
    {
        for (int i = 0; i < _rowBorders.Count; i++)
        {
            var origin = _rowBorders[i].TransformToVisual(SeriesPanel).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (pos.Y < origin.Y + _rowBorders[i].ActualHeight / 2) return i;
        }

        return _rowBorders.Count;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Pull the persisted view options and annotations into the plot control.
        StudioPlot.LogX = PlotStudioState.LogX;
        StudioPlot.LogYPrimary = PlotStudioState.LogY1;
        StudioPlot.LogYSecondary = PlotStudioState.LogY2;
        StudioPlot.ShowEnergyScale = PlotStudioState.EnergyScale;
        StudioPlot.CursorMode = PlotStudioState.CursorMode;
        StudioPlot.TextAnnotations.Clear();
        StudioPlot.TextAnnotations.AddRange(PlotStudioState.TextAnnotations);
        StudioPlot.ShadedRegions.Clear();
        StudioPlot.ShadedRegions.AddRange(PlotStudioState.ShadedRegions);
        StudioPlot.PointAnnotations.Clear();
        StudioPlot.PointAnnotations.AddRange(PlotStudioState.PointAnnotations);

        PlotStudioState.Changed += OnStateChanged;
        RefreshPaletteBox();
        RefreshSizeBox();
        RebuildPanel();
        RebuildPlot();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        PlotStudioState.Changed -= OnStateChanged;

        // Push the view options and annotations back so the next visit restores them.
        PlotStudioState.LogX = StudioPlot.LogX;
        PlotStudioState.LogY1 = StudioPlot.LogYPrimary;
        PlotStudioState.LogY2 = StudioPlot.LogYSecondary;
        PlotStudioState.EnergyScale = StudioPlot.ShowEnergyScale;
        PlotStudioState.CursorMode = StudioPlot.CursorMode;
        PlotStudioState.TextAnnotations.Clear();
        PlotStudioState.TextAnnotations.AddRange(StudioPlot.TextAnnotations);
        PlotStudioState.ShadedRegions.Clear();
        PlotStudioState.ShadedRegions.AddRange(StudioPlot.ShadedRegions);
        PlotStudioState.PointAnnotations.Clear();
        PlotStudioState.PointAnnotations.AddRange(StudioPlot.PointAnnotations);
    }

    private void OnStateChanged()
    {
        RebuildPanel();
        RebuildPlot();
    }

    /// <summary>Legend recoloring bakes straight into the series (the state owns colors here).</summary>
    private void OnPlotColorsChanged(object? sender, EventArgs e)
    {
        if (_bakingColors) return;
        _bakingColors = true;
        try
        {
            // Legend/swatch recolors bake into the series; record the pre-bake state so
            // Ctrl+Z reverses the recolor (rapid picker drags coalesce into one entry).
            if (SeriesList.Any(ss => StudioPlot.GetSeriesColorOverride(ss.Series.Name) is not null))
                PlotStudioState.PushUndo("recolor", "studio-recolor");

            foreach (var ss in SeriesList)
            {
                if (StudioPlot.GetSeriesColorOverride(ss.Series.Name) is { } c)
                {
                    ss.Series.Color = c;
                    foreach (var t in ss.Trendlines) t.Color = c;
                    StudioPlot.ClearSeriesColorOverride(ss.Series.Name);
                }
            }
        }
        finally
        {
            _bakingColors = false;
        }

        RebuildPanel();
        RebuildPlot();
    }

    private void RebuildPlot()
    {
        var list = new List<PlotSeries>();
        foreach (var ss in SeriesList.Where(x => x.Visible))
        {
            list.Add(ss.Series);
            list.AddRange(ss.Trendlines);
        }
        AppendCalibrationSelection(list);

        // The plot title tracks what the Y axes actually show (a double-click rename on the
        // title still overrides this inside the plot).
        PlotStudioState.Title = AutoTitle(list);
        StudioPlot.SetSeriesAndRedraw(list, PlotStudioState.XTitle, PlotStudioState.Title);
    }

    /// <summary>"Psi & Delta", "Index, n & Extinction Coefficient, k", ... — built from the first
    /// visible series on each Y axis (units stripped; falls back to the series name).</summary>
    private static string AutoTitle(List<PlotSeries> list)
    {
        if (list.Count == 0) return "Plot Studio";

        static bool IsSecondary(PlotSeries s)
            => string.Equals(s.YAxisId, "Secondary", StringComparison.OrdinalIgnoreCase);
        static string LabelOf(PlotSeries s)
        {
            string raw = !string.IsNullOrWhiteSpace(s.YAxisLabel) ? s.YAxisLabel! : s.Name;
            string mapped = ScatterPlot.WithUnits(raw);
            return System.Text.RegularExpressions.Regex
                .Replace(mapped, @"\s*\[[^\]]*\]", string.Empty).Trim();
        }

        var primary = list.FirstOrDefault(s => !IsSecondary(s));
        var secondary = list.FirstOrDefault(IsSecondary);
        string? p = primary is null ? null : LabelOf(primary);
        string? q = secondary is null ? null : LabelOf(secondary);
        if (p is null && q is null) return "Plot Studio";
        if (p is not null && q is not null && p != q) return $"{p} & {q}";
        return p ?? q!;
    }

    /// <summary>The series' finite (x, y) pairs sorted by x.</summary>
    private static (double[] X, double[] Y)? FinitePairs(PlotSeries s)
    {
        var pts = s.X.Zip(s.Y, (px, py) => (px, py))
            .Where(p => double.IsFinite(p.px) && double.IsFinite(p.py))
            .OrderBy(p => p.px)
            .ToArray();
        if (pts.Length < 2) return null;
        return (pts.Select(p => p.px).ToArray(), pts.Select(p => p.py).ToArray());
    }

    /// <summary>Registers a computed curve (filters non-finite points, unique name, palette color);
    /// false when fewer than two valid points remained.</summary>
    /// <summary>Clicking a legend entry in Plot Studio hides the series AND unchecks its row (the
    /// checkbox is the single source of truth here), so the two never disagree. Re-show it with the
    /// checkbox. The control's own Hidden toggle is suppressed via Handled.</summary>
    private void OnLegendItemToggled(object? sender, LegendItemToggledEventArgs e)
    {
        var ss = SeriesList.FirstOrDefault(s => s.Series.Name == e.SeriesName);
        if (ss is null) return;
        e.Handled = true;
        PlotStudioState.PushUndo("hide series");
        ss.Visible = false;
        RebuildPanel();   // updates the checkbox
        RebuildPlot();    // drops it from the plot
    }

    private bool AddComputedSeries(string baseName, double[] x, double[] y, string yAxisId)
    {
        var keep = new List<(double px, double py)>();
        for (int i = 0; i < x.Length; i++)
            if (double.IsFinite(x[i]) && double.IsFinite(y[i]))
                keep.Add((x[i], y[i]));
        if (keep.Count < 2) return false;

        PlotStudioState.PushUndo("add curve");
        SeriesList.Add(StudioSeriesModel.From(new PlotSeries
        {
            X = keep.Select(p => p.px).ToArray(),
            Y = keep.Select(p => p.py).ToArray(),
            Name = PlotStudioState.UniqueName(baseName),
            Color = ImportPalette[PlotStudioState.ImportColorIx++ % ImportPalette.Length],
            Thickness = 2,
            YAxisId = yAxisId,
        }));
        RebuildPanel();
        RebuildPlot();
        return true;
    }

    // ==================================================================
    // Series panel: [n] index, visibility, swatch, name. Rows SELECT on
    // click (Shift = range, Ctrl = toggle); right-click opens the series
    // menu for the selection (single row = full menu, multi = bulk ops).
    // ==================================================================

    private void RebuildPanel()
    {
        SeriesPanel.Children.Clear();
        _rowBorders.Clear();
        for (int i = 0; i < SeriesList.Count; i++)
        {
            var ss = SeriesList[i];
            int rowIndex = i;
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());

            var index = new TextBlock
            {
                Text = $"[{i + 1}]",
                FontSize = 12,
                Opacity = 0.65,
                MinWidth = 26,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(index, "Use this number in Curve math, e.g. [1] - [2]");
            Grid.SetColumn(index, 0);
            row.Children.Add(index);

            var vis = new CheckBox
            {
                IsChecked = ss.Visible,
                MinWidth = 30,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(vis, "Show / hide this series");
            vis.Checked += (_, _) => { PlotStudioState.PushUndo("visibility", $"vis-{rowIndex}"); ss.Visible = true; RebuildPlot(); };
            vis.Unchecked += (_, _) => { PlotStudioState.PushUndo("visibility", $"vis-{rowIndex}"); ss.Visible = false; RebuildPlot(); };
            Grid.SetColumn(vis, 1);
            row.Children.Add(vis);

            var swatch = new Button
            {
                Width = 30,
                Height = 18,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(ss.Series.Color),
            };
            ToolTipService.SetToolTip(swatch, "Change color");
            swatch.Click += (_, _) => StudioPlot.ShowSeriesColorEditor(ss.Series.Name, swatch);
            Grid.SetColumn(swatch, 2);
            row.Children.Add(swatch);

            var nameText = new TextBlock
            {
                Text = ss.Series.Name,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTipService.SetToolTip(nameText, $"{ss.Series.Name} — double-click to rename; right-click for options");
            nameText.DoubleTapped += async (_, _) => await RenameSeriesAsync(ss);
            Grid.SetColumn(nameText, 3);
            row.Children.Add(nameText);

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 3, 4, 3),
                Child = row,
            };
            rowBorder.PointerPressed += (_, pe) =>
            {
                if (pe.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed)
                    SelectRow(rowIndex, pe.KeyModifiers);
            };
            rowBorder.RightTapped += (_, re) =>
            {
                re.Handled = true;
                if (!ss.Selected)
                    SelectRow(rowIndex, Windows.System.VirtualKeyModifiers.None);
                ShowRowMenu(rowBorder);
            };

            // Drag a row to reorder (dragging a SELECTED row moves the whole selection). The
            // PANEL is the drop surface — rows deliberately do NOT AllowDrop, so DragOver/Drop
            // fall through to it and the entire column accepts the drop.
            rowBorder.CanDrag = true;
            rowBorder.DragStarting += (_, args) =>
            {
                _dragIndex = rowIndex;
                args.Data.SetText(ss.Series.Name);   // some drop targets require content
                args.Data.RequestedOperation = DataPackageOperation.Move;
            };
            rowBorder.DropCompleted += (_, _) => { _dragIndex = -1; ClearDropIndicator(); };

            _rowBorders.Add(rowBorder);
            SeriesPanel.Children.Add(rowBorder);
        }

        RefreshSelectionVisuals();
        RefreshCalibrationPanel();
    }

    private MenuFlyout BuildFxMenu(StudioSeriesModel ss)
    {
        var menu = new MenuFlyout();
        string radioGroup = $"fx_{ss.Series.Name}";

        var rename = new MenuFlyoutItem { Text = "Rename..." };
        rename.Click += async (_, _) => await RenameSeriesAsync(ss);
        menu.Items.Add(rename);
        menu.Items.Add(new MenuFlyoutSeparator());

        var lineStyle = new MenuFlyoutSubItem { Text = "Line style" };
        void StyleItem(string text, PlotLineStyle style)
        {
            var it = new RadioMenuFlyoutItem
            {
                Text = text,
                GroupName = radioGroup + "_style",
                IsChecked = !ss.Series.IsScatter && EffectiveStyle(ss.Series) == style,
            };
            it.Click += (_, _) =>
            {
                PlotStudioState.PushUndo("line style");
                ss.Series.LineStyle = style;
                ss.Series.IsDashed = false;
                ss.Series.IsScatter = false;
                RebuildPlot();
            };
            lineStyle.Items.Add(it);
        }

        StyleItem("Solid ———", PlotLineStyle.Solid);
        StyleItem("Dash – – –", PlotLineStyle.Dash);
        StyleItem("Short dash ‐ ‐ ‐", PlotLineStyle.ShortDash);
        StyleItem("Dotted ·····", PlotLineStyle.Dot);
        StyleItem("Dash-dot –·–", PlotLineStyle.DashDot);

        // Dots: a marker at each point, not connected (as measured data are drawn).
        lineStyle.Items.Add(new MenuFlyoutSeparator());
        var dots = new RadioMenuFlyoutItem
        {
            Text = "Dots ●  ●  ●",
            GroupName = radioGroup + "_style",
            IsChecked = ss.Series.IsScatter,
        };
        dots.Click += (_, _) =>
        {
            PlotStudioState.PushUndo("line style");
            ss.Series.IsScatter = true;
            RebuildPlot();
        };
        lineStyle.Items.Add(dots);
        menu.Items.Add(lineStyle);

        // Which Y axis the curve reads against (its trendlines follow it).
        var axisSub = new MenuFlyoutSubItem { Text = "Axis" };
        foreach (var (label, id) in new[] { ("Left (primary)", "Primary"), ("Right (secondary)", "Secondary") })
        {
            var it = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = radioGroup + "_axis",
                IsChecked = string.Equals(ss.Series.YAxisId, id, StringComparison.OrdinalIgnoreCase),
            };
            it.Click += (_, _) => SetSeriesAxis(new List<StudioSeriesModel> { ss }, id);
            axisSub.Items.Add(it);
        }

        menu.Items.Add(axisSub);

        // A line's width, or a dots series' marker size.
        bool asDots = ss.Series.IsScatter;
        var thickness = new MenuFlyoutSubItem { Text = asDots ? "Dot size" : "Thickness" };
        foreach (double t in asDots ? new[] { 3.0, 4.0, 6.0, 8.0, 10.0 } : new[] { 1.0, 1.5, 2.0, 3.0, 4.0 })
        {
            var it = new RadioMenuFlyoutItem
            {
                Text = t.ToString("0.#"),
                GroupName = radioGroup + "_thick",
                IsChecked = Math.Abs((asDots ? ss.Series.MarkerSize : ss.Series.Thickness) - t) < 0.01,
            };
            double captured = t;
            it.Click += (_, _) =>
            {
                PlotStudioState.PushUndo(asDots ? "dot size" : "thickness");
                if (asDots) ss.Series.MarkerSize = captured;
                else ss.Series.Thickness = captured;
                RebuildPlot();
            };
            thickness.Items.Add(it);
        }

        menu.Items.Add(thickness);
        menu.Items.Add(new MenuFlyoutSeparator());

        var trends = new MenuFlyoutSubItem { Text = "Trendline (visible range)" };
        void TrendItem(string text, int kind)
        {
            var it = new MenuFlyoutItem { Text = text };
            it.Click += (_, _) => AddTrendline(ss, kind);
            trends.Items.Add(it);
        }

        TrendItem("Linear fit", 1);
        TrendItem("Quadratic fit", 2);
        TrendItem("Cubic fit", 3);
        TrendItem("Moving average", 0);
        menu.Items.Add(trends);

        var math = new MenuFlyoutSubItem { Text = "Math" };
        void MathItem(string text, Action action)
        {
            var it = new MenuFlyoutItem { Text = text };
            it.Click += (_, _) => action();
            math.Items.Add(it);
        }

        MathItem("Multiply by constant...", () => PromptConstantAsync(ss, multiply: true));
        MathItem("Add constant...", () => PromptConstantAsync(ss, multiply: false));
        MathItem("Derivative dy/dx", () => AddDerivative(ss));
        MathItem("Cumulative integral", () => AddIntegral(ss));
        MathItem("Normalize (peak = 1)", () => AddNormalized(ss));
        MathItem("Smooth (Savitzky–Golay)", () => AddSmoothed(ss));
        MathItem("Absolute value", () => AddSimpleMap(ss, $"|{ss.Series.Name}|", Math.Abs));
        MathItem("log10 |y|", () => AddSimpleMap(ss, $"log10 |{ss.Series.Name}|", v => Math.Log10(Math.Abs(v))));
        menu.Items.Add(math);

        var analyze = new MenuFlyoutSubItem { Text = "Analyze" };
        var stats = new MenuFlyoutItem { Text = "Statistics (visible range)..." };
        stats.Click += async (_, _) => await ShowStatisticsAsync(ss);
        analyze.Items.Add(stats);
        var peaks = new MenuFlyoutItem { Text = "Label peaks (visible range)" };
        peaks.Click += (_, _) => LabelPeaks(ss);
        analyze.Items.Add(peaks);
        if (StudioPlot.PointAnnotations.Count > 0)
        {
            var clearPeaks = new MenuFlyoutItem { Text = "Clear peak labels" };
            clearPeaks.Click += (_, _) =>
            {
                StudioPlot.PointAnnotations.Clear();
                StudioPlot.Redraw();
            };
            analyze.Items.Add(clearPeaks);
        }

        var eqFit = new MenuFlyoutItem { Text = "Equation fit..." };
        eqFit.Click += async (_, _) => await ShowEquationFitAsync(ss);
        analyze.Items.Add(eqFit);
        menu.Items.Add(analyze);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = "Remove series" };
        remove.Click += (_, _) =>
        {
            PlotStudioState.PushUndo("remove series");
            SeriesList.Remove(ss);
            RebuildPanel();
            RebuildPlot();
        };
        menu.Items.Add(remove);

        return menu;
    }

    private static PlotLineStyle EffectiveStyle(PlotSeries s)
        => s.LineStyle != PlotLineStyle.Solid ? s.LineStyle
            : s.IsDashed ? PlotLineStyle.Dash : PlotLineStyle.Solid;

    /// <summary>The series' finite pairs inside the plot's CURRENT visible X range.</summary>
    private (double[] X, double[] Y)? VisiblePairs(PlotSeries s)
    {
        var (vxMin, vxMax) = StudioPlot.VisibleXRange;
        bool ranged = double.IsFinite(vxMin) && double.IsFinite(vxMax) && vxMax > vxMin;
        var pts = s.X.Zip(s.Y, (px, py) => (px, py))
            .Where(p => double.IsFinite(p.px) && double.IsFinite(p.py)
                        && (!ranged || (p.px >= vxMin && p.px <= vxMax)))
            .OrderBy(p => p.px)
            .ToArray();
        if (pts.Length < 2) return null;
        return (pts.Select(p => p.px).ToArray(), pts.Select(p => p.py).ToArray());
    }

    // ==================================================================
    // Trendlines — fitted to the data inside the visible X range.
    // ==================================================================

    private void AddTrendline(StudioSeriesModel ss, int kind)
    {
        if (VisiblePairs(ss.Series) is not { } p || p.X.Length < 4) return;
        double[] x = p.X, y = p.Y;

        PlotSeries trend;
        if (kind == 0)
        {
            int win = Math.Clamp((x.Length / 15) | 1, 3, 51);
            int h = win / 2;
            var sm = new double[y.Length];
            for (int i = 0; i < y.Length; i++)
            {
                int a = Math.Max(0, i - h), b = Math.Min(y.Length - 1, i + h);
                double sum = 0;
                for (int j = a; j <= b; j++) sum += y[j];
                sm[i] = sum / (b - a + 1);
            }

            trend = new PlotSeries { X = x, Y = sm, Name = $"{ss.Series.Name} — moving avg" };
        }
        else
        {
            if (PolyFit(x, y, kind, out double mu, out double sc) is not { } coeff) return;

            double Eval(double xx)
            {
                double xs = (xx - mu) / sc, v = 0, pw = 1;
                foreach (var c in coeff)
                {
                    v += c * pw;
                    pw *= xs;
                }

                return v;
            }

            double mean = y.Average();
            double ssRes = 0, ssTot = 0;
            for (int i = 0; i < x.Length; i++)
            {
                double r = y[i] - Eval(x[i]);
                ssRes += r * r;
                double d = y[i] - mean;
                ssTot += d * d;
            }

            double r2 = ssTot > 0 ? 1 - ssRes / ssTot : 1;

            const int N = 240;
            var fx = new double[N];
            var fy = new double[N];
            double x0 = x[0], x1 = x[^1];
            for (int i = 0; i < N; i++)
            {
                fx[i] = x0 + (x1 - x0) * i / (N - 1);
                fy[i] = Eval(fx[i]);
            }

            string kindName = kind == 1 ? "linear" : kind == 2 ? "quadratic" : "cubic";
            trend = new PlotSeries { X = fx, Y = fy, Name = $"{ss.Series.Name} — {kindName} (R²={r2:0.####})" };
        }

        trend.Name = PlotStudioState.UniqueName(trend.Name);
        trend.Color = ss.Series.Color;
        trend.LineStyle = PlotLineStyle.Dash;
        trend.Thickness = 1.8;
        trend.YAxisId = ss.Series.YAxisId;

        // Trendlines join the series list as first-class curves: renameable, restylable, and
        // addressable as [n] in curve math.
        PlotStudioState.PushUndo("add trendline");
        SeriesList.Add(StudioSeriesModel.From(trend));
        RebuildPanel();
        RebuildPlot();
    }

    private async System.Threading.Tasks.Task RenameSeriesAsync(StudioSeriesModel ss)
    {
        var box = new TextBox { Header = "Series name", Text = ss.Series.Name, MinWidth = 260 };
        var dialog = new ContentDialog
        {
            Title = "Rename series",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string raw = box.Text.Trim();
        if (raw.Length == 0 || raw == ss.Series.Name) return;

        string name = raw;
        for (int i = 2; SeriesList.Any(s => !ReferenceEquals(s, ss) && s.Series.Name == name); i++)
            name = $"{raw} ({i})";
        PlotStudioState.PushUndo("rename");
        ss.Series.Name = name;
        RebuildPanel();
        RebuildPlot();
    }

    // ==================================================================
    // Bulk label editing + curve difference (multi-select row menu)
    // ==================================================================

    private static string TruncName(string s) => s.Length <= 22 ? s : s[..21] + "…";

    /// <summary>Applies <paramref name="transform"/> to every selected series' name in one undo
    /// step, keeping names unique (appends " (2)", " (3)"… on collision) and skipping any
    /// transform that would blank a name.</summary>
    private void ApplyBatchRename(IReadOnlyList<StudioSeriesModel> rows, Func<string, string> transform, string undoLabel)
    {
        bool changed = false;
        foreach (var r in rows)
        {
            string raw = transform(r.Series.Name).Trim();
            if (raw.Length == 0 || raw == r.Series.Name) continue;
            string name = raw;
            for (int i = 2; SeriesList.Any(s => !ReferenceEquals(s, r) && s.Series.Name == name); i++)
                name = $"{raw} ({i})";
            if (!changed) PlotStudioState.PushUndo(undoLabel);   // one undo step, only if something changes
            r.Series.Name = name;
            changed = true;
        }

        if (!changed) return;
        RebuildPanel();
        RebuildPlot();
    }

    /// <summary>Longest run of characters present in EVERY name (the shared part of a set of
    /// labels, e.g. "prev " across "prev 735 nm"/"prev 851 nm"). Empty when nothing ≥ 2 chars is
    /// common. Searches substrings of the shortest name, longest first.</summary>
    private static string LongestCommonSubstring(IReadOnlyList<string> names)
    {
        if (names.Count < 2) return string.Empty;
        string shortest = names.Aggregate((a, b) => a.Length <= b.Length ? a : b);
        for (int len = shortest.Length; len >= 2; len--)
            for (int start = 0; start + len <= shortest.Length; start++)
            {
                string cand = shortest.Substring(start, len);
                if (names.All(n => n.Contains(cand, StringComparison.Ordinal)))
                    return cand;
            }

        return string.Empty;
    }

    private async System.Threading.Tasks.Task<string?> PromptTextAsync(string title, string header, string placeholder)
    {
        var box = new TextBox { Header = header, PlaceholderText = placeholder, MinWidth = 280 };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }

    private async System.Threading.Tasks.Task<(string Find, string Replace)?> PromptFindReplaceAsync(string initialFind)
    {
        var findBox = new TextBox { Header = "Find", Text = initialFind, MinWidth = 280 };
        var replBox = new TextBox { Header = "Replace with (leave empty to remove)", MinWidth = 280 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "Applies to the selected series' names. \"Find\" is pre-filled with the text common to all of them.",
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(findBox);
        panel.Children.Add(replBox);
        var dialog = new ContentDialog
        {
            Title = "Find & replace in names",
            Content = panel,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        // Coalesce to empty: an untouched TextBox can hand back null for .Text, and passing that
        // as the replacement did nothing (or threw) — so leaving Replace blank and never clicking
        // it now removes the found text, same as clicking in and clearing it.
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? (findBox.Text ?? string.Empty, replBox.Text ?? string.Empty)
            : null;
    }

    /// <summary>Adds a new curve = <paramref name="a"/> − <paramref name="b"/>, each interpolated
    /// onto the overlap of their x-ranges (same engine as the "[1] - [2]" formula).</summary>
    private async void AddDifference(StudioSeriesModel a, StudioSeriesModel b)
    {
        string? err = null;
        if (FinitePairs(a.Series) is not { } pa || FinitePairs(b.Series) is not { } pb)
            err = "One of the curves has too few finite points.";
        else
        {
            double lo = Math.Max(pa.X[0], pb.X[0]);
            double hi = Math.Min(pa.X[^1], pb.X[^1]);
            var grid = hi > lo ? pa.X.Where(v => v >= lo && v <= hi).ToArray() : Array.Empty<double>();
            if (grid.Length < 2)
                err = "The two curves do not overlap in x.";
            else
            {
                var ys = grid.Select(xv => Interp(pa.X, pa.Y, xv) - Interp(pb.X, pb.Y, xv)).ToArray();
                if (!AddComputedSeries($"{a.Series.Name} − {b.Series.Name}", grid, ys, a.Series.YAxisId))
                    err = "The difference has too few valid points.";
            }
        }

        if (err is null) return;
        await new ContentDialog
        {
            Title = "Difference",
            Content = err,
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
        }.ShowAsync();
    }

    /// <summary>Least-squares polynomial over centered/scaled x; null when singular.</summary>
    private static double[]? PolyFit(double[] x, double[] y, int order, out double mean, out double scale)
    {
        mean = x.Average();
        scale = Math.Max(1e-12, (x.Max() - x.Min()) / 2);

        int m = order + 1;
        var a = new double[m, m + 1];
        for (int i = 0; i < x.Length; i++)
        {
            double xs = (x[i] - mean) / scale;
            var pw = new double[2 * order + 1];
            pw[0] = 1;
            for (int p = 1; p < pw.Length; p++) pw[p] = pw[p - 1] * xs;
            for (int r = 0; r < m; r++)
            {
                for (int c = 0; c < m; c++) a[r, c] += pw[r + c];
                a[r, m] += pw[r] * y[i];
            }
        }

        for (int col = 0; col < m; col++)
        {
            int piv = col;
            for (int r = col + 1; r < m; r++)
                if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col]))
                    piv = r;
            if (Math.Abs(a[piv, col]) < 1e-14) return null;
            if (piv != col)
            {
                for (int c = 0; c <= m; c++)
                    (a[col, c], a[piv, c]) = (a[piv, c], a[col, c]);
            }

            for (int r = 0; r < m; r++)
            {
                if (r == col) continue;
                double f = a[r, col] / a[col, col];
                for (int c = col; c <= m; c++) a[r, c] -= f * a[col, c];
            }
        }

        var coeff = new double[m];
        for (int r = 0; r < m; r++) coeff[r] = a[r, m] / a[r, r];
        return coeff;
    }

    // ==================================================================
    // Per-series math (each op yields a NEW curve).
    // ==================================================================

    private void AddSimpleMap(StudioSeriesModel ss, string name, Func<double, double> f)
    {
        if (FinitePairs(ss.Series) is not { } p) return;
        AddComputedSeries(name, p.X, p.Y.Select(f).ToArray(), ss.Series.YAxisId);
    }

    private async void PromptConstantAsync(StudioSeriesModel ss, bool multiply)
    {
        var box = new NumberBox
        {
            Header = multiply ? "Factor" : "Offset",
            Value = multiply ? 2 : 0,
            MinWidth = 200,
        };
        var dialog = new ContentDialog
        {
            Title = ss.Series.Name,
            Content = box,
            PrimaryButtonText = multiply ? "Multiply" : "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        double k = box.Value;
        if (!double.IsFinite(k)) return;
        string sign = k < 0 ? "−" : "+";
        string name = multiply
            ? $"{ss.Series.Name} × {k:0.###}"
            : $"{ss.Series.Name} {sign} {Math.Abs(k):0.###}";
        AddSimpleMap(ss, name, v => multiply ? v * k : v + k);
    }

    private void AddDerivative(StudioSeriesModel ss)
    {
        if (FinitePairs(ss.Series) is not { } p || p.X.Length < 3) return;
        int n = p.X.Length;
        var d = new double[n];
        d[0] = (p.Y[1] - p.Y[0]) / (p.X[1] - p.X[0]);
        d[n - 1] = (p.Y[n - 1] - p.Y[n - 2]) / (p.X[n - 1] - p.X[n - 2]);
        for (int i = 1; i < n - 1; i++)
            d[i] = (p.Y[i + 1] - p.Y[i - 1]) / (p.X[i + 1] - p.X[i - 1]);
        AddComputedSeries($"d({ss.Series.Name})/dx", p.X, d, ss.Series.YAxisId);
    }

    private void AddIntegral(StudioSeriesModel ss)
    {
        if (FinitePairs(ss.Series) is not { } p) return;
        int n = p.X.Length;
        var integral = new double[n];
        for (int i = 1; i < n; i++)
            integral[i] = integral[i - 1] + 0.5 * (p.Y[i] + p.Y[i - 1]) * (p.X[i] - p.X[i - 1]);
        AddComputedSeries($"∫{ss.Series.Name} dx", p.X, integral, ss.Series.YAxisId);
    }

    private void AddNormalized(StudioSeriesModel ss)
    {
        if (FinitePairs(ss.Series) is not { } p) return;
        double peak = p.Y.Max(Math.Abs);
        if (!(peak > 0)) return;
        AddComputedSeries($"{ss.Series.Name} (norm)", p.X, p.Y.Select(v => v / peak).ToArray(), ss.Series.YAxisId);
    }

    /// <summary>Savitzky–Golay-style smoothing: a local quadratic least-squares fit per window,
    /// which preserves peak heights (unlike a moving average) and handles non-uniform x.</summary>
    private void AddSmoothed(StudioSeriesModel ss)
    {
        if (FinitePairs(ss.Series) is not { } p || p.X.Length < 7) return;
        int n = p.X.Length;
        int win = Math.Clamp((n / 25) | 1, 5, 31);
        int h = win / 2;
        var sm = new double[n];
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - h), b = Math.Min(n - 1, i + h);
            int len = b - a + 1;
            var wx = new double[len];
            var wy = new double[len];
            Array.Copy(p.X, a, wx, 0, len);
            Array.Copy(p.Y, a, wy, 0, len);
            if (len >= 5 && PolyFit(wx, wy, 2, out double mu, out double sc) is { } c)
            {
                double xs = (p.X[i] - mu) / sc;
                sm[i] = c[0] + c[1] * xs + c[2] * xs * xs;
            }
            else
            {
                sm[i] = wy.Average();
            }
        }

        AddComputedSeries($"{ss.Series.Name} (smooth)", p.X, sm, ss.Series.YAxisId);
    }

    // ==================================================================
    // Analysis: statistics, peak labels, custom equation fit.
    // ==================================================================

    private async System.Threading.Tasks.Task ShowStatisticsAsync(StudioSeriesModel ss)
    {
        if (VisiblePairs(ss.Series) is not { } p) return;
        double[] x = p.X, y = p.Y;
        int n = y.Length;
        double mean = y.Average();
        double std = Math.Sqrt(y.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, n - 1));
        double rms = Math.Sqrt(y.Sum(v => v * v) / n);
        int iMin = 0, iMax = 0;
        for (int i = 1; i < n; i++)
        {
            if (y[i] < y[iMin]) iMin = i;
            if (y[i] > y[iMax]) iMax = i;
        }

        double area = 0;
        for (int i = 1; i < n; i++)
            area += 0.5 * (y[i] + y[i - 1]) * (x[i] - x[i - 1]);

        var text = new TextBlock
        {
            FontFamily = Services.AppFonts.Mono,
            FontSize = 13,
            Text = $"Points     {n}\n"
                 + $"Mean       {mean:0.######}\n"
                 + $"Std dev    {std:0.######}\n"
                 + $"RMS        {rms:0.######}\n"
                 + $"Min        {y[iMin]:0.######}  at x = {x[iMin]:0.###}\n"
                 + $"Max        {y[iMax]:0.######}  at x = {x[iMax]:0.###}\n"
                 + $"Area ∫y dx  {area:0.######}\n"
                 + $"X range    {x[0]:0.###} .. {x[^1]:0.###}",
        };
        var dialog = new ContentDialog
        {
            Title = $"Statistics — {ss.Series.Name}",
            Content = text,
            CloseButtonText = "Close",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    /// <summary>Labels local maxima (prominence ≥ 5% of the visible span, top 8) with x and,
    /// when resolvable, the FWHM relative to the visible minimum.</summary>
    private void LabelPeaks(StudioSeriesModel ss)
    {
        if (VisiblePairs(ss.Series) is not { } p || p.X.Length < 5) return;
        double[] x = p.X, y = p.Y;
        int n = y.Length;
        double span = y.Max() - y.Min();
        if (!(span > 0)) return;
        double floor = y.Min();
        int w = Math.Max(2, n / 60);

        var peaks = new List<(int i, double prom)>();
        for (int i = 1; i < n - 1; i++)
        {
            int a = Math.Max(0, i - w), b = Math.Min(n - 1, i + w);
            bool isMax = true;
            for (int j = a; j <= b && isMax; j++)
                if (y[j] > y[i])
                    isMax = false;
            if (!isMax) continue;
            double lowLeft = y[a..(i + 1)].Min();
            double lowRight = y[i..(b + 1)].Min();
            double prom = y[i] - Math.Max(lowLeft, lowRight);
            if (prom >= 0.05 * span)
            {
                // Skip plateaus already claimed by a neighbor peak.
                if (peaks.Count == 0 || i - peaks[^1].i > w || y[i] > y[peaks[^1].i])
                {
                    if (peaks.Count > 0 && i - peaks[^1].i <= w && y[i] > y[peaks[^1].i])
                        peaks.RemoveAt(peaks.Count - 1);
                    peaks.Add((i, prom));
                }
            }
        }

        foreach (var (i, _) in peaks.OrderByDescending(q => q.prom).Take(8))
        {
            double half = floor + (y[i] - floor) / 2;
            double? fwhm = null;
            int li = i;
            while (li > 0 && y[li] > half) li--;
            int ri = i;
            while (ri < n - 1 && y[ri] > half) ri++;
            if (li > 0 || y[li] <= half)
            {
                if (li < i && ri > i && y[li] <= half && y[ri] <= half)
                {
                    double xl = Lerp(x[li], y[li], x[li + 1], y[li + 1], half);
                    double xr = Lerp(x[ri - 1], y[ri - 1], x[ri], y[ri], half);
                    fwhm = xr - xl;
                }
            }

            string label = fwhm is { } f && f > 0
                ? $"x = {x[i]:0.###}  FWHM {f:0.###}"
                : $"x = {x[i]:0.###}";
            StudioPlot.PointAnnotations.Add((x[i], y[i], label, ss.Series.YAxisId));
        }

        StudioPlot.Redraw();
    }

    private static double Lerp(double x0, double y0, double x1, double y1, double yTarget)
        => Math.Abs(y1 - y0) < 1e-300 ? x0 : x0 + (x1 - x0) * (yTarget - y0) / (y1 - y0);

    private async System.Threading.Tasks.Task ShowEquationFitAsync(StudioSeriesModel ss)
    {
        var formulaBox = new TextBox { Header = "y =", Text = "a + b*x", MinWidth = 300 };
        var paramPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var result = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(formulaBox);
        panel.Children.Add(paramPanel);
        panel.Children.Add(result);

        var boxes = new List<(string Name, NumberBox Box)>();
        void RefreshParams()
        {
            boxes.Clear();
            paramPanel.Children.Clear();
            result.Text = string.Empty;
            try
            {
                var f = PlotFormula.Parse(formulaBox.Text);
                if (f.CurveRefs.Count > 0)
                {
                    result.Text = "Curve references [n] belong in Curve math, not fits.";
                    return;
                }

                foreach (var name in f.Parameters.Take(8))
                {
                    var nb = new NumberBox { Header = name, Value = 1, Width = 90 };
                    boxes.Add((name, nb));
                    paramPanel.Children.Add(nb);
                }
            }
            catch (FormatException ex)
            {
                result.Text = ex.Message;
            }
        }

        formulaBox.TextChanged += (_, _) => RefreshParams();
        RefreshParams();

        PlotSeries? fitted = null;
        var dialog = new ContentDialog
        {
            Title = $"Equation fit — {ss.Series.Name} (visible range)",
            Content = panel,
            PrimaryButtonText = "Fit",
            SecondaryButtonText = "Add curve",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            IsSecondaryButtonEnabled = false,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;   // keep the dialog open; show the fit result
            fitted = null;
            dialog.IsSecondaryButtonEnabled = false;
            try
            {
                var f = PlotFormula.Parse(formulaBox.Text);
                if (f.CurveRefs.Count > 0 || f.Parameters.Count == 0 || f.Parameters.Count > 8)
                {
                    result.Text = f.CurveRefs.Count > 0
                        ? "Curve references [n] belong in Curve math, not fits."
                        : "The formula needs 1–8 free parameters (e.g. a + b*x).";
                    return;
                }

                if (VisiblePairs(ss.Series) is not { } p)
                {
                    result.Text = "Not enough visible data points.";
                    return;
                }

                var p0 = f.Parameters.Select(name => boxes.FirstOrDefault(b => b.Name == name).Box?.Value ?? 1).ToArray();
                var (pFit, r2, ok) = CurveFitter.Fit(f, p.X, p.Y, p0);
                if (!ok)
                {
                    result.Text = "The fit did not converge — try different start values.";
                    return;
                }

                for (int i = 0; i < boxes.Count && i < pFit.Length; i++)
                    boxes[i].Box.Value = pFit[i];
                result.Text = string.Join("   ", f.Parameters.Select((name, i) => $"{name} = {pFit[i]:0.#####}"))
                              + $"   R² = {r2:0.#####}";

                const int N = 240;
                var fx = new double[N];
                var fy = new double[N];
                double x0 = p.X[0], x1 = p.X[^1];
                var noCurves = Array.Empty<double>();
                for (int i = 0; i < N; i++)
                {
                    fx[i] = x0 + (x1 - x0) * i / (N - 1);
                    fy[i] = f.Evaluate(fx[i], noCurves, pFit);
                }

                fitted = new PlotSeries
                {
                    X = fx,
                    Y = fy,
                    Name = $"{ss.Series.Name} — fit: {f.Text}",
                    Color = ss.Series.Color,
                    IsDashed = true,
                    Thickness = 1.8,
                    YAxisId = ss.Series.YAxisId,
                };
                dialog.IsSecondaryButtonEnabled = true;
            }
            catch (FormatException ex)
            {
                result.Text = ex.Message;
            }
        };
        dialog.SecondaryButtonClick += (_, _) =>
        {
            if (fitted is null) return;
            fitted.Name = PlotStudioState.UniqueName(fitted.Name);
            fitted.LineStyle = PlotLineStyle.Dash;
            PlotStudioState.PushUndo("add curve");
            SeriesList.Add(StudioSeriesModel.From(fitted));
            RebuildPanel();
            RebuildPlot();
        };

        await dialog.ShowAsync();
    }

    // ==================================================================
    // Formula curve math: "[1] - [2]", "([1]+[2])/2", "[1]^2", ...
    // ==================================================================

    private void FormulaBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) ComputeFormula();
    }

    private void ComputeFormula_Click(object sender, RoutedEventArgs e) => ComputeFormula();

    private void ComputeFormula()
    {
        FormulaError.Text = string.Empty;
        PlotFormula formula;
        try
        {
            formula = PlotFormula.Parse(FormulaBox.Text);
        }
        catch (FormatException ex)
        {
            FormulaError.Text = ex.Message;
            return;
        }

        if (formula.Parameters.Count > 0)
        {
            FormulaError.Text = $"Unknown name '{formula.Parameters[0]}' — use [1], [2], ... , x, numbers, and functions.";
            return;
        }

        if (formula.CurveRefs.Count == 0)
        {
            FormulaError.Text = "Reference at least one curve, e.g. [1] - [2].";
            return;
        }

        var refs = new List<(double[] X, double[] Y)>();
        foreach (int number in formula.CurveRefs)
        {
            if (number > SeriesList.Count)
            {
                FormulaError.Text = $"There is no curve [{number}].";
                return;
            }

            if (FinitePairs(SeriesList[number - 1].Series) is not { } p)
            {
                FormulaError.Text = $"Curve [{number}] has too few points.";
                return;
            }

            refs.Add(p);
        }

        // Grid = the FIRST referenced curve's x values, restricted to the overlap of all refs.
        double lo = refs.Max(rf => rf.X[0]);
        double hi = refs.Min(rf => rf.X[^1]);
        if (hi <= lo)
        {
            FormulaError.Text = "The referenced curves do not overlap in x.";
            return;
        }

        var baseGrid = refs[0].X.Where(v => v >= lo && v <= hi).ToArray();
        if (baseGrid.Length < 2)
        {
            FormulaError.Text = "The referenced curves do not overlap in x.";
            return;
        }

        var xs = new List<double>();
        var ys = new List<double>();
        var cv = new double[refs.Count];
        var noPars = Array.Empty<double>();
        foreach (double xv in baseGrid)
        {
            for (int k = 0; k < refs.Count; k++)
                cv[k] = Interp(refs[k].X, refs[k].Y, xv);
            double v = formula.Evaluate(xv, cv, noPars);
            xs.Add(xv);
            ys.Add(v);
        }

        var first = SeriesList[formula.CurveRefs[0] - 1].Series;
        if (AddComputedSeries(formula.Text, xs.ToArray(), ys.ToArray(), first.YAxisId))
            AddCurveFlyout.Hide();
        else
            FormulaError.Text = "The result has too few valid points.";
    }

    /// <summary>Linear interpolation on ascending x (clamped at the ends).</summary>
    private static double Interp(double[] x, double[] y, double xv)
    {
        if (xv <= x[0]) return y[0];
        if (xv >= x[^1]) return y[^1];
        int lo = 0, hi = x.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (x[mid] <= xv) lo = mid;
            else hi = mid;
        }

        double t = (xv - x[lo]) / (x[hi] - x[lo]);
        return y[lo] + t * (y[hi] - y[lo]);
    }





    private static string ColorHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Color ParseHex(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            return Color.FromArgb(255,
                Convert.ToByte(hex.Substring(0, 2), 16),
                Convert.ToByte(hex.Substring(2, 2), 16),
                Convert.ToByte(hex.Substring(4, 2), 16));
        }
        catch
        {
            return Colors.Gray;
        }
    }





    /// <summary>Model curves (named "... Model" by the graphs) keep a fixed convention in every
    /// style: dashed, white on a dark background / black on a light one. Renaming a curve away
    /// from "... Model" opts it back into normal styling.</summary>
    private static bool IsModelSeries(StudioSeriesModel ss)
        => ss.Series.Name.Contains(" Model", StringComparison.Ordinal)
           || ss.Series.Name.EndsWith("Model", StringComparison.Ordinal);

    private void ApplyModelLook(StudioSeriesModel ss, Color? overrideColor = null)
    {
        ss.Series.Color = overrideColor
            ?? (ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White);
        ss.Series.LineStyle = PlotLineStyle.ShortDash;
        ss.Series.IsDashed = false;

        // Data curves read at least as heavy as the model — the model sits slightly lighter.
        double dataAvg = SeriesList
            .Where(s => !IsModelSeries(s))
            .Select(s => s.Series.Thickness)
            .DefaultIfEmpty(2.2)
            .Average();
        ss.Series.Thickness = Math.Clamp(dataAvg * 0.8, 0.8, 3);
    }

    private void ClearPlotFixedSize()
    {
        StudioPlot.Width = double.NaN;
        StudioPlot.Height = double.NaN;
        StudioPlot.HorizontalAlignment = HorizontalAlignment.Stretch;
        StudioPlot.VerticalAlignment = VerticalAlignment.Stretch;
    }



    // ==================================================================
    // Color palettes + size presets (Excel-style, replacing the old
    // monolithic styles): the PALETTE drives curve colors, the SIZE
    // preset drives text / figure dimensions — chosen independently.
    // ==================================================================

    private bool _suppressAutoApply;

    private sealed class SavedPalette
    {
        public string Name = string.Empty;
        public List<string> Colors = new();
    }

    private static readonly (string Name, string[] Colors)[] BuiltInPalettes =
    {
        // Brand core (red, gold, gray, black) plus DISTINCT companion jewel tones — no
        // off-red/off-gold variants (too easily confused with the primaries).
        ("FilmSense", new[] { "#A6192E", "#D4AF37", "#58595B", "#000000", "#1F4E79", "#2F6B4F", "#24798E", "#6E4B8C" }),
        ("Grayscale (print)", new[] { "#000000", "#8C8C8C", "#4A4A4A", "#B5B5B5", "#2B2B2B", "#6E6E6E" }),
        ("Publication accent", new[] { "#000000", "#666666", "#1F5FA8", "#A6192E", "#3B7A57", "#8C6D1F" }),
        ("Vivid", new[] { "#00BFFF", "#FF8C00", "#32CD32", "#A855F7", "#EC4899", "#14B8A6" }),
        ("Muted pastel", new[] { "#8AB4D8", "#E8B88A", "#A5C9A5", "#C9A5C4", "#D8A5A5", "#A5C4C9" }),
        ("Blues", new[] { "#0B3C5D", "#1F5FA8", "#3E92CC", "#14B8A6", "#7FB7E0", "#0EA5E9" }),
    };

    private static string PalettesPath => IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FilmSenseStudio", "plot_palettes.json");

    private static List<SavedPalette> LoadUserPalettes()
    {
        try
        {
            if (System.IO.File.Exists(PalettesPath))
                return JsonConvert.DeserializeObject<List<SavedPalette>>(System.IO.File.ReadAllText(PalettesPath)) ?? new();
        }
        catch
        {
            // Corrupt palette file — start fresh.
        }

        return new List<SavedPalette>();
    }

    private static void SaveUserPalettes(List<SavedPalette> palettes)
    {
        try
        {
            System.IO.Directory.CreateDirectory(IOPath.GetDirectoryName(PalettesPath)!);
            System.IO.File.WriteAllText(PalettesPath, JsonConvert.SerializeObject(palettes, Formatting.Indented));
        }
        catch
        {
            // Best effort.
        }
    }

    private void RefreshPaletteBox()
    {
        string? selected = PaletteBox.SelectedItem as string;
        var names = new List<string> { "Original colors" };
        names.AddRange(BuiltInPalettes.Select(p => p.Name));
        names.AddRange(LoadUserPalettes().Select(p => p.Name));

        _suppressAutoApply = true;
        PaletteBox.ItemsSource = names;
        // Curves ARRIVE with their own colors, so the truthful default selection is "Original
        // colors" — claiming FilmSense here made the first click on FilmSense a no-op (the
        // selection didn't change, so nothing fired).
        int idx = selected is null ? 0 : Math.Max(0, names.IndexOf(selected));
        PaletteBox.SelectedIndex = Math.Min(idx, names.Count - 1);
        _suppressAutoApply = false;
    }

    private Color[]? PaletteByName(string name)
    {
        foreach (var (n, colors) in BuiltInPalettes)
            if (n == name)
                return colors.Select(ParseHex).ToArray();
        return LoadUserPalettes().FirstOrDefault(p => p.Name == name)?.Colors.Select(ParseHex).ToArray();
    }

    /// <summary>Selecting a palette recolors ALL data curves in row order (models keep their
    /// convention); "Original colors" restores each curve's arrival color.</summary>
    private void PaletteBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ApplySelectedPalette();

    /// <summary>Re-selecting the SAME palette (no SelectionChanged) still re-applies it when the
    /// curves have drifted from it — e.g. manual recolors since the last apply.</summary>
    private void PaletteBox_DropDownClosed(object sender, object e)
        => ApplySelectedPalette();

    private void ApplySelectedPalette()
    {
        if (_suppressAutoApply || PaletteBox.SelectedItem is not string name) return;

        // Work out the target color per data row first: applying (and pushing an undo entry)
        // only when something actually changes keeps a dismissed dropdown a true no-op.
        var dataRows = SeriesList.Where(s => !IsModelSeries(s)).ToList();
        Color[]? palette = name == "Original colors" ? null : PaletteByName(name);
        if (name != "Original colors" && palette is not { Length: > 0 }) return;
        Color TargetFor(int i) => palette == null ? dataRows[i].OriginalColor : palette[i % palette.Length];

        bool changes = false;
        for (int i = 0; i < dataRows.Count && !changes; i++)
            changes = dataRows[i].Series.Color != TargetFor(i);
        if (!changes) return;

        PlotStudioState.PushUndo("palette", "studio-palette");
        for (int i = 0; i < dataRows.Count; i++)
        {
            var c = TargetFor(i);
            dataRows[i].Series.Color = c;
            foreach (var t in dataRows[i].Trendlines) t.Color = c;
        }

        foreach (var model in SeriesList.Where(IsModelSeries))
            ApplyModelLook(model);
        RebuildPanel();
        RebuildPlot();
    }

    /// <summary>Assigns palette colors across the given rows in order (cycling), keeping each
    /// row's trendlines in step.</summary>
    private static void ApplyPaletteColors(IReadOnlyList<StudioSeriesModel> rows, Color[] colors)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var c = colors[i % colors.Length];
            rows[i].Series.Color = c;
            foreach (var t in rows[i].Trendlines) t.Color = c;
        }
    }

    private async void SavePalette_Click(object sender, RoutedEventArgs e)
    {
        var dataRows = SeriesList.Where(s => !IsModelSeries(s)).ToList();
        if (dataRows.Count == 0) return;

        var nameBox = new TextBox { Header = "Palette name", Text = "My palette", MinWidth = 240 };
        var dialog = new ContentDialog
        {
            Title = "Save current colors as palette",
            Content = nameBox,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text)) return;

        string pname = nameBox.Text.Trim();
        if (pname == "Original colors" || BuiltInPalettes.Any(p => p.Name == pname))
            pname += " (custom)";
        var palettes = LoadUserPalettes();
        palettes.RemoveAll(p => p.Name == pname);
        palettes.Add(new SavedPalette
        {
            Name = pname,
            Colors = dataRows.Select(s => ColorHex(s.Series.Color)).ToList(),
        });
        SaveUserPalettes(palettes);
        RefreshPaletteBox();
        _suppressAutoApply = true;
        PaletteBox.SelectedItem = pname;
        _suppressAutoApply = false;
    }

    private void DeletePalette_Click(object sender, RoutedEventArgs e)
    {
        if (PaletteBox.SelectedItem is not string name) return;
        if (name == "Original colors" || BuiltInPalettes.Any(p => p.Name == name)) return;   // built-ins stay
        var palettes = LoadUserPalettes();
        palettes.RemoveAll(p => p.Name == name);
        SaveUserPalettes(palettes);
        RefreshPaletteBox();
    }

    // ---- Size presets (text sizes / font / ticks / figure dimensions) ----

    private sealed record SizePreset(string Name, double? Title, double? Tick, double? PlotTitle,
        string? Font, bool Ticks, bool Grid, double? W, double? H);

    private static readonly SizePreset[] SizePresets =
    {
        new("Default", null, null, null, null, Ticks: false, Grid: true, null, null),
        new("Medium text", 14, 13, 16, "FilmSense Light", Ticks: false, Grid: true, null, null),
        new("Large text", 18, 16, 18, "FilmSense Light", Ticks: false, Grid: true, null, null),
        new("Publication", 16, 14, 18, "FilmSense Light", Ticks: true, Grid: false, null, null),
        new("Publication (serif)", 16, 14, 18, "Times New Roman", Ticks: true, Grid: false, null, null),
        new("Two-column figure", 18, 16, 18, "FilmSense Light", Ticks: true, Grid: false, 480, 360),
        new("Two-column (serif)", 18, 16, 18, "Times New Roman", Ticks: true, Grid: false, 480, 360),
    };

    private void RefreshSizeBox()
    {
        _suppressAutoApply = true;
        SizeBox.ItemsSource = SizePresets.Select(p => p.Name).ToList();
        SizeBox.SelectedIndex = 0;
        _suppressAutoApply = false;
    }

    private void SizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAutoApply || SizeBox.SelectedIndex < 0 || SizeBox.SelectedIndex >= SizePresets.Length) return;
        var p = SizePresets[SizeBox.SelectedIndex];

        var ap = StudioPlot.Appearance;
        ap.TitleSize = p.Title;
        ap.TickSize = p.Tick;
        ap.PlotTitleSize = p.PlotTitle;
        ap.FontFamilyName = p.Font;
        ap.GridVisible = p.Grid;
        ap.GridOpacity = 1.0;
        ap.XMajorTicks = p.Ticks;
        ap.XMinorTicks = p.Ticks;
        ap.Y1MajorTicks = p.Ticks;
        ap.Y1MinorTicks = p.Ticks;
        ap.Y2MajorTicks = p.Ticks;
        ap.Y2MinorTicks = p.Ticks;
        StudioPlot.LegendOptions.FontSize = p.Tick is { } t ? t - 2 : null;

        if (p.W is { } w && p.H is { } h)
        {
            StudioPlot.Width = w;
            StudioPlot.Height = h;
            StudioPlot.HorizontalAlignment = HorizontalAlignment.Left;
            StudioPlot.VerticalAlignment = VerticalAlignment.Top;
        }
        else
        {
            ClearPlotFixedSize();
        }

        StudioPlot.ApplyAppearance();
        RebuildPlot();
    }

    // ==================================================================
    // Row selection (click / Shift-range / Ctrl-toggle) + right-click menu.
    // ==================================================================

    private readonly List<Border> _rowBorders = new();

    // ---- Drag-to-reorder state -------------------------------------------------------------
    private int _dragIndex = -1;
    private Border _dropIndicatorRow;

    /// <summary>Marks the insertion point <paramref name="insertIndex"/> (0..rowCount) with a
    /// bold accent edge: the TOP of the row it lands before, or the BOTTOM of the last row for
    /// an end-of-list drop.</summary>
    private void ShowDropIndicatorAt(int insertIndex)
    {
        if (_rowBorders.Count == 0) return;
        bool atEnd = insertIndex >= _rowBorders.Count;
        var row = atEnd ? _rowBorders[^1] : _rowBorders[Math.Max(0, insertIndex)];
        ClearDropIndicator();   // the edge can change on the SAME row (top vs bottom), so always reset
        _dropIndicatorRow = row;
        row.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xA6, 0x19, 0x2E));
        row.BorderThickness = atEnd ? new Thickness(0, 0, 0, 3) : new Thickness(0, 3, 0, 0);
    }

    private void ClearDropIndicator()
    {
        if (_dropIndicatorRow == null) return;
        _dropIndicatorRow.BorderBrush = null;
        _dropIndicatorRow.BorderThickness = new Thickness(0);
        _dropIndicatorRow = null;
    }

    /// <summary>
    /// Moves the dragged row — or, when the dragged row is part of the selection, the WHOLE
    /// selection in its current relative order — so it sits at <paramref name="insertAt"/>
    /// (an index into the list as it is now). Curve-math numbering, legend order, palette
    /// cycling, and draw order all follow the list order, so the panel and plot rebuild.
    /// </summary>
    private void MoveDraggedRows(int insertAt)
    {
        ClearDropIndicator();
        int from = _dragIndex;
        _dragIndex = -1;
        if (from < 0 || from >= SeriesList.Count) return;

        var moving = SeriesList[from].Selected
            ? SeriesList.Where(s => s.Selected).ToList()
            : new List<StudioSeriesModel> { SeriesList[from] };
        if (moving.Count == 0 || moving.Count == SeriesList.Count) return;

        PlotStudioState.PushUndo("reorder");

        // Translate the insertion point into the list WITHOUT the moving rows, then rebuild.
        insertAt = Math.Clamp(insertAt, 0, SeriesList.Count);
        int before = SeriesList.Take(insertAt).Count(s => !moving.Contains(s));
        var remaining = SeriesList.Where(s => !moving.Contains(s)).ToList();

        SeriesList.Clear();
        SeriesList.AddRange(remaining.Take(before));
        SeriesList.AddRange(moving);
        SeriesList.AddRange(remaining.Skip(before));

        _selectionAnchor = SeriesList.FindIndex(s => ReferenceEquals(s, moving[0]));
        RebuildPanel();
        RebuildPlot();
    }
    private int _selectionAnchor = -1;

    private void SelectRow(int index, Windows.System.VirtualKeyModifiers mods)
    {
        if (index < 0 || index >= SeriesList.Count) return;
        bool shift = mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift);
        bool ctrl = mods.HasFlag(Windows.System.VirtualKeyModifiers.Control);

        if (shift && _selectionAnchor >= 0)
        {
            int lo = Math.Min(_selectionAnchor, index), hi = Math.Max(_selectionAnchor, index);
            for (int i = 0; i < SeriesList.Count; i++)
                SetRowSelected(SeriesList[i], i >= lo && i <= hi);
        }
        else if (ctrl)
        {
            SetRowSelected(SeriesList[index], !SeriesList[index].Selected);
            _selectionAnchor = index;
        }
        else
        {
            for (int i = 0; i < SeriesList.Count; i++)
                SetRowSelected(SeriesList[i], i == index);
            _selectionAnchor = index;
        }

        RefreshSelectionVisuals();
    }

    private int _selectionSeqCounter;

    /// <summary>Sets a row's selection, stamping the click order (SelectionSeq) each time a row
    /// newly joins the selection — this is the order "Colors from palette" assigns colors in.</summary>
    private void SetRowSelected(StudioSeriesModel row, bool value)
    {
        if (value && !row.Selected) row.SelectionSeq = ++_selectionSeqCounter;
        row.Selected = value;
    }

    private void RefreshSelectionVisuals()
    {
        var accent = Application.Current.Resources["SubtleFillColorSecondaryBrush"] as Brush;
        for (int i = 0; i < _rowBorders.Count && i < SeriesList.Count; i++)
            _rowBorders[i].Background = SeriesList[i].Selected ? accent : null;
    }

    private List<StudioSeriesModel> SelectedRows() => SeriesList.Where(s => s.Selected).ToList();

    private void ShowRowMenu(FrameworkElement anchor)
    {
        var selected = SelectedRows();
        MenuFlyout menu;
        if (selected.Count <= 1 && selected.FirstOrDefault() is { } only)
        {
            menu = BuildFxMenu(only);
            var colorItem = new MenuFlyoutItem { Text = "Color..." };
            colorItem.Click += (_, _) => StudioPlot.ShowSeriesColorEditor(only.Series.Name, anchor);
            menu.Items.Insert(0, colorItem);
            menu.Items.Insert(1, new MenuFlyoutSeparator());
        }
        else
        {
            menu = BuildMultiMenu(selected);
        }

        menu.ShowAt(anchor);
    }

    private MenuFlyout BuildMultiMenu(List<StudioSeriesModel> selected)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = $"{selected.Count} series selected", IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());

        // "Edit colors automatically": assign the current palette across the selection in order.
        var pal = new MenuFlyoutItem { Text = "Colors from palette" };
        pal.Click += (_, _) => ApplyPaletteToRows(selected);
        menu.Items.Add(pal);

        var one = new MenuFlyoutItem { Text = "Set one color..." };
        one.Click += (_, _) => PickColorForRowsAsync(selected);
        menu.Items.Add(one);

        var styleSub = new MenuFlyoutSubItem { Text = "Line style" };
        foreach (var (label, style) in new[]
        {
            ("Solid", PlotLineStyle.Solid), ("Dash", PlotLineStyle.Dash),
            ("Short dash", PlotLineStyle.ShortDash), ("Dotted", PlotLineStyle.Dot),
            ("Dash-dot", PlotLineStyle.DashDot),
        })
        {
            var it = new MenuFlyoutItem { Text = label };
            var captured = style;
            it.Click += (_, _) =>
            {
                PlotStudioState.PushUndo("line style");
                foreach (var r in selected)
                {
                    r.Series.LineStyle = captured;
                    r.Series.IsDashed = false;
                    r.Series.IsScatter = false;
                }

                RebuildPanel();
                RebuildPlot();
            };
            styleSub.Items.Add(it);
        }

        styleSub.Items.Add(new MenuFlyoutSeparator());
        var dotsAll = new MenuFlyoutItem { Text = "Dots" };
        dotsAll.Click += (_, _) =>
        {
            PlotStudioState.PushUndo("line style");
            foreach (var r in selected) r.Series.IsScatter = true;
            RebuildPanel();
            RebuildPlot();
        };
        styleSub.Items.Add(dotsAll);

        menu.Items.Add(styleSub);

        var thickSub = new MenuFlyoutSubItem { Text = "Thickness" };
        foreach (double t in new[] { 1.0, 1.5, 2.0, 3.0, 4.0 })
        {
            var it = new MenuFlyoutItem { Text = t.ToString("0.#") };
            double captured = t;
            it.Click += (_, _) =>
            {
                PlotStudioState.PushUndo("thickness");
                foreach (var r in selected) r.Series.Thickness = captured;
                RebuildPlot();
            };
            thickSub.Items.Add(it);
        }

        menu.Items.Add(thickSub);

        var axisSub = new MenuFlyoutSubItem { Text = "Axis" };
        foreach (var (label, id) in new[] { ("Left (primary)", "Primary"), ("Right (secondary)", "Secondary") })
        {
            var it = new MenuFlyoutItem { Text = label };
            var captured = id;
            it.Click += (_, _) => SetSeriesAxis(selected, captured);
            axisSub.Items.Add(it);
        }

        menu.Items.Add(axisSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Difference of exactly two curves (interpolated onto their x-overlap). Both directions
        // offered since order matters; the same result is available via the "[1] - [2]" formula.
        if (selected.Count == 2)
        {
            var a = selected[0];
            var b = selected[1];
            var diff = new MenuFlyoutSubItem { Text = "Difference" };
            var ab = new MenuFlyoutItem { Text = $"{TruncName(a.Series.Name)} − {TruncName(b.Series.Name)}" };
            ab.Click += (_, _) => AddDifference(a, b);
            var ba = new MenuFlyoutItem { Text = $"{TruncName(b.Series.Name)} − {TruncName(a.Series.Name)}" };
            ba.Click += (_, _) => AddDifference(b, a);
            diff.Items.Add(ab);
            diff.Items.Add(ba);
            menu.Items.Add(diff);
        }

        // Bulk label editing across the selection.
        var namesSub = new MenuFlyoutSubItem { Text = "Names" };
        var pre = new MenuFlyoutItem { Text = "Add text before..." };
        pre.Click += async (_, _) =>
        {
            var t = await PromptTextAsync("Add text before", "Text to prepend to each name", "e.g. Legacy ");
            if (!string.IsNullOrEmpty(t)) ApplyBatchRename(selected, n => t + n, "add prefix");
        };
        var suf = new MenuFlyoutItem { Text = "Add text after..." };
        suf.Click += async (_, _) =>
        {
            var t = await PromptTextAsync("Add text after", "Text to append to each name", "e.g.  (FS Studio)");
            if (!string.IsNullOrEmpty(t)) ApplyBatchRename(selected, n => n + t, "add suffix");
        };
        var fr = new MenuFlyoutItem { Text = "Find & replace..." };
        fr.Click += async (_, _) =>
        {
            // Pre-fill "find" with the text common to every selected name (e.g. "prev ") so the
            // shared part can be stripped (replace with nothing) or swapped in one step.
            string common = LongestCommonSubstring(selected.Select(s => s.Series.Name).ToList());
            var r = await PromptFindReplaceAsync(common);
            if (r is { } rep && rep.Find.Length > 0)
                ApplyBatchRename(selected, n => n.Replace(rep.Find, rep.Replace), "rename");
        };
        namesSub.Items.Add(pre);
        namesSub.Items.Add(suf);
        namesSub.Items.Add(fr);
        menu.Items.Add(namesSub);

        menu.Items.Add(new MenuFlyoutSeparator());
        // Visibility of the whole selection (the rows' checkboxes follow).
        void SetVisible(Func<StudioSeriesModel, bool> visible, string what)
        {
            PlotStudioState.PushUndo(what);
            foreach (var r in SeriesList) r.Visible = visible(r);
            RebuildPanel();
            RebuildPlot();
        }
        var hide = new MenuFlyoutItem { Text = "Hide selected" };
        hide.Click += (_, _) => SetVisible(r => r.Visible && !selected.Contains(r), "hide series");
        var show = new MenuFlyoutItem { Text = "Show selected" };
        show.Click += (_, _) => SetVisible(r => r.Visible || selected.Contains(r), "show series");
        var only = new MenuFlyoutItem { Text = "Show only selected" };
        only.Click += (_, _) => SetVisible(r => selected.Contains(r), "show only selected");
        menu.Items.Add(hide);
        menu.Items.Add(show);
        menu.Items.Add(only);

        var remove = new MenuFlyoutItem { Text = "Remove selected" };
        remove.Click += (_, _) =>
        {
            PlotStudioState.PushUndo("remove series");
            foreach (var r in selected) SeriesList.Remove(r);
            RebuildPanel();
            RebuildPlot();
        };
        menu.Items.Add(remove);
        return menu;
    }

    /// <summary>Moves the given curves (and their attached trendlines) onto the primary (left)
    /// or secondary (right) Y axis. The secondary axis appears/disappears with its content.</summary>
    private void SetSeriesAxis(IReadOnlyList<StudioSeriesModel> rows, string yAxisId)
    {
        PlotStudioState.PushUndo("axis change");
        foreach (var r in rows)
        {
            r.Series.YAxisId = yAxisId;
            foreach (var trend in r.Trendlines)
                trend.YAxisId = yAxisId;
        }

        RebuildPlot();
    }

    /// <summary>Applies the currently selected palette across the given rows (row order, cycling);
    /// model curves keep their convention.</summary>
    private void ApplyPaletteToRows(IReadOnlyList<StudioSeriesModel> rows)
    {
        if (PaletteBox.SelectedItem is not string name) return;
        PlotStudioState.PushUndo("palette");
        if (name == "Original colors")
        {
            foreach (var r in rows)
            {
                r.Series.Color = r.OriginalColor;
                foreach (var t in r.Trendlines) t.Color = r.OriginalColor;
            }
        }
        else if (PaletteByName(name) is { Length: > 0 } colors)
        {
            // Assign in the order the curves were SELECTED (click order), not list order — so
            // picking the curves to compare in a consistent sequence gives them matching colors.
            var ordered = rows.Where(r => !IsModelSeries(r)).OrderBy(r => r.SelectionSeq).ToList();
            ApplyPaletteColors(ordered, colors);
        }

        RebuildPanel();
        RebuildPlot();
    }

    private async void PickColorForRowsAsync(List<StudioSeriesModel> rows)
    {
        if (rows.Count == 0) return;
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false,
            IsMoreButtonVisible = false,
            Color = rows[0].Series.Color,
            Width = 280,
        };
        var dialog = new ContentDialog
        {
            Title = "Set color",
            Content = picker,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        PlotStudioState.PushUndo("set color");
        foreach (var r in rows)
        {
            r.Series.Color = picker.Color;
            foreach (var t in r.Trendlines) t.Color = picker.Color;
        }

        RebuildPanel();
        RebuildPlot();
    }

    // ==================================================================
    // Sessions: the whole workspace to/from a .fsplot JSON file.
    // ==================================================================

    private sealed class SessionSeries
    {
        public string Name = string.Empty;
        public double[] X = Array.Empty<double>();
        public double[] Y = Array.Empty<double>();
        public double[]? YError;
        public string Color = "#FFFFFF";
        public string LineStyle = "Solid";
        public double Thickness = 2;
        public string YAxisId = "Primary";
        public string? YAxisLabel;
        public bool IsScatter;
        public bool Visible = true;
        public double MarkerSize = 8;
        public double FillOpacity;
    }

    private sealed class SessionFile
    {
        public string XTitle = string.Empty;
        public string Title = "Plot Studio";
        public bool LogX, LogY1, LogY2, EnergyScale;
        public List<SessionSeries> Series = new();
        public List<PlotTextAnnotation> TextAnnotations = new();
        public List<PlotShadedRegion> ShadedRegions = new();

        // Plot chrome (GridVisible != null marks a session that carries it).
        public double? TitleSize;
        public double? TickSize;
        public double? PlotTitleSize;
        public string? FontFamilyName;
        public string? TextColor;
        public bool? GridVisible;
        public double? GridOpacity;
        public string? GridColor;
        public string? AxisColor;

        public double? LegendFontSize;
        public bool? LegendHorizontal;
        public string? LegendBackground;
        public string? LegendOutline;
        public List<string> HiddenLegendNames = new();

        public bool? XMajorTicks;
        public bool? XMinorTicks;
        public bool? Y1MajorTicks;
        public bool? Y1MinorTicks;
        public bool? Y2MajorTicks;
        public bool? Y2MinorTicks;
    }

    private void SaveSession_Click(object sender, RoutedEventArgs e)
    {
        if (SeriesList.Count == 0) return;
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string? path = Tutorial.NativeOpenFileDialog.PickSaveFile(
            hwnd, start, "Save Plot Studio Session", "PlotStudio", ("Plot Studio session", ".fsplot"));
        if (path is null) return;
        Services.LastFolder.Note(path);

        var file = new SessionFile
        {
            XTitle = PlotStudioState.XTitle,
            Title = PlotStudioState.Title,
            LogX = StudioPlot.LogX,
            LogY1 = StudioPlot.LogYPrimary,
            LogY2 = StudioPlot.LogYSecondary,
            EnergyScale = StudioPlot.ShowEnergyScale,
            TextAnnotations = StudioPlot.TextAnnotations.ToList(),
            ShadedRegions = StudioPlot.ShadedRegions.ToList(),
            TitleSize = StudioPlot.Appearance.TitleSize,
            TickSize = StudioPlot.Appearance.TickSize,
            PlotTitleSize = StudioPlot.Appearance.PlotTitleSize,
            FontFamilyName = StudioPlot.Appearance.FontFamilyName,
            TextColor = StudioPlot.Appearance.TextColor is { } stc ? ColorHex(stc) : null,
            GridVisible = StudioPlot.Appearance.GridVisible,
            GridOpacity = StudioPlot.Appearance.GridOpacity,
            GridColor = StudioPlot.Appearance.GridColor is { } sgc ? ColorHex(sgc) : null,
            AxisColor = StudioPlot.Appearance.AxisColor is { } sax ? ColorHex(sax) : null,
            LegendFontSize = StudioPlot.LegendOptions.FontSize,
            LegendHorizontal = StudioPlot.LegendOptions.Horizontal,
            LegendBackground = StudioPlot.LegendOptions.BackgroundColor is { } slb ? ColorHex(slb) : null,
            LegendOutline = StudioPlot.LegendOptions.OutlineColor is { } slo ? ColorHex(slo) : null,
            HiddenLegendNames = StudioPlot.LegendOptions.HiddenNames.ToList(),
            XMajorTicks = StudioPlot.Appearance.XMajorTicks,
            XMinorTicks = StudioPlot.Appearance.XMinorTicks,
            Y1MajorTicks = StudioPlot.Appearance.Y1MajorTicks,
            Y1MinorTicks = StudioPlot.Appearance.Y1MinorTicks,
            Y2MajorTicks = StudioPlot.Appearance.Y2MajorTicks,
            Y2MinorTicks = StudioPlot.Appearance.Y2MinorTicks,
        };
        foreach (var ss in SeriesList)
        {
            // Trendlines flatten into plain curves (they carry their fitted data anyway).
            foreach (var s in new[] { ss.Series }.Concat(ss.Trendlines))
            {
                file.Series.Add(new SessionSeries
                {
                    Name = s.Name,
                    X = s.X,
                    Y = s.Y,
                    YError = s.YError,
                    Color = ColorHex(s.Color),
                    LineStyle = (s.LineStyle != PlotLineStyle.Solid ? s.LineStyle : s.IsDashed ? PlotLineStyle.Dash : PlotLineStyle.Solid).ToString(),
                    Thickness = s.Thickness,
                    YAxisId = s.YAxisId,
                    YAxisLabel = s.YAxisLabel,
                    IsScatter = s.IsScatter,
                    Visible = ss.Visible,
                    MarkerSize = s.MarkerSize,
                    FillOpacity = s.FillOpacity,
                });
            }
        }

        try
        {
            System.IO.File.WriteAllText(path, JsonConvert.SerializeObject(file, Formatting.Indented));
        }
        catch
        {
            // Best effort.
        }
    }

    private void OpenSession_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open Plot Studio Session", ".fsplot", ".json");
        if (picked is not { Length: > 0 }) return;
        Services.LastFolder.Note(picked[0]);

        SessionFile? file;
        try
        {
            file = JsonConvert.DeserializeObject<SessionFile>(System.IO.File.ReadAllText(picked[0]));
        }
        catch
        {
            file = null;
        }

        if (file is null) return;

        PlotStudioState.PushUndo("open session");
        SeriesList.Clear();
        PlotStudioState.XTitle = file.XTitle;
        PlotStudioState.Title = file.Title;
        foreach (var s in file.Series)
        {
            if (s.X.Length == 0 || s.Y.Length == 0) continue;
            var loaded = StudioSeriesModel.From(new PlotSeries
            {
                Name = PlotStudioState.UniqueName(string.IsNullOrWhiteSpace(s.Name) ? "Series" : s.Name),
                X = s.X,
                Y = s.Y,
                YError = s.YError,
                Color = ParseHex(s.Color),
                LineStyle = Enum.TryParse<PlotLineStyle>(s.LineStyle, out var ls) ? ls : PlotLineStyle.Solid,
                Thickness = s.Thickness > 0 ? s.Thickness : 2,
                YAxisId = s.YAxisId,
                YAxisLabel = s.YAxisLabel,
                IsScatter = s.IsScatter,
                MarkerSize = s.MarkerSize > 0 ? s.MarkerSize : 8,
                FillOpacity = s.FillOpacity,
            });
            loaded.Visible = s.Visible;
            SeriesList.Add(loaded);
        }

        StudioPlot.LogX = file.LogX;
        StudioPlot.LogYPrimary = file.LogY1;
        StudioPlot.LogYSecondary = file.LogY2;
        StudioPlot.ShowEnergyScale = file.EnergyScale;
        if (file.GridVisible is not null)
        {
            var ap = StudioPlot.Appearance;
            ap.TitleSize = file.TitleSize;
            ap.TickSize = file.TickSize;
            ap.PlotTitleSize = file.PlotTitleSize;
            ap.FontFamilyName = file.FontFamilyName;
            ap.TextColor = file.TextColor is { } t ? ParseHex(t) : null;
            ap.GridVisible = file.GridVisible.Value;
            ap.GridOpacity = file.GridOpacity ?? 1.0;
            ap.GridColor = file.GridColor is { } g ? ParseHex(g) : null;
            ap.AxisColor = file.AxisColor is { } fax ? ParseHex(fax) : null;
            StudioPlot.LegendOptions.FontSize = file.LegendFontSize;
            StudioPlot.LegendOptions.Horizontal = file.LegendHorizontal ?? false;
            StudioPlot.LegendOptions.BackgroundColor = file.LegendBackground is { } flb ? ParseHex(flb) : null;
            StudioPlot.LegendOptions.OutlineColor = file.LegendOutline is { } flo ? ParseHex(flo) : null;
            StudioPlot.LegendOptions.HiddenNames.Clear();
            foreach (var hidden in file.HiddenLegendNames)
                StudioPlot.LegendOptions.HiddenNames.Add(hidden);
            ap.XMajorTicks = file.XMajorTicks ?? false;
            ap.XMinorTicks = file.XMinorTicks ?? false;
            ap.Y1MajorTicks = file.Y1MajorTicks ?? false;
            ap.Y1MinorTicks = file.Y1MinorTicks ?? false;
            ap.Y2MajorTicks = file.Y2MajorTicks ?? false;
            ap.Y2MinorTicks = file.Y2MinorTicks ?? false;
            StudioPlot.ApplyAppearance();
        }

        StudioPlot.TextAnnotations.Clear();
        StudioPlot.TextAnnotations.AddRange(file.TextAnnotations);
        StudioPlot.ShadedRegions.Clear();
        StudioPlot.ShadedRegions.AddRange(file.ShadedRegions);
        StudioPlot.PointAnnotations.Clear();

        RebuildPanel();
        RebuildPlot();
    }

    private void ClearStudio_Click(object sender, RoutedEventArgs e)
    {
        PlotStudioState.PushUndo("clear");
        SeriesList.Clear();
        PlotStudioState.Title = "Plot Studio";
        PlotStudioState.XTitle = string.Empty;
        StudioPlot.TextAnnotations.Clear();
        StudioPlot.ShadedRegions.Clear();
        StudioPlot.PointAnnotations.Clear();
        RebuildPanel();
        RebuildPlot();
    }

    // ==================================================================
    // Comparison data (clipboard / file). A header token like "psi_err"
    // becomes error bars for the column before it.
    // ==================================================================

    private async void PasteData_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text)) return;
            AddParsedData(await view.GetTextAsync());
        }
        catch
        {
            // Clipboard unavailable — nothing to add.
        }
    }

    private void LoadFile_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Load X-Y Data", ".txt", ".csv", ".dat");
        if (picked is not { Length: > 0 }) return;
        Services.LastFolder.Note(picked[0]);

        try
        {
            AddParsedData(System.IO.File.ReadAllText(picked[0]));
        }
        catch
        {
            // Unreadable file — nothing to add.
        }
    }

    private void AddParsedData(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        List<string>? header = null;
        var rows = new List<double[]>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var toks = System.Text.RegularExpressions.Regex.Split(line, @"[\t,;]+|\s+");
            if (toks.Length < 2) continue;

            var vals = new double[toks.Length];
            bool numeric = true;
            for (int i = 0; i < toks.Length; i++)
            {
                if (!double.TryParse(toks[i], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out vals[i]))
                {
                    numeric = false;
                    break;
                }
            }

            if (!numeric)
            {
                if (rows.Count == 0) header = toks.ToList();
                continue;
            }

            rows.Add(vals);
        }

        if (rows.Count < 2) return;

        int cols = rows.Min(r => r.Length);
        var x = rows.Select(r => r[0]).ToArray();
        StudioSeriesModel? previous = null;
        for (int c = 1; c < cols; c++)
        {
            var y = rows.Select(r => r[c]).ToArray();
            string colName = header is not null && header.Count > c ? header[c] : string.Empty;

            bool isError = previous is not null && colName.Length > 0
                && (colName.EndsWith("_err", StringComparison.OrdinalIgnoreCase)
                    || colName.Equals("err", StringComparison.OrdinalIgnoreCase)
                    || colName.Equals("error", StringComparison.OrdinalIgnoreCase));
            if (isError)
            {
                previous!.Series.YError = y;
                continue;
            }

            string baseName = colName.Length > 0 ? colName : cols == 2 ? "Imported" : $"Imported {c}";
            var model = StudioSeriesModel.From(new PlotSeries
            {
                X = x,
                Y = y,
                Name = PlotStudioState.UniqueName(baseName),
                Color = ImportPalette[PlotStudioState.ImportColorIx++ % ImportPalette.Length],
                Thickness = 2,
            });
            SeriesList.Add(model);
            previous = model;
        }

        RebuildPanel();
        RebuildPlot();
    }
}
