using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>
/// One tombstone (FilmSense-Tombstones-1, licensing spec §8.6): the activation it refuses, its license number (for
/// people), why (deactivated, removed or revoked), when it was written, and when it was lifted (null until then). A
/// lifted entry refuses nothing; writing a new tombstone for the activation clears the lift. The two times are stamps that
/// follow the order of events for the activation, not just the clock: a new entry's created time is at least 1 s after
/// the activation's latest liftedUtc, and a lift's liftedUtc is never earlier than an entry it lifted.
/// </summary>
internal sealed record TombstoneEntry(string ActivationId, string LicenseNumber, TombstoneReason Reason, DateTimeOffset Created, DateTimeOffset? LiftedUtc)
{
    public static string ReasonName(TombstoneReason reason) => reason switch
    {
        TombstoneReason.Deactivated => "deactivated",
        TombstoneReason.Removed => "removed",
        TombstoneReason.Revoked => "revoked",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    public static TombstoneReason? ReasonFrom(string? name) => name switch
    {
        "deactivated" => TombstoneReason.Deactivated,
        "removed" => TombstoneReason.Removed,
        "revoked" => TombstoneReason.Revoked,
        _ => null,
    };

    /// <summary>The entry's text: fmt, activationId, licenseNumber, reason, created, liftedUtc.</summary>
    public string ToText() => new JObject
    {
        ["fmt"] = LicenseFormats.Tombstones1,
        ["activationId"] = ActivationId,
        ["licenseNumber"] = LicenseNumber,
        ["reason"] = ReasonName(Reason),
        ["created"] = LicenseState.TimeText(Created),
        ["liftedUtc"] = LiftedUtc is { } lifted ? LicenseState.TimeText(lifted) : JValue.CreateNull(),
    }.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";

    /// <summary>The entry in a tombstone file's text; null when the text is damaged (not a FilmSense-Tombstones-1 object
    /// with an activation id, a known reason and a created time) or was written by a newer version.</summary>
    public static TombstoneEntry? TryParse(string? text) => TryParse(text, out _);

    /// <summary>The entry in a tombstone file's text, as <see cref="TryParse(string?)"/>; <paramref name="newer"/> is set
    /// when the text is a JSON object whose fmt names a later version ("FilmSense-Tombstones-2" and up): a newer version of
    /// Film Sense wrote it, so it is skipped and kept, never treated as damaged. Never throws.</summary>
    public static TombstoneEntry? TryParse(string? text, out bool newer)
    {
        newer = false;
        try
        {
            if (text is null || StrictJson.TryParseObject(text) is not { } o) return null;
            string? fmt = Str(o["fmt"]);
            if (fmt != LicenseFormats.Tombstones1)
            {
                newer = LicenseState.IsNewerFormat(fmt, LicenseFormats.Tombstones1);
                return null;
            }
            if (Str(o["activationId"]) is not { Length: > 0 } id || ReasonFrom(Str(o["reason"])) is not { } reason ||
                !LicenseTerms.TryParseTime(Str(o["created"]), out var created))
                return null;
            DateTimeOffset? lifted = LicenseTerms.TryParseTime(Str(o["liftedUtc"]), out var l) ? l : null;
            return new TombstoneEntry(id, Str(o["licenseNumber"]) ?? "", reason, created, lifted);
        }
        catch (Exception)
        {
            newer = false;
            return null;   // whatever in a file's content trips the reader, the file is damaged, never fatal
        }
    }

    private static string? Str(JToken? t) => t is JValue { Type: JTokenType.String, Value: string s } ? s : null;
}

/// <summary>A copy of the tombstones kept outside the state folder (spec §8.6: the registry on Windows). Every member is
/// best effort and never throws.</summary>
internal interface ITombstoneMirror
{
    /// <summary>The entries it holds.</summary>
    IReadOnlyList<TombstoneEntry> Read();
    /// <summary>Whether this process may change it (an MSIX app only reads the real HKCU).</summary>
    bool CanWrite { get; }
    void Write(TombstoneEntry entry);
    void Delete(string activationId);
}

/// <summary>
/// The registry copies of the tombstones (spec §8.6): HKCU\Software\FilmSense\Licensing\Tombstones, written by unpackaged
/// processes, and HKLM\SOFTWARE\FilmSense\Licensing\Tombstones, written by elevated ones; one REG_SZ value per activation
/// id, holding the entry's text. Every process reads both through the merged view. Only the license store opened on its
/// default folders uses them, so a test or a FILMSENSE_HOME store never touches the real registry.
/// </summary>
internal sealed class RegistryTombstoneMirror : ITombstoneMirror
{
    private const string KeyPath = @"Software\FilmSense\Licensing\Tombstones";
    private readonly bool _machine;

