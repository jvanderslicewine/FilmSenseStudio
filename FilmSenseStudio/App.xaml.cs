using System;
using System.Threading.Tasks;
using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;

namespace FilmSenseStudio;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    /// <summary>The single application window (Sense Studio runs as one dashboard window).</summary>
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        Services.WindowsHost.Initialize();   // first: the engine's settings and data folder
        Services.ThemeService.ApplyToApplication(this);
        InitializeComponent();
        Services.HintService.Initialize();   // after the resources are loaded: hints off is a style in them
#if HAS_UNO
        // macOS: the Windows default accent palette (the Mac's own accent would turn accent buttons a different color).
        foreach (var (key, rgb) in new[]
        {
            ("SystemAccentColorLight3", 0x99EBFF), ("SystemAccentColorLight2", 0x4CC2FF), ("SystemAccentColorLight1", 0x0091F8),
            ("SystemAccentColor", 0x0078D4), ("SystemAccentColorDark1", 0x0067C0), ("SystemAccentColorDark2", 0x003E92),
            ("SystemAccentColorDark3", 0x001A68),
        })
            Resources[key] = Windows.UI.Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        // macOS fonts: Segoe UI and Consolas are Windows-only; Microsoft's open-source Selawik (Segoe UI metrics) and
        // Cascadia Mono stand in (FilmSenseStudio.Uno\Assets\Fonts).
        var selawik = new Microsoft.UI.Xaml.Media.FontFamily("ms-appx:///Assets/Fonts/Selawik/Selawik.ttf");
        Resources["ContentControlThemeFontFamily"] = selawik;
        Resources["FsMonoFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("ms-appx:///Assets/Fonts/CascadiaMono/CascadiaMono.ttf");
#endif

        // Determine whether we are the primary instance before any view model auto-connects.
        Services.SingleInstance.Initialize();

        // Top-level safety net: log the full exception+stack for anything that reaches the
        // framework as "unhandled", and keep the app alive. This both surfaces the real cause
        // (in the diagnostic log) and prevents the XAML-generated debugger break / process exit.
        UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppLog.Error($"Unhandled XAML exception: {e.Message}", e.Exception);
        // Mark handled so a stray async/background exception cannot tear down the whole app. Not before the window
        // exists: a failed start must end, not leave a windowless copy that holds the single-instance claim.
        e.Handled = MainWindow is not null;
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("Unobserved task exception", e.Exception);
        e.SetObserved();
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            AppLog.Error("AppDomain unhandled exception", ex);
        else
            AppLog.Error($"AppDomain unhandled non-exception: {e.ExceptionObject}");
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // Licensing first (licensing spec §8.12): synchronous and local, no network call, before the first window. It
        // decides between the shell and (only while the build switch FilmSenseLicensingEnforced is on) the activation
        // screen, and never throws.
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Services.LicensingService.InitializeForApp(AppVersion(), action => dispatcher.TryEnqueue(() => action()));

        // What the instrument's web page and other programs see while FS Studio controls the instrument (firmware 9.10).
        AppServices.Instrument.ClientName = $"FS Studio {AppVersion()} on {Environment.MachineName}";

        MainWindow = new MainWindow();
        MainWindow.Activate();

        // a file opened by double-click waits behind the activation screen and opens with the shell (§8.12a; the
        // licensing service runs it right after the window swaps the shell in, which `fslicense selftest-studio` checks)
        var licensing = Services.LicensingService.Current;
        if (MainWindow.IsShellShown || licensing is null) TryOpenActivationFile();
        else licensing.WhenShellShown(TryOpenActivationFile);

        // the AI fit's models (~1.2 s to load all six) load in the background, off the first click
        System.Threading.Tasks.Task.Run(() =>
        {
            try { Services.Fs8V2InferenceService.Preload(); }
            catch (Exception ex) { AppLog.Info($"AI model preload failed (loads on first use): {ex.Message}"); }
        });
    }

    /// <summary>The program's version: the package's on Windows, else the assembly's.</summary>
    private static string AppVersion()
    {
#if !HAS_UNO
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            // unpackaged: the assembly's version
        }
