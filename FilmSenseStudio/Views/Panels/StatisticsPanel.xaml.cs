using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// Live "Statistics" dashboard panel shown in place of the Map Preview while a dynamic scan records.
/// Mirrors the Graphs · Dynamic tab's concepts: a PARAMETER selector (Psi/Delta/N/C/S/DOP + hardware
/// scalars + the model parameters being fit), a separate WAVELENGTH selector (for per-wavelength
/// channels), and a statistic selector. Running stats are computed from the live <see cref="DynamicSeries"/>
/// snapshot (N/C/S derived from Psi/Delta), and model-parameter stats from the live per-point fit results.
/// </summary>
public sealed partial class StatisticsPanel : UserControl
{
    private readonly DynamicSeries _series = AppServices.Measurement.Dynamic;
    private readonly DispatcherQueue _dispatcher;

    private static readonly string[] StatNames = { "Last", "Mean", "Std Dev", "Min", "Max" };

    // Per-wavelength channels offered (derived from the streamed Psi/Delta/P). N/C/S are NOT streamed
    // directly; they are computed from Psi/Delta exactly like the analysis loader.
    private static readonly string[] AllChannels = { "Psi", "Delta", "N", "C", "S", "DOP" };
    private static readonly HashSet<string> ScalarAllow =
        new(StringComparer.OrdinalIgnoreCase) { "AlignX", "AlignY", "AveInt", "AvgInt", "Temp" };
    private static readonly HashSet<string> HiddenNames =
        new(StringComparer.OrdinalIgnoreCase) { "n", "k", "Time", "Intensity" };

    // Rebuilt each refresh from the live snapshot.
    private Dictionary<string, double[]> _snap = new();
    private readonly List<string> _ledOrder = new();                 // LED labels in stream order
    private readonly Dictionary<string, string> _rawByLedCh = new(); // "{led}|{CH}" -> raw stream name
    private double[] _wavelengths = Array.Empty<double>();           // nm, parallel to _ledOrder
    private List<string> _channels = new();                          // channels present (subset of AllChannels)
    private List<string> _scalars = new();
    private List<string> _modelParams = new();

    private string _selectedParameter;
    private int _selectedWavelengthIndex;
    private bool _suppress;

    // Selector layout: the row of three dropdowns stacks vertically below this width so the Parameter box
    // and its header are never clipped. ~Parameter(120) + Wavelength(92) + Statistic(104) + 2x spacing.
    private const double SelectorsHorizontalMinWidth = 328;
    private const double StatisticWidthPx = 104;   // matches the StatisticBox width in the horizontal row
    private bool _selectorsVertical;
    private bool _selectorsLaidOut;

    public StatisticsPanel()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _rebuildThrottle = new Controls.UiThrottle(_dispatcher, Rebuild);

