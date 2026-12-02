using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// FS Studio's Mueller matrix data file (tab-separated text):
/// <code>
/// Film_Sense_MuellerData
/// Version 1 (2 with a fourth column or a source waveplate run) / Geometry (Reflection | Straight-through) / Time /
/// Instrument / Firmware / SecondsPerPosition / Temperature /
/// MMCalibration (1 = the incident states included the instrument's MM calibration) / Calibration (which one, or why none) /
/// PlateCalibration, PlateCalibrationTemperature, PlateOrientations, Frame (a source waveplate run: which plate calibration,
/// its temperature, its number of plate orientations, and the frame its states are in: Reflection or Straight-through, the
/// latter when the line is missing) / Angle (the angle of incidence, deg)
/// Matrix  Wavelength Intensity m12 m13 m21 m22 m23 m31 m32 m33 m41 m42 m43 Residual Positions [m14 m24 m34 m44]
///   one row per LED: the matrix normalized to M11 (m11 = 1), with M11 as measured in the Intensity column; the fourth
///   column (written when some LED was solved for all 16 elements; NaN at an LED that wasn't) comes after Positions, so
///   a reader that knows only 12 elements reads the rest as before
/// Lineshapes  Wavelength P W L R L2 R2 Asym                (each LED's lineshape, from the wavelength calibration)
/// Positions  Angle AlignX AlignY Intensity Overload [Plate Polarizer Units PlateAngle]
///   one row per position; a source waveplate run adds each position's plate orientation k and polarizer position j (the
///   instrument's calibration indices, from 0), the plate's motor count (units) and its fast axis (deg, LED mean)
/// Stokes  Position Wavelength S0 S1 S2 S3 X0 X1 X2 X3     (incident and detected, per position and LED)
/// </code>
/// The last two sections are the instrument's data the matrix was solved from. Reading a file back keeps the table and
/// solves the isotropic sample (N, C, S) and the fold-in coefficients (<see cref="MuellerData.FoldIn"/>) from them again. A
/// reflection file without an angle (before FS Studio wrote one) is read at the FS-1's nominal 65°. A file with only the
/// 12-element layout is written exactly as before.
/// </summary>
public static class MuellerFile
{
    public const string Token = "Film_Sense_MuellerData";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static bool IsMuellerFile(string path)
    {
        try
        {
            using var r = new StreamReader(path);
            return r.ReadLine()?.Trim() == Token;
        }
        catch (Exception) { return false; }
    }

    public static bool IsMuellerBytes(byte[] bytes)
    {
        int n = Math.Min(bytes.Length, Token.Length + 3);
        return Encoding.UTF8.GetString(bytes, 0, n).TrimStart('﻿').StartsWith(Token, StringComparison.Ordinal);
    }

