namespace FilmSenseStudio.Services;

/// <summary>
/// Where the app keeps its local data (log file, measurement history, archives). The host app sets
/// <see cref="LocalDataFolder"/> at startup (on Windows the packaged app's local folder); the default is a
/// "FilmSenseStudio" folder in the user's local application data.
/// </summary>
public static class AppPaths
{
    public static string LocalDataFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilmSenseStudio");

    /// <summary>The folder holding the bundled resources (the material library "layers", the AI models "Assets/ML"):
    /// the program's folder, unless a host sets it (the native SDK library sets its own folder).</summary>
    public static string ResourceFolder { get; set; } = AppContext.BaseDirectory;
}
