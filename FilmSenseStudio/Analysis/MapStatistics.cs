#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Summary statistics of one map quantity over the map's points, with FS-1's definitions for its mapping results:
/// sample standard deviation (n - 1), % Uniformity = (max - min) / (2 x mean) x 100 and % Std Dev = std dev / mean x 100
/// (here on |mean|, so a quantity with a negative mean still gives a positive percentage). Points without a value are left out.
/// </summary>
public sealed record MapStatistics(int Count, double Mean, double StdDev, double Min, double Max)
{
    public double Range => Max - Min;

    public double UniformityPercent => Mean != 0 ? Range / (2 * Math.Abs(Mean)) * 100 : double.NaN;

    public double StdDevPercent => Mean != 0 ? StdDev / Math.Abs(Mean) * 100 : double.NaN;

    /// <summary>Statistics of the finite values, or null when there are none.</summary>
    public static MapStatistics? From(IEnumerable<double> values)
    {
        var v = values.Where(double.IsFinite).ToArray();
        if (v.Length == 0) return null;
        double mean = v.Average();
        double sd = v.Length > 1 ? Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Length - 1)) : double.NaN;
        return new MapStatistics(v.Length, mean, sd, v.Min(), v.Max());
    }

    /// <summary>Name/value rows for display; <paramref name="compact"/> gives the short set for the small preview.</summary>
    public IReadOnlyList<(string Name, string Value)> Rows(bool compact)
    {
        var rows = new List<(string, string)>();
        if (!compact) rows.Add(("Points", Count.ToString(CultureInfo.InvariantCulture)));
        // 5 significant digits, as in FS-1's mapping results table.
        rows.Add(("Mean", G(Mean, 5)));
        rows.Add(("Std Dev", G(StdDev, 5)));
        rows.Add(("Min", G(Min, 5)));
        rows.Add(("Max", G(Max, 5)));
        if (!compact) rows.Add(("Range", G(Range, 5)));
        rows.Add(("% Uniformity", Pct(UniformityPercent)));
        if (!compact) rows.Add(("% Std Dev", Pct(StdDevPercent)));
        return rows;
    }

    /// <summary>Tab-separated text for the clipboard, headed by the quantity name (with its unit).</summary>
    public string ToText(string quantity)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(quantity)) sb.AppendLine(quantity);
        foreach (var (name, value) in Rows(compact: false)) sb.Append(name).Append('\t').AppendLine(value);
        return sb.ToString();
    }

    private static string G(double v, int digits) =>
        double.IsFinite(v) ? v.ToString("G" + digits, CultureInfo.InvariantCulture) : "-";

    private static string Pct(double v) =>
        double.IsFinite(v) ? v.ToString("0.00", CultureInfo.InvariantCulture) + " %" : "-";
}
