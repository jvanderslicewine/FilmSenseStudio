using FilmSenseStudio.Analysis.Reporting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FilmSenseStudio;

/// <summary>
/// Development aid, in Debug builds only (Program.Main starts it under #if DEBUG; UiScript's snap step uses its
/// SaveAsync): with FS_SNAPSHOT=&lt;file.png&gt; set, the app saves a picture of its main window after
/// FS_SNAPSHOT_DELAY seconds (default 10), then every FS_SNAPSHOT_EVERY seconds when that is set. Lets the Mac build be
/// checked remotely without screen-recording permission (the app draws its own window into the file).
/// </summary>
internal static class WindowSnapshot
{
    public static void StartIfRequested()
    {
        string? path = Environment.GetEnvironmentVariable("FS_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(path)) return;
        double delay = double.TryParse(Environment.GetEnvironmentVariable("FS_SNAPSHOT_DELAY"), out var d) ? d : 10;
        double every = double.TryParse(Environment.GetEnvironmentVariable("FS_SNAPSHOT_EVERY"), out var e) ? e : 0;

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(delay));
            int n = 0;
            while (true)
            {
                var window = App.MainWindow;
                if (window?.Content is UIElement root)
                {
                    string file = every > 0 ? Path.ChangeExtension(path, null) + $"_{++n:000}.png" : path;
                    var done = new TaskCompletionSource();
                    window.DispatcherQueue.TryEnqueue(async () =>
                    {
                        try { await SaveAsync(root, file); }
                        catch (Exception ex) { Console.Error.WriteLine("snapshot failed: " + ex); }
                        finally { done.TrySetResult(); }
                    });
                    await done.Task;
                }
                if (every <= 0) break;
                await Task.Delay(TimeSpan.FromSeconds(every));
            }
        });
    }

    public static async Task SaveAsync(UIElement root, string file)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(root);
        var buffer = await rtb.GetPixelsAsync();
        byte[] bgra = new byte[buffer.Length];
        using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(bgra);
        int w = rtb.PixelWidth, h = rtb.PixelHeight;

        // premultiplied BGRA -> straight RGBA
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            byte b = bgra[4 * i], g = bgra[4 * i + 1], r = bgra[4 * i + 2], a = bgra[4 * i + 3];
            if (a is > 0 and < 255) { r = (byte)Math.Min(255, r * 255 / a); g = (byte)Math.Min(255, g * 255 / a); b = (byte)Math.Min(255, b * 255 / a); }
            rgba[4 * i] = r; rgba[4 * i + 1] = g; rgba[4 * i + 2] = b; rgba[4 * i + 3] = a;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        await File.WriteAllBytesAsync(file, PngWriter.Encode(rgba, w, h));
        Console.WriteLine($"snapshot saved: {file} ({w}x{h})");
    }
}
