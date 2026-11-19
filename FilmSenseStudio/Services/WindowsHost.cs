namespace FilmSenseStudio.Services;

/// <summary>
/// Connects the engine (FilmSense.Core) to Windows before anything reads a setting: preferences stay in the packaged
/// app's local settings and local data (log, measurement history) in its local folder, exactly where they were before
/// the engine moved into its own library.
/// </summary>
internal static class WindowsHost
{
    public static void Initialize()
    {
        try
        {
            var data = Windows.Storage.ApplicationData.Current;
            SettingsStore.Values = data.LocalSettings.Values;
            AppPaths.LocalDataFolder = data.LocalFolder.Path;
        }
        catch
        {
            // Unpackaged run: settings stay in memory and local data goes to the default folder.
        }
    }
}
