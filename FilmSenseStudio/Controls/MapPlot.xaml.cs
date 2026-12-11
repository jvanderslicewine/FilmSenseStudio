#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>
/// Wafer-map plot: a heatmap of one value per map point (triangulated like FS-1's contour map), scaled so the
/// outermost measurement points reach the edge of the plot, with the substrate shape drawn as a
/// perimeter outline.
///
/// Rendering is asynchronous and coalesced: the surface solve and the pixel loop (including the
/// point markers, which are rasterized into the bitmap rather than created as per-point XAML
/// elements) run off the UI thread, and redraw requests arriving while a frame is in flight fold
/// into one follow-up render. Only the outline, the rubber-band rectangle and the few selection
/// highlights are XAML elements. This keeps maps with ~1000 points smooth and prevents redraws
/// from serializing with (and dominating) the sequential map fit.
///
/// Interactions: left-drag rubber-band zoom (the color scale auto-scales to the zoomed region),
/// Shift+drag pan, mouse-wheel zoom at the cursor, double-tap reset, click to select the nearest
/// point, Ctrl+Click multi-select. Right-click opens a menu: delete the point under the cursor,
/// set/auto the Z (color) scale, reset the view, and optionally "Show in 3D".
/// </summary>
public sealed partial class MapPlot : UserControl
{
    private const int HeatmapMaxResolution = 640;
    private const double ClickRadiusPx = 16.0;
    private const double DragThresholdPx = 5.0;
    private const double MaxZoom = 50.0;

    private MapData _map;
    private double[] _values = Array.Empty<double>();
    private Lazy<Analysis.MapSurfaceInterpolator> _surfaceLazy;
    private readonly HashSet<int> _selected = new();

    // Data extent (mm) and the current data->pixel transform of the map area.
    private double _extentX = 1, _extentY = 1;
    private double _scale = 1, _offsetX, _offsetY; // px = offset + (data + extent/2) * scale
    private double _drawWidth, _drawHeight;

    // View state: zoom factor and the data coordinates shown at the view center.
    private double _zoom = 1.0;
    private double _panCx, _panCy;

    // Z (color) scale: manual range, or auto-scaled to the points in the visible region.
    private double _zManualMin = double.NaN, _zManualMax = double.NaN;
    private double _zMin, _zMax; // range used by the last applied frame

    // Async render pipeline (UI thread only touches these).
    private bool _renderBusy;
    private bool _renderPending;
    private double _renderedPanCx, _renderedPanCy;
    private bool _heatmapValid;

    // Pointer gesture tracking.
    private bool _pointerDown;
    private bool _dragMoved;
    private bool _panning;          // Shift+drag
    private Point _dragStartPos;
    private Point _dragCurrentPos;
    private double _dragStartPanCx, _dragStartPanCy;
    private Rectangle _rubberBand;

    /// <summary>Compact mode for the small preview: no title/colorbar labels, thin margins.</summary>
    public bool Compact { get; set; }

    /// <summary>While a map is measured, draw the stage's path through the planned points (the preview only).</summary>
    public bool ShowTravelPath { get; set; }

    /// <summary>Whether the per-point markers are drawn.</summary>
    public bool ShowMarkers { get; set; } = true;

    /// <summary>Base marker diameter in pixels (selected points are drawn slightly larger).</summary>
    public double MarkerSize { get; set; } = 4;

    /// <summary>Offers "Show in 3D" in the context menu (large map only).</summary>
    public bool Allow3D { get; set; }

    /// <summary>Opt-in (the Data Export window, where points are picked to compare): a click adds the point to the
    /// selection or takes it out, without Ctrl, and the last selected point can be taken out too.</summary>
    public bool ToggleSelection { get; set; }

    /// <summary>Opt-in (the Data Export window): with no value to color the map by (before an analysis, a line scan),
    /// the points are drawn as dots on the outline and the last picture goes, instead of staying.</summary>
    public bool ShowPointsWithoutValues { get; set; }

    /// <summary>Only the outline and the points are drawn (see <see cref="ShowPointsWithoutValues"/>).</summary>
    private bool PointsOnly => ShowPointsWithoutValues && _map is { IsLive: false } && !_values.Any(double.IsFinite);

    /// <summary>Raised when the user clicks the map; carries the desired new selection.</summary>
    public event EventHandler<IReadOnlyList<int>> SelectionRequested;

    /// <summary>Raised when the user asks to delete the point under the cursor.</summary>
    public event EventHandler<int> PointDeleteRequested;

    /// <summary>Raised by the "Show in 3D" context-menu entry.</summary>
    public event EventHandler Show3DRequested;

    private bool _showStatistics;

    /// <summary>Shows the statistics box (count, mean, std dev, min, max, range, % uniformity, % std dev) in the
    /// map's top-left corner. Hosts keep it in sync between plots via <see cref="ShowStatisticsChanged"/>.</summary>
    public bool ShowStatistics
    {
        get => _showStatistics;
        set
        {
            _showStatistics = value;
            UpdateStatistics();
        }
    }

    /// <summary>Raised when the user toggles "Show statistics" in the context menu (without a handler the plot
    /// toggles itself).</summary>
    public event EventHandler<bool> ShowStatisticsChanged;

    public MapPlot()
    {
        InitializeComponent();
        DrawColorbar();
    }

    /// <summary>
    /// Sets the map and the per-point values to visualize, then redraws. Pass a pre-built lazy
    /// <paramref name="surface"/> when sharing it between plots (the triangulation then runs once,
    /// on whichever background render gets there first).
    /// </summary>
    public void SetData(MapData map, double[] values, string title, Lazy<Analysis.MapSurfaceInterpolator> surface = null)
    {
        _map = map;
        _values = values ?? Array.Empty<double>();
        _surfaceLazy = surface ?? new Lazy<Analysis.MapSurfaceInterpolator>(
            () => map == null
                ? null
                : Analysis.MapSurfaceInterpolator.Build(map.Points.Select(p => (p.X, p.Y)).ToList(), values),
            isThreadSafe: true);
        TitleText.Text = title ?? string.Empty;
        TitleText.Visibility = Compact || string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
        // The compact preview needs every pixel for the wafer itself - no colorbar legend.
        ColorbarArea.Visibility = Compact || PointsOnly ? Visibility.Collapsed : Visibility.Visible;
        UpdateStatistics();
        Redraw();
    }

