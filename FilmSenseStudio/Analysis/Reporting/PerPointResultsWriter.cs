#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FilmSenseStudio.Analysis.Reporting;

/// <summary>
/// The per-point results of a map or dynamic analysis as tab-separated text: one header row, one row per point,
/// invariant-culture numbers ("G10"), a missing value as an empty cell. Saved as UTF-8 with a byte-order mark so Excel
/// shows units such as µm and Å correctly.
/// </summary>
public static class PerPointResultsWriter
{
    public static string Write(PerPointTable table)
    {
        var sb = new StringBuilder();
        sb.AppendJoin('\t', table.Headers.Select(h => h.Replace('\t', ' '))).Append("\r\n");
        int rows = table.Columns.Count == 0 ? 0 : table.Columns.Max(c => c.Length);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < table.Columns.Count; c++)
            {
                if (c > 0) sb.Append('\t');
                var col = table.Columns[c];
                if (r < col.Length && double.IsFinite(col[r]))
                    sb.Append(col[r].ToString("G10", CultureInfo.InvariantCulture));
            }

            sb.Append("\r\n");
        }

        return sb.ToString();
    }

    public static void Save(string path, PerPointTable table) =>
        File.WriteAllText(path, Write(table), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
}
