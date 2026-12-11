using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FilmSenseStudio.Views;

public sealed partial class ShellPage : Page
{
    private readonly NavigationService _navigation;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherTimer _clockTimer;
    private object? _simHeader;     // the flyout's Simulation header (from the XAML), shown while it can switch
    private bool _fillingFlyout;    // ConnFlyout_Opening sets the toggles: their Toggled isn't the user's

    public ShellPage()
    {
        InitializeComponent();

        // A build that trusts no license key (every release before launch step L1) can't activate anything, so it shows
        // no License item (nor the Options card or the status-bar line), and the pane is as it was before licensing.
        if (!LicensingService.HasLicensing) NavView.FooterMenuItems.Remove(LicenseNavItem);

        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _navigation = new NavigationService(ContentFrame);
        // A page that fails to open: the log gets the cause, not an opaque COMException out of Navigate (which then
        // returns false, and NavView_SelectionChanged puts the rail back on the page still showing).
        ContentFrame.NavigationFailed += (_, e) =>
        {
            AppLog.Error($"Navigation to {e.SourcePageType?.FullName} failed", e.Exception);
            e.Handled = true;
        };

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => ClockText.Text = DateTime.Now.ToString("HH:mm:ss");

        AppServices.FsApi.ConnectionStateChanged += OnConnectionStateChanged;
        AppServices.FsApi.ControlStateChanged += OnControlStateChanged;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SetupNavigator.WizardRequested += OnWizardRequested;
        TutorialNavigator.TutorialRequested += OnTutorialRequested;
        TutorialBuilderBridge.Changed += OnBuilderBridgeChanged;
        ViewModels.PlotStudioState.OpenRequested += OnPlotStudioRequested;
        FactorySetupSettings.Current.Changed += OnFactorySetupSettingsChanged;
        ApplyFactorySetupVisibility();
        LicenseUi.LicensePageRequested += OpenLicensePage;
        if (LicensingService.Current is { } licensing) licensing.Changed += OnLicensingChanged;
        UpdateLicenseIndicators();

        if (SetupSettings.Current.ShowWizardOnStartup && !SetupSettings.Current.HasCompletedSetup)
        {
            _navigation.Navigate(typeof(SetupWizardPage));
        }
        else if (FactorySetupSettings.Current.ModeEnabled && FactorySetupSettings.Current.OpenOnStartup)
        {
            // Select the nav item (not Navigate directly) so the rail highlight overrides the
            // Dashboard item's hardcoded IsSelected and SelectionChanged performs the navigation.
            NavView.SelectedItem = FactorySetupNavItem;
        }
        else
        {
            _navigation.Navigate(typeof(DashboardPage));
        }

#if HAS_UNO
        QueueCompactItemFix();
        NavView.PaneClosed += (_, _) => QueueCompactItemFix();
#endif

        ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        _clockTimer.Start();
        UpdateConnectionStatus(AppServices.FsApi.ConnectionState);

        // Auto-connect to the last-used instrument on startup (if enabled and not in simulation). Only the primary
        // instance does: a second copy must not fight the first over the instrument's single FS-API session (SingleInstance).
        // A factory-first launch (Factory Setup opens on startup) doesn't either, as MeasurementViewModel: the persisted
        // address is a competing unit there, and the technician connects explicitly from the Factory screen.
        var s = InstrumentSettings.Current;
        bool factoryFirst = FactorySetupSettings.Current.ModeEnabled && FactorySetupSettings.Current.OpenOnStartup;
        if (s.AutoConnect && !s.UseSimulation && SingleInstance.IsPrimary && !factoryFirst && !string.IsNullOrWhiteSpace(s.Address)
            && AppServices.FsApi.ConnectionState == FsConnectionState.Disconnected)
        {
            _ = TryConnectAsync(s.Address);
        }
    }

    // ---- global instrument connection control (status bar) ----------------