    /// <summary>Fills the statistics box from the current values (shorter list in the compact preview).</summary>
    private void UpdateStatistics()
    {
        var stats = _showStatistics && _map != null ? Analysis.MapStatistics.From(_values) : null;
        StatsBox.Visibility = stats != null ? Visibility.Visible : Visibility.Collapsed;
        StatsGrid.Children.Clear();
        StatsGrid.RowDefinitions.Clear();
        if (stats == null) return;
        double size = Compact ? 10 : 12;
        var rows = stats.Rows(Compact);
        for (int r = 0; r < rows.Count; r++)
        {
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock
            {
                Text = rows[r].Name,
                FontSize = size,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };
            var value = new TextBlock
            {
                Text = rows[r].Value,
                FontSize = size,
                FontFamily = Services.AppFonts.Mono,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            Grid.SetRow(name, r);
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            StatsGrid.Children.Add(name);
            StatsGrid.Children.Add(value);
        }
    }

    private void CopyStatistics()
    {
        var stats = Analysis.MapStatistics.From(_values);
        if (stats == null) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(stats.ToText(TitleText.Text));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    /// <summary>Updates which point indices are highlighted as selected (cheap: highlights only).</summary>
    public void SetSelection(IEnumerable<int> selected)
    {
        _selected.Clear();
        if (selected != null)
            foreach (int i in selected)
                _selected.Add(i);
        DrawOverlay();
    }

    /// <summary>Updates marker visibility/size (markers live in the bitmap, so this re-renders).</summary>
    public void SetMarkerOptions(bool show, double size)
    {
        ShowMarkers = show;
        MarkerSize = Math.Max(2, size);
        Redraw();
    }

    /// <summary>Sets a manual Z (color) scale.</summary>
    public void SetZScale(double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || max <= min) return;
        _zManualMin = min;
        _zManualMax = max;
        Redraw();
    }

    /// <summary>Returns the Z scale to automatic (range of the points in view).</summary>
    public void AutoZScale()
    {
        _zManualMin = _zManualMax = double.NaN;
        Redraw();
    }

    /// <summary>Resets zoom and pan to show the full map.</summary>
    public void ResetView()
    {
        _zoom = 1.0;
        _panCx = _panCy = 0;
        Redraw();
    }

    private void MapArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep zoomed content from spilling over the colorbar / neighboring panels.
        MapArea.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        Redraw();
    }

    // ---- Layout / transforms ----------------------------------------------

    /// <summary>
    /// Extent fitted to the measurement points (plus a small margin) so the outermost points reach
    /// the plot edge; the substrate header size is only a fallback for degenerate patterns.
    /// </summary>
    private bool ComputeExtent() => ComputeExtent(_map, out _extentX, out _extentY);

    internal static bool ComputeExtent(MapData map, out double extentX, out double extentY)
    {
        extentX = extentY = 0;
        if (map == null) return false;

        // A map being measured shows the whole substrate from the start, before its first point.
        if (map.IsLive && map.XSize > 0)
        {
            extentX = map.XSize * 1.04;
            extentY = (map.SubstrateShape == MapSubstrateShape.Rectangle && map.YSize > 0 ? map.YSize : map.XSize) * 1.04;
            return true;
        }
        if (map.Points.Count == 0) return false;

        const double pad = 1.06; // points sit just inside the perimeter outline

        double fallbackX = map.XSize > 0 ? map.XSize : 1.0;
        double fallbackY = map.SubstrateShape == MapSubstrateShape.Circle
            ? fallbackX
            : (map.YSize > 0 ? map.YSize : fallbackX);

        if (map.HasOutline)
        {
            // The auto-detected outline already carries the edge margin; only a hairline pad.
            double mx = map.OutlineX.Max(Math.Abs);
            double my = map.OutlineY.Max(Math.Abs);
            extentX = mx > 1e-9 ? 2.0 * mx * 1.02 : fallbackX;
            extentY = my > 1e-9 ? 2.0 * my * 1.02 : fallbackY;
        }
        else if (map.SubstrateShape == MapSubstrateShape.Circle)
        {
            double rMax = map.Points.Max(p => Math.Sqrt(p.X * p.X + p.Y * p.Y));
            extentX = extentY = rMax > 1e-9 ? 2.0 * rMax * pad : fallbackX;
        }
        else
        {
            double mx = map.Points.Max(p => Math.Abs(p.X));
            double my = map.Points.Max(p => Math.Abs(p.Y));
            extentX = mx > 1e-9 ? 2.0 * mx * pad : fallbackX;
            extentY = my > 1e-9 ? 2.0 * my * pad : fallbackY;
        }

        return extentX > 0 && extentY > 0;
    }

    private bool ComputeTransform()
    {
        double w = MapArea.ActualWidth;
        double h = MapArea.ActualHeight;
        if (w < 10 || h < 10 || !ComputeExtent()) return false;

        double margin = Compact ? 4 : 8;
        double baseScale = Math.Min((w - 2 * margin) / _extentX, (h - 2 * margin) / _extentY);
        if (baseScale <= 0 || !double.IsFinite(baseScale)) return false;

        _scale = baseScale * _zoom;
        _drawWidth = _extentX * _scale;
        _drawHeight = _extentY * _scale;

        // The view center shows data point (_panCx, _panCy):
        //   px = w/2 + (x - panCx) * scale,  py = h/2 - (y - panCy) * scale
        _offsetX = w / 2.0 - (_panCx + _extentX / 2.0) * _scale;
        _offsetY = h / 2.0 - (_extentY / 2.0 - _panCy) * _scale;
        return true;
    }

    private void ClampPan()
    {
        // Keep the view inside the map extent (no panning past the edges).
        double limX = _extentX / 2.0 * (1.0 - 1.0 / _zoom);
        double limY = _extentY / 2.0 * (1.0 - 1.0 / _zoom);
        _panCx = Math.Clamp(_panCx, -limX, limX);
        _panCy = Math.Clamp(_panCy, -limY, limY);
    }

    private Point DataToPixel(double x, double y)
        => new(_offsetX + (x + _extentX / 2.0) * _scale,
               _offsetY + (_extentY / 2.0 - y) * _scale); // +Y up

    private (double x, double y) PixelToData(Point p)
        => ((p.X - _offsetX) / _scale - _extentX / 2.0,
            _extentY / 2.0 - (p.Y - _offsetY) / _scale);

    // ---- Async rendering -----------------------------------------------------

    /// <summary>Everything a background frame render needs (pure data, no UI access).</summary>
    private sealed class RenderJob
    {
        public int ResX, ResY;                 // heatmap bitmap resolution (capped, scaled up)
        public int MarkerResX, MarkerResY;     // marker overlay resolution (canvas-native, crisp)
        public double CanvasW, CanvasH;
        public double Scale, OffsetX, OffsetY, ExtentX, ExtentY, PanCx, PanCy, Zoom;
        public double CircleCx, CircleCy, CircleR;  // R > 0: analytic circular substrate (auto-detected or declared)
        public double[] OutlineX, OutlineY;         // non-circular sample outline polygon
        public bool DeclaredRect;                   // no outline, declared rectangle substrate
        public double[] Values;
        public double[] PtX, PtY;
        public Lazy<Analysis.MapSurfaceInterpolator> Surface;
        public double ZManualMin, ZManualMax;
        public bool DrawPoints;
        public double MarkerRadiusPx;
        public bool Live;                           // being measured: black substrate, color only where measured
        public double SubstrateSize;                // live: the diameter (or width), for the fill margin
    }

