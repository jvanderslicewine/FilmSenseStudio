using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>One entry in the bundled material library.</summary>
public sealed record MaterialLibraryItem(string Name, string FilePath, string Category)
{
    public override string ToString() => Name;
}

/// <summary>A category shown in the library's left list. External (browsed) folders are removable.</summary>
public sealed record MaterialCategory(string Name, bool IsExternal = false, string? FolderPath = null);

/// <summary>
/// Access to the material files bundled with the app (the <c>layers</c> folder shipped in the
/// install directory). Used as the default source for "Add layer from file". Materials are
/// organized into category subfolders (Dielectrics, Metals, Semiconductors); math-function and
/// utility templates that live at the folder root are intentionally excluded from the library.
/// </summary>
public static class MaterialLibrary
{
    /// <summary>Sentinel "path" for the virtual EMA entry surfaced by the library search
    /// (typing "ema"): callers create a fresh EMA film instead of loading a file.</summary>
    public const string EmaSentinel = "::EMA::";


    private static readonly string[] SupportedExtensions = { ".txt", ".nk" };

    /// <summary>Category name for the math-function/utility templates that live at the layers root.</summary>
    public const string FunctionsCategory = "Functions";

    /// <summary>Pseudo-category for recently used materials (shown first, opened by default).</summary>
    public const string RecentCategory = "Recent";

    private const string RecentKey = "MaterialLibrary.Recent";
    private const int MaxRecent = 15;

    private const string ExternalFoldersKey = "MaterialLibrary.ExternalFolders";
    private const int MaxExternalFolders = 3;

