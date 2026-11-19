#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FilmSenseStudio.Data;
using FilmSenseStudio.SystemModel;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// A tab-separated FS-1 calibration log for plotting (no calibration analysis): STcal_auto.txt (one row per automatic
/// straight-through calibration), STcal_warmup.txt, or any log with a named header row. Columns numbered 0, 1, 2, ...
/// after a common name ("RetComp0".."RetComp7", "mm01_0".., "Psi0"..) form one parameter with a channel per number;
/// every other column is a single-channel parameter. Channels of per-LED parameters are labeled by LED wavelength.
/// </summary>
public sealed class CalibrationLog
{
    public string FilePath { get; private init; } = "";

    /// <summary>The kept rows (cancelled calibrations, RMSE ≥ 998, and incomplete rows are left out), by column.</summary>
    public double[][] Columns { get; private init; } = Array.Empty<double[]>();

    public int RowCount { get; private init; }

    public int SkippedRows { get; private init; }

    public List<Parameter> Parameters { get; } = new();

    /// <summary>LED peak wavelengths (nm) for per-LED channels: from the instrument's WvlCal.txt when one is found
    /// beside the file, else nominal FS-8 / FS-4 values.</summary>
    public double[] LedWavelengths { get; private set; } = Array.Empty<double>();

    public string WavelengthSource { get; private set; } = "";

    /// <summary>One plottable quantity: a single column, or a family with one column per channel.</summary>
    public sealed record Parameter(string Key, string Label, IReadOnlyList<int> ChannelColumns, ChannelKind Kind)
    {
        public bool IsSingle => Kind == ChannelKind.Single;
        public string Display => Label == Key ? Key : $"{Label} ({Key})";
    }

    public enum ChannelKind { Single, Led, Position }

    /// <summary>Channel name: the LED wavelength, or the position number.</summary>
    public string ChannelLabel(Parameter p, int channel) => p.Kind switch
    {
        ChannelKind.Led when channel < LedWavelengths.Length => $"{LedWavelengths[channel]:0} nm",
        ChannelKind.Led => $"LED {channel + 1}",
        ChannelKind.Position => $"#{channel + 1}",
        _ => "",
    };

    /// <summary>X-axis label of a single-channel parameter ("Time (h)" for STcal_auto, minutes for warm-up logs).</summary>
    public string AxisLabel(Parameter p)
    {
        if (p.Key != "Time") return p.Label;
        if (Parameters.Any(q => q.Key == "FD")) return "Time (h)";
        if (Parameters.Any(q => q.Key == "tRet")) return "Time (min)";
        return "Time";
    }

    public double[] Column(Parameter p, int channel) => Columns[p.ChannelColumns[channel]];

    private static readonly Regex Numbered = new(@"^(?<base>.*?[A-Za-z_])_?(?<n>\d+)$", RegexOptions.Compiled);

