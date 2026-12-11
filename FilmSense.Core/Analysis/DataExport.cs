#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

/// <summary>One dataset of the Data Export window: a Single Point measurement or a map, with the results of the last
/// analysis (the fitted parameters and the RMSE, or what a map file stores).</summary>
public sealed class ExportDataset
{
    /// <summary>The name of the fit quality among the results of a re-analysis.</summary>
    public const string RmseName = "RMSE";

    public string Name { get; set; } = string.Empty;

    /// <summary>Where it came from: the file's path, or the measurement history.</summary>
    public string Source { get; set; } = string.Empty;

    public EllipsometryData? Point { get; init; }
    public MapData? Map { get; init; }

    /// <summary>Listed in the table and plot and counted in the statistics.</summary>
    public bool Included { get; set; } = true;

    /// <summary>A map: for each point of the list's first map (the one shown), the index of this map's point at that
    /// place. Maps are loaded only when they have the same points.</summary>
    public int[]? PointOrder { get; set; }

    /// <summary>Result names (keys), parallel to each row of <see cref="ResultValues"/>.</summary>
    public IReadOnlyList<string> ResultNames { get; private set; } = Array.Empty<string>();

    /// <summary>The results: one row for a Single Point measurement, one row per map point in the map's own order
    /// (null for a point without results). Null until analyzed.</summary>
    public double[]?[]? ResultValues { get; private set; }

    /// <summary>Why the last analysis gave this dataset no results; null otherwise.</summary>
    public string? Error { get; private set; }

    public bool HasResults => ResultValues != null;

    public void ClearResults()
    {
        ResultNames = Array.Empty<string>();
        ResultValues = null;
        Error = null;
    }

    /// <summary>A Single Point fit's result (null: the analysis was cancelled before this dataset).</summary>
    public void SetResult(AnalysisSession.BatchPointResult? r)
    {
        ClearResults();
        if (r == null) return;
        if (r.Error != null) { Error = r.Error; return; }
        ResultNames = r.Names.Append(RmseName).ToList();
        ResultValues = new double[]?[] { r.Values.Append(r.Rmse).ToArray() };
    }

    /// <summary>A map fit's result.</summary>
    public void SetResult(AnalysisSession.BatchMapResult r)
    {
        ClearResults();
        ResultNames = r.Names.Append(RmseName).ToList();
        ResultValues = r.Values.Select((v, i) => v?.Append(r.Rmse[i]).ToArray()).ToArray();
    }

    /// <summary>A map's stored results (what the instrument's own analysis left in the file), under the names the file
    /// gives them; false when the file stores none.</summary>
    public bool SetSavedResults()
    {
        ClearResults();
        if (Map == null || Map.ParamNames.Count == 0)
        {
            Error = "The file stores no results.";
            return false;
        }

        ResultNames = Map.ParamNames.ToList();
        ResultValues = Map.Points.Select(p => (double[]?)p.ParamValues).ToArray();
        return true;
    }

    /// <summary>The value of result <paramref name="name"/> in row <paramref name="row"/> (0 for a Single Point
    /// measurement, the map's own point index for a map); NaN when there is none.</summary>
    public double Value(string name, int row)
    {
        if (ResultValues == null || row < 0 || row >= ResultValues.Length || ResultValues[row] is not { } values) return double.NaN;
        for (int k = 0; k < ResultNames.Count && k < values.Length; k++)
            if (ResultNames[k] == name) return values[k];
        return double.NaN;
    }
}

/// <summary>A column of an export table: the result's key, its title (with the unit) and the conversion of a stored
/// value to the unit shown.</summary>
public sealed record ExportColumn(string Key, string Title, string ToolTip, Func<double, double> ToDisplay);

/// <summary>One plotted series of the Data Export window: markers at (X, Y).</summary>
public sealed record ExportPlotSeries(string Name, double[] X, double[] Y);

