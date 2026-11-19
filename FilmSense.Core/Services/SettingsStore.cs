using System.Collections.Concurrent;

namespace FilmSenseStudio.Services;

/// <summary>
/// The key/value store behind the app's preferences (AnalysisSettings, UnitSettings, InstrumentSettings, ...). The
/// host app points <see cref="Values"/> at its platform store before any settings are read: on Windows the packaged
/// app's local settings (so existing preferences carry over), on macOS a settings file. Until a host sets it (tests,
/// tools, the SDK) values live in memory. Stored values are plain bool / int / double / string.
/// </summary>
public static class SettingsStore
{
    public static IDictionary<string, object> Values { get; set; } = new ConcurrentDictionary<string, object>();
}
