#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// Reads Gen4 instrument matrices written by the FS-1 calibration (FS-1.cpp FitSTCal):
/// <list type="bullet">
/// <item>STcal_auto.txt: AutoComp time series, one tab-separated record per S-T calibration, columns named in
/// the header (Time, Temp, SrcTemp, AlignX, AlignY, Fit Diff, then per LED m: FDm, OE_FDm, LensCwm, LensSwm,
/// RotP2_m, RotP3_m, RetCompm, RotCompm, RotDetm, bs1Am..bs4Am, Gain2_m..Gain4_m, Src.., mm00_m..mm33_m; then
/// PolAz, C_Az, WP_Ret, WP_Az and the straight-through drift check Psi, Del, P, PsiZA, DelZA, P_ZA per LED).</item>
/// <item>STcal_diag.txt / RScal_diag.txt: one calibration; per LED a block with the optical-element results and
/// the 4x4 matrix (4 decimals).</item>
/// </list>
/// The LED wavelengths are not in these files: they come from the instrument's WvlCal.txt (column 1 = peak).
/// </summary>
public static class InstrumentMatrixParser
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>True for an STcal_auto, STcal_diag or RScal_diag file (sniffs the first line).</summary>
    public static bool IsInstrumentMatrixFile(string path)
    {
        try
        {
            using var r = new StreamReader(path);
            string first = r.ReadLine() ?? "";
            if (first.StartsWith("Time\tTemp\t", StringComparison.Ordinal) && first.Contains("\tmm00_0")) return true;
            if (!first.StartsWith("Fit. Diff.", StringComparison.Ordinal)) return false;
            for (int i = 0; i < 40 && r.ReadLine() is { } line; i++)
                if (line.StartsWith("Opt. Elements Fit. Diff.", StringComparison.Ordinal)) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads the file. Wavelengths are filled from a WvlCal.txt found beside the file (see
    /// <see cref="FindWvlCal"/>); otherwise they are left empty for the caller to supply.</summary>
    public static InstrumentMatrixData Parse(string path)
    {
        var lines = FsDataParser.ReadLines(path);
        if (lines.Length == 0) throw new InvalidDataException("The file is empty.");
        var data = lines[0].StartsWith("Time\t", StringComparison.Ordinal) ? ParseAuto(path, lines) : ParseDiag(path, lines);
        if (data.Records.Count == 0) throw new InvalidDataException("The file has no complete calibration records.");
        if (FindWvlCal(path, data.LedCount) is { } wvl) TryLoadWavelengths(data, wvl, out _);
        return data;
    }

    private static InstrumentMatrixData ParseAuto(string path, string[] lines)
    {
        var header = lines[0].Split('\t');
        var col = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < header.Length; i++) col.TryAdd(header[i].Trim(), i);
        int nw = 0;
        while (col.ContainsKey($"FD{nw}")) nw++;
        if (nw == 0 || !col.ContainsKey("bs4A0") || !col.ContainsKey("mm33_0"))
            throw new InvalidDataException("Not a Gen4 STcal_auto.txt file (the per-LED beam-splitter and matrix columns are missing).");

        var records = new List<InstrumentMatrixRecord>();
        int skipped = 0;
        for (int li = 1; li < lines.Length; li++)
        {
            var t = lines[li].Split('\t');
            if (t.Length < header.Length) { if (lines[li].Trim().Length > 0) skipped++; continue; }
            double V(string name) => col.TryGetValue(name, out int c) && double.TryParse(t[c], NumberStyles.Float, Ci, out double v) ? v : double.NaN;

            double fd = V("Fit Diff");
            if (!(fd < 998)) { skipped++; continue; }   // 999 = cancelled calibration

            var mats = new double[nw][,];
            var fs1 = new Fs1OpticsResult?[nw];
            for (int m = 0; m < nw; m++)
            {
                var a = new double[4, 4];
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < 4; j++) a[i, j] = V($"mm{i}{j}_{m}");
                mats[m] = a;
                fs1[m] = new Fs1OpticsResult
                {
                    StFitDiff = V($"FD{m}"), OpticsFitDiff = V($"OE_FD{m}"), Cw = V($"LensCw{m}"), Sw = V($"LensSw{m}"),
                    RotP2 = V($"RotP2_{m}"), RotP3 = V($"RotP3_{m}"), RetComp = V($"RetComp{m}"), RotComp = V($"RotComp{m}"),
                    RotDet = V($"RotDet{m}"),
                    BsAoi = new[] { V($"bs1A{m}"), V($"bs2A{m}"), V($"bs3A{m}"), V($"bs4A{m}") },
                    Gains = new[] { V($"Gain2_{m}"), V($"Gain3_{m}"), V($"Gain4_{m}") },
                };
            }
            if (mats.Any(a => double.IsNaN(a[0, 0]))) { skipped++; continue; }
            var logged = new Dictionary<string, double[]>();
            foreach (var (c, _, _) in InstrumentMatrixData.LoggedLedColumns)
                if (col.ContainsKey($"{c}0"))
                    logged[c] = Enumerable.Range(0, nw).Select(m => V($"{c}{m}")).ToArray();
            records.Add(new InstrumentMatrixRecord
            {
                TimeHours = V("Time"), Temperature = V("Temp"), SourceTemperature = V("SrcTemp"),
                AlignX = V("AlignX"), AlignY = V("AlignY"), StFitDiff = fd, Matrices = mats, Fs1 = fs1, LedLogged = logged,
            });
        }
        return new InstrumentMatrixData
        {
            FilePath = path, SourceKind = "STcal_auto", MatrixDecimals = 6, SkippedRecords = skipped,
        }.WithRecords(records);
    }

    private static InstrumentMatrixData ParseDiag(string path, string[] lines)
    {
        // Line 1: "Fit. Diff.<tab>err<tab>(fd0, fd1, ...)".
        var head = lines[0].Split('\t');
        double stFd = head.Length > 1 && double.TryParse(head[1], NumberStyles.Float, Ci, out double e) ? e : double.NaN;
        var fdList = new List<double>();
        int open = lines[0].IndexOf('('), close = lines[0].IndexOf(')');
        if (open >= 0 && close > open)
            foreach (var s in lines[0][(open + 1)..close].Split(','))
                if (double.TryParse(s.Trim(), NumberStyles.Float, Ci, out double v)) fdList.Add(v);

        var mats = new List<double[,]>();
        var fs1 = new List<Fs1OpticsResult?>();
        bool gen4 = false;
        int at = 1;
        while (at < lines.Length)
        {
            string line = lines[at].Trim();
            if (line.StartsWith("CA_Az", StringComparison.Ordinal) || line.StartsWith("Average", StringComparison.Ordinal)) break;
            if (!(line.EndsWith(':') && !line.Contains('\t') && line.Length < 20)) { at++; continue; }

            // One LED block: keyed result lines, then 4 rows of 4 numbers (the matrix).
            int led = mats.Count;
            double oe = double.NaN, cw = double.NaN, sw = double.NaN, rp2 = double.NaN, rp3 = double.NaN, ret = double.NaN, rot = double.NaN, det = double.NaN;
            double[] aoi = { double.NaN, double.NaN, double.NaN, double.NaN }, gains = { double.NaN, double.NaN, double.NaN };
            var rows = new List<double[]>();
            for (at++; at < lines.Length && rows.Count < 4; at++)
            {
                var t = lines[at].Split('\t').Select(s => s.Trim()).ToArray();
                if (t.Length == 0 || t[0].Length == 0) continue;
                if (t[0].StartsWith("Opt. Elements Fit. Diff.", StringComparison.Ordinal))
                {
                    oe = Num(t, 1);
                    int k = Array.IndexOf(t, "LensRet");
                    if (k > 0) { cw = Num(t, k + 1); sw = Num(t, k + 2); }
                }
                else if (t[0] == "RotP1")
                {
                    rp2 = After(t, "RotP2"); rp3 = After(t, "RotP3"); ret = After(t, "RetComp"); rot = After(t, "RotComp");
                }
                else if (t[0] == "RotDet")
                {
                    det = Num(t, 1);
                    int k = Array.IndexOf(t, "bsAOI");
                    if (k > 0) { gen4 = true; for (int i = 0; i < 4; i++) aoi[i] = Num(t, k + 1 + i); }
                    k = Array.IndexOf(t, "Dgains");
                    if (k > 0) for (int i = 0; i < 3; i++) gains[i] = Num(t, k + 1 + i);
                }
                else
                {
                    var nums = t.Where(s => s.Length > 0).ToArray();
                    if (nums.Length == 4 && nums.All(s => double.TryParse(s, NumberStyles.Float, Ci, out _)))
                        rows.Add(nums.Select(s => double.Parse(s, NumberStyles.Float, Ci)).ToArray());
                }
            }
            if (rows.Count < 4) break;
            var a = new double[4, 4];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) a[i, j] = rows[i][j];
            mats.Add(a);
            fs1.Add(new Fs1OpticsResult
            {
                StFitDiff = led < fdList.Count ? fdList[led] : double.NaN, OpticsFitDiff = oe, Cw = cw, Sw = sw,
                RotP2 = rp2, RotP3 = rp3, RetComp = ret, RotComp = rot, RotDet = det, BsAoi = aoi, Gains = gains,
            });
        }
        if (!gen4) throw new InvalidDataException("Not a Gen4 calibration file (no beam-splitter angles in the LED blocks).");

        string kind = Path.GetFileName(path).StartsWith("RS", StringComparison.OrdinalIgnoreCase) ? "RScal_diag" : "STcal_diag";
        return new InstrumentMatrixData { FilePath = path, SourceKind = kind, MatrixDecimals = 4 }
            .WithRecords(new[] { new InstrumentMatrixRecord { StFitDiff = stFd, Matrices = mats.ToArray(), Fs1 = fs1.ToArray() } });

        static double Num(string[] t, int i) => i < t.Length && double.TryParse(t[i], NumberStyles.Float, Ci, out double v) ? v : double.NaN;
        static double After(string[] t, string key) { int k = Array.IndexOf(t, key); return k >= 0 ? Num(t, k + 1) : double.NaN; }
    }

    private static InstrumentMatrixData WithRecords(this InstrumentMatrixData d, IEnumerable<InstrumentMatrixRecord> records)
    {
        d.Records.AddRange(records);
        return d;
    }

    /// <summary>The instrument's WvlCal.txt for a data file: beside it, in its "config" folder, or in the parent's
    /// "config" folder (the layout of an FS_Diag download: cal\ and config\ side by side). Null when none has
    /// <paramref name="ledCount"/> rows.</summary>
    public static string? FindWvlCal(string dataPath, int ledCount)
    {
        string? dir = Path.GetDirectoryName(dataPath);
        var candidates = new List<string>();
        for (int up = 0; up < 3 && dir != null; up++, dir = Path.GetDirectoryName(dir))
        {
            candidates.Add(Path.Combine(dir, "WvlCal.txt"));
            candidates.Add(Path.Combine(dir, "config", "WvlCal.txt"));
        }
        foreach (var c in candidates)
            if (File.Exists(c) && ReadWvlCal(c) is { } ls && ls.Length == ledCount) return c;
        return null;
    }

    /// <summary>Sets the wavelengths and lineshapes from a WvlCal.txt (FS-1 layout per LED: P W E_L E_R Amp FD
    /// E_L2 E_R2 Asym).</summary>
    public static bool TryLoadWavelengths(InstrumentMatrixData data, string wvlCalPath, out string error)
    {
        var ls = ReadWvlCal(wvlCalPath);
        if (ls == null) { error = "Not a WvlCal.txt file."; return false; }
        if (ls.Length != data.LedCount) { error = $"WvlCal.txt has {ls.Length} LEDs; the data has {data.LedCount}."; return false; }
        data.Lineshapes = ls;
        data.Wavelengths = ls.Select(l => l.P).ToArray();
        data.WavelengthSource = wvlCalPath;
        error = "";
        return true;
    }

    /// <summary>Nominal FS-8 LED wavelengths (FS-4: its four LEDs), for data without its WvlCal.txt.</summary>
    public static void UseNominalWavelengths(InstrumentMatrixData data)
    {
        var table = data.LedCount == 4 ? FsLedDefaults.Fs4Indices.Select(i => FsLedDefaults.Fs8Table[i]).ToArray() : FsLedDefaults.Fs8Table;
        int n = Math.Min(data.LedCount, table.Length);
        data.Lineshapes = null;
        data.Wavelengths = table.Take(n).Select(l => l.P).ToArray();
        data.WavelengthSource = "nominal FS-8";
    }

    /// <summary>LED peak wavelengths (nm) from a WvlCal.txt, or null when it isn't one.</summary>
    public static double[]? ReadWvlCalPeaks(string path) => ReadWvlCal(path)?.Select(l => l.P).ToArray();

    private static LedLineshape[]? ReadWvlCal(string path)
    {
        try
        {
            var result = new List<LedLineshape>();
            foreach (var line in FsDataParser.ReadLines(path))
            {
                var t = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length < 4) continue;
                double D(int i, double def) => i < t.Length && double.TryParse(t[i], NumberStyles.Float, Ci, out double v) ? v : def;
                if (!(D(0, double.NaN) > 100)) return null;
                result.Add(new LedLineshape
                {
                    P = D(0, 0), W = D(1, 0), E_L = D(2, 0), E_R = D(3, 0),
                    E_L2 = D(6, 1), E_R2 = D(7, 1), S = D(8, 0),
                });
            }
            return result.Count > 0 ? result.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }
}
