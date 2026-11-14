#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Software-rendered 3D surface view of a wafer map: the per-point values are IDW-interpolated
/// onto a grid (masked to the substrate shape), drawn as a shaded surface with the same color
/// ramp as the 2D map. Drag rotates (azimuth/elevation), scroll zooms.
/// </summary>
public sealed partial class Map3DDialog : ContentDialog
{
    private const int GridN = 96;          // Cartesian mesh density (rectangle / polygon substrates)
    private const int PolarRings = 48;     // polar mesh density (circular substrates)
    private const int PolarSectors = 128;
    private const int ImgW = 760, ImgH = 540;
    private const int SS = 2;              // supersampling: rendered at SSx, box-downsampled (anti-aliasing)

    // Surface mesh: vertex positions in normalized data units + heights (0..1; NaN = outside the
    // substrate). Cartesian grid for rectangles/polygons; polar rings x sectors (wrapping in the
    // second index) for circular samples, whose outer ring lies EXACTLY on the sample circle so
    // the silhouette is genuinely round instead of grid-stepped.
    private double[,] _meshX, _meshY, _meshH;
    private bool _wrapJ;
    private double _vMin, _vMax;

    private double _yaw = -0.7;    // azimuth (rad)
    private double _pitch = 0.6;   // elevation (rad), 0 = side view, pi/2 = top view
    private double _viewScale = 1.0;

    private bool _dragging;
    private Point _lastPos;

    private readonly byte[] _pixels = new byte[ImgW * ImgH * 4];
    private readonly byte[] _ssPixels = new byte[ImgW * SS * ImgH * SS * 4];
    private readonly WriteableBitmap _bitmap = new(ImgW, ImgH);

    public Map3DDialog(MapData map, double[] values, string title)
    {
        InitializeComponent();
        Title = string.IsNullOrEmpty(title) ? "3D Map" : $"3D Map - {title}";
        SurfaceImage.Source = _bitmap;
        BuildGrid(map, values);
        Render();
    }

    /// <summary>Interpolates the point values onto the surface mesh masked to the substrate.</summary>
    private void BuildGrid(MapData map, double[] values)
    {
        _meshX = _meshY = _meshH = null;
        _wrapJ = false;

        if (map == null || values == null || values.Length != map.Points.Count || map.Points.Count == 0)
            return;

        bool circle = map.SubstrateShape == MapSubstrateShape.Circle;
        bool hasOutline = map.HasOutline;

        // Extent fitted to the points (same convention as the 2D map).
        const double pad = 1.06;
        double extentX, extentY;
        if (hasOutline)
        {
            // The auto-detected sample outline already carries the edge margin.
            double mx = map.OutlineX.Max(Math.Abs);
            double my = map.OutlineY.Max(Math.Abs);
            extentX = mx > 1e-9 ? 2.0 * mx * 1.02 : Math.Max(1.0, map.XSize);
            extentY = my > 1e-9 ? 2.0 * my * 1.02 : extentX;
        }
        else if (circle)
        {
            double rMax = map.Points.Max(p => Math.Sqrt(p.X * p.X + p.Y * p.Y));
            extentX = extentY = rMax > 1e-9 ? 2.0 * rMax * pad : Math.Max(1.0, map.XSize);
        }
        else
        {
            double mx = map.Points.Max(p => Math.Abs(p.X));
            double my = map.Points.Max(p => Math.Abs(p.Y));
            extentX = mx > 1e-9 ? 2.0 * mx * pad : Math.Max(1.0, map.XSize);
            extentY = my > 1e-9 ? 2.0 * my * pad : Math.Max(1.0, map.YSize > 0 ? map.YSize : extentX);
        }

        int n = map.Points.Count;
        var px = new double[n];
        var py = new double[n];
        var pv = new double[n];
        int m = 0;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            px[m] = map.Points[i].X;
            py[m] = map.Points[i].Y;
            pv[m] = values[i];
            if (values[i] < vMin) vMin = values[i];
            if (values[i] > vMax) vMax = values[i];
            m++;
        }

        if (m == 0) return;
        if (vMax - vMin < 1e-12) { vMin -= 1e-12; vMax += 1e-12; }
        _vMin = vMin;
        _vMax = vMax;

