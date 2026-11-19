namespace FilmSenseStudio.Services;

/// <summary>
/// File paths that work on Windows and macOS. Library-relative paths in the code, recipes and saved files are written
/// Windows-style ("Semiconductors\Si.txt"); on macOS a backslash is an ordinary file-name character, so such a path
/// must have its separators converted before it is opened. On Windows these helpers change nothing.
/// </summary>
public static class PortablePath
{
    /// <summary>The path with Windows separators converted for this platform (unchanged on Windows).</summary>
    public static string Normalize(string path) =>
        Path.DirectorySeparatorChar == '\\' || string.IsNullOrEmpty(path) ? path : path.Replace('\\', Path.DirectorySeparatorChar);

    /// <summary><see cref="Path.Combine(string, string)"/> of a folder and a (possibly Windows-style) relative path.</summary>
    public static string Combine(string folder, string relative) => Path.Combine(folder, Normalize(relative));
}
