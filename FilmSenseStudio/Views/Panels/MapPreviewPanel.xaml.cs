using System;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The "Map Preview" dashboard panel: a compact wafer map mirroring the big Map tab (same
/// quantity/selection state via the shared <see cref="MapViewModel"/>), so points can be picked
/// quickly while watching the spectral plots. When the map is really a 1-D line scan (collinear
/// points), the preview renders position vs. value instead of the degenerate contour.
/// </summary>
public sealed partial class MapPreviewPanel : UserControl
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly MapViewModel _mapVm = AppServices.Map;
    private readonly DispatcherQueue _dispatcher;

    public MapPreviewPanel()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _session.MapChanged += (_, _) => RunOnUi(OnMapChanged);
        _session.MapSelectionChanged += (_, _) => RunOnUi(() =>
        {
            PreviewMap.SetSelection(_session.SelectedMapPoints);
            if (PreviewLine.Visibility == Visibility.Visible) RefreshPreview();
        });
        // Single redraw path via the shared map view model (see GraphsPanel note).
        _mapVm.DisplayChanged += (_, _) => RunOnUi(RefreshPreview);
        _mapVm.MarkerOptionsChanged += (_, _) => RunOnUi(() =>
        {
            PreviewMap.SetMarkerOptions(_mapVm.ShowPoints, _mapVm.MarkerSize);
            if (PreviewLine.Visibility == Visibility.Visible) RefreshPreview();
        });
        _mapVm.ShowStatisticsChanged += (_, _) => RunOnUi(() => PreviewMap.ShowStatistics = _mapVm.ShowStatistics);
        PreviewMap.SelectionRequested += (_, sel) => { if (!RefusedWhileBusy(PreviewMap)) _mapVm.ApplySelection(sel); };
        PreviewMap.PointDeleteRequested += (_, idx) => { if (!RefusedWhileBusy(PreviewMap)) _session.DeleteMapPoint(idx); };
        PreviewMap.ShowStatisticsChanged += (_, show) => _mapVm.SetShowStatistics(show);

        // Line-scan interaction: plain click = nearest point, Ctrl+click = toggle in the
        // multi-select set, Shift+drag = select a range (same as the big Map tab).
        PreviewLine.PlotPointerPressed += PreviewLine_PlotPointerPressed;
        PreviewLine.PointSelected += PreviewLine_PointSelected;
        PreviewLine.RangeSelected += PreviewLine_RangeSelected;

        Loaded += (_, _) => OnMapChanged();
    }

    private void OnMapChanged()
    {
        var map = _session.CurrentMap;
        bool hasMap = map != null;
        bool lineScan = hasMap && map.IsLineScan;
        PreviewMap.Visibility = hasMap && !lineScan ? Visibility.Visible : Visibility.Collapsed;
        PreviewLine.Visibility = lineScan ? Visibility.Visible : Visibility.Collapsed;
        PlaceholderText.Visibility = hasMap ? Visibility.Collapsed : Visibility.Visible;
        if (hasMap) RefreshPreview();
    }

    private void RefreshPreview()
    {
        var map = _session.CurrentMap;
        if (map == null) return;

        if (map.IsLineScan)
        {
            PreviewMap.Visibility = Visibility.Collapsed;
            PreviewLine.Visibility = Visibility.Visible;
            RefreshLinePreview(map);
            return;
        }

        PreviewMap.Visibility = Visibility.Visible;
        PreviewLine.Visibility = Visibility.Collapsed;
        var (values, surface) = _mapVm.GetDisplayData();
        PreviewMap.ShowMarkers = _mapVm.ShowPoints;
        PreviewMap.MarkerSize = _mapVm.MarkerSize;
        PreviewMap.ShowStatistics = _mapVm.ShowStatistics;
        // The compact plot hides its title; it only heads the copied statistics.
        PreviewMap.SetData(map, values, _mapVm.Title, surface);
        PreviewMap.SetSelection(_session.SelectedMapPoints);
    }

    private void RefreshLinePreview(MapData map)
    {
        var (values, _) = _mapVm.GetDisplayData();
        var pos = map.LinePositions;
        int n = Math.Min(pos.Length, values.Length);
        if (n == 0) return;

        var order = Enumerable.Range(0, n).OrderBy(i => pos[i]).ToArray();
        var xs = new double[n];
        var ys = new double[n];
        for (int k = 0; k < n; k++) { xs[k] = pos[order[k]]; ys[k] = values[order[k]]; }

        var series = new System.Collections.Generic.List<Controls.PlotSeries>
        {
            new() { X = xs, Y = ys, Color = Microsoft.UI.Colors.DeepSkyBlue, Thickness = 1.5 },
            new()
            {
                X = xs, Y = ys,
                IsScatter = true,
                MarkerSize = Math.Max(3, _mapVm.MarkerSize),
                Color = Microsoft.UI.Colors.DeepSkyBlue,
            },
        };

        var sel = _session.SelectedMapPoints.Where(i => i >= 0 && i < n).ToArray();
        if (sel.Length > 0)
        {
            series.Add(new Controls.PlotSeries
            {
                X = sel.Select(i => pos[i]).ToArray(),
                Y = sel.Select(i => values[i]).ToArray(),
                IsScatter = true,
                MarkerSize = Math.Max(7, _mapVm.MarkerSize + 4),
                Color = Microsoft.UI.Colors.Orange,
            });
        }

        PreviewLine.SetSeriesAndRedraw(series, map.LineAxisTitle, _mapVm.Title);
    }

    private int NearestLineIndex(double x)
    {
        var map = _session.CurrentMap;
        if (map is not { IsLineScan: true } || map.LinePositions.Length == 0) return -1;
        var pos = map.LinePositions;
        int best = 0;
        double bd = double.MaxValue;
        for (int i = 0; i < pos.Length; i++)
        {
            double d = Math.Abs(pos[i] - x);
            if (d < bd) { bd = d; best = i; }
        }

        return best;
    }

    private void PreviewLine_PlotPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var mods = e.KeyModifiers;
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Control) ||
            mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
            return;

        var p = e.GetCurrentPoint(PreviewLine).Position;
        if (!PreviewLine.TryGetDataAtControlPoint(p, out double dataX, out _)) return;
        int best = NearestLineIndex(dataX);
        if (best >= 0 && !RefusedWhileBusy(PreviewLine)) _mapVm.ApplySelection(new[] { best });
    }

    private void PreviewLine_PointSelected(object sender, (double DataX, bool AddToSelection) e)
    {
        int best = NearestLineIndex(e.DataX);
        if (best < 0 || RefusedWhileBusy(PreviewLine)) return;
        var sel = _session.SelectedMapPoints.ToList();
        if (sel.Contains(best))
        {
            if (sel.Count > 1) sel.Remove(best);
        }
        else
        {
            sel.Add(best);
        }

        _mapVm.ApplySelection(sel);
    }

    private void PreviewLine_RangeSelected(object sender, (double X0, double X1) r)
    {
        var map = _session.CurrentMap;
        if (map is not { IsLineScan: true }) return;
        double lo = Math.Min(r.X0, r.X1), hi = Math.Max(r.X0, r.X1);
        var pos = map.LinePositions;
        var sel = new System.Collections.Generic.List<int>();
        for (int i = 0; i < pos.Length; i++)
            if (pos[i] >= lo && pos[i] <= hi) sel.Add(i);
        if (sel.Count > 0 && !RefusedWhileBusy(PreviewLine)) _mapVm.ApplySelection(sel);
    }

    private Flyout? _busyNote;

    /// <summary>True, with <see cref="AnalysisSession.BusyMessage"/> in a note at <paramref name="anchor"/>, while a fit or
    /// another operation is changing the model: a point selection or deletion would change the data under it (as on the
    /// Graphs panel).</summary>
    private bool RefusedWhileBusy(FrameworkElement anchor)
    {
        if (!_session.IsBusy) return false;
        var note = _busyNote ??= new Flyout { Content = new TextBlock { Text = AnalysisSession.BusyMessage, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 } };
        if (XamlRoot != null) _dispatcher.TryEnqueue(() => { if (anchor.XamlRoot != null) note.ShowAt(anchor); });
        return true;
    }

    private void RunOnUi(System.Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}
