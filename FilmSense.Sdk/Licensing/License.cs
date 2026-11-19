using System.Text;
using CoreLicensing = FilmSense.Licensing;

namespace FilmSense.Sdk.Licensing;

/// <summary>Thrown when an SDK operation needs a license that is missing or not valid here, and by the License API when a
/// license file can't be read, installed or activated; the message is one sentence that says why.</summary>
public sealed class LicenseException(string message) : Exception(message);

/// <summary>This computer's check record (<see cref="License.LastCheckIn"/>): when it last checked in with Film Sense
/// successfully, when it last tried, and why that try failed.</summary>
public sealed class LicenseCheckIn
{
    internal LicenseCheckIn(DateTimeOffset? successUtc, DateTimeOffset? attemptUtc, string? error)
    {
        SuccessUtc = successUtc;
        AttemptUtc = attemptUtc;
        Error = error;
    }

    /// <summary>The last successful check-in (UTC); null when there has been none.</summary>
    public DateTimeOffset? SuccessUtc { get; }
    /// <summary>The last attempt (UTC); null when there has been none.</summary>
    public DateTimeOffset? AttemptUtc { get; }
    /// <summary>Why the last attempt failed, in one sentence ("Can't reach licensing.filmsense.com; check this computer's
    /// internet connection."); null after a success. A failed check-in never stops the SDK.</summary>
    public string? Error { get; }
}

/// <summary>A notice on this computer (<see cref="License.Notice"/>): the computer was removed in the customer portal, or
/// its license was turned off, ended or revoked. The SDK keeps working for 3 days, then stops at a check-in after that.</summary>
public sealed class LicenseNotice
{
    internal LicenseNotice(string status, string message, DateTimeOffset sinceUtc, DateTimeOffset stopsAfterUtc)
    {
        Status = status;
        Message = message;
        SinceUtc = sinceUtc;
        StopsAfterUtc = stopsAfterUtc;
    }

    /// <summary>"suspended", "expired", "removed" or "revoked".</summary>
    public string Status { get; }
    /// <summary>The sentence to show, for example "This license was turned off; the FS SDK stops on this computer after
    /// Nov 19, 2026." (the date in the local time zone).</summary>
    public string Message { get; }
    /// <summary>When the notice began (UTC).</summary>
    public DateTimeOffset SinceUtc { get; }
    /// <summary><see cref="SinceUtc"/> + 72 hours: the first check-in after this stops the SDK on this computer.</summary>
    public DateTimeOffset StopsAfterUtc { get; }
}

/// <summary>
/// A Film Sense license, and this computer's licensing. The SDK needs a valid license file on the computer: run
/// <c>filmsense license activate</c> (or <see cref="ActivateAsync"/>) once with the license key, or, on a computer without
/// internet, save a request file (<see cref="WriteRequest"/>), upload it in the Film Sense customer portal and install the
/// license file you get back (<see cref="Install"/>). A license file (".fslic") is signed by Film Sense and checked
/// offline: after activation the SDK never needs the internet, and a computer that blocks Film Sense keeps working. While
/// it is online, the SDK checks in at most once a day in the background, without waiting for it.
/// <para>Without a valid license only this License API works: every other SDK call throws <see cref="LicenseException"/>
/// "FS SDK is not activated on this computer; run filmsense license activate." <see cref="All"/>,
/// <see cref="EnsureValidHere"/> and <c>filmsense license status</c> say why a license file present here isn't valid.</para>
/// <para>The SDK decides once per process: after a valid license is found, the SDK keeps working for the life of the
/// process, even if the license stops being valid meanwhile (the next start notices). While none is found, it looks again
/// at most once a minute, and at once after <see cref="Install"/> or <see cref="ActivateAsync"/>.</para>
/// </summary>
public sealed class License
{
    /// <summary>The format of the first Film Sense license files (internal development licenses). License files from the
    /// license server have the format FilmSense-License-2; <see cref="SupportedFormats"/> lists what this build reads.</summary>
    public const string Format = "FilmSense-License-1";

    private License(CoreLicensing.LicenseCandidate candidate) => Candidate = candidate;

    internal CoreLicensing.LicenseCandidate Candidate { get; }
    private CoreLicensing.LicenseTerms Terms => Candidate.Terms!;

