using System.Globalization;

namespace FilmSense.Licensing;

/// <summary>One license file in a status: what it is, and its refusal now (null when it is valid here).</summary>
internal sealed record LicenseFileStatus(LicenseCandidate Candidate, LicenseException? Refusal)
{
    public bool Valid => Refusal == null;
    public LicenseTerms? Terms => Candidate.Terms;
}

/// <summary>
/// Why this computer isn't licensed (licensing spec §8.12a), so the start-up screen is picked from <see cref="Reason"/>
/// alone: the refusal of the file that decides it; or, with no file, how a license last left this computer (lastStop:
/// deactivated, removed or revoked); or no file at all (<see cref="Reason"/> null).
/// </summary>
internal sealed record NotLicensedReason(LicenseFailure? Reason, string Message, string? Path, LastStop? LastStop)
{
    /// <summary>No license file and no lastStop: "FS Studio is not activated on this computer."</summary>
    public bool NoFile => Reason is null;
}

/// <summary>This computer's notice (licensing spec §8.6a): an activation's running notice, shown only while every valid
/// file bound here has one, and then the one that stops last.</summary>
internal sealed record ComputerNotice(string ActivationId, string LicenseNumber, string Status, DateTimeOffset SinceUtc, DateTimeOffset StopsAfterUtc)
{
    /// <summary>The app names the notice sentences use: FS Studio's, and the SDK's (spec §8.1: "the FS SDK" in place of
    /// "FS Studio").</summary>
    public const string Studio = "FS Studio", Sdk = "the FS SDK";

    /// <summary>The notice sentence of spec §8.12, for example "This license was turned off; FS Studio stops on this
    /// computer after Nov 19, 2026.": the date is the local date of <see cref="StopsAfterUtc"/> in
    /// <paramref name="zone"/> (the caller passes TimeZoneInfo.Local).</summary>
    public string Message(string app, TimeZoneInfo zone)
    {
        DateTimeOffset local;
        try { local = TimeZoneInfo.ConvertTime(StopsAfterUtc, zone); }
        catch (ArgumentException) { local = StopsAfterUtc; }   // past 9999-12-31 in that zone: the UTC date
        string date = local.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        return Status switch
        {
            CheckInStatus.Removed => $"This computer is no longer on this license; {app} stops on it after {date}.",
            CheckInStatus.Suspended => $"This license was turned off; {app} stops on this computer after {date}.",
            CheckInStatus.Expired => $"This license has ended; {app} stops on this computer after {date}.",
            _ => $"This license was revoked; {app} stops on this computer after {date}.",
        };
    }
}

/// <summary>A timed license's term warning (licensing spec §8.12): shown from 30 days before the last day, raised again at
/// 14 and 7 (<see cref="Threshold"/>), from the latest expires among the valid files, so a valid perpetual file means no
/// warning.</summary>
internal sealed record TermWarning(DateOnly LastDay, int DaysLeft, bool Trial, int Threshold)
{
    /// <summary>"Your trial ends in 7 days." or "Your license ends in 7 days." ("in 1 day" and "today" at the end).</summary>
    public string Message
    {
        get
        {
            string what = Trial ? "trial" : "license";
            return DaysLeft switch
            {
                0 => $"Your {what} ends today.",
                1 => $"Your {what} ends in 1 day.",
                _ => $"Your {what} ends in {DaysLeft} days.",
            };
        }
    }
}

/// <summary>This computer's licensing now (licensing spec §8.7): licensed or not; the reason when not (§8.12a); the
/// computer's notice (§8.6a); the term warning (§8.12); every license file with its refusal; and the store's problems
/// (unreadable or damaged files, the read-only user folder), for Copy details.</summary>
internal sealed record LicensingStatus(
    bool Licensed,
    bool WhiteLabel,
    IReadOnlyList<LicenseFileStatus> Files,
    NotLicensedReason? Reason,
    ComputerNotice? Notice,
    TermWarning? TermWarning,
    MachineSnapshot Machine,
    IReadOnlyList<string> Problems,
    string? UserRootProblem)
{
    /// <summary>Any valid file grants every feature (spec §2): the files' features are checked only for shape.</summary>
    public bool Has(string feature) => Licensed;
}