/// <summary>
/// A results table of the Data Export window: labelled rows of values (already in the units shown), and under them
/// the statistics of each value column over the rows: mean, sample standard deviation (n - 1), minimum, maximum and
/// range. The first <see cref="InfoColumns"/> columns (a map point's X and Y) have no statistics.
/// </summary>
public sealed class ExportTable
{
    public static readonly IReadOnlyList<string> StatisticNames = new[] { "Mean", "Std Dev", "Min", "Max", "Range" };

    public ExportTable(string corner, IReadOnlyList<string> columns, IReadOnlyList<string> toolTips,
        IReadOnlyList<string> rowLabels, IReadOnlyList<double[]> rows, int infoColumns = 0)
    {
        Corner = corner;
        Columns = columns;
        ColumnToolTips = toolTips;
        RowLabels = rowLabels;
        Rows = rows;
        InfoColumns = infoColumns;

        var stats = StatisticNames.Select(_ => Enumerable.Repeat(double.NaN, columns.Count).ToArray()).ToArray();
        for (int c = infoColumns; c < columns.Count; c++)
        {
            int col = c;
            if (MapStatistics.From(rows.Select(r => r[col])) is not { } s) continue;
            stats[0][c] = s.Mean;
            stats[1][c] = s.StdDev;
            stats[2][c] = s.Min;
            stats[3][c] = s.Max;
            stats[4][c] = s.Range;
        }

        Statistics = stats;
    }

    /// <summary>The header of the label column ("Sample", "Point").</summary>
    public string Corner { get; }

    public IReadOnlyList<string> Columns { get; }

    /// <summary>A longer description per column (the layer's name), or "".</summary>
    public IReadOnlyList<string> ColumnToolTips { get; }

    public IReadOnlyList<string> RowLabels { get; }

    /// <summary>One value per column; NaN = none.</summary>
    public IReadOnlyList<double[]> Rows { get; }

    public int InfoColumns { get; }

    /// <summary>One row per <see cref="StatisticNames"/> entry, parallel to <see cref="Columns"/> (NaN = none).</summary>
    public IReadOnlyList<double[]> Statistics { get; }

    /// <summary>
    /// The table as text: a header line, the rows, an empty line, then the statistics rows. With a comma the fields
    /// are quoted where CSV needs it; with a tab (the clipboard, for a spreadsheet) tabs and line breaks in names
    /// become spaces. Numbers are written with 9 significant digits and a decimal point, whatever the system's
    /// number format; a missing value is an empty field.
    /// </summary>
    public string ToText(char separator)
    {
        var sb = new StringBuilder();
        void Line(string label, IEnumerable<string> cells) =>
            sb.Append(Field(label, separator)).Append(separator).Append(string.Join(separator, cells)).Append("\r\n");
        static string Number(double v) => double.IsFinite(v) ? v.ToString("G9", CultureInfo.InvariantCulture) : string.Empty;

        Line(Corner, Columns.Select(c => Field(c, separator)));
        for (int r = 0; r < Rows.Count; r++) Line(RowLabels[r], Rows[r].Select(Number));
        sb.Append("\r\n");
        for (int s = 0; s < StatisticNames.Count; s++) Line(StatisticNames[s], Statistics[s].Select(Number));
        return sb.ToString();
    }