    private async System.Threading.Tasks.Task TryConnectAsync(string? address)
    {
        address = (address ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(address)) return;
        // The typed address is kept, whether it connects or not: the next Connect, here or on the Measure panel, and
        // the next start dial it again (the status line names the instrument dialed).
        InstrumentSettings.Current.Address = address;
        UpdateConnectionStatus(FsConnectionState.Connecting, host: address);
        try { await AppServices.FsApi.ConnectAsync(address); }
        catch { /* state-change event drives the UI; ConnectAsync logs the detail */ }
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
        => _ = TryConnectAsync(InstrumentSettings.Current.Address);

    private void GearConnect_Click(object sender, RoutedEventArgs e)
    {
        ConnFlyout?.Hide();
        _ = TryConnectAsync(AddressBox.Text);
    }

    private async void GearDisconnect_Click(object sender, RoutedEventArgs e)
    {
        ConnFlyout?.Hide();
        // A Real Time run stops through its own Stop (its points are fetched and logged), live alignment stops, then
        // the connection closes: the instrument isn't left acquiring with no client.
        try { await App.DisconnectInstrumentAsync(); }
        catch (Exception ex) { AppLog.Error("Disconnect failed", ex); }
    }

    private void AutoConnectToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_fillingFlyout) return;
        InstrumentSettings.Current.AutoConnect = AutoConnectToggle.IsOn;
    }

    private async void SimToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_fillingFlyout) return;
        try
        {
            // Saved, then switched (it disconnects the instrument); refused if a run started since the flyout opened.
            if (!await App.SwitchSimulationAsync(SimToggle.IsOn))
            {
                _fillingFlyout = true;
                try { SimToggle.IsOn = AppServices.Instrument.UseSimulation; }
                finally { _fillingFlyout = false; }
            }
        }
        catch (Exception ex) { AppLog.Error("Switching the simulation failed", ex); }
        UpdateConnectionStatus(AppServices.FsApi.ConnectionState);
    }

    // Filled each time the flyout opens: the address (the last one typed), and the backend that is live, not the saved
    // choice. The fill isn't a user's flip: a saved choice that differed used to switch the backend here, disconnecting
    // the instrument in the middle of a run.
    private void ConnFlyout_Opening(object? sender, object e)
    {
        _fillingFlyout = true;
        try
        {
            AddressBox.Text = InstrumentSettings.Current.Address;
            AutoConnectToggle.IsOn = InstrumentSettings.Current.AutoConnect;
            SimToggle.IsOn = AppServices.Instrument.UseSimulation;
        }
        finally { _fillingFlyout = false; }
        // Switching disconnects the instrument: not while it connects, nor while a measurement, map, Mueller run or calibration
        // runs on it.
        bool canSwitch = App.CanSwitchSimulation;
        _simHeader ??= SimToggle.Header;
        SimToggle.IsEnabled = canSwitch;
        SimToggle.Header = canSwitch ? _simHeader : "Simulation mode: wait for the connection or stop the run to switch";
    }

    /// <summary>The address box has the keyboard, its text selected: type the IP, then Enter connects.</summary>
    private void ConnFlyout_Opened(object? sender, object e)
    {
        AddressBox.Focus(FocusState.Programmatic);
        AddressBox.SelectAll();
    }

    private void AddressBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        GearConnect_Click(sender, e);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _clockTimer.Stop();
        AppServices.FsApi.ConnectionStateChanged -= OnConnectionStateChanged;
        AppServices.FsApi.ControlStateChanged -= OnControlStateChanged;
        SetupNavigator.WizardRequested -= OnWizardRequested;
        TutorialNavigator.TutorialRequested -= OnTutorialRequested;
        TutorialBuilderBridge.Changed -= OnBuilderBridgeChanged;
        ViewModels.PlotStudioState.OpenRequested -= OnPlotStudioRequested;
        FactorySetupSettings.Current.Changed -= OnFactorySetupSettingsChanged;
        LicenseUi.LicensePageRequested -= OpenLicensePage;
        if (LicensingService.Current is { } licensing) licensing.Changed -= OnLicensingChanged;
    }

    // ---- licensing: the nav dot and the status bar (licensing spec §8.12) ---------

    // raised on the UI thread
    private void OnLicensingChanged(object? sender, EventArgs e) => UpdateLicenseIndicators();

    /// <summary>The License item's dot (a notice, a term warning, a deactivation Film Sense hasn't got) and the status
    /// bar's line (a notice, a term warning, or the reason once the license stopped in this session; never a failed
    /// check). Neither shows in a build that trusts no license key (<see cref="LicensingService.HasLicensing"/>).</summary>
    private void UpdateLicenseIndicators()
    {
        var view = LicensingService.HasLicensing ? LicensingService.Current?.View : null;
        // without a trusted key the License item was removed before it loaded, and the Uno build never sets its dot's field
        if (LicenseDot != null) LicenseDot.Visibility = view?.Attention == true ? Visibility.Visible : Visibility.Collapsed;
        string? text = view?.StatusBarText;
        LicenseStatusText.Text = text ?? string.Empty;
        ToolTipService.SetToolTip(LicenseStatusButton, text);
        LicenseStatusButton.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LicenseStatusButton_Click(object sender, RoutedEventArgs e) => OpenLicensePage();

    /// <summary>Shows the License page (the status bar's line, the Options card).</summary>
    private void OpenLicensePage()
    {
        if (!LicensingService.HasLicensing) return;
        if (!ReferenceEquals(NavView.SelectedItem, LicenseNavItem))
            NavView.SelectedItem = LicenseNavItem;   // SelectionChanged navigates
        else
            _navigation.Navigate(typeof(LicensePage));
    }

    // Changed fires on the UI thread (the Options toggles run there).
    private void OnFactorySetupSettingsChanged(object? sender, EventArgs e) => ApplyFactorySetupVisibility();

    private void ApplyFactorySetupVisibility()
    {
#if HAS_UNO
        const bool enabled = false;   // Factory Setup (StellarNet wavelength calibration, production tools) is Windows-only
#else
        bool enabled = FactorySetupSettings.Current.ModeEnabled;
#endif
        FactorySetupNavItem.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        // If the mode is switched OFF while the Factory Setup page is showing, return home.
        if (!enabled && ContentFrame.Content is FactorySetupPage)
        {
            NavigateToDashboardItem();
            _navigation.Navigate(typeof(DashboardPage));
        }
    }

    private void OnWizardRequested() => _navigation.Navigate(typeof(SetupWizardPage));

    /// <summary>Tutorial Builder asked for target capture or a preview: both need the Dashboard
    /// (its coach host consumes the pending request once loaded).</summary>
    private void OnBuilderBridgeChanged()
    {
        if (!TutorialBuilderBridge.CapturePending
            && TutorialBuilderBridge.PreviewPending is null
            && TutorialBuilderBridge.PreviewStep is null)
            return;
        if (ContentFrame.Content is DashboardPage) return;
        NavigateToDashboardItem();
        _navigation.Navigate(typeof(DashboardPage));
    }

    private void NavigateToDashboardItem()
    {
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is NavigationViewItem item && item.Tag as string == "dashboard")
            {
                NavView.SelectedItem = item;
                break;
            }
        }
    }

    private void OnTutorialRequested(string tutorialId)
    {
        // Prefer Dashboard so coach tips can target Analysis / Graphs / Results.
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is NavigationViewItem item && item.Tag as string == "dashboard")
            {
                NavView.SelectedItem = item;
                break;
            }
        }

        if (ContentFrame.Content is DashboardPage dash)
        {
            dash.StartTutorial(tutorialId);
            return;
        }

        _navigation.Navigate(typeof(DashboardPage), tutorialId);
    }

    /// <summary>"Add to Plot Studio" (from any plot) asks the shell to show the Plot Studio page.</summary>
    private void OnPlotStudioRequested()
    {
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is NavigationViewItem item && item.Tag as string == "plotstudio")
            {
                if (!ReferenceEquals(NavView.SelectedItem, item))
                    NavView.SelectedItem = item;
                break;
            }
        }
    }

