// Not part of the example: lets Film Sense check it automatically. FS_SNAPSHOT=picture.png saves the window after
// FS_SNAPSHOT_DELAY seconds (default 6); first FS_SIM=1 connects the simulated instrument, FS_MEASURE=1 measures,
// FS_ALIGN=s aligns for s seconds, FS_CAL=1 starts a calibration (the picture shows its prompt). FS_EXIT=1 quits after.
using FilmSense.Sdk.Ui;
using Microsoft.UI.Xaml;

namespace MeasurementExample;

internal static class TestHooks
{
    public static void Start(Window window)
    {
        if (Environment.GetEnvironmentVariable("FS_SNAPSHOT") is not { Length: > 0 } file) return;
        double delay = double.TryParse(Environment.GetEnvironmentVariable("FS_SNAPSHOT_DELAY"), out var d) ? d : 6;
        string? Env(string name) => Environment.GetEnvironmentVariable(name);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(delay));
            window.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    var page = (MeasurementPage)window.Content!;
                    if (Env("FS_SIM") == "1") await page.ConnectAsync(simulated: true);
                    if (Env("FS_MEASURE") == "1") await page.MeasureAsync();
                    if (double.TryParse(Env("FS_ALIGN"), out double secs))
                    {
                        page.ToggleAlignment();
                        await Task.Delay(TimeSpan.FromSeconds(secs));
                    }
                    if (Env("FS_CAL") == "1")
                    {
                        _ = page.CalibrateAsync();
                        await Task.Delay(1500);
                    }
                    await Task.Delay(800);
                    await WindowPicture.SaveAsync(window, file);
                    Console.WriteLine($"snapshot saved: {file}");
                }
                catch (Exception ex) { Console.Error.WriteLine("snapshot failed: " + ex); }
                if (Env("FS_EXIT") == "1") Application.Current.Exit();
            });
        });
    }
}