    public static string Write(MuellerData d)
    {
        bool column4 = d.HasColumn4;
        bool plate = d.PlateRun || d.Raw?.PlateRun == true;
        var sb = new StringBuilder();
        sb.Append(Token).Append("\r\n");
        Line(sb, "Version", column4 || plate ? "2" : "1");
        Line(sb, "Geometry", MuellerData.GeometryText(d.Geometry));
        Line(sb, "Time", d.Time.ToString("yyyy-MM-dd HH:mm:ss", Inv));
        Line(sb, "Instrument", d.Instrument);
        Line(sb, "Firmware", d.Firmware);
        Line(sb, "SecondsPerPosition", d.SecondsPerPosition.ToString("G6", Inv));
        Line(sb, "Temperature", d.Temperature.ToString("0.00", Inv));
        Line(sb, "MMCalibration", d.MmCalibrated ? "1" : "0");
        Line(sb, "Calibration", OneLine(d.Calibration));
        if (plate)
        {
            Line(sb, "PlateCalibration", OneLine(d.PlateCalibration.Length > 0 ? d.PlateCalibration : d.Raw?.PlateCalibration ?? ""));
            if (d.Raw is { } pr)
            {
                if (double.IsFinite(pr.PlateCalibrationTemperature)) Line(sb, "PlateCalibrationTemperature", pr.PlateCalibrationTemperature.ToString("0.00", Inv));
                Line(sb, "PlateOrientations", pr.PlateOrientations.ToString(Inv));
                Line(sb, "Frame", pr.ReflectionFrame ? "Reflection" : "Straight-through");
            }
        }
        if (double.IsFinite(d.AngleOfIncidence)) Line(sb, "Angle", d.AngleOfIncidence.ToString("0.000", Inv));

        sb.Append("Matrix\tWavelength");
        for (int i = 0; i < MuellerData.Rows; i++)
            for (int j = 0; j < MuellerData.Columns; j++) sb.Append('\t').Append(i + j == 0 ? "Intensity" : MuellerData.ElementName(i, j));
        sb.Append("\tResidual\tPositions");
        if (column4)
            for (int i = 0; i < MuellerData.Rows; i++) sb.Append('\t').Append(MuellerData.ElementName(i, 3));
        sb.Append("\r\n");
        for (int m = 0; m < d.Wavelengths.Length; m++)
        {
            sb.Append('\t').Append(d.Wavelengths[m].ToString("0.00", Inv));
            for (int i = 0; i < MuellerData.Rows; i++)
                for (int j = 0; j < MuellerData.Columns; j++)
                    sb.Append('\t').Append(Num(i + j == 0 ? d.Intensity(m) : d.Element(m, i, j), "0.000000"));
            sb.Append('\t').Append(Num(d.Residual[m], "0.000000")).Append('\t').Append(d.PositionsUsed[m]);
            if (column4)
                for (int i = 0; i < MuellerData.Rows; i++)
                    sb.Append('\t').Append(Num(d.IsMeasured(m, 3) ? d.Element(m, i, 3) : double.NaN, "0.000000"));
            sb.Append("\r\n");
        }

        if (d.LedLineshapes is { } shapes)
        {
            sb.Append("Lineshapes\tWavelength\tP\tW\tL\tR\tL2\tR2\tAsym\r\n");
            for (int m = 0; m < d.Wavelengths.Length && m < shapes.Length; m++)
            {
                if (shapes[m] is not { } l) continue;
                sb.Append('\t').Append(d.Wavelengths[m].ToString("0.00", Inv));
                foreach (double v in new[] { l.P, l.W, l.E_L, l.E_R, l.E_L2, l.E_R2, l.S }) sb.Append('\t').Append(Num(v, "0.####"));
                sb.Append("\r\n");
            }
        }

        if (d.Raw is { } raw)
        {
            bool plateFields = raw.PlateRun;
            sb.Append("Positions\tAngle\tAlignX\tAlignY\tIntensity\tOverload").Append(plateFields ? "\tPlate\tPolarizer\tUnits\tPlateAngle" : "").Append("\r\n");
            foreach (var p in raw.Positions)
            {
                sb.Append('\t').Append(Num(p.AngleDeg, "0.0##")).Append('\t').Append(Num(p.AlignX, "0.00000"))
                  .Append('\t').Append(Num(p.AlignY, "0.00000")).Append('\t').Append(Num(p.Intensity, "0.0000"))
                  .Append('\t').Append(p.Overload ? 1 : 0);
                if (plateFields)
                    sb.Append('\t').Append(p.PlateIndex.ToString(Inv)).Append('\t').Append(p.PolarizerIndex.ToString(Inv))
                      .Append('\t').Append(p.PlateUnits.ToString(Inv)).Append('\t').Append(Num(p.PlateAzimuthDeg, "0.0000"));
                sb.Append("\r\n");
            }
            sb.Append("Stokes\tPosition\tWavelength\tS0\tS1\tS2\tS3\tX0\tX1\tX2\tX3\r\n");
            for (int k = 0; k < raw.Positions.Count; k++)
            {
                var p = raw.Positions[k];
                for (int m = 0; m < raw.Wavelengths.Length && m < p.Incident.Length; m++)
                {
                    sb.Append('\t').Append(k + 1).Append('\t').Append(raw.Wavelengths[m].ToString("0.00", Inv));
                    foreach (double v in p.Incident[m]) sb.Append('\t').Append(Num(v, "G7"));
                    foreach (double v in p.Detected[m]) sb.Append('\t').Append(Num(v, "G7"));
                    sb.Append("\r\n");
                }
            }
        }
        return sb.ToString();
    }

