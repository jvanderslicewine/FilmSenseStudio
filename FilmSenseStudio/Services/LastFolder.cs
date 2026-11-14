using System;
using System.IO;

namespace FilmSenseStudio.Services;

/// <summary>
/// The shared "working folder": every file the user opens or saves (data, layers, models,
/// projects) notes its folder here, and every file dialog starts from it — so opening data in a
/// job folder makes all subsequent opens and saves land there by default. Bundled library
/// materials are excluded (the install folder must never become the working folder).
/// </summary>
public static class LastFolder
{
    private const string Key = "Files.LastFolder";

    /// <summary>The remembered folder, or null when unset / no longer existing.</summary>
    public static string? Path
    {
        get
        {
            try
            {
                var v = Windows.Storage.ApplicationData.Current.LocalSettings.Values[Key] as string;
                return !string.IsNullOrEmpty(v) && Directory.Exists(v) ? v : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Records the folder containing <paramref name="filePath"/> (null/invalid ignored).</summary>
    public static void Note(string? filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string? dir = System.IO.Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            Windows.Storage.ApplicationData.Current.LocalSettings.Values[Key] = dir;
        }
        catch
        {
            // Settings unavailable — the feature degrades to per-dialog defaults.
        }
    }
}
