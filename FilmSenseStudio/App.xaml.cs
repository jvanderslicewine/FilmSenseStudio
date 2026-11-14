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
        Services.ThemeService.ApplyToApplication(this);
        InitializeComponent();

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
        // Mark handled so a stray async/background exception cannot tear down the whole app.
        e.Handled = true;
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
        MainWindow = new MainWindow();
        MainWindow.Activate();

        TryOpenActivationFile();

        // the AI fit's models (~1.2 s to load all six) load in the background, off the first click
        System.Threading.Tasks.Task.Run(() =>
        {
            try { Services.Fs8V2InferenceService.Preload(); }
            catch (Exception ex) { AppLog.Info($"AI model preload failed (loads on first use): {ex.Message}"); }
        });
    }

    /// <summary>
    /// Double-clicked FS Studio file (the manifest's file-type associations launch the app with FILE
    /// activation): route it into the analysis session by kind — data (.fs and legacy formats), layer
    /// (.nk is only meaningful inside a model, so it is skipped), model (.mod/.json), project
    /// (.proj/.fsproj). Best-effort: a bad file logs instead of blocking startup.
    /// </summary>
    private static void TryOpenActivationFile()
    {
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
}
