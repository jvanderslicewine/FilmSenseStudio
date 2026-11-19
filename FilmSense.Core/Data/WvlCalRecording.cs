#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>Recorded per-LED fit parameters from the legacy tool's (or FS Studio's) result files.
/// Mix/Asym are null when only legacy 6-column files (WvlCal.txt / WvlCal nc.txt without the
/// appended expL2 expR2 S columns) were found. The *Dp fields
/// carry each value's decimal count AS WRITTEN in the file (the tool used different precision
/// per column and per file), so comparisons can round our fit to the same precision.</summary>
public sealed class WvlCalRecordedRef
{
    public double En, Br, ExpL, ExpR, Amp, Err;
    public double? MixL, MixR, Asym;
    public int EnDp = 3, BrDp = 3, ExpLDp = 3, ExpRDp = 3, AmpDp = 1, ErrDp = 4;
    public int MixLDp = 3, MixRDp = 3, AsymDp = 3;
}

/// <summary>
/// TEMPORARY verification support (bring-up aid, planned for removal): parses the legacy factory
/// wavelength-cal tool's output files so recorded calibrations can be replayed through our
/// fitter and compared against the recorded results (Factory Setup "Verify file…" + fwdtest
/// wvlcal cover the same ground).
///
/// Files (whitespace-separated, invariant culture; written by the old tool, CDemo.cpp):
///  - Spectra.txt     per line: λ + N×(raw dark-subtracted LED spectrum, their fitted curve).
///                    OVERWRITTEN each run — it always holds the tool's LAST run.
///  - WvlCal nc.txt   per LED: en br expL expR amp err — the fit BEFORE per-config correction
///                    offsets (directly comparable to re-fitting the raw spectra). Preferred.
///                    FS Studio's own writer appends expL2 expR2 S (all 7 shape parameters);
///                    the legacy tool wrote only the first 6 columns.
///  - WvlCal.txt      same layout AFTER corrections (identical to nc on FS-8/G8, which has no
///                    offset files; may differ on older 4-LED configs).
///  - WvlCalData.txt  appended history; only the LAST line matches Spectra.txt. Per LED:
///                    en amp br expL expR mixL mixR asym err (adds tail exponents + asymmetry).
/// </summary>
public sealed class WvlCalRecording
{
    public required double[] Wavelengths { get; init; }
    /// <summary>Raw dark-subtracted spectra, one per LED (column order = LED order).</summary>
    public required double[][] Raw { get; init; }
    /// <summary>The legacy tool's fitted curves, aligned with <see cref="Raw"/>.</summary>
    public required double[][] TheirCurves { get; init; }
    public int LedCount => Raw.Length;

    /// <summary>Recorded fit parameters from companion files in the same folder, or null when
    /// none were found (curve-only comparison still works — Spectra.txt carries their curves).</summary>
    public WvlCalRecordedRef[]? Reference { get; init; }
    public string ReferenceSource { get; init; } = "none";

    public static WvlCalRecording Load(string spectraPath)
    {
        var ci = CultureInfo.InvariantCulture;

        var lines = File.ReadAllLines(spectraPath)
            .Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        if (lines.Length < 50)
            throw new InvalidDataException("Not a legacy Spectra.txt (too few rows).");

        var first = Split(lines[0]);
        if (first.Length < 3 || first.Length % 2 == 0)
            throw new InvalidDataException(
                $"Not a legacy Spectra.txt: expected λ + N×(raw, fit) columns, found {first.Length}.");
        int nLeds = (first.Length - 1) / 2;

        int n = lines.Length;
        var wl = new double[n];
        var raw = new double[nLeds][];
        var theirs = new double[nLeds][];
        for (int j = 0; j < nLeds; j++) { raw[j] = new double[n]; theirs[j] = new double[n]; }
        for (int i = 0; i < n; i++)
        {
            var t = Split(lines[i]);
            if (t.Length != first.Length)
                throw new InvalidDataException($"Ragged row {i + 1}: {t.Length} columns (expected {first.Length}).");
            wl[i] = double.Parse(t[0], ci);
            for (int j = 0; j < nLeds; j++)
            {
                raw[j][i] = double.Parse(t[1 + 2 * j], ci);
                theirs[j][i] = double.Parse(t[2 + 2 * j], ci);
            }
        }

        var reference = LoadReference(Path.GetDirectoryName(spectraPath) ?? ".", nLeds, out string source);

        return new WvlCalRecording
        {
            Wavelengths = wl, Raw = raw, TheirCurves = theirs,
            Reference = reference, ReferenceSource = source,
        };
    }

