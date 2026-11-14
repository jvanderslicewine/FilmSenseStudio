using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// Global per-ELEMENT highlight-box overrides, shared by every tutorial: edit an element's box
/// once in the Tutorial Builder ("Box → all tutorials") and each step in ANY tutorial that
/// targets that element draws the same box. A step's own authored box still wins. Boxes are
/// corner fractions of the target element's bounds, so one entry scales everywhere.
/// Stored at %LOCALAPPDATA%\FilmSenseStudio\highlight_overrides.json.
/// </summary>
public static class HighlightOverrideStore
{
    public sealed class BoxDto
    {
        public double X0 { get; set; }
        public double Y0 { get; set; }
        public double X1 { get; set; }
        public double Y1 { get; set; }
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FilmSenseStudio", "highlight_overrides.json");

    private static Dictionary<string, BoxDto>? _map;

    private static Dictionary<string, BoxDto> Map => _map ??= Load();

    private static Dictionary<string, BoxDto> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, BoxDto>>(File.ReadAllText(FilePath));
                if (parsed is not null)
                    return new Dictionary<string, BoxDto>(parsed, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Highlight overrides failed to load", ex);
        }
        return new Dictionary<string, BoxDto>(StringComparer.OrdinalIgnoreCase);
    }

    public static (double X0, double Y0, double X1, double Y1)? Get(string? targetId)
        => !string.IsNullOrWhiteSpace(targetId) && Map.TryGetValue(targetId, out var b)
            ? (b.X0, b.Y0, b.X1, b.Y1)
            : null;

    public static bool Has(string? targetId)
        => !string.IsNullOrWhiteSpace(targetId) && Map.ContainsKey(targetId);

    public static void Set(string targetId, double x0, double y0, double x1, double y1)
    {
        Map[targetId] = new BoxDto { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 };
        Save();
    }

    public static void Clear(string targetId)
    {
        if (Map.Remove(targetId))
            Save();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Map, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Highlight overrides failed to save", ex);
        }
    }
}
