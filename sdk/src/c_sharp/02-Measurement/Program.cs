// FilmSense SDK example 2: Measurement. The example itself is MeasurementPage.cs; this file only starts the program.
using FilmSense.Sdk.Ui;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Uno.UI.Hosting;

namespace MeasurementExample;

public sealed class App : Application
{
    public static Window? MainWindow { get; private set; }

    public App() => RequestedTheme = ApplicationTheme.Dark;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());   // the standard WinUI look
        MainWindow = new Window { Title = "FilmSense SDK – Measurement" };
        PoweredByFilmSense.PinTo(MainWindow);   // the required badge, in the window's bottom-right corner
        var page = new MeasurementPage();
        MainWindow.Content = page;
        page.Loaded += (_, _) =>   // 1100 × 760 at the display's scale (Resize takes physical pixels)
        {
            double s = page.XamlRoot?.RasterizationScale ?? 1;
            MainWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = (int)(1100 * s), Height = (int)(760 * s) });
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