    private static WvlCalRecordedRef[]? LoadReference(string dir, int nLeds, out string source)
    {
        var ci = CultureInfo.InvariantCulture;
        WvlCalRecordedRef[]? result = null;
        var sources = new System.Collections.Generic.List<string>();

        // Base: the 6-column result files, uncorrected preferred.
        foreach (string name in new[] { "WvlCal nc.txt", "WvlCal.txt" })
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            try
            {
                var rows = File.ReadAllLines(path)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(Split)
                    .ToArray();
                if (rows.Length != nLeds || rows.Any(r => r.Length < 6)) continue;
                result = rows.Select(ParseWvlCalRow).ToArray();
                sources.Add(name == "WvlCal.txt" ? "WvlCal.txt (post-correction)" : name);
                break;
            }
            catch { /* corrupt companion file: keep looking */ }
        }

        // WvlCalData.txt last line: fills the tail exponents + asymmetry (and everything, when
        // no 6-column file exists). Only merged when it is the SAME run (peak positions agree).
        string dataPath = Path.Combine(dir, "WvlCalData.txt");
        if (File.Exists(dataPath))
        {
            try
            {
                var last = File.ReadAllLines(dataPath)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).LastOrDefault();
                var tok = last == null ? Array.Empty<string>() : Split(last);
                if (tok.Length == nLeds * 9)
                {
                    var t = tok.Select(v => double.Parse(v, ci)).ToArray();
                    var fromData = Enumerable.Range(0, nLeds).Select(j => new WvlCalRecordedRef
                    {
                        En = t[j * 9 + 0], EnDp = DecimalsOf(tok[j * 9 + 0]),
                        Amp = t[j * 9 + 1], AmpDp = DecimalsOf(tok[j * 9 + 1]),
                        Br = t[j * 9 + 2], BrDp = DecimalsOf(tok[j * 9 + 2]),
                        ExpL = t[j * 9 + 3], ExpLDp = DecimalsOf(tok[j * 9 + 3]),
                        ExpR = t[j * 9 + 4], ExpRDp = DecimalsOf(tok[j * 9 + 4]),
                        MixL = t[j * 9 + 5], MixLDp = DecimalsOf(tok[j * 9 + 5]),
                        MixR = t[j * 9 + 6], MixRDp = DecimalsOf(tok[j * 9 + 6]),
                        Asym = t[j * 9 + 7], AsymDp = DecimalsOf(tok[j * 9 + 7]),
                        Err = t[j * 9 + 8], ErrDp = DecimalsOf(tok[j * 9 + 8]),
                    }).ToArray();

                    if (result == null)
                    {
                        result = fromData;
                        sources.Add("WvlCalData.txt (last line)");
                    }
                    else if (result[0].MixL == null
                        && Enumerable.Range(0, nLeds).All(j => Math.Abs(fromData[j].En - result[j].En) < 0.5))
                    {
                        for (int j = 0; j < nLeds; j++)
                        {
                            result[j].MixL = fromData[j].MixL;
                            result[j].MixLDp = fromData[j].MixLDp;
                            result[j].MixR = fromData[j].MixR;
                            result[j].MixRDp = fromData[j].MixRDp;
                            result[j].Asym = fromData[j].Asym;
                            result[j].AsymDp = fromData[j].AsymDp;
                        }

                        sources.Add("WvlCalData.txt (E_L2/E_R2/S)");
                    }
                }
            }
            catch { /* corrupt history file: parameter comparison just loses mix/asym */ }
        }

        source = sources.Count > 0 ? string.Join(" + ", sources) : "none";
        return result;
    }

    /// <summary>
    /// Loads a standalone LED-parameter file for cal-vs-cal comparison. Understands the row
    /// layouts of WvlCal.txt / "WvlCal nc.txt" (one LED per line: en br expL expR amp err,
    /// plus expL2 expR2 S in Studio-written files) and WvlCalData.txt (appended history; the
    /// LAST line is used: per LED en amp br expL expR mixL mixR asym err). Returns LEDs sorted
    /// by ascending peak wavelength.
    /// </summary>
    public static WvlCalRecordedRef[] LoadParameterFile(string path)
    {
        var ci = CultureInfo.InvariantCulture;
        var lines = File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        if (lines.Length == 0) throw new InvalidDataException("Empty parameter file.");

        // WvlCalData layout: some line carries N×9 values (N ≥ 2). Use the LAST such line.
        var dataLine = lines.LastOrDefault(l =>
        {
            var n = Split(l).Length;
            return n >= 18 && n % 9 == 0;
        });
        WvlCalRecordedRef[] result;
        if (dataLine != null)
        {
            var tok = Split(dataLine);
            var t = tok.Select(v => double.Parse(v, ci)).ToArray();
            int nLeds = t.Length / 9;
            result = Enumerable.Range(0, nLeds).Select(j => new WvlCalRecordedRef
            {
                En = t[j * 9 + 0], EnDp = DecimalsOf(tok[j * 9 + 0]),
                Amp = t[j * 9 + 1], AmpDp = DecimalsOf(tok[j * 9 + 1]),
                Br = t[j * 9 + 2], BrDp = DecimalsOf(tok[j * 9 + 2]),
                ExpL = t[j * 9 + 3], ExpLDp = DecimalsOf(tok[j * 9 + 3]),
                ExpR = t[j * 9 + 4], ExpRDp = DecimalsOf(tok[j * 9 + 4]),
                MixL = t[j * 9 + 5], MixLDp = DecimalsOf(tok[j * 9 + 5]),
                MixR = t[j * 9 + 6], MixRDp = DecimalsOf(tok[j * 9 + 6]),
                Asym = t[j * 9 + 7], AsymDp = DecimalsOf(tok[j * 9 + 7]),
                Err = t[j * 9 + 8], ErrDp = DecimalsOf(tok[j * 9 + 8]),
            }).ToArray();
        }
        else
        {
            // Per-LED rows: en br expL expR amp err (6+ columns; Studio-written files append
            // expL2 expR2 S for all 7 shape parameters).
            var rows = lines.Select(Split).Where(t => t.Length >= 6).ToArray();
            if (rows.Length < 2)
                throw new InvalidDataException(
                    "Unrecognized parameter file: expected WvlCal-style rows (en br expL expR amp err) " +
                    "or a WvlCalData history line (9 values per LED).");
            result = rows.Select(ParseWvlCalRow).ToArray();

            // The legacy 6-column files never recorded E_L2/E_R2/S — pull them from the
            // WvlCalData.txt history alongside (last line, merged only when it is the SAME run:
            // peaks agree). A Studio-written 9-column file already carried them above.
            string? dir = Path.GetDirectoryName(path);
            if (result[0].MixL == null && dir != null)
            {
                var merged = LoadReference(dir, result.Length, out _);
                if (merged != null && merged[0].MixL != null
                    && Enumerable.Range(0, result.Length).All(j => Math.Abs(merged[j].En - result[j].En) < 0.5))
                {
                    for (int j = 0; j < result.Length; j++)
                    {
                        result[j].MixL = merged[j].MixL;
                        result[j].MixLDp = merged[j].MixLDp;
                        result[j].MixR = merged[j].MixR;
                        result[j].MixRDp = merged[j].MixRDp;
                        result[j].Asym = merged[j].Asym;
                        result[j].AsymDp = merged[j].AsymDp;
                    }
                }
            }
        }

        return result.OrderBy(r => r.En).ToArray();
    }

    /// <summary>One WvlCal-style row: en br expL expR amp err, plus expL2 expR2 S when the file
    /// carries all 7 shape parameters (Studio-written; the legacy tool wrote 6 columns).</summary>
    private static WvlCalRecordedRef ParseWvlCalRow(string[] t)
    {
        var ci = CultureInfo.InvariantCulture;
        var r = new WvlCalRecordedRef
        {
            En = double.Parse(t[0], ci), EnDp = DecimalsOf(t[0]),
            Br = double.Parse(t[1], ci), BrDp = DecimalsOf(t[1]),
            ExpL = double.Parse(t[2], ci), ExpLDp = DecimalsOf(t[2]),
            ExpR = double.Parse(t[3], ci), ExpRDp = DecimalsOf(t[3]),
            Amp = double.Parse(t[4], ci), AmpDp = DecimalsOf(t[4]),
            Err = double.Parse(t[5], ci), ErrDp = DecimalsOf(t[5]),
        };
        if (t.Length >= 9)
        {
            r.MixL = double.Parse(t[6], ci); r.MixLDp = DecimalsOf(t[6]);
            r.MixR = double.Parse(t[7], ci); r.MixRDp = DecimalsOf(t[7]);
            r.Asym = double.Parse(t[8], ci); r.AsymDp = DecimalsOf(t[8]);
        }

        return r;
    }

    private static string[] Split(string line)
        => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Decimal places of a numeric token as written (e.g. "368.23" → 2, "2187" → 0).</summary>
    private static int DecimalsOf(string token)
    {
        int dot = token.IndexOf('.');
        return dot < 0 ? 0 : Math.Min(6, token.Length - dot - 1);
    }
}
