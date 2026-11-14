using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Controls;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace FilmSenseStudio.Views;

/// <summary>
/// Plot Studio: curves from an FS-1 calibration log (STcal_auto.txt, STcal_warmup.txt), read directly — no calibration
/// analysis. Pick the X axis, a parameter, an optional second-axis parameter, the wavelengths, and whether to plot the
/// change from the first record. The log and the choices are kept for the next visit.
/// </summary>
public sealed partial class PlotStudioPage
{
    private static CalibrationLog? _calLog;
    private static string _calX = "Time", _calY = "RetComp", _calY2 = "";
    private static readonly HashSet<int> _calChannels = new() { 0 };
    private static bool _calDiff;

    private const string RecordAxis = "Record #";

    // One color per LED, from the UV to the near infrared; the second-axis curve of an LED keeps its color (dashed).
    private static readonly Color[] LedPalette =
    {
        Color.FromArgb(255, 124, 58, 237),   // violet
        Color.FromArgb(255, 37, 99, 235),    // blue
        Color.FromArgb(255, 22, 163, 74),    // green
        Color.FromArgb(255, 202, 138, 4),    // amber
        Color.FromArgb(255, 234, 88, 12),    // orange
        Color.FromArgb(255, 220, 38, 38),    // red
        Color.FromArgb(255, 159, 18, 57),    // crimson
        Color.FromArgb(255, 120, 53, 15),    // brown
    };

    private async void CalibrationLog_Click(object sender, RoutedEventArgs e)
    {
        AddCurveFlyout.Hide();
        if (_calLog == null && !TryPickCalibrationLog(out string? openError))
        {
            if (openError != null)
                await new ContentDialog { Title = "Calibration log", Content = openError, CloseButtonText = "OK", XamlRoot = XamlRoot }.ShowAsync();
            return;
        }

        var fileText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        var xBox = new ComboBox { Header = "X axis", HorizontalAlignment = HorizontalAlignment.Stretch };
        var yBox = new ComboBox { Header = "Parameter", HorizontalAlignment = HorizontalAlignment.Stretch };
        var y2Box = new ComboBox { Header = "Second Y axis (optional)", HorizontalAlignment = HorizontalAlignment.Stretch };
        var channelsTitle = new TextBlock { Text = "Wavelengths", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var channelsGrid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 4, ItemWidth = 105 };
        var allLink = new HyperlinkButton { Content = "All", Padding = new Thickness(4, 0, 4, 0) };
        var noneLink = new HyperlinkButton { Content = "None", Padding = new Thickness(4, 0, 4, 0) };
        var channelsHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { channelsTitle, allLink, noneLink } };
        var channelsPanel = new StackPanel { Spacing = 4, Children = { channelsHeader, channelsGrid } };
        var diffBox = new CheckBox { Content = "Difference from the first point", IsChecked = _calDiff };
        var openButton = new Button { Content = "Open another log..." };