    /// <param name="machine">HKLM when true, else HKCU.</param>
    /// <param name="canWrite">Whether this process may write there.</param>
    public RegistryTombstoneMirror(bool machine, bool canWrite)
    {
        _machine = machine;
        CanWrite = canWrite && OperatingSystem.IsWindows();
    }

    public bool CanWrite { get; }

    public IReadOnlyList<TombstoneEntry> Read()
    {
        var list = new List<TombstoneEntry>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            using var key = Hive().OpenSubKey(KeyPath);
            if (key == null) return list;
            foreach (string name in key.GetValueNames())
                if (TombstoneEntry.TryParse(key.GetValue(name) as string) is { } entry && entry.ActivationId == name) list.Add(entry);
        }
        catch (Exception) { /* no copies readable */ }
        return list;
    }

    public void Write(TombstoneEntry entry)
    {
        if (!CanWrite || !OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Hive().CreateSubKey(KeyPath);
            key.SetValue(entry.ActivationId, entry.ToText(), Microsoft.Win32.RegistryValueKind.String);
        }
        catch (Exception) { /* the file is the record; the copy is best effort */ }
    }

    public void Delete(string activationId)
    {
        if (!CanWrite || !OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Hive().OpenSubKey(KeyPath, writable: true);
            key?.DeleteValue(activationId, throwOnMissingValue: false);
        }
        catch (Exception) { /* a copy older than the lift is ignored anyway */ }
    }

    private Microsoft.Win32.RegistryKey Hive()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return _machine ? Microsoft.Win32.Registry.LocalMachine : Microsoft.Win32.Registry.CurrentUser;
    }
}

/// <summary>
/// The tombstone files (licensing spec §8.5–§8.6): one file per entry, &lt;state&gt;/tombstones/&lt;activationId&gt;.json,
/// shared by every computer that uses the home, so concurrent writers never lose one. Written before any delete, never
/// pruned (an entry is about 200 bytes, a 9999-12-31 file's included), and lifted by setting liftedUtc rather than by
/// deleting the file.
/// </summary>
internal static class Tombstones
{
    /// <summary>The folder name under a state folder.</summary>
    public const string FolderName = "tombstones";

    /// <summary>The longest tombstone file read (they are about 200 bytes).</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>The file name of an activation's entry: the activation id itself when it is lowercase letters, digits,
    /// "-" and "_" (the server's ids are), else "~" + its SHA-256, so the name is safe and distinct on any file system.
    /// Loaders read the id from inside the file, never from its name.</summary>
    public static string FileName(string activationId) => SafeName(activationId) + ".json";