    private sealed class RenderFrame
    {
        public byte[] Pixels;
        public int ResX, ResY;
        public byte[] MarkerPixels;            // null when markers are hidden
        public double ZMin, ZMax;
    }

    public void Redraw()
    {
        if (!ComputeTransform())
        {
            OverlayCanvas.Children.Clear();
            HeatmapImage.Source = null;
            MarkerImage.Source = null;
            _heatmapValid = false;
            return;
        }

        if (PointsOnly)
        {
            // Nothing to color: the last picture goes (a frame still being rendered is dropped in StartHeatmapRender).
            HeatmapImage.Source = null;
            MarkerImage.Source = null;
            _heatmapValid = false;
        }

        DrawOverlay();
        StartHeatmapRender();
    }

    private async void StartHeatmapRender()
    {
        if (_renderBusy)
        {
            _renderPending = true;
            return;
        }

        _renderBusy = true;
        try
        {
            do
            {
                _renderPending = false;
                if (!ComputeTransform()) break;

                var job = CaptureRenderJob();
                if (job == null) break;

                var frame = await Task.Run(() => RenderHeatmapFrame(job));
                if (frame != null && !PointsOnly)
                    ApplyFrame(job, frame);
            }
            while (_renderPending);
        }
        finally
        {
            _renderBusy = false;
        }
    }

    private RenderJob CaptureRenderJob()
    {
        if (_map == null || _values.Length != _map.Points.Count || (_values.Length == 0 && !_map.IsLive))
            return null;

        double w = MapArea.ActualWidth, h = MapArea.ActualHeight;
        int resX, resY;
        if (w >= h)
        {
            resX = Math.Min(HeatmapMaxResolution, Math.Max(8, (int)w));
            resY = Math.Max(8, (int)Math.Round(resX * h / w));
        }
        else
        {
            resY = Math.Min(HeatmapMaxResolution, Math.Max(8, (int)h));
            resX = Math.Max(8, (int)Math.Round(resY * w / h));
        }

        double markerBase = Compact ? Math.Max(3, MarkerSize * 0.6) : MarkerSize;

        var job = new RenderJob
        {
            ResX = resX,
            ResY = resY,
            MarkerResX = Math.Max(8, Math.Min(2000, (int)Math.Round(w))),
            MarkerResY = Math.Max(8, Math.Min(2000, (int)Math.Round(h))),
            CanvasW = w,
            CanvasH = h,
            Scale = _scale,
            OffsetX = _offsetX,
            OffsetY = _offsetY,
            ExtentX = _extentX,
            ExtentY = _extentY,
            PanCx = _panCx,
            PanCy = _panCy,
            Zoom = _zoom,
            Values = _values,
            Surface = _surfaceLazy,
            ZManualMin = _zManualMin,
            ZManualMax = _zManualMax,
            DrawPoints = ShowMarkers && !_map.IsLive,   // a live map draws its points in the overlay
            MarkerRadiusPx = markerBase / 2.0,
        };
        SetGeometry(job, _map);
        return job;
    }

    /// <summary>The point locations and substrate mask of a render job. Circles (auto-detected or declared) mask
    /// analytically; other outlines mask by polygon; the remainder is the declared rectangle.</summary>
    private static void SetGeometry(RenderJob job, MapData map)
    {
        int n = map.Points.Count;
        job.PtX = new double[n];
        job.PtY = new double[n];
        for (int i = 0; i < n; i++)
        {
            job.PtX[i] = map.Points[i].X;
            job.PtY[i] = map.Points[i].Y;
        }

        job.CircleCx = map.HasCircleOutline ? map.OutlineCenterX : 0.0;
        job.CircleCy = map.HasCircleOutline ? map.OutlineCenterY : 0.0;
        job.CircleR = map.HasCircleOutline
            ? map.OutlineRadius
            : (!map.HasOutline && map.SubstrateShape == MapSubstrateShape.Circle ? job.ExtentX / 2.0 : -1.0);
        job.OutlineX = map.HasOutline && !map.HasCircleOutline ? map.OutlineX : null;
        job.OutlineY = map.HasOutline && !map.HasCircleOutline ? map.OutlineY : null;
        job.DeclaredRect = !map.HasOutline && map.SubstrateShape != MapSubstrateShape.Circle;

        // Being measured: the mask is the whole substrate of the recipe, centered on the pattern.
        if (map.IsLive && map.XSize > 0)
        {
            job.Live = true;
            job.SubstrateSize = map.XSize;
            job.DeclaredRect = false;
            if (map.SubstrateShape == MapSubstrateShape.Rectangle)
            {
                double hx = map.XSize / 2, hy = (map.YSize > 0 ? map.YSize : map.XSize) / 2;
                job.CircleR = -1;
                job.OutlineX = new[] { -hx, hx, hx, -hx };
                job.OutlineY = new[] { hy, hy, -hy, -hy };
            }
            else
            {
                job.CircleCx = job.CircleCy = 0;
                job.CircleR = map.XSize / 2;
                job.OutlineX = job.OutlineY = null;
            }
        }
    }

    /// <summary>
    /// The heatmap rendered off-screen at <paramref name="width"/> x <paramref name="height"/> pixels, unzoomed, without
    /// markers (the Analysis Report draws its own): straight-alpha RGBA pixels, the data-to-pixel transform
    /// (px = OffsetX + (x + ExtentX/2)·Scale, py = OffsetY + (ExtentY/2 − y)·Scale) and the color range. The color range
    /// is automatic unless both <paramref name="zMin"/> and <paramref name="zMax"/> are given. Null when there is
    /// nothing to draw. Pure computation; safe off the UI thread.
    /// </summary>
    internal static Analysis.Reporting.MapRaster RenderStatic(MapData map, double[] values, Lazy<Analysis.MapSurfaceInterpolator> surface,
        int width, int height, double zMin = double.NaN, double zMax = double.NaN)
    {
        if (map == null || values == null || values.Length != map.Points.Count || width < 8 || height < 8) return null;
        if (!ComputeExtent(map, out double ex, out double ey)) return null;

        double scale = Math.Min(width / ex, height / ey);
        var job = new RenderJob
        {
            ResX = width,
            ResY = height,
            CanvasW = width,
            CanvasH = height,
            Scale = scale,
            OffsetX = width / 2.0 - ex / 2.0 * scale,
            OffsetY = height / 2.0 - ey / 2.0 * scale,
            ExtentX = ex,
            ExtentY = ey,
            Zoom = 1,
            Values = values,
            Surface = surface,
            ZManualMin = zMin,
            ZManualMax = zMax,
        };
        SetGeometry(job, map);

        var frame = RenderHeatmapFrame(job);
        if (frame == null) return null;

        // Premultiplied BGRA -> straight RGBA (only the anti-aliased edge texels are partial).
        var px = frame.Pixels;
        var rgba = new byte[px.Length];
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = px[i + 3];
            if (a == 0) continue;
            rgba[i] = (byte)Math.Min(255, px[i + 2] * 255 / a);
            rgba[i + 1] = (byte)Math.Min(255, px[i + 1] * 255 / a);
            rgba[i + 2] = (byte)Math.Min(255, px[i] * 255 / a);
            rgba[i + 3] = (byte)a;
        }