        CalibrationLog.Parameter? Param(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as CalibrationLog.Parameter;

        // The wavelength list follows the parameter (or, when that is a single value, the second-axis parameter).
        CalibrationLog.Parameter? ChannelSource()
        {
            var y = Param(yBox);
            if (y is { IsSingle: false }) return y;
            var y2 = Param(y2Box);
            return y2 is { IsSingle: false } ? y2 : null;
        }

        void FillChannels()
        {
            channelsGrid.Children.Clear();
            var src = ChannelSource();
            channelsPanel.Visibility = src == null ? Visibility.Collapsed : Visibility.Visible;
            if (src == null) return;
            channelsTitle.Text = src.Kind == CalibrationLog.ChannelKind.Position ? "Positions" : "Wavelengths";
            for (int c = 0; c < src.ChannelColumns.Count; c++)
            {
                int ch = c;
                var cb = new CheckBox { Content = _calLog!.ChannelLabel(src, ch), IsChecked = _calChannels.Contains(ch), MinWidth = 0 };
                cb.Checked += (_, _) => _calChannels.Add(ch);
                cb.Unchecked += (_, _) => _calChannels.Remove(ch);
                channelsGrid.Children.Add(cb);
            }
        }

        allLink.Click += (_, _) => { foreach (var cb in channelsGrid.Children.OfType<CheckBox>()) cb.IsChecked = true; };
        noneLink.Click += (_, _) => { foreach (var cb in channelsGrid.Children.OfType<CheckBox>()) cb.IsChecked = false; };

        void FillFromLog()
        {
            var log = _calLog!;
            string leds = log.LedWavelengths.Length == 0 ? "" : $", wavelengths from {(log.WavelengthSource.Contains('\\') ? "WvlCal.txt" : log.WavelengthSource)}";
            string skipped = log.SkippedRows > 0 ? $" ({log.SkippedRows} cancelled or incomplete left out)" : "";
            fileText.Text = $"{System.IO.Path.GetFileName(log.FilePath)}: {log.RowCount} records{skipped}{leds}";

            ComboBoxItem Item(CalibrationLog.Parameter? p, string text) => new() { Content = text, Tag = p };
            xBox.Items.Clear(); yBox.Items.Clear(); y2Box.Items.Clear();
            foreach (var p in log.Parameters.Where(p => p.IsSingle)) xBox.Items.Add(Item(p, log.AxisLabel(p)));
            xBox.Items.Add(Item(null, RecordAxis));
            y2Box.Items.Add(Item(null, "(none)"));
            foreach (var p in log.Parameters)
            {
                yBox.Items.Add(Item(p, p.Display));
                y2Box.Items.Add(Item(p, p.Display));
            }

            static int IndexOf(ComboBox box, string key, int fallback)
            {
                for (int i = 0; i < box.Items.Count; i++)
                    if ((box.Items[i] as ComboBoxItem)?.Tag is CalibrationLog.Parameter p && p.Key == key) return i;
                return fallback;
            }
            xBox.SelectedIndex = _calX == RecordAxis ? xBox.Items.Count - 1 : IndexOf(xBox, _calX, 0);
            yBox.SelectedIndex = IndexOf(yBox, _calY, 0);
            y2Box.SelectedIndex = IndexOf(y2Box, _calY2, 0);
            FillChannels();
        }

        yBox.SelectionChanged += (_, _) => FillChannels();
        y2Box.SelectionChanged += (_, _) => FillChannels();
        openButton.Click += (_, _) =>
        {
            if (TryPickCalibrationLog(out string? error)) FillFromLog();
            else if (error != null) fileText.Text = error;
        };
        FillFromLog();

        var dialog = new ContentDialog
        {
            Title = "Calibration log",
            PrimaryButtonText = "Add to plot",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 10, MinWidth = 440,
                    Children = { fileText, openButton, xBox, yBox, y2Box, channelsPanel, diffBox },
                },
            },
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || Param(yBox) is not { } yParam) return;

        var xParam = Param(xBox);
        var y2Param = Param(y2Box);
        _calX = xParam?.Key ?? RecordAxis;
        _calY = yParam.Key;
        _calY2 = y2Param?.Key ?? "";
        _calDiff = diffBox.IsChecked == true;
        AddCalibrationLogCurves(_calLog!, xParam, yParam, y2Param, ChannelSource(), _calDiff);
    }

    /// <summary>Asks for a log and reads it; false when cancelled (<paramref name="error"/> null) or unreadable.</summary>
    private static bool TryPickCalibrationLog(out string? error)
    {
        error = null;
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open Calibration Log (STcal_auto.txt)", ".txt");
        if (picked is not { Length: > 0 }) return false;
        Services.LastFolder.Note(picked[0]);
        try
        {
            _calLog = CalibrationLog.Open(picked[0]);
            return true;
        }
        catch (Exception ex)
        {
            error = $"{System.IO.Path.GetFileName(picked[0])} could not be read: {ex.Message}";
            return false;
        }
    }

    /// <summary>Adds the curves: the parameter on the left axis (one per selected channel), and the optional
    /// second-axis parameter dashed on the right axis in the same colors.</summary>
    private void AddCalibrationLogCurves(CalibrationLog log, CalibrationLog.Parameter? xParam, CalibrationLog.Parameter yParam,
        CalibrationLog.Parameter? y2Param, CalibrationLog.Parameter? channelSource, bool difference)
    {
        double[] x = XColumn(log, xParam?.Key ?? RecordAxis);
        bool overTime = IsTimeLike(xParam?.Key ?? RecordAxis);
        bool wasEmpty = SeriesList.Count == 0;
        var added = new List<(PlotSeries Series, int[] Records)>();

        void AddParameter(CalibrationLog.Parameter p, bool secondary)
        {
            // Selected channels when this parameter has the same kind of channels as the list; all of them otherwise.
            IEnumerable<int> channels = p.IsSingle ? new[] { 0 }
                : channelSource != null && channelSource.Kind == p.Kind
                    ? _calChannels.Where(c => c < p.ChannelColumns.Count).OrderBy(c => c)
                    : Enumerable.Range(0, p.ChannelColumns.Count);
            string label = (difference ? "Δ " : "") + p.Label;
            foreach (int ch in channels)
            {
                var y = log.Column(p, ch);
                if (difference)
                {
                    double first = y.FirstOrDefault(double.IsFinite);
                    y = y.Select(v => v - first).ToArray();
                }
                var keep = Enumerable.Range(0, Math.Min(x.Length, y.Length)).Where(i => double.IsFinite(x[i]) && double.IsFinite(y[i])).ToArray();
                if (keep.Length < 2) continue;
                string channel = log.ChannelLabel(p, ch);
                added.Add((new PlotSeries
                {
                    X = keep.Select(i => x[i]).ToArray(),
                    Y = keep.Select(i => y[i]).ToArray(),
                    Name = PlotStudioState.UniqueName(channel.Length > 0 ? $"{label} {channel}" : label),
                    Color = p.IsSingle ? LedPalette[secondary ? 5 : 1] : LedPalette[ch % LedPalette.Length],
                    Thickness = overTime ? 1.6 : 1,
                    LineStyle = secondary ? PlotLineStyle.Dash : PlotLineStyle.Solid,
                    IsDashed = secondary,
                    IsScatter = !overTime,
                    MarkerSize = 4,
                    YAxisId = secondary ? "Secondary" : "Primary",
                    YAxisLabel = label,
                }, keep));
            }
        }

        AddParameter(yParam, secondary: false);
        if (y2Param != null) AddParameter(y2Param, secondary: true);
        if (added.Count == 0) return;

        PlotStudioState.PushUndo("add calibration log curves");
        foreach (var (s, records) in added)
        {
            var model = StudioSeriesModel.From(s);
            model.Calibration = new CalibrationCurve { Log = log, Records = records };
            SeriesList.Add(model);
        }
        if (wasEmpty || SeriesList.Any(m => m.Calibration != null && !added.Any(a => ReferenceEquals(a.Series, m.Series))))
            ApplyCalibrationX(_calX);   // every calibration-log curve shares one X axis
        RebuildPanel();
        RebuildPlot();
    }

    // ---- X-axis switch and record selection ----------------------------------------------------------------

    // Selected records per log (rows of that log); they stay selected when the X axis changes.
    private static readonly Dictionary<CalibrationLog, HashSet<int>> _calSelection = new();
    private bool _syncingCalX;

    private static bool IsTimeLike(string key) => key is "Time" or RecordAxis;

    /// <summary>A log column by key ("Record #" = 1, 2, 3, ...); NaN where the log has no such column.</summary>
    private static double[] XColumn(CalibrationLog log, string key)
    {
        if (key == RecordAxis) return Enumerable.Range(1, log.RowCount).Select(i => (double)i).ToArray();
        var p = log.Parameters.FirstOrDefault(q => q.IsSingle && q.Key == key);
        return p != null ? log.Column(p, 0) : Enumerable.Repeat(double.NaN, log.RowCount).ToArray();
    }

    /// <summary>Re-plots every calibration-log curve against the log column <paramref name="key"/>.</summary>
    private void ApplyCalibrationX(string key)
    {
        _calX = key;
        CalibrationLog? first = null;
        foreach (var m in SeriesList.Where(m => m.Calibration != null))
        {
            var c = m.Calibration!;
            first ??= c.Log;
            var col = XColumn(c.Log, key);
            m.Series.X = c.Records.Select(r => r < col.Length ? col[r] : double.NaN).ToArray();
            m.Series.IsScatter = !IsTimeLike(key);   // a temperature is not monotonic in time: points, not lines
            m.Trendlines.Clear();   // trendlines were fit against the old X
        }
        if (first == null) return;
        var xp = first.Parameters.FirstOrDefault(q => q.IsSingle && q.Key == key);
        PlotStudioState.XTitle = xp != null ? first.AxisLabel(xp) : RecordAxis;
    }

    /// <summary>Shows the X-axis switch and the selection summary while calibration-log curves are present.</summary>
    private void RefreshCalibrationPanel()
    {
        var logs = SeriesList.Where(m => m.Calibration != null).Select(m => m.Calibration!.Log).Distinct().ToList();
        bool any = logs.Count > 0;
        CalPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        StudioPlot.RangeSelectEnabled = any;
        foreach (var gone in _calSelection.Keys.Where(l => !logs.Contains(l)).ToList()) _calSelection.Remove(gone);
        if (!any) return;

        _syncingCalX = true;
        try
        {
            var log = logs[0];
            var keys = log.Parameters.Where(p => p.IsSingle).Select(p => (p.Key, Label: log.AxisLabel(p)))
                .Append((Key: RecordAxis, Label: RecordAxis)).ToList();
            bool same = CalXBox.Items.Count == keys.Count
                && keys.Select((k, i) => (CalXBox.Items[i] as ComboBoxItem)?.Tag as string == k.Key).All(b => b);
            if (!same)
            {
                CalXBox.Items.Clear();
                foreach (var (k, label) in keys) CalXBox.Items.Add(new ComboBoxItem { Content = label, Tag = k });
            }
            CalXBox.SelectedIndex = Math.Max(0, keys.FindIndex(k => k.Key == _calX));
        }
        finally
        {
            _syncingCalX = false;
        }

        RefreshCalibrationSelectionText();
    }

    private void CalXBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCalX || (CalXBox.SelectedItem as ComboBoxItem)?.Tag is not string key || key == _calX) return;
        ApplyCalibrationX(key);
        // The new X title resets the zoom in the redraw below; only a manual X scale (Axis Options) must be released.
        if (StudioPlot.UserXScaleActive) StudioPlot.ZoomExtents();
        RebuildPanel();
        RebuildPlot();
    }

    /// <summary>Shift+drag on the plot: the records of the visible calibration-log curves inside that X range become
    /// the selection (replacing the previous one).</summary>
    private void OnStudioRangeSelected(object? sender, (double X0, double X1) range)
    {
        var hits = new Dictionary<CalibrationLog, HashSet<int>>();
        foreach (var m in SeriesList.Where(m => m.Visible && m.Calibration != null))
        {
            var c = m.Calibration!;
            for (int i = 0; i < m.Series.X.Length && i < c.Records.Length; i++)
            {
                double x = m.Series.X[i];
                if (x < range.X0 || x > range.X1) continue;
                if (!hits.TryGetValue(c.Log, out var set)) hits[c.Log] = set = new HashSet<int>();
                set.Add(c.Records[i]);
            }
        }
        if (hits.Count == 0) return;
        _calSelection.Clear();
        foreach (var (log, set) in hits) _calSelection[log] = set;
        RefreshCalibrationSelectionText();
        RebuildPlot();
    }

    private void CalClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _calSelection.Clear();
        RefreshCalibrationSelectionText();
        RebuildPlot();
    }

    /// <summary>The selected records' range of every single-value column (time, temperatures, alignment, Fit Diff).</summary>
    private void RefreshCalibrationSelectionText()
    {
        CalClearButton.Visibility = _calSelection.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_calSelection.Count == 0)
        {
            CalSelectionText.Text = "Shift+drag across the plot to select records, then switch the X axis to see when (or at what temperature) they occurred.";
            CalSelectionText.Opacity = 0.65;
            return;
        }

        var sb = new System.Text.StringBuilder();
        foreach (var (log, set) in _calSelection)
        {
            var rows = set.OrderBy(r => r).ToArray();
            sb.Append(rows.Length).Append(rows.Length == 1 ? " record selected" : " records selected");
            if (_calSelection.Count > 1) sb.Append(" in ").Append(System.IO.Path.GetFileName(log.FilePath));
            sb.Append(" (#").Append(rows[0] + 1).Append(rows.Length > 1 ? $"–{rows[^1] + 1}" : "").AppendLine(")");
            foreach (var p in log.Parameters.Where(p => p.IsSingle))
            {
                var col = log.Column(p, 0);
                var v = rows.Where(r => r < col.Length).Select(r => col[r]).Where(double.IsFinite).ToArray();
                if (v.Length == 0) continue;
                double lo = v.Min(), hi = v.Max();
                sb.Append(log.AxisLabel(p)).Append(": ").Append(Fmt(lo));
                if (hi > lo) sb.Append(" – ").Append(Fmt(hi));
                sb.AppendLine();
            }
        }
        CalSelectionText.Text = sb.ToString().TrimEnd();
        CalSelectionText.Opacity = 1;

        static string Fmt(double v) => Math.Abs(v) >= 100 ? v.ToString("0.##") : v.ToString("0.####");
    }

    /// <summary>Highlights the selected records on every visible calibration-log curve (legend-hidden markers).</summary>
    private void AppendCalibrationSelection(List<PlotSeries> list)
    {
        if (_calSelection.Count == 0) return;
        foreach (var m in SeriesList.Where(m => m.Visible && m.Calibration != null))
        {
            if (!_calSelection.TryGetValue(m.Calibration!.Log, out var set)) continue;
            var idx = Enumerable.Range(0, Math.Min(m.Series.X.Length, m.Calibration.Records.Length))
                .Where(i => set.Contains(m.Calibration.Records[i]) && double.IsFinite(m.Series.X[i]) && double.IsFinite(m.Series.Y[i]))
                .ToArray();
            if (idx.Length == 0) continue;
            list.Add(new PlotSeries
            {
                X = idx.Select(i => m.Series.X[i]).ToArray(),
                Y = idx.Select(i => m.Series.Y[i]).ToArray(),
                Name = "/" + m.Series.Name + " (selected)",
                Color = Color.FromArgb(255, 250, 204, 21),   // bright yellow markers on top of the curve
                IsScatter = true,
                MarkerSize = 7,
                YAxisId = m.Series.YAxisId,
                YAxisLabel = m.Series.YAxisLabel,
            });
        }
    }
}
