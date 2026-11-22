#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>A map point's camera picture: the file, and the point's number in the run ("P7").</summary>
public readonly record struct MapPointImage(string Path, int Number);

/// <summary>
/// Finds the camera picture of a map point in its map's <see cref="MapData.ImagesFolder"/>. A run names each picture
/// by the point's number and place, "P007 (12.5, -30).jpg"; the place (to 0.1 mm) is what ties it to the point, so
/// skipped points and reopened maps don't matter.
/// </summary>
public static class MapPointImages
{
    private static readonly Regex Name = new(@"^P(\d+) \((-?\d+(?:\.\d+)?), (-?\d+(?:\.\d+)?)\)\.jpe?g$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime Stamp, List<(double X, double Y, int N, string Path)> Files)> Cache = new();

    /// <summary>The picture of point <paramref name="index"/>, or null when the map has none for it.</summary>
    public static MapPointImage? Find(MapData? map, int index)
    {
        if (map?.ImagesFolder is not { Length: > 0 } dir || index < 0 || index >= map.Points.Count) return null;
        var p = map.Points[index];
        MapPointImage? best = null;
        double bestD = double.MaxValue;
        foreach (var f in Files(dir))
        {
            // Names round each coordinate to 0.1 mm: up to 0.05 off on each axis (0.07 together), so the
            // test is per axis; the nearest name within it wins (points are mm apart).
            double dx = Math.Abs(f.X - p.X), dy = Math.Abs(f.Y - p.Y);
            if (dx > 0.06 || dy > 0.06) continue;
            double d = dx * dx + dy * dy;
            if (d < bestD) { bestD = d; best = new MapPointImage(f.Path, f.N); }
        }
        return best;
    }

    /// <summary>The folder's pictures, read again when it changes (a run adds one per point).</summary>
    private static List<(double X, double Y, int N, string Path)> Files(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return new();
            var stamp = Directory.GetLastWriteTimeUtc(dir);
            lock (Gate)
                if (Cache.TryGetValue(dir, out var c) && c.Stamp == stamp) return c.Files;
            var list = new List<(double, double, int, string)>();
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var m = Name.Match(System.IO.Path.GetFileName(path));
                if (!m.Success) continue;
                list.Add((double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), path));
            }
            lock (Gate) Cache[dir] = (stamp, list);
            return list;
        }
        catch
        {
            return new();
        }
    }
}