/// <summary>What a program decides at start (licensing spec §8.12b–c): open when licensed; also open, with
/// <see cref="PassedOnFault"/>, when the license check failed with an unexpected exception (a bug, not a refusal) on a
/// computer licensed at a start within the last 30 days; otherwise not.</summary>
internal sealed record StartDecision(bool Open, bool Licensed, bool PassedOnFault, Exception? Fault, LicensingStatus? Status, DateTimeOffset? LastLicensedUtc);

/// <summary>
/// What this computer may do (licensing spec §8.7), from its license store:
/// <list type="bullet">
/// <item>licensed when any license file is valid here (all of §8.3); <see cref="Has"/> is then true for every feature,
/// and <see cref="WhiteLabel"/> is true when any valid file has whiteLabel;</item>
/// <item>validity is decided again at every call against the current clock (time passing, a corrected clock, a new mark
/// or a new tombstone count at once); only reading and verifying files is cached (by path, size and last-write time),
/// the folders are looked at again at most every 2 s and at once after the store's own writes;</item>
/// <item>notices refuse nothing: a file with a notice running stays valid;</item>
/// <item><see cref="DecideAtStart"/> is the start-up decision of FS Studio's gate and the SDK's Guard, made once per
/// process (§8.12b); a bug in the license check never locks out a recently licensed computer (§8.12c).</item>
/// </list>
/// </summary>
internal sealed class Entitlements
{
    /// <summary>The SDK's refusal without a license (spec §2, §8.1).</summary>
    public const string SdkNotActivatedMessage = "FS SDK is not activated on this computer; run filmsense license activate.";

    /// <summary>How long a start that found a valid license keeps a computer open through a licensing fault (spec §8.12c).</summary>
    public static readonly TimeSpan FaultGrace = TimeSpan.FromDays(30);

    /// <summary>The term warnings start this many days before a timed license's last day.</summary>
    public const int TermWarningDays = 30;

    public Entitlements(LicenseStore store)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Store.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    public LicenseStore Store { get; }

    /// <summary>Raised after an install, a removal, an applied check-in answer or a notice change made through the store.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether a valid license is on this computer now.</summary>
    public bool Licensed => Status().Licensed;

    /// <summary>True for every feature while licensed (spec §2, §8.7).</summary>
    public bool Has(string feature) => Status().Licensed;

    /// <summary>Whether any valid file turns off the SDK's attribution.</summary>
    public bool WhiteLabel => Status().WhiteLabel;

    /// <summary>This computer's licensing now. File problems never throw; an unexpected exception (a bug) does, and
    /// <see cref="DecideAtStart"/> handles it.</summary>
    public LicensingStatus Status()
    {
        var snapshot = Store.Snapshot();
        var files = snapshot.Candidates.Select(c => new LicenseFileStatus(c, Store.Check(c, snapshot))).ToList();
        var valid = files.Where(f => f.Valid).ToList();
        bool licensed = valid.Count > 0;
        var today = DateOnly.FromDateTime(Store.Options.Clock.GetUtcNow().UtcDateTime);
        return new LicensingStatus(
            licensed,
            valid.Any(f => f.Terms!.WhiteLabel),
            files,
            licensed ? null : ReasonFor(files, snapshot),
            licensed ? NoticeFor(valid, snapshot.State) : null,
            licensed ? TermFor(valid, today) : null,
            snapshot.Machine,
            snapshot.Problems,
            Store.UserRootProblem);
    }