    public static byte[] WriteBytes(MuellerData d) => Encoding.UTF8.GetBytes(Write(d));

    /// <summary>The angle a reflection file without one is analyzed at: the FS-1's nominal angle, as a measurement file
    /// without one is read (FsDataParser).</summary>
    public const double NominalAngle = 65.0;

    /// <summary>Reads a file: its header, the table, the LED lineshapes and the instrument's per-position data (so the
    /// isotropic sample and the fold-in are solved again, <see cref="MuellerData.SolveIsotropic"/>,
    /// <see cref="MuellerData.SolveFoldIn"/>); null when it isn't one.</summary>
    public static MuellerData? Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").TrimStart('﻿').Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != Token) return null;
        var head = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var wvl = new List<double>();
        var mats = new List<double[,]>();
        var res = new List<double>();
        var used = new List<int>();
        var shapeRows = new List<string[]>();
        var positionRows = new List<string[]>();
        var stokesRows = new List<string[]>();
        string section = "";
        // The fourth column's fields in a Matrix row (from its header: m14 m24 m34 m44 after Positions), and a source
        // waveplate run's fields in a Positions row (Plate Polarizer Units PlateAngle); -1 = not in the file.
        var col4 = new[] { -1, -1, -1, -1 };
        int plateAt = -1;
        for (int n = 1; n < lines.Length; n++)
        {
            string line = lines[n].TrimEnd('\r');
            if (line.Length == 0) continue;
            var f = line.Split('\t');
            if (f[0].Length > 0)
            {
                if (f[0] is "Matrix" or "Lineshapes" or "Positions" or "Stokes") section = f[0];
                else if (section.Length == 0 && f.Length >= 2) head[f[0]] = f[1];
                if (f[0] == "Matrix")
                    for (int i = 0; i < MuellerData.Rows; i++) col4[i] = Array.IndexOf(f, MuellerData.ElementName(i, 3));
                else if (f[0] == "Positions") plateAt = Array.IndexOf(f, "Plate");
                continue;
            }
            switch (section)
            {
                case "Lineshapes": shapeRows.Add(f); continue;
                case "Positions": positionRows.Add(f); continue;
                case "Stokes": stokesRows.Add(f); continue;
            }
            if (section != "Matrix" || f.Length < 2 + MuellerData.Rows * MuellerData.Columns) continue;
            wvl.Add(Num(f[1]));
            double m11 = Num(f[2]);
            // All 16 elements where the file has the fourth column for this LED (NaN there: an LED solved for 12).
            var fourth = col4.All(k => k > 0 && k < f.Length) ? col4.Select(k => Num(f[k])).ToArray() : null;
            bool complete = fourth is not null && fourth.All(double.IsFinite);
            var mat = new double[MuellerData.Rows, complete ? MuellerData.AllColumns : MuellerData.Columns];
            int c = 2;
            for (int i = 0; i < MuellerData.Rows; i++)
                for (int j = 0; j < MuellerData.Columns; j++, c++)
                    mat[i, j] = i == 0 && j == 0 ? m11 : Num(f[c]) * m11;
            if (complete)
                for (int i = 0; i < MuellerData.Rows; i++) mat[i, 3] = fourth![i] * m11;
            mats.Add(mat);
            res.Add(c < f.Length ? Num(f[c]) : double.NaN);
            used.Add(c + 1 < f.Length && int.TryParse(f[c + 1], NumberStyles.Integer, Inv, out int u) ? u : 0);
        }
        if (wvl.Count == 0) return null;

