using System.IO.Compression;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FilmSense.Sdk.Ui;

/// <summary>Saves a picture of a window (its content and what floats over it, such as the pinned badge and open
/// flyouts) as a PNG file, at the display's resolution.</summary>
public static class WindowPicture
{
    /// <summary>Saves <paramref name="window"/> as a PNG. Call on the UI thread.</summary>
    public static async Task SaveAsync(Window window, string pngPath)
    {
        if (window.Content is not UIElement root) throw new InvalidOperationException("The window has no content.");
        var (bgra, w, h) = await Render(root);
        double scale = w / Math.Max(1, root.ActualSize.X);
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
        {
            if (popup.Child is not UIElement child) continue;
            var (pb, pw, ph) = await Render(child);
            var at = child.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            int ox = (int)Math.Round(at.X * scale), oy = (int)Math.Round(at.Y * scale);
            for (int y = 0; y < ph; y++)
                for (int x = 0; x < pw; x++)
                {
                    int tx = ox + x, ty = oy + y;
                    if (tx < 0 || ty < 0 || tx >= w || ty >= h) continue;
                    int si = 4 * (y * pw + x), di = 4 * (ty * w + tx);
                    int a = pb[si + 3];
                    for (int c = 0; c < 3; c++) bgra[di + c] = (byte)(pb[si + c] + bgra[di + c] * (255 - a) / 255);   // premultiplied "over"
                    bgra[di + 3] = (byte)Math.Max(bgra[di + 3], a);
                }
        }
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            byte b = bgra[4 * i], g = bgra[4 * i + 1], r = bgra[4 * i + 2], a = bgra[4 * i + 3];
            if (a is > 0 and < 255) { r = (byte)Math.Min(255, r * 255 / a); g = (byte)Math.Min(255, g * 255 / a); b = (byte)Math.Min(255, b * 255 / a); }
            rgba[4 * i] = r; rgba[4 * i + 1] = g; rgba[4 * i + 2] = b; rgba[4 * i + 3] = a;
        }
        await File.WriteAllBytesAsync(pngPath, Png(rgba, w, h));
    }

    private static async Task<(byte[] Bgra, int W, int H)> Render(UIElement e)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(e);
        var buffer = await rtb.GetPixelsAsync();
        byte[] bgra = new byte[buffer.Length];
        using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(bgra);
        return (bgra, rtb.PixelWidth, rtb.PixelHeight);
    }

    private static byte[] Png(byte[] rgba, int w, int h)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            ms.Write(BE(data.Length));
            ms.Write(t);
            ms.Write(data);
            ms.Write(BE((int)Crc(t.Concat(data).ToArray())));
        }
        var ihdr = new byte[13];
        BE(w).CopyTo(ihdr, 0);
        BE(h).CopyTo(ihdr, 4);
        ihdr[8] = 8; ihdr[9] = 6;   // 8-bit RGBA
        Chunk("IHDR", ihdr);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
                for (int y = 0; y < h; y++) { z.WriteByte(0); z.Write(rgba, y * w * 4, w * 4); }
            Chunk("IDAT", raw.ToArray());
        }
        Chunk("IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static byte[] BE(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static uint Crc(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }
}
