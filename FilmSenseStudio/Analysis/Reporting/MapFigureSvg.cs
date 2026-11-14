#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis.Reporting;

/// <summary>A map heatmap rendered off-screen (see MapPlot.RenderStatic): straight-alpha RGBA pixels, the data → pixel
/// transform px = OffsetX + (x + ExtentX/2)·Scale, py = OffsetY + (ExtentY/2 − y)·Scale, and the color range.</summary>
public sealed record MapRaster(byte[] Rgba, int Width, int Height, double Scale, double OffsetX, double OffsetY,
    double ExtentX, double ExtentY, double ZMin, double ZMax);

/// <summary>
/// The report's map figure as SVG: the heatmap (embedded PNG), the substrate outline, the measurement points with the
/// reported point ringed, mm axes, and a colorbar whose gradient reproduces MapPlot's blue-cyan-green-yellow-red ramp
/// exactly (it is piecewise linear between those five stops).
/// </summary>
public static class MapFigureSvg
{
    // Figure layout in CSS px (the figure is shown about this size, two per row on the page).
    private const double W = 350, H = 300;
    private const double BoxX = 46, BoxY = 8, Box = 240;
    private const double BarX = 300, BarW = 11;

    /// <summary>The pixel size to render the heatmap at for this figure (2x for print sharpness).</summary>
    public const int RasterSize = (int)(Box * 2);

    public static string Build(MapData map, MapRaster raster, int highlightPoint, string id)
    {
        double k = Box / raster.Width;
        double ex = raster.ExtentX, ey = raster.ExtentY;
        (double X, double Y) Fig(double x, double y) =>
            (BoxX + (raster.OffsetX + (x + ex / 2.0) * raster.Scale) * k,
             BoxY + (raster.OffsetY + (ey / 2.0 - y) * raster.Scale) * k);

        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {N(W)} {N(H)}\" class=\"mapfig\">\n");
        sb.Append($"<defs><linearGradient id=\"{id}-ramp\" x1=\"0\" y1=\"1\" x2=\"0\" y2=\"0\">")
          .Append("<stop offset=\"0\" stop-color=\"#0000FF\"/><stop offset=\"0.25\" stop-color=\"#00FFFF\"/>")
          .Append("<stop offset=\"0.5\" stop-color=\"#00FF00\"/><stop offset=\"0.75\" stop-color=\"#FFFF00\"/>")
          .Append("<stop offset=\"1\" stop-color=\"#FF0000\"/></linearGradient>")
          .Append($"<clipPath id=\"{id}-clip\"><rect x=\"{N(BoxX)}\" y=\"{N(BoxY)}\" width=\"{N(Box)}\" height=\"{N(Box)}\"/></clipPath></defs>\n");

        string png = Convert.ToBase64String(PngWriter.Encode(raster.Rgba, raster.Width, raster.Height));
        sb.Append($"<image x=\"{N(BoxX)}\" y=\"{N(BoxY)}\" width=\"{N(Box)}\" height=\"{N(Box * raster.Height / raster.Width)}\" ")
          .Append($"preserveAspectRatio=\"none\" href=\"data:image/png;base64,{png}\"/>\n");

        // Substrate outline.
        sb.Append($"<g clip-path=\"url(#{id}-clip)\" fill=\"none\" stroke=\"#828282\" stroke-width=\"1\">");
        if (map.HasCircleOutline || (!map.HasOutline && map.SubstrateShape == MapSubstrateShape.Circle))
        {
            double cx = map.HasCircleOutline ? map.OutlineCenterX : 0, cy = map.HasCircleOutline ? map.OutlineCenterY : 0;
            double r = map.HasCircleOutline ? map.OutlineRadius : ex / 2.0;
            var c = Fig(cx, cy);
            sb.Append($"<circle cx=\"{N(c.X)}\" cy=\"{N(c.Y)}\" r=\"{N(r * raster.Scale * k)}\"/>");
        }
        else if (map.HasOutline)
        {
            sb.Append("<polygon points=\"");
            for (int i = 0; i < map.OutlineX.Length; i++)
            {
                var p = Fig(map.OutlineX[i], map.OutlineY[i]);
                sb.Append(N(p.X)).Append(',').Append(N(p.Y)).Append(' ');
            }

            sb.Append("\"/>");
        }
        else
        {
            var a = Fig(-ex / 2.0, ey / 2.0);
            var b = Fig(ex / 2.0, -ey / 2.0);
            sb.Append($"<rect x=\"{N(a.X)}\" y=\"{N(a.Y)}\" width=\"{N(b.X - a.X)}\" height=\"{N(b.Y - a.Y)}\"/>");
        }

        sb.Append("</g>\n");

        // Measurement points, then the reported point on top.
        sb.Append($"<g clip-path=\"url(#{id}-clip)\" fill=\"#000\" fill-opacity=\"0.7\">");
        foreach (var pt in map.Points)
        {
            var p = Fig(pt.X, pt.Y);
            sb.Append($"<circle cx=\"{N(p.X)}\" cy=\"{N(p.Y)}\" r=\"1.3\"/>");
        }

