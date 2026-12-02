using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// Compact "parameter vs time" preview for the dashboard's bottom tile. Mirrors the Graphs · Dynamic tab's
/// series for ONE chosen parameter (Psi by default) at a SINGLE representative wavelength, off the shared
/// <see cref="AnalysisSession"/>, so it tracks whatever dynamic data is loaded / simulated / captured. While
/// the Graphs "play" replay runs it reveals the curve progressively up to the current time point; otherwise it
/// draws the whole curve. The parameter dropdown lives in the tile header (to the right of "Dynamic"); this
/// panel exposes <see cref="Parameters"/> / <see cref="SelectedParameter"/> / <see cref="ParametersChanged"/>
/// so the header can drive it. Its <see cref="GraphsViewModel"/> is created with bindShortcuts:false so it
/// never steals the primary Graphs panel's Ctrl+Y / Ctrl+P / Ctrl+D handlers.
/// </summary>
public sealed partial class DynamicPreviewPanel : UserControl
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly GraphsViewModel _gvm = new(bindShortcuts: false);
    private readonly DispatcherQueue _dispatcher;

    private List<string> _parameters = new();
    private string _param = "Psi";
    private bool _playLockedX;        // x-axis is pinned to the full timeline for the current play run
    private string _playLockedParam;  // the parameter the Y pin was computed for (re-pin on switch)

    public DynamicPreviewPanel()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        // Click-to-scrub, mirroring the main Dynamic plot: a plain click selects the nearest
        // time point, driving the spectral view, the model slice, and the cursor everywhere.
        Plot.PlotPointerPressed += Plot_PlotPointerPressed;
        Plot.ContextMenuOpening += Plot_ContextMenuOpening;

        // New data / results rebuild the parameter list; so does a time-point (cursor) change: a Real Time start or stop
        // changes which list applies (live or loaded). A time point selected (each replay frame) raises both
        // MeasuredChanged and DynamicSelectionChanged: one redraw for the two.
        var selectionRedraw = new Controls.UiThrottle(_dispatcher, RebuildAndRefresh, intervalMs: 15);
        _session.MeasuredChanged += (_, _) => selectionRedraw.Request();
        _session.DynamicResultsChanged += (_, _) => RunOnUi(RebuildAndRefresh);
        _session.DynamicSelectionChanged += (_, _) => selectionRedraw.Request();
        // A live stream redraws a few times a second, not per point (a fast run queued redraws past Stop).
        var streamRedraw = new Controls.UiThrottle(_dispatcher, RebuildAndRefresh);
        AppServices.Measurement.Dynamic.Updated += (_, _) => streamRedraw.Request();
        AppServices.Measurement.LiveFitUpdated += (_, _) => streamRedraw.Request();   // the live fit's names join the list too
        AppServices.Measurement.FastModeProgressChanged += (_, _) => RunOnUi(Refresh);   // a Fast Mode run streams nothing

        Loaded += (_, _) => RebuildAndRefresh();
    }

    /// <summary>The parameters currently offered (Psi/Delta/N/C/S/DOP + scalars + fit-result params).</summary>
    public IReadOnlyList<string> Parameters => _parameters;

    /// <summary>Raised after <see cref="Parameters"/> is rebuilt, so the header dropdown can resync.</summary>
    public event EventHandler ParametersChanged;

    /// <summary>The parameter plotted vs time. Set by the tile-header dropdown.</summary>
    public string SelectedParameter
    {
        get => _param;
        set
        {
            if (string.IsNullOrEmpty(value) || value == _param) return;
            _param = value;
            Refresh();
        }
    }

    /// <summary>Rebuilds the parameter list and re-plots — called when the tile switches TO this view so a
    /// canvas that was collapsed (no size) paints its current content immediately.</summary>
    public void RefreshNow() => RebuildAndRefresh();

    private bool HasDynamic => _session.DynamicPointCount > 1 || AppServices.Measurement.Dynamic.Count > 0;

    private void RebuildAndRefresh()
    {
        // The tile shows another view: nothing to draw (RefreshNow repaints when it switches back to this one).
        if (Visibility != Visibility.Visible) return;
        RebuildParamList();
        Refresh();
    }

    /// <summary>Offered parameters: the ellipsometric channels present, hardware scalars, and per-point
    /// fit-result params — mirroring the main Dynamic tab, defaulting to Psi.</summary>
    private void RebuildParamList()
    {
        bool live = AppServices.Measurement.IsCapturing;
        var names = new List<string>();
        if (live)
        {
            // What the stream carries: per-LED Psi/Delta without an instrument model; with one, its fit parameters
            // instead. Plus the hardware values (alignment, intensity, temperature).
            var streamed = AppServices.Measurement.Dynamic.GetNames();
            if (GraphsViewModel.StreamHasLedChannels(streamed)) names.AddRange(new[] { "Psi", "Delta" });
            foreach (var nm in streamed)
                if (!GraphsViewModel.IsLiveLedChannel(nm) && nm is not ("n" or "Time") && !names.Contains(nm)) names.Add(nm);
        }
        else if (_session.CurrentDynamic != null) names.AddRange(new[] { "Psi", "Delta", "N", "C", "S", "DOP" });

        var dyn = live ? null : _session.CurrentDynamic;   // while a run records, a loaded series' scalars aren't its own
        if (dyn?.DynamicScalars != null)
            foreach (var k in dyn.DynamicScalars.Keys) if (!names.Contains(k)) names.Add(k);

        var res = live ? AppServices.Measurement.LiveFitResults : _session.DynamicFitResults;
        if (res?.Names != null)
            foreach (var n in res.Names) if (!names.Contains(n)) names.Add(n);

        if (names.Count > 0 && !names.Contains(_param))
            _param = names.Contains("Psi") ? "Psi" : names[0];

        bool changed = names.Count != _parameters.Count || !names.SequenceEqual(_parameters);
        _parameters = names;
        if (changed) ParametersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Refresh()
    {
        bool live = AppServices.Measurement.IsCapturing;
        // Stop is fetching the run and its series isn't in yet (once it is, it shows even before the flag clears).
        bool loading = !live && AppServices.Measurement.IsLoadingRun && _session.DynamicPointCount <= 1;
        bool has = HasDynamic && !loading;
        Placeholder.Text = loading ? "Loading the run…"
            : !live ? "No dynamic data"
            : AppServices.Measurement.IsFastModeRun
                ? (AppServices.Measurement.FastModeProgress is { } p ? $"Fast Mode: {p}\nThe points come in when the run stops."
                    : "Fast Mode: the points come in when the run stops.")
            : "Waiting for the first point…";
        Placeholder.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        Plot.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;

        // Progressive reveal only while replaying loaded/simulated data.
        int? upto = (_session.IsDynamicPlaying && !live) ? _session.SelectedDynamicIndex : (int?)null;
        // The compact preview shows a SINGLE representative wavelength (the middle of the grid), not the
        // full all-λ overlay — per-wavelength params get one curve; wavelength-free params ignore it.
        var grid = _gvm.DynamicWavelengthGrid();
        var one = grid.Count > 0 ? new[] { grid[grid.Count / 2] } : null;
        var results = live ? AppServices.Measurement.LiveFitResults : _session.DynamicFitResults;   // the run's own live fits
        var (series, xTitle, dataTitle) = _gvm.BuildDynamicSeriesFor(_param, one, results, upto);

        // Cursor line at the selected time point (loaded/simulated series only; live streams to the right edge).
        Plot.XReferenceLines.Clear();
        if (!live && _session.CurrentDynamic?.DynamicTimes is { Length: > 1 } times)
        {
            int i = _session.SelectedDynamicIndex;
            if (i >= 0 && i < times.Length)
                Plot.XReferenceLines.Add((times[i], $"t = {times[i]:0.##} s", null));
        }

        Plot.SetSeriesAndRedraw(series, xTitle, dataTitle);

        // While replaying, pin BOTH axes to the WHOLE dataset — full time on X, full value range on Y — so
        // the curve sweeps across a stable frame instead of the axes rescaling to the revealed portion each
        // step. Set once per play run (the ranges persist across SetSeriesAndRedraw). Released on stop.
        bool playing = _session.IsDynamicPlaying && !live;
        if (playing)
        {
            // Re-pin when the parameter changes mid-play: each parameter spans a very different
            // value range (thickness in nm vs Delta in degrees), so the frozen Y frame must be
            // recomputed for the newly selected one.
            if ((!_playLockedX || _playLockedParam != _param)
                && _session.CurrentDynamic?.DynamicTimes is { Length: > 1 } t
                && t[t.Length - 1] > t[0])
            {
                // Full Y extent over the ENTIRE (untruncated) series for this param + wavelength.
                var (fullSeries, _, _) = _gvm.BuildDynamicSeriesFor(_param, one, _session.DynamicFitResults, null);
                if (TryFullYRange(fullSeries, out double yMin, out double yMax))
                {
                    Plot.PrimaryYAxisMinOverride = yMin;
                    Plot.PrimaryYAxisMaxOverride = yMax;
                }
                else
                {
                    // No finite values for this parameter: release rather than keep the
                    // previous parameter's (wrong-scale) pin.
                    Plot.PrimaryYAxisMinOverride = double.NaN;
                    Plot.PrimaryYAxisMaxOverride = double.NaN;
                }

                Plot.SetVisibleXRange(t[0], t[t.Length - 1]);   // redraws with X pinned + the Y override applied
                _playLockedX = true;
                _playLockedParam = _param;
            }
        }
        else if (_playLockedX)
        {
            Plot.PrimaryYAxisMinOverride = double.NaN;
            Plot.PrimaryYAxisMaxOverride = double.NaN;
            Plot.ZoomExtents();   // redraws with both axes released to auto-scale
            _playLockedX = false;
        }
    }

    /// <summary>Min/max over every finite Y in the series, padded ~5% so the curve isn't flush to the edges.</summary>
    private static bool TryFullYRange(System.Collections.Generic.IReadOnlyList<Controls.PlotSeries> series,
        out double min, out double max)
    {
        min = double.PositiveInfinity;
        max = double.NegativeInfinity;
        foreach (var s in series)
        {
            if (s?.Y == null) continue;
            foreach (var v in s.Y)
                if (!double.IsNaN(v) && !double.IsInfinity(v))
                {
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
        }

        if (!double.IsFinite(min) || !double.IsFinite(max) || max < min) { min = max = 0; return false; }
        if (max == min) { min -= 0.5; max += 0.5; }        // flat series: give the axis some height
        double pad = (max - min) * 0.05;
        min -= pad;
        max += pad;
        return true;
    }

    /// <summary>Plain click on the preview = select the nearest time point (same rules as the main
    /// Dynamic plot: no scrubbing while live-capturing; modifier clicks and multi-sample selections
    /// are the main plot's gestures and are left alone here).</summary>
    private void Plot_PlotPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (AppServices.Measurement.IsCapturing) return;
        var mods = e.KeyModifiers;
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Control) ||
            mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
            return;
        // Sticky MSA: a plain click must not silently drop a multi-sample selection.
        if (_session.IsMultiSample && _session.CurrentDynamic != null) return;

        var times = _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 }) return;
        var pos = e.GetCurrentPoint(Plot).Position;
        if (!Plot.TryGetDataAtControlPoint(pos, out double dataX, out _) || RefusedWhileBusy()) return;

        int best = 0;
        double bd = double.MaxValue;
        for (int i = 0; i < times.Length; i++)
        {
            double d = Math.Abs(times[i] - dataX);
            if (d < bd) { bd = d; best = i; }
        }

        _session.SetSelectedDynamicPoint(best);   // fires the selection events → all views update
    }

    private Flyout? _busyNote;

    /// <summary>True, with <see cref="AnalysisSession.BusyMessage"/> in a note on the plot, while a fit or another operation
    /// is changing the model: a point selection or deletion would change the data under it (as on the Graphs panel).</summary>
    private bool RefusedWhileBusy()
    {
        if (!_session.IsBusy) return false;
        var note = _busyNote ??= new Flyout { Content = new TextBlock { Text = AnalysisSession.BusyMessage, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 } };
        if (XamlRoot != null) _dispatcher.TryEnqueue(() => { if (Plot.XamlRoot != null) note.ShowAt(Plot); });
        return true;
    }

    /// <summary>Right-click: select or delete the time point nearest the click, as on the main Dynamic plot
    /// (not while capturing or with a multi-sample selection, which belong to the main plot).</summary>
    private void Plot_ContextMenuOpening(object sender, Controls.PlotContextMenuEventArgs e)
    {
        if (AppServices.Measurement.IsCapturing || !double.IsFinite(e.DataX)) return;
        if (_session.IsMultiSample && _session.CurrentDynamic != null) return;
        var times = _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 }) return;

        int best = 0;
        double bd = double.MaxValue;
        for (int i = 0; i < times.Length; i++)
        {
            double d = Math.Abs(times[i] - e.DataX);
            if (d < bd) { bd = d; best = i; }
        }

        string what = $"point at t = {times[best]:0.##} s";
        var select = new MenuFlyoutItem { Text = $"Select {what}" };
        select.Click += (_, _) => { if (!RefusedWhileBusy()) _session.SetSelectedDynamicPoint(best); };
        var delete = new MenuFlyoutItem
        {
            Text = $"Delete {what}",
            Icon = new FontIcon { Glyph = "" },
            IsEnabled = times.Length > 2,   // a series keeps at least two points
        };
        delete.Click += (_, _) => { if (!RefusedWhileBusy()) _session.DeleteDynamicPoint(best, new[] { _session.SelectedDynamicIndex }); };

        e.Menu.Items.Insert(0, select);
        e.Menu.Items.Insert(1, delete);
        e.Menu.Items.Insert(2, new MenuFlyoutSeparator());
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}
