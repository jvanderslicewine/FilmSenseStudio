using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Controls;
using Windows.UI;

namespace FilmSenseStudio.ViewModels;

/// <summary>One Plot Studio series: the curve, its visibility, and the look it ARRIVED with
/// (the "Default" style restores OriginalColor / OriginalLineStyle / OriginalThickness).</summary>
public sealed class StudioSeriesModel
{
    public PlotSeries Series = null!;
    public bool Visible = true;

    /// <summary>Transient UI selection (click / Shift-range / Ctrl-toggle in the series panel).</summary>
    public bool Selected;

    /// <summary>Order in which this row was added to the current selection (monotonic). "Colors
    /// from palette" assigns colors in this order, so picking curves in a consistent sequence
    /// gives them matching colors across selections — useful for comparing equal-size groups.</summary>
    public int SelectionSeq;

    public readonly List<PlotSeries> Trendlines = new();

    /// <summary>Set for curves from a calibration log: which log record each point is, so the X axis can be
    /// switched (time, temperature, ...) and selected records followed across the switch.</summary>
    public CalibrationCurve? Calibration;

    public Color OriginalColor;
    public PlotLineStyle OriginalLineStyle;
    public double OriginalThickness = 2;

    public static StudioSeriesModel From(PlotSeries s) => new()
    {
        Series = s,
        OriginalColor = s.Color,
        OriginalLineStyle = s.LineStyle != PlotLineStyle.Solid ? s.LineStyle
            : s.IsDashed ? PlotLineStyle.Dash : PlotLineStyle.Solid,
        OriginalThickness = s.Thickness,
    };
}

/// <summary>A Plot Studio curve's link to its calibration log: the record (row) of each point.</summary>
public sealed class CalibrationCurve
{
    public Analysis.CalibrationLog Log = null!;
    public int[] Records = Array.Empty<int>();
}

/// <summary>
/// The single Plot Studio workspace. It lives OUTSIDE the page so navigating away and back (or
/// adding plots before the page ever opens) never loses content. "Add to Plot Studio" on any plot
/// appends snapshots here and asks the shell to show the Plot Studio page.
/// </summary>
public static class PlotStudioState
{
    public static readonly List<StudioSeriesModel> Series = new();

    public static string XTitle = string.Empty;
    public static string Title = "Plot Studio";

    // Plot-level view options preserved across page navigations.
    public static bool LogX;
    public static bool LogY1;
    public static bool LogY2;
    public static bool EnergyScale;
    public static int CursorMode;

    public static readonly List<PlotTextAnnotation> TextAnnotations = new();
    public static readonly List<PlotShadedRegion> ShadedRegions = new();
    public static readonly List<(double X, double Y, string Label, string YAxisId)> PointAnnotations = new();

    public static int ImportColorIx;

    /// <summary>Asks the shell to select the Plot Studio nav item (opening the page).</summary>
    public static event Action? OpenRequested;

    /// <summary>Raised after series are added so an already-open page refreshes.</summary>
    public static event Action? Changed;

    // ---- Global undo (Ctrl+Z / Ctrl+Y) -----------------------------------

    /// <summary>One row's restorable bits: the row object itself (rows survive removal inside
    /// mementos) plus the styling that mutations touch. X/Y arrays are shared by reference —
    /// nothing rewrites them in place — so mementos are cheap.</summary>
    private sealed record RowSnap(
        StudioSeriesModel Row, string Name, Windows.UI.Color Color, PlotLineStyle LineStyle,
        bool IsDashed, bool IsScatter, double Thickness, double MarkerSize, string YAxisId, bool Visible,
        List<PlotSeries> Trendlines);

    private static object CaptureUndoState() => Series
        .Select(m => new RowSnap(m, m.Series.Name, m.Series.Color, m.Series.LineStyle,
            m.Series.IsDashed, m.Series.IsScatter, m.Series.Thickness, m.Series.MarkerSize, m.Series.YAxisId, m.Visible,
            new List<PlotSeries>(m.Trendlines)))
        .ToList();