        return new Analysis.Reporting.MapRaster(rgba, width, height, scale, job.OffsetX, job.OffsetY, ex, ey, frame.ZMin, frame.ZMax);
    }

    /// <summary>Background worker: surface evaluation + marker rasterization into a BGRA buffer.</summary>
    private static RenderFrame RenderHeatmapFrame(RenderJob job)
    {
        try
        {
            var (zMin, zMax) = ComputeZRange(job);

            int m = 0;
            var fx = new double[job.Values.Length];
            var fy = new double[job.Values.Length];
            var fv = new double[job.Values.Length];
            for (int i = 0; i < job.Values.Length; i++)
            {
                if (!double.IsFinite(job.Values[i])) continue;
                fx[m] = job.PtX[i];
                fy[m] = job.PtY[i];
                fv[m] = job.Values[i];
                m++;
            }

            if (m == 0 && !job.Live) return null;   // a live map is black until its first point
            var surface = m > 0 ? job.Surface?.Value : null; // dense solve happens here (off the UI thread), once

            double typicalSpacing = Math.Sqrt(job.ExtentX * job.ExtentY / Math.Max(1, m));
            double eps = Math.Pow(0.05 * typicalSpacing, 2);

            double halfX = job.ExtentX / 2.0, halfY = job.ExtentY / 2.0;
            double invRange = 1.0 / (zMax - zMin);
            double pxPerCellX = job.CanvasW / job.ResX;
            double pxPerCellY = job.CanvasH / job.ResY;

            // Heatmap-texel size in data units: the anti-aliasing feather width of the substrate edge.
            double texelX = pxPerCellX / job.Scale;
            double texelY = pxPerCellY / job.Scale;

            // Being measured: only the area the measured points cover is colored (nothing is guessed beyond it),
            // and only from the third point on (one or two points are marks, not a contour).
            var measured = job.Live && m >= 3 ? Analysis.MapMeasuredArea.From(fx, fy, m, job.SubstrateSize) : null;
            double feather = Math.Max(texelX, texelY);

            var pixels = new byte[job.ResX * job.ResY * 4];

            for (int iy = 0; iy < job.ResY; iy++)
            {
                int rowOff = iy * job.ResX * 4;
                double canvasY = (iy + 0.5) * pxPerCellY;
                double y = halfY - (canvasY - job.OffsetY) / job.Scale;
                for (int ix = 0; ix < job.ResX; ix++)
                {
                    double canvasX = (ix + 0.5) * pxPerCellX;
                    double x = (canvasX - job.OffsetX) / job.Scale - halfX;

                    double coverage = EdgeCoverage(job, x, y, texelX, texelY, halfX, halfY);
                    if (coverage <= 0) continue; // transparent

                    // Live: the background shows where nothing is measured yet; the colors fade in at the measured edge.
                    double shown = job.Live ? measured?.Coverage(x, y, feather) ?? 0.0 : 1.0;
                    if (shown <= 0) continue;
                    coverage *= shown;

                    double v;
                    if (surface != null)
                    {
                        v = surface.Evaluate(x, y);
                    }
                    else
                    {
                        // Fallback (very large or degenerate point sets): inverse-distance weighting.
                        double sumW = 0, sumWV = 0;
                        bool exact = false;
                        double exactV = 0;
                        for (int k = 0; k < m; k++)
                        {
                            double dx = x - fx[k];
                            double dy = y - fy[k];
                            double d2 = dx * dx + dy * dy;
                            if (d2 < eps)
                            {
                                exact = true;
                                exactV = fv[k];
                                break;
                            }

                            double wk = 1.0 / d2;
                            sumW += wk;
                            sumWV += wk * fv[k];
                        }

                        v = exact ? exactV : sumWV / sumW;
                    }

                    double t = Math.Clamp((v - zMin) * invRange, 0.0, 1.0);
                    var c = ColorRamp(t);

                    // Premultiplied BGRA: partial edge coverage fades the substrate boundary
                    // smoothly instead of stair-stepping texel by texel.
                    int o = rowOff + ix * 4;
                    if (coverage >= 1.0)
                    {
                        pixels[o] = c.B;
                        pixels[o + 1] = c.G;
                        pixels[o + 2] = c.R;
                        pixels[o + 3] = 255;
                    }
                    else
                    {
                        pixels[o] = (byte)Math.Round(c.B * coverage);
                        pixels[o + 1] = (byte)Math.Round(c.G * coverage);
                        pixels[o + 2] = (byte)Math.Round(c.R * coverage);
                        pixels[o + 3] = (byte)Math.Round(255 * coverage);
                    }
                }
            }

            byte[] markerPixels = job.DrawPoints ? RasterizeMarkers(job) : null;

            return new RenderFrame
            {
                Pixels = pixels,
                ResX = job.ResX,
                ResY = job.ResY,
                MarkerPixels = markerPixels,
                ZMin = zMin,
                ZMax = zMax,
            };
        }
        catch
        {
            return null; // diagnostics-only rendering must never crash the app
        }
    }

    /// <summary>
    /// Substrate coverage of one heatmap texel, 0..1 (0 = outside, 1 = fully inside, fractional
    /// on the boundary = anti-aliased edge). Circles use the analytic signed distance with a
    /// one-texel feather (a perfectly round edge); polygon outlines supersample boundary texels
    /// 4x4; declared rectangles feather per axis.
    /// </summary>
    private static double EdgeCoverage(RenderJob job, double x, double y, double texelX, double texelY, double halfX, double halfY)
    {
        if (job.CircleR > 0)
        {
            double dx = x - job.CircleCx, dy = y - job.CircleCy;
            double d = Math.Sqrt(dx * dx + dy * dy);
            double feather = Math.Max(texelX, texelY);
            return Math.Clamp((job.CircleR - d) / feather + 0.5, 0.0, 1.0);
        }

        if (job.OutlineX != null)
        {
            double hx = texelX / 2.0, hy = texelY / 2.0;
            bool center = Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, x, y);
            bool mixed = Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, x - hx, y - hy) != center
                      || Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, x + hx, y - hy) != center
                      || Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, x - hx, y + hy) != center
                      || Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, x + hx, y + hy) != center;
            if (!mixed) return center ? 1.0 : 0.0;

            int hits = 0;
            for (int sy = 0; sy < 4; sy++)
            {
                double yy = y - hy + (sy + 0.5) * texelY / 4.0;
                for (int sx = 0; sx < 4; sx++)
                {
                    double xx = x - hx + (sx + 0.5) * texelX / 4.0;
                    if (Analysis.MapOutline.Contains(job.OutlineX, job.OutlineY, xx, yy)) hits++;
                }
            }

            return hits / 16.0;
        }

        if (job.DeclaredRect)
        {
            double ax = Math.Clamp((halfX - Math.Abs(x)) / texelX + 0.5, 0.0, 1.0);
            double ay = Math.Clamp((halfY - Math.Abs(y)) / texelY + 0.5, 0.0, 1.0);
            return ax * ay;
        }

        return 1.0;
    }

    /// <summary>
    /// Renders the measurement-point markers (plain black dots) into a transparent
    /// canvas-resolution layer with antialiased edges - crisp like XAML ellipses, but a single
    /// bitmap instead of ~1000 elements. Pixels are premultiplied BGRA.
    /// </summary>
    private static byte[] RasterizeMarkers(RenderJob job)
    {
        var pixels = new byte[job.MarkerResX * job.MarkerResY * 4];

        double pxPerCanvasX = job.MarkerResX / job.CanvasW;
        double pxPerCanvasY = job.MarkerResY / job.CanvasH;
        double r = Math.Max(1.0, job.MarkerRadiusPx * pxPerCanvasX);

        for (int i = 0; i < job.PtX.Length; i++)
        {
            // Data -> canvas -> marker-layer coordinates.
            double canvasX = job.OffsetX + (job.PtX[i] + job.ExtentX / 2.0) * job.Scale;
            double canvasY = job.OffsetY + (job.ExtentY / 2.0 - job.PtY[i]) * job.Scale;
            double cx = canvasX * pxPerCanvasX;
            double cy = canvasY * pxPerCanvasY;
            if (cx < -r - 1 || cx > job.MarkerResX + r + 1 || cy < -r - 1 || cy > job.MarkerResY + r + 1) continue;

            int minX = Math.Max(0, (int)Math.Floor(cx - r - 1));
            int maxX = Math.Min(job.MarkerResX - 1, (int)Math.Ceiling(cx + r + 1));
            int minY = Math.Max(0, (int)Math.Floor(cy - r - 1));
            int maxY = Math.Min(job.MarkerResY - 1, (int)Math.Ceiling(cy + r + 1));

            for (int yPix = minY; yPix <= maxY; yPix++)
            {
                int rowOff = yPix * job.MarkerResX * 4;
                for (int xPix = minX; xPix <= maxX; xPix++)
                {
                    double dx = xPix + 0.5 - cx;
                    double dy = yPix + 0.5 - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);

                    // Antialiased coverage: 1 inside, 0 outside, smooth over one pixel.
                    double coverage = Math.Clamp(r + 0.5 - d, 0.0, 1.0);
                    if (coverage <= 0) continue;

                    byte a = (byte)Math.Round(255 * coverage);

                    int o = rowOff + xPix * 4;
                    if (a > pixels[o + 3]) // strongest coverage wins on overlap
                    {
                        // Black: premultiplied color channels stay 0.
                        pixels[o] = 0;
                        pixels[o + 1] = 0;
                        pixels[o + 2] = 0;
                        pixels[o + 3] = a;
                    }
                }
            }
        }

        return pixels;
    }

    /// <summary>
    /// Color range: manual when set; otherwise auto-scaled to the points inside the visible
    /// region (the full map at zoom 1).
    /// </summary>
    private static (double min, double max) ComputeZRange(RenderJob job)
    {
        if (double.IsFinite(job.ZManualMin) && double.IsFinite(job.ZManualMax))
            return (job.ZManualMin, job.ZManualMax);

        double halfW = job.CanvasW / (2.0 * job.Scale);
        double halfH = job.CanvasH / (2.0 * job.Scale);

        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        bool zoomed = job.Zoom > 1.0 + 1e-9;
        for (int i = 0; i < job.Values.Length; i++)
        {
            double v = job.Values[i];
            if (!double.IsFinite(v)) continue;

            if (zoomed)
            {
                if (Math.Abs(job.PtX[i] - job.PanCx) > halfW || Math.Abs(job.PtY[i] - job.PanCy) > halfH) continue;
            }

            if (v < min) min = v;
            if (v > max) max = v;
        }

        if (!double.IsFinite(min))
        {
            foreach (double v in job.Values)
            {
                if (!double.IsFinite(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }

        if (!double.IsFinite(min)) return (0, 1);
        if (max - min < 1e-12)
        {
            double padV = Math.Max(1e-12, Math.Abs(max) * 1e-3);
            return (min - padV, max + padV);
        }

        return (min, max);
    }

    /// <summary>UI thread: writes the rendered frame into the Images and updates the labels.</summary>
    private void ApplyFrame(RenderJob job, RenderFrame frame)
    {
        var bmp = new WriteableBitmap(frame.ResX, frame.ResY);
        using (var stream = bmp.PixelBuffer.AsStream())
            stream.Write(frame.Pixels, 0, frame.Pixels.Length);
        bmp.Invalidate();

        HeatmapImage.RenderTransform = null;
        HeatmapImage.Source = bmp;
        HeatmapImage.Width = job.CanvasW;
        HeatmapImage.Height = job.CanvasH;
        HeatmapImage.Margin = new Thickness(0);

        MarkerImage.RenderTransform = null;
        if (frame.MarkerPixels != null)
        {
            var markerBmp = new WriteableBitmap(job.MarkerResX, job.MarkerResY);
            using (var stream = markerBmp.PixelBuffer.AsStream())
                stream.Write(frame.MarkerPixels, 0, frame.MarkerPixels.Length);
            markerBmp.Invalidate();
            MarkerImage.Source = markerBmp;
            MarkerImage.Width = job.CanvasW;
            MarkerImage.Height = job.CanvasH;
            MarkerImage.Margin = new Thickness(0);
        }
        else
        {
            MarkerImage.Source = null;
        }

        _renderedPanCx = job.PanCx;
        _renderedPanCy = job.PanCy;
        _heatmapValid = true;

        _zMin = frame.ZMin;
        _zMax = frame.ZMax;
        MaxLabel.Text = FormatValue(frame.ZMax);
        MinLabel.Text = FormatValue(frame.ZMin);
    }

    // ---- Overlay (outline + selection highlights; cheap) ----------------------

    private void DrawOverlay()
    {
        OverlayCanvas.Children.Clear();
        _rubberBand = null;
        if (_map == null || !ComputeTransform()) return;

        DrawOutline();
        if (_map.IsLive) DrawLivePlan();
        if (PointsOnly) DrawPlainPoints();
        DrawSelectionHighlights();
    }

    /// <summary>The measurement points as plain dots, when there is no value to color them by
    /// (<see cref="ShowPointsWithoutValues"/>).</summary>
    private void DrawPlainPoints()
    {
        double r = Math.Max(1.5, (Compact ? Math.Max(3, MarkerSize * 0.6) : MarkerSize) / 2.0);
        var dots = new GeometryGroup();
        foreach (var p in _map.Points)
            dots.Children.Add(new EllipseGeometry { Center = DataToPixel(p.X, p.Y), RadiusX = r, RadiusY = r });
        OverlayCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = dots,
            Fill = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            IsHitTestVisible = false,
        });
    }

    /// <summary>
    /// A map being measured: the stage's path through the planned points (in measuring order; <see cref="ShowTravelPath"/>),
    /// the points still to come (hollow), the measured ones (filled), the one being measured now (a ring), and the progress.
    /// </summary>
    private void DrawLivePlan()
    {
        static Brush R(string key) => (Brush)Application.Current.Resources[key];
        double r = Compact ? 2.0 : 3.0;

        if (_map.PlannedX is { Length: > 0 } px && _map.PlannedY is { Length: > 0 } py && px.Length == py.Length)
        {
            if (ShowTravelPath && px.Length > 1)
            {
                var path = new Polyline { Stroke = R("TextFillColorTertiaryBrush"), StrokeThickness = 1, IsHitTestVisible = false };
                for (int i = 0; i < px.Length; i++) path.Points.Add(DataToPixel(px[i], py[i]));
                OverlayCanvas.Children.Add(path);
            }
            var planned = new GeometryGroup();
            for (int i = 0; i < px.Length; i++)
                planned.Children.Add(new EllipseGeometry { Center = DataToPixel(px[i], py[i]), RadiusX = r, RadiusY = r });
            OverlayCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = planned,
                Stroke = R("TextFillColorSecondaryBrush"),
                StrokeThickness = 1,
                IsHitTestVisible = false,
            });
            if (_map.LiveTarget >= 0 && _map.LiveTarget < px.Length)
            {
                var c = DataToPixel(px[_map.LiveTarget], py[_map.LiveTarget]);
                double rr = r + (Compact ? 3 : 5);
                var ring = new Ellipse
                {
                    Width = 2 * rr,
                    Height = 2 * rr,
                    Stroke = R("AccentFillColorDefaultBrush"),
                    StrokeThickness = 2,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(ring, c.X - rr);
                Canvas.SetTop(ring, c.Y - rr);
                OverlayCanvas.Children.Add(ring);
            }
        }

        if (_map.Points.Count > 0)
        {
            var done = new GeometryGroup();
            foreach (var p in _map.Points)
                done.Children.Add(new EllipseGeometry { Center = DataToPixel(p.X, p.Y), RadiusX = r, RadiusY = r });
            OverlayCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = done,
                Fill = R("TextFillColorPrimaryBrush"),
                Stroke = R("SolidBackgroundFillColorBaseBrush"),
                StrokeThickness = 0.75,
                IsHitTestVisible = false,
            });
        }

        if (!string.IsNullOrEmpty(_map.LiveStatus))
        {
            var text = new TextBlock
            {
                Text = _map.LiveStatus,
                FontSize = Compact ? 10 : 12,
                Foreground = R("TextFillColorSecondaryBrush"),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(text, 6);
            Canvas.SetTop(text, 4);
            OverlayCanvas.Children.Add(text);
        }
    }

    private static string FormatValue(double v)
    {
        double a = Math.Abs(v);
        if (a != 0 && (a < 0.01 || a >= 100000)) return v.ToString("0.##e+0");
        return v.ToString(a < 10 ? "0.###" : "0.#");
    }

    /// <summary>Perimeter outline indicating the substrate shape at the plotted extent.</summary>
    private void DrawOutline()
    {
        // Being measured: the recipe's whole substrate, on the screen's own background.
        if (_map.IsLive && _map.XSize > 0)
        {
            double w = _map.XSize, h = _map.SubstrateShape == MapSubstrateShape.Rectangle && _map.YSize > 0 ? _map.YSize : w;
            Shape live = _map.SubstrateShape == MapSubstrateShape.Rectangle ? new Rectangle() : new Ellipse();
            live.Width = w * _scale;
            live.Height = h * _scale;
            live.Stroke = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            live.StrokeThickness = 1.5;
            live.IsHitTestVisible = false;
            var tl = DataToPixel(-w / 2, h / 2);
            Canvas.SetLeft(live, tl.X);
            Canvas.SetTop(live, tl.Y);
            OverlayCanvas.Children.Add(live);
            return;
        }

        var stroke = new SolidColorBrush(Color.FromArgb(255, 130, 130, 130));

        // Auto-detected circular sample: a true (vector, compositor-anti-aliased) circle.
        if (_map.HasCircleOutline)
        {
            double r = _map.OutlineRadius;
            var tl = DataToPixel(_map.OutlineCenterX - r, _map.OutlineCenterY + r);
            var circle = new Ellipse
            {
                Width = 2.0 * r * _scale,
                Height = 2.0 * r * _scale,
                Stroke = stroke,
                StrokeThickness = 1.25,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(circle, tl.X);
            Canvas.SetTop(circle, tl.Y);
            OverlayCanvas.Children.Add(circle);
            return;
        }

        // Auto-detected sample outline: a smooth closed polygon around the measurement points.
        if (_map.HasOutline)
        {
            var poly = new Polygon
            {
                Stroke = stroke,
                StrokeThickness = 1.25,
                IsHitTestVisible = false,
            };
            for (int i = 0; i < _map.OutlineX.Length; i++)
                poly.Points.Add(DataToPixel(_map.OutlineX[i], _map.OutlineY[i]));
            OverlayCanvas.Children.Add(poly);
            return;
        }

        Shape outline;
        if (_map.SubstrateShape == MapSubstrateShape.Circle)
            outline = new Ellipse();
        else
            outline = new Rectangle();

        outline.Width = _drawWidth;
        outline.Height = _drawHeight;
        outline.Stroke = stroke;
        outline.StrokeThickness = 1.25;
        outline.IsHitTestVisible = false;
        Canvas.SetLeft(outline, _offsetX);
        Canvas.SetTop(outline, _offsetY);
        OverlayCanvas.Children.Add(outline);
    }

    /// <summary>White highlight rings for the selected points (the only per-point XAML elements).</summary>
    private void DrawSelectionHighlights()
    {
        if (_selected.Count == 0) return;

        double w = MapArea.ActualWidth, h = MapArea.ActualHeight;
        double baseSize = Compact ? Math.Max(3, MarkerSize * 0.6) : MarkerSize;
        double size = baseSize + 5;

        foreach (int i in _selected)
        {
            if (i < 0 || i >= _map.Points.Count) continue;
            var pos = DataToPixel(_map.Points[i].X, _map.Points[i].Y);
            if (pos.X < -20 || pos.X > w + 20 || pos.Y < -20 || pos.Y > h + 20) continue;

            var ring = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = new SolidColorBrush(Colors.Black),
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(ring, pos.X - size / 2.0);
            Canvas.SetTop(ring, pos.Y - size / 2.0);
            OverlayCanvas.Children.Add(ring);
        }
    }

    private void DrawColorbar()
    {
        const int barH = 128;
        var pixels = new byte[barH * 4];
        for (int i = 0; i < barH; i++)
        {
            double t = 1.0 - i / (double)(barH - 1); // top = max
            var c = ColorRamp(t);
            int o = i * 4;
            pixels[o] = c.B;
            pixels[o + 1] = c.G;
            pixels[o + 2] = c.R;
            pixels[o + 3] = 255;
        }

        var bmp = new WriteableBitmap(1, barH);
        using (var stream = bmp.PixelBuffer.AsStream())
            stream.Write(pixels, 0, pixels.Length);
        bmp.Invalidate();
        ColorbarImage.Source = bmp;
    }

    /// <summary>Blue-cyan-green-yellow-red ramp (t in [0,1]).</summary>
    internal static Color ColorRamp(double t)
    {
        t = Math.Clamp(t, 0, 1);
        double r, g, b;
        if (t < 0.25) { r = 0; g = 4 * t; b = 1; }
        else if (t < 0.5) { r = 0; g = 1; b = 1 - 4 * (t - 0.25); }
        else if (t < 0.75) { r = 4 * (t - 0.5); g = 1; b = 0; }
        else { r = 1; g = 1 - 4 * (t - 0.75); b = 0; }

        return Color.FromArgb(255,
            (byte)Math.Round(255 * Math.Clamp(r, 0, 1)),
            (byte)Math.Round(255 * Math.Clamp(g, 0, 1)),
            (byte)Math.Round(255 * Math.Clamp(b, 0, 1)));
    }

    // ---- Zoom / pan / rubber band -------------------------------------------

    private void MapArea_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_map == null || !ComputeTransform()) return;

        var pt = e.GetCurrentPoint(MapArea);
        double factor = pt.Properties.MouseWheelDelta > 0 ? 1.25 : 1.0 / 1.25;
        double newZoom = Math.Clamp(_zoom * factor, 1.0, MaxZoom);
        if (Math.Abs(newZoom - _zoom) < 1e-9) return;

        // Keep the data point under the cursor stationary while zooming.
        var (dx, dy) = PixelToData(pt.Position);
        _zoom = newZoom;

        if (_zoom <= 1.0 + 1e-9)
        {
            _zoom = 1.0;
            _panCx = _panCy = 0;
        }
        else
        {
            double w = MapArea.ActualWidth, h = MapArea.ActualHeight;
            double margin = Compact ? 4 : 8;
            double sNew = Math.Min((w - 2 * margin) / _extentX, (h - 2 * margin) / _extentY) * _zoom;
            _panCx = dx - (pt.Position.X - w / 2.0) / sNew;
            _panCy = dy + (pt.Position.Y - h / 2.0) / sNew;
            ClampPan();
        }

        Redraw();
        e.Handled = true;
    }

    private void MapArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ResetView();
        e.Handled = true;
    }

    private void MapArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_map == null || _map.Points.Count == 0) return;

        var pt = e.GetCurrentPoint(MapArea);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _pointerDown = true;
        _dragMoved = false;
        _panning = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
        _dragStartPos = pt.Position;
        _dragCurrentPos = pt.Position;
        _dragStartPanCx = _panCx;
        _dragStartPanCy = _panCy;
        MapArea.CapturePointer(e.Pointer);
    }

    private void MapArea_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown) return;

        _dragCurrentPos = e.GetCurrentPoint(MapArea).Position;
        double dxPx = _dragCurrentPos.X - _dragStartPos.X;
        double dyPx = _dragCurrentPos.Y - _dragStartPos.Y;

        if (!_dragMoved && Math.Abs(dxPx) < DragThresholdPx && Math.Abs(dyPx) < DragThresholdPx)
            return;

        _dragMoved = true;

        if (_panning)
        {
            // Pan: shift the last frame (cheap) and redraw the overlay; full re-render on release.
            if (_zoom > 1.0 && _scale > 0)
            {
                _panCx = _dragStartPanCx - dxPx / _scale;
                _panCy = _dragStartPanCy + dyPx / _scale;
                ClampPan();
                ComputeTransform();
                if (_heatmapValid)
                {
                    var shift = new TranslateTransform
                    {
                        X = -(_panCx - _renderedPanCx) * _scale,
                        Y = (_panCy - _renderedPanCy) * _scale,
                    };
                    HeatmapImage.RenderTransform = shift;
                    MarkerImage.RenderTransform = shift;
                }

                DrawOverlay();
            }
        }
        else
        {
            UpdateRubberBand();
        }
    }

    private void MapArea_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        MapArea.ReleasePointerCapture(e.Pointer);
        RemoveRubberBand();

        if (!_dragMoved)
        {
            // A press-release without movement is a selection click.
            HandleSelectionClick(e.GetCurrentPoint(MapArea).Position, e.KeyModifiers);
            e.Handled = true;
            return;
        }

        if (_panning)
        {
            // Re-render the heatmap at the final pan position (also refreshes the auto Z scale).
            Redraw();
            return;
        }

        ZoomToRubberBand(_dragStartPos, e.GetCurrentPoint(MapArea).Position);
        e.Handled = true;
    }

    private void UpdateRubberBand()
    {
        if (_rubberBand == null)
        {
            _rubberBand = new Rectangle
            {
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 1.0,
                StrokeDashArray = new DoubleCollection { 3, 3 },
                Fill = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                IsHitTestVisible = false,
            };
            OverlayCanvas.Children.Add(_rubberBand);
        }

        double x = Math.Min(_dragStartPos.X, _dragCurrentPos.X);
        double y = Math.Min(_dragStartPos.Y, _dragCurrentPos.Y);
        _rubberBand.Width = Math.Abs(_dragCurrentPos.X - _dragStartPos.X);
        _rubberBand.Height = Math.Abs(_dragCurrentPos.Y - _dragStartPos.Y);
        Canvas.SetLeft(_rubberBand, x);
        Canvas.SetTop(_rubberBand, y);
    }

    private void RemoveRubberBand()
    {
        if (_rubberBand != null)
        {
            OverlayCanvas.Children.Remove(_rubberBand);
            _rubberBand = null;
        }
    }

    private void ZoomToRubberBand(Point a, Point b)
    {
        if (!ComputeTransform()) return;

        double rectW = Math.Abs(b.X - a.X);
        double rectH = Math.Abs(b.Y - a.Y);
        if (rectW < 8 || rectH < 8) { DrawOverlay(); return; } // too small to be a deliberate zoom

        var (x1, y1) = PixelToData(a);
        var (x2, y2) = PixelToData(b);
        double dataW = Math.Abs(x2 - x1);
        double dataH = Math.Abs(y1 - y2);
        if (dataW <= 0 || dataH <= 0) { DrawOverlay(); return; }

        double w = MapArea.ActualWidth, h = MapArea.ActualHeight;
        double margin = Compact ? 4 : 8;
        double baseScale = Math.Min((w - 2 * margin) / _extentX, (h - 2 * margin) / _extentY);

        // Scale so the selected region fills the viewport.
        double targetScale = Math.Min(w / dataW, h / dataH);
        _zoom = Math.Clamp(targetScale / baseScale, 1.0, MaxZoom);
        _panCx = (x1 + x2) / 2.0;
        _panCy = (y1 + y2) / 2.0;
        ClampPan();
        Redraw();
    }

    // ---- Right-click menu -----------------------------------------------------

    private void MapArea_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_map == null) return;
        if (!ComputeTransform()) return;

        var pos = e.GetPosition(MapArea);
        int hit = HitTestPoint(pos);

        var menu = new MenuFlyout();

        if (hit >= 0 && PointDeleteRequested != null)   // only where the host deletes points
        {
            var del = new MenuFlyoutItem
            {
                Text = $"Delete point {_map.PointLabel(hit)}",
                Icon = new FontIcon { Glyph = "\uE74D" },
            };
            int hitIdx = hit;
            del.Click += (_, _) => PointDeleteRequested?.Invoke(this, hitIdx);
            menu.Items.Add(del);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var setZ = new MenuFlyoutItem { Text = "Set Z scale...", Icon = new FontIcon { Glyph = "\uE9E9" } };
        setZ.Click += async (_, _) => await ShowZScaleDialogAsync();
        menu.Items.Add(setZ);

        var autoZ = new MenuFlyoutItem
        {
            Text = "Auto Z scale",
            IsEnabled = double.IsFinite(_zManualMin),
        };
        autoZ.Click += (_, _) => AutoZScale();
        menu.Items.Add(autoZ);

        var reset = new MenuFlyoutItem { Text = "Reset view", Icon = new FontIcon { Glyph = "\uE9A6" } };
        reset.Click += (_, _) => ResetView();
        menu.Items.Add(reset);

        menu.Items.Add(new MenuFlyoutSeparator());
        var stats = new ToggleMenuFlyoutItem { Text = "Show statistics", IsChecked = _showStatistics };
        stats.Click += (_, _) =>
        {
            if (ShowStatisticsChanged != null) ShowStatisticsChanged(this, stats.IsChecked);
            else ShowStatistics = stats.IsChecked;
        };
        menu.Items.Add(stats);
        var copyStats = new MenuFlyoutItem
        {
            Text = "Copy statistics",
            Icon = new FontIcon { Glyph = "\uE8C8" },
            IsEnabled = _values.Any(double.IsFinite),
        };
        copyStats.Click += (_, _) => CopyStatistics();
        menu.Items.Add(copyStats);

        if (Allow3D)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var show3d = new MenuFlyoutItem { Text = "Show in 3D", Icon = new FontIcon { Glyph = "\uE809" } };
            show3d.Click += (_, _) => Show3DRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(show3d);
        }

        menu.ShowAt(MapArea, pos);
        e.Handled = true;
    }

    private async Task ShowZScaleDialogAsync()
    {
        var minBox = new NumberBox
        {
            Header = "Z minimum",
            Value = double.IsFinite(_zManualMin) ? _zManualMin : _zMin,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var maxBox = new NumberBox
        {
            Header = "Z maximum",
            Value = double.IsFinite(_zManualMax) ? _zManualMax : _zMax,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var dialog = new ContentDialog
        {
            Title = "Z (color) scale",
            Content = new StackPanel { Spacing = 10, MinWidth = 260, Children = { minBox, maxBox } },
            PrimaryButtonText = "Apply",
            SecondaryButtonText = "Auto",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (double.IsFinite(minBox.Value) && double.IsFinite(maxBox.Value) && maxBox.Value > minBox.Value)
                SetZScale(minBox.Value, maxBox.Value);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            AutoZScale();
        }
    }

    // ---- Selection ----------------------------------------------------------

    /// <summary>Index of the map point within the click radius of a canvas position, or -1.</summary>
    private int HitTestPoint(Point position)
    {
        int best = -1;
        double bestD2 = ClickRadiusPx * ClickRadiusPx;
        for (int i = 0; i < _map.Points.Count; i++)
        {
            var pos = DataToPixel(_map.Points[i].X, _map.Points[i].Y);
            double dx = pos.X - position.X;
            double dy = pos.Y - position.Y;
            double d2 = dx * dx + dy * dy;
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = i;
            }
        }

        return best;
    }

    private void HandleSelectionClick(Point position, VirtualKeyModifiers modifiers)
    {
        if (_map == null || _map.Points.Count == 0) return;
        if (!ComputeTransform()) return;

        int best = HitTestPoint(position);
        if (best < 0) return;

        bool ctrl = modifiers.HasFlag(VirtualKeyModifiers.Control);
        List<int> requested;
        if (ctrl || ToggleSelection)
        {
            requested = new List<int>(_selected);
            if (requested.Contains(best))
            {
                if (requested.Count > 1 || ToggleSelection) requested.Remove(best); // keep at least one selected (not when picking points)
            }
            else
            {
                requested.Add(best);
            }
        }
        else
        {
            requested = new List<int> { best };
        }

        SelectionRequested?.Invoke(this, requested);
    }
}