#endif
        return typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0";
    }

    /// <summary>
    /// Double-clicked FS Studio file (the manifest's file-type associations launch the app with FILE
    /// activation): route it into the analysis session by kind — data (.fs and legacy formats), layer
    /// (.nk is only meaningful inside a model, so it is skipped), model (.mod/.json), project
    /// (.proj/.fsproj). Best-effort: a bad file logs instead of blocking startup.
    /// </summary>
    private static void TryOpenActivationFile()
    {
#if HAS_UNO
        return;   // macOS: files opened from Finder arrive differently (not wired yet); Windows-only activation API
#endif
        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Kind != Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File) return;
            if (activation.Data is not Windows.ApplicationModel.Activation.IFileActivatedEventArgs fileArgs) return;

            var file = fileArgs.Files.OfType<Windows.Storage.StorageFile>().FirstOrDefault();
            if (file == null) return;
            string path = file.Path;
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            AppLog.Info($"File activation: {path}");
            LastFolder.Note(path);

            var analysis = AppServices.Analysis;
            switch (ext)
            {
                case ".mod":
                case ".json":
                    analysis.LoadModel(path);
                    break;
                case ".proj":
                case ".fsproj":
                    analysis.OpenProject(path);
                    break;
                case ".nk":
                    // A layer file needs a target layer in the stack; nothing sensible to do at launch.
                    AppLog.Info("File activation: .nk layer files open via the model's 'from File' material.");
                    break;
                default:
                    // Data: same routing as Open FS Data (map / plain FS by content); an FS-1 model .txt opens as a model.
                    if (Analysis.FsModelFile.IsFsModel(path))
                        analysis.LoadModel(path);
                    else if (Analysis.MuellerFile.IsMuellerFile(path))
                        analysis.OpenMuellerFile(path);
                    else if (Analysis.FsMapDataParser.IsMapFile(path) || Analysis.PsiMapDataParser.IsPsiMapFile(path))
                        analysis.OpenMapData(path);
                    else
                        analysis.OpenFsData(path);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("File activation failed", ex);
        }
    }

    // ---- the instrument connection: what runs on the instrument stops before the connection closes ----------------

    /// <summary>
    /// Nothing runs on the instrument that switching to or from the simulation would cut off: a measurement, a map, a
    /// Mueller run or a calibration (the setup wizard's steps too). The switch disconnects the instrument, so the Simulation
    /// toggles are disabled meanwhile.
    /// </summary>
    public static bool CanSwitchSimulation
    {
        get
        {
            var m = AppServices.MeasurementViewModel;
            return !m.IsBusy && !m.Dynamic.IsRunning && !m.Map.IsRunning && !m.Map.IsMuellerRunning && !m.Map.StageBusy
                   && !Calibration.WavelengthCalProcedure.Current.IsRunning && !Calibration.WaveplateCalibrationSession.Current.IsRunning
                   && !ViewModels.WavelengthCalibrationViewModel.AnyRunning && !Setup.SetupWizardViewModel.AnyStepRunning;
        }
    }

    /// <summary>
    /// Saves the Simulation choice, then switches to it (the status bar, Options, the Wavelength Calibration tool): live
    /// alignment stops first. Refused (false) when it would switch while <see cref="CanSwitchSimulation"/> is false.
    /// </summary>
    public static async Task<bool> SwitchSimulationAsync(bool on)
    {
        var instrument = AppServices.Instrument;
        bool switching = instrument.UseSimulation != on;
        if (switching && !CanSwitchSimulation) return false;
        InstrumentSettings.Current.UseSimulation = on;   // first: the saved choice is the latest request
        if (switching)
        {
            await StopRunsAsync();
            if (!CanSwitchSimulation)   // a measurement started meanwhile: it keeps the instrument
            {
                InstrumentSettings.Current.UseSimulation = instrument.UseSimulation;
                return false;
            }
        }
        await instrument.SetUseSimulationAsync(InstrumentSettings.Current.UseSimulation);
        return true;
    }

    /// <summary>The status bar's Disconnect: a Real Time run and live alignment stop first, then the connection closes.</summary>
    public static async Task DisconnectInstrumentAsync()
    {
        await StopRunsAsync();
        await StopAndDisconnectAsync(AppServices.FsApi);
    }

    /// <summary>
    /// A Real Time run stops through its own Stop (its points are fetched and logged), and live alignment stops (on
    /// firmware without FS-API v2 it is a dynamic acquisition, which the instrument goes on with when the client leaves).
    /// </summary>
    private static async Task StopRunsAsync()
    {
        var m = AppServices.MeasurementViewModel;
        try
        {
            if (!m.IsConnected) return;
            var stop = m.Dynamic.StopCommand;
            if (stop.CanExecute(null)) await stop.ExecuteAsync(null);
            else if (stop.ExecutionTask is { IsCompleted: false } stopping) await stopping;   // a Stop already under way
            await m.StopAlignmentIfActiveAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Stopping the run before the connection closes failed", ex);
        }
    }

    /// <summary>
    /// Stops a Real Time run, or live alignment on firmware without FS-API v2, on the instrument (2 s at most, a command in
    /// flight included; nothing is fetched), then disconnects: control goes back and any reconnecting ends. Closing the
    /// window runs it on a worker thread.
    /// </summary>
    public static async Task StopAndDisconnectAsync(IFsApiService api)
    {
        if (api.ConnectionState == FsConnectionState.Connected && (api.CarryRun || api.Api2Info is null))
        {
            using var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await api.StopDynamicAsync(limit.Token); }
            catch { /* out of time: the Disconnect still goes */ }
        }
        await api.DisconnectAsync();
    }
}