    private static string Field(string text, char separator)
    {
        text ??= string.Empty;
        if (separator != ',') return text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

/// <summary>
/// The datasets of the Data Export window and what is made of them: Single Point measurements, or maps that all have
/// the same points (never both). The datasets are re-analyzed with one model, or a map's stored results are taken;
/// the tables and plot series come from those results.
/// </summary>
public sealed class DataExportSet
{
    /// <summary>Two map points are the same place when they are this close (mm).</summary>
    public const double PointToleranceMm = 0.05;

    // X-axis choices that are not results.
    public const string XName = "#name";
    public const string XIndex = "#";
    public const string XMapX = "X";
    public const string XMapY = "Y";
    public const string XRadius = "Radius";

    public List<ExportDataset> Datasets { get; } = new();

    public bool IsMaps => Datasets.Count > 0 && Datasets[0].Map != null;

    /// <summary>The map whose points every other map was matched to (the first one), or null.</summary>
    public MapData? ReferenceMap => Datasets.Count > 0 ? Datasets[0].Map : null;

    /// <summary>The model the current results were fitted with (a copy, with its starting values); null for stored
    /// results or before an analysis. Names the layers and gives the units.</summary>
    public ModelObject? ResultModel { get; set; }

    /// <summary>The current results are the maps' stored results.</summary>
    public bool ResultsAreSaved { get; set; }

    // ---- Loading ----------------------------------------------------------------------------------------------

    /// <summary>Reads a data file as a dataset. Throws with the reason for a file that is not a Single Point
    /// measurement or a map (Real Time, Mueller matrix and instrument matrix files), or that can't be read.</summary>
    public static ExportDataset Open(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (SystemModel.InstrumentMatrixParser.IsInstrumentMatrixFile(path))
            throw new InvalidDataException("an instrument matrix file, not a measurement of a sample");
        if (MuellerFile.IsMuellerFile(path))
            throw new InvalidDataException("a Mueller matrix measurement (not available here yet)");
        if (FsMapDataParser.IsMapFile(path) || PsiMapDataParser.IsPsiMapFile(path))
        {
            var map = FsMapDataParser.IsMapFile(path) ? FsMapDataParser.Open(path) : PsiMapDataParser.Open(path);
            return FromMap(map, name, path);
        }

        return FromPoint(FsDataParser.Open(path), name, path);
    }

    /// <summary><see cref="Open(string)"/> for a measurement from the history (the bytes it stores).</summary>
    public static ExportDataset Open(byte[] bytes, string name, string source)
    {
        if (bytes is not { Length: > 0 }) throw new InvalidDataException("no data is stored for it");
        if (MuellerFile.IsMuellerBytes(bytes))
            throw new InvalidDataException("a Mueller matrix measurement (not available here yet)");
        if (FsMapDataParser.IsMapBytes(bytes))
            return FromMap(FsMapDataParser.OpenText(Encoding.UTF8.GetString(bytes), name), name, source);
        var data = FsDataParser.IsBinaryDynamic(bytes)
            ? FsDataParser.OpenDynamicBinary(bytes)
            : FsDataParser.OpenText(Encoding.UTF8.GetString(bytes));
        return FromPoint(data, name, source);
    }

    private static ExportDataset FromMap(MapData? map, string name, string source)
    {
        if (map == null || map.Points.Count == 0) throw new InvalidDataException("a map without measurement points");
        return new ExportDataset { Name = name, Source = source, Map = map };
    }

    private static ExportDataset FromPoint(EllipsometryData? data, string name, string source)
    {
        if (data == null || data.Wavelengths.Length == 0) throw new InvalidDataException("no measurement data in it");
        if (data.IsDynamic) throw new InvalidDataException("a Real Time run (not available here yet)");
        return new ExportDataset { Name = name, Source = source, Point = data };
    }

    /// <summary>
    /// Adds a dataset, or returns why it can't be added: Single Point measurements and maps don't mix, and a map must
    /// have the points of the first map (the one shown), in any order. A name already in the list gets a number, so
    /// the table's columns and the plot's legend can tell the datasets apart.
    /// </summary>
    public string? TryAdd(ExportDataset d)
    {
        if (Datasets.Count > 0)
        {
            if (IsMaps && d.Map == null) return "it is a Single Point measurement and the list holds maps";
            if (!IsMaps && d.Map != null) return "it is a map and the list holds Single Point measurements";
            if (d.Map != null)
            {
                var first = Datasets[0];
                d.PointOrder = MatchPoints(first.Map!, d.Map);
                if (d.PointOrder == null)
                    return $"its {d.Map.Points.Count} points are not the {first.Map!.Points.Count} points of {first.Name}";
            }
        }
        else if (d.Map != null)
        {
            d.PointOrder = Enumerable.Range(0, d.Map.Points.Count).ToArray();
        }

        string name = d.Name;
        for (int k = 2; Datasets.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)); k++)
            name = $"{d.Name} ({k})";
        d.Name = name;
        Datasets.Add(d);
        return null;
    }

