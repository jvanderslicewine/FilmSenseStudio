using System;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>Persisted Map-mode choices: the recipe last used, the stage coordinates, and the measured time per point.</summary>
public sealed class MapSettings
{
    public static MapSettings Current { get; } = new();

    private const string KeyRecipe = "Map.RecipeId";
    private const string KeySecondsPerPoint = "Map.SecondsPerPoint";
    private const string KeyPolar = "Map.PolarCoordinates";
    private const string KeyLastHadStage = "Map.LastHadStage";

    private MapSettings() { }

    /// <summary>Raised when the stage coordinates change (Options).</summary>
    public event EventHandler? Changed;

    public string RecipeId
    {
        get => Get(KeyRecipe) as string ?? string.Empty;
        set => Set(KeyRecipe, value ?? string.Empty);
    }

    /// <summary>The average time per point of the last completed map, for estimates; null before the first.</summary>
    public double? SecondsPerPoint
    {
        get => Get(KeySecondsPerPoint) is double d && d > 0 ? d : null;
        set { if (value is double d && d > 0) Set(KeySecondsPerPoint, d); }
    }

    /// <summary>The instrument last connected has a mapping stage FS Studio can drive; null before the first connect. The
    /// Measure page's layout follows it while no instrument is connected (or its connect handshake is still running).</summary>
    public bool? LastHadStage
    {
        get => Get(KeyLastHadStage) is bool b ? b : null;
        set { if (value is bool b) Set(KeyLastHadStage, b); }
    }

    /// <summary>The stage position is shown and entered as r, θ (θ counterclockwise from +X) instead of x, y (the default).</summary>
    public bool PolarCoordinates
    {
        get => Get(KeyPolar) is true;
        set
        {
            if (value == PolarCoordinates) return;
            Set(KeyPolar, value);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static object? Get(string key)
    {
        try { return ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out var v) ? v : null; }
        catch { return null; }
    }

    private static void Set(string key, object value)
    {
        try { ApplicationData.Current.LocalSettings.Values[key] = value; }
        catch { /* unpackaged / no storage */ }
    }
}