        // Rows are matched to LEDs by their wavelength, written as the table writes it.
        var ledOf = new Dictionary<string, int>();
        for (int m = 0; m < wvl.Count; m++) ledOf.TryAdd(wvl[m].ToString("0.00", Inv), m);
        int Led(string s) => ledOf.TryGetValue(Num(s).ToString("0.00", Inv), out int m) ? m : -1;

        LedLineshape?[]? shapes = null;
        foreach (var f in shapeRows)
        {
            int m = f.Length >= 9 ? Led(f[1]) : -1;
            if (m < 0) continue;
            shapes ??= new LedLineshape?[wvl.Count];
            shapes[m] = new LedLineshape
            {
                P = Num(f[2]), W = Num(f[3]), E_L = Num(f[4]), E_R = Num(f[5]), E_L2 = Num(f[6]), E_R2 = Num(f[7]), S = Num(f[8]),
            };
        }

        var geometry = head.TryGetValue("Geometry", out var g) && g.StartsWith("Straight", StringComparison.OrdinalIgnoreCase)
            ? MuellerGeometry.StraightThrough : MuellerGeometry.Reflection;
        double angle = head.TryGetValue("Angle", out var a) ? Num(a) : double.NaN;
        if (angle is not (> 0 and < 90)) angle = geometry == MuellerGeometry.Reflection ? NominalAngle : double.NaN;
        double seconds = head.TryGetValue("SecondsPerPosition", out var s) ? Num(s) : double.NaN;
        double temperature = head.TryGetValue("Temperature", out var tc) ? Num(tc) : double.NaN;
        bool mmCal = head.TryGetValue("MMCalibration", out var mc) && mc.Trim() == "1";
        string calibration = head.GetValueOrDefault("Calibration", "");
        // A source waveplate run (firmware 9.15): its plate calibration, and the plate fields of its positions.
        bool plateRun = head.ContainsKey("PlateCalibration") || plateAt > 0;
        // A run's LED short of 16 elements is unsolved (MuellerData.Solve): a file saved before that has a 12-element solve
        // there, mostly the plate's fourth column folded in, so it is read as unsolved too.
        if (plateRun)
            for (int m = 0; m < mats.Count; m++)
                if (mats[m].GetLength(1) < MuellerData.AllColumns)
                {
                    var none = new double[MuellerData.Rows, MuellerData.Columns];
                    for (int i = 0; i < MuellerData.Rows; i++)
                        for (int j = 0; j < MuellerData.Columns; j++) none[i, j] = double.NaN;
                    mats[m] = none;
                    res[m] = double.NaN;
                }
        string plateCalibration = head.GetValueOrDefault("PlateCalibration", "");
        double plateTemperature = head.TryGetValue("PlateCalibrationTemperature", out var pt) ? Num(pt) : double.NaN;
        int plateOrientations = head.TryGetValue("PlateOrientations", out var po) && int.TryParse(po, NumberStyles.Integer, Inv, out int k0) ? k0 : 0;
        // The states' frame (9.16); a file without the line (9.15) is in the straight-through calibration's.
        bool reflectionFrame = head.TryGetValue("Frame", out var fr) && fr.Trim().StartsWith("Reflection", StringComparison.OrdinalIgnoreCase);