    private static void RestoreUndoState(object? state)
    {
        if (state is not List<RowSnap> snaps) return;
        Series.Clear();
        foreach (var s in snaps)
        {
            s.Row.Series.Name = s.Name;
            s.Row.Series.Color = s.Color;
            s.Row.Series.LineStyle = s.LineStyle;
            s.Row.Series.IsDashed = s.IsDashed;
            s.Row.Series.IsScatter = s.IsScatter;
            s.Row.Series.Thickness = s.Thickness;
            s.Row.Series.MarkerSize = s.MarkerSize;
            s.Row.Series.YAxisId = s.YAxisId;
            s.Row.Visible = s.Visible;
            s.Row.Trendlines.Clear();
            s.Row.Trendlines.AddRange(s.Trendlines);
            Series.Add(s.Row);
        }

        Changed?.Invoke();   // an open page rebuilds its panel and plot
    }

    /// <summary>Records an undo point BEFORE a studio mutation (add/remove/reorder/restyle).
    /// Rapid repeats of the same gesture coalesce via <paramref name="coalesceKey"/>.</summary>
    public static void PushUndo(string description, string? coalesceKey = null)
        => Services.UndoService.Instance.Push(
            $"Plot Studio: {description}", CaptureUndoState(), CaptureUndoState, RestoreUndoState, coalesceKey);

    public static string UniqueName(string baseName)
    {
        string name = baseName;
        for (int suffix = 2; Series.Any(s => s.Series.Name == name); suffix++)
            name = $"{baseName} ({suffix})";
        return name;
    }

    public static PlotSeries Clone(PlotSeries s) => new()
    {
        X = (double[])s.X.Clone(),
        Y = (double[])s.Y.Clone(),
        YError = s.YError is null ? null : (double[])s.YError.Clone(),
        Color = s.Color,
        Thickness = s.Thickness,
        Name = s.Name,
        IsDashed = s.IsDashed,
        LineStyle = s.LineStyle,
        IsScatter = s.IsScatter,
        IsOutline = s.IsOutline,
        MarkerSize = s.MarkerSize,
        FillOpacity = s.FillOpacity,
        YAxisId = s.YAxisId,
        YAxisLabel = s.YAxisLabel,
    };

    /// <summary>Appends a snapshot of a plot's series (styling included). Opens the Plot Studio
    /// page only when <paramref name="open"/> is true (Shift+click on the menu item).</summary>
    public static void AddPlot(ScatterPlot source, bool open = false)
    {
        PushUndo("add plot");
        bool wasEmpty = Series.Count == 0;
        foreach (var s in source.Series ?? Enumerable.Empty<PlotSeries>())
        {
            if (s.X.Length == 0 || s.Y.Length == 0) continue;
            var clone = Clone(s);
            // Bake the source plot's legend recoloring into the snapshot.
            if (!string.IsNullOrWhiteSpace(clone.Name)
                && source.GetSeriesColorOverride(clone.Name) is { } userColor)
            {
                clone.Color = userColor;
            }

            // "/"-prefixed names (legend-hidden model curves) become normal named curves here —
            // in the studio you WANT "Psi Model" labeled and addressable.
            string baseName = clone.Name.TrimStart('/');
            clone.Name = UniqueName(string.IsNullOrWhiteSpace(baseName) ? "Series" : baseName);
            Series.Add(StudioSeriesModel.From(clone));
        }

        if (wasEmpty)
        {
            // The first plot added defines the X axis; the plot title is auto-derived from the
            // Y-axis content on every studio rebuild.
            XTitle = source.XAxisTitle;
        }

        Changed?.Invoke();
        if (open) OpenRequested?.Invoke();
    }

    /// <summary>Appends ready-made series (a chart that is not a <see cref="ScatterPlot"/>, e.g. the Signal Display's LED
    /// shapes); the first set added to an empty studio sets the X title.</summary>
    public static void AddSeries(IEnumerable<PlotSeries> series, string xTitle, string description, bool open = false)
    {
        PushUndo(description);
        bool wasEmpty = Series.Count == 0;
        foreach (var s in series)
        {
            if (s.X.Length == 0 || s.Y.Length == 0) continue;
            var clone = Clone(s);
            clone.Name = UniqueName(string.IsNullOrWhiteSpace(clone.Name) ? "Series" : clone.Name);
            Series.Add(StudioSeriesModel.From(clone));
        }
        if (wasEmpty) XTitle = xTitle;
        Changed?.Invoke();
        if (open) OpenRequested?.Invoke();
    }
}
