#nullable enable
using System.Collections.Generic;

namespace FilmSenseStudio.Analysis.Reporting;

public enum ReportKind
{
    Single,
    MultiSample,
    Map,
    Dynamic,
}

/// <summary>Which ellipsometric channel a raw-data plot shows.</summary>
public enum RawChannel
{
    Psi,
    Delta,
    PsiDelta,
}

/// <summary>What the Analysis Report contains. Defaults come from <see cref="ReportDataBuilder.Defaults"/>.</summary>
public sealed class ReportOptions
{
    public ReportKind Kind { get; set; }

    public string Title { get; set; } = "Analysis Report";

    public string Notes { get; set; } = string.Empty;

    public bool IncludeModel { get; set; } = true;

    public bool IncludeParameters { get; set; } = true;

    public bool IncludeSpectrum { get; set; } = true;

    public bool IncludeOptical { get; set; } = true;

    public bool IncludeMsa { get; set; } = true;

    /// <summary>Raw data channel: the spectrum's for a single or multi-sample analysis, the raw-data map's for a map,
    /// the vs-time plots' for dynamic data. (The reported point's spectrum of a map or dynamic series is Psi & Delta.)</summary>
    public RawChannel Raw { get; set; } = RawChannel.PsiDelta;

    /// <summary>Layers (list index) whose optical constants are plotted.</summary>
    public List<int> OpticalLayers { get; set; } = new();

    /// <summary>Map point or dynamic time point whose fit is reported in detail.</summary>
    public int PointIndex { get; set; } = -1;

    /// <summary>Map: the raw-data map(s) / dynamic: the raw data vs time.</summary>
    public bool IncludeRawOverview { get; set; } = true;

    /// <summary>Map: wavelength index of the raw-data map.</summary>
    public int MapWavelengthIndex { get; set; }

    /// <summary>Dynamic: wavelength indices of the raw-data vs time plot.</summary>
    public List<int> TimeWavelengths { get; set; } = new();

    /// <summary>Map / dynamic: the results shown across the map (contour maps) or vs time (scatter plots).</summary>
    public List<string> Quantities { get; set; } = new();

    public bool A4 { get; set; }
}

/// <summary>The report's content, independent of how it is written (see <see cref="ReportHtmlWriter"/>).</summary>
public sealed class ReportDocument
{
    public string Title { get; set; } = string.Empty;

    public string KindLabel { get; set; } = string.Empty;

    public string Generated { get; set; } = string.Empty;

    public string AppVersion { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    /// <summary>The headline facts: data file, reported point, Fit Diff, angle, wavelengths.</summary>
    public List<(string Label, string Value)> Summary { get; } = new();

    public List<ReportSection> Sections { get; } = new();

    public bool A4 { get; set; }
}

public sealed class ReportSection
{
    public ReportSection(string heading) => Heading = heading;

    public string Heading { get; }

    public string? Intro { get; set; }

    public List<ReportBlock> Blocks { get; } = new();
}

public abstract class ReportBlock
{
}

/// <summary>The model stack (top layer first) plus model-level options ("Backside reflection", ...).</summary>
public sealed class StackBlock : ReportBlock
{
    public IReadOnlyList<ModelStackLines.StackLayer> Layers { get; set; } = new List<ModelStackLines.StackLayer>();

    public List<string> Options { get; } = new();
}

public enum RowStyle
{
    Normal,

    /// <summary>Poorly determined (90 % limit above a tenth of the value).</summary>
    Poor,

    /// <summary>Fixed at a value found by a multi-sample analysis.</summary>
    Msa,

    /// <summary>A derived quantity (Additional Parameter).</summary>
    Derived,

    /// <summary>A group heading spanning the table.</summary>
    Group,
}

public sealed record ReportRow(string[] Cells, RowStyle Style = RowStyle.Normal);

public sealed class TableBlock : ReportBlock
{
    public string? Caption { get; set; }

    public string[] Columns { get; set; } = System.Array.Empty<string>();

    public List<ReportRow> Rows { get; } = new();

    public string? Note { get; set; }
}

/// <summary>A figure: inline SVG (filled in once rendered), a caption, and optional statistics under it.
/// <see cref="Half"/> figures sit two per row.</summary>
public sealed class FigureBlock : ReportBlock
{
    public string Caption { get; set; } = string.Empty;

    public string? Svg { get; set; }

    public bool Half { get; set; }

    public IReadOnlyList<(string Name, string Value)>? Stats { get; set; }
}

public sealed class ParagraphBlock : ReportBlock
{
    public ParagraphBlock(string text) => Text = text;

    public string Text { get; }
}

/// <summary>Per-point results for the optional tab-separated text file: one column per header, one value per point.</summary>
public sealed class PerPointTable
{
    public List<string> Headers { get; } = new();

    public List<double[]> Columns { get; } = new();

    public void Add(string header, double[] values)
    {
        Headers.Add(header);
        Columns.Add(values);
    }
}
