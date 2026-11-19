using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>Where a license file was found (licensing spec §8.5).</summary>
internal enum LicenseLocation
{
    /// <summary>This user's license folder.</summary>
    User,
    /// <summary>The folder for all users of this computer: files an administrator imported "For all users".</summary>
    MachineWide,
    /// <summary>The FILMSENSE_LICENSE environment variable: a path, or the license text itself.</summary>
    Environment,
    /// <summary>A place the v1 SDK read: both license.fslic paths, the program folder, the native library's folder.</summary>
    Legacy,
}

/// <summary>A license file the store found, with what §8.3 steps 1–2 made of it (cached by path, size and last-write
/// time; validity, steps 3–6, is decided again on every call).</summary>
internal sealed class LicenseCandidate
{
    /// <summary>The file's path; "FILMSENSE_LICENSE" for license text given in that variable.</summary>
    public required string Path { get; init; }
    public required LicenseLocation Location { get; init; }
    /// <summary>The terms, when the file verified (steps 1–2).</summary>
    public LicenseTerms? Terms { get; init; }
    /// <summary>Why steps 1–2 refused it (damaged, not a license, unknown key, signature); null when it verified.</summary>
    public LicenseException? Failure { get; init; }
    /// <summary>"Couldn't read &lt;path&gt;: &lt;reason&gt;." when the file couldn't be read at all (it is then also damaged).</summary>
    public string? ReadError { get; init; }
    internal long Size { get; init; }
    internal DateTime LastWriteUtc { get; init; }

    /// <summary>When the server signed it (v2), or the start of its issued day (v1): orders files, the newest first.</summary>
    public DateTimeOffset IssuedOrder => Terms?.IssuedAt ?? (Terms is { } t ? new DateTimeOffset(t.Issued.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.MinValue);
}

/// <summary>This computer's ids as the store resolved them (licensing spec §8.4). <see cref="Source"/> is "os" (m1 read
/// from the operating system), "saved" (the operating system's read failed; m1 saved on this computer before),
/// "fallback" (only the host-name id, which validates v1 files only) or "none".</summary>
internal sealed record MachineSnapshot(string? M1, string Source, string? H1, string? Host, string? LegacyId, bool IsMacOS);

/// <summary>A CheckIn-1 answer that passed the acceptance rules 1–3 of licensing spec §3.6: it verifies with a key
/// allowed for CheckIn-1 and has the 5 members with the right types and a known status, it echoes the nonce of the
/// request this process is waiting for, and it names that request's activation. Rule 4 (a serverTime later than the last
/// one applied) needs the state: <see cref="LicenseStore.ApplyAnswer"/> checks it under the writer lock.</summary>
internal sealed record CheckInAnswer(string ActivationId, string Nonce, DateTimeOffset ServerTime, string Status)
{
    /// <summary>Why a signed answer to this very request is ignored when its status comes from a newer server (spec §3.6:
    /// "anything else … ignored"). The client counts it as contact with the server that changes nothing.</summary>
    public const string UnknownStatus = "The check-in response has a status this version doesn't know.";

    /// <summary>The verified answer in a CheckIn-1 envelope's text; null when the client must ignore it, with
    /// <paramref name="why"/> saying why (for logs only: an ignored answer is never shown). The nonce and the activation
    /// are checked before the status, so <see cref="UnknownStatus"/> is given only for an answer to this request.</summary>
    public static CheckInAnswer? TryVerify(string? text, string? expectedNonce, string? expectedActivationId, out string why)
    {
        try
        {
            if (text == null) throw LicenseException.Damaged();
            var p = SignedDocument.Verify(text, LicenseFormats.CheckInResponses).Payload;
            if (p["activationId"] is not JValue { Type: JTokenType.String, Value: string activationId } ||
                p["nonce"] is not JValue { Type: JTokenType.String, Value: string nonce } ||
                !LicenseTerms.TryParseTime(p["serverTime"] is JValue { Type: JTokenType.String, Value: string t } ? t : null, out var serverTime) ||
                p["status"] is not JValue { Type: JTokenType.String, Value: string status })
            {
                why = "The check-in response is not complete.";
                return null;
            }
            if (expectedNonce == null || nonce != expectedNonce)
            {
                why = "The check-in response does not echo this request's nonce.";
                return null;
            }
            if (expectedActivationId == null || activationId != expectedActivationId)
            {
                why = "The check-in response is for another activation.";
                return null;
            }
            if (!CheckInStatus.IsKnown(status))
            {
                why = UnknownStatus;
                return null;
            }
            why = "";
            return new CheckInAnswer(activationId, nonce, serverTime, status);
        }
        catch (LicenseException ex)
        {
            why = ex.Message;
            return null;
        }
    }
}

/// <summary>What the store reads and how it decides (licensing spec §8.5). Everything can be set, so the selftest runs
/// the product's code on a temporary root; product code uses <see cref="ForThisComputer"/>.</summary>
internal sealed record LicenseStoreOptions
{
    /// <summary>The user root as configured, for the read-only message ("No user folder for licenses here (…)").</summary>
    public string? UserRoot { get; init; }
    public string? UserLicensesDir { get; init; }
    /// <summary>The user state folder: per-computer state/{m1}/ folders and the shared tombstones/ folder.</summary>
    public string? UserStateDir { get; init; }
    public string? MachineLicensesDir { get; init; }
    /// <summary>The machine-wide state folder: machine-wide tombstones (and, from step 11, deactivation keys).</summary>
    public string? MachineStateDir { get; init; }
    /// <summary>The legacy license.fslic paths still read, in order (missing ones are skipped).</summary>
    public IReadOnlyList<string> LegacyFiles { get; init; } = [];
    /// <summary>The FILMSENSE_LICENSE value: a path, or license text when it starts with "{".</summary>
    public string? EnvironmentLicense { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Func<string?> ReadOsMachineId { get; init; } = () => MachineIdentity.OperatingSystemId;
    public Func<string?> ReadHardwareId { get; init; } = () => HardwareIdentity.Current;
    public Func<string?> ReadHostName { get; init; } = () => System.Environment.MachineName;
    public Func<string?> ReadLegacyId { get; init; } = () => MachineIdentity.LegacyId;
    public bool IsMacOS { get; init; } = OperatingSystem.IsMacOS();
    /// <summary>Whether this process may write for all users (an elevated process, or root).</summary>
    public Func<bool> IsElevated { get; init; } = () => System.Environment.IsPrivilegedProcess;
    /// <summary>Whether an existing folder is one only an administrator could have made (spec §8.5 "Machine-wide
    /// writes"): owned by Administrators or SYSTEM (macOS and Linux: not writable by group or others). A test stands in a
    /// machine-wide folder with it; product code keeps this check.</summary>
    public Func<string, bool> IsAdministratorsFolder { get; init; } = LicenseStore.OwnedByAdministrators;
    /// <summary>Makes a missing machine-wide folder (spec §8.5 "Machine-wide writes": a protected ACL with owner
    /// Administrators; macOS and Linux 0755). A test stands in for it, as for <see cref="IsAdministratorsFolder"/> (an
    /// unelevated test can't give a folder to Administrators); product code keeps this.</summary>
    public Action<string> MakeMachineFolder { get; init; } = LicenseStore.CreateMachineFolder;
    /// <summary>The HKCU copies of the tombstones (only the store on its default folders has them).</summary>
    public ITombstoneMirror? UserMirror { get; init; }
    /// <summary>The HKLM copies of the tombstones.</summary>
    public ITombstoneMirror? MachineMirror { get; init; }
    /// <summary>Faults a test injects; null in product code.</summary>
    public FaultInjector? Faults { get; init; }

    /// <summary>A store whose user files live under <paramref name="root"/> (licenses/ and state/), as FILMSENSE_HOME
    /// makes it; no machine-wide or legacy files, no registry copies.</summary>
    public static LicenseStoreOptions ForRoot(string root) => new()
    {
        UserRoot = root,
        UserLicensesDir = Combine(root, "licenses"),
        UserStateDir = Combine(root, "state"),
    };

    /// <summary>
    /// This computer's store (spec §8.5): FILMSENSE_HOME when set (licenses/ and state/ under it), else
    /// %USERPROFILE%\.filmsense (Windows), ~/Library/Application Support/FilmSense (macOS), or $XDG_DATA_HOME/FilmSense
    /// and $XDG_STATE_HOME/FilmSense (Linux); the machine-wide folders; the legacy places; FILMSENSE_LICENSE; and, on
    /// Windows with the default folders only, the registry copies of the tombstones (HKCU written by unpackaged processes,
    /// HKLM by elevated ones).
    /// </summary>
    public static LicenseStoreOptions ForThisComputer()
    {
        string? home = System.Environment.GetEnvironmentVariable("FILMSENSE_HOME");
        bool custom = !string.IsNullOrEmpty(home);
        string profile = Folder(System.Environment.SpecialFolder.UserProfile);
        string? root, licenses, state;
        if (custom)
        {
            root = home;
            licenses = Combine(home!, "licenses");
            state = Combine(home!, "state");
        }
        else if (OperatingSystem.IsWindows())
        {
            root = profile.Length == 0 ? "" : Path.Combine(profile, ".filmsense");
            licenses = Combine(root, "licenses");
            state = Combine(root, "state");
        }
        else if (OperatingSystem.IsMacOS())
        {
            root = profile.Length == 0 ? "" : Path.Combine(profile, "Library", "Application Support", "FilmSense");
            licenses = Combine(root, "licenses");
            state = Combine(root, "state");
        }
        else
        {
            string data = Xdg("XDG_DATA_HOME", profile, ".local", "share"), stateHome = Xdg("XDG_STATE_HOME", profile, ".local", "state");
            root = data.Length == 0 ? "" : Path.Combine(data, "FilmSense");
            licenses = Combine(root, "licenses");
            state = stateHome.Length == 0 ? "" : Path.Combine(stateHome, "FilmSense");
        }

        string? machineLicenses, machineState;
        if (OperatingSystem.IsWindows())
        {
            string programData = Folder(System.Environment.SpecialFolder.CommonApplicationData);
            machineLicenses = programData.Length == 0 ? null : Path.Combine(programData, "FilmSense", "licenses");
            machineState = programData.Length == 0 ? null : Path.Combine(programData, "FilmSense", "state");
        }
        else if (OperatingSystem.IsMacOS())
        {
            machineLicenses = "/Library/Application Support/FilmSense/licenses";
            machineState = "/Library/Application Support/FilmSense/state";
        }
        else
        {
            machineLicenses = "/etc/filmsense/licenses";
            machineState = "/var/lib/filmsense";
        }

        // the v1 SDK's places (FilmSense.Sdk License.SearchLocations), then the native library's folder
        const string file = "license.fslic";
        var legacy = new List<string>();
        if (OperatingSystem.IsMacOS())
        {
            if (profile.Length > 0) legacy.Add(Path.Combine(profile, "Library", "Application Support", "FilmSense", file));
            legacy.Add(Path.Combine("/Library", "Application Support", "FilmSense", file));
        }
        else
        {
            foreach (var folder in new[] { System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolder.CommonApplicationData })
                if (Folder(folder) is { Length: > 0 } f) legacy.Add(Path.Combine(f, "FilmSense", file));
            if (OperatingSystem.IsLinux()) legacy.Add("/usr/share/FilmSense/" + file);
        }
        legacy.Add(Path.Combine(AppContext.BaseDirectory, file));
        legacy.Add(Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, file));

        ITombstoneMirror? userMirror = null, machineMirror = null;
        if (OperatingSystem.IsWindows() && !custom)
        {
            bool unpackaged = !IsPackaged();
            userMirror = new RegistryTombstoneMirror(machine: false, canWrite: unpackaged);
            machineMirror = new RegistryTombstoneMirror(machine: true, canWrite: unpackaged && System.Environment.IsPrivilegedProcess);
        }

        return new LicenseStoreOptions
        {
            UserRoot = root,
            UserLicensesDir = licenses,
            UserStateDir = state,
            MachineLicensesDir = machineLicenses,
            MachineStateDir = machineState,
            LegacyFiles = legacy.Distinct(LicenseStore.PathComparer).ToList(),
            EnvironmentLicense = System.Environment.GetEnvironmentVariable("FILMSENSE_LICENSE"),
            UserMirror = userMirror,
            MachineMirror = machineMirror,
        };
    }

    private static string Combine(string? root, string name) => string.IsNullOrEmpty(root) ? name : Path.Combine(root, name);

    private static string Folder(System.Environment.SpecialFolder folder)
    {
        try { return System.Environment.GetFolderPath(folder); }
        catch (Exception) { return ""; }
    }

    private static string Xdg(string variable, string profile, params string[] fallback) =>
        System.Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value
        : profile.Length == 0 ? "" : Path.Combine([profile, .. fallback]);

    // an MSIX app can't change the real HKCU (spec §8.6), so only unpackaged processes write the registry copies
    private static bool IsPackaged()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            int length = 0;
            return GetCurrentPackageFullName(ref length, null) != 15700;   // APPMODEL_ERROR_NO_PACKAGE
        }
        catch (Exception) { return false; }   // older Windows: no packages
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);
}

