using System;
using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace FilmSenseStudio.Views;

public sealed partial class DashboardPage : Page
{
    private void CopyResults_Click(object sender, RoutedEventArgs e) => ResultsView.CopyResults();

    private async void Report_Click(object sender, RoutedEventArgs e) => await Dialogs.ReportDialog.ShowForAsync(XamlRoot);

    private const string ChevronLeft = "\uE76B";
    private const string ChevronRight = "\uE76C";
    private const double CollapsedWidth = 40;

    private readonly DashboardViewModel _viewModel = new();

    private double _leftExpandedWidth = 456;
    private double _rightExpandedWidth = 476;
    private bool _leftCollapsed;
    private bool _rightCollapsed;

    // The map tile flips to live "Statistics" while a dynamic scan records. The coordinator exposes
    // IsCapturing but no capture-state-change event, so a light timer polls it (plus the Measured event
    // for instant response on the leading edge). See note in OnCaptureTick.
    private readonly DispatcherQueueTimer _captureTimer;

    // The bottom preview tile shows one of four things. It auto-picks by data context (live scan →
    // Statistics, loaded/simulated dynamic → Dynamic vs-time, map data → Map, nothing → Hardware Status),
    // and the tile's options icon lets the user override. A fresh scan clears the override so live stats
    // always come up; new map or dynamic data covers a picked Hardware Status; moving the stage by hand
    // brings Hardware Status back to show where it is.
    private enum PreviewMode { Map, Stats, Dynamic, Hardware }
    private PreviewMode? _userPreviewMode;                     // explicit pick from the options menu; null = auto
    private PreviewMode _previewMode = PreviewMode.Hardware;   // current effective mode
    private Data.MapData? _lastMap;                            // new data (another map, a dynamic series) covers Hardware Status
    private bool _hadDynamicData;
    private bool _wasCapturing;                                // the tile's pick resets once per run (its rising edge)