    /// <summary>The license number ("FSL-20261103-7K2Q9D"), shown in the customer portal.</summary>
    public string Id => Terms.Id;
    /// <summary>Who the license is for.</summary>
    public string Licensee => Terms.Licensee;
    /// <summary>"" for license files from the license server (one license covers FS Studio, the SDK and AI fit); the
    /// product a FilmSense-License-1 file names.</summary>
    public string Product => Terms.Product;
    /// <summary>The features the license file lists ("ai", "sdk", "studio"). Any valid license unlocks everything.</summary>
    public IReadOnlyList<string> Features => Terms.Features;
    /// <summary>A white-label license: the "Powered by Film Sense" badge and file stamp may be left out.</summary>
    public bool WhiteLabel => Terms.WhiteLabel;
    /// <summary>The day it was issued (UTC).</summary>
    public DateOnly Issued => Terms.Issued;
    /// <summary>The last valid day (UTC); null for a license with no end date.</summary>
    public DateOnly? Expires => Terms.Expires is { } day && day != DateOnly.MaxValue ? day : null;
    /// <summary>The computer it is bound to (<see cref="MachineIdentity"/>); for a FilmSense-License-1 file, empty means
    /// any computer.</summary>
    public IReadOnlyList<string> Machines => Terms.Machines;
    /// <summary>The activation the license file belongs to (one per computer); null for a FilmSense-License-1 file.</summary>
    public string? ActivationId => Terms.ActivationId;

    /// <summary>Whether the license file lists <paramref name="feature"/>. Informational: any valid license unlocks
    /// everything.</summary>
    public bool HasFeature(string feature) => Terms.HasFeature(feature);

    public override string ToString() => Id;

    // ---- this process's license ------------------------------------------------------------------------------------

    // the process's licensing (shared with the SDK's Guard, the CLI and the native library); the first License API call
    // also starts the background check-in (spec §8.8)
    private static CoreLicensing.LicensingProcess Process
    {
        get
        {
            var process = CoreLicensing.LicensingProcess.Get(FilmSenseSdk.LicensingVersion);
            process.StartBackground();
            return process;
        }
    }

    /// <summary>The formats of license file this build reads: FilmSense-License-2 (and FilmSense-License-1 in development
    /// builds).</summary>
    public static IReadOnlyList<string> SupportedFormats { get; } = CoreLicensing.LicenseTrust.KeySet == "dev"
        ? [CoreLicensing.LicenseFormats.License2, CoreLicensing.LicenseFormats.License1]
        : [CoreLicensing.LicenseFormats.License2];

    /// <summary>The license in use: the one passed to <see cref="Use"/>, else the first valid license file found here (see
    /// <see cref="SearchLocations"/>). Null when there is none.</summary>
    /// <remarks>Once a license is found it stays in use for the life of the process. While none is found, the search is
    /// repeated at most once a minute, and at once after <see cref="Install"/> or <see cref="ActivateAsync"/>.</remarks>
    public static License? Current => Process.Decide().InUse is { } candidate ? Wrap(candidate) : null;

    /// <summary>Every license file found here that Film Sense signed, valid on this computer or not, in search order
    /// (<see cref="EnsureValidHere"/> says why one isn't valid).</summary>
    public static IReadOnlyList<License> All =>
        Process.Entitlements.Status().Files.Where(f => f.Terms != null).Select(f => Wrap(f.Candidate)).ToList();

    /// <summary>Where the SDK looks for license files, in order: this user's license folder, the folder for all users of
    /// this computer, then the places earlier versions read (license.fslic in the user's and the computer's FilmSense
    /// folder, next to the program). The FILMSENSE_LICENSE environment variable (a path or the license text) is read
    /// before those last places.</summary>
    public static IReadOnlyList<string> SearchLocations => Process.SearchLocations;

    /// <summary>Uses the license in <paramref name="pathOrText"/> (a .fslic path or its text) for this process, without
    /// installing it; throws <see cref="LicenseException"/> when it is not valid here.</summary>
    public static License Use(string pathOrText)
    {
        var process = Process;
        var license = Load(pathOrText);
        license.EnsureValidHere();
        process.Use(license.Candidate);
        return license;
    }

    /// <summary>The license in use; throws <see cref="LicenseException"/> ("FS SDK is not activated on this computer; run
    /// filmsense license activate.") when there is none. Any valid license unlocks every feature: <paramref name="feature"/>
    /// stays for source compatibility.</summary>
    public static License Require(string feature = "sdk") =>
        Current ?? throw new LicenseException(CoreLicensing.Entitlements.SdkNotActivatedMessage);

    // ---- reading and checking --------------------------------------------------------------------------------------

