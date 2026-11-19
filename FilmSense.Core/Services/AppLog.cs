using System;
using System.IO;

namespace FilmSenseStudio.Services;

/// <summary>
/// Lightweight file logger for diagnosing instrument/connection issues. Writes timestamped lines to
/// a single rolling file in the app's local data folder (also mirrored to the debugger output).
/// Never throws from a logging call.
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 2 * 1024 * 1024; // roll at ~2 MB
    private static readonly object Gate = new();
    private static string? _path;

    /// <summary>Absolute path of the current log file.</summary>
    public static string FilePath => _path ??= ResolvePath();

    private static string ResolvePath()
    {
        try
        {
            var dir = AppPaths.LocalDataFolder;
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "FilmSenseStudio.log");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "FilmSenseStudio.log");
        }
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null)
        => Write("ERROR", ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}\n{ex}");

    private static void Write(string level, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        System.Diagnostics.Debug.WriteLine(line);

        try
        {
            lock (Gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    try { File.Delete(FilePath); } catch { /* ignore */ }
                }

                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never throw.
        }
    }
}