        double halfX = extentX / 2.0, halfY = extentY / 2.0;
        double radiusSq = halfX * halfX;
        double typicalSpacing = Math.Sqrt(extentX * extentY / m);
        double eps = Math.Pow(0.05 * typicalSpacing, 2);

        // Surface through the points (same interpolant as the 2D map); IDW fallback.
        var surface = Analysis.MapSurfaceInterpolator.Build(
            map.Points.Select(p => (p.X, p.Y)).ToList(), values);

        // Normalized height at a data-space location, clamped to the data range
        // (a safeguard; the surface stays within it).
        double Height(double x, double y)
        {
            double v;
            if (surface != null)
            {
                v = surface.Evaluate(x, y);
            }
            else
            {
                double sumW = 0, sumWV = 0;
                bool exact = false;
                double exactV = 0;
                for (int k = 0; k < m; k++)
                {
                    double dx = x - px[k];
                    double dy = y - py[k];
                    double d2 = dx * dx + dy * dy;
                    if (d2 < eps) { exact = true; exactV = pv[k]; break; }
                    double w = 1.0 / d2;
                    sumW += w;
                    sumWV += w * pv[k];
                }

                v = exact ? exactV : sumWV / sumW;
            }

            return Math.Clamp((v - vMin) / (vMax - vMin), 0.0, 1.0);
        }

        if (map.HasCircleOutline)
        {
            // Polar mesh over the exact sample circle; ring 0 collapses to the center point.
            _meshX = new double[PolarRings, PolarSectors];
            _meshY = new double[PolarRings, PolarSectors];
            _meshH = new double[PolarRings, PolarSectors];
            _wrapJ = true;

            for (int i = 0; i < PolarRings; i++)
            {
                double r = map.OutlineRadius * i / (PolarRings - 1);
                for (int j = 0; j < PolarSectors; j++)
                {
                    double a = 2.0 * Math.PI * j / PolarSectors;
                    double xd = map.OutlineCenterX + r * Math.Cos(a);
                    double yd = map.OutlineCenterY + r * Math.Sin(a);
                    _meshX[i, j] = xd / halfX;
                    _meshY[i, j] = yd / halfX;
                    _meshH[i, j] = Height(xd, yd);
                }
            }

            return;
        }

        // Cartesian mesh masked to the substrate (polygon outline, declared circle, or rectangle).
        _meshX = new double[GridN, GridN];
        _meshY = new double[GridN, GridN];
        _meshH = new double[GridN, GridN];