/// <summary>A received license file to install, and what installing it also does (licensing spec §8.5, §8.9).</summary>
internal sealed record InstallOptions
{
    /// <summary>For all users of this computer (needs elevation; spec §8.5 "Machine-wide writes").</summary>
    public bool MachineWide { get; init; }
    /// <summary>Lift the file's tombstone: only for an Activate-1 answer, or an imported file that answers a pending
    /// request (spec §8.6). The activation's notice, mark and lastAnswerServerTime are cleared with it.</summary>
    public bool LiftTombstone { get; init; }
    /// <summary>The deactivation key of the file's activation, kept under its activation id.</summary>
    public byte[]? DeactivationKey { get; init; }
    /// <summary>The computer name sent at activation or carried by the request file.</summary>
    public string? Label { get; init; }
    /// <summary>Set when Activate-1 answered reused: true.</summary>
    public bool? Shared { get; init; }
    /// <summary>An activation this computer retired with the request (spec §8.9): tombstoned (deactivated) and its files
    /// deleted, under the same lock, before the new file is moved into place.</summary>
    public (string ActivationId, string LicenseNumber)? Retire { get; init; }
    /// <summary>Further state changes to make in the same locked write (the request-file bookkeeping of step 11).</summary>
    public Action<LicenseState>? AlsoUpdateState { get; init; }
}

/// <summary>The outcome of a store write that never throws for file problems.</summary>
internal record StoreResult(bool Ok, string? Message)
{
    public static readonly StoreResult Success = new(true, null);
    public static StoreResult Fail(string message) => new(false, message);
}

/// <summary>A deactivation <see cref="LicenseStore.DeactivateLocally"/> saved for sending but couldn't finish here or take
/// back (its tombstone couldn't be written, and neither could the saved deactivation be removed): it stays queued, is
/// finished at the next start (<see cref="LicenseStore.FinishOutbox"/>) or right before it is sent
/// (<see cref="LicenseStore.ReadyToSend"/>), and is never sent while this computer still holds the license.
/// <see cref="StoreResult.Message"/> is the outbox document's path, as for a finished deactivation; <see cref="Problem"/>
/// says what failed.</summary>
internal sealed record UnfinishedDeactivation(string OutboxPath, string Problem) : StoreResult(true, OutboxPath);

/// <summary>The outcome of <see cref="LicenseStore.ReadyToSend"/>: the pending deactivation to send, as the state holds it
/// now (null when there is none any more), or why it can't be sent yet (not Ok).</summary>
internal sealed record SendReady(bool Ok, string? Message, PendingDeactivation? Entry) : StoreResult(Ok, Message);

/// <summary>The outcome of <see cref="LicenseStore.Install"/>. <see cref="Installed"/> is false both for a refusal (a
/// file that isn't valid, or bound to another computer; <see cref="Refusal"/>) and when a newer file of the activation is
/// already installed (Ok, with a message). <see cref="Validity"/> is the file's §8.3 refusal after installing, if any
/// (a tombstone that wasn't lifted, a mark, a passed date).</summary>
internal sealed record InstallResult(bool Ok, string? Message, bool Installed, string? Path, LicenseException? Refusal, LicenseException? Validity)
    : StoreResult(Ok, Message)
{
    public static InstallResult Refused(LicenseException refusal) => new(false, refusal.Message, false, null, refusal, null);
    public static new InstallResult Fail(string message) => new(false, message, false, null, null, null);
}

/// <summary>What an applied answer did (licensing spec §3.6a).</summary>
internal enum AnswerEffect
{
    /// <summary>Nothing besides the bookkeeping (an active answer with no notice and no mark).</summary>
    None,
    NoticeStarted,
    /// <summary>A stop answer before the notice's 72 h: the status is replaced, its time kept.</summary>
    NoticeUpdated,
    /// <summary>A stop answer with a marked file's own status: the file is already stopped.</summary>
    AlreadyStopped,
    /// <summary>A suspended or expired stop applied: the file is kept, marked.</summary>
    Marked,
    /// <summary>A removed or revoked stop applied: tombstoned, the file deleted, lastStop recorded.</summary>
    Tombstoned,
    /// <summary>An active answer that cancelled a notice or cleared a mark.</summary>
    Cleared,
}

/// <summary>The outcome of <see cref="LicenseStore.ApplyAnswer"/>: applied (with its effect and whether a renewal was
/// installed), ignored (with why; nothing changed), or failed (a file problem; nothing applied).</summary>
internal sealed record AnswerResult(bool Ok, string? Message, bool Applied, AnswerEffect Effect, bool RenewalInstalled, string? RenewalNote)
    : StoreResult(Ok, Message)
{
    public static AnswerResult Ignore(string why) => new(true, why, false, AnswerEffect.None, false, null);
    public static new AnswerResult Fail(string message) => new(false, message, false, AnswerEffect.None, false, null);
}

/// <summary>Whether this process may write a folder for all users of this computer, and why not.</summary>
internal enum MachineFolderStatus { Ok, NotElevated, ReparsePoint, Owner, Error }

/// <summary>Everything a status needs, read at once (licensing spec §8.7): the ids, the license files (parsed, from the
/// cache), this computer's state and the merged tombstones. Validity is decided again from it at every call, against the
/// clock in <see cref="Context"/>, which is live.</summary>
internal sealed record StoreSnapshot(
    MachineSnapshot Machine,
    IReadOnlyList<LicenseCandidate> Candidates,
    LicenseState State,
    IReadOnlyDictionary<string, TombstoneReason> Tombstones,
    LicenseContext Context,
    IReadOnlyList<string> Problems);

/// <summary>
/// The license files and the local licensing state of this user on this computer (licensing spec §8.5–§8.6a).
/// <list type="bullet">
/// <item>Folders: this user's licenses/ and state/ (FILMSENSE_HOME, or the default user folder), the machine-wide
/// folders, and the legacy places, which are only read. A user root that isn't absolute, can't be created or can't be
/// written makes the store read-only (<see cref="UserRootProblem"/>); machine-wide and legacy files still load.</item>
/// <item>Reading never takes the lock and never throws: an unreadable or damaged file is reported with its path. Parsed
/// files are cached by path, size and last-write time; the folders are looked at again at most every 2 s, and at once
/// after this store's own writes.</item>
/// <item>Writing takes the writer lock of this computer (state/{m1}/.lock), re-reads every file it changes, writes
/// through temp files (<see cref="AtomicFile"/>) and releases the lock; file problems come back as messages, never as
/// exceptions. A damaged state file is renamed "*.corrupt-&lt;n&gt;"; a damaged one, or a missing one with a .bak, is
/// continued from its .bak copy (or a newer temp an interrupted swap left), which is put back as the state file at once,
/// else from an empty state. A damaged tombstone file is renamed the same way. A state or tombstone file a newer version
/// wrote is left as it is: such a state makes this process write nothing.</item>
/// <item>Shared and roaming homes (R4): this computer touches only files bound to it, keeps its state in state/{m1}/,
/// and shares the tombstones (one file per entry).</item>
/// <item>Notices (§3.6a, §8.6a): <see cref="ApplyAnswer"/> applies a verified check-in answer: a stop answer starts a
/// notice; a stop answer 72 h or more after the notice began applies the stop (a mark for suspended and expired, a
/// tombstone and a deleted file for removed and revoked); an active answer cancels the notice and clears the mark.</item>
/// </list>
/// </summary>
internal sealed class LicenseStore
{
    /// <summary>The state file of a computer, in state/{m1}/.</summary>
    public const string StateFileName = "state.json";
    /// <summary>The largest state file read; a larger one is damaged.</summary>
    public const int MaxStateFileBytes = 4 * 1024 * 1024;
    /// <summary>License files are read up to 64 KiB (spec §8.5).</summary>
    public const int MaxLicenseFileBytes = SignedDocument.MaxTextLength;
    /// <summary>How often the folders are looked at again (spec §8.7).</summary>
    public static readonly TimeSpan LookAgainAfter = TimeSpan.FromSeconds(2);
    /// <summary>A clock skew counts for the clock-ahead text when measured within this long (spec §8.3 step 5).</summary>
    public static readonly TimeSpan ClockSkewFresh = TimeSpan.FromHours(24);
    /// <summary>The clock-ahead text needs the clock more than this far ahead.</summary>
    public static readonly TimeSpan ClockAheadBy = TimeSpan.FromHours(1);
    /// <summary>lastLicensedUtc is written at most this often (spec §8.12c).</summary>
    public static readonly TimeSpan LicensedStartEvery = TimeSpan.FromHours(1);

    /// <summary>File names compare as the file system does: ignoring case on Windows and macOS.</summary>
    internal static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SharedFile = OwnerOnlyFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode SharedFolder = OwnerOnlyFolder | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    private readonly LicenseStoreOptions _o;
    private readonly Lazy<string?> _userRootProblem;
    private readonly object _gate = new();        // the caches
    private readonly object _writeGate = new();   // this process's writers, one at a time (the file lock does the rest)
    private readonly Dictionary<string, LicenseCandidate> _parsed = new(StringComparer.Ordinal);
    private readonly List<string> _log = [];      // damaged files writers found and renamed
    private const int MaxLog = 50;
    private StoreSnapshot? _snapshot;
    private long _snapshotAt;

    public LicenseStore(LicenseStoreOptions options)
    {
        _o = options ?? throw new ArgumentNullException(nameof(options));
        _userRootProblem = new Lazy<string?>(FindUserRootProblem, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>This computer's store (<see cref="LicenseStoreOptions.ForThisComputer"/>).</summary>
    public static LicenseStore ForThisComputer() => new(LicenseStoreOptions.ForThisComputer());

    public LicenseStoreOptions Options => _o;

    /// <summary>Raised after this store changed a file: an install, a removal, an applied answer, a tombstone, a lift or
    /// a state change.</summary>
    public event EventHandler? Changed;

    /// <summary>Why this user's folders can't be written ("No user folder for licenses here (&lt;path&gt;); use a
    /// machine-wide license file or set FILMSENSE_HOME."); null when they can. Checked once per store.</summary>
    public string? UserRootProblem => _userRootProblem.Value;

    /// <summary>This user's license folder; null when the configured one isn't an absolute path (then nothing is read
    /// from it or written to it, rather than a folder relative to wherever the program runs).</summary>
    public string? UserLicensesDir => Absolute(_o.UserLicensesDir);

    /// <summary>This user's state folder; null when the configured one isn't an absolute path.</summary>
    public string? UserStateDir => Absolute(_o.UserStateDir);

    private static string? Absolute(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? path : null;

    /// <summary>The state folder of a computer.</summary>
    public string? StateFolder(string m1) => UserStateDir is { } dir ? Path.Combine(dir, m1) : null;

    /// <summary>The state file of a computer.</summary>
    public string? StatePath(string m1) => StateFolder(m1) is { } dir ? Path.Combine(dir, StateFileName) : null;

    /// <summary>This user's tombstone folder.</summary>
    public string? UserTombstoneDir => UserStateDir is { } dir ? Path.Combine(dir, Tombstones.FolderName) : null;

    /// <summary>The machine-wide tombstone folder.</summary>
    public string? MachineTombstoneDir => _o.MachineStateDir is { } dir ? Path.Combine(dir, Tombstones.FolderName) : null;

    /// <summary>The machine-wide deactivation keys of files imported for all users (spec §8.9): one file per activation,
    /// readable only by SYSTEM and Administrators (root).</summary>
    public string? MachineKeysDir => _o.MachineStateDir is { } dir ? Path.Combine(dir, "keys") : null;

    /// <summary>A computer's outbox of deactivation documents (spec §8.9): state/{m1}/outbox/.</summary>
    public string? OutboxFolder(string m1) => StateFolder(m1) is { } dir ? Path.Combine(dir, "outbox") : null;

    /// <summary>The outbox document of an activation: state/{m1}/outbox/&lt;activationId&gt;.fsdeact.</summary>
    public string? OutboxPath(string m1, string activationId) =>
        OutboxFolder(m1) is { } dir ? Path.Combine(dir, Tombstones.SafeName(activationId) + ".fsdeact") : null;

    /// <summary>The longest outbox document read (a Deactivation-1 is about 150 bytes).</summary>
    public const int MaxOutboxFileBytes = 16 * 1024;

    /// <summary>No check attempt starts within this long of another, in any process of this user (spec §8.8).</summary>
    public static readonly TimeSpan AttemptGap = TimeSpan.FromSeconds(60);

    /// <summary>Forgets what was read, so the next call reads the files again (also done after each write).</summary>
    public void Invalidate()
    {
        lock (_gate) _snapshot = null;
    }

    // ---- reading ------------------------------------------------------------------------------------------------------

    /// <summary>This computer's ids (spec §8.4): m1 from the operating system; when that read fails, the m1 saved in a
    /// state/{m1}/ folder whose host name (and h1, when both are known) match this computer; else none, and only the
    /// host-name id for v1 files.</summary>
    public MachineSnapshot Machine()
    {
        string? host = Safe(_o.ReadHostName), h1 = Safe(_o.ReadHardwareId), legacy = Safe(_o.ReadLegacyId), os = Safe(_o.ReadOsMachineId);
        if (h1 != null && !ClientDocuments.IsMachineId(h1)) h1 = null;
        if (os != null && ClientDocuments.IsMachineId(os)) return new MachineSnapshot(os, "os", h1, host, legacy, _o.IsMacOS);
        if (SavedMachineIdFor(host, h1) is { } saved) return new MachineSnapshot(saved, "saved", h1, host, legacy, _o.IsMacOS);
        return new MachineSnapshot(null, legacy != null ? "fallback" : "none", h1, host, legacy, _o.IsMacOS);
    }

    /// <summary>Everything a status needs (see <see cref="StoreSnapshot"/>), read again when 2 s have passed since the
    /// last read or after a write. Unexpected errors (bugs) propagate; file problems never do.</summary>
    public StoreSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_snapshot != null && _o.Clock.GetElapsedTime(_snapshotAt) < LookAgainAfter) return _snapshot;
            var problems = new List<string>();
            var machine = Machine();
            var candidates = LoadCandidates(problems);
            var state = machine.M1 is { } m1 ? ReadStateForReader(m1, problems) : new LicenseState();
            var tombstones = MergedTombstones(rename: false, problems);
            var context = ContextFor(machine, tombstones, state.Marks());
            foreach (string p in _log)
                if (!problems.Contains(p)) problems.Add(p);
            _snapshot = new StoreSnapshot(machine, candidates, state, tombstones, context, problems);
            _snapshotAt = _o.Clock.GetTimestamp();
            return _snapshot;
        }
    }

