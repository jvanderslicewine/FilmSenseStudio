// FilmSense SDK example 1: Analysis. The example itself is AnalysisPage.cs; this file only starts the program.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Uno.UI.Hosting;

namespace AnalysisExample;

public sealed class App : Application
{
    public static Window? MainWindow { get; private set; }

    public App() => RequestedTheme = ApplicationTheme.Dark;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());   // the standard WinUI look
        var page = new AnalysisPage();
        MainWindow = new Window { Title = "FilmSense SDK – Analysis", Content = page };
        page.Loaded += (_, _) =>   // 1240 × 820 at the display's scale (Resize takes physical pixels)
        {
            double s = page.XamlRoot?.RasterizationScale ?? 1;
            MainWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = (int)(1240 * s), Height = (int)(820 * s) });
        };
        MainWindow.Activate();
        TestHooks.Start(MainWindow);
    }
}

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        UnoPlatformHostBuilder.Create().App(() => new App()).UseMacOS().UseWin32().UseX11().Build().Run();
    }
}