    // Columns whose numbers are positions, not LEDs.
    private static readonly HashSet<string> PositionFamilies = new(StringComparer.Ordinal) { "PolAz", "C_Az" };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["Time"] = "Time", ["Temp"] = "Temperature", ["SrcTemp"] = "Source temperature",
        ["AlignX"] = "Align X", ["AlignY"] = "Align Y", ["Fit Diff"] = "S-T RMSE (overall)", ["FitDiff"] = "RMSE",   // keys: the instrument log's own column names
        ["FD"] = "S-T RMSE", ["OE_FD"] = "Optics RMSE", ["LensCw"] = "Lens Cw", ["LensSw"] = "Lens Sw",
        ["RotP2"] = "BS2 rotation", ["RotP3"] = "BS3 rotation", ["RetComp"] = "Compensator retardance",
        ["RotComp"] = "Compensator rotation", ["RotDet"] = "Detector rotation",
        ["bs1A"] = "BS1 angle", ["bs2A"] = "BS2 angle", ["bs3A"] = "BS3 angle", ["bs4A"] = "BS4 angle",
        ["Gain2"] = "Detector 2 gain", ["Gain3"] = "Detector 3 gain", ["Gain4"] = "Detector 4 gain",
        ["Src11"] = "Source Src11", ["Src12"] = "Source Src12", ["Src30"] = "Source Src30", ["Src31"] = "Source Src31",
        ["Src32"] = "Source Src32", ["PolAz"] = "Polarizer azimuth", ["C_Az"] = "Waveplate knob azimuth",
        ["WP_Ret"] = "Waveplate retardance", ["WP_Az"] = "Waveplate azimuth",
        ["Psi"] = "Straight-through Psi", ["Del"] = "Straight-through Delta", ["P"] = "Straight-through P",
        ["PsiZA"] = "Straight-through Psi (zone avg.)", ["DelZA"] = "Straight-through Delta (zone avg.)",
        ["P_ZA"] = "Straight-through P (zone avg.)",
    };

    private static string LabelOf(string key)
    {
        if (Labels.TryGetValue(key, out var l)) return l;
        var mm = Regex.Match(key, @"^mm(?<i>\d)(?<j>\d)$");   // FS-1 matrix element mm{row}{col}, zero-based
        if (mm.Success) return $"Matrix M{int.Parse(mm.Groups["i"].Value) + 1}{int.Parse(mm.Groups["j"].Value) + 1}";
        return key;
    }

    /// <summary>True for a tab-separated log whose first header column is "Time".</summary>
    public static bool IsCalibrationLog(string path)
    {
        try
        {
            using var r = new StreamReader(path);
            return (r.ReadLine() ?? "").StartsWith("Time\t", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static CalibrationLog Open(string path)
    {
        var lines = FsDataParser.ReadLines(path);
        if (lines.Length < 2 || !lines[0].Contains('\t'))
            throw new InvalidDataException("Not a calibration log: the first line must be a tab-separated header (Time, Temp, ...).");
        var header = lines[0].Split('\t').Select(h => h.Trim()).ToArray();
        int fdCol = Array.FindIndex(header, h => h is "Fit Diff" or "FitDiff");

        var rows = new List<double[]>();
        int skipped = 0;
        for (int li = 1; li < lines.Length; li++)
        {
            if (lines[li].Trim().Length == 0) continue;
            var t = lines[li].Split('\t');
            if (t.Length < header.Length) { skipped++; continue; }   // a row still being written
            var v = new double[header.Length];
            for (int c = 0; c < header.Length; c++)
                v[c] = double.TryParse(t[c], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;
            if (fdCol >= 0 && !(v[fdCol] < 998)) { skipped++; continue; }   // 999 = cancelled calibration
            rows.Add(v);
        }
        if (rows.Count == 0) throw new InvalidDataException("The log has no complete rows.");

        var columns = Enumerable.Range(0, header.Length).Select(c => rows.Select(r => r[c]).ToArray()).ToArray();
        var log = new CalibrationLog { FilePath = path, Columns = columns, RowCount = rows.Count, SkippedRows = skipped };

        // Families: a common name followed by 0, 1, 2, ... (all numbers present, at least two).
        var families = new Dictionary<string, SortedDictionary<int, int>>(StringComparer.Ordinal);
        for (int c = 0; c < header.Length; c++)
        {
            var m = Numbered.Match(header[c]);
            if (!m.Success) continue;
            string key = m.Groups["base"].Value.TrimEnd('_');
            if (!families.TryGetValue(key, out var f)) families[key] = f = new SortedDictionary<int, int>();
            f[int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture)] = c;
        }
        var familyOf = new Dictionary<int, string>();
        foreach (var (key, f) in families)
            if (f.Count >= 2 && f.Keys.SequenceEqual(Enumerable.Range(0, f.Count)))
                foreach (int c in f.Values) familyOf[c] = key;

        var added = new HashSet<string>(StringComparer.Ordinal);
        for (int c = 0; c < header.Length; c++)
        {
            if (familyOf.TryGetValue(c, out var key))
            {
                if (!added.Add(key)) continue;
                var kind = PositionFamilies.Contains(key) ? ChannelKind.Position : ChannelKind.Led;
                log.Parameters.Add(new Parameter(key, LabelOf(key), families[key].Values.ToList(), kind));
            }
            else if (header[c].Length > 0 && added.Add(header[c]))
            {
                log.Parameters.Add(new Parameter(header[c], LabelOf(header[c]), new[] { c }, ChannelKind.Single));
            }
        }

        int leds = log.Parameters.FirstOrDefault(p => p.Key == "FD")?.ChannelColumns.Count
                   ?? log.Parameters.Where(p => p.Kind == ChannelKind.Led).Select(p => p.ChannelColumns.Count).DefaultIfEmpty(0).Max();
        log.SetLedWavelengths(leds);
        return log;
    }

    private void SetLedWavelengths(int leds)
    {
        if (leds <= 0) return;
        if (InstrumentMatrixParser.FindWvlCal(FilePath, leds) is { } wvl && InstrumentMatrixParser.ReadWvlCalPeaks(wvl) is { } peaks)
        {
            LedWavelengths = peaks;
            WavelengthSource = wvl;
            return;
        }
        var table = leds == 4 ? FsLedDefaults.Fs4Indices.Select(i => FsLedDefaults.Fs8Table[i]).ToArray() : FsLedDefaults.Fs8Table;
        LedWavelengths = table.Take(leds).Select(l => l.P).ToArray();
        WavelengthSource = leds <= table.Length ? "nominal FS-8 / FS-4 wavelengths" : "";
    }
}