        foreach (var s in StatNames) StatisticBox.Items.Add(s);
        StatisticBox.SelectedIndex = 0; // Last

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// Reflows the three selectors between one horizontal row (wide) and a vertical stack (narrow), driven
    /// by the panel's OWN width, so on a small panel each box is full width and the Parameter box/header are
    /// never clipped. Window-width adaptive triggers can't be used: this tile is narrow even in a wide window.
    /// </summary>
    private void SelectorsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        if (w <= 0) return;
        bool vertical = w < SelectorsHorizontalMinWidth;
        if (_selectorsLaidOut && vertical == _selectorsVertical) return;
        _selectorsVertical = vertical;
        _selectorsLaidOut = true;
        ApplySelectorLayout(vertical);
    }

    private void ApplySelectorLayout(bool vertical)
    {
        SelectorsGrid.ColumnDefinitions.Clear();
        SelectorsGrid.RowDefinitions.Clear();

        if (vertical)
        {
            // One full-width column, three stacked rows.
            SelectorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 3; i++)
                SelectorsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            SelectorsGrid.ColumnSpacing = 0;
            SelectorsGrid.RowSpacing = 8;

            Place(ParameterBox, row: 0, col: 0);
            Place(WavelengthBox, row: 1, col: 0);
            Place(StatisticBox, row: 2, col: 0);
            ParameterBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            WavelengthBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            StatisticBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            StatisticBox.Width = double.NaN;   // drop the fixed width so it fills the row
        }
        else
        {
            // One row, three columns: Parameter stretches, the other two keep their natural size.
            SelectorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            SelectorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SelectorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SelectorsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            SelectorsGrid.ColumnSpacing = 8;
            SelectorsGrid.RowSpacing = 0;

            Place(ParameterBox, row: 0, col: 0);
            Place(WavelengthBox, row: 0, col: 1);
            Place(StatisticBox, row: 0, col: 2);
            ParameterBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            WavelengthBox.HorizontalAlignment = HorizontalAlignment.Left;
            StatisticBox.HorizontalAlignment = HorizontalAlignment.Left;
            StatisticBox.Width = StatisticWidthPx;
        }

        static void Place(FrameworkElement el, int row, int col)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _series.Updated += OnSeriesUpdated;
        AppServices.Measurement.LiveFitUpdated += OnSeriesUpdated;
        Rebuild();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _series.Updated -= OnSeriesUpdated;
        AppServices.Measurement.LiveFitUpdated -= OnSeriesUpdated;
    }

    // Fires on the producer/instrument thread, per point: rebuild a few times a second (each rebuild reads the whole series;
    // one per point queued up past Stop on a fast run, even with this panel hidden).
    private void OnSeriesUpdated(object sender, EventArgs e) => _rebuildThrottle.Request();

    private readonly Controls.UiThrottle _rebuildThrottle;

    /// <summary>Rebuilds the snapshot-derived lookups, the parameter + wavelength dropdowns, and the values.</summary>
    private void Rebuild()
    {
        var snapshot = _series.GetSnapshot();
        _snap = snapshot.Values ?? new Dictionary<string, double[]>();

        // Classify streamed names into per-wavelength channels (by LED) and scalars.
        _ledOrder.Clear();
        _rawByLedCh.Clear();
        bool hasPsi = false, hasDelta = false, hasP = false;
        var scalars = new List<string>();
        foreach (var nm in _series.GetNames())
        {
            if (ScalarAllow.Contains(nm)) { if (!scalars.Contains(nm)) scalars.Add(nm); continue; }
            int sp = Math.Max(nm.LastIndexOf(' '), nm.LastIndexOf('_'));
            if (sp <= 0 || sp >= nm.Length - 1) continue;
            string led = nm.Substring(0, sp);
            string ch = nm.Substring(sp + 1);
            string chU = ch.ToUpperInvariant();
            if (chU is "PSI" or "DELTA" or "P")
            {
                if (!_ledOrder.Contains(led, StringComparer.OrdinalIgnoreCase)) _ledOrder.Add(led);
                _rawByLedCh[Key(led, chU)] = nm;
                if (chU == "PSI") hasPsi = true;
                else if (chU == "DELTA") hasDelta = true;
                else hasP = true;
            }
        }

        // Wavelengths parallel to the LED order (exact grid from the scan, else parsed from labels).
        var grid = AppServices.Measurement.Wavelengths;
        _wavelengths = new double[_ledOrder.Count];
        for (int i = 0; i < _ledOrder.Count; i++)
            _wavelengths[i] = (grid != null && i < grid.Length) ? grid[i] : ParseLabelNm(_ledOrder[i]);

        // Available channels (only what the streamed data can produce).
        _channels = new List<string>();
        foreach (var ch in AllChannels)
        {
            bool ok = ch switch
            {
                "Psi" => hasPsi,
                "Delta" => hasDelta,
                "DOP" => hasP,
                _ => hasPsi && hasDelta, // N/C/S derived from Psi+Delta
            };
            if (ok) _channels.Add(ch);
        }
        _scalars = scalars;

        var fit = AppServices.Measurement.LiveFitResults;
        _modelParams = fit?.Names?.Where(n => !HiddenNames.Contains(n)).ToList() ?? new List<string>();

        SyncParameterBox();
        SyncWavelengthBox();
        RefreshValues();
    }

    private void SyncParameterBox()
    {
        var names = new List<string>();
        names.AddRange(_channels);
        names.AddRange(_scalars);
        names.AddRange(_modelParams);

        bool same = names.Count == ParameterBox.Items.Count;
        if (same)
            for (int i = 0; i < names.Count; i++)
                if (!string.Equals((string)ParameterBox.Items[i], names[i], StringComparison.Ordinal)) { same = false; break; }

        if (!same)
        {
            _suppress = true;
            ParameterBox.Items.Clear();
            foreach (var n in names) ParameterBox.Items.Add(n);
            _suppress = false;
        }

        if (names.Count > 0)
        {
            if (_selectedParameter == null || !names.Contains(_selectedParameter)) _selectedParameter = names[0];
            int idx = names.IndexOf(_selectedParameter);
            if (idx >= 0 && ParameterBox.SelectedIndex != idx)
            {
                _suppress = true;
                ParameterBox.SelectedIndex = idx;
                _suppress = false;
            }
        }
    }

    private void SyncWavelengthBox()
    {
        var labels = _wavelengths.Select(w => $"{w:0} nm").ToList();
        bool same = labels.Count == WavelengthBox.Items.Count;
        if (same)
            for (int i = 0; i < labels.Count; i++)
                if (!string.Equals((string)WavelengthBox.Items[i], labels[i], StringComparison.Ordinal)) { same = false; break; }

        if (!same)
        {
            _suppress = true;
            WavelengthBox.Items.Clear();
            foreach (var l in labels) WavelengthBox.Items.Add(l);
            _suppress = false;
        }

        if (labels.Count > 0)
        {
            _selectedWavelengthIndex = Math.Clamp(_selectedWavelengthIndex, 0, labels.Count - 1);
            if (WavelengthBox.SelectedIndex != _selectedWavelengthIndex)
            {
                _suppress = true;
                WavelengthBox.SelectedIndex = _selectedWavelengthIndex;
                _suppress = false;
            }
        }

        // The wavelength selector is only relevant for per-wavelength channels.
        WavelengthBox.Visibility = IsChannel(_selectedParameter) && labels.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnParameterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (ParameterBox.SelectedItem is string name) _selectedParameter = name;
        WavelengthBox.Visibility = IsChannel(_selectedParameter) && WavelengthBox.Items.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshValues();
    }

    private void OnWavelengthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (WavelengthBox.SelectedIndex >= 0) _selectedWavelengthIndex = WavelengthBox.SelectedIndex;
        RefreshValues();
    }

    private void OnStatisticChanged(object sender, SelectionChangedEventArgs e) => RefreshValues();

    /// <summary>Updates the headline value + the five-stat readout for the selected (parameter, wavelength).</summary>
    private void RefreshValues()
    {
        string statName = StatisticBox.SelectedItem as string ?? "Last";
        ValueCaption.Text = statName;

        var stats = ComputeStats(_selectedParameter, SeriesFor(_selectedParameter, _selectedWavelengthIndex));
        if (stats == null)
        {
            ValueText.Text = "—";
            CountText.Text = "—";
            LastText.Text = MeanText.Text = StdDevText.Text = MinText.Text = MaxText.Text = "—";
            return;
        }

        CountText.Text = stats.Count.ToString(CultureInfo.InvariantCulture);
        LastText.Text = Fmt(stats.Last);
        MeanText.Text = Fmt(stats.Mean);
        StdDevText.Text = FmtStdDev(stats);
        MinText.Text = Fmt(stats.Min);
        MaxText.Text = Fmt(stats.Max);

        ValueText.Text = statName switch
        {
            "Mean" => Fmt(stats.Mean),
            "Std Dev" => FmtStdDev(stats),
            "Min" => Fmt(stats.Min),
            "Max" => Fmt(stats.Max),
            _ => Fmt(stats.Last),
        };
    }

    /// <summary>Per-point series for a parameter: a per-wavelength channel, a hardware scalar, or a model fit param.</summary>
    private double[] SeriesFor(string param, int wlIndex)
    {
        if (string.IsNullOrEmpty(param)) return null;
        if (IsChannel(param)) return ChannelSeries(param, wlIndex);
        if (_scalars.Contains(param)) return _snap.TryGetValue(param, out var sc) ? sc : null;

        var fit = AppServices.Measurement.LiveFitResults;
        if (fit?.Series != null && fit.Series.TryGetValue(param, out var mp)) return mp;
        return null;
    }

    private double[] ChannelSeries(string channel, int ledIndex)
    {
        if (ledIndex < 0 || ledIndex >= _ledOrder.Count) return null;
        string led = _ledOrder[ledIndex];
        double[] Get(string ch) => _rawByLedCh.TryGetValue(Key(led, ch), out var raw) && _snap.TryGetValue(raw, out var a) ? a : null;

        switch (channel.ToUpperInvariant())
        {
            case "PSI": return Get("PSI");
            case "DELTA": return Get("DELTA");
            case "DOP": return Get("P");
        }

        var psi = Get("PSI");
        var delta = Get("DELTA");
        if (psi == null || delta == null) return null;
        int n = Math.Min(psi.Length, delta.Length);
        var outp = new double[n];
        for (int i = 0; i < n; i++)
        {
            double pr = psi[i] * Math.PI / 180.0; // stream sends Psi/Delta in DEGREES
            double dr = delta[i] * Math.PI / 180.0;
            outp[i] = channel.ToUpperInvariant() switch
            {
                "N" => Math.Cos(2 * pr),
                "C" => Math.Sin(2 * pr) * Math.Cos(dr),
                "S" => Math.Sin(2 * pr) * Math.Sin(dr),
                _ => double.NaN,
            };
        }
        return outp;
    }

    private bool IsChannel(string param) =>
        param != null && _channels.Contains(param, StringComparer.OrdinalIgnoreCase);

    private static string Key(string led, string channelUpper) => $"{led}|{channelUpper}";

    /// <summary>Welford-free Last/Mean/StdDev/Min/Max over a value array (NaNs skipped).</summary>
    private static StatResult ComputeStats(string name, double[] arr)
    {
        if (arr == null || arr.Length == 0) return null;
        double last = double.NaN, min = double.MaxValue, max = double.MinValue, sum = 0;
        int n = 0;
        foreach (var v in arr)
        {
            if (double.IsNaN(v)) continue;
            last = v; sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
            n++;
        }
        if (n == 0) return null;
        double mean = sum / n, varSum = 0;
        foreach (var v in arr) { if (double.IsNaN(v)) continue; double d = v - mean; varSum += d * d; }
        double std = n > 1 ? Math.Sqrt(varSum / (n - 1)) : 0.0;
        return new StatResult(name, n, last, mean, std, min, max);
    }

    private sealed record StatResult(string Name, int Count, double Last, double Mean, double StdDev, double Min, double Max);

    private static double ParseLabelNm(string label)
    {
        if (string.IsNullOrEmpty(label)) return double.NaN;
        int end = label.Length, start = end;
        while (start > 0 && char.IsDigit(label[start - 1])) start--;
        return start < end && int.TryParse(label.Substring(start, end - start),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out int nm) ? nm : double.NaN;
    }

    private static string Fmt(double v) => double.IsNaN(v) ? "—" : v.ToString("G4", CultureInfo.InvariantCulture);

    private static string FmtStdDev(StatResult s) => (double.IsNaN(s.StdDev) || s.StdDev == 0.0) ? "—" : Fmt(s.StdDev);

    private async void OnCopyAll(object sender, RoutedEventArgs e)
    {
        string text = BuildCopyText();
        if (string.IsNullOrEmpty(text)) return;

        var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        dp.SetText(text);
        Clipboard.SetContent(dp);
        CopyAllIcon.Glyph = ((char)0xE73E).ToString();   // checkmark: brief Copied confirmation
        try { await System.Threading.Tasks.Task.Delay(1200); } catch { }
        CopyAllIcon.Glyph = ((char)0xE8C8).ToString();   // E8C8 copy glyph (restore)
    }

    /// <summary>TAB table: every channel×wavelength, every scalar, and every model param × Last/Mean/StdDev/Min/Max.</summary>
    private string BuildCopyText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Parameter\tLast\tMean\tStdDev\tMin\tMax");

        void Row(string label, double[] arr)
        {
            var s = ComputeStats(label, arr);
            if (s == null) return;
            sb.Append(label).Append('\t')
              .Append(Cell(s.Last)).Append('\t').Append(Cell(s.Mean)).Append('\t')
              .Append(Cell(s.StdDev)).Append('\t').Append(Cell(s.Min)).Append('\t').Append(Cell(s.Max)).Append('\n');
        }

        foreach (var ch in _channels)
            for (int i = 0; i < _wavelengths.Length; i++)
                Row($"{ch} {_wavelengths[i]:0}nm", ChannelSeries(ch, i));
        foreach (var sc in _scalars)
            Row(sc, _snap.TryGetValue(sc, out var a) ? a : null);
        var fit = AppServices.Measurement.LiveFitResults;
        if (fit?.Series != null)
            foreach (var mp in _modelParams)
                Row(mp, fit.Series.TryGetValue(mp, out var a) ? a : null);

        return sb.ToString();

        static string Cell(double v) => double.IsNaN(v) ? string.Empty : v.ToString("R", CultureInfo.InvariantCulture);
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}