#if HAS_UNO
    /// <summary>
    /// macOS (Uno): the selected item can keep the 14 px right margin its content grid reserves for the expand
    /// chevron, although the closed compact pane shows icons only. The grid's slot is then 26 px wide and its layout
    /// clip cut off the Home icon's right stroke until the pointer passed over it. Each item gets the closed-compact
    /// state WinUI gives it (no margin) whenever the pane is closed.
    /// </summary>
    private void QueueCompactItemFix() => _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (NavView.DisplayMode != NavigationViewDisplayMode.Compact || NavView.IsPaneOpen) return;
        foreach (var item in NavView.MenuItems.Concat(NavView.FooterMenuItems).OfType<NavigationViewItem>())
            if (FindDescendant<Microsoft.UI.Xaml.Controls.Primitives.NavigationViewItemPresenter>(item) is { } presenter)
                VisualStateManager.GoToState(presenter, "ClosedCompactAndTopLevelItem", false);
    });

    private static T? FindDescendant<T>(DependencyObject node) where T : class
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T t) return t;
            if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }
#endif

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
#if HAS_UNO
        QueueCompactItemFix();
#endif
        // Settings merged into Options (the nav settings gear is hidden).
        if (args.SelectedItem is not NavigationViewItem item) return;
        var page = PageFor(item.Tag);
        // A page that failed to open (logged) leaves the rail on the page still showing, not on the item clicked.
        if (!_navigation.Navigate(page) && ContentFrame.Content is { } shown && shown.GetType() != page)
            _dispatcher.TryEnqueue(() => SelectNavItemFor(shown.GetType()));
    }

    private static Type PageFor(object? tag) => tag switch
    {
        "options" => typeof(OptionsPage),
        "plotstudio" => typeof(PlotStudioPage),
        "dataexport" => typeof(DataExportPage),
        "factorysetup" => typeof(FactorySetupPage),
        "license" => typeof(LicensePage),
        _ => typeof(DashboardPage),
    };

    /// <summary>Selects the rail item of <paramref name="page"/> (a page without one, such as the setup wizard, selects none).</summary>
    private void SelectNavItemFor(Type page)
    {
        var item = NavView.MenuItems.Concat(NavView.FooterMenuItems).OfType<NavigationViewItem>()
            .FirstOrDefault(i => PageFor(i.Tag) == page);
        if (item != null && !ReferenceEquals(NavView.SelectedItem, item)) NavView.SelectedItem = item;
    }

    // A new state comes before the connect handshake has settled control: control shows once it has (ControlStateChanged).
    private void OnConnectionStateChanged(object? sender, FsConnectionState state)
    {
        if (_dispatcher.HasThreadAccess)
        {
            UpdateConnectionStatus(state, showControl: false);
        }
        else
        {
            _dispatcher.TryEnqueue(() => UpdateConnectionStatus(state, showControl: false));
        }
    }

    private void OnControlStateChanged(object? sender, EventArgs e)
        => _dispatcher.TryEnqueue(() => UpdateConnectionStatus(AppServices.FsApi.ConnectionState));

    /// <param name="host">The instrument being dialed, before the client has taken it on; else the client's own (a
    /// reconnect dials the one that dropped, which the saved address may not name).</param>
    private void UpdateConnectionStatus(FsConnectionState state, bool showControl = true, string? host = null)
    {
        var api = AppServices.FsApi;
        bool simulation = AppServices.Instrument.UseSimulation;
        var orange = Color.FromArgb(255, 230, 145, 56);

        string addr = host ?? api.Host;
        (string text, Color color) = state switch
        {
            FsConnectionState.Connected when simulation => ("Simulation", orange),
            FsConnectionState.Connected => (string.IsNullOrWhiteSpace(addr) ? "Connected" : $"Connected · {addr}", Color.FromArgb(255, 63, 185, 80)),
            FsConnectionState.Connecting when simulation || string.IsNullOrWhiteSpace(addr) => ("Connecting…", Color.FromArgb(255, 227, 179, 65)),
            FsConnectionState.Connecting => ($"Connecting to {addr}…", Color.FromArgb(255, 227, 179, 65)),
            FsConnectionState.Error => (string.IsNullOrEmpty(api.LastConnectError) ? $"Connection error · {addr}" : $"{addr}: {api.LastConnectError}",
                Color.FromArgb(255, 248, 81, 73)),
            _ => ("Disconnected", Color.FromArgb(255, 139, 148, 158)),
        };

        // Control (firmware 9.10): the lock and "In control", or why the connection isn't protected.
        bool locked = false;
        string? tip = state == FsConnectionState.Error ? text : null;
        if (state == FsConnectionState.Connected && !simulation && showControl)
        {
            if (api.HoldsControl)
            {
                locked = true;
                text += " · In control";
                tip = ViewModels.MeasurementViewModel.ProtectedToolTip;
            }
            else if (!api.ControlSupported)
            {
                text += " · Not protected (needs firmware 9.10 or later)";
                tip = text;
            }
        }
        ControlLockIcon.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(StatusText, tip);
        ToolTipService.SetToolTip(ControlLockIcon, tip);

        StatusText.Text = text;
        StatusDot.Fill = new SolidColorBrush(color);

        // Show the prominent Connect button only when there's nothing connected (and not while a
        // connection attempt is in flight). Simulation counts as "connected" — no Connect needed.
        bool showConnect = state is FsConnectionState.Disconnected or FsConnectionState.Error;
        if (ConnectButton != null)
            ConnectButton.Visibility = showConnect ? Visibility.Visible : Visibility.Collapsed;
    }
}