    /// <summary>Reads and verifies a license file (a path, or its text): it must be signed by Film Sense with a key this
    /// build knows. It isn't checked against this computer; see <see cref="EnsureValidHere"/>.</summary>
    public static License Load(string pathOrText)
    {
        ArgumentNullException.ThrowIfNull(pathOrText);
        _ = Process;
        string? path = pathOrText.TrimStart().StartsWith('{') ? null : pathOrText;
        string text = path is null ? pathOrText : ReadFile(path);
        try
        {
            var terms = CoreLicensing.LicenseTerms.Read(text);
            return new License(new CoreLicensing.LicenseCandidate
            {
                Path = path is null ? "" : Path.GetFullPath(path),
                Location = CoreLicensing.LicenseLocation.Environment,
                Terms = terms,
            });
        }
        catch (CoreLicensing.LicenseException ex) { throw new LicenseException(ex.Message); }
    }

    // a license file, read up to 64 KiB: a larger file (a big file picked by mistake) is damaged, read without loading it
    private static string ReadFile(string path)
    {
        if (!File.Exists(path)) throw new LicenseException($"License file not found: {path}");
        byte[]? bytes = CoreLicensing.AtomicFile.ReadCapped(path, CoreLicensing.LicenseStore.MaxLicenseFileBytes, out string? error, out bool tooLarge);
        if (error != null) throw new LicenseException(error);
        if (bytes is null || tooLarge) throw new LicenseException(CoreLicensing.LicenseException.Damaged().Message);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new LicenseException(CoreLicensing.LicenseException.Damaged().Message); }
    }

    /// <summary>Throws <see cref="LicenseException"/> when this license can't be used on this computer: deactivated here,
    /// no longer on the license, revoked, turned off, ended, past its last day, or for another computer.</summary>
    public void EnsureValidHere()
    {
        var store = Process.Store;
        if (store.Check(Candidate, store.Snapshot()) is { } refusal) throw new LicenseException(refusal.Message);
    }

    // ---- this computer's licensing ---------------------------------------------------------------------------------

    /// <summary>This computer's check record: its last successful check-in with Film Sense, its last attempt, and why
    /// that attempt failed (null after a success).</summary>
    public static LicenseCheckIn LastCheckIn
    {
        get
        {
            var store = Process.Store;
            var record = store.Machine().M1 is { } m1 ? store.ReadState(m1).Check : CoreLicensing.CheckRecord.None;
            return new LicenseCheckIn(record.LastSuccessUtc, record.LastAttemptUtc, CoreLicensing.CheckInReport.ErrorText(record.Error));
        }
    }

    /// <summary>This computer's notice, null when there is none: shown while every valid license file here has one (after
    /// a removal in the customer portal, or a license turned off, ended or revoked). Programs can warn with its
    /// <see cref="LicenseNotice.Message"/>.</summary>
    public static LicenseNotice? Notice =>
        Process.Entitlements.Status().Notice is { } n
            ? new LicenseNotice(n.Status, n.Message(CoreLicensing.ComputerNotice.Sdk, TimeZoneInfo.Local), n.SinceUtc, n.StopsAfterUtc)
            : null;

    /// <summary>Raised after a license file was installed or removed, a check-in answer was applied, a notice changed, or
    /// this computer was deactivated (on the thread that made the change).</summary>
    public static event EventHandler? Changed;

    // the engine's changes reach Changed from the first use of this type on (the process's store raises them)
    private static readonly bool ChangesHooked = HookChanges();

    private static bool HookChanges()
    {
        CoreLicensing.LicensingProcess.Changed += (_, _) => Changed?.Invoke(null, EventArgs.Empty);
        return true;
    }

    // ---- activating, installing, deactivating ----------------------------------------------------------------------

    /// <summary>Installs a license file (a .fslic path, or its text) for this user, or with <paramref name="machineWide"/>
    /// for all users of this computer (needs administrator rights): the file you get from the customer portal for a
    /// request file. It must be for this computer. Throws <see cref="LicenseException"/> with the reason when it can't be
    /// installed.</summary>
    public static License Install(string pathOrText, bool machineWide = false)
    {
        ArgumentNullException.ThrowIfNull(pathOrText);
        var process = Process;
        var result = process.Files.Import(pathOrText, machineWide);
        if (!result.Ok) throw new LicenseException(result.Message ?? CoreLicensing.FileLock.BusyMessage);
        process.SearchAgainNow();
        var given = Load(pathOrText);
        return (given.ActivationId is { } id ? Installed(process, id) : null) ?? given;
    }

    /// <summary>Activates this computer with a license key (needs the internet once; waits up to 30 s). <paramref name="label"/>
    /// is the computer's name in the customer portal (optional). Throws <see cref="LicenseException"/> with one sentence
    /// when it fails (a key that isn't valid, no seats left, no connection, ...).</summary>
    public static async Task<License> ActivateAsync(string key, string? label = null, CancellationToken cancellationToken = default)
    {
        var process = Process;
        var result = await process.Client.ActivateAsync(key, label, cancellationToken).ConfigureAwait(false);
        if (!result.Ok) throw new LicenseException(result.Message ?? CoreLicensing.FileLock.BusyMessage);
        process.SearchAgainNow();
        return (result.ActivationId is { } id ? Installed(process, id) : null)
               ?? (result.Path is { } path ? Load(path) : throw new LicenseException(CoreLicensing.FileLock.BusyMessage));
    }

    /// <summary>Checks in with Film Sense now (waits up to 30 s), first sending any deactivation not sent yet, and returns
    /// this computer's check record afterwards. A check-in that fails changes nothing; <see cref="LicenseCheckIn.Error"/>
    /// says why.</summary>
    public static async Task<LicenseCheckIn> CheckInAsync(CancellationToken cancellationToken = default)
    {
        var process = Process;
        var (outcome, _) = await process.CheckInNowAsync(cancellationToken).ConfigureAwait(false);
        var record = LastCheckIn;
        return outcome.Run is CoreLicensing.CheckInRun.Off or CoreLicensing.CheckInRun.NoUserFolder && outcome.Message is { } why
            ? new LicenseCheckIn(record.SuccessUtc, record.AttemptUtc, why)
            : record;
    }

    /// <summary>Deactivates this computer's license <paramref name="number"/> (null: the one license this computer holds)
    /// and tells Film Sense, so its seat is free (waits up to 30 s). Returns the sentence to show whenever this computer is
    /// deactivated: "This computer is deactivated." when Film Sense has it; when Film Sense couldn't be told yet, that the
    /// SDK keeps trying (the deactivation is sent the next time the SDK runs online; <see cref="WriteDeactivationFile"/>
    /// saves it for the customer portal); when Film Sense refused it for good, the sentence that says to upload the
    /// deactivation file in the customer portal (or to ask the license manager to remove this computer). Throws
    /// <see cref="LicenseException"/> only when nothing was deactivated (nothing is left to send then). The SDK keeps
    /// working in this process. Unlike the native fs_license_deactivate, which returns 0 after a refusal for good, this
    /// never throws once the computer is deactivated.</summary>
    public static async Task<string> DeactivateAsync(string? number = null, CancellationToken cancellationToken = default)
    {
        var result = await Process.Client.DeactivateAsync(number, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == CoreLicensing.DeactivationOutcome.Refused)
            throw new LicenseException(result.Message ?? CoreLicensing.FileLock.BusyMessage);
        return result.Message ?? CoreLicensing.LicensingTexts.Deactivated;
    }

    /// <summary>Saves a request file for activating this computer without internet: upload it in the customer portal
    /// (Licenses, Computers without internet) and install the license file you get back with <see cref="Install"/>.
    /// <paramref name="label"/> is the computer's name in the portal (optional). Returns the file's full path; throws
    /// <see cref="LicenseException"/> when this computer can't be activated this way.</summary>
    public static string WriteRequest(string path, string? label = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var result = Process.Files.WriteRequest(path, label);
        if (!result.Ok) throw new LicenseException(result.Message ?? CoreLicensing.FileLock.BusyMessage);
        return result.Path!;
    }

    /// <summary>Deactivates this computer's license <paramref name="number"/> (null: the one license this computer holds)
    /// without internet and saves the deactivation file to <paramref name="path"/>: upload it in the customer portal to free
    /// the seat (it is also sent the next time the SDK runs online). For a license already deactivated here, saves the
    /// same file again. Returns the file's full path; throws <see cref="LicenseException"/> when it can't.</summary>
    public static string WriteDeactivationFile(string? number, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var result = Process.Files.WriteDeactivationFile(number, path);
        if (!result.Ok) throw new LicenseException(result.Message ?? CoreLicensing.FileLock.BusyMessage);
        return result.Path!;
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    // one License object per file found (Current returns the same object for the life of the process)
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreLicensing.LicenseCandidate, License> Wrapped = new();

    private static License Wrap(CoreLicensing.LicenseCandidate candidate) => Wrapped.GetValue(candidate, c => new License(c));

    // the newest installed file of an activation (after an install or an activation)
    private static License? Installed(CoreLicensing.LicensingProcess process, string activationId) =>
        process.Entitlements.Status().Files
            .Where(f => f.Terms?.ActivationId == activationId && f.Candidate.Location != CoreLicensing.LicenseLocation.Environment)
            .OrderByDescending(f => f.Terms!.IssuedAt)
            .Select(f => Wrap(f.Candidate))
            .FirstOrDefault();
}