    /// <summary>
    /// Takes a dataset out. When it was the first map, the next map becomes the one the others are matched to: the
    /// return value then gives, for each point index of the old first map, that point's index in the new one (so a
    /// selection of points can follow); null when the point numbering is unchanged.
    /// </summary>
    public int[]? Remove(ExportDataset d)
    {
        int at = Datasets.IndexOf(d);
        if (at < 0) return null;
        Datasets.RemoveAt(at);
        if (at != 0 || d.Map == null || Datasets.Count == 0) return null;

        // Every remaining map lists, per point of the removed map, its own point there. The new first map's list is
        // therefore the renumbering, and the others follow it.
        int[] renumber = Datasets[0].PointOrder!;
        foreach (var other in Datasets.Skip(1))
        {
            var order = new int[renumber.Length];
            for (int i = 0; i < renumber.Length; i++) order[renumber[i]] = other.PointOrder![i];
            other.PointOrder = order;
        }

        Datasets[0].PointOrder = Enumerable.Range(0, renumber.Length).ToArray();
        return renumber.SequenceEqual(Datasets[0].PointOrder!) ? null : renumber;
    }

    /// <summary>
    /// For each point of <paramref name="reference"/>, the index of <paramref name="map"/>'s point at the same place
    /// (within <see cref="PointToleranceMm"/>), each used once; null when the maps do not have the same points.
    /// </summary>
    public static int[]? MatchPoints(MapData reference, MapData map)
    {
        int n = reference.Points.Count;
        if (map.Points.Count != n) return null;
        var order = new int[n];
        var used = new bool[n];
        double tol2 = PointToleranceMm * PointToleranceMm;
        for (int i = 0; i < n; i++)
        {
            var p = reference.Points[i];
            int best = -1;
            double bestD2 = tol2;
            // The same index first: maps measured with one pattern have one order.
            for (int step = 0; step < n; step++)
            {
                int j = (i + step) % n;
                if (used[j]) continue;
                double dx = map.Points[j].X - p.X, dy = map.Points[j].Y - p.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 > bestD2) continue;
                best = j;
                bestD2 = d2;
                if (d2 == 0) break;
            }

            if (best < 0) return null;
            used[best] = true;
            order[i] = best;
        }

