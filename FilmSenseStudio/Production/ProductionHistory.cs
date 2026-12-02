#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Production;

/// <summary>
/// The PRODUCTION HISTORY store: every calibration value reported for each system, in ONE file,
/// ProductionHistory.json, in the Wavelength Cal folder (<see cref="WvlCalArchive.ArchiveRoot"/>) next to the
/// run files. The software reads and writes only that file — no copy in the install, no merging — so
/// installing, updating or uninstalling the software never touches it, and backing up or moving the folder
/// takes it along. It is re-read whenever it changed on disk (e.g. copied in from another PC), and every
/// change re-reads it first, so nothing written by someone else is overwritten with a stale copy.
///
/// Unit names are reused: a SYSTEM is a run of calibrations under one name with no gap longer than
/// <see cref="ReplaceWindowDays"/> (see <see cref="SystemKeys"/>). The checks against the other systems
/// live in <see cref="ProductionCheck"/>; the alarm settings in <see cref="ProductionAlarms"/>.
/// </summary>
public static class ProductionHistory
{
    public const string HistoryFileName = "ProductionHistory.json";

    /// <summary>The production history file: ProductionHistory.json in the Wavelength Cal folder.</summary>
    public static string HistoryPath => Path.Combine(WvlCalArchive.ArchiveRoot, HistoryFileName);

    /// <summary>Raised (on the caller's thread) after the history was changed by this app.</summary>
    public static event Action? Changed;

    private sealed class HistoryFile
    {
        public int Version { get; set; } = 1;
        public List<ProductionRecord> Records { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        // A LED value that isn't a number (a failed LED fit) is written as "NaN" / "Infinity", as sent, rather than stopping
        // the save (step values: see Save).
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly object Gate = new();
    private static List<ProductionRecord>? _records;
    private static string? _loadedFrom;
    private static DateTime _loadedStamp;

    /// <summary>Set while the history file exists but cannot be read (damaged, or locked). Nothing is
    /// written until it reads again, so the file is never overwritten.</summary>
    public static string? LoadError { get; private set; }

    /// <summary>Every record, as in the history file (re-read when the folder or the file changed).</summary>
    private static List<ProductionRecord> All
    {
        get
        {
            string path = HistoryPath;
            DateTime stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (_records != null && path == _loadedFrom && stamp == _loadedStamp && LoadError == null) return _records;
            _loadedFrom = path;
            _loadedStamp = stamp;
            return _records = ReadFile(path);
        }
    }

    /// <summary>The history, newest first.</summary>
    public static List<ProductionRecord> Records
    {
        get { lock (Gate) return All.OrderByDescending(r => r.Date).ThenByDescending(r => r.Modified).ToList(); }
    }

    private static List<ProductionRecord> ReadFile(string path)
    {
        LoadError = null;
        if (!File.Exists(path)) return new();
        static void RenameLegacyValueNames(ProductionRecord r)
        {
            // Records saved before the goodness-of-fit number was renamed name it "Fit Diff": same value, now "RMSE".
            foreach (var stage in r.Stages ?? new())
                foreach (var key in stage.Values.Keys.Where(k => k.Contains("Fit Diff", StringComparison.Ordinal)).ToList())
                {
                    string renamed = key.Replace("Fit Diff", "RMSE", StringComparison.Ordinal);
                    if (!stage.Values.ContainsKey(renamed)) stage.Values[renamed] = stage.Values[key];
                    stage.Values.Remove(key);
                }
        }
        try
        {
            // Files from before the single-file history may still hold deleted records: skip them.
            var records = (JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(path), JsonOpts)?.Records ?? new())
                .Where(r => !r.Deleted).ToList();
            foreach (var r in records) RenameLegacyValueNames(r);
            return records;
        }
        catch (Exception ex)
        {
            LoadError = $"Could not read the production history file {path} ({ex.Message}).";
            Services.AppLog.Error("Production history: " + LoadError, ex);
            return new();
        }
    }

    private static void Save()
    {
        if (LoadError != null)
            throw new InvalidOperationException(LoadError + " Nothing was written, so the file is not overwritten.");
        // A step value that isn't a number (e.g. from an acquisition with no signal) is left out, as not reported: compared
        // with as a reference it would void that value's production check for every later system.
        foreach (var r in _records!)
            foreach (var stage in r.Stages ?? new())
                foreach (var key in stage.Values.Where(v => !double.IsFinite(v.Value)).Select(v => v.Key).ToList())
                    stage.Values.Remove(key);
        string path = HistoryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";   // write-then-replace: a crash never leaves a half-written history
        File.WriteAllText(tmp, JsonSerializer.Serialize(new HistoryFile { Records = _records! }, JsonOpts));
        File.Move(tmp, path, overwrite: true);
        _loadedStamp = File.GetLastWriteTimeUtc(path);
    }

    /// <summary>Runs <paramref name="change"/> on the current records and saves; true when it saved.</summary>
    private static bool Change(Func<List<ProductionRecord>, bool> change)
    {
        bool saved;
        lock (Gate)
        {
            var all = All;
            saved = change(all);
            if (saved)
            {
                try { Save(); }
                catch
                {
                    // Not saved: forget the change (made on the cached records), so nothing shows it as saved and the next
                    // change starts from the file.
                    _records = null;
                    throw;
                }
            }
        }
        if (saved) Changed?.Invoke();
        return saved;
    }

