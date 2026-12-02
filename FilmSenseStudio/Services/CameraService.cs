using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis.Mapping;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;

namespace FilmSenseStudio.Services;

public sealed record CameraInfo(string Id, string Name);

/// <summary>A camera picture as opaque Bgra8 rows (4 × <see cref="Width"/> bytes each), for showing it.</summary>
public sealed record CameraStill(byte[] Bgra, int Width, int Height);

/// <summary>
/// The USB camera on the PC that looks at the measurement spot: a live preview (<see cref="Player"/>, shown by a
/// MediaPlayerElement) and JPEG snapshots from the same stream. One camera at a time; the app keeps it open only
/// while Map mode is showing.
/// </summary>
public sealed class CameraService
{
    public static CameraService Current { get; } = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private MediaSource? _source;

    private CameraService() { }

    /// <summary>Raised (on any thread) when the camera opens, closes or fails.</summary>
    public event EventHandler? StateChanged;

    public string? OpenId { get; private set; }

    /// <summary>The open stream's frame size (pixels), for placing marks on the preview; 0 when unknown.</summary>
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }

    private long _frames;

    public bool IsOpen => _capture is not null;

    /// <summary>Plays the live stream while the camera is open; null otherwise.</summary>
    public MediaPlayer? Player { get; private set; }

    /// <summary>Why the last open failed, or why the open camera closed by itself; null otherwise.</summary>
    public string? Error { get; private set; }

    public static async Task<IReadOnlyList<CameraInfo>> ListAsync()
    {
        try
        {
            var all = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            return all.Where(d => d.IsEnabled).Select(d => new CameraInfo(d.Id, d.Name)).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Error("Camera list failed", ex);
            return Array.Empty<CameraInfo>();
        }
    }

    /// <summary>Opens the camera (closing any other). Returns false with <see cref="Error"/> set when it cannot.</summary>
    public async Task<bool> OpenAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (OpenId == id && _capture is not null) return true;
            CloseCore();
            Error = null;

            var capture = new MediaCapture();
            capture.Failed += (sender, args) => _ = Task.Run(() => OnFailedAsync(sender, args.Message));
            try
            {
                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = id,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                });

                var frameSource = capture.FrameSources.Values
                    .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                    .OrderBy(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1)
                    .FirstOrDefault()
                    ?? throw new InvalidOperationException("The camera has no color stream.");

                var reader = await capture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Bgra8);
                reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                reader.FrameArrived += (_, _) => Interlocked.Increment(ref _frames);
                if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success)
                    throw new InvalidOperationException("The camera stream did not start.");
                var format = frameSource.CurrentFormat?.VideoFormat;
                FrameWidth = (int)(format?.Width ?? 0);
                FrameHeight = (int)(format?.Height ?? 0);

                _source = MediaSource.CreateFromMediaFrameSource(frameSource);
                Player = new MediaPlayer { RealTimePlayback = true, AutoPlay = true, IsMuted = true, Source = _source };
                _capture = capture;
                _reader = reader;
                OpenId = id;
                return true;
            }
            catch (Exception ex)
            {
                capture.Dispose();
                CloseCore();
                Error = ex is UnauthorizedAccessException
                    ? "Camera access is off for FS Studio. Turn it on in Windows Settings > Privacy & security > Camera."
                    : $"The camera could not be opened: {ex.Message}";
                AppLog.Error("Camera open failed", ex);
                return false;
            }
        }
        finally
        {
            _gate.Release();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task CloseAsync()
    {
        await _gate.WaitAsync();
        try { CloseCore(); }
        finally
        {
            _gate.Release();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The open camera stopped (unplugged, or its stream failed): it is closed, so the views don't keep a frozen
    /// picture and grabs don't wait for frames that won't come, and opening it again starts afresh.
    /// </summary>
    private async Task OnFailedAsync(MediaCapture failed, string? message)
    {
        AppLog.Info($"Camera failed: {message}");
        bool closed = false;
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_capture, failed)) return;   // not the open one (closed, or still opening)
            CloseCore();
            Error = "The camera was disconnected. Plug it in, then leave Map mode and come back.";
            closed = true;
        }
        catch (Exception ex)
        {
            AppLog.Error("Closing the failed camera", ex);
        }
        finally
        {
            _gate.Release();
            if (closed) StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CloseCore()
    {
        var player = Player;
        Player = null;
        player?.Dispose();
        _source?.Dispose();
        _source = null;
        var reader = _reader;
        _reader = null;
        if (reader is not null)
        {
            try { reader.StopAsync().AsTask().Wait(2000); } catch { /* closing anyway */ }
            reader.Dispose();
        }
        _capture?.Dispose();
        _capture = null;
        OpenId = null;
    }

    /// <summary>The latest frame as Bgra8 (null if none within 2 s), taken at least <paramref name="fresh"/> frames from now.</summary>
    private async Task<SoftwareBitmap?> LatestFrameAsync(int fresh, CancellationToken ct)
    {
        if (_reader is null) return null;
        long wanted = Interlocked.Read(ref _frames) + fresh;
        for (int i = 0; i < 100 && Interlocked.Read(ref _frames) < wanted; i++) await Task.Delay(20, ct);
        for (int i = 0; i < 20; i++)
        {
            using (var frame = _reader.TryAcquireLatestFrame())
            {
                var video = frame?.VideoMediaFrame;
                if (video?.SoftwareBitmap is { } sb)
                    return SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                if (video?.Direct3DSurface is { } surface)
                    return SoftwareBitmap.Convert(await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface), BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            }
            await Task.Delay(100, ct);
        }
        return null;
    }

    /// <summary>
    /// A frame as luminance for following a feature, taken after <paramref name="fresh"/> new frames have arrived
    /// (so it shows the stage where it now is); null when no camera is open or no frame comes. With
    /// <paramref name="average"/> &gt; 1, that many consecutive frames are averaged: faint detail on a specular
    /// sample stands out of the sensor noise.
    /// </summary>
    public async Task<GrayFrame?> GrabGrayAsync(int fresh = 3, CancellationToken ct = default, int average = 1)
    {
        await _gate.WaitAsync(ct);
        try
        {
            int[]? sum = null;
            int w = 0, h = 0, n = 0;
            for (int k = 0; k < Math.Max(1, average); k++)
            {
                using var bmp = await LatestFrameAsync(k == 0 ? fresh : 1, ct);
                if (bmp is null || Bytes(bmp) is not (var bgra, var stride)) break;
                if (sum is not null && (bmp.PixelWidth != w || bmp.PixelHeight != h)) break;   // the camera changed mode
                w = bmp.PixelWidth;
                h = bmp.PixelHeight;
                sum ??= new int[w * h];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + 4 * x;
                        sum[y * w + x] += (29 * bgra[i] + 150 * bgra[i + 1] + 77 * bgra[i + 2]) >> 8;
                    }
                }
                n++;
            }
            if (sum is null) return null;
            var gray = new byte[w * h];
            for (int i = 0; i < gray.Length; i++) gray[i] = (byte)((sum[i] + n / 2) / n);
            return new GrayFrame(gray, w, h);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("Camera frame grab failed", ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A picture taken after <paramref name="fresh"/> new frames have arrived (so it shows the stage at rest where it
    /// now is), also saved as a JPEG at <paramref name="savePath"/> when one is given. Null when no camera is open or
    /// no frame comes.
    /// </summary>
    public async Task<CameraStill?> SnapshotAsync(string? savePath, int fresh = 2, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var bmp = await LatestFrameAsync(fresh, ct);
            if (bmp is null) return null;

            if (savePath is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
                    using var file = File.Create(savePath);
                    using var stream = file.AsRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
                    encoder.SetSoftwareBitmap(bmp);
                    await encoder.FlushAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLog.Error($"Camera image '{savePath}' could not be saved", ex);
                }
            }

            if (Bytes(bmp) is not (var bgra, var stride)) return null;
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Array.Copy(bgra, y * stride, pixels, y * w * 4, w * 4);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;   // opaque: some cameras leave alpha at 0
            return new CameraStill(pixels, w, h);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("Camera picture failed", ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A Bgra8 bitmap's bytes and row stride; null when the rows are shorter than the width.</summary>
    /// <summary>A saved picture (a map point's JPEG) as a still for the camera views; null when it can't be read.</summary>
    public static async Task<CameraStill?> LoadStillAsync(string path)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);   // whole: a run may move the folder afterwards
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            if (Bytes(bmp) is not (var bgra, var stride)) return null;
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Array.Copy(bgra, y * stride, pixels, y * w * 4, w * 4);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new CameraStill(pixels, w, h);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Camera picture '{path}' could not be read", ex);
            return null;
        }
    }

    private static (byte[] Bgra, int Stride)? Bytes(SoftwareBitmap bmp)
    {
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        var buffer = new Windows.Storage.Streams.Buffer((uint)(w * h * 4));
        bmp.CopyToBuffer(buffer);
        byte[] bgra = buffer.ToArray();
        int stride = h > 0 ? bgra.Length / h : 0;
        return stride < w * 4 ? null : (bgra, stride);
    }
}