    /// <summary>
    /// The only root-level templates shown under the "Functions" group. Other root files
    /// (e.g. Cauchy_X, n&amp;k, Pseudo) are intentionally not listed in the library.
    /// </summary>
    private static readonly HashSet<string> FunctionTemplateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cauchy", "Sellmeier", "Tauc-Lorentz", "Multi-Osc", "Void", "Coupled", "Interfacial", "Drude-Lorentz",
    };

    /// <summary>Absolute path of the bundled layers folder (in the app install directory).</summary>
    public static string FolderPath => Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "layers");

    public static bool FolderExists
    {
        get
        {
            try { return Directory.Exists(FolderPath); }
            catch { return false; }
        }
    }

    /// <summary>Everything a material search covers: the bundled library plus the user's added folders.</summary>
    public static List<MaterialLibraryItem> GetSearchPool()
    {
        var pool = new List<MaterialLibraryItem>(GetItems());
        foreach (var folder in GetExternalFolders())
            pool.AddRange(GetItemsInFolder(folder));
        return pool;
    }

    /// <summary>
    /// The ONE material search used everywhere (Material Library dialog and every add/replace search
    /// box). Case- and punctuation-insensitive ("sio2" finds "SiO₂"/"SiO2_thermal"), and every typed
    /// word must appear somewhere in the name, in any order ("thermal sio2" finds "SiO2 (thermal)").
    /// Ranked: exact name, then name starts with the query, then all other matches (alphabetical
    /// within each). Searching "ema" also offers a new effective-medium mix. No result cap.
    /// </summary>
    public static List<MaterialLibraryItem> Search(string query, IEnumerable<MaterialLibraryItem> pool)
    {
        string q = (query ?? string.Empty).Trim();
        var results = new List<MaterialLibraryItem>();
        if (q.Length == 0) return results;

        string qKey = SearchKey(q);
        var words = q.Split(new[] { ' ', '\t', ',', '_', '-', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(SearchKey).Where(w => w.Length > 0).ToArray();

        var ranked = new List<(int Rank, MaterialLibraryItem Item)>();
        foreach (var item in pool)
        {
            string nameKey = SearchKey(item.Name);
            int rank = nameKey == qKey ? 0
                : nameKey.StartsWith(qKey, StringComparison.Ordinal) ? 1
                : nameKey.Contains(qKey, StringComparison.Ordinal) || (words.Length > 0 && words.All(nameKey.Contains)) ? 2
                : -1;
            if (rank >= 0) ranked.Add((rank, item));
        }

        results.AddRange(ranked
            .OrderBy(r => r.Rank)
            .ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Item)
            .DistinctBy(i => i.FilePath));

        if (q.Length >= 2 && "EMA".StartsWith(q, StringComparison.OrdinalIgnoreCase))
            results.Insert(0, new MaterialLibraryItem("EMA (effective medium mix)", EmaSentinel, "Functions"));
        return results;
    }

    /// <summary>Lower-case letters and digits only; subscript digits (₂) fold to ASCII (2).</summary>
    private static string SearchKey(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s)
        {
            char c = ch is >= '₀' and <= '₉' ? (char)('0' + (ch - '₀')) : ch;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Lists the bundled materials: category subfolders become categories, and the templates at the
    /// layers root are grouped under <see cref="FunctionsCategory"/>. Sorted by category then name.
    /// </summary>
    public static IReadOnlyList<MaterialLibraryItem> GetItems()
    {
        try
        {
            if (!Directory.Exists(FolderPath)) return Array.Empty<MaterialLibraryItem>();

            var items = new List<MaterialLibraryItem>();

            // Subfolder materials (Dielectrics, Metals, Semiconductors, …).
            foreach (var dir in Directory.EnumerateDirectories(FolderPath))
            {
                string category = Path.GetFileName(dir);
                foreach (var p in SupportedFilesIn(dir))
                    items.Add(new MaterialLibraryItem(Path.GetFileNameWithoutExtension(p), p, category));
            }

            // Root-level templates → "Functions" group (only the recognized function templates).
            foreach (var p in SupportedFilesIn(FolderPath))
            {
                if (FunctionTemplateNames.Contains(Path.GetFileNameWithoutExtension(p)))
                    items.Add(new MaterialLibraryItem(Path.GetFileNameWithoutExtension(p), p, FunctionsCategory));
            }

            return items
                .OrderBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<MaterialLibraryItem>();
        }
    }

    private static IEnumerable<string> SupportedFilesIn(string dir)
        => Directory.EnumerateFiles(dir)
            .Where(p => SupportedExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Category names for the dropdown: Recent first, then the material subfolders, then Functions.
    /// </summary>
    public static IReadOnlyList<string> GetCategories()
    {
        var subfolderCategories = GetItems()
            .Select(i => i.Category)
            .Where(c => !string.Equals(c, FunctionsCategory, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<string> { RecentCategory };
        result.AddRange(subfolderCategories);
        result.Add(FunctionsCategory);
        return result;
    }

    // ---- Recently used materials ----------------------------------------

    /// <summary>Recently added materials (most recent first), resolved to existing files.</summary>
    public static IReadOnlyList<MaterialLibraryItem> GetRecentItems()
    {
        return ReadRecentPaths()
            .Where(File.Exists)
            .Select(p => new MaterialLibraryItem(Path.GetFileNameWithoutExtension(p), p, CategoryOf(p)))
            .ToList();
    }

    /// <summary>Records a material as recently used (most recent first, de-duplicated, capped).</summary>
    public static void AddRecent(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var paths = ReadRecentPaths().ToList();
            paths.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
            paths.Insert(0, filePath);
            if (paths.Count > MaxRecent) paths = paths.Take(MaxRecent).ToList();
            Services.SettingsStore.Values[RecentKey] = string.Join("\n", paths);
        }
        catch
        {
            // Recent list is best-effort.
        }
    }

    private static IEnumerable<string> ReadRecentPaths()
    {
        try
        {
            if (Services.SettingsStore.Values.TryGetValue(RecentKey, out var v) && v is string s)
                return s.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            // No storage (unpackaged) — no recents.
        }

        return Array.Empty<string>();
    }

    private static string CategoryOf(string filePath)
    {
        try
        {
            string? parent = Path.GetDirectoryName(filePath);
            if (parent != null && string.Equals(Path.GetFullPath(parent), Path.GetFullPath(FolderPath), StringComparison.OrdinalIgnoreCase))
                return FunctionsCategory;
            return parent != null ? Path.GetFileName(parent) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    // ---- External (browsed) folders -------------------------------------

    /// <summary>The recently used external folders (most recent first), filtered to existing dirs.</summary>
    public static IReadOnlyList<string> GetExternalFolders()
        => ReadExternalFolders().Where(Directory.Exists).ToList();

    /// <summary>Where layer files are looked up by name: the bundled library, then the user's added folders.</summary>
    public static IReadOnlyList<string> SearchFolders
    {
        get
        {
            var folders = new List<string> { FolderPath };
            try { folders.AddRange(GetExternalFolders()); }
            catch { /* no app settings (unpackaged tools): the bundled library alone */ }
            return folders;
        }
    }

    /// <summary>The folders that stand for the FS-1's own layer library in an FS-1 export: the bundled library only.
    /// The user's added folders aren't on the instrument, so a layer from one of them is written next to the model.</summary>
    public static IReadOnlyList<string> InstrumentLibraryFolders => new[] { FolderPath };

    /// <summary>Records the folder of a browsed file as a recent external folder (cap 3).</summary>
    public static void AddExternalFolderFromFile(string filePath)
    {
        try
        {
            string? folder = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folder)) return;

            // Don't track the bundled library (or its subfolders) as "external".
            string root = Path.GetFullPath(FolderPath);
            string full = Path.GetFullPath(folder);
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;

            var folders = ReadExternalFolders().ToList();
            folders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
            folders.Insert(0, folder);
            if (folders.Count > MaxExternalFolders) folders = folders.Take(MaxExternalFolders).ToList();
            Services.SettingsStore.Values[ExternalFoldersKey] = string.Join("\n", folders);
        }
        catch
        {
            // Best-effort.
        }
    }

    public static void RemoveExternalFolder(string folder)
    {
        try
        {
            var folders = ReadExternalFolders().ToList();
            folders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
            Services.SettingsStore.Values[ExternalFoldersKey] = string.Join("\n", folders);
        }
        catch
        {
            // Best-effort.
        }
    }

    /// <summary>Supported material files within an arbitrary folder, as library items.</summary>
    public static IReadOnlyList<MaterialLibraryItem> GetItemsInFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return Array.Empty<MaterialLibraryItem>();
            string category = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return SupportedFilesIn(folder)
                .Select(p => new MaterialLibraryItem(Path.GetFileNameWithoutExtension(p), p, category))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<MaterialLibraryItem>();
        }
    }

    private static IEnumerable<string> ReadExternalFolders()
    {
        try
        {
            if (Services.SettingsStore.Values.TryGetValue(ExternalFoldersKey, out var v) && v is string s)
                return s.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            // No storage.
        }

        return Array.Empty<string>();
    }
}