        FsMuellerRaw? raw = null;
        if (positionRows.Count > 0 && stokesRows.Count > 0)
        {
            int nLed = wvl.Count;
            var inc = new double[positionRows.Count][][];
            var det = new double[positionRows.Count][][];
            for (int k = 0; k < positionRows.Count; k++)
            {
                inc[k] = new double[nLed][];
                det[k] = new double[nLed][];
                for (int m = 0; m < nLed; m++)
                {
                    inc[k][m] = new[] { double.NaN, double.NaN, double.NaN, double.NaN };
                    det[k][m] = new[] { double.NaN, double.NaN, double.NaN, double.NaN };
                }
            }
            foreach (var f in stokesRows)
            {
                if (f.Length < 11 || !int.TryParse(f[1], NumberStyles.Integer, Inv, out int k) || --k < 0 || k >= positionRows.Count) continue;
                int m = Led(f[2]);
                if (m < 0) continue;
                for (int i = 0; i < 4; i++)
                {
                    inc[k][m][i] = Num(f[3 + i]);
                    det[k][m][i] = Num(f[7 + i]);
                }
            }
            var positions = new List<FsMuellerPosition>(positionRows.Count);
            for (int k = 0; k < positionRows.Count; k++)
            {
                var f = positionRows[k];
                double At(int i) => i < f.Length ? Num(f[i]) : double.NaN;
                int Int(int i, int none) => i > 0 && i < f.Length && int.TryParse(f[i], NumberStyles.Integer, Inv, out int v) ? v : none;
                var p = new FsMuellerPosition(At(1), At(2), At(3), At(4), f.Length > 5 && f[5].Trim() == "1", inc[k], det[k]);
                if (plateAt > 0)
                    p = p with
                    {
                        PlateIndex = Int(plateAt, -1), PolarizerIndex = Int(plateAt + 1, -1), PlateUnits = Int(plateAt + 2, 0),
                        PlateAzimuthDeg = At(plateAt + 3),
                    };
                positions.Add(p);
            }
            raw = new FsMuellerRaw(wvl.ToArray(), temperature, seconds, positions)
            {
                MmCalibrated = mmCal, Calibration = calibration, AngleOfIncidence = angle,
                PlateRun = plateRun, PlateCalibration = plateCalibration, PlateCalibrationTemperature = plateTemperature,
                PlateOrientations = plateOrientations, ReflectionFrame = reflectionFrame,
            };
        }

        // The fold-in follows the table: none at an LED it has all 16 elements for (as the solve gave it).
        var foldIn = raw is null ? Array.Empty<double[]>() : MuellerData.SolveFoldIn(raw);
        for (int m = 0; m < foldIn.Length && m < mats.Count; m++)
            if (mats[m].GetLength(1) == MuellerData.AllColumns) foldIn[m] = new double[3];

        return new MuellerData
        {
            Geometry = geometry,
            Time = head.TryGetValue("Time", out var t) && DateTime.TryParse(t, Inv, DateTimeStyles.None, out var time) ? time : default,
            Instrument = head.GetValueOrDefault("Instrument", ""),
            Firmware = head.GetValueOrDefault("Firmware", ""),
            SecondsPerPosition = seconds,
            Temperature = temperature,
            MmCalibrated = mmCal,
            Calibration = calibration,
            PlateRun = plateRun,
            PlateCalibration = plateCalibration,
            AngleOfIncidence = angle,
            LedLineshapes = shapes,
            Wavelengths = wvl.ToArray(),
            Matrix = mats.ToArray(),
            Residual = res.ToArray(),
            PositionsUsed = used.ToArray(),
            FoldIn = foldIn,
            Isotropic = raw is null ? Array.Empty<IsotropicNcs>() : MuellerData.SolveIsotropic(raw),
            Raw = raw,
        };
    }

    private static void Line(StringBuilder sb, string key, string value) => sb.Append(key).Append('\t').Append(value).Append("\r\n");

    /// <summary>A header value on one line: tabs and line breaks become spaces.</summary>
    private static string OneLine(string s) => s.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ");

    private static string Num(double v, string format) => double.IsFinite(v) ? v.ToString(format, Inv) : "NaN";

    private static double Num(string s) =>
        double.TryParse(s, NumberStyles.Float, Inv, out double v) ? v : double.NaN;
}