        return order;
    }

    // ---- Results ----------------------------------------------------------------------------------------------

    public void ClearResults()
    {
        foreach (var d in Datasets) d.ClearResults();
        ResultModel = null;
        ResultsAreSaved = false;
    }

    /// <summary>The result keys of the included datasets, in the order they first appear (the RMSE last).</summary>
    public List<string> ResultKeys()
    {
        var keys = new List<string>();
        foreach (var d in Datasets.Where(d => d.Included))
            foreach (string n in d.ResultNames)
                if (!keys.Contains(n)) keys.Add(n);
        if (keys.Remove(ExportDataset.RmseName)) keys.Add(ExportDataset.RmseName);
        return keys;
    }

    private static readonly Regex OscillatorKey = new(@"^(?<p>.+)\.Osc(?<o>\d+)\.Layer(?<l>\d+)$");
    private static readonly Regex LayerKey = new(@"^(?<p>.+)\.Layer(?<l>\d+)$");

    /// <summary>
    /// The columns of results <paramref name="keys"/>. A fitted parameter has the Results panel's short name
    /// ("Thickness1" = layer 1, "Amp2" = oscillator 2) with its unit, a thickness in the Options unit, and the layer's
    /// name in the tooltip; where two short names would be the same, both keep their full key. A stored result keeps
    /// the name and unit its file gives it.
    /// </summary>
    public List<ExportColumn> ColumnsFor(IReadOnlyList<string> keys)
    {
        if (ResultsAreSaved)
            return keys.Select(k => new ExportColumn(k, k, string.Empty, v => v)).ToList();

        var shorts = keys.Select(ShortName).ToList();
        var columns = new List<ExportColumn>();
        for (int i = 0; i < keys.Count; i++)
        {
            var (toDisplay, unit) = ResultUnits.For(keys[i], ResultModel);
            string title = shorts.Count(s => s == shorts[i]) > 1 ? keys[i] : shorts[i];
            if (unit.Length > 0) title += $" [{unit}]";
            columns.Add(new ExportColumn(keys[i], title, LongName(keys[i]), toDisplay));
        }

        return columns;
    }

    /// <summary>The column of one result (see <see cref="ColumnsFor"/>), named among all the results there are.</summary>
    public ExportColumn ColumnFor(string key) =>
        ColumnsFor(ResultKeys()).FirstOrDefault(c => c.Key == key) ?? new ExportColumn(key, key, string.Empty, v => v);

    private static string ShortName(string key)
    {
        var mo = OscillatorKey.Match(key);
        if (mo.Success) return $"{mo.Groups["p"].Value}{int.Parse(mo.Groups["o"].Value, CultureInfo.InvariantCulture) + 1}";
        var ml = LayerKey.Match(key);
        return ml.Success ? $"{ml.Groups["p"].Value}{ml.Groups["l"].Value}" : key;
    }

    /// <summary>"SiO2: Thickness (layer 1)" for a layer's parameter, else "".</summary>
    private string LongName(string key)
    {
        var m = LayerKey.Match(key);
        var layers = ResultModel?.Layers;
        if (!m.Success || layers == null || !int.TryParse(m.Groups["l"].Value, out int li) || li < 0 || li >= layers.Count)
            return string.Empty;
        string layer = string.IsNullOrWhiteSpace(layers[li].Name) ? $"Layer {li}" : layers[li].Name;
        return $"{layer}: {m.Groups["p"].Value} (layer {li})";
    }

    // ---- Tables -----------------------------------------------------------------------------------------------

    /// <summary>Single Point measurements: one row per included dataset, one column per result.</summary>
    public ExportTable PointTable()
    {
        var shown = Datasets.Where(d => d.Included && d.Point != null).ToList();
        var columns = ColumnsFor(ResultKeys());
        var rows = shown.Select(d => columns.Select(c => c.ToDisplay(d.Value(c.Key, 0))).ToArray()).ToList();
        return new ExportTable("Sample", columns.Select(c => c.Title).ToList(), columns.Select(c => c.ToolTip).ToList(),
            shown.Select(d => d.Name).ToList(), rows);
    }

    /// <summary>
    /// Maps: one row per selected point (numbered as in the first map, with its X and Y), one column per included
    /// map holding <paramref name="key"/>'s value there. The statistics are over the selected points, per map.
    /// </summary>
    public ExportTable MapTable(string key, IEnumerable<int> selectedPoints)
    {
        var reference = ReferenceMap;
        var shown = Datasets.Where(d => d.Included && d.Map != null).ToList();
        var column = ColumnFor(key);
        var titles = new List<string> { "X [mm]", "Y [mm]" };
        titles.AddRange(shown.Select(d => d.Name));
        var tips = titles.Select((_, i) => i < 2 ? string.Empty : column.Title).ToList();

        var labels = new List<string>();
        var rows = new List<double[]>();
        if (reference != null)
            foreach (int i in selectedPoints.Where(i => i >= 0 && i < reference.Points.Count).Distinct().OrderBy(i => i))
            {
                var row = new double[2 + shown.Count];
                row[0] = reference.Points[i].X + 0.0;   // a file's "-0" is 0
                row[1] = reference.Points[i].Y + 0.0;
                for (int k = 0; k < shown.Count; k++)
                    row[2 + k] = column.ToDisplay(shown[k].Value(key, shown[k].PointOrder![i]));
                labels.Add((i + 1).ToString(CultureInfo.InvariantCulture));
                rows.Add(row);
            }

        return new ExportTable("Point", titles, tips, labels, rows, infoColumns: 2);
    }

    // ---- Plot -------------------------------------------------------------------------------------------------

    /// <summary>Against the sample names, up to this many selected map points are each a series of their own (a color
    /// and a legend entry per point: the plot has eight colors); more are drawn as one series.</summary>
    public const int MaxPointSeries = 8;

    /// <summary>The X-axis choices: the datasets' names first (each dataset has its place along the axis), for maps
    /// then the point number and a point's X, Y and radius, then every result.</summary>
    public List<(string Key, string Title)> XChoices()
    {
        var list = new List<(string, string)> { (XName, "Sample name") };
        if (IsMaps)
        {
            list.Add((XIndex, "Point"));
            list.Add((XMapX, "X [mm]"));
            list.Add((XMapY, "Y [mm]"));
            list.Add((XRadius, "Radius [mm]"));
        }

        list.AddRange(ColumnsFor(ResultKeys()).Select(c => (c.Key, c.Title)));
        return list;
    }

    /// <summary>The title of an X-axis choice (or of a result).</summary>
    public string AxisTitle(string key) =>
        XChoices().FirstOrDefault(c => c.Key == key) is { Title: { } title } ? title : ColumnFor(key).Title;

    /// <summary>The names along the X axis for the <see cref="XName"/> choice: the included datasets in the list's
    /// order at 1, 2, 3, ..., where <see cref="PlotSeries"/> puts their markers (a dataset without results keeps its
    /// place). Empty for every other choice: those axes have numbers.</summary>
    public List<(double X, string Name)> PlotNames(string xKey) => xKey != XName
        ? new List<(double, string)>()
        : Datasets.Where(d => d.Included).Select((d, i) => (i + 1.0, d.Name)).ToList();

    /// <summary>Maps: whether the plot can show the average of the selected points in place of each of them: against
    /// the sample names or another result, not along the points (their number, X, Y or radius).</summary>
    public bool CanAverage(string xKey) => IsMaps && xKey is not (XIndex or XMapX or XMapY or XRadius);

    /// <summary>
    /// The plot of result <paramref name="yKey"/> against <paramref name="xKey"/> (an <see cref="XChoices"/> key).
    /// Markers without both values are left out.
    /// <para>Single Point measurements: one series, a marker per included dataset.</para>
    /// <para>Maps against the sample names: a marker per included map and selected point, at the map's place. Up to
    /// <see cref="MaxPointSeries"/> points are a series each (a point keeps its color from map to map), more are one
    /// series. Maps against anything else: one series per included map, a marker per selected point.</para>
    /// <para>Maps with <paramref name="average"/>, where <see cref="CanAverage"/>: a marker per included map at the
    /// mean of the selected points, the map table's Mean row. Against the sample names the maps are one series;
    /// against another result each map is a series, at the means of both results.</para>
    /// </summary>
    public List<ExportPlotSeries> PlotSeries(string xKey, string yKey, IEnumerable<int> selectedPoints, bool average = false)
    {
        var series = new List<ExportPlotSeries>();
        var yColumn = ColumnFor(yKey);
        var xColumn = ColumnFor(xKey);
        var shown = Datasets.Where(d => d.Included).ToList();
        void Add(string name, List<double> xs, List<double> ys)
        {
            if (xs.Count > 0) series.Add(new ExportPlotSeries(name, xs.ToArray(), ys.ToArray()));
        }

        if (!IsMaps)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            for (int i = 0; i < shown.Count; i++)
            {
                double x = xKey == XName ? i + 1 : xColumn.ToDisplay(shown[i].Value(xKey, 0));
                double y = yColumn.ToDisplay(shown[i].Value(yKey, 0));
                if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
                xs.Add(x);
                ys.Add(y);
            }

            Add(yColumn.Title, xs, ys);
            return series;
        }

        var reference = ReferenceMap!;
        var points = selectedPoints.Where(i => i >= 0 && i < reference.Points.Count).Distinct().OrderBy(i => i).ToList();
        double Y(ExportDataset d, int i) => yColumn.ToDisplay(d.Value(yKey, d.PointOrder![i]));

        if (xKey == XName)
        {
            // Each map has its place along the axis: the markers of points `which` there, as one series.
            void AtNames(string name, IReadOnlyList<int> which)
            {
                var xs = new List<double>();
                var ys = new List<double>();
                for (int k = 0; k < shown.Count; k++)
                    foreach (int i in which)
                    {
                        double y = Y(shown[k], i);
                        if (!double.IsFinite(y)) continue;
                        xs.Add(k + 1);
                        ys.Add(y);
                    }

                Add(name, xs, ys);
            }

            if (average)
            {
                var xs = new List<double>();
                var ys = new List<double>();
                for (int k = 0; k < shown.Count; k++)
                {
                    if (MapStatistics.From(points.Select(i => Y(shown[k], i))) is not { } statistics) continue;
                    xs.Add(k + 1);
                    ys.Add(statistics.Mean);
                }

                Add(points.Count == 1 ? "Average of 1 point" : $"Average of {points.Count} points", xs, ys);
            }
            else if (points.Count <= MaxPointSeries)
            {
                foreach (int i in points) AtNames(PointName(reference, i), new[] { i });
            }
            else
            {
                AtNames(yColumn.Title, points);
            }

            return series;
        }

        bool averaged = average && CanAverage(xKey);
        foreach (var d in shown)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            foreach (int i in points)
            {
                var p = reference.Points[i];
                double x = xKey switch
                {
                    XIndex => i + 1,
                    XMapX => p.X,
                    XMapY => p.Y,
                    XRadius => Math.Sqrt(p.X * p.X + p.Y * p.Y),
                    _ => xColumn.ToDisplay(d.Value(xKey, d.PointOrder![i])),
                };
                double y = Y(d, i);
                if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
                xs.Add(x);
                ys.Add(y);
            }

            if (averaged && xs.Count > 0)
            {
                // One marker: the means of both results over the points that have both.
                double meanX = xs.Average(), meanY = ys.Average();
                xs = new List<double> { meanX };
                ys = new List<double> { meanY };
            }

            Add(d.Name, xs, ys);
        }

        return series;
    }

    /// <summary>"Point 25 (0, 0)": a point's number in the first map and where it is (mm).</summary>
    private static string PointName(MapData reference, int i)
    {
        var p = reference.Points[i];
        static string Mm(double v) => (Math.Round(v, 1) + 0.0).ToString("0.#", CultureInfo.InvariantCulture);
        return $"Point {i + 1} ({Mm(p.X)}, {Mm(p.Y)})";
    }

    /// <summary>A map's values of result <paramref name="key"/> in the units shown, one per point of the first map
    /// and in its order (the map picture draws the first map's points); NaN where there is none.</summary>
    public double[] MapValues(ExportDataset d, string key)
    {
        var column = ColumnFor(key);
        int n = ReferenceMap?.Points.Count ?? 0;
        var values = new double[n];
        for (int i = 0; i < n; i++)
            values[i] = d.PointOrder != null && i < d.PointOrder.Length ? column.ToDisplay(d.Value(key, d.PointOrder[i])) : double.NaN;
        return values;
    }
}
