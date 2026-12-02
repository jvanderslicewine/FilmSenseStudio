using System.Linq;
using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

public sealed partial class OptionsPage : Page
{
    // While the page shows: the Simulation toggle follows a run ending (and the status bar's toggle).
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _simulationTimer;

    public OptionsPage()
    {
        InitializeComponent();
        DataContext = new OptionsViewModel();
#if HAS_UNO
        // Factory Setup (production tools) is Windows-only.
        FactorySetupHeader.Visibility = FactorySetupModeCard.Visibility = FactorySetupStartupCard.Visibility = Visibility.Collapsed;
#endif
        // a build that trusts no license key (every release before launch step L1) has no License page to open
        if (!Services.LicensingService.HasLicensing) LicensingHeader.Visibility = LicenseCard.Visibility = Visibility.Collapsed;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshTutorials();
        // the License card says how this computer stands (a notice first); the License page has the rest
        if (Services.LicensingService.HasLicensing && Services.LicensingService.Current?.View is { } license) LicenseCard.Description = license.Notice?.Text ?? license.Status.Text;
        // PasswordBox has no two-way binding; seed from the credential locker once.
        AnthropicKeyBox.Password = AiSettings.Current.AnthropicApiKey;
        OpenAiKeyBox.Password = AiSettings.Current.OpenAiApiKey;
        (DataContext as OptionsViewModel)?.RefreshAiGlass();   // the AI's prompt may have set it since

        // App-wide events, only while the page shows: each visit builds a new page, and a handler left on them kept the
        // old one alive.
        TutorialProgressStore.Current.Changed -= OnTutorialsChanged;
        TutorialProgressStore.Current.Changed += OnTutorialsChanged;
        TutorialRegistry.Changed -= OnTutorialsChanged;
        TutorialRegistry.Changed += OnTutorialsChanged;

        if (_simulationTimer is null)
        {
            _simulationTimer = DispatcherQueue.CreateTimer();
            _simulationTimer.Interval = System.TimeSpan.FromSeconds(1);
            _simulationTimer.Tick += (_, _) => (DataContext as OptionsViewModel)?.RefreshSimulation();
        }
        _simulationTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        TutorialProgressStore.Current.Changed -= OnTutorialsChanged;
        TutorialRegistry.Changed -= OnTutorialsChanged;
        _simulationTimer?.Stop();
    }

    private void OnTutorialsChanged(object? sender, System.EventArgs e) => DispatcherQueue.TryEnqueue(RefreshTutorials);

    // ---- Appearance: a theme change applies fully after a restart --------

    private async void RestartNow_Click(object sender, RoutedEventArgs e)
    {
        // Closing ends a run without fetching or logging it: not while one goes on.
        if (!App.CanSwitchSimulation)
        {
            await ShowMessageAsync("Restart", "Wait for the connection, or stop the measurement, map or calibration first.");
            return;
        }
        if (!MainWindow.Restart())
            await ShowMessageAsync("Restart", "FS Studio couldn't restart itself. Close it and open it again.");
    }

    // ---- Measurement history recycle bin ---------------------------------

    private MeasurementLogViewModel? Bin => (DataContext as OptionsViewModel)?.RecycleBin;

    private void BinFlyout_Opening(object sender, object e) => Bin?.ReloadBin();   // also purges anything past the retention period