    public static void Add(ProductionRecord rec)
    {
        rec.Modified = DateTime.Now;
        rec.AppVersion ??= typeof(ProductionHistory).Assembly.GetName().Version?.ToString();
        Change(all => { all.Add(rec); return true; });
    }

    /// <summary>Changes the record <paramref name="id"/> in place (e.g. adds a procedure step) and saves.
    /// False when the record is no longer in the history (deleted meanwhile).</summary>
    public static bool Update(string id, Action<ProductionRecord> update) => Change(all =>
    {
        var rec = all.FirstOrDefault(r => r.Id == id);
        if (rec == null) return false;
        update(rec);
        rec.Modified = DateTime.Now;
        return true;
    });

    public static void SetIncludeInReference(string id, bool include) => Change(all =>
    {
        var rec = all.FirstOrDefault(r => r.Id == id);
        if (rec == null || rec.IncludeInReference == include) return false;
        rec.IncludeInReference = include;
        rec.Modified = DateTime.Now;
        return true;
    });

    public static void Delete(string id) => Change(all => all.RemoveAll(r => r.Id == id) > 0);

    /// <summary>Clears the whole production history (the file is left empty). Returns how many records
    /// were cleared.</summary>
    public static int ClearAll()
    {
        int n = 0;
        Change(all =>
        {
            n = all.Count;
            all.Clear();
            return n > 0;
        });
        return n;
    }

    public static string InstrumentFor(int ledCount) => ledCount >= 8 ? "FS-8" : "FS-4";

    // ---- re-calibration within the replace window ---------------------------------------------------

    /// <summary>A calibration of the same unit with the same instrument type and pinhole within this many
    /// days of an earlier one asks whether it replaces that record (e.g. the earlier calibration failed).</summary>
    public const int ReplaceWindowDays = 14;

    /// <summary>The unit's calibration records (with LEDs) with the same instrument type and pinhole from the
    /// last <see cref="ReplaceWindowDays"/> days, newest first.</summary>
    public static List<ProductionRecord> RecentSameConfig(string unit, string instrument, string pinhole, DateTime now) =>
        Records.Where(r => string.Equals(r.Unit, unit, StringComparison.OrdinalIgnoreCase)
                           && r.Leds.Count > 0 && r.InstrumentType == instrument && r.Pinhole == pinhole
                           && now - r.Date <= TimeSpan.FromDays(ReplaceWindowDays))
            .ToList();

    // ---- systems: unit names are reused ---------------------------------------------------------------
    // A unit name (fs20) is reused for a new instrument months later, and the serial number is not yet set
    // at wavelength calibration. So a SYSTEM is a run of calibrations under one name with no gap longer
    // than ReplaceWindowDays: a name calibrated more than 2 weeks after its previous calibration is a NEW
    // system reusing the name (the same 2-week rule as the replace prompt). Each system is its own unit
    // in the production check.

    /// <summary>Each record's system, by record Id: "&lt;unit&gt;|&lt;first calibration yyyy-MM-dd HH:mm&gt;".</summary>
    public static Dictionary<string, string> SystemKeys(IEnumerable<ProductionRecord> history)
    {
        var keys = new Dictionary<string, string>();
        foreach (var g in history.Where(r => !r.Deleted).GroupBy(r => r.Unit, StringComparer.OrdinalIgnoreCase))
        {
            DateTime? prev = null;
            string key = "";
            foreach (var r in g.OrderBy(r => r.Date))
            {
                if (prev is not { } p || r.Date - p > TimeSpan.FromDays(ReplaceWindowDays))
                    key = $"{g.Key}|{r.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
                keys[r.Id] = key;
                prev = r.Date;
            }
        }
        return keys;
    }

    /// <summary>Display names for systems: the unit name — dated ("fs20 (from 2026-09-28)") when the name
    /// has been used by more than one system.</summary>
    public static Dictionary<string, string> SystemLabels(IEnumerable<string> systemKeys)
    {
        var keys = systemKeys.Distinct().ToList();
        static string UnitOf(string k) => k[..k.LastIndexOf('|')];
        return keys.ToDictionary(k => k, k =>
        {
            string unit = UnitOf(k);
            bool reused = keys.Count(o => string.Equals(UnitOf(o), unit, StringComparison.OrdinalIgnoreCase)) > 1;
            return reused ? $"{unit} (from {k[(k.LastIndexOf('|') + 1)..][..10]})" : unit;
        });
    }

    /// <summary>The system a calibration of <paramref name="unit"/> at <paramref name="when"/> belongs to:
    /// the system that name was calibrated as within the previous 2 weeks, or null (a new system).</summary>
    public static string? SystemAt(string unit, DateTime when, IList<ProductionRecord> history, Dictionary<string, string> keys)
    {
        var last = history
            .Where(r => !r.Deleted && string.Equals(r.Unit, unit, StringComparison.OrdinalIgnoreCase) && r.Date <= when)
            .OrderByDescending(r => r.Date).FirstOrDefault();
        return last != null && when - last.Date <= TimeSpan.FromDays(ReplaceWindowDays) ? keys.GetValueOrDefault(last.Id) : null;
    }
}
