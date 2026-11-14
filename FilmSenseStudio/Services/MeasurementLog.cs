using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace FilmSenseStudio.Services;

/// <summary>One logged measurement: the raw data file plus what it was.</summary>
public sealed class MeasurementLogEntry
{
    public string Id { get; set; } = "";
    public DateTime Time { get; set; }
    /// <summary>"Single Point", "Real Time" or "Map".</summary>
    public string Kind { get; set; } = "";
    /// <summary>Short description, e.g. "Ellipsometry · 2.5 s · Simulation".</summary>
    public string Detail { get; set; } = "";
    /// <summary>File extension of the stored data (".txt").</summary>
    public string Extension { get; set; } = ".txt";
    /// <summary>User-given name (null = shown by time and kind). Also the default file name on Save.</summary>
    public string? Name { get; set; }
    /// <summary>When it was moved to the recycle bin (null = in the log).</summary>
    public DateTime? Deleted { get; set; }
}

/// <summary>
/// Every measurement is kept automatically (no "save data" step to forget): the raw data file and a
/// small JSON sidecar per entry under the app's local data folder. Deleting moves an entry to a recycle
/// bin, which keeps it for <see cref="InstrumentSettings.RecycleBinDays"/> days before purging it.
/// </summary>
public static class MeasurementLog
{
    private static readonly object Gate = new();
    private static string? _root;

    /// <summary>Raised after any change (add, delete, restore, purge).</summary>
    public static event EventHandler? Changed;

    private static string Root
    {
        get
        {
            if (_root != null) return _root;
            string baseDir;
            try { baseDir = Windows.Storage.ApplicationData.Current.LocalFolder.Path; }
            catch { baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilmSenseStudio"); }
            _root = Path.Combine(baseDir, "MeasurementLog");
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(BinDir);
            return _root;
        }
    }

    private static string BinDir => Path.Combine(_root ?? Root, "RecycleBin");

    private static string Dir(bool bin) => bin ? BinDir : Root;
    private static string DataPath(MeasurementLogEntry e, bool bin) => Path.Combine(Dir(bin), e.Id + e.Extension);
    private static string MetaPath(MeasurementLogEntry e, bool bin) => Path.Combine(Dir(bin), e.Id + ".json");
    private static string ImagesPath(MeasurementLogEntry e, bool bin) => Path.Combine(Dir(bin), e.Id + "_images");
    private static string StagingDir => Path.Combine(Root, "Staging");

    /// <summary>A new empty folder for a map's camera images while it is measured (moved into the entry by <see cref="Add"/>).</summary>
    public static string NewImagesStaging()
    {
        string dir = Path.Combine(StagingDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>The entry's camera-image folder (a map measured with "save image at every point"), or null.</summary>
    public static string? ImagesFolder(MeasurementLogEntry e)
    {
        string dir = ImagesPath(e, e.Deleted != null);
        return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any() ? dir : null;
    }

    /// <summary>Copies the entry's images beside a saved copy of its data: "Wafer 3.txt" gets "Wafer 3_images".</summary>
    public static void CopyImages(MeasurementLogEntry e, string savedDataPath)
    {
        if (ImagesFolder(e) is not { } from) return;
        try
        {
            string to = Path.Combine(Path.GetDirectoryName(savedDataPath) ?? ".", Path.GetFileNameWithoutExtension(savedDataPath) + "_images");
            Directory.CreateDirectory(to);
            foreach (string f in Directory.EnumerateFiles(from))
                File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Measurement history: could not copy the images of {e.Id}", ex);
        }
    }

    /// <summary>
    /// Stores a measurement and returns its entry (null if the bytes are empty or the write failed).
    /// <paramref name="imagesFrom"/> (from <see cref="NewImagesStaging"/>) becomes the entry's image folder.
    /// </summary>
    public static MeasurementLogEntry? Add(byte[]? bytes, string kind, string detail, DateTime? time = null, string? imagesFrom = null)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            var t = time ?? DateTime.Now;
            var e = new MeasurementLogEntry
            {
                Id = t.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture),
                Time = t,
                Kind = kind,
                Detail = detail,
            };
            lock (Gate)
            {
                while (File.Exists(MetaPath(e, false))) e.Id += "_1";   // two in the same millisecond
                File.WriteAllBytes(DataPath(e, false), bytes);
                File.WriteAllText(MetaPath(e, false), JsonConvert.SerializeObject(e, Formatting.Indented));
                if (imagesFrom is not null && Directory.Exists(imagesFrom))
                {
                    try
                    {
                        if (Directory.EnumerateFileSystemEntries(imagesFrom).Any()) Directory.Move(imagesFrom, ImagesPath(e, false));
                        else TryDeleteDir(imagesFrom);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error($"Measurement history: the images of {e.Id} stay in {imagesFrom}", ex);
                    }
                }
            }
            Changed?.Invoke(null, EventArgs.Empty);
            return e;
        }
        catch (Exception ex)
        {
            AppLog.Error("Measurement history: could not store a measurement", ex);
            return null;
        }
    }