        sb.Append("</g>\n");
        if (highlightPoint >= 0 && highlightPoint < map.Points.Count)
        {
            var p = Fig(map.Points[highlightPoint].X, map.Points[highlightPoint].Y);
            sb.Append($"<circle cx=\"{N(p.X)}\" cy=\"{N(p.Y)}\" r=\"4.2\" fill=\"#fff\" stroke=\"#000\" stroke-width=\"1.4\"/>\n");
        }

        // Frame and mm axes.
        sb.Append($"<rect x=\"{N(BoxX)}\" y=\"{N(BoxY)}\" width=\"{N(Box)}\" height=\"{N(Box)}\" fill=\"none\" stroke=\"#9a9a9a\" stroke-width=\"0.8\"/>\n");
        double xLo = (0 - raster.OffsetX) / raster.Scale - ex / 2.0;
        double xHi = (raster.Width - raster.OffsetX) / raster.Scale - ex / 2.0;
        double yHi = ey / 2.0 - (0 - raster.OffsetY) / raster.Scale;
        double yLo = ey / 2.0 - (raster.Height - raster.OffsetY) / raster.Scale;

        sb.Append("<g font-size=\"9.5\" fill=\"#333\" stroke=\"none\">");
        foreach (double t in NiceTicks(xLo, xHi, 5))
        {
            double px = Fig(t, 0).X;
            sb.Append($"<line x1=\"{N(px)}\" y1=\"{N(BoxY + Box)}\" x2=\"{N(px)}\" y2=\"{N(BoxY + Box + 4)}\" stroke=\"#9a9a9a\" stroke-width=\"0.8\"/>");
            sb.Append($"<text x=\"{N(px)}\" y=\"{N(BoxY + Box + 15)}\" text-anchor=\"middle\">{Tick(t)}</text>");
        }

        foreach (double t in NiceTicks(yLo, yHi, 5))
        {
            double py = Fig(0, t).Y;
            sb.Append($"<line x1=\"{N(BoxX - 4)}\" y1=\"{N(py)}\" x2=\"{N(BoxX)}\" y2=\"{N(py)}\" stroke=\"#9a9a9a\" stroke-width=\"0.8\"/>");
            sb.Append($"<text x=\"{N(BoxX - 6)}\" y=\"{N(py + 3.3)}\" text-anchor=\"end\">{Tick(t)}</text>");
        }

        sb.Append($"<text x=\"{N(BoxX + Box / 2)}\" y=\"{N(BoxY + Box + 31)}\" text-anchor=\"middle\" font-size=\"10.5\">X [mm]</text>");
        sb.Append($"<text x=\"11\" y=\"{N(BoxY + Box / 2)}\" text-anchor=\"middle\" font-size=\"10.5\" transform=\"rotate(-90 11 {N(BoxY + Box / 2)})\">Y [mm]</text>");

        // Colorbar with five labels (max at the top).
        sb.Append($"<rect x=\"{N(BarX)}\" y=\"{N(BoxY)}\" width=\"{N(BarW)}\" height=\"{N(Box)}\" fill=\"url(#{id}-ramp)\" stroke=\"#9a9a9a\" stroke-width=\"0.6\"/>");
        for (int i = 0; i <= 4; i++)
        {
            double f = i / 4.0;
            double v = raster.ZMin + f * (raster.ZMax - raster.ZMin);
            double py = BoxY + Box * (1 - f);
            sb.Append($"<line x1=\"{N(BarX + BarW)}\" y1=\"{N(py)}\" x2=\"{N(BarX + BarW + 3)}\" y2=\"{N(py)}\" stroke=\"#9a9a9a\" stroke-width=\"0.6\"/>");
            sb.Append($"<text x=\"{N(BarX + BarW + 5)}\" y=\"{N(py + 3.3)}\">{Value(v)}</text>");
        }

        sb.Append("</g>\n</svg>\n");
        return sb.ToString();
    }

    /// <summary>Round tick positions (1-2-5 steps) inside [lo, hi].</summary>
    internal static List<double> NiceTicks(double lo, double hi, int target)
    {
        var ticks = new List<double>();
        if (!(hi > lo) || !double.IsFinite(lo) || !double.IsFinite(hi)) return ticks;
        double raw = (hi - lo) / Math.Max(1, target);
        double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double f = raw / mag;
        double step = mag * (f < 1.5 ? 1 : f < 3 ? 2 : f < 7 ? 5 : 10);
        for (double t = Math.Ceiling(lo / step) * step; t <= hi + step * 1e-9; t += step)
            ticks.Add(Math.Abs(t) < step * 1e-9 ? 0 : t);
        return ticks;
    }

    private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Tick(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Colorbar label: 4 significant digits, exponent form for very small or large magnitudes.</summary>
    internal static string Value(double v)
    {
        double a = Math.Abs(v);
        if (a != 0 && (a < 0.01 || a >= 100000)) return v.ToString("0.###e+0", CultureInfo.InvariantCulture);
        return v.ToString("G4", CultureInfo.InvariantCulture);
    }
}