    /// <summary>A candidate's refusal now (§8.3 steps 3–6 against the live clock, after steps 1–2); null when it is
    /// valid. A passed date reads as the clock-ahead text while a clock skew measured at an applied answer within 24 h
    /// says this computer's clock is more than an hour ahead (spec §8.3 step 5: the store raises it, not the validator).</summary>
    public LicenseException? Check(LicenseCandidate candidate, StoreSnapshot snapshot)
    {
        if (candidate.Terms is not { } terms) return candidate.Failure ?? LicenseException.Damaged();
        var failure = LicenseValidator.Check(terms, snapshot.Context);
        return failure?.Reason == LicenseFailure.Expired && ClockIsAhead(snapshot.State) ? LicenseException.Clock() : failure;
    }

    /// <summary>Whether a file is bound to this computer (R4: its m1 listed, and its h1 compatible).</summary>
    public static bool BoundHere(LicenseTerms terms, LicenseContext context) => LicenseValidator.CheckComputer(terms, context) == null;

    /// <summary>A computer's state as it is on disk, read as a reader (no lock, nothing renamed, never throws for file
    /// problems): a damaged file gives its .bak copy, else an empty state, with the problem in
    /// <paramref name="problems"/>. Used for the check schedule and for another m1's folder (a stranded file's key).</summary>
    public LicenseState ReadState(string m1, List<string>? problems = null) =>
        ClientDocuments.IsMachineId(m1) ? ReadStateForReader(m1, problems ?? []) : new LicenseState();

    /// <summary>Whether the clock skew recorded at an applied answer within the last 24 h says this computer's clock is
    /// more than an hour ahead.</summary>
    public bool ClockIsAhead(LicenseState state)
    {
        if (state.ClockSkew is not { } skew || skew.Seconds <= (long)ClockAheadBy.TotalSeconds) return false;
        var age = Now() - skew.MeasuredUtc;
        return age >= TimeSpan.Zero && age <= ClockSkewFresh;
    }

    /// <summary>The last start that found a valid license, read as plainly as possible (spec §8.12c): used when the
    /// license check itself failed, so it shares nothing with the code that loads license files. Null when unknown.</summary>
    public DateTimeOffset? ReadLastLicensedUtcSafely()
    {
        try
        {
            string? m1 = Safe(_o.ReadOsMachineId);
            if (m1 == null || !ClientDocuments.IsMachineId(m1)) m1 = SavedMachineIdFor(Safe(_o.ReadHostName), Safe(_o.ReadHardwareId));
            if (m1 == null || StatePath(m1) is not { } path) return null;
            foreach (string file in new[] { path, path + ".bak" })
            {
                try
                {
                    if (!File.Exists(file) || ReadPlainly(file) is not { } text) continue;
                    // dates stay text (JObject.Parse alone would turn the instant into a DateTime)
                    using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(text)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
                    var o = JObject.Load(reader);
                    if (LicenseTerms.TryParseTime(o["lastLicensedUtc"] is JValue { Type: JTokenType.String, Value: string t } ? t : null, out var time))
                        return time;
                }
                catch (Exception) { /* try the backup */ }
            }
        }
        catch (Exception) { /* unknown */ }
        return null;
    }

    // a state file's text read on its own, as every reader opens files (FileShare.ReadWrite | FileShare.Delete, so a
    // writer's swap isn't held up), at most MaxStateFileBytes and strict UTF-8; null when it is longer
    private static string? ReadPlainly(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxStateFileBytes) return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    // ---- writing ------------------------------------------------------------------------------------------------------

    /// <summary>Changes this computer's state under the writer lock: <paramref name="edit"/> gets the state as it is now
    /// on disk and returns whether it changed it.</summary>
    public StoreResult UpdateState(Func<LicenseState, bool> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var result = Locked(w =>
        {
            if (!edit(w.State)) return StoreResult.Success;
            w.SaveState();
            w.Changed = true;
            return StoreResult.Success;
        }, StoreResult.Fail);
        return result;
    }

    /// <summary>
    /// Installs a received license file (licensing spec §8.5, §8.9): it must verify (§8.3 steps 1–2) and be bound to this
    /// computer (step 6). Its temp file is written first; then, under the lock: nothing more when an installed file of the
    /// same activation has a later issuedAt; else, in the order of §8.9 step 5,
    /// <list type="number">
    /// <item>the state is saved with the deactivation key under the file's activation id and, for a lift, the activation's
    /// pending deactivation, notice and mark dropped (pendingActivation and pendingRequests stay until the file is in
    /// place), before anything that can't be undone;</item>
    /// <item>the file's own tombstone is lifted when asked (its outbox document is deleted only now, after the save that
    /// dropped its entry), and the retired activation is tombstoned and its files deleted;</item>
    /// <item>the temp is moved into place;</item>
    /// <item>the state records the label and shared, clears lastStop and makes the caller's further changes.</item>
    /// </list>
    /// When only that last save fails, the file is installed and in force (its key is saved): the result says Installed,
    /// with the save's message. A file of another computer, or one that isn't a license, is refused.
    /// </summary>
    public InstallResult Install(string text, InstallOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= new InstallOptions();
        LicenseTerms terms;
        try { terms = LicenseTerms.Read(text); }
        catch (LicenseException ex) { return InstallResult.Refused(ex); }
        var machine = Machine();
        if (LicenseValidator.CheckComputer(terms, ContextFor(machine)) is { } other) return InstallResult.Refused(other);
        if (machine.M1 is null) return InstallResult.Fail(LicenseException.MachineIdUnavailable("").Message);

        string dir;
        if (options.MachineWide)
        {
            var (status, message) = CheckMachineFolder(_o.MachineLicensesDir, create: true);
            if (status != MachineFolderStatus.Ok) return InstallResult.Fail(message!);
            dir = _o.MachineLicensesDir!;
        }
        else
        {
            if (UserRootProblem is { } problem) return InstallResult.Fail(problem);
            dir = UserLicensesDir!;
        }
        string target = Path.Combine(dir, FileNameFor(terms));

        string temp;
        try { temp = AtomicFile.WriteTemp(target, Encoding.UTF8.GetBytes(text), _o.Faults, options.MachineWide ? SharedFile : null); }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return InstallResult.Fail(AtomicFile.SaveFailed(ex)); }