    /// <summary>Log entries (newest first).</summary>
    public static IReadOnlyList<MeasurementLogEntry> List() => Read(bin: false);

    /// <summary>Recycle-bin entries (most recently deleted first), after purging expired ones.</summary>
    public static IReadOnlyList<MeasurementLogEntry> ListBin()
    {
        PurgeExpired();
        return Read(bin: true).OrderByDescending(e => e.Deleted ?? e.Time).ToList();
    }

    public static byte[]? ReadData(MeasurementLogEntry e)
    {
        try
        {
            bool bin = e.Deleted != null;
            return File.ReadAllBytes(DataPath(e, bin));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Measurement history: could not read {e.Id}", ex);
            return null;
        }
    }

    /// <summary>Renames an entry (display name + default save name); blank clears the name.</summary>
    public static void Rename(MeasurementLogEntry e, string? name)
    {
        try
        {
            bool bin = e.Deleted != null;
            lock (Gate)
            {
                e.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                File.WriteAllText(MetaPath(e, bin), JsonConvert.SerializeObject(e, Formatting.Indented));
            }
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Measurement history: could not rename {e.Id}", ex);
        }
    }

    /// <summary>Moves an entry to the recycle bin.</summary>
    public static void Delete(MeasurementLogEntry e)
    {
        if (e.Deleted != null) return;
        Move(e, toBin: true);
    }

    /// <summary>Moves an entry from the recycle bin back to the log.</summary>
    public static void Restore(MeasurementLogEntry e)
    {
        if (e.Deleted == null) return;
        Move(e, toBin: false);
    }

    /// <summary>Removes a recycle-bin entry for good.</summary>
    public static void DeletePermanently(MeasurementLogEntry e)
    {
        lock (Gate) Remove(e);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void EmptyBin()
    {
        lock (Gate)
            foreach (var e in Read(bin: true)) Remove(e);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void Remove(MeasurementLogEntry binEntry)
    {
        TryDelete(DataPath(binEntry, true));
        TryDelete(MetaPath(binEntry, true));
        TryDeleteDir(ImagesPath(binEntry, true));
    }

    /// <summary>Permanently removes recycle-bin entries older than the retention period.</summary>
    public static void PurgeExpired()
    {
        int days = Math.Max(1, InstrumentSettings.Current.RecycleBinDays);
        var cutoff = DateTime.Now.AddDays(-days);
        bool any = false;
        lock (Gate)
        {
            foreach (var e in Read(bin: true).Where(e => (e.Deleted ?? e.Time) < cutoff))
            {
                Remove(e);
                any = true;
            }
            // Images of a map that never finished (the app closed mid-map).
            try
            {
                if (Directory.Exists(StagingDir))
                    foreach (string d in Directory.EnumerateDirectories(StagingDir))
                        if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1)) TryDeleteDir(d);
            }
            catch { }
        }
        if (any) Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void Move(MeasurementLogEntry e, bool toBin)
    {
        try
        {
            lock (Gate)
            {
                bool fromBin = !toBin;
                File.Move(DataPath(e, fromBin), DataPath(e, toBin), overwrite: true);
                if (Directory.Exists(ImagesPath(e, fromBin)))
                {
                    TryDeleteDir(ImagesPath(e, toBin));
                    Directory.Move(ImagesPath(e, fromBin), ImagesPath(e, toBin));
                }
                TryDelete(MetaPath(e, fromBin));
                e.Deleted = toBin ? DateTime.Now : null;
                File.WriteAllText(MetaPath(e, toBin), JsonConvert.SerializeObject(e, Formatting.Indented));
            }
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Measurement history: could not {(toBin ? "delete" : "restore")} {e.Id}", ex);
        }
    }

    private static List<MeasurementLogEntry> Read(bool bin)
    {
        var list = new List<MeasurementLogEntry>();
        try
        {
            lock (Gate)
                foreach (var meta in Directory.EnumerateFiles(Dir(bin), "*.json"))
                {
                    try
                    {
                        var e = JsonConvert.DeserializeObject<MeasurementLogEntry>(File.ReadAllText(meta));
                        if (e != null && File.Exists(DataPath(e, bin))) list.Add(e);
                    }
                    catch { /* skip a damaged sidecar */ }
                }
        }
        catch (Exception ex)
        {
            AppLog.Error("Measurement history: could not list entries", ex);
        }
        return list.OrderByDescending(e => e.Time).ToList();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