    /// <summary>
    /// The start-up decision (spec §8.12b–c), never throwing: licensed opens, and records the start (savedMachineId, and
    /// lastLicensedUtc at most once an hour). An unexpected exception in the license check opens anyway when lastLicensedUtc
    /// is within the last 30 days (read without the code that failed), and otherwise doesn't; the caller logs
    /// <see cref="StartDecision.Fault"/> and shows its own texts (the SDK: <see cref="SdkNotActivatedMessage"/>).
    /// </summary>
    public StartDecision DecideAtStart()
    {
        try
        {
            var status = Status();
            try { Store.RecordStart(status.Licensed); }
            catch (Exception) { /* recording the start is best effort; it never changes the decision */ }
            return new StartDecision(status.Licensed, status.Licensed, false, null, status, null);
        }
        catch (Exception ex)
        {
            DateTimeOffset? last = null;
            try { last = Store.ReadLastLicensedUtcSafely(); }
            catch (Exception) { /* unknown: not recently licensed */ }
            bool recent = false;
            try { recent = last is { } t && (Store.Options.Clock.GetUtcNow() - t).Duration() <= FaultGrace; }
            catch (Exception) { /* a clock that throws: not recent */ }
            return new StartDecision(recent, false, recent, ex, null, last);
        }
    }

    // spec §8.12a: with files, the refusal of the newest verified file (latest issuedAt) that lists this computer's m1;
    // else of the newest verified file; else of the first file found. With none, lastStop; else no file
    private static NotLicensedReason ReasonFor(List<LicenseFileStatus> files, StoreSnapshot snapshot)
    {
        if (files.Count > 0)
        {
            var verified = files.Where(f => f.Terms != null).ToList();
            var pick = verified.Where(f => ListsThisComputer(f.Terms!, snapshot.Machine)).MaxBy(f => f.Candidate.IssuedOrder)
                       ?? verified.MaxBy(f => f.Candidate.IssuedOrder)
                       ?? files[0];
            var refusal = pick.Refusal ?? LicenseException.Damaged();
            return new NotLicensedReason(refusal.Reason, refusal.Message, pick.Candidate.Path, null);
        }
        if (snapshot.State.LastStop is { } stop)
        {
            LicenseException? why = stop.Status switch
            {
                "deactivated" => LicenseException.Deactivated(stop.LicenseNumber),
                CheckInStatus.Removed => LicenseException.Removed(stop.LicenseNumber),
                CheckInStatus.Revoked => LicenseException.Revoked(stop.LicenseNumber),
                _ => null,
            };
            if (why != null) return new NotLicensedReason(why.Reason, why.Message, null, stop);
        }
        return new NotLicensedReason(null, "No license file was found on this computer.", null, null);
    }

    private static bool ListsThisComputer(LicenseTerms terms, MachineSnapshot machine) => terms.IsV1
        ? terms.Machines.Count == 0 || new[] { machine.M1, machine.LegacyId }.Any(id => id != null && terms.Machines.Contains(id, StringComparer.OrdinalIgnoreCase))
        : machine.M1 != null && terms.Machines.Contains(machine.M1, StringComparer.Ordinal);

    // spec §8.6a: only while every valid file bound here has a notice running; then the one that stops last
    private static ComputerNotice? NoticeFor(List<LicenseFileStatus> valid, LicenseState state)
    {
        var notices = new List<ComputerNotice>();
        foreach (var f in valid)
        {
            if (f.Terms is not { ActivationId: { } id } terms || !state.Activations.TryGetValue(id, out var entry) || entry.Notice is not { } n)
                return null;
            notices.Add(new ComputerNotice(id, terms.Id, n.Status, n.SinceUtc, n.StopsAfterUtc));
        }
        return notices.MaxBy(n => n.StopsAfterUtc);
    }

    // spec §8.12: the latest expires among the valid files; perpetual (9999-12-31, or a v1 file without an end) means none
    private static TermWarning? TermFor(List<LicenseFileStatus> valid, DateOnly today)
    {
        var latest = valid.Select(f => f.Terms!).OrderByDescending(t => t.Expires ?? DateOnly.MaxValue).ThenBy(t => t.Trial).First();
        var lastDay = latest.Expires ?? DateOnly.MaxValue;
        if (lastDay == DateOnly.MaxValue) return null;
        int days = lastDay.DayNumber - today.DayNumber;
        if (days is < 0 or > TermWarningDays) return null;
        return new TermWarning(lastDay, days, latest.Trial, days <= 7 ? 7 : days <= 14 ? 14 : 30);
    }
}