        bool moved = false;
        try
        {
            var result = Locked(w =>
            {
                if (terms.ActivationId is { } activationId && w.InstalledCopies(activationId).Any(c => c.Terms!.IssuedAt > terms.IssuedAt))
                    return new InstallResult(true, "A newer license file for this computer is already installed.", false, null, null, null);
                var state = w.State;
                string? lift = options.LiftTombstone ? terms.ActivationId : null;

                // 1. saved before anything that can't be undone: the deactivation key under its activation id, and the lift's
                //    own state (spec §8.9 step 5, §8.6 Lifting)
                bool keyed = false;
                if (terms.ActivationId is { } id && options.DeactivationKey is { Length: ClientDocuments.DeactivationKeyBytes } dk)
                {
                    state.DeactivationKeys[id] = Convert.ToBase64String(dk);
                    keyed = true;
                }
                if (lift != null) w.PrepareLift(lift);
                if (keyed || lift != null) w.SaveState();

                // 2. the tombstones
                if (lift != null) w.LiftTombstones(lift, terms.Id);
                if (options.Retire is { } retire)
                {
                    // the retired file is this computer's own, stranded by an ID change, so it isn't bound here any more:
                    // the one exception to "only files bound to this computer" (spec §8.5 R4 rule 1, §8.9)
                    var retired = w.AllCopies(retire.ActivationId);
                    w.Tombstone(retire.ActivationId, retire.LicenseNumber, TombstoneReason.Deactivated, retired.Any(c => c.Location == LicenseLocation.MachineWide));
                    w.DeleteFiles(retired);
                    state.Activation(retire.ActivationId).Notice = null;
                }

                // 3. the file
                if (options.MachineWide)
                {
                    var recheck = CheckMachineFolder(dir, create: false);   // checked again right before the write
                    if (recheck.Status != MachineFolderStatus.Ok) return InstallResult.Fail(recheck.Message!);
                }
                AtomicFile.MoveIntoPlace(temp, target, _o.Faults);
                moved = true;
                w.Changed = true;

                // 4. the rest, now that the file is in place
                if (terms.ActivationId is { } installedId)
                {
                    var entry = state.Activation(installedId);
                    if (options.Label != null) entry.Label = ClientDocuments.CleanLabel(options.Label);
                    if (options.Shared is { } shared) entry.Shared = shared;
                }
                state.LastStop = null;
                options.AlsoUpdateState?.Invoke(state);
                try { w.SaveState(); }
                catch (Exception ex) when (AtomicFile.IsFileError(ex))
                {
                    // the file is installed and in force, and its key was saved first: only the label, shared, lastStop and
                    // the caller's bookkeeping wait for a later write
                    return new InstallResult(true, AtomicFile.SaveFailed(ex), true, target, null, null);
                }
                return new InstallResult(true, null, true, target, null, null);
            }, InstallResult.Fail);
            if (!result.Installed) return result;
            var snapshot = Snapshot();
            var installed = new LicenseCandidate { Path = target, Location = options.MachineWide ? LicenseLocation.MachineWide : LicenseLocation.User, Terms = terms };
            return result with { Validity = Check(installed, snapshot) };
        }
        finally
        {
            if (!moved) AtomicFile.TryDelete(temp);
        }
    }

    /// <summary>`filmsense license remove`: deletes this user's installed files of a license that are bound to this
    /// computer, without telling Film Sense. No tombstone, and no seat is freed.</summary>
    public StoreResult Remove(string licenseNumber, out int removed)
    {
        int count = 0;
        var result = Locked(w =>
        {
            foreach (var c in w.Scan(UserLicensesDir, LicenseLocation.User))
                if (c.Terms is { } t && t.Id == licenseNumber && BoundHere(t, w.Context) && AtomicFile.TryDelete(c.Path)) count++;
            w.Changed = count > 0;
            return StoreResult.Success;
        }, StoreResult.Fail);
        removed = count;
        return result;
    }

    /// <summary>Writes a tombstone for an activation (spec §8.6: before any delete), then optionally deletes its files
    /// bound to this computer and records lastStop. Used when this computer deactivates (reason deactivated).</summary>
    public StoreResult WriteTombstone(string activationId, string licenseNumber, TombstoneReason reason, bool deleteFiles, bool recordLastStop)
    {
        ArgumentException.ThrowIfNullOrEmpty(activationId);
        return Locked(w =>
        {
            var copies = w.InstalledCopies(activationId);
            w.Tombstone(activationId, licenseNumber, reason, copies.Any(c => c.Location == LicenseLocation.MachineWide));
            if (deleteFiles) w.DeleteFiles(copies);
            var entry = w.State.Activation(activationId);
            entry.Notice = null;
            entry.Mark = LicenseMark.None;
            if (recordLastStop) w.State.LastStop = new LastStop(TombstoneEntry.ReasonName(reason), licenseNumber, w.Now);
            w.SaveState();
            w.Changed = true;
            return StoreResult.Success;
        }, StoreResult.Fail);
    }

    /// <summary>Lifts an activation's tombstone (spec §8.6): drops its pending deactivation entry and clears its notice,
    /// mark and lastAnswerServerTime, saved first; then sets liftedUtc instead of deleting the entry, and deletes the
    /// outbox file only after that save.</summary>
    public StoreResult LiftTombstone(string activationId, string licenseNumber)
    {
        ArgumentException.ThrowIfNullOrEmpty(activationId);
        return Locked(w =>
        {
            w.PrepareLift(activationId);
            w.SaveState();
            w.LiftTombstones(activationId, licenseNumber);
            w.Changed = true;
            return StoreResult.Success;
        }, StoreResult.Fail);
    }

    /// <summary>How far back rule 4 of spec §3.6 looks: an answer whose serverTime is not later than the last one applied
    /// for its activation, and less than this much earlier, is ignored (two answers that crossed); one earlier by this or
    /// more is applied and replaces the stored time, which came from a server clock that was wrong. Nonces are single-use
    /// and dropped at the 30 s timeout, so no old answer can come back through this.</summary>
    internal static readonly TimeSpan AnswerOrderWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Applies a verified check-in answer (licensing spec §3.6, §3.6a, §8.6a), under the writer lock:
    /// <list type="bullet">
    /// <item>ignored, changing nothing: a status this version doesn't know; an activation that is tombstoned or has no
    /// file bound to this computer; a serverTime not later than the last one applied for the activation, but less than
    /// <see cref="AnswerOrderWindow"/> earlier (rule 4: one far-future serverTime never freezes the activation);</item>
    /// <item>otherwise it records lastAnswerServerTime, the clock skew and check.lastSuccessUtc, then: active cancels a
    /// notice, clears a mark and installs an acceptable renewal; a stop answer starts a notice, or replaces its status
    /// before the notice's 72 h, or applies the stop it names at 72 h or later (a mark for suspended and expired; for
    /// removed and revoked a tombstone with that reason, written before the file is deleted, and lastStop); a stop answer
    /// with a marked file's own status starts no notice.</item>
    /// </list>
    /// </summary>
    public AnswerResult ApplyAnswer(CheckInAnswer answer, string? renewal = null, string? host = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (!CheckInStatus.IsKnown(answer.Status)) return AnswerResult.Ignore("The answer has a status this version doesn't know.");
        return Locked(w =>
        {
            if (w.Tombstoned(answer.ActivationId)) return AnswerResult.Ignore("Its activation is tombstoned on this computer.");
            var copies = w.InstalledCopies(answer.ActivationId);
            var held = copies.OrderByDescending(c => c.Terms!.IssuedAt).FirstOrDefault();
            if (held is null) return AnswerResult.Ignore("No license file of its activation is bound to this computer.");
            var state = w.State;
            var entry = state.Activation(answer.ActivationId);
            if (entry.LastAnswerServerTime is { } last && answer.ServerTime <= last && last - answer.ServerTime < AnswerOrderWindow)
                return AnswerResult.Ignore("It isn't later than the last answer applied for its activation.");

            var now = w.Now;
            entry.LastAnswerServerTime = answer.ServerTime;
            state.ClockSkew = new ClockSkew((long)Math.Round((now - answer.ServerTime).TotalSeconds), now);
            state.Check = state.Check with { LastSuccessUtc = now, Error = null, Host = host ?? state.Check.Host };

            AnswerEffect effect;
            bool renewed = false;
            string? renewalNote = null;
            if (answer.Status == CheckInStatus.Active)
            {
                effect = entry.Notice != null || entry.Mark != LicenseMark.None ? AnswerEffect.Cleared : AnswerEffect.None;
                entry.Notice = null;
                entry.Mark = LicenseMark.None;
                if (renewal != null) (renewed, renewalNote) = w.InstallRenewal(held, renewal);
            }
            else if (entry.Notice is null)
            {
                if (entry.Mark != LicenseMark.None && entry.Mark == CheckInStatus.MarkOf(answer.Status))
                    effect = AnswerEffect.AlreadyStopped;
                else
                {
                    entry.Notice = new LicenseNotice(answer.Status, now, answer.ServerTime);
                    effect = AnswerEffect.NoticeStarted;
                }
            }
            else if (entry.Notice.IsDue(now))
            {
                if (answer.Status is CheckInStatus.Suspended or CheckInStatus.Expired)
                {
                    entry.Mark = CheckInStatus.MarkOf(answer.Status);
                    effect = AnswerEffect.Marked;
                }
                else
                {
                    var reason = answer.Status == CheckInStatus.Removed ? TombstoneReason.Removed : TombstoneReason.Revoked;
                    // the tombstone first: if it can't be written, nothing is deleted and nothing is saved, so the notice
                    // stays and the next stop answer tries again
                    w.Tombstone(answer.ActivationId, held.Terms!.Id, reason, copies.Any(c => c.Location == LicenseLocation.MachineWide));
                    w.DeleteFiles(copies);
                    state.LastStop = new LastStop(answer.Status, held.Terms!.Id, now);
                    entry.Mark = LicenseMark.None;
                    effect = AnswerEffect.Tombstoned;
                }
                entry.Notice = null;
            }
            else
            {
                entry.Notice = entry.Notice with { Status = answer.Status };
                effect = AnswerEffect.NoticeUpdated;
            }
            w.SaveState();
            w.Changed = true;
            return new AnswerResult(true, null, true, effect, renewed, renewalNote);
        }, AnswerResult.Fail);
    }

    /// <summary>What every start records (spec §8.4, §8.12c), best effort: savedMachineId after a successful read of the
    /// operating system's id, and lastLicensedUtc (at most once an hour) when the start found a valid license. Takes the
    /// lock only when something changes.</summary>
    public StoreResult RecordStart(bool licensed)
    {
        var snapshot = Snapshot();
        var machine = snapshot.Machine;
        var now = Now();
        SavedMachineId? id = machine is { Source: "os", M1: { } m1, Host: { } host } ? new SavedMachineId(m1, host, machine.H1) : null;
        bool saveId = id != null && snapshot.State.SavedMachineId != id;
        bool saveLicensed = licensed && LicensedStartDue(snapshot.State.LastLicensedUtc, now);
        if (!saveId && !saveLicensed) return StoreResult.Success;
        return Locked(w =>
        {
            bool changed = false;
            if (id != null && w.State.SavedMachineId != id)
            {
                w.State.SavedMachineId = id;
                changed = true;
            }
            if (licensed && LicensedStartDue(w.State.LastLicensedUtc, w.Now))
            {
                w.State.LastLicensedUtc = w.Now;
                changed = true;
            }
            if (changed) w.SaveState();
            return StoreResult.Success;
        }, StoreResult.Fail);
    }

    private static bool LicensedStartDue(DateTimeOffset? last, DateTimeOffset now) =>
        last is not { } t || t > now || now - t >= LicensedStartEvery;

    // ---- check attempts and the outbox (licensing spec §8.8, §8.9; used by LicensingClient and RequestFiles) -----------

    /// <summary>
    /// Starts a check attempt across processes (spec §8.8): under the lock, lastAttemptUtc is written before the attempt,
    /// and <paramref name="started"/> is false (nothing written) when another attempt of this user on this computer began
    /// less than 60 s ago, unless <paramref name="force"/> ("Check in now" always runs). A stored time in the future counts
    /// as long ago. The lock is released before the caller goes to the network.
    /// </summary>
    public StoreResult BeginAttempt(bool force, out bool started)
    {
        bool begun = false;
        var result = Locked(w =>
        {
            var now = w.Now;
            if (!force && w.State.Check.LastAttemptUtc is { } last && last <= now && now - last < AttemptGap) return StoreResult.Success;
            w.State.Check = w.State.Check with { LastAttemptUtc = now };
            w.SaveState();
            begun = true;
            return StoreResult.Success;
        }, StoreResult.Fail);
        started = begun && result.Ok;
        return result;
    }

    /// <summary>Records a failed attempt (spec §8.6 check): the host that failed and the failure ("&lt;HTTP status or
    /// exception type&gt;: &lt;§8.8 text&gt;"). lastSuccessUtc stays.</summary>
    public StoreResult RecordFailure(string error, string? host) => UpdateState(s =>
    {
        s.Check = s.Check with { Error = error, Host = host ?? s.Check.Host };
        return true;
    });

    /// <summary>
    /// This computer deactivates an activation (spec §8.9 Deactivation steps 1–3), under one hold of the writer lock and
    /// never across a network call: (1) the FilmSense-Deactivation-1 document is written durably to
    /// state/{m1}/outbox/&lt;activationId&gt;.fsdeact, with its pendingDeactivations entry; (2) the tombstone (reason
    /// deactivated) and lastStop; (3) the license files of the activation are deleted. A crash between the steps leaves
    /// the outbox document first, which <see cref="FinishOutbox"/> completes at the next start. <paramref name="afterStep"/>
    /// is a test's crash point. Returns the outbox document's path in <see cref="StoreResult.Message"/> when it worked.
    /// <para>When step 1's save or step 2's tombstone fails, the deactivation is taken back in the same write (the outbox
    /// document deleted and the entry dropped), so a failure reported to the caller leaves nothing queued to send.
    /// When even that can't be done, the deactivation stays queued, and the result is an
    /// <see cref="UnfinishedDeactivation"/>: it is finished at the next start, or before it is sent
    /// (<see cref="ReadyToSend"/>), and never sent while this computer still holds the license. The same deactivation
    /// already queued in the outbox (an earlier attempt that couldn't be taken back, or a crash after its document) is
    /// kept as it is and never taken back: a failure then is unfinished too. Once the tombstone is written the
    /// deactivation stands: a save that fails after it loses only lastStop.</para>
    /// </summary>
    public StoreResult DeactivateLocally(string activationId, string licenseNumber, string document, Action<int>? afterStep = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activationId);
        return Locked(w =>
        {
            string outbox = OutboxPath(w.M1, activationId)!;
            bool queued = OutboxHolds(outbox, document);
            if (!queued) AtomicFile.Write(outbox, Utf8Strict.GetBytes(document), _o.Faults, OwnerOnlyFile);   // nothing is written when this fails
            var state = w.State;
            // the entry and its tombstone get one stamp, later than any earlier lift of the activation (spec §8.6)
            var stamp = w.NewStamp(activationId);
            var replaced = state.PendingDeactivations.Where(d => d.ActivationId == activationId).ToList();
            state.PendingDeactivations.RemoveAll(d => d.ActivationId == activationId);
            var pending = new PendingDeactivation(activationId, licenseNumber, document, 0, null, CreatedUtc: stamp);
            state.PendingDeactivations.Add(pending);
            try { w.SaveState(); }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return TakeBack(w, pending, replaced, outbox, AtomicFile.SaveFailed(ex), entrySaved: false, queued); }
            w.Changed = true;
            afterStep?.Invoke(1);

            var copies = w.InstalledCopies(activationId);
            try { w.Tombstone(activationId, licenseNumber, TombstoneReason.Deactivated, copies.Any(c => c.Location == LicenseLocation.MachineWide), stamp); }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return TakeBack(w, pending, replaced, outbox, AtomicFile.SaveFailed(ex), entrySaved: true, queued); }
            var entry = state.Activation(activationId);
            entry.Notice = null;
            entry.Mark = LicenseMark.None;
            state.LastStop = new LastStop(TombstoneEntry.ReasonName(TombstoneReason.Deactivated), licenseNumber, w.Now);
            w.TrySaveState();   // the deactivation stands from its tombstone on: a failed save here loses only lastStop
            afterStep?.Invoke(2);

            w.DeleteFiles(copies);
            afterStep?.Invoke(3);
            return new StoreResult(true, outbox);
        }, StoreResult.Fail);
    }

    // a deactivation whose step 1 can't stand (its save failed, or the tombstone after it couldn't be written), taken back
    // in the same write: the entry dropped (the state as it was before this attempt, saved), then the outbox document
    // deleted (waiting a little for a program that holds it). Fully taken back, it is the failure; otherwise it stays
    // queued and is an UnfinishedDeactivation, finished at the next start or before it is sent. One that was queued before
    // this attempt (its document already in the outbox) is never taken back: it stays queued
    private static StoreResult TakeBack(Writer w, PendingDeactivation pending, IReadOnlyList<PendingDeactivation> replaced, string outbox, string problem,
                                        bool entrySaved, bool queued)
    {
        if (queued) return new UnfinishedDeactivation(outbox, problem);
        var list = w.State.PendingDeactivations;
        list.Remove(pending);
        list.AddRange(replaced);
        void Requeue()
        {
            list.RemoveAll(d => d.ActivationId == pending.ActivationId);
            list.Add(pending);
        }
        if (entrySaved && !w.TrySaveState())
        {
            Requeue();   // the state on disk still lists it, beside its document
            return new UnfinishedDeactivation(outbox, problem);
        }
        // a swap that stopped halfway may have kept a temp that lists it: unless state.json can be saved over it, the
        // deactivation can't be taken back, and stays queued (the document stays beside that copy)
        if (!entrySaved && w.StateFileMissing && !w.TrySaveState()) return new UnfinishedDeactivation(outbox, problem);
        // twice more, best effort, so that no copy a later writer may continue from (state.json damaged or gone) lists it:
        // the .bak (step 1's state) and a temp a failed save left behind are then older than both state.json and its .bak
        if (w.TrySaveState()) w.TrySaveState();
        if (AtomicFile.TryDelete(outbox, AtomicFile.RetryFor)) return StoreResult.Fail(problem);
        // the document stays, and so does the deactivation: its entry goes back beside it when step 1 had saved one (a
        // document alone is finished at the next start, which adds its entry)
        if (entrySaved)
        {
            Requeue();
            w.TrySaveState();
        }
        return new UnfinishedDeactivation(outbox, problem);
    }

    /// <summary>What a deactivation send came to (spec §8.9 step 4).</summary>
    internal enum Settlement
    {
        /// <summary>Film Sense has it (a JSON 200, or a JSON 404 ACTIVATION_NOT_FOUND): the outbox document and its entry go.</summary>
        Done,
        /// <summary>A final refusal (a JSON 400, 401 or 403 with a §6.5 code): no more sends; the entry and the document stay.</summary>
        Final,
        /// <summary>Anything else: sent again on the backoff.</summary>
        Retry,
    }

    /// <summary>
    /// Records what a send of an activation's pending deactivation came to. Only the deactivation that was sent
    /// (<paramref name="posted"/>, its document) is settled: a newer one of the same activation (activated again and
    /// deactivated again while the send was under way) waits for its own send. Done makes sure this computer's own steps
    /// are done (the tombstone, before anything is deleted; when it can't be written, the entry and its document stay for
    /// the next send), then deletes the outbox document, then the entry, so a crash between the two leaves an entry that
    /// is sent again (and answered "not found", which counts as done). With no entry left, Done deletes only an outbox
    /// document holding what was sent.
    /// </summary>
    public StoreResult SettleDeactivation(string activationId, Settlement settlement, string? error, string? posted = null)
    {
        return Locked(w =>
        {
            var state = w.State;
            int i = state.PendingDeactivations.FindIndex(d => d.ActivationId == activationId);
            if (i >= 0 && posted != null && state.PendingDeactivations[i].Document != posted) return StoreResult.Success;
            if (settlement == Settlement.Done)
            {
                if (i >= 0 && !w.Tombstoned(activationId)) w.FinishDeactivation(activationId, state.PendingDeactivations[i].LicenseNumber);
                if (OutboxPath(w.M1, activationId) is { } outbox && (i >= 0 || posted is null || OutboxHolds(outbox, posted))) AtomicFile.TryDelete(outbox);
                if (i < 0) return StoreResult.Success;
                state.PendingDeactivations.RemoveAll(d => d.ActivationId == activationId);
            }
            else
            {
                if (i < 0) return StoreResult.Success;   // lifted or finished meanwhile
                var d = state.PendingDeactivations[i];
                state.PendingDeactivations[i] = d with
                {
                    Attempts = d.Attempts == int.MaxValue ? d.Attempts : d.Attempts + 1,
                    LastError = error,
                    Final = settlement == Settlement.Final,
                };
            }
            w.SaveState();
            w.Changed = true;
            return StoreResult.Success;
        }, StoreResult.Fail);
    }

    // whether an outbox document holds exactly this document's text
    internal static bool OutboxHolds(string outbox, string document)
    {
        byte[]? bytes = AtomicFile.ReadCapped(outbox, MaxOutboxFileBytes, out string? error, out _);
        return error is null && bytes != null && Tombstones.Utf8OrNull(bytes) == document;
    }

    /// <summary>
    /// Writes an activation's outbox document again when it went missing (spec §8.9 step 6: a deactivation file saved again
    /// gives the same document), as the first write did: under the lock and owner-only. Only while the state still lists
    /// that deactivation (<paramref name="listed"/>), else while the activation is still tombstoned here (not lifted): a
    /// deactivation settled or lifted meanwhile gets no document back. Ok, with the outbox path, when the document is there.
    /// </summary>
    public StoreResult RestoreOutbox(string activationId, string document, bool listed)
    {
        ArgumentException.ThrowIfNullOrEmpty(activationId);
        return Locked(w =>
        {
            string outbox = OutboxPath(w.M1, activationId)!;
            if (File.Exists(outbox)) return new StoreResult(true, outbox);
            bool queued = listed
                ? w.State.PendingDeactivations.Any(d => d.ActivationId == activationId && d.Document == document)
                : w.Tombstoned(activationId);
            if (!queued) return new StoreResult(false, null);
            AtomicFile.Write(outbox, Utf8Strict.GetBytes(document), _o.Faults, OwnerOnlyFile);
            return new StoreResult(true, outbox);
        }, StoreResult.Fail);
    }

    /// <summary>
    /// The deactivations saved in the outbox without their pendingDeactivations entry (spec §8.9 step 2: one whose first
    /// save failed and that couldn't be taken back, or a process stopped right after writing its document), read as a
    /// reader (no lock, never throwing for file problems): each document whose activation isn't tombstoned here and that no
    /// tombstone lift made stale, with the license number of a file of it here ("" when none is left). The next
    /// <see cref="FinishOutbox"/> finishes them, and they are sent after that.
    /// </summary>
    public IReadOnlyList<(string ActivationId, string LicenseNumber, string Path)> UnqueuedDeactivations(StoreSnapshot snapshot)
    {
        var list = new List<(string, string, string)>();
        if (snapshot.Machine.M1 is not { } m1 || OutboxFolder(m1) is not { } folder) return list;
        string[] files;
        try { files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.fsdeact") : []; }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return list; }
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            if (!Path.GetExtension(file).Equals(".fsdeact", StringComparison.OrdinalIgnoreCase)) continue;
            byte[]? bytes = AtomicFile.ReadCapped(file, MaxOutboxFileBytes, out string? error, out _);
            if (error != null || bytes is null || DeactivationDocument.TryRead(Tombstones.Utf8OrNull(bytes)) is not { } doc) continue;
            string id = doc.ActivationId;
            if (snapshot.State.PendingDeactivations.Any(d => d.ActivationId == id) || snapshot.Tombstones.ContainsKey(id)) continue;
            try
            {
                if (UserTombstoneDir is { } dir && Tombstones.ReadOne(dir, id)?.LiftedUtc is { } lifted &&
                    File.GetLastWriteTimeUtc(file) <= lifted.UtcDateTime.AddSeconds(1))
                    continue;   // a lift made it stale: the next start deletes it
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { continue; }
            string number = snapshot.Candidates.Select(c => c.Terms).FirstOrDefault(t => t is { IsV1: false } && t.ActivationId == id)?.Id ?? "";
            list.Add((id, number, file));
        }
        return list;
    }

    /// <summary>
    /// An activation's pending deactivation, made ready to send (spec §8.9 steps 4 and 8): under the lock, the entry as
    /// the state holds it now, with this computer's own steps finished first when they aren't (a deactivation that
    /// stopped after its first step: the tombstone with reason deactivated, lastStop, then its license files deleted, as
    /// at start-up). So a deactivation is never sent while this computer still holds the license. Not Ok, and nothing to
    /// send, when those steps couldn't be finished (the tombstone can't be written) or the files are busy; Entry null when
    /// the state no longer lists it (settled, or dropped by a lift, meanwhile). A final entry comes back as it is, unsent.
    /// </summary>
    public SendReady ReadyToSend(string activationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(activationId);
        return Locked(w =>
        {
            var entry = w.State.PendingDeactivations.FirstOrDefault(d => d.ActivationId == activationId);
            if (entry is null || entry.Final) return new SendReady(true, null, entry);
            if (!w.Tombstoned(activationId)) w.FinishDeactivation(activationId, entry.LicenseNumber);
            return new SendReady(true, null, entry);
        }, m => new SendReady(false, m, null));
    }

    /// <summary>
    /// At start-up, before license files load (spec §8.9 step 7): an outbox document whose activation isn't tombstoned
    /// yet is finished (its pendingDeactivations entry first, saved, when a crash came before it was; then the tombstone
    /// with reason deactivated and lastStop; then its license files deleted), and files left of a tombstoned outbox
    /// activation are deleted. A document that a later tombstone lift made stale is deleted instead, never finished. Takes
    /// the lock only when the outbox holds a document that may need it (<see cref="NothingToFinish"/>). FS Studio runs it
    /// before its start-up decision; the SDK, the CLI and the native library before their first
    /// (<see cref="LicensingProcess"/>). <paramref name="finished"/> counts the deactivations finished.
    /// </summary>
    public StoreResult FinishOutbox(out int finished)
    {
        finished = 0;
        var machine = Machine();
        if (machine.M1 is not { } m1 || OutboxFolder(m1) is not { } folder) return StoreResult.Success;
        try
        {
            if (!Directory.Exists(folder) || Directory.GetFiles(folder, "*.fsdeact") is not { Length: > 0 } documents) return StoreResult.Success;
            if (NothingToFinish(documents)) return StoreResult.Success;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return StoreResult.Fail($"Couldn't read {folder}: {AtomicFile.Reason(ex)}."); }
        int count = 0;
        var result = Locked(w =>
        {
            string[] files;
            try { files = Directory.GetFiles(folder, "*.fsdeact"); }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return StoreResult.Fail($"Couldn't read {folder}: {AtomicFile.Reason(ex)}."); }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                if (!Path.GetExtension(file).Equals(".fsdeact", StringComparison.OrdinalIgnoreCase)) continue;
                byte[]? bytes = AtomicFile.ReadCapped(file, MaxOutboxFileBytes, out string? error, out _);
                string? text = bytes is null ? null : Tombstones.Utf8OrNull(bytes);
                if (error != null || text is null || DeactivationDocument.TryRead(text) is not { } doc)
                {
                    w.Problems.Add(error ?? $"The deactivation document {file} is damaged and is skipped.");
                    continue;
                }
                var state = w.State;
                var pending = state.PendingDeactivations.FirstOrDefault(d => d.ActivationId == doc.ActivationId);
                // a document a tombstone lift couldn't delete (it was written before the lift, and the lift dropped its
                // entry), or whose entry a later lift made stale, is stale too: finishing it would deactivate the
                // activation the lift brought back
                if (pending is null && (w.StaleDropped.Contains(doc.ActivationId) ||
                                        UserTombstoneDir is { } tombstones && Tombstones.ReadOne(tombstones, doc.ActivationId)?.LiftedUtc is { } lifted &&
                                        File.GetLastWriteTimeUtc(file) <= lifted.UtcDateTime.AddSeconds(1)))
                {
                    AtomicFile.TryDelete(file);
                    continue;
                }
                if (!w.Tombstoned(doc.ActivationId))
                {
                    string number = pending?.LicenseNumber is { Length: > 0 } n ? n : w.InstalledCopies(doc.ActivationId).Select(c => c.Terms!.Id).FirstOrDefault() ?? "";
                    var stamp = w.NewStamp(doc.ActivationId);
                    if (pending is null)
                    {
                        // step 1's entry first, saved before the tombstone: a deactivation tombstoned here always has its
                        // entry to send
                        state.PendingDeactivations.Add(new PendingDeactivation(doc.ActivationId, number, text, 0, null, CreatedUtc: stamp));
                        w.SaveState();
                    }
                    w.FinishDeactivation(doc.ActivationId, number, stamp);
                    count++;
                }
                else if (w.InstalledCopies(doc.ActivationId) is { Count: > 0 } left) w.DeleteFiles(left);
            }
            if (w.StaleDropped.Count > 0) w.SaveState();
            return StoreResult.Success;
        }, StoreResult.Fail);
        finished = count;
        return result;
    }

    // whether every outbox document is settled already, read as a reader (no lock): readable, its activation tombstoned
    // here and not lifted, and no license file of it left bound to this computer, so the locked pass would find nothing to
    // do. A deactivation refused for good keeps its document for good (spec §8.9 step 4): without this, every start of the
    // SDK, the CLI and the native library would wait on the lock for it while another program holds the lock
    private bool NothingToFinish(string[] documents)
    {
        var snapshot = Snapshot();
        foreach (string file in documents)
        {
            if (!Path.GetExtension(file).Equals(".fsdeact", StringComparison.OrdinalIgnoreCase)) continue;
            byte[]? bytes = AtomicFile.ReadCapped(file, MaxOutboxFileBytes, out string? error, out _);
            if (error != null || bytes is null || DeactivationDocument.TryRead(Tombstones.Utf8OrNull(bytes)) is not { } doc) return false;
            string id = doc.ActivationId;
            if (!snapshot.Tombstones.ContainsKey(id)) return false;
            if (UserTombstoneDir is { } dir && Tombstones.ReadOne(dir, id)?.LiftedUtc != null) return false;
            if (snapshot.Candidates.Any(c => c.Location != LicenseLocation.Environment && c.Terms is { IsV1: false } t && t.ActivationId == id &&
                                             BoundHere(t, snapshot.Context)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether this process may write <paramref name="dir"/> for all users (spec §8.5 "Machine-wide writes"): it must be
    /// elevated ("Installing for all users needs administrator rights."); no component of the path may be a junction or
    /// a symbolic link; a missing folder is created (with <paramref name="create"/>) with a protected ACL, owner
    /// Administrators, SYSTEM and Administrators full control, Users read (on macOS and Linux root's, 0755); an existing
    /// folder must be owned by Administrators or SYSTEM (macOS and Linux: not writable by group or others). Checked before
    /// every machine-wide write.
    /// </summary>
    public (MachineFolderStatus Status, string? Message) CheckMachineFolder(string? dir, bool create)
    {
        if (string.IsNullOrEmpty(dir)) return (MachineFolderStatus.Error, "This computer has no folder for license files for all users.");
        bool elevated;
        try { elevated = _o.IsElevated(); }
        catch (Exception) { elevated = false; }
        if (!elevated) return (MachineFolderStatus.NotElevated, "Installing for all users needs administrator rights.");
        string unsafeText = $"The folder for all users' license files ({dir}) isn't safe to use; ask an administrator to check it.";
        try
        {
            string full = Path.GetFullPath(dir);
            for (var d = new DirectoryInfo(full); d != null; d = d.Parent)
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) return (MachineFolderStatus.ReparsePoint, unsafeText);
            if (!Directory.Exists(full))
            {
                if (!create) return (MachineFolderStatus.Ok, null);   // nothing there to be unsafe; a write creates it
                _o.MakeMachineFolder(full);
            }
            if (!_o.IsAdministratorsFolder(full)) return (MachineFolderStatus.Owner, unsafeText);
            return (MachineFolderStatus.Ok, null);
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex) || ex is IdentityNotMappedException or InvalidOperationException)
        {
            return (MachineFolderStatus.Error, AtomicFile.SaveFailed(ex));
        }
    }

    // ---- internals ----------------------------------------------------------------------------------------------------

    private DateTimeOffset Now() => LicenseState.WholeSeconds(_o.Clock.GetUtcNow());

    private static string? Safe(Func<string?> read)
    {
        try { return read() is { Length: > 0 } s ? s : null; }
        catch (Exception) { return null; }
    }

    private LicenseContext ContextFor(MachineSnapshot machine, IReadOnlyDictionary<string, TombstoneReason>? tombstones = null,
                                      IReadOnlyDictionary<string, LicenseMark>? marks = null) => new()
    {
        Clock = _o.Clock,
        M1 = machine.M1,
        H1 = machine.H1,
        LegacyId = machine.LegacyId,
        IsMacOS = machine.IsMacOS,
        Tombstones = tombstones ?? new Dictionary<string, TombstoneReason>(StringComparer.Ordinal),
        Marks = marks ?? new Dictionary<string, LicenseMark>(StringComparer.Ordinal),
    };

    private string? FindUserRootProblem()
    {
        string message = $"No user folder for licenses here ({_o.UserRoot ?? _o.UserLicensesDir ?? ""}); use a machine-wide license file or set FILMSENSE_HOME.";
        if (UserLicensesDir is null || UserStateDir is null) return message;
        try
        {
            Directory.CreateDirectory(UserLicensesDir!);
            CreateOwnerOnlyFolder(UserStateDir!);
            foreach (string dir in new[] { UserLicensesDir!, UserStateDir! })
            {
                string probe = Path.Combine(dir, $".probe.{Guid.NewGuid():N}.tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            }
            return null;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return message; }
    }

    // the user's state folder, owner-only (spec §3.1: the state and tombstones have owner-only permissions). On Windows the
    // profile's own ACL already is; a folder made elsewhere (FILMSENSE_HOME) gets one: this user and SYSTEM, protected
    private static void CreateOwnerOnlyFolder(string dir)
    {
        if (Directory.Exists(dir)) return;
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir, OwnerOnlyFolder);
            return;
        }
        string? parent = Path.GetDirectoryName(dir);
        if (parent != null) Directory.CreateDirectory(parent);
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).Create(security);
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex) || ex is IdentityNotMappedException or InvalidOperationException)
        {
            Directory.CreateDirectory(dir);   // the permissions are a nicety; a folder that works matters more
        }
    }

    internal static void CreateMachineFolder(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            var made = new List<string>();
            for (string? d = dir; d != null && !Directory.Exists(d); d = Path.GetDirectoryName(d)) made.Add(d);
            Directory.CreateDirectory(dir, SharedFolder);
            // mkdir(2) applies the process umask (sudo with a user's 027 or 077 would shut other users out): every folder
            // made here gets 0755 exactly
            foreach (string d in made) File.SetUnixFileMode(d, SharedFolder);
            return;
        }
        var missing = new Stack<string>();
        for (string? d = dir; d != null && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Push(d);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        while (missing.Count > 0)
        {
            var security = new DirectorySecurity();
            security.SetOwner(admins);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, both, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(missing.Pop()).Create(security);
        }
    }

    internal static bool OwnedByAdministrators(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            // macOS and Linux: .NET has no call for a file's owner, and the layout of struct stat differs between macOS and
            // Linux and between processors, so it isn't read here; a folder writable by group or others is refused (the
            // folders above, /Library/Application Support, /etc and /var/lib, are root's)
            var mode = File.GetUnixFileMode(dir);
            return (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
        }
        var owner = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner != null && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    /// <summary>A license file's name (spec §8.5): {id}.{activationId}.fslic; a License-1 file has no activation and uses the
    /// first 12 hex digits of its payload SHA-256. Unusual characters become "_" (the name is informational: loaders read
    /// every *.fslic and trust only what is signed inside).</summary>
    internal static string FileNameFor(LicenseTerms terms) =>
        $"{SafePart(terms.Id, 40)}.{(terms.ActivationId is { } id ? SafePart(id, 64) : terms.PayloadSha256[..12])}.fslic";

    private static string SafePart(string text, int max)
    {
        var chars = text.Take(max).Select(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' ? c : '_').ToArray();
        return chars.Length == 0 ? "_" : new string(chars);
    }

    // the license files, in search order: this user's folder, the machine-wide folder, FILMSENSE_LICENSE, the legacy places
    private List<LicenseCandidate> LoadCandidates(List<string> problems)
    {
        _o.Faults?.Hit("load");
        var list = new List<LicenseCandidate>();
        list.AddRange(ScanFolder(UserLicensesDir, LicenseLocation.User, problems));
        list.AddRange(ScanFolder(_o.MachineLicensesDir, LicenseLocation.MachineWide, problems));
        if (_o.EnvironmentLicense is { Length: > 0 } env)
        {
            if (env.TrimStart().StartsWith('{')) list.Add(Parse("FILMSENSE_LICENSE", LicenseLocation.Environment, env, 0, default));
            else if (ReadCandidate(env, LicenseLocation.Environment) is { } c) list.Add(c);
        }
        foreach (string path in _o.LegacyFiles)
            if (ReadCandidate(path, LicenseLocation.Legacy) is { } c) list.Add(c);
        foreach (var c in list)
            if (c.ReadError != null) problems.Add(c.ReadError);
        return list;
    }

    private List<LicenseCandidate> ScanFolder(string? dir, LicenseLocation location, List<string>? problems)
    {
        var list = new List<LicenseCandidate>();
        if (dir is null) return list;
        string[] files;
        try
        {
            if (!Directory.Exists(dir)) return list;
            files = Directory.GetFiles(dir, "*.fslic");
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex))
        {
            problems?.Add($"Couldn't read the license files in {dir}: {AtomicFile.Reason(ex)}.");
            return list;
        }
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string path in files)
            if (Path.GetExtension(path).Equals(".fslic", StringComparison.OrdinalIgnoreCase) && ReadCandidate(path, location) is { } c)
                list.Add(c);
        return list;
    }

    // one file: null when it doesn't exist; read errors are reported in the candidate, never thrown; the parse is cached by
    // path, size and last-write time
    private LicenseCandidate? ReadCandidate(string path, LicenseLocation location)
    {
        long size;
        DateTime written;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            size = info.Length;
            written = info.LastWriteTimeUtc;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex))
        {
            return Unreadable(path, location, $"Couldn't read {path}: {AtomicFile.Reason(ex)}.");
        }
        lock (_gate)
        {
            if (_parsed.TryGetValue(path, out var cached) && cached.Size == size && cached.LastWriteUtc == written && cached.Location == location)
                return cached;
        }
        LicenseCandidate candidate;
        if (size > MaxLicenseFileBytes)
            candidate = new LicenseCandidate { Path = path, Location = location, Failure = LicenseException.Damaged(), Size = size, LastWriteUtc = written };
        else
        {
            byte[]? bytes = AtomicFile.ReadCapped(path, MaxLicenseFileBytes, out string? error, out _);
            if (error != null) return Unreadable(path, location, error);   // not cached: access can change without a write
            string? text = null;
            if (bytes != null)
            {
                try { text = Utf8Strict.GetString(bytes); }   // a BOM stays, so the file fails as JSON
                catch (DecoderFallbackException) { }
            }
            candidate = text is null
                ? new LicenseCandidate { Path = path, Location = location, Failure = LicenseException.Damaged(), Size = size, LastWriteUtc = written }
                : Parse(path, location, text, size, written);
        }
        lock (_gate) _parsed[path] = candidate;
        return candidate;
    }

    private static LicenseCandidate Parse(string path, LicenseLocation location, string text, long size, DateTime written)
    {
        try
        {
            var terms = LicenseTerms.Parse(SignedDocument.Verify(text, LicenseFormats.LicenseFiles));
            return new LicenseCandidate { Path = path, Location = location, Terms = terms, Size = size, LastWriteUtc = written };
        }
        catch (LicenseException ex)
        {
            return new LicenseCandidate { Path = path, Location = location, Failure = ex, Size = size, LastWriteUtc = written };
        }
    }

    private static LicenseCandidate Unreadable(string path, LicenseLocation location, string error) =>
        new() { Path = path, Location = location, Failure = LicenseException.Damaged(), ReadError = error };

    /// <summary>What a reader says when state.json is missing and its .bak is used.</summary>
    internal const string StateMissingBackupUsed = "The license state was missing; the backup copy is used.";

    /// <summary>What a writer logs when state.json was missing and it continued from the .bak (or a newer temp), which it
    /// put back as state.json.</summary>
    internal const string StateMissingBackupWasUsed = "The license state was missing; the backup copy was used.";

    // how often, 5 ms apart, a reader looks again while a writer's swap may be under way: a missing state.json that has a
    // .bak (between File.Replace's two renames, state.json to the .bak, then the temp to state.json), or a state file
    // another handle holds for a moment (a sharing violation while File.Replace swaps it)
    private const int MissingStateLooks = 10;

    // a reader's view of the state: never renames, never throws for file problems. A missing state.json with a .bak gives
    // the .bak (a write that stopped halfway, or a damaged file renamed by a writer that then saved nothing); a damaged or
    // unreadable one gives the .bak, else an empty state; one a newer version wrote gives an empty state (its notices and
    // marks can't be read here). A .bak that exists but can't be read is reported too. Stale pending deactivations are
    // left out
    private LicenseState ReadStateForReader(string m1, List<string> problems)
    {
        string? path = StatePath(m1);
        if (path is null) return new LicenseState();
        var main = TryReadState(path);
        for (int i = 0; i < MissingStateLooks && (main.Busy || main.Kind == StateKind.Missing && File.Exists(path + ".bak")); i++)
        {
            Thread.Sleep(5);
            main = TryReadState(path);
        }
        if (main.Kind == StateKind.Ok) return DropStale(main.State!, m1, null);
        if (main.Kind == StateKind.Newer)
        {
            problems.Add(LicenseState.NewerStateMessage);
            return new LicenseState();
        }
        var (backup, _, unreadable) = ReadBackup(path, temps: false);
        if (backup.Kind == StateKind.Newer)
        {
            problems.Add(LicenseState.NewerStateMessage);
            return new LicenseState();
        }
        string used = backup.State != null ? "the backup copy is used" : "an empty state is used";
        if (main.Kind == StateKind.Missing)
        {
            if (unreadable != null) problems.Add($"{unreadable.TrimEnd('.')}; {used}.");
            if (backup.State is null) return new LicenseState();   // no state yet (or none that can be read)
            if (unreadable is null) problems.Add(StateMissingBackupUsed);
            return DropStale(backup.State, m1, null);
        }
        string what = main.Error ?? $"The license state in {path} is damaged";
        problems.Add($"{what.TrimEnd('.')}; {used}.");
        if (unreadable != null) problems.Add(unreadable);
        return backup.State is { } restored ? DropStale(restored, m1, null) : new LicenseState();
    }

    private enum StateKind { Missing, Ok, Damaged, Newer, Unreadable }

    /// <summary>A state file as it is on disk: missing; read; damaged (it doesn't parse, is too large, or anything in its
    /// content trips the reader); written by a newer version (a JSON object whose fmt names a later format); or unreadable
    /// (an I/O error, in <see cref="Error"/>; <see cref="Busy"/> when another handle was in the way).</summary>
    private readonly record struct StateFile(StateKind Kind, LicenseState? State, string? Error, bool Busy = false);

    // never throws. A file that is renamed away while it is read (a writer's swap) is missing, not unreadable
    private static StateFile TryReadState(string path)
    {
        if (!File.Exists(path)) return new StateFile(StateKind.Missing, null, null);
        byte[]? bytes = AtomicFile.ReadCapped(path, MaxStateFileBytes, out string? error, out _, out var failure);
        if (error != null)
            return failure is FileNotFoundException or DirectoryNotFoundException || !File.Exists(path)
                ? new StateFile(StateKind.Missing, null, null)
                : new StateFile(StateKind.Unreadable, null, error, failure != null && AtomicFile.IsBusy(failure));
        if (bytes is null) return new StateFile(StateKind.Damaged, null, null);
        try { return new StateFile(StateKind.Ok, LicenseState.Parse(Utf8Strict.GetString(bytes)), null); }
        catch (NewerFormatException) { return new StateFile(StateKind.Newer, null, null); }
        catch (Exception) { return new StateFile(StateKind.Damaged, null, null); }   // whatever its content trips, the file is damaged, never fatal
    }

    // the newest copy of a state file besides the file itself, for when the file is missing or damaged: its .bak and, for
    // a writer (under the lock, so no other write can be under way), a temp an interrupted swap left behind that parses
    // (a swap that stopped after renaming the old file to the .bak keeps its temp). A copy a newer version wrote counts,
    // so the caller leaves the state alone. Missing when there is none. Unreadable is the error of a copy that exists but
    // can't be read (looked at again for a moment while another handle holds it): it may hold deactivation keys, so a
    // writer stops on it as on an unreadable state file, and a reader reports it
    private static (StateFile File, string? Path, string? Unreadable) ReadBackup(string path, bool temps)
    {
        var found = new List<(StateFile File, string Path, DateTime Written)>();
        string? unreadable = null;
        void Consider(string file)
        {
            var read = TryReadState(file);
            for (int i = 0; i < MissingStateLooks && read.Busy; i++)
            {
                Thread.Sleep(5);
                read = TryReadState(file);
            }
            if (read.Kind == StateKind.Unreadable) unreadable ??= read.Error;
            if (read.Kind is not (StateKind.Ok or StateKind.Newer)) return;
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { written = DateTime.MinValue; }
            found.Add((read, file, written));
        }
        Consider(path + ".bak");
        if (temps && Path.GetDirectoryName(path) is { } dir)
        {
            string[] leftovers;
            try { leftovers = Directory.GetFiles(dir, $".{Path.GetFileName(path)}.*.tmp"); }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { leftovers = []; }
            foreach (string temp in leftovers)
                if (temp.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) Consider(temp);
        }
        if (found.Count == 0) return (new StateFile(StateKind.Missing, null, null), null, unreadable);
        var newest = found.OrderByDescending(f => f.Written).First();   // the .bak first among equal times
        return (newest.File, newest.Path, unreadable);
    }

    /// <summary>
    /// Leaves out the pending deactivations a later tombstone lift made stale (spec §8.6 Lifting: the lift drops "the
    /// outbox file and its entry, so start-up never finishes it again"): an entry made at or before the liftedUtc of its
    /// activation's tombstone. A lift saves the state without the entry before it writes liftedUtc, so such an entry comes
    /// back only with an older copy of the state (its .bak); it is never sent or finished. An entry made after the lift is
    /// a deactivation that stopped before its tombstone and is kept. An entry without createdUtc is judged by its outbox
    /// document instead (missing, or written no later than the lift: stale). <paramref name="dropped"/> collects the
    /// activation ids left out.
    /// </summary>
    private LicenseState DropStale(LicenseState state, string m1, HashSet<string>? dropped)
    {
        if (state.PendingDeactivations.Count == 0 || UserTombstoneDir is not { } tombstones) return state;
        state.PendingDeactivations.RemoveAll(d =>
        {
            if (Tombstones.ReadOne(tombstones, d.ActivationId)?.LiftedUtc is not { } lifted) return false;
            bool stale;
            if (d.CreatedUtc is { } created) stale = created <= lifted;
            else
            {
                string? outbox = OutboxPath(m1, d.ActivationId);
                try { stale = outbox is null || !File.Exists(outbox) || File.GetLastWriteTimeUtc(outbox) <= lifted.UtcDateTime.AddSeconds(1); }
                catch (Exception ex) when (AtomicFile.IsFileError(ex)) { stale = false; }
            }
            if (stale) dropped?.Add(d.ActivationId);
            return stale;
        });
        return state;
    }

    private Dictionary<string, TombstoneReason> MergedTombstones(bool rename, List<string> problems)
    {
        var files = Tombstones.ReadFolder(UserTombstoneDir, rename, problems);
        if (TrustedMachineTombstoneDir(problems) is { } machineDir) files.AddRange(Tombstones.ReadFolder(machineDir, renameDamaged: false, problems));
        var copies = new List<TombstoneEntry>();
        if (_o.UserMirror is { } user) copies.AddRange(user.Read());
        if (_o.MachineMirror is { } machine) copies.AddRange(machine.Read());
        return Tombstones.Merge(files, copies);
    }

    /// <summary>
    /// The machine-wide tombstone folder, when its entries may count (spec §8.5 "Machine-wide writes"): they are unsigned,
    /// so they are read only from a folder that passes the check writers apply, one only an administrator could have made:
    /// no junction or symbolic link anywhere in its path, and it and the FilmSense folders above it (state, and its
    /// parent) owned by Administrators or SYSTEM (macOS and Linux: not writable by group or others). Otherwise null, with a
    /// problem noted; null without a problem when the folder doesn't exist. Machine-wide license files need no such check:
    /// they are signed.
    /// </summary>
    private string? TrustedMachineTombstoneDir(List<string>? problems)
    {
        if (MachineTombstoneDir is not { } dir) return null;
        try
        {
            string full = Path.GetFullPath(dir);
            if (!Directory.Exists(full)) return null;
            if (MachineTombstonePathIsSafe(full)) return full;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex) || ex is IdentityNotMappedException or InvalidOperationException) { /* not safe */ }
        problems?.Add(UnsafeMachineRecords(dir));
        return null;
    }

    private static string UnsafeMachineRecords(string dir) =>
        $"The folder for all users' license records ({dir}) isn't safe to use, so it is skipped; ask an administrator to check it.";

    // the one test of the machine-wide tombstone folder, for readers, writers and lifts alike (spec §8.5): no junction or
    // symbolic link anywhere in its path, and each of the tombstone folder, the state folder and the FilmSense folder above
    // it that exists owned by Administrators or SYSTEM (macOS and Linux: not writable by group or others). Throws for a
    // folder that can't be looked at
    private bool MachineTombstonePathIsSafe(string full)
    {
        for (var d = new DirectoryInfo(full); d != null; d = d.Parent)
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        string? top = _o.MachineStateDir is { } state && Path.GetDirectoryName(Path.GetFullPath(state)) is { } parent ? parent : null;
        for (string? d = full; d != null; d = Path.GetDirectoryName(d))
        {
            if (Directory.Exists(d) && !_o.IsAdministratorsFolder(d)) return false;
            if (top is null || PathComparer.Equals(Path.TrimEndingDirectorySeparator(d), Path.TrimEndingDirectorySeparator(top))) break;
        }
        return true;
    }

    // whether this process writes machine-wide tombstone files: it must be elevated, and the folder must pass the test
    // readers apply, checked on what exists before anything is created, so a FilmSense folder a standard user made gets no
    // tombstone folder that every reader would skip. When the test fails, no machine-wide file is written (this user's
    // tombstone and the HKLM copy still are) and the unsafe folder is noted in the writer's problems
    private bool MayWriteMachineTombstones(string dir, List<string> problems)
    {
        if (!Elevated()) return false;
        bool safe;
        try { safe = MachineTombstonePathIsSafe(Path.GetFullPath(dir)); }
        catch (Exception ex) when (AtomicFile.IsFileError(ex) || ex is IdentityNotMappedException or InvalidOperationException) { safe = false; }
        if (!safe)
        {
            problems.Add(UnsafeMachineRecords(dir));
            return false;
        }
        return CheckMachineFolder(dir, create: true).Status == MachineFolderStatus.Ok;
    }

    // whether this process may write for all users (an elevated process, or root); a check that throws counts as no
    private bool Elevated()
    {
        try { return _o.IsElevated(); }
        catch (Exception) { return false; }
    }

    // a saved m1 for this host (spec §8.4): the state/{m1}/ folders whose savedMachineId names this host name, and this
    // h1 when both are known; the most recently written wins
    private string? SavedMachineIdFor(string? host, string? h1)
    {
        if (host is null || UserStateDir is not { } stateDir) return null;
        try
        {
            if (!Directory.Exists(stateDir)) return null;
            string? best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string folder in Directory.GetDirectories(stateDir))
            {
                string m1 = Path.GetFileName(folder);
                if (!ClientDocuments.IsMachineId(m1)) continue;
                string path = Path.Combine(folder, StateFileName);
                var state = TryReadState(path).State ?? TryReadState(path + ".bak").State;
                if (state?.SavedMachineId is not { } saved || saved.M1 != m1 || !string.Equals(saved.Host, host, StringComparison.OrdinalIgnoreCase)) continue;
                if (saved.H1 != null && h1 != null && saved.H1 != h1) continue;
                DateTime time = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (best == null || time > bestTime)
                {
                    best = m1;
                    bestTime = time;
                }
            }
            return best;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return null; }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener's fault isn't the store's */ }
    }

    // a write: this computer's writer lock, a fresh read of what it changes, and file problems as messages. The state is
    // read first, so a state file a newer version wrote stops every write before anything is changed
    private T Locked<T>(Func<Writer, T> body, Func<string, T> fail) where T : StoreResult
    {
        var machine = Machine();
        if (machine.M1 is not { } m1) return fail(LicenseException.MachineIdUnavailable("").Message);
        if (UserRootProblem is { } problem) return fail(problem);
        Writer? writer = null;
        T result;
        try
        {
            lock (_writeGate)
            {
                using var held = FileLock.TryAcquire(Path.Combine(StateFolder(m1)!, ".lock"), out string? error);
                if (held is null) return fail(error ?? FileLock.BusyMessage);
                writer = new Writer(this, machine, m1);
                _ = writer.State;
                result = body(writer);
            }
        }
        catch (NewerStateException ex)
        {
            result = fail(ex.Message);
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex))
        {
            result = fail(AtomicFile.SaveFailed(ex));
        }
        finally
        {
            lock (_gate)
            {
                _snapshot = null;
                if (writer is { Problems.Count: > 0 })
                {
                    foreach (string p in writer.Problems)
                        if (!_log.Contains(p)) _log.Add(p);
                    if (_log.Count > MaxLog) _log.RemoveRange(0, _log.Count - MaxLog);
                }
            }
        }
        if (writer is { Changed: true }) RaiseChanged();
        return result;
    }

    /// <summary>One write under the lock: the state and the tombstones as they are on disk now, and the operations that
    /// change them.</summary>
    private sealed class Writer(LicenseStore store, MachineSnapshot machine, string m1)
    {
        private LicenseState? _state;
        private Dictionary<string, TombstoneReason>? _tombstones;

        public DateTimeOffset Now { get; } = store.Now();
        /// <summary>This computer's m1, whose state folder holds the lock.</summary>
        public string M1 => m1;
        public bool Changed { get; set; }
        public LicenseContext Context { get; } = store.ContextFor(machine);
        /// <summary>Damaged files this write found (and renamed): kept in the store's log for the status.</summary>
        public List<string> Problems { get; } = [];
        /// <summary>The activations whose pending deactivation the state on disk still listed although a later lift made
        /// it stale: left out of <see cref="State"/>, so the next save drops them.</summary>
        public HashSet<string> StaleDropped { get; } = new(StringComparer.Ordinal);

        /// <summary>This computer's state, read (and repaired) once per write.</summary>
        public LicenseState State => _state ??= ReadState();

        public bool Tombstoned(string activationId) =>
            (_tombstones ??= store.MergedTombstones(rename: true, Problems)).ContainsKey(activationId);

        public List<LicenseCandidate> Scan(string? dir, LicenseLocation location) => store.ScanFolder(dir, location, null);

        /// <summary>The installed License-2 files of an activation that are bound to this computer, in every location.</summary>
        public List<LicenseCandidate> InstalledCopies(string activationId)
        {
            var list = new List<LicenseCandidate>();
            list.AddRange(Scan(store.UserLicensesDir, LicenseLocation.User));
            list.AddRange(Scan(store._o.MachineLicensesDir, LicenseLocation.MachineWide));
            if (store._o.EnvironmentLicense is { Length: > 0 } env && !env.TrimStart().StartsWith('{') && store.ReadCandidate(env, LicenseLocation.Environment) is { } e)
                list.Add(e);
            foreach (string path in store._o.LegacyFiles)
                if (store.ReadCandidate(path, LicenseLocation.Legacy) is { } c) list.Add(c);
            return list.Where(c => c.Terms is { IsV1: false } t && t.ActivationId == activationId && BoundHere(t, Context)).ToList();
        }

        /// <summary>This user's and the machine-wide License-2 files of an activation, bound to this computer or not: only
        /// for an activation this computer retires (its own file, stranded by an ID change; spec §8.9 R10).</summary>
        public List<LicenseCandidate> AllCopies(string activationId)
        {
            var list = new List<LicenseCandidate>();
            list.AddRange(Scan(store.UserLicensesDir, LicenseLocation.User));
            list.AddRange(Scan(store._o.MachineLicensesDir, LicenseLocation.MachineWide));
            return list.Where(c => c.Terms is { IsV1: false } t && t.ActivationId == activationId).ToList();
        }

        public void SaveState()
        {
            string path = store.StatePath(m1)!;
            store._o.Faults?.Hit("state");
            AtomicFile.Replace(path, Encoding.UTF8.GetBytes(State.ToText()), store._o.Faults, OwnerOnlyFile);
        }

        /// <summary><see cref="SaveState"/> where what it saves can wait for a later write: false when it couldn't.</summary>
        public bool TrySaveState()
        {
            try
            {
                SaveState();
                return true;
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return false; }
        }

        /// <summary>Whether this computer's state file is missing on disk now.</summary>
        public bool StateFileMissing => !File.Exists(store.StatePath(m1)!);

        /// <summary>Spec §8.9 steps 2–3 of a deactivation whose first step is done (its outbox document and pending entry
        /// saved): the tombstone with reason deactivated (its created time <paramref name="stamp"/>, else
        /// <see cref="NewStamp"/>), the activation's notice and mark cleared and lastStop recorded, saved; then its license
        /// files bound to this computer deleted. Throws a file error when the tombstone can't be written: nothing is deleted
        /// then. Once it is written the deactivation stands, so a save that fails after it loses only lastStop.</summary>
        public void FinishDeactivation(string activationId, string licenseNumber, DateTimeOffset? stamp = null)
        {
            var copies = InstalledCopies(activationId);
            string number = licenseNumber.Length > 0 ? licenseNumber : copies.Select(c => c.Terms!.Id).FirstOrDefault() ?? "";
            Tombstone(activationId, number, TombstoneReason.Deactivated, copies.Any(c => c.Location == LicenseLocation.MachineWide), stamp);
            var entry = State.Activation(activationId);
            entry.Notice = null;
            entry.Mark = LicenseMark.None;
            State.LastStop = new LastStop(TombstoneEntry.ReasonName(TombstoneReason.Deactivated), number, Now);
            TrySaveState();
            DeleteFiles(copies);
        }

        /// <summary>Writes a tombstone: this user's (and its registry copy), and, for a file installed for all users, from
        /// an elevated process, the machine-wide one too: the machine-wide state folder's file where that folder passes the
        /// readers' test, and the HKLM copy whatever the folder (its key has its own ACL, every reader counts it, and only
        /// an elevated, unpackaged process can write it). Throws a file error when this user's can't be written: nothing
        /// may be deleted then. Its created time is <paramref name="created"/>, else <see cref="NewStamp"/>.</summary>
        public void Tombstone(string activationId, string licenseNumber, TombstoneReason reason, bool machineToo, DateTimeOffset? created = null)
        {
            var entry = new TombstoneEntry(activationId, licenseNumber, reason, created ?? NewStamp(activationId), null);
            Tombstones.Write(store.UserTombstoneDir!, entry, store._o.Faults, OwnerOnlyFile);
            store._o.UserMirror?.Write(entry);
            if (machineToo && store.MachineTombstoneDir is { } machineDir && store.MayWriteMachineTombstones(machineDir, Problems))
            {
                try { Tombstones.Write(machineDir, entry, store._o.Faults, SharedFile); }
                catch (Exception ex) when (AtomicFile.IsFileError(ex)) { /* this user's tombstone and the HKLM copy refuse the file */ }
            }
            // the HKLM copy: other users are refused through it even where the machine-wide file can't be deleted, or its
            // folder isn't safe
            if (machineToo && store.Elevated()) store._o.MachineMirror?.Write(entry);
            _tombstones = null;
            Changed = true;
        }

        /// <summary>The stamp a new tombstone or pending deactivation of an activation gets (spec §8.6): now, but at least
        /// 1 s after the latest liftedUtc among that activation's entries (<see cref="Entries"/>). Stamps then follow the
        /// order of events whatever the clocks of the processes that wrote them said: a lift is never earlier than what it
        /// lifted (<see cref="LiftTombstones"/>), and what comes after a lift is always later than it, so the merged view
        /// never cancels a new tombstone with an old lift, and <see cref="DropStale"/> never takes a new deactivation for
        /// a stale one.</summary>
        public DateTimeOffset NewStamp(string activationId)
        {
            var stamp = Now;
            foreach (var e in Entries(activationId))
            {
                if (e.LiftedUtc is not { } lifted) continue;
                var after = LicenseState.AddSaturating(lifted, TimeSpan.FromSeconds(1));
                if (after > stamp) stamp = after;
            }
            return stamp;
        }

        /// <summary>An activation's tombstone entries this process can see, as the merged view reads them: this user's file,
        /// the machine-wide file (only from a folder whose entries may count) and both registry copies.</summary>
        private List<TombstoneEntry> Entries(string activationId)
        {
            var list = new List<TombstoneEntry>();
            if (store.UserTombstoneDir is { } userDir && Tombstones.ReadOne(userDir, activationId) is { } user) list.Add(user);
            if (store.TrustedMachineTombstoneDir(null) is { } machineDir && Tombstones.ReadOne(machineDir, activationId) is { } machine) list.Add(machine);
            if (store._o.UserMirror is { } um) list.AddRange(um.Read().Where(e => e.ActivationId == activationId));
            if (store._o.MachineMirror is { } mm) list.AddRange(mm.Read().Where(e => e.ActivationId == activationId));
            return list;
        }

        // per activation, the latest createdUtc of the pending deactivations PrepareLift dropped: the lift's stamp is no
        // earlier, so an older copy of the state that brings one back has it stale
        private readonly Dictionary<string, DateTimeOffset> _droppedDeactivations = new(StringComparer.Ordinal);

        /// <summary>The state's part of a lift (spec §8.6), to be saved before <see cref="LiftTombstones"/>: the activation's
        /// pending deactivation entry goes, and so do its notice, its mark and its lastAnswerServerTime (an activation
        /// lifted or issued again starts its answer order afresh, spec §3.6 rule 4). Saved first, the entry can't outlive
        /// the lift in the state file; an older copy of the state (its .bak) that still lists it is told apart by createdUtc
        /// (<see cref="DropStale"/>).</summary>
        public void PrepareLift(string activationId)
        {
            foreach (var d in State.PendingDeactivations)
                if (d.ActivationId == activationId && d.CreatedUtc is { } created &&
                    (!_droppedDeactivations.TryGetValue(activationId, out var latest) || created > latest))
                    _droppedDeactivations[activationId] = created;
            State.PendingDeactivations.RemoveAll(d => d.ActivationId == activationId);
            var entry = State.Activation(activationId);
            entry.Notice = null;
            entry.Mark = LicenseMark.None;
            entry.LastAnswerServerTime = null;
        }

        /// <summary>Lifts an activation's tombstones (spec §8.6), after <see cref="PrepareLift"/> was saved: this user's entry
        /// gets liftedUtc (written from the newest entry when only a machine-wide one or a registry copy exists), the
        /// machine-wide one too where this process may write, the registry copies are deleted where it may; then its outbox
        /// document is deleted, now that the state no longer lists it. liftedUtc is now, but never earlier than any entry
        /// the lift saw (its created time and any earlier lift) or the pending deactivation it dropped, so the lift cancels
        /// each of them even when it was written by a process whose clock was ahead (a copy this process can't delete, a
        /// machine-wide entry it may not change). A lift that sees no entry, but dropped a pending deactivation or finds its
        /// outbox document (a deactivation that stopped before its tombstone), still records itself in this user's file (a
        /// lifted entry, which refuses nothing): start-up and the senders tell a stale deactivation by that liftedUtc, so the
        /// lift also holds when the document can't be deleted.</summary>
        public void LiftTombstones(string activationId, string licenseNumber)
        {
            var user = store.UserTombstoneDir is { } userDir ? Tombstones.ReadOne(userDir, activationId) : null;
            var machineEntry = store.TrustedMachineTombstoneDir(null) is { } machineDir ? Tombstones.ReadOne(machineDir, activationId) : null;
            var copies = new List<TombstoneEntry>();
            if (store._o.UserMirror is { } um) copies.AddRange(um.Read().Where(e => e.ActivationId == activationId));
            if (store._o.MachineMirror is { } mm) copies.AddRange(mm.Read().Where(e => e.ActivationId == activationId));
            var seen = new[] { user, machineEntry }.OfType<TombstoneEntry>().Concat(copies).ToList();
            var newest = seen.OrderByDescending(e => e.Created).FirstOrDefault();
            string? outbox = store.OutboxPath(m1, activationId);
            bool dropped = _droppedDeactivations.TryGetValue(activationId, out var droppedAt);
            if (newest is null && (dropped || outbox != null && File.Exists(outbox)))
            {
                var created = dropped ? droppedAt : Now;
                Tombstones.Write(store.UserTombstoneDir!, new TombstoneEntry(activationId, licenseNumber, TombstoneReason.Deactivated, created, created > Now ? created : Now),
                                 store._o.Faults, OwnerOnlyFile);
                _tombstones = null;
            }
            else if (newest != null)
            {
                var liftedUtc = Now;
                foreach (var e in seen)
                {
                    if (e.Created > liftedUtc) liftedUtc = e.Created;
                    if (e.LiftedUtc is { } earlier && earlier > liftedUtc) liftedUtc = earlier;
                }
                if (dropped && droppedAt > liftedUtc) liftedUtc = droppedAt;
                var basis = user ?? newest;
                Tombstones.Write(store.UserTombstoneDir!, basis with { LicenseNumber = basis.LicenseNumber.Length > 0 ? basis.LicenseNumber : licenseNumber, LiftedUtc = liftedUtc },
                                 store._o.Faults, OwnerOnlyFile);
                if (machineEntry != null && store.MachineTombstoneDir is { } md && store.MayWriteMachineTombstones(md, Problems))
                {
                    try { Tombstones.Write(md, machineEntry with { LiftedUtc = liftedUtc }, store._o.Faults, SharedFile); }
                    catch (Exception ex) when (AtomicFile.IsFileError(ex)) { /* this user's lift is newer than it */ }
                }
                store._o.UserMirror?.Delete(activationId);
                store._o.MachineMirror?.Delete(activationId);
                _tombstones = null;
            }
            if (outbox != null) AtomicFile.TryDelete(outbox);
            Changed = true;
        }

        /// <summary>Deletes files of an activation where this process may (spec §8.6a): this user's; machine-wide ones only
        /// where it may write for all users; legacy ones when it can. A file it can't delete stays, refused by its
        /// tombstone. A change is raised only when a file went: a pass that deletes nothing changed nothing, and must not
        /// make a listener (FS Studio's status re-read) look again, and again.</summary>
        public void DeleteFiles(IEnumerable<LicenseCandidate> copies)
        {
            foreach (var c in copies)
            {
                bool may = c.Location switch
                {
                    LicenseLocation.User or LicenseLocation.Legacy => true,
                    LicenseLocation.MachineWide => store.CheckMachineFolder(Path.GetDirectoryName(c.Path), create: false).Status == MachineFolderStatus.Ok,
                    _ => false,   // license text in FILMSENSE_LICENSE: nothing to delete
                };
                if (may && AtomicFile.TryDelete(c.Path)) Changed = true;
            }
        }

        /// <summary>Installs a renewal that came with an active answer, only under the rules of spec §3.6 (it verifies, is
        /// bound here, keeps the held file's activationId, machines, hardwareId and dkh, has a later issuedAt and no
        /// earlier expires); a machine-wide file's renewal goes to the machine-wide folder where this process may write
        /// there, else to this user's. Returns whether it was installed, and why not.</summary>
        public (bool Installed, string? Note) InstallRenewal(LicenseCandidate held, string renewal)
        {
            var old = held.Terms!;
            LicenseTerms terms;
            try { terms = LicenseTerms.Read(renewal); }
            catch (LicenseException ex) { return (false, "The renewed license file was ignored: " + ex.Message); }
            if (terms.IsV1 || !BoundHere(terms, Context))
                return (false, "The renewed license file was ignored: it isn't for this computer.");
            if (terms.ActivationId != old.ActivationId || !terms.Machines.SequenceEqual(old.Machines, StringComparer.Ordinal) ||
                terms.HardwareId != old.HardwareId || !terms.DeactivationKeyHash!.AsSpan().SequenceEqual(old.DeactivationKeyHash))
                return (false, "The renewed license file was ignored: it belongs to another activation.");
            if (!(terms.IssuedAt > old.IssuedAt))
                return (false, "The renewed license file was ignored: it isn't newer than the one installed.");
            if (terms.Expires < old.Expires)
                return (false, "The renewed license file was ignored: it ends earlier than the one installed.");
            bool machineWide = held.Location == LicenseLocation.MachineWide && store._o.MachineLicensesDir is { } md &&
                               store.CheckMachineFolder(md, create: false).Status == MachineFolderStatus.Ok;
            string target = Path.Combine(machineWide ? store._o.MachineLicensesDir! : store.UserLicensesDir!, FileNameFor(terms));
            try
            {
                AtomicFile.Write(target, Encoding.UTF8.GetBytes(renewal), store._o.Faults, machineWide ? SharedFile : null);
                Changed = true;
                return (true, null);
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return (false, AtomicFile.SaveFailed(ex)); }
        }

        // the state on disk, with the stale pending deactivations left out (DropStale). A damaged file is renamed
        // *.corrupt-<n>; a damaged or missing one is continued from the newest copy that parses (the .bak, or a temp an
        // interrupted swap left), which is put back as state.json at once, so that a write that saves nothing can't leave
        // the .bak as the only copy for the next swap to overwrite; with no copy, from an empty state. A file that can't be
        // read at all stops the write (it may hold deactivation keys), and so does such a copy beside a missing or damaged
        // file, before anything is renamed (else the write would start from an empty state, and its save would replace the
        // .bak), and so does a state a newer version wrote (NewerStateException): this process then writes nothing
        private LicenseState ReadState()
        {
            string path = store.StatePath(m1)!;
            var main = TryReadState(path);
            switch (main.Kind)
            {
                case StateKind.Ok: return store.DropStale(main.State!, m1, StaleDropped);
                case StateKind.Newer: throw new NewerStateException();
                case StateKind.Unreadable: throw new IOException(main.Error!.TrimEnd('.'));
            }
            bool missing = main.Kind == StateKind.Missing;
            // a newer version's .bak beside a damaged file: nothing is renamed, as nothing will be written
            var (backup, source, unreadable) = ReadBackup(path, temps: true);
            if (backup.Kind == StateKind.Newer) throw new NewerStateException();
            if (unreadable != null)
            {
                // in Copy details too (readers never look at temps), worded as what happened: the store's log keeps it after
                // a later write can read that copy and saves
                Problems.Add($"{unreadable.TrimEnd('.')}; nothing was saved.");
                throw new IOException(unreadable.TrimEnd('.'));
            }
            if (missing && backup.State is null) return new LicenseState();   // no state yet
            if (missing) Problems.Add(StateMissingBackupWasUsed);
            else
            {
                string? kept = Tombstones.RenameDamaged(path);
                string used = backup.State != null ? "the backup copy" : "an empty state";
                Problems.Add(kept != null
                    ? $"The license state in {path} was damaged; it was kept as {Path.GetFileName(kept)} and {used} was used."
                    : $"The license state in {path} is damaged and couldn't be renamed; {used} was used.");
                if (backup.State is null) return new LicenseState();
            }
            Restore(path, source!);
            return store.DropStale(backup.State!, m1, StaleDropped);
        }

        // puts the copy a write continues from back as the state file (best effort: when it can't, the copy stays where it
        // is, and the next reader and writer find it the same way); a recovered temp is deleted once it is in place
        private static void Restore(string path, string source)
        {
            try
            {
                byte[]? bytes = AtomicFile.ReadCapped(source, MaxStateFileBytes, out string? error, out _);
                if (error != null || bytes is null) return;
                AtomicFile.Write(path, bytes, null, OwnerOnlyFile);
                if (source.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) AtomicFile.TryDelete(source);
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex)) { /* the copy stays */ }
        }
    }
}

/// <summary>A write refused because the state file was written by a newer version of Film Sense (its fmt names a later
/// format): this process writes nothing and leaves the file as it is (spec §3.1).</summary>
internal sealed class NewerStateException() : IOException(LicenseState.NewerStateMessage);
