using System;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// Factory Setup → Instrument (FS-API): live instrument state and polarizer control over FS-API v2.
/// Refreshes about once a second while shown, and at once when the connection changes.
/// </summary>
public sealed partial class InstrumentApiView : UserControl
{
    private readonly InstrumentApiViewModel _vm = new();
    private DispatcherQueueTimer? _timer;
    private bool _refreshing;

    // The chosen tab, kept while clicking around (the view is rebuilt on every navigation); a running
    // Wavelength Calibration always opens on its tab.
    private static bool _procedureTab;

    public InstrumentApiView()
    {
        InitializeComponent();
        DataContext = _vm;
        ToolTabs.SelectedItem = _procedureTab || Calibration.WavelengthCalProcedure.Current.IsRunning ? ProcedureTab : StatusTab;

        Loaded += (_, _) =>
        {
            AppServices.FsApi.ConnectionStateChanged += OnConnectionStateChanged;
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            AppServices.FsApi.ConnectionStateChanged -= OnConnectionStateChanged;
            _timer?.Stop();
            _timer = null;
        };
    }

    private void OnConnectionStateChanged(object? sender, FsConnectionState state) =>
        DispatcherQueue.TryEnqueue(Refresh);

    private void ToolTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _procedureTab = sender.SelectedItem == ProcedureTab;
        ProcedureView.Visibility = _procedureTab ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        StatusPanel.Visibility = _procedureTab ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        if (!_procedureTab) Refresh();
    }

    // async void: must never let an exception escape (dispatcher UnhandledException).
    private async void Refresh()
    {
        // Skip while a refresh or a polarizer command is in flight (they share the command socket), and while the
        // Status tab is hidden (the procedure owns the instrument then).
        if (_refreshing || _vm.Working || _procedureTab) return;
        _refreshing = true;
        try { await _vm.RefreshAsync(); }
        catch (Exception ex) { AppLog.Error("Instrument (FS-API) view refresh failed", ex); }
        finally { _refreshing = false; }
    }
}
