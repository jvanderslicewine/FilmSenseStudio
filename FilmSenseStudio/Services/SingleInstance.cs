using System;
using System.Threading;

namespace FilmSenseStudio.Services;

/// <summary>
/// Detects whether this is the primary running instance of Sense Studio. A second copy (e.g. a
/// stray debug launch) must not auto-connect to the instrument, because the Film Sense ellipsometer
/// effectively allows a single controlling FS-API client — two clients fighting over the session
/// cause dropped connections and spurious re-initialization (the polarizer "homing" move).
/// </summary>
public static class SingleInstance
{
    // Held for the lifetime of the process so the mutex is not garbage-collected/released early.
    private static Mutex? _mutex;

    /// <summary>True if this process is the first/primary instance (owns the instrument session).</summary>
    public static bool IsPrimary { get; private set; }

    public static void Initialize()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, name: MutexName(OperatingSystem.IsWindows(), Environment.UserName), out bool createdNew);
            IsPrimary = createdNew;
            if (!IsPrimary)
                AppLog.Warn("Another Sense Studio instance is already running; this instance will not auto-connect to the instrument.");
        }
        catch (Exception ex)
        {
            // If the mutex can't be created for any reason, fail open (treat as primary) so a single
            // legitimate instance is never blocked from connecting.
            AppLog.Warn($"SingleInstance check failed ({ex.GetType().Name}); assuming primary.");
            IsPrimary = true;
        }
    }

    // Windows: the session's own namespace, as always. macOS and Linux: .NET scopes a name without a prefix to the shell
    // session, so a copy started from Terminal or over SSH and another from the Dock would both be primary; there the name
    // is global, and carries the user so that each user of the computer still has a primary copy.
    internal static string MutexName(bool windows, string? user)
    {
        const string name = "FilmSenseStudio.SingleInstance";
        if (windows) return name;
        var safe = new System.Text.StringBuilder();
        foreach (char c in user ?? "")
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return $@"Global\{name}.{(safe.Length > 0 ? safe.ToString() : "user")}";
    }
}
