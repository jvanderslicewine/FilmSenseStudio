#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>
/// Loads and saves mapping recipes as JSON files (one recipe per file, named by its id; Single Point is single.json) in
/// %LOCALAPPDATA%\FilmSenseStudio\MapRecipes. The files are hand-editable; enums are written as names.
/// </summary>
public static class MapRecipeStore
{
    public static string FolderPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FilmSenseStudio", "MapRecipes");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static List<MapRecipe> LoadAll()
    {
        var list = new List<MapRecipe>();
        try
        {
            if (!Directory.Exists(FolderPath)) return list;
            foreach (string file in Directory.EnumerateFiles(FolderPath, "*.json"))
            {
                try
                {
                    // custom.json is the retired built-in Custom recipe (+ New Recipe took its place): left alone, not listed.
                    if (FromJson(File.ReadAllText(file)) is { } p && p.Id != "custom") list.Add(p);
                }
                catch (Exception ex)
                {
                    Services.AppLog.Error($"Map recipe '{Path.GetFileName(file)}' failed to load", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Map recipe folder scan failed", ex);
        }
        return list.OrderBy(p => p.IsSinglePoint ? 0 : 1).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static void Save(MapRecipe p)
    {
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(PathFor(p.Id), ToJson(p));
    }

    public static void Delete(string id)
    {
        string path = PathFor(id);
        if (File.Exists(path)) File.Delete(path);
    }

    public static string ToJson(MapRecipe p) => JsonSerializer.Serialize(p, JsonOpts);

    public static MapRecipe? FromJson(string json)
    {
        var p = JsonSerializer.Deserialize<MapRecipe>(json, JsonOpts);
        if (p is null) return null;
        if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(p.Name)) p.Name = p.IsSinglePoint ? "Single Point" : "Recipe";
        p.Points ??= new();
        return p;
    }

    private static string PathFor(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return Path.Combine(FolderPath, new string(id.Select(c => invalid.Contains(c) ? '_' : c).ToArray()) + ".json");
    }
}
