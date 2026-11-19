// Not part of the example: lets Film Sense check it automatically. FS_SNAPSHOT=picture.png saves the window after
// FS_SNAPSHOT_DELAY seconds (default 8); FS_AI=1 / FS_FIT=1 run the AI fit / the fit first, FS_SELECT=n opens layer n,
// FS_SIZE=WxH resizes the window, FS_EXIT=1 quits afterwards.
using FilmSense.Sdk.Ui;
using Microsoft.UI.Xaml;

namespace AnalysisExample;

internal static class TestHooks
{
    public static void Start(Window window)
    {
        if (Environment.GetEnvironmentVariable("FS_SNAPSHOT") is not { Length: > 0 } file) return;
        double delay = double.TryParse(Environment.GetEnvironmentVariable("FS_SNAPSHOT_DELAY"), out var d) ? d : 8;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(delay));
            window.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    var page = (AnalysisPage)window.Content!;
                    if (Environment.GetEnvironmentVariable("FS_SIZE") is { } size && size.Split('x') is [var w, var h])
                    {
                        double s = page.XamlRoot?.RasterizationScale ?? 1;
                        window.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = (int)(int.Parse(w) * s), Height = (int)(int.Parse(h) * s) });
                        await Task.Delay(1500);
                    }
                    if (Environment.GetEnvironmentVariable("FS_AI") == "1") await page.AiFitAsync();
                    if (Environment.GetEnvironmentVariable("FS_FIT") == "1") await page.FitAsync();
                    if (int.TryParse(Environment.GetEnvironmentVariable("FS_SELECT"), out int n)) page.Builder.Select(page.Model.Layer(n));
                    await Task.Delay(1500);
                    await WindowPicture.SaveAsync(window, file);
                    Console.WriteLine($"snapshot saved: {file}");
                }
                catch (Exception ex) { Console.Error.WriteLine("snapshot failed: " + ex); }
                if (Environment.GetEnvironmentVariable("FS_EXIT") == "1") Application.Current.Exit();
            });
        });
    }
}