    /// <summary>An activation id as a file name without its extension (the tombstone's, and the outbox's .fsdeact).</summary>
    public static string SafeName(string activationId) =>
        activationId.Length is >= 1 and <= 64 && activationId.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-_") < 0
            ? activationId
            : "~" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(activationId)));

    /// <summary>
    /// The entries in a tombstone folder (none when it is missing). A file that can't be read or is damaged is skipped
    /// and noted in <paramref name="problems"/>; with <paramref name="renameDamaged"/> (writers, under the lock) a damaged
    /// file is also renamed "&lt;name&gt;.corrupt-&lt;n&gt;". A file a newer version wrote (its fmt names a later format) is
    /// skipped, noted and kept as it is. Never throws.
    /// </summary>
    public static List<TombstoneEntry> ReadFolder(string? dir, bool renameDamaged, List<string> problems)
    {
        var list = new List<TombstoneEntry>();
        if (dir is null) return list;
        string[] files;
        try
        {
            if (!Directory.Exists(dir)) return list;
            files = Directory.GetFiles(dir, "*.json");
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex))
        {
            problems.Add($"Couldn't read the tombstones in {dir}: {AtomicFile.Reason(ex)}.");
            return list;
        }
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string path in files)
        {
            if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
            // a file too large to be a tombstone reads as null, and is damaged like one that doesn't parse
            byte[]? bytes = AtomicFile.ReadCapped(path, MaxFileBytes, out string? error, out _);
            if (error != null)
            {
                problems.Add(error);
                continue;
            }
            bool newer = false;
            if ((bytes is null ? null : TombstoneEntry.TryParse(Utf8OrNull(bytes), out newer)) is { } entry)
            {
                list.Add(entry);
                continue;
            }
            if (newer)
            {
                problems.Add($"The tombstone {path} was written by a newer version of Film Sense and is skipped.");
                continue;
            }
            if (renameDamaged && RenameDamaged(path) is { } kept)
                problems.Add($"The tombstone {path} was damaged; it was kept as {Path.GetFileName(kept)}.");
            else
                problems.Add($"The tombstone {path} is damaged and is skipped.");
        }
        return list;
    }

    /// <summary>The entry of <paramref name="activationId"/> in a folder; null when there is none or it is damaged.</summary>
    public static TombstoneEntry? ReadOne(string dir, string activationId)
    {
        byte[]? bytes = AtomicFile.ReadCapped(Path.Combine(dir, FileName(activationId)), MaxFileBytes, out _, out _);
        return bytes is null ? null : TombstoneEntry.TryParse(Utf8OrNull(bytes)) is { } e && e.ActivationId == activationId ? e : null;
    }

    /// <summary>Writes an entry through a temp file (write, flush, move); throws a file error when it can't.</summary>
    public static void Write(string dir, TombstoneEntry entry, FaultInjector? faults, UnixFileMode? unixMode = null)
    {
        faults?.Hit("tombstone");
        AtomicFile.Write(Path.Combine(dir, FileName(entry.ActivationId)), Encoding.UTF8.GetBytes(entry.ToText()), faults, unixMode);
    }

    /// <summary>
    /// The merged view (spec §8.6): activation id → the reason that refuses it. For each activation, a lift recorded in a
    /// file (the latest liftedUtc of its file entries) cancels every entry, file or registry copy, written at or before
    /// it; of the entries left that aren't lifted themselves, the newest gives the reason. Writers stamp the times in the
    /// order of events (see <see cref="TombstoneEntry"/>), so which entries a lift cancels doesn't depend on whose clock was
    /// ahead.
    /// </summary>
    public static Dictionary<string, TombstoneReason> Merge(IEnumerable<TombstoneEntry> files, IEnumerable<TombstoneEntry> copies)
    {
        var fileList = files.ToList();
        var result = new Dictionary<string, TombstoneReason>(StringComparer.Ordinal);
        foreach (var group in fileList.Select(e => (Entry: e, File: true)).Concat(copies.Select(e => (Entry: e, File: false)))
                                      .GroupBy(x => x.Entry.ActivationId, StringComparer.Ordinal))
        {
            DateTimeOffset? liftedAt = group.Where(x => x.File && x.Entry.LiftedUtc != null).Select(x => x.Entry.LiftedUtc).Max();
            var standing = group.Select(x => x.Entry)
                                .Where(e => e.LiftedUtc == null && (liftedAt == null || e.Created > liftedAt))
                                .OrderByDescending(e => e.Created)
                                .FirstOrDefault();
            if (standing != null) result[group.Key] = standing.Reason;
        }
        return result;
    }

    /// <summary>Renames a damaged file to the first free "&lt;path&gt;.corrupt-&lt;n&gt;"; returns the new path, or null when it
    /// can't be renamed.</summary>
    internal static string? RenameDamaged(string path)
    {
        for (int n = 1; n < 1000; n++)
        {
            string target = $"{path}.corrupt-{n}";
            if (File.Exists(target)) continue;
            try
            {
                File.Move(path, target);
                return target;
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex))
            {
                if (!File.Exists(path)) return null;   // another writer renamed it first
                if (!File.Exists(target)) return null; // can't rename at all
            }
        }
        return null;
    }

    internal static string? Utf8OrNull(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }
}