    public DashboardPage()
    {
        InitializeComponent();

        // Keep the page (and its instrument connection / view models) alive across navigation.
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        MeasurementView.DataContext = _viewModel.Measurement;
        LeftTitle.DataContext = _viewModel.Measurement;   // header: address + connection dot
        InitActivePanelHighlight();
        InitAutoLayout();
        ResultsView.DataContext = _viewModel.Results;
        // AnalysisView manages its own LayerStackViewModel internally.

        // Map mode's Large view takes the graph window until it is closed.
        var map = _viewModel.Measurement.Map;
        CameraStageView.DataContext = map;
        map.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ViewModels.MapMeasurementViewModel.CameraInGraphs)) return;
            bool camera = map.CameraInGraphs;
            CameraStageView.Visibility = camera ? Visibility.Visible : Visibility.Collapsed;
            GraphsView.Visibility = camera ? Visibility.Collapsed : Visibility.Visible;
            GraphsTitle.Text = camera ? "Camera & Stage" : "Graphs";
        };

        // Moving the stage by hand brings Hardware Status to the front, where its position shows.
        HardwareStatusView.DataContext = _viewModel.Hardware;
        map.StageMoveStarted += (_, _) =>
        {
            _userPreviewMode = PreviewMode.Hardware;
            SetPreviewMode(ResolvePreviewMode(AppServices.Measurement.IsCapturing));
        };

        // A scan STOP raises no event (EndDynamicCapture just clears IsCapturing), so poll to catch
        // the trailing edge and revert to Map Preview.
        _captureTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _captureTimer.Interval = TimeSpan.FromMilliseconds(400);
        _captureTimer.Tick += OnCaptureTick;

        // The page is cached: it loads again on every return to it, so the subscriptions Unloaded removes are made here.
        Loaded += (_, _) =>
        {
            // Measured fires on each dynamic point (capturing) - immediate flip into Statistics mode.
            AppServices.Measurement.Measured += OnMeasured;

            // Loading / simulating dynamic (or map) data switches the preview tile immediately rather than
            // waiting up to one poll interval. ApplyCaptureState is idempotent + cheap, so per-point churn is fine.
            AppServices.Analysis.MeasuredChanged += OnAnalysisDataChanged;
            AppServices.Analysis.DynamicResultsChanged += OnAnalysisDataChanged;
            AppServices.Analysis.MapChanged += OnAnalysisDataChanged;

            // The tile-header parameter dropdown (Dynamic mode) is driven by the preview panel's list.
            DynamicPreviewView.ParametersChanged += OnPreviewParametersChanged;

            _captureTimer.Start();
            ApplyCaptureState();
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.ResultsPanel, ResultsCard);
        };
        Unloaded += (_, _) =>
        {
            _captureTimer.Stop();
            _viewModel.Hardware.SetShown(false);
            AppServices.Measurement.Measured -= OnMeasured;
            AppServices.Analysis.MeasuredChanged -= OnAnalysisDataChanged;
            AppServices.Analysis.DynamicResultsChanged -= OnAnalysisDataChanged;
            AppServices.Analysis.MapChanged -= OnAnalysisDataChanged;
            DynamicPreviewView.ParametersChanged -= OnPreviewParametersChanged;
            TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.ResultsPanel);
        };
    }

    private void OnAnalysisDataChanged(object sender, EventArgs e) => DispatcherQueue.TryEnqueue(ApplyCaptureState);

    private void OnPreviewParametersChanged(object sender, EventArgs e) => DispatcherQueue.TryEnqueue(SyncDynamicParamCombo);

    private bool _syncingParamCombo;

    /// <summary>Mirrors the preview panel's parameter list + current selection into the header dropdown.</summary>
    private void SyncDynamicParamCombo()
    {
        var pars = DynamicPreviewView.Parameters;
        _syncingParamCombo = true;
        try
        {
            bool same = DynamicParamCombo.Items.Count == pars.Count;
            if (same)
                for (int i = 0; i < pars.Count; i++)
                    if ((string)DynamicParamCombo.Items[i] != pars[i]) { same = false; break; }
            if (!same)
            {
                DynamicParamCombo.Items.Clear();
                foreach (var p in pars) DynamicParamCombo.Items.Add(p);
            }

            int idx = -1;
            for (int i = 0; i < pars.Count; i++)
                if (pars[i] == DynamicPreviewView.SelectedParameter) { idx = i; break; }
            if (idx >= 0) DynamicParamCombo.SelectedIndex = idx;
            else if (DynamicParamCombo.Items.Count > 0) DynamicParamCombo.SelectedIndex = 0;
        }
        finally { _syncingParamCombo = false; }
    }

    private void DynamicParamCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingParamCombo) return;
        if (DynamicParamCombo.SelectedItem is string s) DynamicPreviewView.SelectedParameter = s;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string tutorialId && !string.IsNullOrWhiteSpace(tutorialId))
            StartTutorial(tutorialId);
    }

    /// <summary>Starts (or restarts) an in-app tutorial coach on this dashboard.</summary>
    public void StartTutorial(string tutorialId) => CoachHost.RequestStart(tutorialId);

    private void OnMeasured(object? sender, System.Collections.Generic.IReadOnlyList<FsParameter> e)
        => DispatcherQueue.TryEnqueue(ApplyCaptureState);

    private void OnCaptureTick(DispatcherQueueTimer sender, object args) => ApplyCaptureState();

    /// <summary>Re-resolves which of Map / Statistics / Dynamic / Hardware Status the preview tile shows. Called on
    /// the capture timer + on each measured point. A fresh scan clears any manual override so the live plot vs time
    /// comes up (a pick made during the run sticks); a new map (a map run starting, a map file) or dynamic series
    /// covers a picked Hardware Status.</summary>
    private void ApplyCaptureState()
    {
        bool capturing = AppServices.Measurement.IsCapturing;
        if (capturing && !_wasCapturing) _userPreviewMode = null;   // a fresh run starts on its live view
        _wasCapturing = capturing;

        var map = AppServices.Analysis.CurrentMap;
        bool dynamicData = AppServices.Analysis.DynamicPointCount > 1;
        if (_userPreviewMode == PreviewMode.Hardware
            && ((map != null && !ReferenceEquals(map, _lastMap)) || (dynamicData && !_hadDynamicData)))
            _userPreviewMode = null;
        _lastMap = map;
        _hadDynamicData = dynamicData;

        SetPreviewMode(ResolvePreviewMode(capturing));
    }

    /// <summary>Honors an explicit user pick while its data still exists; otherwise auto-picks by context:
    /// live scan → Dynamic (the plot vs time; the spectrum stays on the main graph), loaded/simulated dynamic →
    /// Dynamic, map → Map, else Hardware Status. Statistics is a pick from the tile menu.</summary>
    private PreviewMode ResolvePreviewMode(bool capturing)
    {
        if (_userPreviewMode is { } picked && ModeAvailable(picked, capturing)) return picked;
        if (capturing || AppServices.Measurement.IsLoadingRun) return PreviewMode.Dynamic;   // the run, until Stop has loaded it
        if (AppServices.Analysis.DynamicPointCount > 1) return PreviewMode.Dynamic;   // loaded / simulated series
        if (AppServices.Analysis.CurrentMap != null) return PreviewMode.Map;
        return PreviewMode.Hardware;
    }

    private static bool ModeAvailable(PreviewMode m, bool capturing) => m switch
    {
        PreviewMode.Stats => capturing || AppServices.Measurement.Dynamic.Count > 0,
        PreviewMode.Dynamic => capturing || AppServices.Measurement.IsLoadingRun
            || AppServices.Analysis.DynamicPointCount > 1 || AppServices.Measurement.Dynamic.Count > 0,
        PreviewMode.Map => AppServices.Analysis.CurrentMap != null,
        _ => true,
    };

    private void SetPreviewMode(PreviewMode m)
    {
        bool wasDynamic = _previewMode == PreviewMode.Dynamic;
        _previewMode = m;
        MapPreviewView.Visibility = m == PreviewMode.Map ? Visibility.Visible : Visibility.Collapsed;
        StatisticsView.Visibility = m == PreviewMode.Stats ? Visibility.Visible : Visibility.Collapsed;
        DynamicPreviewView.Visibility = m == PreviewMode.Dynamic ? Visibility.Visible : Visibility.Collapsed;
        HardwareStatusView.Visibility = m == PreviewMode.Hardware ? Visibility.Visible : Visibility.Collapsed;
        _viewModel.Hardware.SetShown(m == PreviewMode.Hardware && IsLoaded);
        // Paint the dynamic canvas the moment it's revealed (it draws nothing while collapsed / zero-size).
        if (m == PreviewMode.Dynamic && !wasDynamic) DynamicPreviewView.RefreshNow();

        // The vs-time parameter dropdown belongs to Dynamic mode only.
        DynamicParamCombo.Visibility = m == PreviewMode.Dynamic ? Visibility.Visible : Visibility.Collapsed;
        if (m == PreviewMode.Dynamic) SyncDynamicParamCombo();
        MapTileTitle.Text = m switch
        {
            PreviewMode.Stats => "Statistics",
            PreviewMode.Dynamic => "Dynamic",
            PreviewMode.Hardware => "Hardware Status",
            _ => "Map Preview",
        };

        // Reflect current selection + which modes are choosable in the options menu.
        bool capturing = AppServices.Measurement.IsCapturing;
        PreviewModeMap.IsChecked = m == PreviewMode.Map;
        PreviewModeStats.IsChecked = m == PreviewMode.Stats;
        PreviewModeDynamic.IsChecked = m == PreviewMode.Dynamic;
        PreviewModeHardware.IsChecked = m == PreviewMode.Hardware;
        PreviewModeMap.IsEnabled = ModeAvailable(PreviewMode.Map, capturing);
        PreviewModeStats.IsEnabled = ModeAvailable(PreviewMode.Stats, capturing);
        PreviewModeDynamic.IsEnabled = ModeAvailable(PreviewMode.Dynamic, capturing);
    }

    /// <summary>Options-menu pick: sets an explicit preview mode that sticks until the data context changes
    /// (a fresh scan) or the user picks again.</summary>
    private void PreviewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioMenuFlyoutItem item || item.Tag is not string tag) return;
        _userPreviewMode = tag switch
        {
            "Stats" => PreviewMode.Stats,
            "Dynamic" => PreviewMode.Dynamic,
            "Map" => PreviewMode.Map,
            "Hardware" => PreviewMode.Hardware,
            _ => null,
        };
        SetPreviewMode(ResolvePreviewMode(AppServices.Measurement.IsCapturing));
    }

    // ---- Panel sizes for the screen -----------------------------------------------------------------
    // Until the user drags a splitter or folds a panel, the columns follow the window: the Analysis column is never
    // narrower than its toolbar, the graph gets a good width next, and the Instrument column gives way (narrower,
    // then folded to its rail on small screens). The results strip takes about a third of the height.

    private const double LeftPreferred = 456, LeftMinimum = 340, RightPreferred = 476;
    private const double GraphGood = 640, GraphMinimum = 480;
    private bool _userSized;

    private void InitAutoLayout()
    {
        DashboardGrid.SizeChanged += (_, _) => AutoLayout();
        AnalysisView.SizeChanged += (_, _) => KeepToolbarVisible();
        foreach (var splitter in new UIElement[] { LeftSplitter, RightSplitter, ResultsSplitter })
            splitter.AddHandler(PointerPressedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => _userSized = true), handledEventsToo: true);
    }

    /// <summary>The Analysis column's width for the whole toolbar (panel + the card's border).</summary>
    private double AnalysisNeed => AnalysisView.RequiredWidth is > 0 and var w ? w + 2 : 0;

    private void KeepToolbarVisible()
    {
        if (_rightCollapsed) return;
        double need = AnalysisNeed;
        if (need <= 0) return;
        RightColumn.MinWidth = need;   // a dragged splitter can't hide toolbar buttons either
        if (RightColumn.ActualWidth < need - 0.5) RightColumn.Width = new GridLength(need);
    }

    private void AutoLayout()
    {
        KeepToolbarVisible();
        if (_userSized || DashboardGrid.ActualWidth <= 0) return;

        var pad = DashboardGrid.Padding;
        double columns = DashboardGrid.ActualWidth - pad.Left - pad.Right - LeftSplitter.ActualWidth - RightSplitter.ActualWidth;
        double right = _rightCollapsed ? CollapsedWidth : Math.Max(RightPreferred, AnalysisNeed);
        if (!_rightCollapsed) RightColumn.Width = new GridLength(right);

        double spare = columns - right;
        if (spare - LeftPreferred >= GraphGood)
        {
            SetLeftCollapsed(false);
            LeftColumn.Width = new GridLength(LeftPreferred);
        }
        else if (spare - LeftMinimum >= GraphMinimum)
        {
            SetLeftCollapsed(false);
            LeftColumn.Width = new GridLength(Math.Max(LeftMinimum, spare - GraphGood));
        }
        else
        {
            SetLeftCollapsed(true);
        }

        double height = DashboardGrid.ActualHeight - pad.Top - pad.Bottom - ResultsSplitter.ActualHeight;
        if (height > 0) ResultsRow.Height = new GridLength(Math.Clamp(Math.Round(height * 0.36), 220, 300));
    }

    private void ToggleLeft_Click(object sender, RoutedEventArgs e)
    {
        _userSized = true;
        SetLeftCollapsed(!_leftCollapsed);
    }

    private void SetLeftCollapsed(bool collapsed)
    {
        if (collapsed == _leftCollapsed) return;
        _leftCollapsed = collapsed;

        if (_leftCollapsed)
        {
            _leftExpandedWidth = LeftColumn.ActualWidth > CollapsedWidth ? LeftColumn.ActualWidth : _leftExpandedWidth;
            LeftColumn.Width = new GridLength(CollapsedWidth);
            MeasurementView.Visibility = Visibility.Collapsed;
            LeftTitle.Visibility = Visibility.Collapsed;
            LeftCollapseIcon.Glyph = ChevronRight;
        }
        else
        {
            LeftColumn.Width = new GridLength(_leftExpandedWidth);
            MeasurementView.Visibility = Visibility.Visible;
            LeftTitle.Visibility = Visibility.Visible;
            LeftCollapseIcon.Glyph = ChevronLeft;
        }
    }

    private void ToggleRight_Click(object sender, RoutedEventArgs e)
    {
        _userSized = true;
        _rightCollapsed = !_rightCollapsed;

        if (_rightCollapsed)
        {
            _rightExpandedWidth = RightColumn.ActualWidth > CollapsedWidth ? RightColumn.ActualWidth : _rightExpandedWidth;
            RightColumn.MinWidth = CollapsedWidth;
            RightColumn.Width = new GridLength(CollapsedWidth);
            AnalysisView.Visibility = Visibility.Collapsed;
            RightTitle.Visibility = Visibility.Collapsed;
            RightCollapseIcon.Glyph = ChevronLeft;
        }
        else
        {
            RightColumn.Width = new GridLength(_rightExpandedWidth);
            AnalysisView.Visibility = Visibility.Visible;
            RightTitle.Visibility = Visibility.Visible;
            RightCollapseIcon.Glyph = ChevronRight;
        }
    }

    // ---- Active panel highlight ---------------------------------------------------------------
    // The panel the user is working in (last clicked, or focused via the keyboard) gets a slightly
    // lighter background (ActivePanelBackgroundBrush) so it is easy to see which panel has the action.

    private Border[] _panelCards = Array.Empty<Border>();
    private Border? _activeCard;

    private void InitActivePanelHighlight()
    {
        _panelCards = new[] { InstrumentCard, GraphsCard, ResultsCard, MapPreviewCard, AnalysisCard };
        foreach (var card in _panelCards)
        {
            var c = card;
            // handledEventsToo: buttons, plots and text boxes mark the press handled.
            c.AddHandler(PointerPressedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => SetActiveCard(c)), handledEventsToo: true);
            c.GotFocus += (_, _) => SetActiveCard(c);
        }
        ActualThemeChanged += (_, _) => { if (_activeCard is { } a) a.Background = ActivePanelBrush(a); };
    }

    private void SetActiveCard(Border card)
    {
        if (ReferenceEquals(_activeCard, card)) return;
        _activeCard?.ClearValue(Border.BackgroundProperty);   // back to PanelCardStyle's background
        _activeCard = card;
        card.Background = ActivePanelBrush(card);
    }

    // From the theme dictionary of the CARD's theme: Application.Current.Resources[key] follows Windows' light/dark
    // setting, so on a Light-mode PC the dark app got the Light highlight (solid white) and the panel turned white.
    private static Microsoft.UI.Xaml.Media.Brush ActivePanelBrush(FrameworkElement card)
    {
        const string key = "ActivePanelBackgroundBrush";
        string theme = card.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (var d in Application.Current.Resources.MergedDictionaries)
            if (d.ThemeDictionaries.TryGetValue(theme, out var t) && t is ResourceDictionary td && td.TryGetValue(key, out var b))
                return (Microsoft.UI.Xaml.Media.Brush)b;
        return (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key];
    }
}
