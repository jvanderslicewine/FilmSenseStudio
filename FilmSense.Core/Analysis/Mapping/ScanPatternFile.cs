#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// The instrument's scan pattern file (<c>SaveScanPattern</c> / <c>OpenScanPattern</c> in FS-1 <c>Trans.cpp</c>):
/// <code>
/// Film_Sense_ScanPattern
/// SubType PatType SubX SubY EdgeExcl PtSpace PtSpace2 PatOffType PatOffX PatOffY hasFlat FlatWidth showContour
/// nPts
/// x y          (nPts lines)
/// </code>
/// tab-separated, CR LF, no final line end. Older files stop after PatOffY. Only the scan settings travel; FS Studio's
/// own settings (Z align, images, model) stay at their defaults on import.
/// </summary>
public static class ScanPatternFile
{
    private const string Signature = "Film_Sense_ScanPattern";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Write(string path, MapRecipe p)
    {
        var pts = ScanPatternGenerator.Generate(p);
        if (ScanPatternGenerator.ByTotal(p, out _))
        {
            // The instrument has no pattern set by its number of points (and no sunflower): it takes the points themselves.
            var q = p.Clone();
            q.TotalPoints = null;
            q.Pattern = MapPatternType.DiscretePoints;
            q.Points = pts;
            p = q;
        }
        else if (ScanPatternGenerator.ByPointsAcross(p, out int across))
        {
            // The instrument sets a square grid by spacing; an even count (no center point) it can only
            // take as its discrete points.
            var q = p.Clone();
            q.Spacing = ScanPatternGenerator.GridSpacing(p);
            q.GridPointsAcross = null;
            if (across % 2 == 0 || across == 1)
            {
                q.Pattern = MapPatternType.DiscretePoints;
                q.Points = pts;
            }
            p = q;
        }
        var sb = new StringBuilder(Signature);
        sb.Append("\r\n").AppendJoin('\t',
            I((int)p.Substrate), I((int)p.Pattern), F(p.SizeX), F(ScanPatternGenerator.SubY(p)), F(p.EdgeExclusion),
            F(p.Spacing), F(p.Spacing2), I((int)p.Offset), F(p.OffsetX), F(p.OffsetY), I(p.HasFlat ? 1 : 0),
            F(p.FlatWidth), I(p.ShowContour ? 1 : 0));
        sb.Append("\r\n").Append(I(pts.Count));
        foreach (var q in pts) sb.Append("\r\n").Append(F(q.X)).Append('\t').Append(F(q.Y));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>Reads a pattern file into a new profile named after the file. Throws <see cref="InvalidDataException"/>.</summary>
    public static MapRecipe Read(string path)
    {
        string[] lines = File.ReadAllText(path).Split('\n').Select(l => l.Trim()).ToArray();
        if (lines.Length < 3 || !lines[0].Contains(Signature, StringComparison.Ordinal))
            throw new InvalidDataException("This is not an FS-1 scan pattern file.");

        string[] h = Fields(lines[1]);
        if (h.Length < 7) throw new InvalidDataException("The scan pattern settings line is incomplete.");
        int subType = Int(h, 0), patType = Int(h, 1);
        if (subType is < 0 or > 1 || patType is < 0 or > 12)
            throw new InvalidDataException($"Unknown substrate {subType} or pattern type {patType}.");
        double subX = Dbl(h, 2), subY = Dbl(h, 3);
        int offType = h.Length > 7 ? Int(h, 7) : 0;

        var p = new MapRecipe
        {
            Name = Path.GetFileNameWithoutExtension(path),
            Substrate = (MapSubstrate)subType,
            Pattern = (MapPatternType)patType,
            SizeX = subX,
            SizeY = subType == 1 && subY > 0 ? subY : subX,
            HoleDiameter = subType == 0 && patType == 2 && subY < subX ? Math.Max(0, subY) : 0,
            EdgeExclusion = Dbl(h, 4),
            Spacing = Dbl(h, 5),
            Spacing2 = Dbl(h, 6),
            // Deskew (4) needs the instrument's alignment marks, which FS Studio does not take.
            Offset = offType is >= 0 and <= 3 ? (MapPatternOffset)offType : MapPatternOffset.None,
            OffsetX = h.Length > 8 ? Dbl(h, 8) : 0,
            OffsetY = h.Length > 9 ? Dbl(h, 9) : 0,
            HasFlat = h.Length > 10 && Int(h, 10) != 0,
            FlatWidth = h.Length > 11 ? Dbl(h, 11) : 5,
            ShowContour = h.Length > 12 && Int(h, 12) != 0,
        };

        // Only discrete points need the stored list: the other types are regenerated from their settings,
        // exactly as the instrument does when its pattern editor opens.
        if (p.Pattern == MapPatternType.DiscretePoints)
        {
            int n = int.TryParse(lines[2], NumberStyles.Integer, Inv, out int c) ? c : 0;
            for (int i = 0; i < n && 3 + i < lines.Length; i++)
            {
                string[] xy = Fields(lines[3 + i]);
                if (xy.Length >= 2) p.Points.Add(new MapPatternPoint(Dbl(xy, 0), Dbl(xy, 1)));
            }
        }
        return p;
    }

    private static string[] Fields(string line) =>
        line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    private static int Int(string[] f, int i) =>
        int.TryParse(f[i], NumberStyles.Integer, Inv, out int v) ? v
        : throw new InvalidDataException($"Field {i + 1} of the settings line is not a whole number.");

    private static double Dbl(string[] f, int i) =>
        double.TryParse(f[i], NumberStyles.Float, Inv, out double v) ? v
        : throw new InvalidDataException($"Field {i + 1} is not a number.");

    private static string I(int v) => v.ToString(Inv);

    /// <summary>C's <c>%f</c>.</summary>
    private static string F(double v) => v.ToString("F6", Inv);
}
