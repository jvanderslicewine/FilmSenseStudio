using System.Reflection;
using FilmSenseStudio.Services;

namespace FilmSense.Sdk;

/// <summary>
/// Entry point and environment of the SDK. Everything works without calling <see cref="Initialize"/>; call it to keep
/// preferences and logs in a folder of your choosing (the default is in memory, with logs in the user's local
/// application data).
/// </summary>
public static class FilmSenseSdk
{
    /// <summary>Version of this API. Additions raise the minor number; a change that can break a caller raises the
    /// major number.</summary>
    public static Version ApiVersion { get; } = typeof(FilmSenseSdk).Assembly.GetName().Version ?? new Version(0, 1);

    // the version licensing requests name in their User-Agent ("sdk 0.2.0"), made once: the Guard reads it at every call
    internal static string LicensingVersion { get; } = ApiVersion.ToString(3);

    /// <summary>The engine build this SDK runs on.</summary>
    public static string EngineVersion { get; } =
        typeof(SettingsStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SettingsStore).Assembly.GetName().Version?.ToString() ?? "?";

    /// <summary>Folder holding the bundled material library (<c>layers</c>) and AI models (<c>Assets/ML</c>).</summary>
    public static string ResourceFolder => AppContext.BaseDirectory;

    /// <summary>The license in use (null when none is found). See <see cref="Licensing.License"/> for where the SDK
    /// looks for it.</summary>
    public static Licensing.License? License => Licensing.License.Current;

    /// <summary>Uses the license file (or text) <paramref name="pathOrText"/>.</summary>
    public static Licensing.License UseLicense(string pathOrText) => Licensing.License.Use(pathOrText);

    /// <summary>Optional: keep the engine's local data (log, measurement history) in <paramref name="dataFolder"/>.</summary>
    public static void Initialize(string? dataFolder = null)
    {
        if (!string.IsNullOrWhiteSpace(dataFolder))
        {
            Directory.CreateDirectory(dataFolder);
            AppPaths.LocalDataFolder = dataFolder;
        }
    }
}
