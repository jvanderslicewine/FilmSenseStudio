using Uno.UI.Hosting;

namespace FilmSenseStudio;

/// <summary>Desktop entry point (macOS): starts the same App as the Windows build on Uno's native macOS host.</summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Launched from Finder/Dock the working folder is "/"; app content (fonts, icons) resolves from the program's folder.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        // Selawik (Segoe UI metrics) as the default text font, as Segoe UI is on Windows
        Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = "ms-appx:///Assets/Fonts/Selawik/Selawik.ttf";
#if DEBUG
        // development aids (FS_SNAPSHOT, FS_UISCRIPT), in Debug builds only: a shipped build never runs them
        WindowSnapshot.StartIfRequested();
        UiScript.StartIfRequested();
#endif
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new App())
            .UseMacOS()
            .UseWin32()
            .UseX11()
            .Build();
        host.Run();
    }
}
