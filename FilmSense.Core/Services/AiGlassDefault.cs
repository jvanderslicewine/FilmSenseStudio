using System;
using System.IO;
using FilmSenseStudio.Model;
using Newtonsoft.Json;

namespace FilmSenseStudio.Services;

/// <summary>
/// The glass the AI fit uses when it finds a glass or SiO2 substrate, set from its prompt or the Options page; with none
/// set the AI asks. A copy of the material is kept, not its path: the bundled library's folder changes with every app
/// update, and a user's layer file can move.
/// </summary>
public static class AiGlassDefault
{
    private sealed class Stored
    {
        public string Label { get; set; } = string.Empty;
        public string Material { get; set; } = string.Empty;
    }

    private static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FilmSenseStudio", "AiGlassDefault.json");

    /// <summary>The default glass, or null when there is none (or it can't be read: the AI then just asks).</summary>
    public static (IMaterialModel Material, string Label)? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var s = JsonConvert.DeserializeObject<Stored>(File.ReadAllText(FilePath));
            return s == null ? null : (MaterialSerializer.Deserialize(s.Material), s.Label);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"The AI fit's default glass could not be read: {ex.Message}");
            return null;
        }
    }

    public static void Save(IMaterialModel material, string label)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonConvert.SerializeObject(new Stored { Label = label, Material = MaterialSerializer.Serialize(material) }));
    }

    public static void Clear() => File.Delete(FilePath);
}