        for (int iy = 0; iy < GridN; iy++)
        {
            double y = halfY - (iy + 0.5) / GridN * extentY;
            for (int ix = 0; ix < GridN; ix++)
            {
                double x = (ix + 0.5) / GridN * extentX - halfX;
                bool inside = hasOutline
                    ? Analysis.MapOutline.Contains(map.OutlineX, map.OutlineY, x, y)
                    : !circle || (x * x + y * y) <= radiusSq;

                _meshX[ix, iy] = x / halfX;
                _meshY[ix, iy] = y / halfX;
                _meshH[ix, iy] = inside ? Height(x, y) : double.NaN;
            }
        }
    }

    // ---- Rendering -----------------------------------------------------------

    private void Render()
    {
        // Dark background for contrast; rendered at SSx then box-downsampled, which anti-aliases
        // the surface silhouette and facet edges.
        for (int i = 0; i < _ssPixels.Length; i += 4)
        {
            _ssPixels[i] = 30;
            _ssPixels[i + 1] = 30;
            _ssPixels[i + 2] = 30;
            _ssPixels[i + 3] = 255;
        }

        if (_meshH != null)
            RenderSurface();

        Downsample();

        using (var stream = _bitmap.PixelBuffer.AsStream())
        {
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(_pixels, 0, _pixels.Length);
        }

        _bitmap.Invalidate();
    }

    /// <summary>Box-filters the SSx supersampled buffer down to the output bitmap.</summary>
    private void Downsample()
    {
        int ssW = ImgW * SS;
        for (int y = 0; y < ImgH; y++)
        {
            int outOff = y * ImgW * 4;
            int inRow0 = (y * SS) * ssW * 4;
            for (int x = 0; x < ImgW; x++)
            {
                int b = 0, g = 0, r = 0;
                for (int sy = 0; sy < SS; sy++)
                {
                    int o = inRow0 + sy * ssW * 4 + (x * SS) * 4;
                    for (int sx = 0; sx < SS; sx++)
                    {
                        b += _ssPixels[o];
                        g += _ssPixels[o + 1];
                        r += _ssPixels[o + 2];
                        o += 4;
                    }
                }

                int oo = outOff + x * 4;
                _pixels[oo] = (byte)(b / (SS * SS));
                _pixels[oo + 1] = (byte)(g / (SS * SS));
                _pixels[oo + 2] = (byte)(r / (SS * SS));
                _pixels[oo + 3] = 255;
            }
        }
    }

    private void RenderSurface()
    {
        double cosYaw = Math.Cos(_yaw), sinYaw = Math.Sin(_yaw);
        double cosP = Math.Cos(_pitch), sinP = Math.Sin(_pitch);
        const double zAmp = 0.45; // surface height relative to the unit half-extent

        int nI = _meshH.GetLength(0), nJ = _meshH.GetLength(1);
        int bufW = ImgW * SS, bufH = ImgH * SS;

        // Project all mesh vertices: x,y are the normalized data coordinates, z in [0, zAmp].
        var sx = new double[nI, nJ];
        var sy = new double[nI, nJ];
        var depth = new double[nI, nJ];
        double scalePx = 0.42 * Math.Min(bufW, bufH) * _viewScale;
        double cx = bufW / 2.0, cy = bufH / 2.0 + 30 * SS;

        for (int i = 0; i < nI; i++)
        {
            for (int j = 0; j < nJ; j++)
            {
                double x = _meshX[i, j];
                double y = _meshY[i, j];
                double z = double.IsNaN(_meshH[i, j]) ? 0 : _meshH[i, j] * zAmp;

                double x1 = x * cosYaw + y * sinYaw;   // toward the camera azimuth
                double y1 = -x * sinYaw + y * cosYaw;  // screen-right axis

                sx[i, j] = cx + y1 * scalePx;
                sy[i, j] = cy - (z * cosP - x1 * sinP) * scalePx;
                depth[i, j] = x1 * cosP + z * sinP;
            }
        }

        // Painter's algorithm over the quads (far to near). The second mesh index wraps for the
        // polar mesh (sectors close the disk).
        int jQuads = _wrapJ ? nJ : nJ - 1;
        int cells = (nI - 1) * jQuads;
        var order = new int[cells];
        var quadDepth = new double[cells];
        int q = 0;
        for (int i = 0; i < nI - 1; i++)
        {
            for (int j = 0; j < jQuads; j++)
            {
                int j2 = (j + 1) % nJ;
                order[q] = i * jQuads + j;
                quadDepth[q] = depth[i, j] + depth[i + 1, j] + depth[i, j2] + depth[i + 1, j2];
                q++;
            }
        }

        Array.Sort(quadDepth, order);

        var light = Normalize(0.4, 0.3, 0.85);

        foreach (int cell in order)
        {
            int j = cell % jQuads;
            int i = cell / jQuads;
            int j2 = (j + 1) % nJ;

            double h00 = _meshH[i, j], h10 = _meshH[i + 1, j];
            double h01 = _meshH[i, j2], h11 = _meshH[i + 1, j2];
            if (double.IsNaN(h00) || double.IsNaN(h10) || double.IsNaN(h01) || double.IsNaN(h11))
                continue;

            double t = 0.25 * (h00 + h10 + h01 + h11);
            var baseColor = MapPlot.ColorRamp(t);

            // Lambert shading from the quad's actual surface normal (valid for both mesh types).
            double ux = _meshX[i + 1, j] - _meshX[i, j];
            double uy = _meshY[i + 1, j] - _meshY[i, j];
            double uz = (h10 - h00) * zAmp;
            double vx = _meshX[i, j2] - _meshX[i, j];
            double vy = _meshY[i, j2] - _meshY[i, j];
            double vz = (h01 - h00) * zAmp;
            var nrm = Normalize(uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx);
            if (nrm.z < 0) nrm = (-nrm.x, -nrm.y, -nrm.z);
            double shade = 0.45 + 0.55 * Math.Max(0, nrm.x * light.x + nrm.y * light.y + nrm.z * light.z);

            byte r = (byte)Math.Clamp(baseColor.R * shade, 0, 255);
            byte g = (byte)Math.Clamp(baseColor.G * shade, 0, 255);
            byte b = (byte)Math.Clamp(baseColor.B * shade, 0, 255);

            FillTriangle(sx[i, j], sy[i, j], sx[i + 1, j], sy[i + 1, j], sx[i, j2], sy[i, j2], r, g, b);
            FillTriangle(sx[i + 1, j], sy[i + 1, j], sx[i + 1, j2], sy[i + 1, j2], sx[i, j2], sy[i, j2], r, g, b);
        }
    }

    private static (double x, double y, double z) Normalize(double x, double y, double z)
    {
        double len = Math.Sqrt(x * x + y * y + z * z);
        return len > 1e-12 ? (x / len, y / len, z / len) : (0, 0, 1);
    }

    /// <summary>Brute-force barycentric triangle fill into the supersampled BGRA buffer.</summary>
    private void FillTriangle(double x0, double y0, double x1, double y1, double x2, double y2, byte r, byte g, byte b)
    {
        int bufW = ImgW * SS, bufH = ImgH * SS;
        int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2))));
        int maxX = Math.Min(bufW - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2))));
        int maxY = Math.Min(bufH - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
        if (minX > maxX || minY > maxY) return;

        double d = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
        if (Math.Abs(d) < 1e-12) return;
        double invD = 1.0 / d;

        for (int yPix = minY; yPix <= maxY; yPix++)
        {
            int rowOff = yPix * bufW * 4;
            for (int xPix = minX; xPix <= maxX; xPix++)
            {
                double w0 = ((y1 - y2) * (xPix - x2) + (x2 - x1) * (yPix - y2)) * invD;
                if (w0 < -0.001) continue;
                double w1 = ((y2 - y0) * (xPix - x2) + (x0 - x2) * (yPix - y2)) * invD;
                if (w1 < -0.001) continue;
                if (w0 + w1 > 1.001) continue;

                int o = rowOff + xPix * 4;
                _ssPixels[o] = b;
                _ssPixels[o + 1] = g;
                _ssPixels[o + 2] = r;
                _ssPixels[o + 3] = 255;
            }
        }
    }

    // ---- Interaction -----------------------------------------------------------

    private void SurfaceImage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragging = true;
        _lastPos = e.GetCurrentPoint(SurfaceImage).Position;
        SurfaceImage.CapturePointer(e.Pointer);
    }

    private void SurfaceImage_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        var pos = e.GetCurrentPoint(SurfaceImage).Position;
        // Negative: dragging right spins the surface rightward (matches the vertical feel).
        _yaw -= (pos.X - _lastPos.X) * 0.01;
        _pitch = Math.Clamp(_pitch + (pos.Y - _lastPos.Y) * 0.01, 0.08, 1.45);
        _lastPos = pos;
        Render();
    }

    private void SurfaceImage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        SurfaceImage.ReleasePointerCapture(e.Pointer);
    }

    private void SurfaceImage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        double factor = e.GetCurrentPoint(SurfaceImage).Properties.MouseWheelDelta > 0 ? 1.15 : 1.0 / 1.15;
        _viewScale = Math.Clamp(_viewScale * factor, 0.4, 4.0);
        Render();
        e.Handled = true;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

    /// <summary>Copies the current 3D view (the rendered surface, at the current rotation/zoom) to the clipboard as a PNG.</summary>
    private async void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, ImgW, ImgH, 96, 96, _pixels);
            await encoder.FlushAsync();

            var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(dp);

            // Brief "copied" confirmation: checkmark, then back to the copy glyph.
            CopyIcon.Glyph = ((char)0xE73E).ToString();
            await Task.Delay(900);
            CopyIcon.Glyph = ((char)0xE8C8).ToString();
        }
        catch
        {
            // Clipboard can transiently fail (locked by another app); ignore.
        }
    }
}
