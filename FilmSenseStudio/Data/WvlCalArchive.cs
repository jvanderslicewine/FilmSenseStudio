#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>
/// The Wavelength Cal folder (<see cref="ArchiveRoot"/>): every calibration run's raw files — one subfolder
/// per unit, one date-stamped folder per run (Spectra.txt, WvlCal.txt, CalInfo.txt; WvlCalData.txt appended
/// at the unit level) — and the production history file (see <see cref="Production.ProductionHistory"/>).
/// </summary>
public static class WvlCalArchive
{
    private const string RootSettingKey = "WvlCal.ArchiveRoot";

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FS Studio", "Wavelength Cal");

    private static string? _root;

    /// <summary>The Wavelength Cal folder: every run's files and the production history file (persisted;
    /// default Documents\FS Studio\Wavelength Cal).</summary>
    public static string ArchiveRoot
    {
        get
        {
            if (_root != null) return _root;
            try
            {
                if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[RootSettingKey] is string s
                    && !string.IsNullOrWhiteSpace(s))
                    return _root = s;
            }
            catch { /* unpackaged / no storage: default */ }
            return _root = DefaultRoot;
        }
        set
        {
            string root = string.IsNullOrWhiteSpace(value) ? DefaultRoot : value;
            if (string.Equals(_root, root, StringComparison.OrdinalIgnoreCase)) return;
            _root = root;
            try { Windows.Storage.ApplicationData.Current.LocalSettings.Values[RootSettingKey] = _root; }
            catch { /* ignore persistence failure */ }
            Changed?.Invoke();
        }
    }

    /// <summary>Raised when the folder changes (which also switches the production history).</summary>
    public static event Action? Changed;

    // ---- run folders --------------------------------------------------------------------------------
    // <archive>\<unit>\<yyyy-MM-dd HHmm>[ Continuous]\ — one date-stamped folder per calibration run
    // (Spectra.txt, WvlCal.txt, WvlCal nc.txt, CalInfo.txt), so a re-calibration never overwrites an earlier
    // run. WvlCalData.txt (every run appended) stays at the unit level. Older runs sit in the unit folder.

    /// <summary>Written into each run folder: unit, instrument type, pinhole, mode, integration time, date.</summary>
    public const string RunInfoFileName = "CalInfo.txt";

    private static readonly System.Text.RegularExpressions.Regex RunFolderRx = new(@"^\d{4}-\d{2}-\d{2} \d{4}");

    /// <summary>True for a date-stamped run folder name.</summary>
    public static bool IsRunFolder(string name) => RunFolderRx.IsMatch(name);

    /// <summary>A new (not yet existing) run folder under <paramref name="unitDir"/>, named by date and time.</summary>
    public static string NewRunFolder(string unitDir, DateTime when, bool continuous)
    {
        string stamp = when.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + (continuous ? " Continuous" : "");
        string dir = Path.Combine(unitDir, stamp);
        for (int i = 2; Directory.Exists(dir); i++) dir = Path.Combine(unitDir, $"{stamp} ({i})");
        return dir;
    }

    /// <summary>A unit's most recent step-mode Spectra.txt: from its newest run folder, or directly in the
    /// unit folder (runs saved before run folders existed). Null when there is none.</summary>
    public static string? LatestSpectra(string unitDir)
    {
        try
        {
            return Directory.GetDirectories(unitDir)
                .Where(d => IsRunFolder(Path.GetFileName(d)) && !Path.GetFileName(d).Contains("Continuous", StringComparison.OrdinalIgnoreCase))
                .Select(d => Path.Combine(d, "Spectra.txt"))
                .Append(Path.Combine(unitDir, "Spectra.txt"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTime)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>The instrument type and pinhole recorded in a run folder's CalInfo.txt (nulls when absent).</summary>
    public static (string? Instrument, string? Pinhole) ReadRunInfo(string runDir)
    {
        string? instrument = null, pinhole = null;
        try
        {
            string path = Path.Combine(runDir, RunInfoFileName);
            if (!File.Exists(path)) return (null, null);
            foreach (var line in File.ReadAllLines(path))
            {
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                string key = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
                if (key.Equals("Instrument", StringComparison.OrdinalIgnoreCase)) instrument = value;
                else if (key.Equals("Pinhole", StringComparison.OrdinalIgnoreCase)) pinhole = value;
            }
        }
        catch (Exception ex) { Services.AppLog.Error($"Wavelength calibration: could not read {runDir}\\{RunInfoFileName}", ex); }
        return (instrument, pinhole);
    }
}
