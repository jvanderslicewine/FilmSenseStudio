#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Parses whitespace-delimited Psi/Delta/Intensity spectral mapping files into <see cref="MapData"/>.
///
/// File layout (leading blank lines and a leading tab on the header are tolerated):
///   header row:  AOI  X  Y  wl1  wl2 ... wlN            (wavelengths in nm)
///   data rows:   &lt;Type&gt;  &lt;AOI&gt;  &lt;X&gt;  &lt;Y&gt;  v1  v2 ... vN
/// where Type is Psi, Delta, Depol or Intensity (error rows such as Psi_err are skipped) and each
/// row carries one spectrum for the map location (X, Y). Files with Delta rows load as ordinary
/// N/C/S data; files without them load as Psi-only (<see cref="MapData.HasDelta"/> = false) and the
/// fit then uses only the Psi channel. Intensity spectra are attached to materialized points as a
/// view-only reflectance channel (the values are relative, so they are never fit).
/// </summary>
public static class PsiMapDataParser
{
    private static readonly char[] Separators = { '\t', ' ' };

    /// <summary>Cheap content sniff: true when the first non-blank line is an "AOI X Y wl1 wl2 ..." header.</summary>
    public static bool IsPsiMapFile(string filePath)
    {
        try
        {
            using var reader = new StreamReader(filePath);
            for (int i = 0; i < 5; i++)
            {
                string line = reader.ReadLine();
                if (line == null) return false;
                if (string.IsNullOrWhiteSpace(line)) continue;
                return IsHeaderLine(line);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHeaderLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        var t = line.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        return t.Length >= 4
            && string.Equals(t[0], "AOI", StringComparison.OrdinalIgnoreCase)
            && string.Equals(t[1], "X", StringComparison.OrdinalIgnoreCase)
            && string.Equals(t[2], "Y", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(t[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    public static MapData Open(string filePath)
    {
        var map = ParseLines(File.ReadAllLines(filePath));
        map.FileName = Path.GetFileName(filePath);
        return map;
    }

    private sealed class RawPoint
    {
        public double X, Y;
        public double[] Psi, Delta, Depol, Intensity;
    }

    private static MapData ParseLines(string[] lines)
    {
        int headerIdx = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
        if (headerIdx < 0 || !IsHeaderLine(lines[headerIdx]))
            throw new FsDataParser.FsParseException("Not a Psi/Intensity mapping file: expected an 'AOI X Y wl1 wl2 ...' header line.");

        var header = lines[headerIdx].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        int numWvls = header.Length - 3;
        var wavelengths = new double[numWvls];
        for (int i = 0; i < numWvls; i++)
        {
            if (!double.TryParse(header[3 + i], NumberStyles.Float, CultureInfo.InvariantCulture, out wavelengths[i]))
                throw new FsDataParser.FsParseException($"Header wavelength column {i + 4} ('{header[3 + i]}') is not numeric.");
        }

        // Data rows, grouped by (X, Y) in first-seen order. Coordinates come from fixed-format
        // text, so exact parsed doubles are stable keys; rounding guards float noise anyway.
        var points = new Dictionary<(double X, double Y), RawPoint>();
        var order = new List<RawPoint>();
        double nominalAoi = double.NaN;

        for (int li = headerIdx + 1; li < lines.Length; li++)
        {
            var parts = lines[li].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            // Recognized spectra; anything else (Psi_err, Delta_err, Depol_err, ...) is skipped.
            string tag = parts[0];
            bool isPsi = Is(tag, "Psi");
            bool isDelta = Is(tag, "Delta");
            bool isDepol = Is(tag, "Depol");
            bool isIntensity = Is(tag, "Intensity");
            if (!isPsi && !isDelta && !isDepol && !isIntensity) continue;

            if (parts.Length < 4 + numWvls)
                throw new FsDataParser.FsParseException(
                    $"Line {li + 1}: {tag} row has {parts.Length - 4} spectral values; the header lists {numWvls} wavelengths.");

            double aoi = ParseD(parts[1]);
            double x = ParseD(parts[2]);
            double y = ParseD(parts[3]);
            if (double.IsNaN(nominalAoi) && aoi > 0) nominalAoi = aoi;

            var key = (Math.Round(x, 4), Math.Round(y, 4));
            if (!points.TryGetValue(key, out var pt))
            {
                pt = new RawPoint { X = x, Y = y };
                points[key] = pt;
                order.Add(pt);
            }

            var values = new double[numWvls];
            for (int w = 0; w < numWvls; w++)
                values[w] = ParseD(parts[4 + w]);

            if (isPsi) pt.Psi = values;
            else if (isDelta) pt.Delta = values;
            else if (isDepol) pt.Depol = values;
            else pt.Intensity = values;
        }

        var usable = order.Where(p => p.Psi != null).ToList();
        if (usable.Count == 0)
            throw new FsDataParser.FsParseException("No Psi rows found; the file contains no ellipsometric spectra.");

        // Ascending-wavelength order (shared expectation of the plots and optimizers).
        int[] sortIdx = Enumerable.Range(0, numWvls).OrderBy(i => wavelengths[i]).ToArray();
        bool needSort = sortIdx.Where((v, i) => v != i).Any();
        if (needSort)
        {
            wavelengths = sortIdx.Select(i => wavelengths[i]).ToArray();
            foreach (var p in usable)
            {
                p.Psi = Reorder(p.Psi, sortIdx);
                p.Delta = Reorder(p.Delta, sortIdx);
                p.Depol = Reorder(p.Depol, sortIdx);
                p.Intensity = Reorder(p.Intensity, sortIdx);
            }
        }

        bool hasDelta = usable.All(p => p.Delta != null);
        bool anyIntensity = usable.Any(p => p.Intensity != null);

        var map = new MapData
        {
            Wavelengths = wavelengths,
            NominalAOI = double.IsNaN(nominalAoi) ? 70.0 : nominalAoi,
            HasDelta = hasDelta,
            IntensityAsReflectance = anyIntensity,
            SubstrateShape = MapSubstrateShape.Rectangle,
            XSize = 2.0 * usable.Max(p => Math.Abs(p.X)),
            YSize = 2.0 * usable.Max(p => Math.Abs(p.Y)),
        };

        foreach (var p in usable)
        {
            var n = new double[numWvls];
            var c = new double[numWvls];
            var s = new double[numWvls];
            var degPol = new double[numWvls];
            for (int w = 0; w < numWvls; w++)
            {
                double twoPsi = 2.0 * p.Psi[w] * Math.PI / 180.0;
                n[w] = Math.Cos(twoPsi);
                if (hasDelta)
                {
                    double d = p.Delta[w] * Math.PI / 180.0;
                    c[w] = Math.Sin(twoPsi) * Math.Cos(d);
                    s[w] = Math.Sin(twoPsi) * Math.Sin(d);
                }

                // Stored as degree of polarization P (FS convention); depolarization = 1 - P.
                degPol[w] = p.Depol != null ? 1.0 - p.Depol[w] : 1.0;
            }

            var inten = p.Intensity ?? Array.Empty<double>();
            map.Points.Add(new MapPoint
            {
                X = p.X,
                Y = p.Y,
                AvgIntensity = inten.Length > 0 ? inten.Average() : 0.0,
                N = n,
                C = c,
                S = s,
                DegPol = degPol,
                Intensity = inten,
            });
        }

        // Sample outline auto-detected from the measurement locations (this format carries no
        // substrate geometry); the declared Rectangle shape above stays as the degenerate fallback.
        (map.OutlineX, map.OutlineY) = MapOutline.Compute(map.Points, out double ocx, out double ocy, out double ocr);
        map.OutlineCenterX = ocx;
        map.OutlineCenterY = ocy;
        map.OutlineRadius = ocr;

        int dropped = order.Count - usable.Count;
        map.Info = $"Psi/Delta/Intensity map: {usable.Count} points, {numWvls} wavelengths, AOI {map.NominalAOI:0.###}°"
            + (hasDelta ? string.Empty : ", Psi-only (no Delta)")
            + (dropped > 0 ? $", {dropped} point(s) without a Psi row skipped" : string.Empty);
        return map;
    }

    private static bool Is(string tag, string name) => string.Equals(tag, name, StringComparison.OrdinalIgnoreCase);

    private static double[] Reorder(double[] values, int[] sortIdx)
        => values == null ? null : sortIdx.Select(i => values[i]).ToArray();

    private static double ParseD(string s)
    {
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v);
        return v;
    }
}