    private void BinRestore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MeasurementLogItem item) Bin?.Restore(item);
    }

    private async void BinDeleteForever_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MeasurementLogItem item || Bin is not { } bin) return;
        if (await ConfirmDeleteAsync("Delete permanently?", $"Delete “{item.Title}” for good? This can't be undone."))
            bin.DeletePermanently(item);
    }

    private async void EmptyBin_Click(object sender, RoutedEventArgs e)
    {
        if (Bin is not { } bin || bin.BinItems.Count == 0) return;
        int n = bin.BinItems.Count;
        if (await ConfirmDeleteAsync("Empty the recycle bin?",
                $"Delete {n} measurement{(n == 1 ? "" : "s")} for good (a map's camera images too)? This can't be undone."))
            bin.EmptyBin();
    }

    /// <summary>A permanent delete asks first (the flyout closes for the question).</summary>
    private async System.Threading.Tasks.Task<bool> ConfirmDeleteAsync(string title, string text)
    {
        BinFlyout.Hide();
        try
        {
            return await new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            }.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (System.Exception ex)
        {
            AppLog.Error("Recycle bin: the confirmation didn't show", ex);
            return false;
        }
    }

    // ---- AI fit: the default glass substrate ------------------------------

    private async void AiGlassChoose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.MaterialLibraryDialog { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.ResultFilePath is not { } path || path == Analysis.MaterialLibrary.EmaSentinel) return;
        try
        {
            var (material, label) = Analysis.MaterialFileLoader.Load(path);
            Analysis.LayerFactory.DisableFits(material);
            AiGlassDefault.Save(material, label);
            (DataContext as OptionsViewModel)?.RefreshAiGlass();
        }
        catch (System.Exception ex)
        {
            await ShowMessageAsync("AI fit default glass", ex.Message);
        }
    }

    private void AiGlassClear_Click(object sender, RoutedEventArgs e)
    {
        AiGlassDefault.Clear();
        (DataContext as OptionsViewModel)?.RefreshAiGlass();
    }

    // ---- Instrument software: the instrument web page's Update Software and Upload Files ---------

    private async void UpdateSoftware_Click(object sender, RoutedEventArgs e) => await UploadToInstrumentAsync(FsUploadMode.UpdateSoftware);

    private async void UploadFiles_Click(object sender, RoutedEventArgs e) => await UploadToInstrumentAsync(FsUploadMode.Files);

    private async System.Threading.Tasks.Task UploadToInstrumentAsync(FsUploadMode mode)
    {
        bool update = mode == FsUploadMode.UpdateSoftware;
        string title = update ? "Update Software" : "Upload Files";
        try
        {
            var meas = AppServices.MeasurementViewModel;
            var api = AppServices.FsApi;
            string? problem = !meas.IsConnected ? "Connect to the instrument first."
                : api.Api2Info?.Supports(160) != true
                    ? "This instrument's firmware can't take uploads from FS Studio: it needs firmware 9.07 or later. Upload that " +
                      "once with the instrument's web page (Settings ▸ Upload Files ▸ fs-1); after that, FS Studio can do it."
                : null;
            if (problem is not null)
            {
                await ShowMessageAsync(title, problem);
                return;
            }

            nint hwnd = App.MainWindow is null ? nint.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            string start = LastFolder.Path ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
            string[] paths = NativeOpenFileDialog.PickFiles(hwnd, start, update ? "Choose the FS-1_update package" : "Choose the files to upload");
            if (paths.Length == 0) return;
            LastFolder.Note(paths[0]);
            if (update && (paths.Length != 1 || !System.IO.Path.GetFileName(paths[0]).Contains("FS-1_update", System.StringComparison.Ordinal)))
            {
                await ShowMessageAsync(title, "Choose one FS-1_update package (its name starts with FS-1_update), as for the instrument's own Update Software.");
                return;
            }
            var files = paths.Select(p => (System.IO.Path.GetFileName(p), System.IO.File.ReadAllBytes(p))).ToList();
            await new Dialogs.InstrumentUploadDialog(meas, api, mode, files) { XamlRoot = XamlRoot }.ShowAsync();
        }
        catch (System.Exception ex)
        {
            AppLog.Error($"{title} failed", ex);
            await ShowMessageAsync(title, $"It didn't work: {ex.Message}");
        }
    }

    private System.Threading.Tasks.Task ShowMessageAsync(string title, string text) => new ContentDialog
    {
        Title = title,
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
        CloseButtonText = "OK",
        XamlRoot = XamlRoot,
    }.ShowAsync().AsTask();

    // ---- Factory Setup password gate -------------------------------------

    private bool _factoryToggleGuard;

    /// <summary>Enabling Factory Setup mode requires the factory password (turning it OFF is
    /// free). The toggle binds OneWay; this handler is the only path that changes the setting,
    /// reverting the switch when the password is wrong or the dialog is cancelled.</summary>
    private async void FactorySetupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_factoryToggleGuard || DataContext is not OptionsViewModel vm) return;

        bool wantOn = FactorySetupToggle.IsOn;
        if (wantOn == vm.FactorySetupModeEnabled) return;   // binding echo, not a user action

        if (!wantOn)
        {
            vm.FactorySetupModeEnabled = false;
            return;
        }

        try
        {
            var pwBox = new PasswordBox { Header = "Factory password", MinWidth = 260 };
            var dialog = new ContentDialog
            {
                Title = "Enable Factory Setup mode",
                Content = pwBox,
                PrimaryButtonText = "Unlock",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && pwBox.Password == FactorySetupSettings.FactoryPassword)
            {
                vm.FactorySetupModeEnabled = true;
                return;
            }

            _factoryToggleGuard = true;
            FactorySetupToggle.IsOn = false;
            _factoryToggleGuard = false;

            if (result == ContentDialogResult.Primary)
            {
                await new ContentDialog
                {
                    Title = "Incorrect password",
                    Content = "Factory Setup mode was not enabled.",
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                }.ShowAsync();
            }
        }
        catch (System.Exception ex)
        {
            AppLog.Error("Factory Setup password gate failed", ex);
            _factoryToggleGuard = true;
            FactorySetupToggle.IsOn = false;
            _factoryToggleGuard = false;
        }
    }

    private static TutorialBuilderWindow? _builderWindow;

    private void OpenTutorialBuilder_Click(object sender, RoutedEventArgs e)
    {
        if (_builderWindow is null)
        {
            _builderWindow = new TutorialBuilderWindow();
            _builderWindow.Closed += (_, _) => _builderWindow = null;
        }
        _builderWindow.Activate();
    }

    private void AnthropicKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
        => AiSettings.Current.AnthropicApiKey = AnthropicKeyBox.Password?.Trim() ?? string.Empty;

    private void OpenAiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
        => AiSettings.Current.OpenAiApiKey = OpenAiKeyBox.Password?.Trim() ?? string.Empty;

    private async void TestOpenAi_Click(object sender, RoutedEventArgs e)
    {
        TestOpenAiButton.IsEnabled = false;
        ShowTestResult(OpenAiTestResult, "Testing…", ok: null);
        var (ok, message) = await AiConnectionTest.TestOpenAiAsync();
        ShowTestResult(OpenAiTestResult, message, ok);
        TestOpenAiButton.IsEnabled = true;
    }

    private async void TestAnthropic_Click(object sender, RoutedEventArgs e)
    {
        TestAnthropicButton.IsEnabled = false;
        ShowTestResult(AnthropicTestResult, "Testing…", ok: null);
        var (ok, message) = await AiConnectionTest.TestAnthropicAsync();
        ShowTestResult(AnthropicTestResult, message, ok);
        TestAnthropicButton.IsEnabled = true;
    }

    private static void ShowTestResult(TextBlock block, string message, bool? ok)
    {
        block.Text = ok switch
        {
            true => $"✓ {message}",
            false => $"✗ {message}",
            null => message,
        };
        block.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(ok switch
        {
            true => Microsoft.UI.Colors.MediumSeaGreen,
            false => Microsoft.UI.Colors.IndianRed,
            null => Microsoft.UI.Colors.Gray,
        });
        block.Visibility = Visibility.Visible;
    }

    private void RefreshTutorials()
    {
        TutorialsList.ItemsSource = TutorialRegistry.Tutorials
            .Select(TutorialCatalogItem.From)
            .ToList();
    }

    private void RunSetupWizard_Click(object sender, RoutedEventArgs e)
        => SetupNavigator.RequestWizard();

    private void OpenLicensePage_Click(object sender, RoutedEventArgs e) => LicenseUi.OpenLicensePage();

    private void ResetSetupCompletion_Click(object sender, RoutedEventArgs e)
    {
        SetupSettings.Current.HasCompletedSetup = false;
    }

    private void StartTutorial_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && !string.IsNullOrWhiteSpace(id))
            TutorialNavigator.RequestTutorial(id);
    }
}
