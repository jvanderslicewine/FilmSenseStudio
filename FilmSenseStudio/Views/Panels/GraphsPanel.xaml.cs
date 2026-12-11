using System;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using FilmSenseStudio.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace FilmSenseStudio.Views.Panels;

public sealed partial class GraphsPanel : UserControl
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly GraphsViewModel _vm = new();
    private readonly MapViewModel _mapVm = AppServices.Map;
    private readonly DispatcherQueue _dispatcher;
    private bool _syncingMapCombos;

    private bool _syncingDynamic;               // guards wavelength-combo / point-slider reentrancy
    private readonly System.Collections.Generic.SortedSet<int> _dynamicSelection = new(); // Ctrl+click MSA set

    /// <summary>Per-point dynamic fit results to list/plot: the live auto-fit accumulator while a scan is
    /// capturing, else the session's persisted forward/backward fit results. Null when none computed.</summary>
    private AnalysisSession.DynamicAnalysisResults? DynamicResults
        => LiveDynamic ? AppServices.Measurement.LiveFitResults : _session.DynamicFitResults;

    public GraphsPanel()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        DataContext = _vm;

        // The tabs that come and go start out of the bar: SetTabShown puts each in while its data is there.
        _tabOrder = new[] { TabSpectral, TabNk, TabDynamic, TabMap, TabMatrix, TabMueller, TabElement };
        foreach (var tab in new[] { TabDynamic, TabMap, TabMatrix, TabMueller, TabElement }) PlotSelector.Items.Remove(tab);

        Loaded += (_, _) =>
        {
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.GraphsNkTab, TabNk);
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.GraphsSpectralTab, TabSpectral);
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.GraphsNkPlot, NkPlot);
            AppServices.Tutorials.PrepareRequested += OnTutorialPrepare;
            AppServices.Tutorials.Changed += OnTutorialChanged;
            NkPlot.PlotPointerPressed += (_, _) => AppServices.Tutorials.NotifyNkPlotInteraction();
            // Ctrl+P / Ctrl+D bring the spectral tab forward from wherever the user is
            // (optical properties, map, dynamic) before switching the channel; such a press shows its own channel.
            AppShortcuts.ShowSpectralTab = () =>
            {
                _vm.SpectralTabJustShown = PlotSelector.SelectedItem != TabSpectral;
                PlotSelector.SelectedItem = TabSpectral;
            };
        };
        Unloaded += (_, _) =>
        {
            AppServices.Tutorials.PrepareRequested -= OnTutorialPrepare;
            AppServices.Tutorials.Changed -= OnTutorialChanged;
            TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.GraphsNkTab);
            TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.GraphsSpectralTab);
            TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.GraphsNkPlot);
            ClearTutorialPeakGuides();
        };

        _vm.SeriesInvalidated += RefreshPlots;
        _session.MeasuredChanged += (_, _) => RunOnUi(() => { RefreshAll(); MaybeRecomputeDynamic(); });
        _session.GeneratedChanged += (_, _) => RunOnUi(() => { RefreshPlots(); MaybeRecomputeDynamic(); });
        _session.SamplesChanged += (_, _) => RunOnUi(() => { RefreshAll(); MaybeRecomputeDynamic(); });
        _session.VisibleRangeRequested += (_, r) => RunOnUi(() => OnVisibleRangeRequested(r.MinNm, r.MaxNm));
        _session.NkComparisonsChanged += (_, _) => RunOnUi(RefreshPlots);
        _session.SystemModelChanged += (_, _) => RunOnUi(OnSystemModelChanged);
        _session.MuellerChanged += (_, e) => RunOnUi(() => OnMuellerChanged(e is not MuellerSampleShownEventArgs));
        _session.MuellerModelChanged += (_, _) => RunOnUi(RefreshPlots);   // the Spectral tab's elements draw the chosen model too
        // The Analysis window's Modeling option: the Spectral tab's Data Type goes to what the fit is now to.
        _session.ModelingChanged += (_, _) => RunOnUi(() => { _vm.FollowModeling(); RefreshAll(); });
        _session.SystemBatchChanged += (_, _) => RunOnUi(OnSystemBatchChanged);
        // A retarder or polarizer model: its tab (terms vs wavelength) follows the model and its fits.
        _session.ModelChanged += (_, _) => RunOnUi(OnElementModelChanged);
        _session.ElementChanged += (_, _) => RunOnUi(OnElementModelChanged);
        UnitSettings.Current.Changed += (_, _) => RunOnUi(RefreshPlots);

        // A live stream redraws a few times a second, not per point (a fast run queued redraws past Stop).
        var streamRedraw = new Controls.UiThrottle(_dispatcher, OnDynamicUpdated);
        AppServices.Measurement.Dynamic.Updated += (_, _) => streamRedraw.Request();
        AppServices.Measurement.LiveFitUpdated += (_, _) => streamRedraw.Request();

        // Per-point dynamic fit results (an explicit forward/backward fit, or the live auto-fit) feed
        // the results params in the data menu; a time-point selection does not refit. Only the Dynamic tab's menu:
        // showing that tab rebuilds it.
        _session.DynamicResultsChanged += (_, _) => RunOnUi(MaybeRecomputeDynamic);
        _session.DynamicSelectionChanged += (_, _) => RunOnUi(OnDynamicSelectionChanged);
        DynamicPlot.PlotPointerPressed += DynamicPlot_PlotPointerPressed;
        DynamicPlot.RangeSelected += DynamicPlot_RangeSelected;
        DynamicPlot.PointSelected += DynamicPlot_PointSelected;
        DynamicPlot.ContextMenuOpening += DynamicPlot_ContextMenuOpening;

        _session.MapChanged += (_, _) => RunOnUi(OnMapChanged);
        _session.MapSelectionChanged += (_, _) => RunOnUi(() =>
        {
            WaferMapPlot.SetSelection(_session.SelectedMapPoints);
            if (LineScanPlot.Visibility == Visibility.Visible) RefreshMapPlot();
            // Selecting several map points means the user wants to see all of them overlaid.
            if (_session.SelectedMapPoints.Count > 1 && !_vm.GraphAllSamples)
                _vm.GraphAllSamples = true;
        });
        // Single redraw path: the map view model re-raises session map/results changes as
        // DisplayChanged. Subscribing to both here would double every heatmap rebuild.
        _mapVm.DisplayChanged += (_, _) => RunOnUi(() => { SyncMapCombos(); RefreshMapPlot(); });
        _mapVm.MarkerOptionsChanged += (_, _) => RunOnUi(() =>
        {
            WaferMapPlot.SetMarkerOptions(_mapVm.ShowPoints, _mapVm.MarkerSize);
            if (LineScanPlot.Visibility == Visibility.Visible) RefreshMapPlot();
        });
        WaferMapPlot.Allow3D = true;
        WaferMapPlot.SelectionRequested += (_, sel) => { if (!RefusedWhileBusy(WaferMapPlot)) _mapVm.ApplySelection(sel); };
        WaferMapPlot.PointDeleteRequested += (_, idx) => { if (!RefusedWhileBusy(WaferMapPlot)) _session.DeleteMapPoint(idx); };
        WaferMapPlot.Show3DRequested += async (_, _) => await ShowMap3DAsync();
        // Statistics box: one shared on/off state for this map and the dashboard preview.
        _mapVm.ShowStatisticsChanged += (_, _) => RunOnUi(() => WaferMapPlot.ShowStatistics = _mapVm.ShowStatistics);
        WaferMapPlot.ShowStatisticsChanged += (_, show) => _mapVm.SetShowStatistics(show);

        // Line-scan interaction mirrors the dynamic plot: plain click = select nearest point,
        // Ctrl+click = toggle in the multi-select (MSA) set, Shift+drag = select a range.
        LineScanPlot.PlotPointerPressed += LineScanPlot_PlotPointerPressed;
        LineScanPlot.PointSelected += LineScanPlot_PointSelected;
        LineScanPlot.RangeSelected += LineScanPlot_RangeSelected;

        // The pre-existing data dropdown (Psi/Delta/N/C/S/DOP) also drives the map's measured view.
        // Difference mode (graph options) is one setting for the Spectral tab and the Mueller Matrix tab's grid, whose
        // own Difference button sets it too.
        MuellerView.DifferenceMode = _vm.DifferenceMode;
        MuellerView.DifferenceModeChanged += (_, _) => _vm.DifferenceMode = MuellerView.DifferenceMode;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GraphsViewModel.DifferenceMode))
                MuellerView.DifferenceMode = _vm.DifferenceMode;
            if (e.PropertyName == nameof(GraphsViewModel.SelectedDataParameter))
            {
                _mapVm.SetMeasuredQuantity(_vm.SelectedDataParameter);
                if (DynamicPlot.Visibility == Visibility.Visible)
                {
                    RebuildDynamicControls();
                    RefreshDynamicPlot();
                }
            }
        };

        MainPlot.SizeChanged += (_, _) => UpdateVisibleRange();
        MainPlot.VisibleRangeChanged += (_, _) => UpdateVisibleRange();
        MainPlot.RegisterPropertyChangedCallback(Controls.ScatterPlot.SeriesProperty, (_, _) => OnMainSeriesTaken());

        AddOpticalCopyMenuItem();

        // A System Model or element model the session held before this panel existed (e.g. a project opened at start-up)
        // raised its events unheard: its chips and its tab come from here.
        Loaded += (_, _) =>
        {
            RebuildSystemChips();
            OnElementModelChanged();
            RefreshAll();
        };
    }

    private void AddOpticalCopyMenuItem()
    {
        // The plot rebuilds its menu on every open, so the item is added each time.
        NkPlot.ContextMenuOpening += (_, e) =>
        {
            e.Menu.Items.Add(new MenuFlyoutSeparator());
            var custom = new MenuFlyoutItem { Text = "Copy Data (custom / measured)..." };
            custom.Click += async (_, _) => await CopyOpticalCustomAsync();
            e.Menu.Items.Add(custom);
        };
    }

    private async System.Threading.Tasks.Task CopyOpticalCustomAsync()
    {
        var dialog = new Dialogs.CopyOpticalDialog(_session.MeasuredWavelengths) { XamlRoot = XamlRoot };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || dialog.ResultWavelengthsNm is not { Length: > 0 } wls)
            return;

        string text;
        try { text = _session.BuildOpticalCopyText(wls); }
        catch (InvalidOperationException ex)   // the layer's n,k can't be computed: say why instead of copying nothing
        {
            await new ContentDialog { Title = "Copy Data", Content = ex.Message, CloseButtonText = "OK", XamlRoot = XamlRoot }.ShowAsync();
            return;
        }
        if (string.IsNullOrEmpty(text)) return;

        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage
        {
            RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
        };
        dp.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void RefreshAll()
    {
        bool multi = _session.Store.Count > 1;
        SampleChipsBar.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        SampleChips.ItemsSource = multi ? _session.Store.Samples : null;

        FileNameText.Text = _session.LastFileName ?? string.Empty;   // blank until a file is loaded

        // The MAIN graph stays on Spectral when a dynamic series loads — the vs-time view now lives in the
        // bottom Preview tile, so the two panes complement each other (spectrum here, time-series there).
        // The main Dynamic TAB is still available on demand; we just don't auto-jump to it.
        SyncDynamicTab();
        SyncMapTab();
        SyncMuellerTab();
        SyncSystemChrome();

        _vm.RefreshDataParameters();
        RefreshPlots();
        RefreshTimeSlider();
        SyncAllSamplesToggle();
    }

    /// <summary>The time-point slider (and its label) show on BOTH the Spectral and Dynamic tabs
    /// whenever a loaded (non-live) time series is present — so the user can scrub which time
    /// point's spectrum the Spectral view shows. Moving it fires MeasuredChanged → the spectral
    /// plot refreshes.</summary>
    private void RefreshTimeSlider()
    {
        if (_session.IsSystemMode)
        {
            RefreshSystemRecordSlider();
            return;
        }
        int count = _session.DynamicPointCount;
        bool hasSeries = !LiveDynamic && count > 1;
        bool onTimeTab = PlotSelector.SelectedItem == TabSpectral || PlotSelector.SelectedItem == TabDynamic;
        bool show = hasSeries && onTimeTab;

        DynamicPointSlider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DynamicPointLabel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        // Replay button: only for a SIMULATED series (real captures/files can't be "re-captured").
        bool canPlay = show && _session.IsDynamicSimulated;
        PlayCaptureButton.Visibility = canPlay ? Visibility.Visible : Visibility.Collapsed;
        if (!canPlay && PlayCaptureButton.IsChecked == true)
            PlayCaptureButton.IsChecked = false;   // stops the timer via Unchecked
        if (canPlay) SyncPlayRateMenu();            // reflect the remembered playback speed

        if (!show) return;

        _syncingDynamic = true;
        try
        {
            DynamicPointSlider.Maximum = count - 1;
            DynamicPointSlider.Value = Math.Clamp(_session.SelectedDynamicIndex, 0, count - 1);
            UpdateDynamicPointLabel();
        }
        finally { _syncingDynamic = false; }
    }

    // ---- Simulated-capture replay (play button next to the time slider) ------
    private Microsoft.UI.Xaml.DispatcherTimer _playTimer;

    /// <summary>Total wall-clock seconds to replay the whole dynamic dataset (first → last point).
    /// 1× = 10 s; 0.5× doubles it, 2× halves it. Static: one speed for the whole session.</summary>
    private static double _playbackTotalSeconds = 10.0;
    private const double PlaybackBaseSeconds = 10.0;   // the "1×" duration
    private const double MinPlayIntervalMs = 20.0;     // fastest useful tick (UI can't redraw faster)
    private int _playStride = 1;                       // points advanced per tick (>1 when the tick floor binds)

    private void PlayCaptureButton_Checked(object sender, RoutedEventArgs e)
    {
        if (RefusedWhileBusy(PlayCaptureButton))   // the replay moves the selected point, as a scrub does
        {
            PlayCaptureButton.IsChecked = false;
            return;
        }
        PlayCaptureIcon.Glyph = ((char)0xE71A).ToString();   // stop glyph (press again to stop the replay)
        // Reveal the time-series progressively while replaying (capture-replay feel); full curve when idle.
        _session.IsDynamicPlaying = true;
        // Restart from the beginning if we're sitting at (or past) the end — replay the capture.
        int count = _session.DynamicPointCount;
        if (count > 1 && _session.SelectedDynamicIndex >= count - 1)
            _session.SetSelectedDynamicPoint(0);

        _playTimer ??= CreatePlayTimer();
        ApplyPlaybackInterval();
        _playTimer.Start();
        EnsureMainPlotPlayPin();               // freeze the main plot's frame to the full-replay extent
        RefreshPlots();                        // apply the pin before the first tick
        _session.RaiseDynamicViewsRefresh();   // apply the progressive (up-to-cursor) view immediately (main + preview)
    }

    private void PlayCaptureButton_Unchecked(object sender, RoutedEventArgs e)
    {
        PlayCaptureIcon.Glyph = ((char)0xE768).ToString();   // play glyph
        _playTimer?.Stop();
        _session.IsDynamicPlaying = false;         // back to the full curve
        ReleaseMainPlotPlayPin();
        RefreshPlots();                            // redraw with the axes back on auto
        _session.RaiseDynamicViewsRefresh();       // clear the progressive view on main + preview
    }

    private Microsoft.UI.Xaml.DispatcherTimer CreatePlayTimer()
    {
        var t = new Microsoft.UI.Xaml.DispatcherTimer();
        t.Tick += (_, _) =>
        {
            int count = _session.DynamicPointCount;
            if (count <= 1 || _session.SelectedDynamicIndex >= count - 1 || _session.IsBusy)
            {
                PlayCaptureButton.IsChecked = false;   // reached the end — capture complete (or a fit started: it stops)
                return;
            }

            // Advance by the stride (skipping points at high speeds), always landing exactly on
            // the last point so the replay finishes at the true end of the capture.
            int next = Math.Min(count - 1, _session.SelectedDynamicIndex + _playStride);
            _session.SetSelectedDynamicPoint(next);     // fires MeasuredChanged → spectrum updates
        };
        return t;
    }

    /// <summary>Sets the play timer's tick interval and per-tick stride from the chosen total duration
    /// and the point count, so the whole dataset takes about <see cref="_playbackTotalSeconds"/> to
    /// replay. When the per-point time would be faster than the UI can tick (~20 ms), points are
    /// SKIPPED rather than the speed silently clamped — 20× must actually be 20×, not "whatever the
    /// tick floor allows" (with ~700 points the old clamp made 1× and 20× identical).</summary>
    private void ApplyPlaybackInterval()
    {
        if (_playTimer == null) return;
        int count = _session.DynamicPointCount;
        int steps = Math.Max(1, count - 1);   // N points → N-1 transitions
        double rawPerPointMs = _playbackTotalSeconds * 1000.0 / steps;
        _playStride = Math.Max(1, (int)Math.Ceiling(MinPlayIntervalMs / rawPerPointMs));
        _playTimer.Interval = TimeSpan.FromMilliseconds(rawPerPointMs * _playStride);
    }

    // ---- main-plot axis lock during replay --------------------------------
    // Like the bottom preview, the MAIN plot's Y axes are pinned to the full extent of the
    // displayed channel(s) across ALL time points while a replay runs — the frame stays stable
    // while the curves sweep, instead of auto-rescaling every slice. The user's Custom Scale
    // outranks the pin (and can still be used mid-replay); stopping releases only what we set.
    private string _mainPlayPinnedKey;   // param/mode the pin was computed for; null = not pinned
    private double _pinP1Min = double.NaN, _pinP1Max = double.NaN;
    private double _pinP2Min = double.NaN, _pinP2Max = double.NaN;

    private void EnsureMainPlotPlayPin()
    {
        string key = $"{_vm.SelectedDataParameter}|{_vm.IsTrajectory}|{_vm.DoubleYAxis}|{_vm.DifferenceMode}";
        if (_mainPlayPinnedKey == key) return;
        ReleaseMainPlotPlayPin();               // first pin, or a mid-replay channel/mode switch
        if (_vm.IsTrajectory) return;           // trajectory: both axes are data channels; leave auto
        if (_vm.DifferenceMode) return;         // residuals are near 0, far inside the channel's range; leave auto

        var dyn = _session.CurrentDynamic;
        if (dyn?.DynamicTimes is not { Length: > 1 }) return;

        double p1Min = double.PositiveInfinity, p1Max = double.NegativeInfinity;
        double p2Min = double.PositiveInfinity, p2Max = double.NegativeInfinity;

        // Mirror AddSpectral's channel→axis mapping (Psi/Delta pair, N+C with S on the right,
        // or the single selected channel), accumulating over EVERY time point.
        string p = _vm.SelectedDataParameter ?? string.Empty;
        bool dual = _vm.DoubleYAxis;
        if (p is "Psi" or "Delta")
        {
            Accumulate(dual || p == "Psi" ? dyn.Psi : dyn.Delta, ref p1Min, ref p1Max);
            if (dual) Accumulate(dyn.Delta, ref p2Min, ref p2Max);
        }
        else if (p is "N" or "C" or "S" or "DOP")
        {
            if (dual)
            {
                Accumulate(dyn.N, ref p1Min, ref p1Max);
                Accumulate(dyn.C, ref p1Min, ref p1Max);
                Accumulate(dyn.S, ref p2Min, ref p2Max);
            }
            else
            {
                Accumulate(p == "N" ? dyn.N : p == "C" ? dyn.C : p == "S" ? dyn.S : dyn.Depolarization,
                    ref p1Min, ref p1Max);
                if (p == "DOP") (p1Min, p1Max) = (1 - p1Max, 1 - p1Min);   // the list holds 1 − DOP
            }
        }
        else if (p is "Int" or "R" or "T")
        {
            Accumulate(dyn.Intensity, ref p1Min, ref p1Max);
        }
        else
        {
            return;   // unknown channel: leave the axes auto rather than pin something wrong
        }

        _mainPlayPinnedKey = key;

        if (p1Max > p1Min && !MainPlot.UserPrimaryYScaleActive)
        {
            double pad = (p1Max - p1Min) * 0.05;
            MainPlot.PrimaryYAxisMinOverride = _pinP1Min = p1Min - pad;
            MainPlot.PrimaryYAxisMaxOverride = _pinP1Max = p1Max + pad;
        }

        // The secondary axis has no user-scale flag: a finite override there IS a user setting.
        if (p2Max > p2Min
            && !double.IsFinite(MainPlot.SecondaryYAxisMinOverride)
            && !double.IsFinite(MainPlot.SecondaryYAxisMaxOverride))
        {
            double pad = (p2Max - p2Min) * 0.05;
            MainPlot.SecondaryYAxisMinOverride = _pinP2Min = p2Min - pad;
            MainPlot.SecondaryYAxisMaxOverride = _pinP2Max = p2Max + pad;
        }
    }

    /// <summary>Releases exactly the overrides the play-pin set — values the user changed
    /// mid-replay (Custom Scale) are theirs and stay.</summary>
    private void ReleaseMainPlotPlayPin()
    {
        if (_mainPlayPinnedKey == null) return;
        if (double.IsFinite(_pinP1Min)
            && MainPlot.PrimaryYAxisMinOverride == _pinP1Min && MainPlot.PrimaryYAxisMaxOverride == _pinP1Max)
        {
            MainPlot.PrimaryYAxisMinOverride = double.NaN;
            MainPlot.PrimaryYAxisMaxOverride = double.NaN;
        }
        if (double.IsFinite(_pinP2Min)
            && MainPlot.SecondaryYAxisMinOverride == _pinP2Min && MainPlot.SecondaryYAxisMaxOverride == _pinP2Max)
        {
            MainPlot.SecondaryYAxisMinOverride = double.NaN;
            MainPlot.SecondaryYAxisMaxOverride = double.NaN;
        }
        _pinP1Min = _pinP1Max = _pinP2Min = _pinP2Max = double.NaN;
        _mainPlayPinnedKey = null;
    }

    private static void Accumulate(System.Collections.Generic.List<double[]> channel, ref double min, ref double max)
    {
        if (channel == null) return;
        foreach (var arr in channel)
        {
            if (arr == null) continue;
            foreach (var v in arr)
            {
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
    }

    /// <summary>Right-click preset (0.5× / 1× / 2×): sets the total replay duration and, if a replay is
    /// running, retimes it live.</summary>
    private void PlayRate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.RadioMenuFlyoutItem item
            && item.Tag is string tag
            && double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double rate)
            && rate > 0)
        {
            _playbackTotalSeconds = PlaybackBaseSeconds / rate;
            ApplyPlaybackInterval();
            SyncPlayRateMenu();
        }
    }

    /// <summary>Right-click "Custom…": prompts for a speed multiplier, matching the presets
    /// (1× ≈ 10 s total; 2× halves it, 0.5× doubles it).</summary>
    private async void PlayRateCustom_Click(object sender, RoutedEventArgs e)
    {
        var box = new NumberBox
        {
            Header = $"Speed multiplier (1× ≈ {PlaybackBaseSeconds:0} s total)",
            Value = Math.Round(PlaybackBaseSeconds / _playbackTotalSeconds, 2),
            Minimum = 0.05,
            Maximum = 100,
            SmallChange = 0.5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var dlg = new ContentDialog
        {
            Title = "Custom playback speed",
            Content = box,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        // Enter fires the default button on key-DOWN, before the NumberBox publishes the typed
        // text on key-UP — commit it explicitly or the typed time is silently lost.
        dlg.PrimaryButtonClick += (_, _) => NumberBoxCommit.Commit(box);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !double.IsNaN(box.Value) && box.Value > 0)
        {
            _playbackTotalSeconds = PlaybackBaseSeconds / box.Value;
            ApplyPlaybackInterval();
        }
        SyncPlayRateMenu();   // reflect the value (or restore the prior check if cancelled)
    }

    /// <summary>Checks the preset radio that matches the current total duration, or Custom otherwise, and
    /// keeps the Custom label showing the actual seconds.</summary>
    private void SyncPlayRateMenu()
    {
        if (RateCustom == null) return;   // template not ready yet
        double sec = _playbackTotalSeconds;
        bool is05 = Math.Abs(sec - PlaybackBaseSeconds / 0.5) < 0.05;
        bool is10 = Math.Abs(sec - PlaybackBaseSeconds) < 0.05;
        bool is20 = Math.Abs(sec - PlaybackBaseSeconds / 2.0) < 0.05;
        Rate05.IsChecked = is05;
        Rate10.IsChecked = is10;
        Rate20.IsChecked = is20;
        bool isPreset = is05 || is10 || is20;
        RateCustom.IsChecked = !isPreset;
        RateCustom.Text = isPreset
            ? "Custom…"
            : $"Custom ({(PlaybackBaseSeconds / sec).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}×)";
    }

    /// <summary>Keeps the "All samples" toggle blue iff every sample is selected (nothing auto-observes
    /// SampleEntry.IsSelected, so we re-coerce it after loads + chip clicks).</summary>
    private void SyncAllSamplesToggle()
    {
        _vm.RefreshAllSamplesState();
        GraphAllToggle.IsChecked = _vm.AllSamplesSelected;
    }

    /// <summary>"All samples": select (and overlay) every loaded sample. Never deselects-all (the chips
    /// do single/Ctrl selection), so the plot can't go blank.</summary>
    private void GraphAllToggle_Click(object sender, RoutedEventArgs e)
    {
        _vm.SelectAllSamples();
        GraphAllToggle.IsChecked = _vm.AllSamplesSelected; // re-coerce (true after select-all)
        RefreshPlots();
    }

    private void RefreshPlots()
    {
        // Switching channel/mode mid-replay re-pins the frame for the newly shown channels
        // (same rule as the bottom preview's parameter switch).
        if (PlayCaptureButton?.IsChecked == true) EnsureMainPlotPlayPin();

        _vm.RefreshAngleModeState();
        var (mainSeries, xTitle, dataTitle) = _vm.BuildMainSeries();
        ApplyTutorialPeakGuides();
        MainPlot.EmptyAxes = _vm.EmptyMainAxes();
        bool newX = !string.Equals(xTitle, _mainXTitle, StringComparison.Ordinal);
        _mainXTitle = xTitle;
        _mainXIsWavelength = string.Equals(xTitle, UnitConverter.WavelengthAxisTitle, StringComparison.Ordinal);
        // A new X quantity or unit (Ctrl+W: nm, eV) resets the plot's zoom: on wavelength, a zoomed fit window shows again
        // (in the new unit). Read first: the plot may report its reset range while it takes the series.
        double fitMin = _session.VisibleRangeMin, fitMax = _session.VisibleRangeMax;
        var shown = MainPlot.Series;
        MainPlot.SetSeriesAndRedraw(mainSeries, xTitle, dataTitle);
        if (newX)
        {
            // While the plot's feed is held (a press on it) it takes the series, and resets its zoom, only later: the
            // window is shown then (OnMainSeriesTaken), and until then the plot's range is not the fit window.
            bool held = ReferenceEquals(MainPlot.Series, shown);
            _fitWindowOnSeries = _mainXIsWavelength && held ? (fitMin, fitMax) : null;
            if (_mainXIsWavelength && !held) ShowFitWindow(fitMin, fitMax);
        }
        UpdateVisibleRange();

        var (nkSeries, nkX, nkTitle) = _vm.BuildNkSeries();
        NkPlot.EmptyAxes = _vm.EmptyNkAxes();
        NkPlot.SetSeriesAndRedraw(nkSeries, nkX, nkTitle);
    }

    private void OnTutorialChanged(object? sender, EventArgs e)
        => _dispatcher.TryEnqueue(RefreshPlots);

    private void ClearTutorialPeakGuides()
    {
        MainPlot.XReferenceLines.Clear();
        MainPlot.YReferenceLines.Clear();
        MainPlot.MatchGuide = null;
    }

    /// <summary>
    /// During thickness / A scroll coaching, overlay measured vs model Ψ-peak guides so the user
    /// can align wavelength (vertical) or amplitude (horizontal) by scrolling.
    /// </summary>
    private void ApplyTutorialPeakGuides()
    {
        ClearTutorialPeakGuides();
        if (_vm.PlotVsAngle) return;   // guides mark wavelengths; meaningless on an angle axis

        var kind = AppServices.Tutorials.PeakGuideKind;
        if (kind == TutorialPeakGuideKind.None) return;

        if (!TutorialSampleStore.TryFindPsiPeak(_session.MeasuredData, out double wlMeas, out double psiMeas)
            || !TutorialSampleStore.TryFindPsiPeak(_session.GeneratedData, out double wlGen, out double psiGen))
            return;

        double xMeas = UnitConverter.WavelengthToDisplay(wlMeas);
        double xGen = UnitConverter.WavelengthToDisplay(wlGen);
        Color measColor = Color.FromArgb(255, 232, 92, 92);
        Color modelColor = Colors.White;

        if (kind == TutorialPeakGuideKind.WavelengthPeak)
        {
            MainPlot.XReferenceLines.Add((xMeas, "meas peak", measColor));
            MainPlot.XReferenceLines.Add((xGen, "model peak", modelColor));
            MainPlot.MatchGuide = (xMeas, xGen, false, "match");
        }
        else
        {
            MainPlot.YReferenceLines.Add((psiMeas, "meas Ψ", measColor));
            MainPlot.YReferenceLines.Add((psiGen, "model Ψ", modelColor));
            MainPlot.MatchGuide = (psiMeas, psiGen, true, "match");
        }
    }

    // Expands the spectral / optical-property plots to the requested wavelength window (nm), so the
    // user watches the extraction march from the transparent region toward shorter wavelengths.
    private void OnVisibleRangeRequested(double minNm, double maxNm)
    {
        double lo = UnitConverter.WavelengthToDisplay(minNm);
        double hi = UnitConverter.WavelengthToDisplay(maxNm);
        if (hi < lo) (lo, hi) = (hi, lo);
        if (_mainXIsWavelength) MainPlot.SetVisibleXRange(lo, hi);   // an angle or channel axis has no wavelength window
        NkPlot.SetVisibleXRange(lo, hi);
    }

    /// <summary>True while the main plot's X axis is wavelength (or photon energy): only then is its X range the fit
    /// window. Plot vs angle and trajectories plot other quantities; the System and Mueller views still plot wavelength.</summary>
    private bool _mainXIsWavelength;

    /// <summary>The X title last given to the main plot.</summary>
    private string? _mainXTitle;

    /// <summary>The fit window (nm) to show once the main plot takes a series it holds back with a new X axis.</summary>
    private (double Min, double Max)? _fitWindowOnSeries;

    /// <summary>The main plot took a series: one it held back with a new wavelength axis shows the fit window again.</summary>
    private void OnMainSeriesTaken()
    {
        if (_fitWindowOnSeries is not { } w) return;
        _fitWindowOnSeries = null;
        ShowFitWindow(w.Min, w.Max);
    }

    /// <summary>Zooms the main plot to a fit window (nm), when one is set and it leaves part of the shown data out. A
    /// window over all of it is the unzoomed axis: that stays unzoomed (a zoom would hold when wider data opens). A scale
    /// typed in Axis Options is held across the change in the old unit, so it is always set again (converted).</summary>
    private void ShowFitWindow(double min, double max)
    {
        if (!(double.IsFinite(min) && double.IsFinite(max) && max > min)) return;
        double a = UnitConverter.WavelengthToDisplay(min);
        double b = UnitConverter.WavelengthToDisplay(max);
        double lo = Math.Min(a, b), hi = Math.Max(a, b), tol = 1e-9 * (hi - lo);   // eV inverts the order
        if (!MainPlot.UserXScaleActive
            && MainPlot.Series?.SelectMany(s => s.X).Any(x => x < lo - tol || x > hi + tol) != true) return;
        MainPlot.SetVisibleXRange(lo, hi);
    }

    private void UpdateVisibleRange()
    {
        if (!_mainXIsWavelength || _fitWindowOnSeries != null) return;   // (a held-back new axis: the old one is shown)
        var (min, max) = MainPlot.VisibleXRange;
        if (!double.IsNaN(min) && !double.IsNaN(max) && max > min)
        {
            // Plot X is in display units; the optimizer needs canonical nm. eV inverts the axis
            // direction, so order the converted endpoints.
            double a = UnitConverter.WavelengthToCanonical(min);
            double b = UnitConverter.WavelengthToCanonical(max);
            _session.VisibleRangeMin = Math.Min(a, b);
            _session.VisibleRangeMax = Math.Max(a, b);
        }
    }

    private void PlotSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool spectral = sender.SelectedItem == TabSpectral;
        bool dynamic = sender.SelectedItem == TabDynamic;
        bool map = sender.SelectedItem == TabMap;
        bool matrix = sender.SelectedItem == TabMatrix;
        bool mueller = sender.SelectedItem == TabMueller;
        bool element = sender.SelectedItem == TabElement;
        bool nk = !spectral && !dynamic && !map && !matrix && !mueller && !element;

        MatrixView.Visibility = matrix ? Visibility.Visible : Visibility.Collapsed;
        MuellerView.Visibility = mueller ? Visibility.Visible : Visibility.Collapsed;
        ElementPlot.Visibility = element ? Visibility.Visible : Visibility.Collapsed;
        ElementQuantityCombo.Visibility = element ? Visibility.Visible : Visibility.Collapsed;
        ElementRawToggle.Visibility = element ? Visibility.Visible : Visibility.Collapsed;
        DataParamCombo.Visibility = matrix || mueller || element ? Visibility.Collapsed : Visibility.Visible;   // the Matrix tab picks its LED itself
        MainPlot.Visibility = spectral ? Visibility.Visible : Visibility.Collapsed;
        NkPlot.Visibility = nk ? Visibility.Visible : Visibility.Collapsed;
        NkChannelCombo.Visibility = nk ? Visibility.Visible : Visibility.Collapsed;
        NkWavelengthCombo.Visibility = nk ? Visibility.Visible : Visibility.Collapsed;
        DynamicPlot.Visibility = dynamic ? Visibility.Visible : Visibility.Collapsed;
        bool lineScan = map && _session.CurrentMap?.IsLineScan == true;
        WaferMapPlot.Visibility = map && !lineScan ? Visibility.Visible : Visibility.Collapsed;
        LineScanPlot.Visibility = lineScan ? Visibility.Visible : Visibility.Collapsed;
        MapQuantityCombo.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
        MapWavelengthCombo.Visibility = map && _mapVm.QuantityUsesWavelength ? Visibility.Visible : Visibility.Collapsed;
        MapPointsToggle.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
        MapMarkerSlider.Visibility = map ? Visibility.Visible : Visibility.Collapsed;

        // The Dynamic tab folds hardware/scalar + fit-result params into the shared data menu.
        _vm.IsDynamicMode = dynamic;
        if (!dynamic)
            DynamicWavelengthButton.Visibility = Visibility.Collapsed;   // dynamic-plot-only (which λ time series)
        SyncSystemChrome();

        // Time slider stays on the Spectral tab too (scrubs the spectrum's time point).
        RefreshTimeSlider();

        if (dynamic)
            MaybeRecomputeDynamic();
        if (map)
            RefreshMapPlot();
        if (nk)
            AppServices.Tutorials.NotifyNkTabSelected();
        if (spectral)
            AppServices.Tutorials.NotifySpectralTabSelected();
        if (element)
            RefreshElementPlot();
    }

    private void OnTutorialPrepare(object? sender, TutorialPrepareAction action)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (action)
            {
                case TutorialPrepareAction.SelectNkTab:
                    PlotSelector.SelectedItem = TabNk;
                    AppServices.Tutorials.NotifyNkTabSelected();
                    break;
                case TutorialPrepareAction.SelectSpectralTab:
                    PlotSelector.SelectedItem = TabSpectral;
                    AppServices.Tutorials.NotifySpectralTabSelected();
                    break;
                case TutorialPrepareAction.SelectSpectralPsi:
                    PlotSelector.SelectedItem = TabSpectral;
                    if (_vm.DataParameters.Contains("Psi"))
                        _vm.SelectedDataParameter = "Psi";
                    if (_session.GeneratedData is null && _session.Model is not null)
                        _ = _session.GenerateAsync();
                    RefreshPlots();
                    break;
            }
        });
    }

    // ---- Tabs ----------------------------------------------------------------

    /// <summary>Every tab, in the bar's order (the place a tab goes back to).</summary>
    private readonly SelectorBarItem[] _tabOrder;

    /// <summary>The tab is in the bar.</summary>
    private bool IsTabShown(SelectorBarItem tab) => PlotSelector.Items.Contains(tab);

    /// <summary>
    /// Puts a tab in the bar, at its place in the fixed order, or takes it out; when the tab taken out is the selected
    /// one, the Spectral tab is selected first. A tab that is not shown is not in the bar at all, never a collapsed
    /// item: the bar lays its tabs out in a virtualizing list without look-ahead, and that list leaves out the tabs
    /// behind a collapsed one at its edge. The Map or Mueller Matrix tab then stayed out of the bar while its view was
    /// showing, and there was no way back to it from another tab.
    /// </summary>
    private void SetTabShown(SelectorBarItem tab, bool show)
    {
        var items = PlotSelector.Items;
        if (items.Contains(tab) == show) return;
        if (!show)
        {
            if (PlotSelector.SelectedItem == tab) PlotSelector.SelectedItem = TabSpectral;
            items.Remove(tab);
            return;
        }

        int at = 0;   // behind the shown tabs that come before it
        foreach (var other in _tabOrder)
        {
            if (other == tab) break;
            if (items.Contains(other)) at++;
        }
        items.Insert(at, tab);
    }

    // ---- Wafer map -----------------------------------------------------------

    private void OnMapChanged()
    {
        bool hasMap = _session.CurrentMap != null;
        SetTabShown(TabMap, hasMap);   // gone with the map: the Spectral tab then, when the map was the one showing

        if (hasMap)
        {
            // A map being measured starts on Psi (the map view model too); the user can change it.
            if (_session.CurrentMap.IsLive && _vm.DataParameters.Contains("Psi"))
                _vm.SelectedDataParameter = "Psi";
            SyncMapCombos();
            // Mapping data opens straight into the map view. No redraw here: the map view model's DisplayChanged (raised for
            // every map change) and the tab switch draw it.
            PlotSelector.SelectedItem = TabMap;
        }
    }

    /// <summary>The Mueller tab is there while a Mueller matrix measurement is loaded, and opens when one loads.</summary>
    /// <param name="newMeasurement">A measurement loaded: its tab comes forward. False when another sample of a set of
    /// Mueller matrix files is on screen: the tab the user is on stays.</param>
    private void OnMuellerChanged(bool newMeasurement)
    {
        if (newMeasurement && _session.CurrentMueller != null)
        {
            SetTabShown(TabMueller, true);
            PlotSelector.SelectedItem = TabMueller;
            _vm.FollowModeling();   // the Spectral tab's Data Type: what the fit is to, where that changed with this measurement
        }
        RefreshAll();   // SyncMuellerTab; the Spectral tab's Data Type and data menu
    }

    /// <summary>Keeps the Mueller tab in step with the session's Mueller measurement without switching tabs (as
    /// <see cref="SyncMapTab"/> does for a map), so it can't go missing while one is loaded.</summary>
    private void SyncMuellerTab()
    {
        SetTabShown(TabMueller, _session.CurrentMueller != null);
    }

    private bool _syncingDataType;

    /// <summary>The Spectral tab's Data Type for a Mueller matrix measurement: NCS or Mueller Matrix (its elements).</summary>
    private void DataTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDataType || !IsLoaded) return;   // not during InitializeComponent (XAML sets SelectedIndex)
        _vm.MuellerElements = DataTypeCombo.SelectedIndex == 1;   // rebuilds the data menu and the plot
        SyncSystemChrome();   // the trajectory toggle follows it
    }

    /// <summary>Keeps the Map tab in step with the session's map without switching tabs. <see cref="OnMapChanged"/>
    /// only runs when a map loads/clears, so a panel (re)loaded while a map is open, or a refresh after a point
    /// was opened as a spectral dataset, would otherwise leave the tab hidden while the preview still shows the map.</summary>
    private void SyncMapTab()
    {
        bool hasMap = _session.CurrentMap != null;
        if (hasMap && !IsTabShown(TabMap)) SyncMapCombos();
        SetTabShown(TabMap, hasMap);
    }

    private void SyncMapCombos()
    {
        _syncingMapCombos = true;
        try
        {
            // The map combo carries per-point results (fit results + hardware parameters) only;
            // measured quantities are selected via the pre-existing data dropdown.
            var results = _mapVm.ResultQuantities;
            bool same = MapQuantityCombo.Items.Count == results.Count;
            if (same)
                for (int i = 0; i < results.Count; i++)
                    if (!Equals(MapQuantityCombo.Items[i], results[i])) { same = false; break; }

            if (!same)
            {
                MapQuantityCombo.Items.Clear();
                foreach (var q in results) MapQuantityCombo.Items.Add(q);
            }

            MapQuantityCombo.SelectedItem = results.Contains(_mapVm.SelectedQuantity) ? _mapVm.SelectedQuantity : null;

            // By content, as above: another unit's map (or a recalibrated one) has as many LEDs at other wavelengths.
            var wls = _mapVm.WavelengthLabels;
            bool sameWls = MapWavelengthCombo.Items.Count == wls.Count;
            if (sameWls)
                for (int i = 0; i < wls.Count; i++)
                    if (!Equals(MapWavelengthCombo.Items[i], wls[i])) { sameWls = false; break; }

            if (!sameWls)
            {
                MapWavelengthCombo.Items.Clear();
                foreach (var w in wls) MapWavelengthCombo.Items.Add(w);
            }

            if (MapWavelengthCombo.Items.Count > 0)
                MapWavelengthCombo.SelectedIndex = Math.Clamp(_mapVm.SelectedWavelengthIndex, 0, MapWavelengthCombo.Items.Count - 1);

            MapWavelengthCombo.Visibility = MapViewVisible && _mapVm.QuantityUsesWavelength
                ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _syncingMapCombos = false;
        }
    }

    /// <summary>True while the Map tab's plot (contour or line-scan fallback) is on screen.</summary>
    private bool MapViewVisible =>
        WaferMapPlot.Visibility == Visibility.Visible || LineScanPlot.Visibility == Visibility.Visible;

    private async System.Threading.Tasks.Task ShowMap3DAsync()
    {
        var map = _session.CurrentMap;
        if (map == null || map.IsLineScan) return;
        var dialog = new Dialogs.Map3DDialog(map, _mapVm.GetDisplayData().Values, _mapVm.Title) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
    }

    private void MapQuantityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMapCombos || MapQuantityCombo.SelectedItem is not string q) return;
        _mapVm.SetQuantity(q);
        MapWavelengthCombo.Visibility = MapViewVisible && _mapVm.QuantityUsesWavelength
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MapWavelengthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMapCombos || MapWavelengthCombo.SelectedIndex < 0) return;
        _mapVm.SetWavelengthIndex(MapWavelengthCombo.SelectedIndex);
    }

    private void MapPointsToggle_Click(object sender, RoutedEventArgs e)
        => _mapVm.SetShowPoints(MapPointsToggle.IsChecked == true);

    private void MapMarkerSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        => _mapVm.SetMarkerSize(e.NewValue);

    private void RefreshMapPlot()
    {
        var map = _session.CurrentMap;
        if (map == null) return;

        if (map.IsLineScan)
        {
            // Collinear points: a contour is meaningless, render position vs. value instead.
            if (PlotSelector.SelectedItem == TabMap)
            {
                WaferMapPlot.Visibility = Visibility.Collapsed;
                LineScanPlot.Visibility = Visibility.Visible;
            }

            RefreshLineScanPlot(map);
            return;
        }

        if (PlotSelector.SelectedItem == TabMap)
        {
            WaferMapPlot.Visibility = Visibility.Visible;
            LineScanPlot.Visibility = Visibility.Collapsed;
        }

        var (values, surface) = _mapVm.GetDisplayData();
        WaferMapPlot.ShowMarkers = _mapVm.ShowPoints;
        WaferMapPlot.MarkerSize = _mapVm.MarkerSize;
        WaferMapPlot.ShowStatistics = _mapVm.ShowStatistics;
        WaferMapPlot.SetData(map, values, _mapVm.Title, surface);
        WaferMapPlot.SetSelection(_session.SelectedMapPoints);
    }

    /// <summary>
    /// Builds the line-scan view: the selected quantity against the position along the scan,
    /// points connected in position order, with the analysis selection highlighted.
    /// </summary>
    private void RefreshLineScanPlot(MapData map)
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
            new()
            {
                X = xs, Y = ys,
                Color = Microsoft.UI.Colors.DeepSkyBlue,
                Thickness = 2,
                Name = _mapVm.Title,
            },
        };

        if (_mapVm.ShowPoints)
        {
            series.Add(new Controls.PlotSeries
            {
                X = xs, Y = ys,
                IsScatter = true,
                MarkerSize = Math.Max(4, _mapVm.MarkerSize + 2),
                Color = Microsoft.UI.Colors.DeepSkyBlue,
            });
        }

        var sel = _session.SelectedMapPoints.Where(i => i >= 0 && i < n).ToArray();
        if (sel.Length > 0)
        {
            series.Add(new Controls.PlotSeries
            {
                X = sel.Select(i => pos[i]).ToArray(),
                Y = sel.Select(i => values[i]).ToArray(),
                IsScatter = true,
                MarkerSize = Math.Max(9, _mapVm.MarkerSize + 6),
                Color = Microsoft.UI.Colors.Orange,
            });
        }

        LineScanPlot.SetSeriesAndRedraw(series, map.LineAxisTitle, _mapVm.Title);
    }

    /// <summary>Nearest line-scan point index to a plot X position, or -1.</summary>
    private int NearestLineScanIndex(double x)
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

    /// <summary>Plain click on the line-scan plot selects the nearest scan point.</summary>
    private void LineScanPlot_PlotPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var mods = e.KeyModifiers;
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Control) ||
            mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
            return; // Ctrl+click -> PointSelected; Shift+drag -> RangeSelected

        var p = e.GetCurrentPoint(LineScanPlot).Position;
        if (!LineScanPlot.TryGetDataAtControlPoint(p, out double dataX, out _)) return;
        int best = NearestLineScanIndex(dataX);
        if (best >= 0 && !RefusedWhileBusy(LineScanPlot)) _mapVm.ApplySelection(new[] { best });
    }

    /// <summary>Ctrl+click on the line-scan plot toggles that point in the multi-select (MSA) set.</summary>
    private void LineScanPlot_PointSelected(object sender, (double DataX, bool AddToSelection) e)
    {
        int best = NearestLineScanIndex(e.DataX);
        if (best < 0 || RefusedWhileBusy(LineScanPlot)) return;
        var sel = _session.SelectedMapPoints.ToList();
        if (sel.Contains(best))
        {
            if (sel.Count > 1) sel.Remove(best);   // never empty the selection
        }
        else
        {
            sel.Add(best);
        }

        _mapVm.ApplySelection(sel);
    }

    /// <summary>Shift+drag an interval on the line-scan plot selects every scan point inside it.</summary>
    private void LineScanPlot_RangeSelected(object sender, (double X0, double X1) r)
    {
        var map = _session.CurrentMap;
        if (map is not { IsLineScan: true }) return;
        double lo = Math.Min(r.X0, r.X1), hi = Math.Max(r.X0, r.X1);
        var pos = map.LinePositions;
        var sel = new System.Collections.Generic.List<int>();
        for (int i = 0; i < pos.Length; i++)
            if (pos[i] >= lo && pos[i] <= hi) sel.Add(i);
        if (sel.Count > 0 && !RefusedWhileBusy(LineScanPlot)) _mapVm.ApplySelection(sel);
    }

    // While a dynamic acquisition is recording, plot the instrument's live per-point parameters.
    // Once the run stops (and data is loaded into Analysis), switch to the analysis-model results.
    private bool LiveDynamic => AppServices.Measurement.IsCapturing;

    /// <summary>
    /// The Dynamic tab is shown only when there is something to plot against time: a loaded or simulated time
    /// series, a live capture, or a System Model file with several records. When the series goes away while
    /// the tab is selected (e.g. a static Simulate, or opening a map), the view falls back to Spectral.
    /// </summary>
    private void SyncDynamicTab()
    {
        // While Stop fetches the run that just ended, the tab stays (the loaded series fills it).
        bool show = LiveDynamic || AppServices.Measurement.IsLoadingRun || _session.DynamicPointCount > 1
                    || _session.CurrentSystemModel?.Data.Records.Count > 1;
        SetTabShown(TabDynamic, show);
    }

    private void OnDynamicUpdated()
    {
        SyncDynamicTab();   // a live capture brings the tab in
        if (DynamicPlot.Visibility != Visibility.Visible) return;
        RebuildDynamicControls();
        RefreshDynamicPlot();
    }

    /// <summary>
    /// Refreshes the Dynamic tab controls + plot. No batch fit happens here: per-point fit results come
    /// from an explicit "Fit dynamic data" (forward/backward) or the live auto-fit during a scan, both
    /// surfaced via <see cref="DynamicResults"/>.
    /// </summary>
    private void MaybeRecomputeDynamic()
    {
        if (DynamicPlot.Visibility != Visibility.Visible) return;
        RebuildDynamicControls();
        RefreshDynamicPlot();
    }

    /// <summary>
    /// Syncs the Dynamic tab controls to the data: folds hardware/scalar + fit-result params into the
    /// shared data menu, repopulates the wavelength dropdown, and updates the time-point slider/readout.
    /// The selected PARAM lives on the shared DataParamCombo (driven by the VM); the wavelength + time
    /// point are driven here.
    /// </summary>
    private void RebuildDynamicControls()
    {
        if (_session.IsSystemMode)
        {
            RebuildSystemDynamicControls();
            return;
        }
        // Only while the Dynamic tab shows (every caller checks): the tab selection owns IsDynamicMode.
        _vm.DynamicModelResultNames = DynamicResults?.Names
            ?? (System.Collections.Generic.IReadOnlyList<string>)System.Array.Empty<string>();
        _vm.RefreshDataParameters();

        _syncingDynamic = true;
        try
        {
            // Wavelength list (multi-select): each measured wavelength (nm). No "All" item — an empty
            // selection means all overlaid; the flyout's "Show all λ" clears it. Ctrl/Shift+click picks several.
            var grid = _vm.DynamicWavelengthGrid();
            var labels = new System.Collections.Generic.List<string>();
            foreach (var w in grid) labels.Add($"{w:0} nm");

            bool same = DynamicWavelengthList.Items.Count == labels.Count;
            if (same)
                for (int i = 0; i < labels.Count; i++)
                    if (!Equals(DynamicWavelengthList.Items[i], labels[i])) { same = false; break; }
            if (!same)
            {
                // Preserve the current multi-selection by label; default to the FIRST wavelength (not the
                // busy all-λ overlay) when there's nothing to preserve.
                var prev = DynamicWavelengthList.SelectedItems.OfType<string>().ToHashSet();
                DynamicWavelengthList.Items.Clear();
                foreach (var l in labels) DynamicWavelengthList.Items.Add(l);
                foreach (var l in labels) if (prev.Contains(l)) DynamicWavelengthList.SelectedItems.Add(l);
                if (DynamicWavelengthList.SelectedItems.Count == 0 && labels.Count > 0)
                    DynamicWavelengthList.SelectedItems.Add(labels[0]);
            }

            bool wlFree = _vm.DynamicParamIsWavelengthFree(_vm.SelectedDataParameter);
            DynamicWavelengthButton.Visibility = (DynamicPlot.Visibility == Visibility.Visible && grid.Count > 0 && !wlFree)
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateDynamicWavelengthButtonText();

            // Time-point slider: a loaded series lets the user pick the active fit point.
            int count = _session.DynamicPointCount;
            bool hasPoints = !LiveDynamic && count > 1 && DynamicPlot.Visibility == Visibility.Visible;
            DynamicPointSlider.Visibility = hasPoints ? Visibility.Visible : Visibility.Collapsed;
            DynamicPointLabel.Visibility = DynamicPointSlider.Visibility;
            if (hasPoints)
            {
                DynamicPointSlider.Maximum = count - 1;
                DynamicPointSlider.Value = Math.Clamp(_session.SelectedDynamicIndex, 0, count - 1);
                UpdateDynamicPointLabel();
            }
        }
        finally
        {
            _syncingDynamic = false;
        }
    }

    private void UpdateDynamicPointLabel()
    {
        if (_session.IsSystemMode)
        {
            UpdateSystemRecordLabel();
            return;
        }
        int count = _session.DynamicPointCount;
        int i = _session.SelectedDynamicIndex;
        double t = _session.SelectedDynamicTime;
        DynamicPointLabel.Text = double.IsNaN(t)
            ? $"point {i + 1}/{count}"
            : $"t = {t:0.##} s  ({i + 1}/{count})";
    }

    private void DynamicWavelengthList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDynamic) return;
        UpdateDynamicWavelengthButtonText();
        RefreshDynamicPlot();
    }

    /// <summary>"Show all λ": clears the selection so every wavelength overlays (empty ⇒ all).</summary>
    private void DynamicWavelengthAll_Click(object sender, RoutedEventArgs e)
    {
        if (DynamicWavelengthList.SelectedItems.Count == 0) return;   // already all
        DynamicWavelengthList.SelectedItems.Clear();                  // fires SelectionChanged → text + replot
    }

    /// <summary>Summarizes the current wavelength selection on the dropdown button.</summary>
    private void UpdateDynamicWavelengthButtonText()
    {
        var sel = DynamicWavelengthList.SelectedItems;
        DynamicWavelengthButtonText.Text = sel.Count switch
        {
            0 => "All λ",
            1 => sel[0] as string ?? "1 λ",
            _ => $"{sel.Count} λ",
        };
    }

    /// <summary>The wavelengths (nm) the user picked for the dynamic plot; empty means "all overlaid". The list holds the
    /// grid's wavelengths as rounded labels, in grid order, so a pick is the grid's own wavelength: a label read back (595
    /// for 594.5 nm) matched nothing.</summary>
    private System.Collections.Generic.List<double> SelectedDynamicWavelengths()
    {
        var system = _session.CurrentSystemModel;
        System.Collections.Generic.IReadOnlyList<double> grid = system != null ? system.Data.Wavelengths : _vm.DynamicWavelengthGrid();
        var outp = new System.Collections.Generic.List<double>();
        foreach (var it in DynamicWavelengthList.SelectedItems)
        {
            int i = DynamicWavelengthList.Items.IndexOf(it);
            if (i < 0 || i >= grid.Count) continue;
            // The System Model's LED filter matches each LED by Math.Round(λ) (BuildSystemDynamicSeries): give it that.
            outp.Add(system != null ? Math.Round(grid[i]) : grid[i]);
        }

        return outp;
    }

    private void DynamicPointSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingDynamic) return;   // programmatic (playback / restore) — not a manual scrub
        if (RefusedWhileBusy(DynamicPointSlider))
        {
            _syncingDynamic = true;   // back to the point (record) the session keeps
            try { DynamicPointSlider.Value = _session.CurrentSystemModel?.RecordIndex ?? _session.SelectedDynamicIndex; }
            finally { _syncingDynamic = false; }
            return;
        }
        if (_session.IsSystemMode)
        {
            _session.SetSystemRecord((int)Math.Round(e.NewValue));
            return;
        }
        if (PlayCaptureButton.IsChecked == true)
            PlayCaptureButton.IsChecked = false;   // a manual scrub takes over from the replay
        _session.SetSelectedDynamicPoint((int)Math.Round(e.NewValue));
    }

    /// <summary>Plain click on the dynamic plot selects the nearest time point (loaded series only).
    /// Ctrl/Shift presses are left to the range-select / multi-select handlers (this fires first).</summary>
    private void DynamicPlot_PlotPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (LiveDynamic) return;
        var mods = e.KeyModifiers;
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Control) ||
            mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
            return; // Ctrl+click -> PointSelected; Shift+drag -> RangeSelected
        if (_session.IsSystemMode)
        {
            SelectSystemRecordAt(e);
            return;
        }
        // Sticky MSA: a plain click (or accidental double-click/zoom) must NOT drop a multi-sample
        // selection - the user exits multi-sample deliberately via the "All samples" right-click menu.
        if (_session.IsMultiSample && _session.CurrentDynamic != null) return;
        var times = _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 }) return;
        var pos = e.GetCurrentPoint(DynamicPlot).Position;
        if (!DynamicPlot.TryGetDataAtControlPoint(pos, out double dataX, out _) || RefusedWhileBusy(DynamicPlot)) return;

        int best = NearestTimeIndex(times, dataX);
        _dynamicSelection.Clear();
        _dynamicSelection.Add(best);   // a plain click resets the MSA set to the single clicked point
        _session.SetSelectedDynamicPoint(best);
    }

    /// <summary>Shift+drag an interval on the dynamic plot -> ask how many points to take from it, then
    /// uniformly subsample that many and select them (>1 = MSA).</summary>
    private async void DynamicPlot_RangeSelected(object sender, (double X0, double X1) r)
    {
        if (LiveDynamic) return;
        var times = _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 } || RefusedWhileBusy(DynamicPlot)) return;

        var inRange = new System.Collections.Generic.List<int>();
        for (int i = 0; i < times.Length; i++)
            if (times[i] >= r.X0 && times[i] <= r.X1) inRange.Add(i);
        if (inRange.Count == 0) return;
        if (inRange.Count == 1) { ApplyDynamicSelection(inRange); return; }

        int n = await AskPointCountAsync(inRange.Count);
        if (n <= 0) return; // cancelled
        ApplyDynamicSelection(SubsampleUniform(inRange, n));
    }

    /// <summary>Prompts for how many points to take from a selected interval; 0 = cancelled.</summary>
    private async System.Threading.Tasks.Task<int> AskPointCountAsync(int available)
    {
        var box = new NumberBox
        {
            Minimum = 1,
            Maximum = available,
            Value = available,
            SmallChange = 1,
            LargeChange = 5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Header = $"Number of points to fit from this interval (1–{available})",
        };
        var dialog = new ContentDialog
        {
            Title = "Select points in interval",
            Content = box,
            PrimaryButtonText = "Select",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return 0;
        double v = box.Value;
        if (double.IsNaN(v)) v = available;
        return Math.Clamp((int)Math.Round(v), 1, available);
    }

    /// <summary>Picks <paramref name="n"/> indices spread uniformly (endpoints included) across <paramref name="src"/>.</summary>
    private static System.Collections.Generic.List<int> SubsampleUniform(System.Collections.Generic.List<int> src, int n)
    {
        if (n >= src.Count) return new System.Collections.Generic.List<int>(src);
        if (n <= 1) return new System.Collections.Generic.List<int> { src[src.Count / 2] };
        var seen = new System.Collections.Generic.SortedSet<int>();
        for (int i = 0; i < n; i++)
        {
            int pos = (int)Math.Round((double)i * (src.Count - 1) / (n - 1));
            seen.Add(src[Math.Clamp(pos, 0, src.Count - 1)]);
        }
        return seen.ToList();
    }

    /// <summary>Routes a chosen set of time-point indices into the session (>1 = MSA, overlaid).</summary>
    private void ApplyDynamicSelection(System.Collections.Generic.List<int> idx)
    {
        if (idx == null || idx.Count == 0 || RefusedWhileBusy(DynamicPlot)) return;   // (a fit may have started while asking)
        _dynamicSelection.Clear();
        foreach (var i in idx) _dynamicSelection.Add(i);
        if (idx.Count > 1) _vm.GraphAllSamples = true; // overlay all selected, like multi-point map select
        _session.SelectDynamicPoints(idx);
    }

    /// <summary>Ctrl+click on the dynamic plot -> toggle that time point in the multi-select set (MSA).</summary>
    private void DynamicPlot_PointSelected(object sender, (double DataX, bool AddToSelection) e)
    {
        if (LiveDynamic) return;
        var times = _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 } || RefusedWhileBusy(DynamicPlot)) return;

        int best = NearestTimeIndex(times, e.DataX);
        if (_dynamicSelection.Count == 0) _dynamicSelection.Add(_session.SelectedDynamicIndex);
        if (_dynamicSelection.Contains(best))
        {
            if (_dynamicSelection.Count > 1) _dynamicSelection.Remove(best); // never empty the selection
        }
        else
        {
            _dynamicSelection.Add(best);
        }
        if (_dynamicSelection.Count > 1) _vm.GraphAllSamples = true;
        _session.SelectDynamicPoints(_dynamicSelection.ToList());
    }

    /// <summary>
    /// Right-click on the plot vs time: select or delete the time point nearest the click (System Model: the record,
    /// when plotted vs time). Deleting removes the point from the loaded series only, not from the file.
    /// </summary>
    private void DynamicPlot_ContextMenuOpening(object? sender, Controls.PlotContextMenuEventArgs e)
    {
        if (LiveDynamic || !double.IsFinite(e.DataX)) return;
        var system = _session.CurrentSystemModel;
        if (system != null && _vm.SystemXAxis != 0) return;   // records are picked by time
        double[]? times = system != null
            ? system.Data.Records.Select(r => r.TimeHours).ToArray()
            : _session.CurrentDynamic?.DynamicTimes;
        if (times is not { Length: > 1 }) return;

        int i = NearestTimeIndex(times, e.DataX);
        string what = system != null ? $"record at {times[i]:0.##} h" : $"point at t = {times[i]:0.##} s";

        var select = new MenuFlyoutItem { Text = $"Select {what}" };
        select.Click += (_, _) =>
        {
            if (RefusedWhileBusy(DynamicPlot)) return;
            if (system != null) { _session.SetSystemRecord(i); return; }
            _dynamicSelection.Clear();
            _dynamicSelection.Add(i);
            _session.SetSelectedDynamicPoint(i);
        };

        var delete = new MenuFlyoutItem
        {
            Text = $"Delete {what}",
            Icon = new FontIcon { Glyph = "" },
            IsEnabled = times.Length > 2,   // a series keeps at least two points
        };
        delete.Click += (_, _) =>
        {
            if (RefusedWhileBusy(DynamicPlot)) return;
            if (system != null) { _session.DeleteSystemRecord(i); return; }
            var selection = _dynamicSelection.Count > 0 ? _dynamicSelection.ToList() : new System.Collections.Generic.List<int> { _session.SelectedDynamicIndex };
            _dynamicSelection.Clear();
            foreach (int k in selection.Where(k => k != i)) _dynamicSelection.Add(k > i ? k - 1 : k);
            _session.DeleteDynamicPoint(i, selection);
        };

        e.Menu.Items.Insert(0, select);
        e.Menu.Items.Insert(1, delete);
        e.Menu.Items.Insert(2, new MenuFlyoutSeparator());
    }

    /// <summary>Right-click a sample chip -> remove that sample from the multi-sample set.</summary>
    private void RemoveSampleChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is Data.SampleEntry s && !RefusedWhileBusy(SampleChipsBar))   // not under a running fit
            _session.RemoveSample(s);
    }

    /// <summary>Right-click "All samples" -> leave multi-sample mode, collapsing to a single active point.</summary>
    private void ExitMsa_Click(object sender, RoutedEventArgs e)
    {
        if (RefusedWhileBusy(SampleChipsBar)) return;   // a running fit works on these samples
        _dynamicSelection.Clear();
        if (_session.CurrentDynamic != null)
            _session.SetSelectedDynamicPoint(_session.SelectedDynamicIndex); // single time slice
        else if (_session.CurrentMap != null && _session.SelectedMapPoints.Count > 0)
            _session.SelectMapPoints(new[] { _session.SelectedMapPoints[0] }); // single map point
        else
            _session.ExitMultiSample();   // appended datasets: keep the active sample
    }

    private static int NearestTimeIndex(double[] times, double dataX)
    {
        int best = 0; double bd = double.MaxValue;
        for (int i = 0; i < times.Length; i++)
        {
            double d = Math.Abs(times[i] - dataX);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    private void OnDynamicSelectionChanged()
    {
        // The series was cleared (another file opened): stop a replay that was still running.
        if (_session.DynamicPointCount <= 1 && PlayCaptureButton.IsChecked == true) PlayCaptureButton.IsChecked = false;
        // A single selected point (slider, preview, deletion) ends any Ctrl+click set; the next Ctrl+click starts
        // a new one from the selected point.
        if (!_session.IsMultiSample) _dynamicSelection.Clear();
        // Whether the tab still applies once this change settles: deferred, because a series being loaded raises this
        // with no series in the middle of its load (a Real Time stop that loads nothing then hides the tab).
        _dispatcher.TryEnqueue(SyncDynamicTab);
        if (DynamicPlot.Visibility != Visibility.Visible) return;
        if (_session.CurrentDynamic != null && !_session.IsSystemMode)
        {
            // The menus and the slider: a Real Time start or stop changes which list applies (live or loaded).
            RebuildDynamicControls();
        }
        else
        {
            _syncingDynamic = true;
            try
            {
                int count = _session.DynamicPointCount;
                if (count > 1)
                {
                    DynamicPointSlider.Maximum = count - 1;
                    DynamicPointSlider.Value = Math.Clamp(_session.SelectedDynamicIndex, 0, count - 1);
                    UpdateDynamicPointLabel();
                }
            }
            finally { _syncingDynamic = false; }
        }
        RefreshDynamicPlot();
    }

    private void RefreshDynamicPlot()
    {
        if (_session.IsSystemMode)
        {
            RefreshSystemDynamicPlot();
            return;
        }
        string param = _vm.SelectedDataParameter;
        var wls = SelectedDynamicWavelengths();   // empty ⇒ all overlaid
        // While replaying, reveal only up to the current time point (progressive capture look).
        int? upto = (_session.IsDynamicPlaying && !LiveDynamic) ? _session.SelectedDynamicIndex : (int?)null;
        var (series, xTitle, dataTitle) = _vm.BuildDynamicSeriesFor(param, wls, DynamicResults, upto);

        // Full-height cursor line(s) at the selected time point(s), each labelled "t = … s". In MSA
        // (multi-select) every selected point gets a line+label; otherwise just the single active point.
        DynamicPlot.XReferenceLines.Clear();
        if (!LiveDynamic && _session.CurrentDynamic?.DynamicTimes is { Length: > 1 } times)
        {
            var indices = (_session.IsMultiSample && _dynamicSelection.Count > 0)
                ? (System.Collections.Generic.IEnumerable<int>)_dynamicSelection
                : new[] { _session.SelectedDynamicIndex };
            foreach (var i in indices)
                if (i >= 0 && i < times.Length)
                    DynamicPlot.XReferenceLines.Add((times[i], $"t = {times[i]:0.##} s", null));
        }

        // Empty dynamic graph: a minute of time against the channel's default range.
        var (dyMin, dyMax, dyTick) = Controls.EmptyAxesSpec.ChannelRange(param);
        DynamicPlot.EmptyAxes = new Controls.EmptyAxesSpec(0, 60, 10, param ?? string.Empty, dyMin, dyMax, dyTick);
        DynamicPlot.SetSeriesAndRedraw(series, xTitle, dataTitle);
    }

    /// <summary>Optical-properties channel filter: 0 = n + k, 1 = n only, 2 = k only.</summary>
    private void NkChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null) return;
        _vm.NkChannelMode = NkChannelCombo.SelectedIndex;   // VM raises SeriesInvalidated -> RefreshPlots
    }

    private void NkWavelengthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null) return;
        _vm.NkWavelengthMode = NkWavelengthCombo.SelectedIndex;   // VM raises SeriesInvalidated -> RefreshPlots
    }

    /// <summary>Zoom extents for the plot on screen only: the main plot's X range is the fit window, so a hidden main plot
    /// keeps it.</summary>
    private void ZoomExtents_Click(object sender, RoutedEventArgs e)
    {
        foreach (var plot in new[] { MainPlot, NkPlot, DynamicPlot, LineScanPlot, ElementPlot })
            if (plot.Visibility == Visibility.Visible) plot.ZoomExtents();
        if (WaferMapPlot.Visibility == Visibility.Visible) WaferMapPlot.ResetView();
    }

    private void SampleChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not SampleEntry entry) return;
        // A running fit works on these samples' models: a switch would write into them (structure and shared values).
        if (RefusedWhileBusy(fe)) { entry.IsSelected = !entry.IsSelected; return; }   // the chip flipped itself: back

        var samples = _session.Store.Samples;
        bool ctrl = IsCtrlDown();

        if (ctrl)
        {
            // The ToggleButton already flipped this chip; just keep at least one sample selected.
            if (!samples.Any(s => s.IsSelected))
                entry.IsSelected = true;
        }
        else
        {
            // Radio behavior: exactly this chip selected.
            foreach (var s in samples)
                s.IsSelected = ReferenceEquals(s, entry);
        }

        // Active sample (model + single plot) follows the click; if the clicked chip was
        // deselected via Ctrl+Click, fall back to the first selected sample.
        var activeTarget = entry.IsSelected ? entry : samples.FirstOrDefault(s => s.IsSelected);
        if (activeTarget != null)
        {
            int idx = samples.IndexOf(activeTarget);
            if (idx >= 0) _session.SwitchActiveSample(idx);
        }

        // Model curves are made for the selected samples: the new selection gets its own (a view change, not an edit).
        _ = _session.GenerateAsync(recordUndo: false);
        RefreshPlots();
        SyncAllSamplesToggle();
    }

    private static bool IsCtrlDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private Flyout? _busyNote;

    /// <summary>True, with <see cref="AnalysisSession.BusyMessage"/> in a note at <paramref name="anchor"/>, while a fit or
    /// another operation is changing the model: a sample switch, a point selection or a deletion would change the data and
    /// samples under it.</summary>
    private bool RefusedWhileBusy(FrameworkElement anchor)
    {
        if (!_session.IsBusy) return false;
        // One note, shown after the click (or menu) is done with; showing it again (a slider drag refuses every step) only
        // places it again.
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
