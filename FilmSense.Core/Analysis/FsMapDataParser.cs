#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Parses Film Sense mapping (translation) data files into <see cref="MapData"/>.
///
/// File layout (manual section 11.1.3):
///   line 1: token "Film_Sense_TranslationData"
///   line 2: #_wvls #_map_pts nominal_AOI #_parms sub_type pattern_type x_size y_size show_contour
///           (negative nominal_AOI = zone-averaged measurements)
///   next #_wvls lines: LED lineshape parameters (same format as single-measurement files)
///   next #_map_pts lines: X Y AlignX AlignY AvgIntensity, then 5 x #_wvls columns storing
///           N, C, S, P(degree of polarization) and intensity per wavelength, then #_parms
///           fitted parameter values
///   next #_parms lines: parameter names
///   last line: general measurement information
/// </summary>
public static class FsMapDataParser
{
    private static readonly char[] Separators = { '\t', ' ' };

    public const string Token = "Film_Sense_TranslationData";

    /// <summary>Cheap content sniff: true when the first line carries the translation-data token.</summary>
    public static bool IsMapFile(string filePath)
    {
        try
        {
            using var reader = new StreamReader(filePath);
            string first = reader.ReadLine();
            return first != null && first.TrimStart().StartsWith(Token, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static MapData Open(string filePath)
    {
        var map = ParseLines(FsDataParser.ReadLines(filePath));
        map.FileName = Path.GetFileName(filePath);
        return map;
    }

    /// <summary>True when the bytes are a mapping file (the measurement history stores maps beside single points).</summary>
    public static bool IsMapBytes(byte[] bytes)
    {
        if (bytes is not { Length: > 0 }) return false;
        int n = Math.Min(bytes.Length, 64);
        int start = n >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return System.Text.Encoding.ASCII.GetString(bytes, start, n - start).TrimStart().StartsWith(Token, StringComparison.Ordinal);
    }

    public static MapData OpenText(string content, string fileName)
    {
        var map = ParseLines(FsDataParser.SplitLines(content));
        map.FileName = fileName ?? string.Empty;
        return map;
    }

    private static MapData ParseLines(string[] lines)
    {
        if (lines.Length < 3)
            throw new FsDataParser.FsParseException("File too short.");

        string token = lines[0].Trim();
        if (!token.StartsWith(Token, StringComparison.Ordinal))
            throw new FsDataParser.FsParseException($"Not a Film Sense mapping data file. First line is: '{token}'");

        var header = lines[1].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (header.Length < 4)
            throw new FsDataParser.FsParseException("Mapping header line (line 2) has insufficient fields.");

        if (!int.TryParse(header[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numWvls) || numWvls < 1)
            throw new FsDataParser.FsParseException("Invalid number of wavelengths on line 2.");
        if (!int.TryParse(header[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numPts) || numPts < 1)
            throw new FsDataParser.FsParseException("Invalid number of map points on line 2.");

        double nominalAoi = 65.0;
        bool zoneAveraged = false;
        if (header.Length > 2 && double.TryParse(header[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double aoi))
        {
            zoneAveraged = aoi < 0;
            nominalAoi = Math.Abs(aoi);
        }

        int numParms = 0;
        if (header.Length > 3) int.TryParse(header[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out numParms);
        if (numParms < 0) numParms = 0;

        var map = new MapData
        {
            NominalAOI = nominalAoi,
            ZoneAveraged = zoneAveraged,
        };

        if (header.Length > 4 && int.TryParse(header[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int subType))
            map.SubstrateShape = subType == 1 ? MapSubstrateShape.Rectangle : MapSubstrateShape.Circle;
        if (header.Length > 5 && int.TryParse(header[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int patternType))
            map.PatternType = patternType;
        if (header.Length > 6 && double.TryParse(header[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double xSize))
            map.XSize = xSize;
        if (header.Length > 7 && double.TryParse(header[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double ySize))
            map.YSize = ySize;
        if (header.Length > 8 && int.TryParse(header[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out int showContour))
            map.ShowContour = showContour == 1;

        int lineshapeStart = 2;
        int pointsStart = lineshapeStart + numWvls;
        if (lines.Length < pointsStart + numPts)
            throw new FsDataParser.FsParseException(
                $"File too short. Expected at least {pointsStart + numPts} lines for {numWvls} wavelengths and {numPts} map points.");

        var wavelengths = new double[numWvls];
        map.LedLineshapes = FsDataParser.ParseLineshapes(lines, lineshapeStart, numWvls, wavelengths);
        map.Wavelengths = wavelengths;

        // Map point rows: 5 location columns + 5*numWvls data columns + numParms parameter columns.
        int expectedCols = 5 + 5 * numWvls + numParms;
        for (int p = 0; p < numPts; p++)
        {
            var parts = lines[pointsStart + p].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5 + 5 * numWvls)
                throw new FsDataParser.FsParseException(
                    $"Map point line {pointsStart + p + 1} has {parts.Length} fields; expected at least {5 + 5 * numWvls} (of {expectedCols}).");

            var pt = new MapPoint
            {
                X = ParseD(parts[0]),
                Y = ParseD(parts[1]),
                AlignX = ParseD(parts[2]),
                AlignY = ParseD(parts[3]),
                AvgIntensity = ParseD(parts[4]),
                N = new double[numWvls],
                C = new double[numWvls],
                S = new double[numWvls],
                DegPol = new double[numWvls],
                Intensity = new double[numWvls],
                ParamValues = new double[numParms],
            };

            // Per wavelength: N, C, S, P, intensity (sequential, 5 columns each).
            for (int w = 0; w < numWvls; w++)
            {
                int o = 5 + 5 * w;
                pt.N[w] = ParseD(parts[o]);
                pt.C[w] = ParseD(parts[o + 1]);
                pt.S[w] = ParseD(parts[o + 2]);
                pt.DegPol[w] = ParseD(parts[o + 3]);
                pt.Intensity[w] = ParseD(parts[o + 4]);
            }

            int parmStart = 5 + 5 * numWvls;
            for (int k = 0; k < numParms && parmStart + k < parts.Length; k++)
                pt.ParamValues[k] = ParseD(parts[parmStart + k]);

            map.Points.Add(pt);
        }

        // Parameter names: one per line after the map points.
        int namesStart = pointsStart + numPts;
        for (int k = 0; k < numParms && namesStart + k < lines.Length; k++)
        {
            string name = lines[namesStart + k].Trim();
            map.ParamNames.Add(string.IsNullOrEmpty(name) ? $"Param {k + 1}" : name);
        }

        while (map.ParamNames.Count < numParms)
            map.ParamNames.Add($"Param {map.ParamNames.Count + 1}");

        // Last (non-empty) line: general measurement information.
        for (int i = lines.Length - 1; i > namesStart + numParms - 1 && i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                map.Info = lines[i].Trim();
                break;
            }
        }

        return map;
    }

    private static double ParseD(string s)
    {
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v);
        return v;
    }
}
