#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// Builds a map from single-point measurements as FS Studio drives the stage: the instrument's single
/// measurement file (cmd 44, Film_Sense_Data) at each point becomes one <see cref="MapPoint"/>.
/// </summary>
public static class MapBuilder
{
    public const string ZHeightName = "Z Height";
    public const string AngleDetectorName = "Angle Detector";

    /// <summary>
    /// An empty map for a recipe (its substrate and pattern). The wavelengths, LED lineshapes and AOI come from the
    /// first point's data: here when given, else with <see cref="SetSpectralGrid"/> once it is measured.
    /// </summary>
    public static MapData NewMap(MapRecipe p, EllipsometryData? first, IEnumerable<string> paramNames)
    {
        var map = new MapData
        {
            SubstrateShape = p.Substrate == MapSubstrate.Rectangle ? MapSubstrateShape.Rectangle : MapSubstrateShape.Circle,
            PatternType = (int)ScanPatternGenerator.InstrumentPattern(p),
            XSize = p.SizeX,
            YSize = ScanPatternGenerator.SubY(p),
            ShowContour = p.ShowContour,
            ParamNames = paramNames.ToList(),
        };
        if (first is not null) SetSpectralGrid(map, first);
        return map;
    }

    /// <summary>The map's wavelengths, LED lineshapes and nominal AOI, from a point's measurement.</summary>
    public static void SetSpectralGrid(MapData map, EllipsometryData data)
    {
        map.Wavelengths = data.Wavelengths;
        map.LedLineshapes = data.LedLineshapes ?? new List<LedLineshape>();
        map.NominalAOI = data.AnglesOfIncidence.Count > 0 ? data.AnglesOfIncidence[0] : 65.0;
    }

    /// <summary>
    /// One map point from a single measurement file. The file's header carries AlignX, AlignY and the average
    /// intensity after the AOI; each data row is N C S P Int. A file without them (the simulator's) takes
    /// <paramref name="signals"/> instead.
    /// </summary>
    public static MapPoint PointFromSingle(string text, double x, double y, double[] paramValues,
        (double AlignX, double AlignY, double AvgIntensity)? signals, out EllipsometryData data)
    {
        data = FsDataParser.OpenText(text)
            ?? throw new FsDataParser.FsParseException("The measurement file has no data.");
        int nw = data.Wavelengths.Length;
        string[] lines = FsDataParser.SplitLines(text);
        string[] h = lines.Length > 1 ? Fields(lines[1]) : Array.Empty<string>();

        var degPol = new double[nw];
        var depol = data.Depolarization.Count > 0 ? data.Depolarization[0] : new double[nw];
        for (int i = 0; i < nw; i++) degPol[i] = 1.0 - (i < depol.Length ? depol[i] : 0.0);

        var intensity = new double[nw];
        for (int i = 0; i < nw && 2 + nw + i < lines.Length; i++)
        {
            string[] f = Fields(lines[2 + nw + i]);
            if (f.Length > 4) intensity[i] = D(f[4]);
        }

        bool inFile = h.Length > 5;
        return new MapPoint
        {
            X = x,
            Y = y,
            AlignX = inFile ? D(h[3]) : signals?.AlignX ?? 0,
            AlignY = inFile ? D(h[4]) : signals?.AlignY ?? 0,
            AvgIntensity = inFile ? D(h[5]) : signals?.AvgIntensity ?? 0,
            N = (double[])data.N[0].Clone(),
            C = (double[])data.C[0].Clone(),
            S = (double[])data.S[0].Clone(),
            DegPol = degPol,
            Intensity = intensity,
            ParamValues = paramValues,
        };
    }

    private static string[] Fields(string line) =>
        line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    private static double D(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
}
