using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense selftest --root &lt;dir&gt; [--fail-at write|flush|tombstone|move|state]</c> (licensing spec §10 step 7): the
/// license store, state, tombstones, notices, entitlements and h1, run on the product's code in a fresh folder under
/// &lt;dir&gt; (never the real store), with throwaway in-memory keys and a clock the tests move by hand. Check-in answers are
/// fed to the store as verified answers; nothing touches the network. The selftest sets FILMSENSE_HOME to its folder and
/// FILMSENSE_LICENSE_OFFLINE=1 for itself and the writer processes it starts, deletes the folder when every check passes
/// and keeps it otherwise. Exit code 1 on any failure.
/// <para><c>--fail-at &lt;point&gt;</c> runs only the interrupted-write checks, for that point ("state" fails the saves of
/// the state file: an install's first save, and its last one alone). <c>--writer</c> is the selftest's own writer process
/// (the concurrency checks start eight).</para>
/// </summary>
internal static class SelfTest
{
    private const string Number = "FSL-20261201-K7Q4MX", Number2 = "FSL-20261201-W2HT9P";
    private const string A1 = "cmselftest00000000000001", A2 = "cmselftest00000000000002", B1 = "cmselftest00000000000003";
    private const string NoEnd = "9999-12-31", Host = "SELFTEST-PC", Nonce = "AAECAwQFBgcICQoLDA0ODw";
    private const string H1 = "FS-0123456789ABCDEF0123", OtherH1 = "FS-FFEEDDCCBBAA99887766";
    private const int Writers = 8, WritesPerWriter = 20;
    private static readonly string[] InterruptPoints = ["write", "flush", "tombstone", "move", "state"];
    private static readonly string M1 = MachineIdentity.FromRaw("SELFTEST-PC-1"), OtherM1 = MachineIdentity.FromRaw("SELFTEST-PC-2");
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    /// <summary>The last instant a licensing time can name: a serverTime from a server clock that is far off.</summary>
    private static readonly DateTimeOffset EndOfTime = new(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1), Day = TimeSpan.FromDays(1), Notice = TimeSpan.FromHours(72);

    private static int _pass, _fail;
    private static string _run = "";
    private static readonly ECDsa Prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDsa Rogue = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>A computer as the store sees it.</summary>
    private sealed record Computer(string M1, string? H1, string Host);
    private static readonly Computer ThisPc = new(M1, H1, Host);

    /// <summary>A clock moved by hand. Its timestamps only ever grow (by at least 3 s per move), so the store looks at its
    /// files again after every move, as it would after 2 s of real time.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private long _ticks;
        public DateTimeOffset Now => _now;
        public void Set(DateTimeOffset t)
        {
            _ticks += Math.Abs((t - _now).Ticks) + 3 * TimeSpan.TicksPerSecond;
            _now = t;
        }
        public void Advance(TimeSpan by) => Set(_now + by);
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    // ---- entry points ---------------------------------------------------------------------------------------------------

    public static int Run(string root, string? failAt)
    {
        if (failAt != null && !InterruptPoints.Contains(failAt))
        {
            Console.Error.WriteLine("selftest: --fail-at is write, flush, tombstone, move or state.");
            return 2;
        }
        string full = Path.GetFullPath(root);
        string real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".filmsense"));
        if (IsInside(full, real))
        {
            Console.Error.WriteLine($"selftest: {full} is inside the real license store ({real}); give it a temporary folder.");
            return 2;
        }
        _run = Path.Combine(full, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}");
        Directory.CreateDirectory(_run);
        // nothing the selftest starts may reach the real store or the network
        Environment.SetEnvironmentVariable("FILMSENSE_HOME", _run);
        Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_OFFLINE", "1");
        Environment.SetEnvironmentVariable("FILMSENSE_LICENSE", null);
        var watch = Stopwatch.StartNew();
        Console.WriteLine($"selftest: {LicenseTrust.BuildMarker}, folder {_run}, throwaway keys only, no network");

        using (LicenseTrust.UseForTesting([TrustedKey.Production("t-prod", Convert.ToBase64String(Prod.ExportSubjectPublicKeyInfo()))]))
        {
            if (failAt != null) Group("interrupted writes", () => Interrupted([failAt]));
            else
            {
                Group("store folders", StoreFolders);
                Group("install and remove", InstallAndRemove);
                Group("newer files", NewerFilesWin);
                Group("tombstone lifts", Lifts);
                Group("restored files", RestoredFilesRefused);
                Group("tombstones never pruned", TombstonesNeverPruned);
                Group("tombstone copies (the registry's, simulated)", TombstoneCopies);
                Group("notices", Notices);
                Group("time passing", TimePassing);
                Group("concurrency", Concurrency);
                Group("machine-wide store", MachineWide);
                Group("hardware id", HardwareIds);
                Group("shared homes", SharedHomes);
                Group("interrupted writes", () => Interrupted(InterruptPoints));
                Group("damaged files", DamagedFiles);
                Group("numbers out of range", OutOfRangeNumbers);
                Group("a missing state file, and leftover temps", MissingState);
                Group("files held by other programs", HeldFiles);
                Group("stale pending deactivations", StaleDeactivations);
                Group("deactivations that stopped after their first step", UnfinishedDeactivations);
                Group("a backup state copy that can't be read", UnreadableBackup);
                Group("readers while another process saves the state", ReadersDuringWrites);
                Group("tombstone stamps when clocks disagree", Stamps);
                Group("retiring a stranded file", RetireStranded);
                Group("machine-wide tombstones in a folder that isn't safe", UnsafeMachineTombstones);
                Group("files a newer version wrote", NewerFiles);
                Group("legacy file with a deny ACL", LegacyDenyAcl);
                Group("licensing faults", LicensingFaults);
            }
        }

        Console.WriteLine($"selftest: {_pass} passed, {_fail} failed ({watch.Elapsed.TotalSeconds:0.0} s)");
        if (_fail == 0)
        {
            try { Directory.Delete(_run, recursive: true); }
            catch (Exception ex) { Console.WriteLine($"selftest: couldn't delete {_run}: {ex.Message}"); }
        }
        else Console.WriteLine($"selftest: kept {_run} for inspection");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>One writer process of the concurrency checks: <paramref name="count"/> state changes and tombstones under
    /// the writer lock, on <paramref name="root"/>, as this computer.</summary>
    public static int Writer(string root, int index, int count)
    {
        var store = Store(root, TimeProvider.System);
        for (int k = 0; k < count; k++)
        {
            string id = $"w{index}-{k}";
            var a = store.UpdateState(s =>
            {
                s.DeactivationKeys[id] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                return true;
            });
            var b = store.WriteTombstone(id, Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
            if (!a.Ok || !b.Ok)
            {
                Console.Error.WriteLine($"writer {index}: {a.Message ?? b.Message}");
                return 1;
            }
        }
        return 0;
    }

    // ---- install, remove, tombstones --------------------------------------------------------------------------------

    // the product's own folders under FILMSENSE_HOME (the selftest set it to its folder): only the options are looked at,
    // nothing is loaded, so the real machine-wide and legacy places are never read
    private static void StoreFolders()
    {
        var o = LicenseStoreOptions.ForThisComputer();
        Check("FILMSENSE_HOME gives licenses/ and state/ under it, and no registry copies of the tombstones",
              o.UserRoot == _run && o.UserLicensesDir == Path.Combine(_run, "licenses") && o.UserStateDir == Path.Combine(_run, "state") &&
              o.UserMirror == null && o.MachineMirror == null && o.EnvironmentLicense == null,
              $"{o.UserLicensesDir}, {o.UserStateDir}, mirrors {(o.UserMirror == null ? "none" : "set")}");
        Check("the machine-wide folders and the legacy license.fslic places are absolute paths",
              Path.IsPathFullyQualified(o.MachineLicensesDir ?? "") && Path.IsPathFullyQualified(o.MachineStateDir ?? "") &&
              o.LegacyFiles.Count >= 2 && o.LegacyFiles.All(f => Path.IsPathFullyQualified(f) && Path.GetFileName(f) == "license.fslic"));
    }

    private static void InstallAndRemove()
    {
        string root = NewRoot("install-remove");
        var clock = new ManualClock(T0);
        var store = Store(root, clock);
        var ent = new Entitlements(store);
        int changes = 0;
        ent.Changed += (_, _) => changes++;
        Check("nothing installed: not licensed, and the reason is \"no file\"", ent.Status() is { Licensed: false, Reason.NoFile: true });

        var r = store.Install(License());
        Check("install: a valid file goes in this user's folder as {id}.{activationId}.fslic",
              r is { Ok: true, Installed: true, Validity: null } && Path.GetFileName(r.Path) == $"{Number}.{A1}.fslic" && File.Exists(r.Path), r.Message ?? "");
        Check("the state folder has owner-only permissions", OwnerOnly(Path.Combine(root, "state")));
        int afterInstall = changes;
        var ignored = store.ApplyAnswer(Answer(A2, CheckInStatus.Removed, clock.Now));
        int afterIgnored = changes;
        store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
        Check("Changed is raised after an install and an applied answer, not for an ignored one",
              afterInstall == 1 && ignored is { Applied: false } && afterIgnored == 1 && changes == 2, $"{afterInstall}, {afterIgnored}, {changes}");
        Check("any valid file licenses the computer, and Has is true for every feature (the file's own list doesn't matter)",
              ent.Status() is { Licensed: true, WhiteLabel: false } && new[] { "ai", "sdk", "studio", "analysis", "future-feature" }.All(ent.Has));
        var white = store.Install(License(A2, number: Number2, whiteLabel: true, features: ["sdk"]));
        Check("WhiteLabel when any valid file has it", white.Installed && ent.WhiteLabel && ent.Has("ai"));
        var removed = store.Remove(Number2, out int count);
        Check("remove: deletes this user's files of that license; WhiteLabel goes with them", removed.Ok && count == 1 && !ent.WhiteLabel && ent.Licensed);
        store.Remove(Number, out count);
        Check("remove writes no tombstone and no lastStop: the reason is \"no file\" again",
              count == 1 && ent.Status() is { Licensed: false, Reason.NoFile: true } && Files(Path.Combine(root, "state", "tombstones")).Length == 0);

        var other = store.Install(License(m1: OtherM1));
        Check("install: a file for another computer is refused with its text, and nothing is written",
              other is { Installed: false, Refusal.Reason: LicenseFailure.OtherComputer } && Files(Path.Combine(root, "licenses"), "*.fslic").Length == 0, other.Message ?? "");
        Check("install: text that isn't a license file is refused as damaged", store.Install("not a license") is { Installed: false, Refusal.Reason: LicenseFailure.Damaged });
        Check("install leaves no temp file behind", Files(Path.Combine(root, "licenses"), "*.tmp").Length == 0);
    }

    private static void NewerFilesWin()
    {
        var store = Store(NewRoot("newer-files"), new ManualClock(T0));
        var first = store.Install(License(issuedAt: T0 - Day));
        var older = store.Install(License(issuedAt: T0 - 2 * Day));
        Check("a received file isn't installed when an installed file of its activation has a later issuedAt",
              first.Installed && older is { Ok: true, Installed: false } && IssuedAt(first.Path!) == T0 - Day, older.Message ?? "");
        var newer = store.Install(License(issuedAt: T0));
        Check("a received file with a later issuedAt replaces it", newer.Installed && newer.Path == first.Path && IssuedAt(newer.Path!) == T0);
    }

    private static void Lifts()
    {
        string root = NewRoot("lifts");
        var store = Store(root, new ManualClock(T0));
        var ent = new Entitlements(store);
        var r = store.Install(License(issuedAt: T0 - 2 * Day));
        var t = store.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: true, recordLastStop: true);
        var gone = ent.Status();
        Check("deactivated here: tombstone written, file deleted, the reason comes from lastStop",
              t.Ok && !File.Exists(r.Path) && TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated, LiftedUtc: null } &&
              gone.Reason is { Reason: LicenseFailure.Deactivated, LastStop: not null, Path: null });

        var plain = store.Install(License(issuedAt: T0 - Day));
        var refused = ent.Status();
        Check("an import that answers no pending request doesn't lift the tombstone: the file stays refused by it",
              plain is { Installed: true, Validity.Reason: LicenseFailure.Deactivated } &&
              refused.Reason is { Reason: LicenseFailure.Deactivated, Path: not null } && refused.Reason.Message == $"The license \"{Number}\" was deactivated on this computer.");

        var lifted = store.Install(License(issuedAt: T0), new InstallOptions { LiftTombstone = true, Label = "Lab PC 7" });
        var state = State(root);
        Check("an Activate-1 answer (or an import answering a pending request) lifts that activation's tombstone",
              lifted is { Installed: true, Validity: null } && ent.Licensed && TombstoneOf(root, A1) is { LiftedUtc: not null } &&
              state.LastStop == null && state.Activations[A1].Label == "Lab PC 7");
        Check("a lift keeps the tombstone file (liftedUtc set, never deleted)", File.Exists(Path.Combine(root, "state", "tombstones", A1 + ".json")));
        var again = store.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
        Check("a new tombstone for the activation clears the lift", again.Ok && TombstoneOf(root, A1) is { LiftedUtc: null } && !ent.Licensed);
    }

    private static void RestoredFilesRefused()
    {
        foreach (var (reason, failure, text) in new[]
                 {
                     (TombstoneReason.Deactivated, LicenseFailure.Deactivated, $"The license \"{Number}\" was deactivated on this computer."),
                     (TombstoneReason.Removed, LicenseFailure.Removed, $"This computer is no longer on the license \"{Number}\"; activate it again."),
                     (TombstoneReason.Revoked, LicenseFailure.Revoked, $"The license \"{Number}\" has been revoked."),
                 })
        {
            string root = NewRoot("restored-" + reason.ToString().ToLowerInvariant());
            var store = Store(root, new ManualClock(T0));
            var r = store.Install(License());
            string copy = File.ReadAllText(r.Path!);
            store.WriteTombstone(A1, Number, reason, deleteFiles: true, recordLastStop: true);
            File.WriteAllText(r.Path!, copy);   // the file restored from a backup
            store.Invalidate();
            var status = new Entitlements(store).Status();
            Check($"a restored file is refused by its activation's tombstone ({TombstoneEntry.ReasonName(reason)}), with that reason's text",
                  status.Reason is { } why && why.Reason == failure && why.Message == text && why.Path == r.Path, status.Reason?.Message ?? "licensed");
        }
    }

    private static void TombstonesNeverPruned()
    {
        string root = NewRoot("never-pruned");
        var store = Store(root, new ManualClock(T0));
        var r = store.Install(License());   // a 9999-12-31 file
        string copy = File.ReadAllText(r.Path!);
        store.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: true, recordLastStop: true);
        File.WriteAllText(r.Path!, copy);
        store.Invalidate();
        Check("deactivating a forever file and restoring its .fslic gives \"deactivated\"",
              new Entitlements(store).Status().Reason?.Reason == LicenseFailure.Deactivated);

        var end = Store(root, new ManualClock(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero)));
        var late = new Entitlements(end).Status();
        Check("a tombstone for a 9999-12-31 file survives a load with the clock at 9999-12-31T23:59:59Z",
              late.Reason?.Reason == LicenseFailure.Deactivated && TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated });
        Check("the store records the start at 9999-12-31T23:59:59Z without date overflow", end.RecordStart(licensed: false).Ok);

        const string lone = "cmselftestnofile00000009";
        store.WriteTombstone(lone, Number, TombstoneReason.Removed, deleteFiles: true, recordLastStop: false);
        store.UpdateState(s => { s.Check = s.Check with { Error = "checked" }; return true; });
        store.RecordStart(licensed: true);
        store.Install(License(A2, number: Number2));
        var later = Store(root, new ManualClock(T0 + 3650 * Day));
        Check("a tombstone with no local file is kept, through later writes, loads and ten years",
              TombstoneOf(root, lone) is { Reason: TombstoneReason.Removed } && later.Snapshot().Tombstones.ContainsKey(lone) &&
              later.Snapshot().Tombstones.ContainsKey(A1));
    }

    /// <summary>Tombstone copies kept outside the state folder, in memory here (the product's are the registry's, which
    /// only the store on its default folders uses, so no test touches the real registry).</summary>
    private sealed class MemoryMirror(bool canWrite, Dictionary<string, TombstoneEntry>? shared = null) : ITombstoneMirror
    {
        public Dictionary<string, TombstoneEntry> Entries { get; } = shared ?? new(StringComparer.Ordinal);
        public bool CanWrite { get; } = canWrite;
        public IReadOnlyList<TombstoneEntry> Read() => Entries.Values.ToList();
        public void Write(TombstoneEntry entry) { if (CanWrite) Entries[entry.ActivationId] = entry; }
        public void Delete(string activationId) { if (CanWrite) Entries.Remove(activationId); }
    }

    private static void TombstoneCopies()
    {
        string root = NewRoot("copies-unpackaged");
        var clock = new ManualClock(T0);
        var mirror = new MemoryMirror(canWrite: true);
        var store = Store(root, clock, userMirror: mirror);
        var r = store.Install(License(issuedAt: T0 - 2 * Day));
        string copy = File.ReadAllText(r.Path!);
        store.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: true, recordLastStop: true);
        Directory.Delete(Path.Combine(root, "state"), recursive: true);   // the state folder lost
        File.WriteAllText(r.Path!, copy);                                  // the license file restored
        var lost = new Entitlements(Store(root, clock, userMirror: mirror)).Status();
        Check("an unpackaged process copies each tombstone; the copy refuses a restored file after the state folder was lost",
              mirror.Entries.TryGetValue(A1, out var entry) && entry.Reason == TombstoneReason.Deactivated && lost.Reason?.Reason == LicenseFailure.Deactivated);
        var lifted = Store(root, clock, userMirror: mirror).Install(License(issuedAt: T0 - Day), new InstallOptions { LiftTombstone = true });
        Check("a lift deletes the copy where the process may", lifted is { Installed: true, Validity: null } && !mirror.Entries.ContainsKey(A1));

        string msixRoot = NewRoot("copies-msix");
        var readOnly = new MemoryMirror(canWrite: false);
        readOnly.Entries[A1] = new TombstoneEntry(A1, Number, TombstoneReason.Removed, T0 - Hour, null);   // written earlier by an unpackaged process
        var msix = Store(msixRoot, clock, userMirror: readOnly);
        var before = msix.Install(License(issuedAt: T0 - Day));
        var afterLift = msix.Install(License(issuedAt: T0), new InstallOptions { LiftTombstone = true });
        var status = new Entitlements(msix).Status();
        Check("an app that can't change the copies (MSIX): the copy refuses the file until a lift, which the file records and the copy can't undo",
              before.Validity?.Reason == LicenseFailure.Removed && afterLift is { Installed: true, Validity: null } && status.Licensed &&
              readOnly.Entries.ContainsKey(A1) && TombstoneOf(msixRoot, A1) is { LiftedUtc: not null });
        clock.Advance(Hour);
        msix.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
        Check("a tombstone written after the lift refuses again", new Entitlements(msix).Status().Files.Single().Refusal?.Reason == LicenseFailure.Deactivated);
    }

    // ---- notices (§3.6a, §8.6a) ---------------------------------------------------------------------------------------

    private static void Notices()
    {
        string[] stops = [CheckInStatus.Suspended, CheckInStatus.Expired, CheckInStatus.Removed, CheckInStatus.Revoked];

        foreach (string status in stops)
        {
            var (store, ent, clock, _) = Fresh("notice-start-" + status, A1);
            var r = store.ApplyAnswer(Answer(A1, status, clock.Now));
            var s = ent.Status();
            Check($"\"{status}\" starts a notice, and the notice keeps Has true",
                  r is { Applied: true, Effect: AnswerEffect.NoticeStarted } && s.Licensed && ent.Has("ai") &&
                  s.Notice is { } n && n.Status == status && n.SinceUtc == T0 && n.StopsAfterUtc == T0 + Notice, r.Message ?? "");
        }

        {
            var (store, ent, clock, _) = Fresh("notice-texts", A1);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            var n = ent.Status().Notice!;
            Check("the notice's texts name its date, sinceUtc + 72 h, for FS Studio and the FS SDK",
                  n.Message(ComputerNotice.Studio, TimeZoneInfo.Utc) == "This license was turned off; FS Studio stops on this computer after Dec 4, 2026." &&
                  n.Message(ComputerNotice.Sdk, TimeZoneInfo.Utc) == "This license was turned off; the FS SDK stops on this computer after Dec 4, 2026." &&
                  (n with { Status = CheckInStatus.Removed }).Message(ComputerNotice.Studio, TimeZoneInfo.Utc) == "This computer is no longer on this license; FS Studio stops on it after Dec 4, 2026.",
                  n.Message(ComputerNotice.Studio, TimeZoneInfo.Utc));
        }

        {
            var (store, ent, clock, root) = Fresh("notice-day2", A1);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            clock.Advance(2 * Day);
            var r = store.ApplyAnswer(Answer(A1, CheckInStatus.Revoked, clock.Now));
            clock.Advance(Notice - 2 * Day - TimeSpan.FromSeconds(1));
            var edge = store.ApplyAnswer(Answer(A1, CheckInStatus.Revoked, clock.Now));
            var s = ent.Status();
            Check("a stop answer on day 2 applies nothing: it only replaces the status and keeps the notice's start",
                  r.Effect == AnswerEffect.NoticeUpdated && s.Licensed && s.Notice is { Status: CheckInStatus.Revoked } n && n.SinceUtc == T0 && TombstoneOf(root, A1) == null);
            Check("a stop answer one second before 72 h still applies nothing", edge.Effect == AnswerEffect.NoticeUpdated && File.Exists(LicensePath(root, A1)));
        }

        foreach (string status in stops)
        {
            var (first, _, clock, root) = Fresh("notice-apply-" + status, A1);
            first.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            clock.Advance(Notice);
            var restarted = Store(root, clock);   // a restart: the notice comes from the state file
            var r = restarted.ApplyAnswer(Answer(A1, status, clock.Now));
            var after = Store(root, clock);
            var s1 = new Entitlements(after).Status();
            after.Invalidate();                    // a lost cache: nothing but the files decides
            var s2 = new Entitlements(after).Status();
            bool marks = status is CheckInStatus.Suspended or CheckInStatus.Expired;
            var expected = status switch
            {
                CheckInStatus.Suspended => LicenseFailure.Suspended,
                CheckInStatus.Expired => LicenseFailure.Ended,
                CheckInStatus.Removed => LicenseFailure.Removed,
                _ => LicenseFailure.Revoked,
            };
            bool applied = marks
                ? r.Effect == AnswerEffect.Marked && File.Exists(LicensePath(root, A1)) && State(root).Activations[A1].Mark == CheckInStatus.MarkOf(status)
                : r.Effect == AnswerEffect.Tombstoned && !File.Exists(LicensePath(root, A1)) &&
                  TombstoneOf(root, A1)?.Reason == (status == CheckInStatus.Removed ? TombstoneReason.Removed : TombstoneReason.Revoked) &&
                  State(root).LastStop is { } stop && stop.Status == status && stop.LicenseNumber == Number;
            Check($"a \"{status}\" answer 72 h after the notice began applies the {(marks ? "mark (the file is kept)" : "tombstone (the file is deleted, lastStop recorded)")}, across a restart and a lost cache",
                  applied && s1.Reason?.Reason == expected && s2.Reason?.Reason == expected && State(root).Activations[A1].Notice == null,
                  $"{r.Effect}, {s1.Reason?.Reason}, {s2.Reason?.Reason}");
            if (marks)
            {
                clock.Advance(Hour);
                var active = after.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
                Check($"an active answer clears the \"{status}\" mark, also on disk",
                      active.Effect == AnswerEffect.Cleared && new Entitlements(Store(root, clock)).Licensed && State(root).Activations[A1].Mark == LicenseMark.None);
            }
        }

        {
            var (store, ent, clock, _) = Fresh("notice-cancel", A1);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
            clock.Advance(2 * Day);
            var active = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
            bool cancelled = active.Effect == AnswerEffect.Cleared && ent.Status().Notice == null;
            clock.Advance(Day);
            var next = store.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
            Check("active on day 2 cancels the notice: a stop answer on day 3 starts a new one and applies nothing",
                  cancelled && next.Effect == AnswerEffect.NoticeStarted && ent.Status() is { Licensed: true, Notice: { } n } && n.SinceUtc == T0 + 3 * Day);
        }

        foreach (bool stillStop in new[] { true, false })
        {
            var (store, ent, clock, _) = Fresh("notice-offline-" + (stillStop ? "stop" : "active"), A1);
            clock.Advance(Day);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            clock.Set(T0 + 10 * Day);   // offline from day 1 to day 10: no timer applies anything
            bool waited = ent.Status() is { Licensed: true, Notice: not null };
            var r = store.ApplyAnswer(Answer(A1, stillStop ? CheckInStatus.Suspended : CheckInStatus.Active, clock.Now));
            Check(stillStop
                      ? "offline from day 1 to day 10: nothing applies meanwhile, and the day-10 check applies the stop the server still names"
                      : "offline from day 1 to day 10: a server that says active at the day-10 check cancels the stop",
                  waited && (stillStop ? r.Effect == AnswerEffect.Marked && !ent.Licensed : r.Effect == AnswerEffect.Cleared && ent.Status() is { Licensed: true, Notice: null }));
        }

        {
            var (store, ent, clock, root) = Fresh("notice-unverified", A1);
            string before = File.ReadAllText(Path.Combine(root, "state", M1, LicenseStore.StateFileName));
            string payload(string activationId, string nonce, string status) => CheckIn(activationId, nonce, clock.Now, status);
            var ignored = new (string What, string Text)[]
            {
                ("an unsigned answer (a key this build doesn't trust)", Envelope(Rogue, "t-rogue", LicenseFormats.CheckIn1, payload(A1, Nonce, CheckInStatus.Removed))),
                ("a forged answer (another key under the trusted kid)", Envelope(Rogue, "t-prod", LicenseFormats.CheckIn1, payload(A1, Nonce, CheckInStatus.Removed))),
                ("an answer with a wrong nonce", Envelope(Prod, "t-prod", LicenseFormats.CheckIn1, payload(A1, "BBECAwQFBgcICQoLDA0ODw", CheckInStatus.Removed))),
                ("another activation's answer", Envelope(Prod, "t-prod", LicenseFormats.CheckIn1, payload(A2, Nonce, CheckInStatus.Removed))),
            };
            foreach (var (what, text) in ignored)
                Check($"{what} is ignored and changes nothing", CheckInAnswer.TryVerify(text, Nonce, A1, out _) == null);
            string after = File.ReadAllText(Path.Combine(root, "state", M1, LicenseStore.StateFileName));
            var good = CheckInAnswer.TryVerify(Envelope(Prod, "t-prod", LicenseFormats.CheckIn1, payload(A1, Nonce, CheckInStatus.Removed)), Nonce, A1, out _);
            Check("the state is untouched by them, and the signed answer to this request applies",
                  before == after && ent.Status().Notice == null && good != null && store.ApplyAnswer(good).Effect == AnswerEffect.NoticeStarted);
        }

        {
            var (store, ent, clock, root) = Fresh("notice-two", A1, A2);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            var one = ent.Status();
            clock.Advance(Day);
            store.ApplyAnswer(Answer(A2, CheckInStatus.Revoked, clock.Now));
            var both = ent.Status();
            clock.Advance(2 * Day);
            var marked = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            var after = ent.Status();
            var state = State(root);
            Check("two activations keep separate notices",
                  state.Activations[A1] is { Notice: null, Mark: LicenseMark.Suspended } &&
                  state.Activations[A2].Notice is { Status: CheckInStatus.Revoked } n2 && n2.SinceUtc == T0 + Day && marked.Effect == AnswerEffect.Marked);
            Check("the computer's notice shows only while every valid file has one, and then the one that stops last",
                  one is { Licensed: true, Notice: null } && both.Notice?.ActivationId == A2 && both.Notice.StopsAfterUtc == T0 + Day + Notice &&
                  after is { Licensed: true } && after.Notice?.ActivationId == A2);

            clock.Advance(Hour);
            var same = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            var otherStop = store.ApplyAnswer(Answer(A1, CheckInStatus.Revoked, clock.Now + TimeSpan.FromSeconds(1)));
            var a1 = State(root).Activations[A1];
            Check("a marked file that gets its mark's status again starts no notice; another stop starts one while the mark stays",
                  same.Effect == AnswerEffect.AlreadyStopped && otherStop.Effect == AnswerEffect.NoticeStarted &&
                  a1.Mark == LicenseMark.Suspended && a1.Notice?.Status == CheckInStatus.Revoked);
        }

        {
            var (store, ent, clock, _) = Fresh("notice-order", A1);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            var same = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
            var older = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now - TimeSpan.FromSeconds(1)));
            Check("answers apply in serverTime order: one not later than the last applied is ignored",
                  same is { Applied: false } && older is { Applied: false } && ent.Status().Notice != null);
        }

        {
            // rule 4 orders answers that arrive close together; it never lets one wrong serverTime freeze an activation
            var (store, _, clock, root) = Fresh("notice-order-window", A1);
            var t = clock.Now;
            var first = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, t));
            var later = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, t + TimeSpan.FromSeconds(3)));
            var crossed = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, t + TimeSpan.FromSeconds(1)));
            Check("two answers seconds apart apply in order, and an older one that arrives after them is ignored",
                  first.Applied && later.Applied && crossed is { Applied: false } && State(root).Activations[A1] is { Notice: null } a &&
                  a.LastAnswerServerTime == t + TimeSpan.FromSeconds(3));
            var last = t + TimeSpan.FromSeconds(3);
            var inside = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, last - Hour + TimeSpan.FromSeconds(1)));
            var hourEarlier = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, last - Hour));
            Check("an answer less than an hour earlier than the last applied is ignored; one an hour earlier applies and replaces the stored time",
                  inside is { Applied: false } && hourEarlier.Applied && State(root).Activations[A1].LastAnswerServerTime == last - Hour);
        }

        {
            var (store, ent, clock, root) = Fresh("notice-far-future", A1);
            var wrong = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, EndOfTime));   // a server clock that is far off
            clock.Advance(Hour);
            var real = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now), License(issuedAt: T0, licensee: "Renewed Optics"));
            Check("an answer with a far-future serverTime, then active with a renewal an hour later: applied, the renewal installed, the notice gone",
                  wrong is { Applied: true, Effect: AnswerEffect.NoticeStarted } && real is { Applied: true, Effect: AnswerEffect.Cleared, RenewalInstalled: true } &&
                  IssuedAt(LicensePath(root, A1)) == T0 && ent.Status() is { Licensed: true, Notice: null } &&
                  State(root).Activations[A1].LastAnswerServerTime == clock.Now, $"{wrong.Message} | {real.Message}");
        }

        {
            var (store, ent, clock, root) = Fresh("notice-far-future-reactivated", A1);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, EndOfTime));
            clock.Advance(Hour);
            var back = store.Install(License(A1, issuedAt: T0), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });   // an Activate-1 answer
            bool reset = State(root).Activations[A1] is { LastAnswerServerTime: null, Notice: null };
            clock.Advance(Hour);
            var active = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
            Check("an answer with a far-future serverTime, then a re-activation, then active: the re-activation clears the stored time and active applies",
                  back is { Installed: true, Validity: null } && reset && active.Applied && State(root).Activations[A1].LastAnswerServerTime == clock.Now &&
                  ent.Status() is { Licensed: true, Notice: null }, active.Message ?? "");
        }

        {
            // a wrong stored time only minutes ahead (inside the hour): only the re-activation's reset lets the next answer in
            var (store, _, clock, root) = Fresh("notice-minutes-ahead-reactivated", A1);
            var ahead = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now + TimeSpan.FromMinutes(30)));
            clock.Advance(TimeSpan.FromMinutes(1));
            var crossed = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
            var back = store.Install(License(A1, issuedAt: T0), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
            clock.Advance(TimeSpan.FromMinutes(1));
            var after = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));
            Check("a stored serverTime 30 minutes ahead ignores the answer a minute later, until a re-activation clears it: then the next answer applies",
                  ahead.Applied && crossed is { Applied: false } && back.Installed && after.Applied && State(root).Activations[A1].LastAnswerServerTime == clock.Now,
                  after.Message ?? "");
        }

        {
            var (store, _, clock, root) = Fresh("notice-other-computer", A1);
            File.WriteAllText(LicensePath(root, B1), License(B1, m1: OtherM1, h1: OtherH1));   // a roaming home: another computer's file
            store.Invalidate();
            var r = store.ApplyAnswer(Answer(B1, CheckInStatus.Removed, clock.Now));
            Check("notices apply only to files bound to this computer", r is { Applied: false } && !State(root).Activations.ContainsKey(B1) && File.Exists(LicensePath(root, B1)));
            var unknown = store.ApplyAnswer(new CheckInAnswer(A1, Nonce, clock.Now, "paused"));
            Check("an answer with a status this version doesn't know is ignored", unknown is { Applied: false } && State(root).Activations[A1].LastAnswerServerTime == null);
        }

        {
            var (store, _, clock, root) = Fresh("notice-renewal", A1);
            string held = File.ReadAllText(LicensePath(root, A1));
            var shorter = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now), License(issuedAt: T0, expires: "2030-01-01"));
            clock.Advance(Hour);
            var foreign = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now), License(issuedAt: T0, dkhFill: 7));
            clock.Advance(Hour);
            var renewed = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now), License(issuedAt: T0, licensee: "Renamed Optics"));
            Check("a renewal installs only when newer, not shorter, with the same activationId, machines, hardwareId and dkh",
                  shorter is { Applied: true, RenewalInstalled: false } && foreign is { Applied: true, RenewalInstalled: false } &&
                  renewed is { Applied: true, RenewalInstalled: true } && IssuedAt(LicensePath(root, A1)) == T0 && held != File.ReadAllText(LicensePath(root, A1)));
            clock.Advance(Hour);
            var withStop = store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now), License(issuedAt: T0 + Hour));
            Check("a license that comes with a stop is ignored", withStop is { Applied: true, RenewalInstalled: false } && IssuedAt(LicensePath(root, A1)) == T0);
        }
    }

    // ---- time passing -------------------------------------------------------------------------------------------------

    private static void TimePassing()
    {
        {
            string root = NewRoot("time-timed");
            var clock = new ManualClock(T0);
            var store = Store(root, clock);
            var ent = new Entitlements(store);
            store.Install(License(expires: "2026-12-15"));
            clock.Set(new DateTimeOffset(2026, 12, 15, 23, 59, 59, TimeSpan.Zero));
            bool lastSecond = ent.Licensed;
            clock.Set(new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero));
            var ended = ent.Status();
            clock.Set(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Check("a timed file ends on its day with no Install, Remove or check-in, and setting the clock back makes it valid again",
                  lastSecond && ended.Reason is { Reason: LicenseFailure.Expired } why && why.Message == $"The license \"{Number}\" expired on 2026-12-15." && ent.Licensed,
                  ended.Reason?.Message ?? "licensed");

            clock.Set(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
            var week = ent.Status().TermWarning;
            clock.Set(new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero));
            var early = ent.Status().TermWarning;
            Check("term warnings: from 30 days before the last day, with the days left", week is { DaysLeft: 7, Threshold: 7, Message: "Your license ends in 7 days." } && early == null,
                  week?.Message ?? "none");

            // each threshold (30, 14 and 7 days) and the last two texts (1 day, today), on both sides of each boundary
            var lastDay = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
            foreach (var (days, threshold, text) in new (int, int?, string?)[]
                     {
                         (31, null, null), (30, 30, "Your license ends in 30 days."), (15, 30, "Your license ends in 15 days."),
                         (14, 14, "Your license ends in 14 days."), (8, 14, "Your license ends in 8 days."), (7, 7, "Your license ends in 7 days."),
                         (2, 7, "Your license ends in 2 days."), (1, 7, "Your license ends in 1 day."), (0, 7, "Your license ends today."),
                     })
            {
                clock.Set(lastDay - days * Day);
                var w = ent.Status().TermWarning;
                Check($"term warning with {days} day{(days == 1 ? "" : "s")} left: {(text is null ? "none" : $"\"{text}\", raised at {threshold} days")}",
                      threshold is null ? w == null : w is { } got && got.DaysLeft == days && got.Threshold == threshold && got.Message == text && !got.Trial,
                      w is null ? "none" : $"{w.DaysLeft}, {w.Threshold}, {w.Message}");
            }
            // the days are counted by UTC date: the boundaries fall at midnight UTC
            var edges = new (DateTimeOffset At, string? Text)[]
            {
                (new DateTimeOffset(2026, 11, 14, 23, 59, 59, TimeSpan.Zero), null),
                (new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero), "Your license ends in 30 days."),
                (new DateTimeOffset(2026, 12, 14, 23, 59, 59, TimeSpan.Zero), "Your license ends in 1 day."),
                (new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), "Your license ends today."),
                (new DateTimeOffset(2026, 12, 15, 23, 59, 59, TimeSpan.Zero), "Your license ends today."),
                (new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero), null),
            };
            var edgeTexts = edges.Select(e => { clock.Set(e.At); return ent.Status().TermWarning?.Message; }).ToList();
            Check("term warnings change at midnight UTC: none at 31 days, 30 days from Nov 15 00:00, \"1 day\" until Dec 15 00:00, \"today\" through Dec 15, none once ended",
                  edgeTexts.SequenceEqual(edges.Select(e => e.Text)), string.Join(" | ", edgeTexts.Select(t => t ?? "none")));
            store.Install(License(A2, number: Number2));
            clock.Set(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
            Check("a valid perpetual file means no term warning", ent.Status() is { Licensed: true, TermWarning: null });
        }
        {
            var clock = new ManualClock(T0);
            var store = Store(NewRoot("time-trial"), clock);
            var ent = new Entitlements(store);
            store.Install(License(trial: true, expires: "2026-12-15"));
            var warnings = new[] { 7, 1, 0 }.Select(days =>
            {
                clock.Set(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero) - days * Day);
                return ent.Status().TermWarning;
            }).ToList();
            Check("a trial file's warning names the trial: \"Your trial ends in 7 days.\", \"Your trial ends in 1 day.\", \"Your trial ends today.\"",
                  warnings.Select(w => w?.Message).SequenceEqual(["Your trial ends in 7 days.", "Your trial ends in 1 day.", "Your trial ends today."]) &&
                  warnings.All(w => w is { Trial: true }), string.Join(" | ", warnings.Select(w => w?.Message ?? "none")));
        }
        {
            var clock = new ManualClock(T0);
            var store = Store(NewRoot("time-perpetual"), clock);
            store.Install(License());
            clock.Set(T0 + 3653 * Day);
            Check("a perpetual file stays valid with the clock 10 years ahead", new Entitlements(store).Licensed);
        }
        {
            string root = NewRoot("time-skew");
            var clock = new ManualClock(T0);
            var store = Store(root, clock);
            var ent = new Entitlements(store);
            store.Install(License(expires: "2026-12-15"));
            clock.Set(new DateTimeOffset(2026, 12, 16, 1, 0, 0, TimeSpan.Zero));
            var answer = store.ApplyAnswer(Answer(A1, CheckInStatus.Active, new DateTimeOffset(2026, 12, 15, 23, 0, 0, TimeSpan.Zero)));
            var ahead = ent.Status();
            clock.Advance(25 * Hour);
            var stale = ent.Status();
            Check("with a skew of +2 h measured at a verified answer within 24 h, an expired timed file shows the clock-ahead text (raised by the store)",
                  answer.Applied && State(root).ClockSkew?.Seconds == 7200 &&
                  ahead.Reason is { Reason: LicenseFailure.Clock, Message: "This computer's clock is ahead; correct the date and time." },
                  ahead.Reason?.Message ?? "licensed");
            Check("a skew measured more than 24 h ago no longer counts: the file expired", stale.Reason?.Reason == LicenseFailure.Expired);
        }
    }

    // ---- concurrency ------------------------------------------------------------------------------------------------

    private static void Concurrency()
    {
        string root = NewRoot("concurrency");
        Directory.CreateDirectory(root);
        var processes = new List<Process>();
        for (int i = 0; i < Writers; i++)
            processes.Add(StartSelf("selftest", "--writer", "--root", root, "--index", i.ToString(CultureInfo.InvariantCulture),
                                    "--count", WritesPerWriter.ToString(CultureInfo.InvariantCulture)));
        bool allExited = processes.All(p => p.WaitForExit(TimeSpan.FromMinutes(3)));
        var codes = processes.Select(p => p.HasExited ? p.ExitCode : -1).ToList();
        foreach (var p in processes)
        {
            if (!p.HasExited) try { p.Kill(); } catch { /* gone */ }
            p.Dispose();
        }
        var state = State(root);
        int keys = Enumerable.Range(0, Writers).Sum(i => Enumerable.Range(0, WritesPerWriter).Count(k => state.DeactivationKeys.ContainsKey($"w{i}-{k}")));
        int tombstones = Files(Path.Combine(root, "state", "tombstones"), "*.json").Length;
        Check($"{Writers} writer processes at once leave the state consistent ({Writers * WritesPerWriter} changes, {Writers * WritesPerWriter} tombstones)",
              allExited && codes.All(c => c == 0) && keys == Writers * WritesPerWriter && tombstones == Writers * WritesPerWriter &&
              Files(Path.Combine(root, "state", M1), "*.tmp").Length == 0,
              $"exit codes [{string.Join(", ", codes)}], {keys} changes, {tombstones} tombstones");

        string lockPath = Path.Combine(NewRoot("lock"), M1, ".lock");
        using (var held = FileLock.TryAcquire(lockPath, out _))
        {
            var watch = Stopwatch.StartNew();
            var second = FileLock.TryAcquire(lockPath, out string? busy, TimeSpan.FromMilliseconds(300));
            watch.Stop();
            Check("a writer that can't get the lock within its time gives up with \"License files are busy; try again.\"",
                  held != null && second == null && busy == "License files are busy; try again." &&
                  watch.Elapsed >= TimeSpan.FromMilliseconds(290) && watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.ElapsedMilliseconds} ms, {busy}");
        }
        using (var again = FileLock.TryAcquire(lockPath, out _))
            Check("a released lock can be taken again at once", again != null);

        var store = Store(NewRoot("share-delete"), new ManualClock(T0));
        var first = store.Install(License(issuedAt: T0 - Day));
        string oldText = File.ReadAllText(first.Path!);
        string read;
        InstallResult renewed;
        using (var reader = new FileStream(first.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var buffer = new byte[16];
            int n = reader.Read(buffer, 0, buffer.Length);
            renewed = store.Install(License(issuedAt: T0));   // moved over the file the reader holds
            using var rest = new MemoryStream();
            rest.Write(buffer, 0, n);
            reader.CopyTo(rest);
            read = Encoding.UTF8.GetString(rest.ToArray());
        }
        Check("a FileShare.Delete reader during a move: the move succeeds, the reader keeps reading the old file whole",
              renewed.Installed && read == oldText && IssuedAt(first.Path!) == T0, renewed.Message ?? "");

        string stateRoot = NewRoot("share-delete-state");
        var stateStore = Store(stateRoot, new ManualClock(T0));
        stateStore.Install(License());
        stateStore.UpdateState(s => { s.Check = s.Check with { Host = "first" }; return true; });
        string statePath = Path.Combine(stateRoot, "state", M1, LicenseStore.StateFileName);
        StoreResult written;
        using (new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            written = stateStore.UpdateState(s => { s.Check = s.Check with { Host = "second" }; return true; });
        Check("a FileShare.Delete reader of the state file doesn't stop a state write, which keeps the previous version as .bak",
              written.Ok && State(stateRoot).Check.Host == "second" && LicenseState.Parse(File.ReadAllText(statePath + ".bak")).Check.Host == "first",
              written.Message ?? "");
    }

    // ---- machine-wide store -----------------------------------------------------------------------------------------

    private static void MachineWide()
    {
        string root = NewRoot("machine-wide");
        var clock = new ManualClock(T0);
        var store = Store(root, clock, elevated: false);
        var r = store.Install(License(), new InstallOptions { MachineWide = true });
        Check("a machine-wide write is refused when not elevated", r is { Ok: false, Message: "Installing for all users needs administrator rights." } &&
              Files(Path.Combine(root, "machine", "licenses")).Length == 0, r.Message ?? "");

        // a file an administrator installed for all users, and a removed stop applied by this (unelevated) user
        string machineFile = Path.Combine(root, "machine", "licenses", $"{Number}.{A1}.fslic");
        Directory.CreateDirectory(Path.GetDirectoryName(machineFile)!);
        File.WriteAllText(machineFile, License());
        store.Invalidate();
        bool loads = new Entitlements(store).Status() is { Licensed: true } s && s.Files.Single().Candidate.Location == LicenseLocation.MachineWide;
        store.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
        clock.Advance(Notice);
        var stop = store.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
        var after = new Entitlements(store).Status();
        Check("a stop on a machine-wide file, unelevated: this user's tombstone refuses it; the file stays (only an administrator may delete it)",
              loads && stop.Effect == AnswerEffect.Tombstoned && File.Exists(machineFile) && TombstoneOf(root, A1)?.Reason == TombstoneReason.Removed &&
              after.Reason is { Reason: LicenseFailure.Removed } refusal && refusal.Path == machineFile && Files(Path.Combine(root, "machine", "state")).Length == 0);

        string target = Path.Combine(root, "elsewhere"), link = Path.Combine(root, "machine-link");
        Directory.CreateDirectory(target);
        if (!MakeJunction(link, target, out string why))
        {
            Check("a machine-wide write through a junction is refused (could make the junction)", false, why);
            return;
        }
        try
        {
            var linked = Store(root, new ManualClock(T0), elevated: true, machineLicenses: Path.Combine(link, "licenses"));
            var check = linked.CheckMachineFolder(Path.Combine(link, "licenses"), create: true);
            var through = linked.Install(License(), new InstallOptions { MachineWide = true });
            Check($"a machine-wide write through a {(OperatingSystem.IsWindows() ? "junction (mklink /J)" : "symbolic link")} is refused, even elevated",
                  check.Status == MachineFolderStatus.ReparsePoint && through is { Ok: false, Installed: false } &&
                  Directory.GetFileSystemEntries(target).Length == 0, through.Message ?? "");
        }
        finally
        {
            // the link itself, not what it points to (a recursive delete of a folder holding a junction asks Windows to
            // unmount it, which needs administrator rights)
            try { Directory.Delete(link); } catch (Exception ex) { Console.WriteLine($"selftest: couldn't remove {link}: {ex.Message}"); }
        }
    }

    // ---- h1 -------------------------------------------------------------------------------------------------------------

    private static void HardwareIds()
    {
        // a Dell-style UUID as Windows shows it, and the bytes SMBIOS 2.6 stores (first three fields little-endian)
        byte[] dell = [0x44, 0x45, 0x4C, 0x4C, 0x42, 0x00, 0x10, 0x30, 0x80, 0x48, 0xB2, 0xC0, 0x4F, 0x39, 0x35, 0x32];
        const string dellText = "4c4c4544-0042-3010-8048-b2c04f393532";
        string expected = "FS-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("FilmSense hardware id v1|" + dellText)), 0, 10);
        Check("h1: SMBIOS bytes are read in the 2.6 byte order and written as lowercase RFC 4122 text", HardwareIdentity.Normalize(dell) == dellText);
        Check("h1: the registry's text gives the same UUID, braces and case aside",
              HardwareIdentity.NormalizeText("{4C4C4544-0042-3010-8048-B2C04F393532}") == dellText && HardwareIdentity.NormalizeText(dellText) == dellText);
        Check("h1 = \"FS-\" + 20 hex digits of SHA-256(\"FilmSense hardware id v1|\" + text)",
              HardwareIdentity.FromSmbiosBytes(dell) == expected && ClientDocuments.IsMachineId(expected));

        byte[] known = [0x00, 0x02, 0x00, 0x03, 0x00, 0x04, 0x00, 0x05, 0x00, 0x06, 0x00, 0x07, 0x00, 0x08, 0x00, 0x09];
        byte[] knownSwapped = [0x03, 0x00, 0x02, 0x00, 0x04, 0x00, 0x05, 0x00, 0x00, 0x06, 0x00, 0x07, 0x00, 0x08, 0x00, 0x09];
        foreach (var (what, bytes) in new (string, byte[])[]
                 {
                     ("all zeros", new byte[16]), ("all F", Enumerable.Repeat((byte)0xFF, 16).ToArray()), ("one digit repeated (1)", Enumerable.Repeat((byte)0x11, 16).ToArray()),
                     ("one digit repeated (A)", Enumerable.Repeat((byte)0xAA, 16).ToArray()), ("03000200-0400-0500-0006-000700080009", known),
                     ("03000200-… in the other byte order", knownSwapped),
                 })
            Check($"h1: the placeholder {what} gives null", HardwareIdentity.FromSmbiosBytes(bytes) == null && HardwareIdentity.Normalize(bytes) == null);
        Check("h1: the placeholder text in either order, from the registry, gives null",
              HardwareIdentity.NormalizeText("{03000200-0400-0500-0006-000700080009}") == null && HardwareIdentity.NormalizeText("00020003-0004-0005-0006-000700080009") == null);
        Check("h1: a UUID that is a placeholder in neither order is kept", HardwareIdentity.FromSmbiosBytes(knownSwapped.Reverse().ToArray()) != null);

        // a firmware table with a type-0 structure and its strings, then type 1
        var table = new List<byte> { 0, 3, 0, 0 };
        table.AddRange(BitConverter.GetBytes(0u));
        table.AddRange([0, 0x18, 0, 0]);
        table.AddRange(new byte[0x18 - 4]);
        table.AddRange("BIOS\0\0"u8.ToArray());
        table.AddRange([1, 0x1B, 1, 0, 1, 2, 3, 4]);
        table.AddRange(dell);
        table.AddRange(new byte[0x1B - 8 - 16]);
        table.AddRange("\0\0"u8.ToArray());
        table.AddRange([127, 4, 2, 0, 0, 0]);
        byte[] raw = table.ToArray();
        BitConverter.GetBytes((uint)(raw.Length - 8)).CopyTo(raw, 4);
        Check("h1: the type-1 UUID is found in a raw SMBIOS table past other structures",
              HardwareIdentity.SmbiosUuid(raw) is { } found && found.AsSpan().SequenceEqual(dell));
        Check("h1: a table cut short gives no UUID", HardwareIdentity.SmbiosUuid(raw.AsSpan(0, 40)) == null);
        string? here = HardwareIdentity.Current;
        Check($"h1 of this computer reads without throwing ({here ?? "null"})",
              OperatingSystem.IsWindows() ? here == null || ClientDocuments.IsMachineId(here) : here == null);
    }

    // ---- shared and roaming homes (R4) --------------------------------------------------------------------------------

    private static void SharedHomes()
    {
        string root = NewRoot("shared-home");
        var clock = new ManualClock(T0);
        var a = new Computer(M1, H1, "HOST-A");
        var b = new Computer(OtherM1, OtherH1, "HOST-B");
        var storeA = Store(root, clock, a);
        var storeB = Store(root, clock, b);
        var fileA = storeA.Install(License(A1));
        var fileB = storeB.Install(License(B1, m1: OtherM1, h1: OtherH1));
        clock.Advance(TimeSpan.FromSeconds(3));   // the other computer's write shows once the folders are looked at again
        var statusA = new Entitlements(storeA).Status();
        var statusB = new Entitlements(storeB).Status();
        Check("two computers with different m1 values and host names share one root: both files of one license stay valid, each on its own m1",
              fileA.Installed && fileB.Installed && statusA.Licensed && statusB.Licensed &&
              statusA.Files.Single(f => f.Terms?.ActivationId == B1).Refusal?.Reason == LicenseFailure.OtherComputer &&
              statusB.Files.Single(f => f.Terms?.ActivationId == A1).Refusal?.Reason == LicenseFailure.OtherComputer);

        storeA.WriteTombstone("cmselftesttombstoneofa001", Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
        storeB.WriteTombstone("cmselftesttombstoneofb001", Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
        var view = Store(root, clock, a).Snapshot().Tombstones;
        Check("tombstones written by both survive", view.ContainsKey("cmselftesttombstoneofa001") && view.ContainsKey("cmselftesttombstoneofb001"));

        storeA.RecordStart(licensed: true);
        storeB.RecordStart(licensed: true);
        Check("each computer keeps its own state folder, recording its host name and h1",
              State(root, M1).SavedMachineId == new SavedMachineId(M1, "HOST-A", H1) && State(root, OtherM1).SavedMachineId == new SavedMachineId(OtherM1, "HOST-B", OtherH1));
        var aAgain = Store(root, clock, a, os: () => null).Machine();
        var cHost = Store(root, clock, new Computer(M1, null, "HOST-C"), os: () => null).Machine();
        var aOtherHardware = Store(root, clock, new Computer(M1, "FS-11112222333344445555", "HOST-A"), os: () => null).Machine();
        Check("when the OS read fails, the m1 saved on this host is used; a saved id from host A is ignored on host B (or with other hardware)",
              aAgain is { M1: var m, Source: "saved" } && m == M1 && cHost is { M1: null, Source: not "saved" } && aOtherHardware.M1 == null);

        var r = storeA.ApplyAnswer(Answer(B1, CheckInStatus.Suspended, clock.Now));
        Check("a computer never applies an answer for another computer's file", r is { Applied: false } && !State(root, M1).Activations.ContainsKey(B1));

        string machineRoot = NewRoot("no-home");
        string machineLicenses = Path.Combine(machineRoot, "machine", "licenses");
        Directory.CreateDirectory(machineLicenses);
        File.WriteAllText(Path.Combine(machineLicenses, $"{Number}.{A1}.fslic"), License());
        string readOnly = Path.Combine(machineRoot, "read-only-home");
        Directory.CreateDirectory(readOnly);
        using var denied = DenyWrites(readOnly);
        foreach (var (what, home) in new[] { ("an empty", ""), ("a relative", Path.Combine("relative", "home")), ("a read-only", readOnly) })
        {
            LicenseStore store;
            LicensingStatus? status = null;
            InstallResult? install = null;
            string error = "";
            try
            {
                store = new LicenseStore(Options(machineRoot, clock, ThisPc) with
                {
                    UserRoot = home,
                    UserLicensesDir = home.Length == 0 ? "" : Path.Combine(home, "licenses"),
                    UserStateDir = home.Length == 0 ? "" : Path.Combine(home, "state"),
                });
                status = new Entitlements(store).Status();
                install = store.Install(License(A2, number: Number2));
            }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            string message = $"No user folder for licenses here ({home}); use a machine-wide license file or set FILMSENSE_HOME.";
            bool deniedHere = what != "a read-only" || denied.Applied;
            Check($"{what} home gives no exception, the machine-wide file loads, and the message appears",
                  error.Length == 0 && deniedHere && status is { Licensed: true, UserRootProblem: { } p } && p == message &&
                  status.Files.Any(f => f.Valid && f.Candidate.Location == LicenseLocation.MachineWide) && install is { Ok: false } && install.Message == message,
                  error.Length > 0 ? error : status?.UserRootProblem ?? "no message");
        }
        Check("a relative home creates nothing in the working folder", !Directory.Exists(Path.Combine("relative", "home")));
    }

    // ---- damaged and interrupted writes -----------------------------------------------------------------------------

    private static void Interrupted(string[] points)
    {
        foreach (string point in points)
        {
            string root = NewRoot("fail-at-" + point);
            var clock = new ManualClock(T0);
            var good = Store(root, clock);
            var installed = good.Install(License(issuedAt: T0 - Day));
            var faulty = Store(root, clock, faults: new FaultInjector(point));
            string? message;
            if (point == "tombstone")
            {
                // an install that retires the old activation: the tombstone comes before any delete and before the move
                var r = faulty.Install(License(A2, issuedAt: T0), new InstallOptions { Retire = (A1, Number) });
                message = r.Ok ? null : r.Message;
                Check("--fail-at tombstone: an install that retires an activation fails whole: the old file stays valid, the new one isn't installed",
                      !r.Ok && TombstoneOf(root, A1) == null && File.Exists(installed.Path) && !File.Exists(LicensePath(root, A2)), r.Message ?? "");
                // a removed stop whose tombstone can't be written deletes nothing and keeps the notice
                good.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
                clock.Advance(Notice);
                var stop = faulty.ApplyAnswer(Answer(A1, CheckInStatus.Removed, clock.Now));
                Check("--fail-at tombstone: a stop whose tombstone can't be written deletes nothing, and its notice stays for the next answer",
                      stop is { Ok: false, Applied: false } && File.Exists(installed.Path) && TombstoneOf(root, A1) == null && State(root).Activations[A1].Notice != null,
                      stop.Message ?? "");
                // a deactivation whose tombstone can't be written is taken back whole, so the failure it reports is true:
                // nothing stays queued that a later send would post while this computer keeps the license
                var deactivation = faulty.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1))));
                Check("--fail-at tombstone: a deactivation whose tombstone can't be written is taken back: refused, no outbox document, no pending entry, the file kept",
                      deactivation is { Ok: false } && deactivation.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true &&
                      Files(Path.Combine(root, "state", M1, "outbox")).Length == 0 && State(root).PendingDeactivations.Count == 0 &&
                      TombstoneOf(root, A1) == null && File.Exists(installed.Path),
                      $"{deactivation.Message}; outbox {Files(Path.Combine(root, "state", M1, "outbox")).Length}, pending {State(root).PendingDeactivations.Count}");
            }
            else if (point == "state")
            {
                // an install with a deactivation key saves the state first, before anything that can't be undone
                string before = File.ReadAllText(StatePath(root));
                var r = faulty.Install(License(issuedAt: T0), new InstallOptions { DeactivationKey = Bytes(2), LiftTombstone = true });
                message = r.Ok ? null : r.Message;
                Check("--fail-at state: an install whose first state save fails is reported and changes nothing",
                      r is { Ok: false, Installed: false } && r.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true &&
                      File.ReadAllText(StatePath(root)) == before, r.Message ?? "");
                // a deactivation whose first save fails leaves no outbox document either: a start-up would finish one
                var deactivation = faulty.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1))));
                var restarted = Store(root, clock);
                restarted.FinishOutbox(out int finishedAfter);
                Check("--fail-at state: a deactivation whose first save fails is taken back: refused, no outbox document left for a start to finish",
                      deactivation is { Ok: false } && Files(Path.Combine(root, "state", M1, "outbox")).Length == 0 && finishedAfter == 0 &&
                      File.ReadAllText(StatePath(root)) == before && TombstoneOf(root, A1) == null && File.Exists(installed.Path),
                      $"{deactivation.Message}; outbox {Files(Path.Combine(root, "state", M1, "outbox")).Length}, finished {finishedAfter}");
                StateSaves();
            }
            else
            {
                var r = faulty.Install(License(issuedAt: T0));
                message = r.Ok ? null : r.Message;
                Check($"--fail-at {point}: the write fails and is reported, not thrown", !r.Ok && r.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true,
                      r.Message ?? "");
            }
            var after = new Entitlements(Store(root, clock)).Status();
            var tmp = Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories);
            Check($"--fail-at {point}: the previous file is still valid, with no partial file, and the process keeps running",
                  message != null && after.Licensed && IssuedAt(installed.Path!) == T0 - Day && tmp.Length == 0, string.Join(", ", tmp));
        }
    }

    private static void DamagedFiles()
    {
        foreach (var (kind, damage) in Damages())
        {
            string root = NewRoot("damaged-state-" + kind);
            var clock = new ManualClock(T0);
            var store = Store(root, clock);
            store.Install(License());
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));        // the .bak will hold this notice
            clock.Advance(Hour);
            store.ApplyAnswer(Answer(A1, CheckInStatus.Suspended, clock.Now));
            string path = Path.Combine(root, "state", M1, LicenseStore.StateFileName);
            File.WriteAllBytes(path, damage(File.ReadAllBytes(path)));

            LicensingStatus? read = null;
            StoreResult? write = null;
            string error = "";
            try
            {
                var fresh = Store(root, clock);
                read = new Entitlements(fresh).Status();
                write = fresh.UpdateState(s => { s.Check = s.Check with { Host = "repaired" }; return true; });
            }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            var repaired = State(root);
            Check($"{kind} state file: no exception; the .bak is used, and the new message appears",
                  error.Length == 0 && read is { Licensed: true, Notice: not null } && read.Problems.Any(p => p.Contains("damaged; the backup copy is used.", StringComparison.Ordinal)),
                  error.Length > 0 ? error : string.Join(" | ", read?.Problems ?? []));
            Check($"{kind} state file: the next write keeps it as state.json.corrupt-1 and continues from the .bak",
                  write is { Ok: true } && File.Exists(path + ".corrupt-1") && repaired.Check.Host == "repaired" && repaired.Activations[A1].Notice != null &&
                  Store(root, clock).Snapshot().Problems.Count == 0);
        }

        foreach (var (kind, damage) in Damages())
        {
            string root = NewRoot("damaged-tombstone-" + kind);
            var clock = new ManualClock(T0);
            var store = Store(root, clock);
            store.Install(License());
            store.WriteTombstone("cmselftestdamaged00000001", Number, TombstoneReason.Revoked, deleteFiles: false, recordLastStop: false);
            string path = Path.Combine(root, "state", "tombstones", "cmselftestdamaged00000001.json");
            File.WriteAllBytes(path, damage(File.ReadAllBytes(path)));
            LicensingStatus? read = null;
            AnswerResult? write = null;
            string error = "";
            try
            {
                var fresh = Store(root, clock);
                read = new Entitlements(fresh).Status();
                write = fresh.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));   // a writer reads the tombstones
            }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            Check($"{kind} tombstone file: no exception, the new message, and a writer keeps it as .corrupt-1",
                  error.Length == 0 && read is { Licensed: true } && read.Problems.Any(p => p.Contains("is damaged and is skipped.", StringComparison.Ordinal)) &&
                  write is { Applied: true } && File.Exists(path + ".corrupt-1") && !File.Exists(path),
                  error.Length > 0 ? error : string.Join(" | ", read?.Problems ?? []));
        }

        foreach (var (kind, damage) in Damages())
        {
            string root = NewRoot("damaged-license-" + kind);
            var clock = new ManualClock(T0);
            string file = LicensePath(root, A1);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, damage(Encoding.UTF8.GetBytes(License())));
            LicensingStatus? read = null;
            string error = "";
            try { read = new Entitlements(Store(root, clock)).Status(); }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            Check($"{kind} license file: no exception; it is reported as damaged, and left where it is",
                  error.Length == 0 && read?.Reason is { Reason: LicenseFailure.Damaged, Message: "The license file is damaged." } why && why.Path == file && File.Exists(file),
                  error.Length > 0 ? error : read?.Reason?.Message ?? "licensed");
        }
    }

    // ---- an install's two state saves (§8.9 step 5), with the "state" fault --------------------------------------------

    // an activation this computer deactivated, whose deactivation Film Sense refused for good (so it is still in use there),
    // with a key activation in flight: the same activation comes back with a new key and lifts its tombstone
    private static (ManualClock Clock, string Root, string Outbox) RefusedDeactivation(string name)
    {
        var (store, _, clock, root) = Fresh(name, A1);
        store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
        var done = store.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1))));
        store.SettleDeactivation(A1, LicenseStore.Settlement.Final, "HTTP 401 DEACTIVATION_KEY_INVALID");
        clock.Advance(Hour);
        store.UpdateState(s => { s.PendingActivation = new PendingActivation(ClientDocuments.DeactivationKeyHash(Bytes(2)), Key(2), clock.Now, null); return true; });
        if (!done.Ok || !File.Exists(done.Message)) throw new InvalidOperationException("setup: " + done.Message);
        return (clock, root, done.Message!);
    }

    private static void StateSaves()
    {
        {
            var (clock, root, outbox) = RefusedDeactivation("state-last-save-fails");
            var r = Store(root, clock, faults: new FaultInjector("state@2")).Install(License(A1, issuedAt: T0 + Hour), new InstallOptions
            {
                LiftTombstone = true, DeactivationKey = Bytes(2), Label = "Lab PC 7", AlsoUpdateState = s => s.PendingActivation = null,
            });
            var state = State(root);
            var status = new Entitlements(Store(root, clock)).Status();
            Check("--fail-at state@2: only an install's last state save fails: the file is installed and in force, reported Installed with the save's message",
                  r is { Ok: true, Installed: true, Validity: null } && r.Message == "Couldn't save the license files: a fault injected by a test at \"state\"." &&
                  status.Licensed && IssuedAt(LicensePath(root, A1)) == T0 + Hour, r.Message ?? "");
            Check("…its key was saved first under its activation id, the pending deactivation is gone and its outbox document after it, and the tombstone is lifted",
                  state.DeactivationKeys[A1] == Key(2) && state.PendingDeactivations.Count == 0 && !File.Exists(outbox) && TombstoneOf(root, A1) is { LiftedUtc: not null });
            Check("…while what the last save held waits for a later write: pendingActivation is still there, and no label yet",
                  state.PendingActivation != null && state.Activations[A1].Label == "");
        }
        {
            var (clock, root, outbox) = RefusedDeactivation("state-first-save-fails");
            string before = File.ReadAllText(StatePath(root));
            var r = Store(root, clock, faults: new FaultInjector("state")).Install(License(A1, issuedAt: T0 + Hour),
                new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
            Check("--fail-at state: when an install's first state save fails, its lift changes nothing: the state, the tombstone and the outbox document stay, no file",
                  r is { Ok: false, Installed: false } && File.ReadAllText(StatePath(root)) == before && TombstoneOf(root, A1) is { LiftedUtc: null } &&
                  File.Exists(outbox) && !File.Exists(LicensePath(root, A1)) && Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0, r.Message ?? "");
        }
    }

    // ---- a missing state file, and leftover temps (§8.5, §8.6) ------------------------------------------------------------

    private static void MissingState()
    {
        {
            // a swap that stopped halfway: state.json renamed to its .bak, and the new one never moved in
            var (store, _, clock, root) = Fresh("missing-state", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); s.DeactivationKeys[A2] = Key(2); return true; });
            string path = StatePath(root);
            File.Move(path, path + ".bak", overwrite: true);
            var other = Store(root, clock);
            var snapshot = other.Snapshot();
            Check("state.json missing beside its .bak (a swap that stopped halfway): a reader uses the .bak and says so",
                  snapshot.State.DeactivationKeys.Count == 2 && snapshot.Problems.Contains("The license state was missing; the backup copy is used."),
                  string.Join(" | ", snapshot.Problems));
            var w1 = other.UpdateState(s => { s.Check = s.Check with { Host = "w1" }; return true; });
            var w2 = other.UpdateState(s => { s.Check = s.Check with { Host = "w2" }; return true; });
            var logged = other.Snapshot().Problems;
            Check("…the next write continues from the .bak and logs it, and after two writes no key is lost (state.json and its .bak)",
                  w1.Ok && w2.Ok && State(root) is { Check.Host: "w2", DeactivationKeys.Count: 2 } && LicenseState.Parse(File.ReadAllText(path + ".bak")).DeactivationKeys.Count == 2 &&
                  logged.Contains("The license state was missing; the backup copy was used.") && Store(root, clock).Snapshot().Problems.Count == 0,
                  string.Join(" | ", logged));
        }
        {
            // a damaged state.json, then a write that saves nothing: the .bak must not be left as the only copy
            var (store, _, clock, root) = Fresh("damaged-then-nothing", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "second" }; return true; });   // the .bak holds the key too
            string path = StatePath(root);
            File.WriteAllBytes(path, "{\"fmt\": \"Film"u8.ToArray());
            var other = Store(root, clock);
            var nothing = other.UpdateState(_ => false);
            bool putBack = File.Exists(path + ".corrupt-1") && State(root).DeactivationKeys.ContainsKey(A1);
            other.UpdateState(s => { s.Check = s.Check with { Host = "w1" }; return true; });
            other.UpdateState(s => { s.Check = s.Check with { Host = "w2" }; return true; });
            Check("a damaged state.json, then a write that saves nothing: the .bak is put back as state.json at once, and after two more writes no key is lost",
                  nothing.Ok && putBack && State(root).DeactivationKeys.ContainsKey(A1) && LicenseState.Parse(File.ReadAllText(path + ".bak")).DeactivationKeys.ContainsKey(A1));
        }
        {
            // the temp of a swap that stopped halfway is newer than the .bak: the next write recovers it
            var (store, _, clock, root) = Fresh("leftover-temp", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "old" }; return true; });
            string path = StatePath(root), dir = Path.GetDirectoryName(path)!;
            var newer = State(root);
            newer.DeactivationKeys[A2] = Key(2);
            string temp = Path.Combine(dir, $".{LicenseStore.StateFileName}.0123456789ab.tmp"), garbage = Path.Combine(dir, $".{LicenseStore.StateFileName}.ffffffffffff.tmp");
            File.WriteAllText(temp, newer.ToText());
            File.WriteAllBytes(garbage, "{\"fmt\""u8.ToArray());
            File.Move(path, path + ".bak", overwrite: true);
            File.SetLastWriteTimeUtc(path + ".bak", DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(garbage, DateTime.UtcNow.AddMinutes(1));
            var w = Store(root, clock).UpdateState(s => { s.Check = s.Check with { Host = "after" }; return true; });
            var after = State(root);
            Check("a leftover temp newer than the .bak, with state.json missing, is recovered by the next write; a temp that doesn't parse is left alone",
                  w.Ok && after.DeactivationKeys.ContainsKey(A1) && after.DeactivationKeys.ContainsKey(A2) && after.Check.Host == "after" && !File.Exists(temp) && File.Exists(garbage),
                  w.Message ?? "");
        }
    }

    // ---- files held by other programs (§8.5 write mechanics) ---------------------------------------------------------------

    private static void HeldFiles()
    {
        var clock = new ManualClock(T0);
        var hold = TimeSpan.FromMilliseconds(300);
        bool windows = OperatingSystem.IsWindows();   // elsewhere a handle never stops a rename, so nothing is waited for
        {
            var store = Store(NewRoot("held-license"), clock);
            var first = store.Install(License(issuedAt: T0 - Day));
            var (r, took) = WhileHeld(first.Path!, FileShare.Read, hold, () => store.Install(License(issuedAt: T0)));
            Check("a program holding the license file without FILE_SHARE_DELETE for 300 ms: the move waits for it and succeeds",
                  r.Installed && IssuedAt(first.Path!) == T0 && (!windows || took >= hold - TimeSpan.FromMilliseconds(50)), $"{r.Message}, {took.TotalMilliseconds:0} ms");
        }
        {
            string root = NewRoot("held-state");
            var store = Store(root, clock);
            store.Install(License());
            string path = StatePath(root);
            var (main, tookMain) = WhileHeld(path, FileShare.Read, hold, () => store.UpdateState(s => { s.Check = s.Check with { Host = "second" }; return true; }));
            var (bak, tookBak) = WhileHeld(path + ".bak", FileShare.ReadWrite | FileShare.Delete, hold, () => store.UpdateState(s => { s.Check = s.Check with { Host = "third" }; return true; }));
            Check("the state file held without FILE_SHARE_DELETE, and its .bak held by a reader, for 300 ms each: the swap waits for them and succeeds",
                  main.Ok && bak.Ok && State(root).Check.Host == "third" && (!windows || tookMain >= hold - TimeSpan.FromMilliseconds(50) && tookBak >= hold - TimeSpan.FromMilliseconds(50)),
                  $"{main.Message ?? bak.Message}, {tookMain.TotalMilliseconds:0} ms, {tookBak.TotalMilliseconds:0} ms");
        }
        {
            // paths past MAX_PATH: the rename with POSIX semantics still replaces a file a reader holds
            var store = Store(NewRoot(Path.Combine("long-" + new string('p', 120), new string('q', 120))), clock);
            var first = store.Install(License(issuedAt: T0 - Day));
            string oldText = File.ReadAllText(first.Path!), read;
            InstallResult renewed;
            using (var reader = new FileStream(first.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                renewed = store.Install(License(issuedAt: T0));
                using var rest = new MemoryStream();
                reader.CopyTo(rest);
                read = Encoding.UTF8.GetString(rest.ToArray());
            }
            Check($"a license path of {first.Path!.Length} characters (past MAX_PATH): a FileShare.Delete reader during a move doesn't stop it, and keeps the old file",
                  first.Path!.Length > 260 && renewed.Installed && read == oldText && IssuedAt(first.Path!) == T0, renewed.Message ?? "");
        }
    }

    // runs `write` while another handle holds `path` with `share`, letting go after `hold`: its result, and how long it took
    private static (T Result, TimeSpan Took) WhileHeld<T>(string path, FileShare share, TimeSpan hold, Func<T> write)
    {
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        var release = Task.Run(async () =>
        {
            await Task.Delay(hold);
            holder.Dispose();
        });
        var watch = Stopwatch.StartNew();
        try { return (write(), watch.Elapsed); }
        finally { release.Wait(); }
    }

    // ---- stale pending deactivations (§8.6 Lifting) -------------------------------------------------------------------------

    private static void StaleDeactivations()
    {
        var (store, _, clock, root) = Fresh("stale-deactivation", A1);
        store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
        string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
        var deactivated = store.DeactivateLocally(A1, Number, document);
        string listed = File.ReadAllText(StatePath(root));   // a copy of the state that still lists the deactivation
        clock.Advance(Hour);
        var back = store.Install(License(A1, issuedAt: T0 + Hour), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
        bool liftDeleted = !File.Exists(deactivated.Message);

        // that copy comes back (the state continued from its .bak), with the outbox document a lift couldn't delete
        File.WriteAllText(StatePath(root), listed);
        File.WriteAllText(deactivated.Message!, document);
        var fresh = Store(root, clock);
        int shown = fresh.ReadState(M1).PendingDeactivations.Count;
        var finish = fresh.FinishOutbox(out int finished);
        Check("a pending deactivation made before its activation's tombstone was lifted is stale: never listed (so never sent) or finished; the next start drops it and its document",
              back.Installed && liftDeleted && shown == 0 && finish.Ok && finished == 0 && State(root).PendingDeactivations.Count == 0 && !File.Exists(deactivated.Message) &&
              new Entitlements(fresh).Licensed && TombstoneOf(root, A1) is { LiftedUtc: not null }, $"shown {shown}, finished {finished}");

        // an entry written before createdUtc was recorded: its outbox document decides (gone with the lift: stale)
        var legacy = LicenseState.Parse(listed);
        legacy.PendingDeactivations[0] = legacy.PendingDeactivations[0] with { CreatedUtc = null };
        File.WriteAllText(StatePath(root), legacy.ToText());
        Check("…an entry without createdUtc whose outbox document is gone after the lift is stale too", Store(root, clock).ReadState(M1).PendingDeactivations.Count == 0);
        store.UpdateState(_ => true);

        // a deactivation after that lift that stopped after its first step (its tombstone not written yet) is kept, and finished
        clock.Advance(Hour);
        try { fresh.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(2))), step => { if (step == 1) throw new Crash(); }); }
        catch (Crash) { /* a crash after step 1 */ }
        var kept = Store(root, clock).ReadState(M1).PendingDeactivations;
        var restarted = Store(root, clock);
        restarted.FinishOutbox(out int finishedNow);
        Check("…while a deactivation made after the lift that stopped after its first step is kept, and finished at the next start",
              kept.Count == 1 && kept[0].CreatedUtc == clock.Now && finishedNow == 1 && TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated, LiftedUtc: null } &&
              !new Entitlements(restarted).Licensed, $"kept {kept.Count}, finished {finishedNow}");
    }

    private sealed class Crash : Exception { }

    // ---- deactivations that stopped after their first step (§8.9 steps 4, 7 and 8) -------------------------------------------

    // its outbox document and pending entry saved, no tombstone yet: what a kill after step 1 leaves
    private static (LicenseStore Store, ManualClock Clock, string Root, string Outbox, string Document) StoppedAfterStepOne(string name)
    {
        var (store, _, clock, root) = Fresh(name, A1);
        store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
        string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
        try { store.DeactivateLocally(A1, Number, document, step => { if (step == 1) throw new Crash(); }); }
        catch (Crash) { /* a crash after step 1 */ }
        string outbox = Path.Combine(root, "state", M1, "outbox", A1 + ".fsdeact");
        if (!File.Exists(outbox) || TombstoneOf(root, A1) != null || State(root).PendingDeactivations.Count != 1) throw new InvalidOperationException("setup: not stopped after step 1");
        return (store, clock, root, outbox, document);
    }

    private static void UnfinishedDeactivations()
    {
        {
            // Film Sense has it (a send another way, or one made before this version): settling it finishes this
            // computer's own steps first, so the computer that freed its seat never keeps the license
            var (store, clock, root, outbox, document) = StoppedAfterStepOne("settle-unfinished");
            var settled = store.SettleDeactivation(A1, LicenseStore.Settlement.Done, null, document);
            var fresh = Store(root, clock);
            fresh.FinishOutbox(out int finished);
            Check("a deactivation settled done while its tombstone wasn't written yet is tombstoned first: not licensed, its file deleted, nothing left to finish",
                  settled.Ok && TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated, LiftedUtc: null } && !File.Exists(LicensePath(root, A1)) &&
                  !File.Exists(outbox) && State(root).PendingDeactivations.Count == 0 && finished == 0 && !new Entitlements(fresh).Licensed,
                  $"tombstone {TombstoneOf(root, A1)?.Reason}, file {File.Exists(LicensePath(root, A1))}, finished {finished}");
        }
        {
            // the senders' own check: ready to send means this computer's steps are done
            var (store, clock, root, _, document) = StoppedAfterStepOne("ready-to-send");
            var ready = store.ReadyToSend(A1);
            Check("ready to send: a deactivation that stopped after its first step is finished here first (tombstoned, its file deleted), and the entry comes back to post",
                  ready is { Ok: true, Entry.Final: false } && ready.Entry.Document == document && TombstoneOf(root, A1)?.Reason == TombstoneReason.Deactivated &&
                  !File.Exists(LicensePath(root, A1)) && !new Entitlements(Store(root, clock)).Licensed, ready.Message ?? "");
            var faulty = StoppedAfterStepOne("ready-to-send-fails");
            var refused = Store(faulty.Root, faulty.Clock, faults: new FaultInjector("tombstone")).ReadyToSend(A1);
            Check("…and when its tombstone can't be written, nothing is ready to send: the entry waits, the file stays",
                  refused is { Ok: false, Entry: null } && File.Exists(LicensePath(faulty.Root, A1)) && State(faulty.Root).PendingDeactivations.Count == 1, refused.Message ?? "");
            var other = store.SettleDeactivation(A1, LicenseStore.Settlement.Retry, "HTTP 503", "{\"another\":\"document\"}");
            Check("a send's answer settles only the deactivation that was posted (another document leaves the entry as it was)",
                  other.Ok && State(root).PendingDeactivations.Single().Attempts == 0);
        }
        {
            // a deactivation done here (not sent yet) whose copy for all users this unelevated process may not delete: the
            // next pass over the outbox deletes nothing, so it raises no change (a change makes FS Studio read the status
            // again, which would run this pass again, and so on)
            var (store, _, clock, root) = Fresh("settled-copy-left", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            string machineCopy = Path.Combine(root, "machine", "licenses", Path.GetFileName(LicensePath(root, A1)));
            Directory.CreateDirectory(Path.GetDirectoryName(machineCopy)!);
            File.Copy(LicensePath(root, A1), machineCopy);
            var done = store.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1))));
            var restarted = Store(root, clock);
            int changes = 0;
            restarted.Changed += (_, _) => changes++;
            var pass = restarted.FinishOutbox(out int finished);
            Check("an outbox deactivation done here whose copy for all users this process may not delete: the next pass deletes nothing and raises no change; the copy stays refused",
                  done.Ok && pass.Ok && finished == 0 && changes == 0 && File.Exists(machineCopy) && !File.Exists(LicensePath(root, A1)) &&
                  TombstoneOf(root, A1)?.Reason == TombstoneReason.Deactivated && !new Entitlements(restarted).Licensed,
                  $"{done.Ok}, pass {pass.Ok} {pass.Message}, finished {finished}, changes {changes}, copy {File.Exists(machineCopy)}");
        }
        {
            // a lift that sees no tombstone entry (the deactivation stopped before it) while something holds the outbox
            // document: the lift still records itself, so the next start drops that document instead of finishing it
            var (_, clock, root, outbox, _) = StoppedAfterStepOne("lift-without-entry");
            File.SetLastWriteTimeUtc(outbox, clock.Now.UtcDateTime);   // written at its deactivation, on the test's clock
            clock.Advance(Hour);
            InstallResult back;
            bool held;
            using (var holder = HoldAgainstDelete(outbox))
            {
                held = holder.Applied;
                back = Store(root, clock).Install(License(A1, issuedAt: T0 + Hour), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
            }
            bool kept = File.Exists(outbox);
            var restarted = Store(root, clock);
            var finish = restarted.FinishOutbox(out int finished);
            Check("a lift with no tombstone entry records a lifted one: the next start drops the outbox document it couldn't delete, and the file it installed stays valid",
                  held && kept && back is { Installed: true, Validity: null } && TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated, LiftedUtc: not null } &&
                  finish.Ok && finished == 0 && !File.Exists(outbox) && new Entitlements(restarted).Licensed && State(root).PendingDeactivations.Count == 0,
                  $"installed {back.Installed}, document kept by the lift {kept}, finished {finished}, licensed {new Entitlements(restarted).Licensed}");
        }
        foreach (bool existing in new[] { true, false })
        {
            // %PROGRAMDATA%\FilmSense made by a standard user (for the v1 license.fslic): an elevated stop applies the readers'
            // test before it writes a machine-wide tombstone file, so it writes none that every reader would skip (and makes
            // no tombstone folder), only this user's and the HKLM copy, which every reader counts whatever the folder
            string root = NewRoot("machine-tombstone-unsafe-parent-" + (existing ? "existing" : "new"));
            string machine = Path.Combine(root, "machine"), tombstones = Path.Combine(machine, "state", Tombstones.FolderName);
            Directory.CreateDirectory(Path.Combine(machine, "licenses"));
            if (existing) Directory.CreateDirectory(tombstones);
            bool IsMachineTop(string d) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(machine)), StringComparison.OrdinalIgnoreCase);
            var hklm = new MemoryMirror(canWrite: true);   // HKLM: the elevated process writes it, other users only read it
            var made = new List<string>();                 // machine-wide folders a writer made (an unelevated test can't give them to Administrators)
            LicenseStore SharedMachine(string userRoot, bool elevated) => new(Options(userRoot, new ManualClock(T0), ThisPc, elevated: elevated, adminFolder: d => !IsMachineTop(d),
                                                                                      machineMirror: elevated ? hklm : new MemoryMirror(canWrite: false, hklm.Entries)) with
            {
                MachineLicensesDir = Path.Combine(machine, "licenses"),
                MachineStateDir = Path.Combine(machine, "state"),
                MakeMachineFolder = d =>
                {
                    made.Add(d);
                    Directory.CreateDirectory(d);
                },
            });
            var admin = SharedMachine(root, elevated: true);
            var installed = admin.Install(License(), new InstallOptions { MachineWide = true });
            // another user of this computer, with a copy of the activation in that user's own folder (a renewal a check-in put there)
            string otherRoot = NewRoot("machine-tombstone-unsafe-other-" + (existing ? "existing" : "new"));
            var renewal = SharedMachine(otherRoot, elevated: false).Install(License(issuedAt: T0 - Day));
            // the stop couldn't delete the machine-wide file (deleteFiles: false stands in for a program holding it)
            var stop = admin.WriteTombstone(A1, Number, TombstoneReason.Revoked, deleteFiles: false, recordLastStop: false);
            var noted = admin.Snapshot().Problems;
            var other = new Entitlements(SharedMachine(otherRoot, elevated: false)).Status();   // that user's next look
            string unsafeText = $"The folder for all users' license records ({tombstones}) isn't safe to use, so it is skipped; ask an administrator to check it.";
            if (existing)
                Check("an elevated stop where a standard user made the FilmSense folder writes no machine-wide tombstone file readers would skip, only this user's (readers name the folder)",
                      installed.Installed && stop.Ok && TombstoneOf(root, A1)?.Reason == TombstoneReason.Revoked && Files(tombstones).Length == 0 && noted.Contains(unsafeText),
                      $"{installed.Message} | {stop.Message} | machine-wide files {Files(tombstones).Length} | {string.Join(" | ", noted)}");
            else
                Check("…and with no tombstone folder there yet it makes none (no folder is made), notes the folder itself, and other users' details gain no unsafe-folder line",
                      installed.Installed && stop.Ok && made.Count == 0 && !Directory.Exists(tombstones) && noted.Contains(unsafeText) &&
                      !other.Problems.Any(p => p.Contains("isn't safe to use", StringComparison.Ordinal)),
                      $"folders made {made.Count}, machine folder {Directory.Exists(tombstones)} | {string.Join(" | ", noted)} | {string.Join(" | ", other.Problems)}");
            Check($"…{(existing ? "" : "there too, ")}the HKLM copy is written whatever the folder, so another user is refused: the machine-wide file the stop couldn't delete, and that user's own copy",
                  renewal.Installed && hklm.Entries.TryGetValue(A1, out var copy) && copy.Reason == TombstoneReason.Revoked && !other.Licensed &&
                  other.Reason?.Reason == LicenseFailure.Revoked,
                  $"HKLM copies {hklm.Entries.Count}, other user licensed {other.Licensed}, {other.Reason?.Reason}");
        }

        {
            // step 1's save stops halfway (state.json renamed to its .bak, the new state left as its temp, which lists the
            // entry) and the take-back's save fails too: a later writer continues from that temp, so the deactivation can't
            // be taken back. It is unfinished, never refused while a copy on disk lists it
            var (store, _, clock, root) = Fresh("halfway-take-back", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            // the setup's save a minute before the attempt, as in use: the .bak it becomes is then older than the attempt's
            // temp whatever the file system's timer (two writes within one tick get the same time, and the .bak wins a tie)
            File.SetLastWriteTimeUtc(StatePath(root), File.GetLastWriteTimeUtc(StatePath(root)).AddMinutes(-1));
            string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
            var r = Store(root, clock, faults: new FaultInjector("halfway", "state@2")).DeactivateLocally(A1, Number, document);
            bool docKept = File.Exists(Path.Combine(root, "state", M1, "outbox", A1 + ".fsdeact"));
            var later = Store(root, clock);
            var write = later.UpdateState(_ => true);   // any later write continues from the newest copy
            var ready = later.ReadyToSend(A1);
            bool licensed = new Entitlements(Store(root, clock)).Licensed;
            Check("a deactivation whose first save stops halfway and whose take-back save fails too is unfinished, not refused: its document stays beside the copy that lists it, and it is finished before it is sent",
                  r is UnfinishedDeactivation && docKept && write.Ok && ready is { Ok: true, Entry: not null } && TombstoneOf(root, A1)?.Reason == TombstoneReason.Deactivated && !licensed,
                  $"{r.GetType().Name} {r.Ok}: {r.Message}; document kept {docKept}; ready {ready.Ok}, entry {ready.Entry != null}; licensed {licensed}");
        }
        {
            // a deactivation taken back after its tombstone failed, then state.json damaged before the next save: the next
            // writer continues from the .bak, which must not bring back the deactivation reported as failed
            var (store, _, clock, root) = Fresh("take-back-then-damage", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            var r = Store(root, clock, faults: new FaultInjector("tombstone")).DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1))));
            File.WriteAllText(StatePath(root), "{ damaged");
            var later = Store(root, clock);
            var write = later.UpdateState(_ => true);
            var ready = later.ReadyToSend(A1);
            Check("…and one taken back after its tombstone failed leaves no copy that lists it: with state.json damaged before the next save, the next writer brings back nothing to send, and the file stays valid",
                  r is { Ok: false } && r is not UnfinishedDeactivation && write.Ok && ready is { Ok: true, Entry: null } && State(root).PendingDeactivations.Count == 0 &&
                  TombstoneOf(root, A1) == null && File.Exists(LicensePath(root, A1)) && new Entitlements(Store(root, clock)).Licensed,
                  $"{r.Message}; ready entry {ready.Entry != null}; pending {State(root).PendingDeactivations.Count}; tombstone {TombstoneOf(root, A1)?.Reason}");
        }
        {
            // an earlier attempt that couldn't be taken back left its document alone in the outbox (queued: the next start
            // finishes it); a second attempt whose first save fails keeps that deactivation queued: unfinished, not refused
            var (store, _, clock, root) = Fresh("queued-again", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
            string outbox = Path.Combine(root, "state", M1, "outbox", A1 + ".fsdeact");
            Directory.CreateDirectory(Path.GetDirectoryName(outbox)!);
            File.WriteAllText(outbox, document);
            var r = Store(root, clock, faults: new FaultInjector("state")).DeactivateLocally(A1, Number, document);
            bool kept = File.Exists(outbox);
            var restarted = Store(root, clock);
            restarted.FinishOutbox(out int finished);
            Check("a deactivation already queued in the outbox whose next attempt's first save fails stays queued: unfinished, not refused, its document kept, and the next start finishes it",
                  r is UnfinishedDeactivation && kept && finished == 1 && TombstoneOf(root, A1)?.Reason == TombstoneReason.Deactivated && !File.Exists(LicensePath(root, A1)) &&
                  State(root).PendingDeactivations.Count == 1, $"{r.GetType().Name} {r.Ok}: {r.Message}; kept {kept}; finished {finished}");
        }
        {
            // …and when the next attempt can't even begin (the state file can't be read), the queued deactivation still stands
            var (store, _, clock, root) = Fresh("queued-unreadable-state", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });   // the .bak holds the key too
            string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
            string outbox = Path.Combine(root, "state", M1, "outbox", A1 + ".fsdeact");
            Directory.CreateDirectory(Path.GetDirectoryName(outbox)!);
            File.WriteAllText(outbox, document);
            PreparedDeactivation prepared;
            bool applied;
            using (var deny = DenyReads(StatePath(root)))
            {
                applied = deny.Applied;
                prepared = new RequestFiles(Store(root, clock)).PrepareDeactivation(Number);
            }
            Check("…and one whose next attempt can't begin (the state file can't be read): unfinished too, with that reason, never refused",
                  applied && prepared is { Ok: true, Unfinished: true } && prepared.OutboxPath == outbox && File.Exists(outbox) &&
                  prepared.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true && File.Exists(LicensePath(root, A1)),
                  $"{prepared.Ok} unfinished {prepared.Unfinished}: {prepared.Message}");
        }
        {
            // a deactivation file saved for a deactivation that stopped after its first step finishes this computer's steps
            // first: a file Film Sense would take is never saved while this computer still holds the license
            var (store, _, root, _, document) = StoppedAfterStepOne("export-unfinished");
            var saved = new RequestFiles(store).WriteDeactivationFile(Number, Path.Combine(root, "saved.fsdeact"));
            Check("a deactivation file for a deactivation that stopped after its first step: this computer's steps are finished first (tombstoned, the file deleted), then it is saved",
                  saved is { Ok: true, Deactivated: true } && File.ReadAllText(saved.Path!) == document && TombstoneOf(root, A1)?.Reason == TombstoneReason.Deactivated &&
                  !File.Exists(LicensePath(root, A1)), saved.Message ?? "");
            var faulty = StoppedAfterStepOne("export-unfinished-fails");
            string target = Path.Combine(faulty.Root, "saved.fsdeact");
            var refused = new RequestFiles(Store(faulty.Root, faulty.Clock, faults: new FaultInjector("tombstone"))).WriteDeactivationFile(Number, target);
            Check("…and while those steps can't be finished (its tombstone can't be written), no file is saved: the save error, the deactivation still queued, the license kept",
                  refused is { Ok: false } && refused.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true && !File.Exists(target) &&
                  State(faulty.Root).PendingDeactivations.Count == 1 && File.Exists(faulty.Outbox) && new Entitlements(Store(faulty.Root, faulty.Clock)).Licensed,
                  refused.Message ?? "");
        }
        {
            // a deactivation queued here whose outbox document went missing: saving its file again writes the document back as
            // the first write did, under the writer lock (it waits for another writer) and owner-only
            var (store, _, clock, root) = Fresh("restore-outbox", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            string document = ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(1)));
            var done = store.DeactivateLocally(A1, Number, document);
            string outbox = done.Message!;
            File.Delete(outbox);
            var hold = TimeSpan.FromMilliseconds(400);
            var (again, took) = WhileHeld(Path.Combine(root, "state", M1, ".lock"), FileShare.None, hold, () => new RequestFiles(Store(root, clock)).PrepareDeactivation(Number));
            bool ownerOnly = OperatingSystem.IsWindows() || File.GetUnixFileMode(outbox) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Check("an outbox document that went missing is written back under the writer lock (it waited for another writer) and owner-only, like the first write",
                  done.Ok && again is { Ok: true, Earlier: true } && File.Exists(outbox) && File.ReadAllText(outbox) == document && took >= hold - TimeSpan.FromMilliseconds(50) && ownerOnly,
                  $"{again.Message}; {took.TotalMilliseconds:0} ms; owner-only {ownerOnly}");
        }
        {
            // where a delete only marks a file that another handle holding it with FILE_SHARE_DELETE keeps (an SMB share, FAT):
            // the delete returned, so the file is gone for the store (nothing can open it again, and it goes with that handle).
            // Here through this computer's own admin share when it can be reached; elsewhere on the local folder
            string dir = NewRoot("delete-pending");
            string? share = LoopbackShare(dir);
            string file = Path.Combine(share ?? dir, "outbox.fsdeact");
            File.WriteAllText(file, "{}");
            bool gone;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                gone = AtomicFile.TryDelete(file, TimeSpan.FromMilliseconds(500));
            Check($"a delete while another handle shares delete counts as done, also where it only marks the file ({(share != null ? "an SMB share" : "the local folder; no share here")}), and the file goes with that handle",
                  gone && !File.Exists(file), $"gone {gone}, exists {File.Exists(file)}, {file}");
        }
    }

    // ---- a .bak (or temp) that exists but can't be read (§8.6: such a file stops every write) ---------------------------------

    private static void UnreadableBackup()
    {
        {
            // state.json missing (a swap that stopped halfway), and another program holds its .bak while a write runs
            var (store, _, clock, root) = Fresh("unreadable-bak-missing-state", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); s.LastLicensedUtc = T0; return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });
            string path = StatePath(root);
            File.Move(path, path + ".bak", overwrite: true);
            StoreResult held;
            using (new FileStream(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
                held = Store(root, clock).UpdateState(s => { s.Check = s.Check with { Host = "w1" }; return true; });
            bool nothingWritten = !File.Exists(path) && LicenseState.Parse(File.ReadAllText(path + ".bak")).DeactivationKeys.ContainsKey(A1);
            var later = Store(root, clock).UpdateState(s => { s.Check = s.Check with { Host = "w2" }; return true; });
            var after = State(root);
            Check("state.json missing and its .bak held by another program: the write stops (\"Couldn't save the license files: …\") instead of starting from an empty state",
                  held is { Ok: false } && held.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true && nothingWritten, held.Message ?? "");
            Check("…and once it is free, the next write continues from the .bak: no key is lost, nor lastLicensedUtc",
                  later.Ok && after.DeactivationKeys.ContainsKey(A1) && after.LastLicensedUtc == T0 && after.Check.Host == "w2" &&
                  LicenseState.Parse(File.ReadAllText(path + ".bak")).DeactivationKeys.ContainsKey(A1), later.Message ?? "");
        }
        {
            // a damaged state.json, and its .bak held while a write runs: nothing is renamed, nothing lost
            var (store, _, clock, root) = Fresh("unreadable-bak-damaged-state", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });
            string path = StatePath(root);
            File.WriteAllText(path, "{ damaged");
            StoreResult held;
            using (new FileStream(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
                held = Store(root, clock).UpdateState(s => { s.Check = s.Check with { Host = "w1" }; return true; });
            bool untouched = File.ReadAllText(path) == "{ damaged" && !File.Exists(path + ".corrupt-1");
            var later = Store(root, clock).UpdateState(s => { s.Check = s.Check with { Host = "w2" }; return true; });
            Check("a damaged state.json with its .bak held: the write stops before renaming anything; once free, the next one keeps it as .corrupt-1 and the key is there",
                  held is { Ok: false } && untouched && later.Ok && File.Exists(path + ".corrupt-1") && State(root).DeactivationKeys.ContainsKey(A1), held.Message ?? "");
        }
        {
            // a leftover temp that can't be read beside a missing state.json stops every write too (it may hold deactivation
            // keys): readers never look at temps, so the writer names it in Copy details
            var (store, _, clock, root) = Fresh("unreadable-temp", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });
            string path = StatePath(root), temp = Path.Combine(Path.GetDirectoryName(path)!, $".{LicenseStore.StateFileName}.0123456789ab.tmp");
            File.Copy(path, temp);
            File.Move(path, path + ".bak", overwrite: true);
            var writer = Store(root, clock);
            StoreResult held;
            List<string> problems;
            using (new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                held = writer.UpdateState(s => { s.Check = s.Check with { Host = "w1" }; return true; });
                problems = writer.Snapshot().Problems.ToList();
            }
            Check("state.json missing and a leftover temp held by another program: the write stops, and Copy details names the temp (\"Couldn't read <temp>: …; nothing was saved.\")",
                  held is { Ok: false } && problems.Any(p => p.StartsWith($"Couldn't read {temp}: ", StringComparison.Ordinal) &&
                                                             p.EndsWith("; nothing was saved.", StringComparison.Ordinal)),
                  $"{held.Message} | {string.Join(" | ", problems)}");
            // once the temp can be read, the next write continues from it and saves; the store's log keeps the line, so it
            // must stay true: it tells what happened, never that writes are stopped now
            var later = writer.UpdateState(s => { s.Check = s.Check with { Host = "w2" }; return true; });
            var afterwards = writer.Snapshot().Problems.Where(p => p.Contains(temp, StringComparison.Ordinal)).ToList();
            Check("…and once it can be read and a later write saved, every Copy details line about it still holds: it says what happened, not that nothing is saved now",
                  later.Ok && File.Exists(path) && State(root).Check.Host == "w2" && afterwards.Count > 0 &&
                  afterwards.All(p => p.EndsWith("; nothing was saved.", StringComparison.Ordinal)),
                  $"{later.Ok} {later.Message} | {string.Join(" | ", afterwards)}");
        }
        {
            // a reader in the same state says so, rather than showing an empty state with no word
            var (store, _, clock, root) = Fresh("unreadable-bak-reader", A1);
            store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
            store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });
            string path = StatePath(root);
            File.Move(path, path + ".bak", overwrite: true);
            List<string> problems;
            using (new FileStream(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
                problems = Store(root, clock).Snapshot().Problems.ToList();
            Check("a reader with state.json missing and its .bak held: \"Couldn't read <.bak>: …; an empty state is used.\"",
                  problems.Any(p => p.StartsWith($"Couldn't read {path}.bak: ", StringComparison.Ordinal) && p.EndsWith("; an empty state is used.", StringComparison.Ordinal)),
                  string.Join(" | ", problems));
        }
    }

    // ---- readers during another process's ordinary saves (§8.5: readers never take the lock) ----------------------------------

    private static void ReadersDuringWrites()
    {
        var (store, _, _, root) = Fresh("readers-during-writes", A1);
        store.UpdateState(s => { s.DeactivationKeys[A1] = Key(1); return true; });
        store.UpdateState(s => { s.Check = s.Check with { Host = "h" }; return true; });
        var writer = Store(root, TimeProvider.System);
        long reads = 0, empty = 0, withProblems = 0;
        var seen = new HashSet<string>();
        bool stop = false;
        var reading = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var snapshot = Store(root, TimeProvider.System).Snapshot();   // a new store each time: no cache
                reads++;
                if (snapshot.State.DeactivationKeys.Count == 0) empty++;
                if (snapshot.Problems.Count > 0)
                {
                    withProblems++;
                    lock (seen) foreach (string p in snapshot.Problems) seen.Add(p);
                }
            }
        });
        reading.Start();
        var watch = Stopwatch.StartNew();
        int writes = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(3)) { writer.UpdateState(s => { s.Check = s.Check with { Host = "h" + writes }; return true; }); writes++; }
        Volatile.Write(ref stop, true);
        reading.Join();
        Check($"readers while another store saves the state for 3 s ({writes} saves, {reads} reads): never an empty state, never a problem line",
              reads > 0 && writes > 0 && empty == 0 && withProblems == 0, $"{empty} empty, {withProblems} with problems: {string.Join(" | ", seen)}");
    }

    // ---- tombstone stamps when the writers' clocks disagree (§8.6 Lifting) -----------------------------------------------

    private static void Stamps()
    {
        var oneSecond = TimeSpan.FromSeconds(1);

        // the CLI (unpackaged) deactivates while the clock is 3 h fast, so its tombstone and its HKCU copy are stamped
        // T0 + 3 h; with the clock corrected, FS Studio (MSIX: it can't change the copies) activates again at T0
        (LicenseStore Msix, ManualClock Clock, MemoryMirror Copies, InstallResult Back) CopyAheadThenLift(string root)
        {
            var mirror = new MemoryMirror(canWrite: true);
            var cli = Store(root, new ManualClock(T0 + 3 * Hour), userMirror: mirror);
            cli.Install(License(issuedAt: T0 - Day));
            cli.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: true, recordLastStop: true);
            var copies = new MemoryMirror(canWrite: false);
            foreach (var (id, entry) in mirror.Entries) copies.Entries[id] = entry;
            var clock = new ManualClock(T0);
            var msix = Store(root, clock, userMirror: copies);
            return (msix, clock, copies, msix.Install(License(issuedAt: T0), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) }));
        }

        {
            string root = NewRoot("stamps-copy-ahead");
            var (msix, clock, copies, back) = CopyAheadThenLift(root);
            bool valid = new Entitlements(msix).Licensed;
            clock.Advance(Day);
            bool later = new Entitlements(Store(root, clock, userMirror: copies)).Licensed;
            Check("a registry copy created ahead of the lift's clock, then an MSIX-style lift: the file is valid, also a day later; the lift is stamped no earlier than the copy",
                  back is { Installed: true, Validity: null } && valid && later && copies.Entries.ContainsKey(A1) &&
                  TombstoneOf(root, A1) is { LiftedUtc: { } lifted } && lifted == T0 + 3 * Hour, back.Validity?.Message ?? back.Message ?? "");
        }
        {
            // a deactivation made after that lift, the clock still behind the lift's stamp, that stops after its first step
            string root = NewRoot("stamps-deactivation-after-lift");
            var (msix, clock, copies, back) = CopyAheadThenLift(root);
            clock.Advance(TimeSpan.FromMinutes(1));
            try { msix.DeactivateLocally(A1, Number, ClientDocuments.Deactivation(new DeactivationProof(A1, Bytes(2))), step => { if (step == 1) throw new Crash(); }); }
            catch (Crash) { /* a crash after step 1 */ }
            var kept = Store(root, clock, userMirror: copies).ReadState(M1).PendingDeactivations;
            var restarted = Store(root, clock, userMirror: copies);
            restarted.FinishOutbox(out int finished);
            Check("…a deactivation made after it, the clock still behind the lift's stamp, is stamped after the lift: kept (never taken for a stale one) and finished at the next start",
                  back.Installed && kept.Count == 1 && kept[0].CreatedUtc == T0 + 3 * Hour + oneSecond && finished == 1 &&
                  TombstoneOf(root, A1) is { Reason: TombstoneReason.Deactivated, LiftedUtc: null } && !new Entitlements(restarted).Licensed,
                  $"kept {kept.Count} ({kept.FirstOrDefault()?.CreatedUtc}), finished {finished}");
        }
        {
            // an administrator's process with the clock 2 h fast installs a file for all users and deactivates it: the
            // machine-wide tombstone and this user's are stamped T0 + 2 h; with the clock corrected, this user (not
            // elevated, so it can't change the machine-wide entry) activates again at T0
            string root = NewRoot("stamps-machine-ahead");
            MachineFolders(root);
            var admin = Store(root, new ManualClock(T0 + 2 * Hour), elevated: true, adminFolders: true);
            var installed = admin.Install(License(issuedAt: T0 - Day), new InstallOptions { MachineWide = true });
            var stopped = admin.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: true, recordLastStop: true);
            string machineTombstone = MachineTombstonePath(root, A1);
            bool written = File.Exists(machineTombstone) && installed.Path != null && !File.Exists(installed.Path);
            var user = Store(root, new ManualClock(T0), adminFolders: true);
            var back = user.Install(License(issuedAt: T0), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
            Check("a machine-wide entry created ahead of a non-elevated lift's clock: the file is valid; the lift is stamped no earlier than that entry, which it may not change",
                  installed.Installed && stopped.Ok && written && back is { Installed: true, Validity: null } && new Entitlements(user).Licensed &&
                  TombstoneEntry.TryParse(File.ReadAllText(machineTombstone)) is { LiftedUtc: null } &&
                  TombstoneOf(root, A1) is { LiftedUtc: { } lifted } && lifted == T0 + 2 * Hour,
                  $"{installed.Message} | {stopped.Message} | written {written} | {back.Validity?.Message ?? back.Message}");
        }
        {
            // the machine-wide entry is lifted by an administrator's process whose clock was 2 h fast; with the clock
            // corrected, this user (not elevated) applies a removed stop: its new tombstone stands against that lift
            string root = NewRoot("stamps-new-after-lift");
            MachineFolders(root);
            var fast = new ManualClock(T0 + 2 * Hour);
            var admin = Store(root, fast, elevated: true, adminFolders: true);
            admin.Install(License(issuedAt: T0 - Day), new InstallOptions { MachineWide = true });
            admin.WriteTombstone(A1, Number, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
            fast.Advance(TimeSpan.FromMinutes(1));
            var back = admin.Install(License(issuedAt: T0), new InstallOptions { MachineWide = true, LiftTombstone = true, DeactivationKey = Bytes(2) });
            var liftedAt = T0 + 2 * Hour + TimeSpan.FromMinutes(1);
            bool bothLifted = TombstoneOf(root, A1)?.LiftedUtc == liftedAt && TombstoneEntry.TryParse(File.ReadAllText(MachineTombstonePath(root, A1)))?.LiftedUtc == liftedAt;
            var user = Store(root, new ManualClock(T0), adminFolders: true);
            bool validBefore = new Entitlements(user).Licensed;
            var stop = user.WriteTombstone(A1, Number, TombstoneReason.Removed, deleteFiles: true, recordLastStop: true);
            var status = new Entitlements(user).Status();
            Check("a new tombstone written after a lift while the clock is behind the lift's stamp stands: stamped 1 s after the lift, it refuses the file the lift brought back",
                  back.Installed && bothLifted && validBefore && stop.Ok && status.Reason?.Reason == LicenseFailure.Removed && File.Exists(back.Path) &&
                  TombstoneOf(root, A1) is { Reason: TombstoneReason.Removed, LiftedUtc: null } entry && entry.Created == liftedAt + oneSecond,
                  $"lifted {bothLifted}, valid before {validBefore}, {status.Reason?.Message ?? "licensed"}");
        }
        {
            // an HKLM copy that an elevated process wrote while its clock was an hour fast, and no tombstone file (the state
            // folder was lost since); a process that may change neither copy activates again at T0
            string root = NewRoot("stamps-hklm-copy-ahead");
            var hklm = new MemoryMirror(canWrite: false);
            hklm.Entries[A1] = new TombstoneEntry(A1, Number, TombstoneReason.Revoked, T0 + Hour, null);
            var user = Store(root, new ManualClock(T0), machineMirror: hklm);
            var before = user.Install(License(issuedAt: T0 - Day));
            var back = user.Install(License(issuedAt: T0), new InstallOptions { LiftTombstone = true, DeactivationKey = Bytes(2) });
            Check("an HKLM copy created ahead of a lift by a process that can't change it: it refuses the file before the lift, and the lift makes the file valid",
                  before.Validity?.Reason == LicenseFailure.Revoked && back is { Installed: true, Validity: null } && new Entitlements(user).Licensed &&
                  hklm.Entries.ContainsKey(A1) && TombstoneOf(root, A1)?.LiftedUtc == T0 + Hour, back.Validity?.Message ?? back.Message ?? "");
        }
    }

    // the machine-wide folders, made by the test (it isn't elevated; the stores it uses count them as an administrator's)
    private static void MachineFolders(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "machine", "licenses"));
        Directory.CreateDirectory(Path.Combine(root, "machine", "state", Tombstones.FolderName));
    }

    private static string MachineTombstonePath(string root, string activationId) =>
        Path.Combine(root, "machine", "state", Tombstones.FolderName, Tombstones.FileName(activationId));

    // ---- retiring a stranded file (§8.5 R4 rule 1, §8.9) -----------------------------------------------------------------

    private static void RetireStranded()
    {
        foreach (var (what, before) in new[] { ("another m1 (a Windows reset)", new Computer(OtherM1, H1, Host)), ("another h1 (a motherboard swap)", new Computer(M1, OtherH1, Host)) })
        {
            string root = NewRoot("retire-" + (before.M1 == M1 ? "h1" : "m1"));
            var clock = new ManualClock(T0);
            var old = Store(root, clock, before).Install(License(B1, m1: before.M1, h1: before.H1));
            var store = Store(root, clock);
            var refusal = new Entitlements(store).Status().Files.SingleOrDefault(f => f.Terms?.ActivationId == B1)?.Refusal?.Reason;
            var r = store.Install(License(A1), new InstallOptions { Retire = (B1, Number) });
            Check($"a retire deletes this computer's file stranded by {what} and tombstones its activation",
                  old.Installed && refusal is LicenseFailure.OtherComputer or LicenseFailure.HardwareChanged && r.Installed && !File.Exists(old.Path) &&
                  TombstoneOf(root, B1)?.Reason == TombstoneReason.Deactivated, $"{refusal}, {r.Message}");
        }
        {
            string root = NewRoot("retire-machine-wide");
            var clock = new ManualClock(T0);
            string machineFile = Path.Combine(root, "machine", "licenses", $"{Number}.{B1}.fslic");
            Directory.CreateDirectory(Path.GetDirectoryName(machineFile)!);
            File.WriteAllText(machineFile, License(B1, m1: OtherM1));
            var r = Store(root, clock).Install(License(A1), new InstallOptions { Retire = (B1, Number) });
            Check("…a stranded copy for all users, unelevated: tombstoned for this user, and the file stays (only an administrator may delete it)",
                  r.Installed && File.Exists(machineFile) && TombstoneOf(root, B1)?.Reason == TombstoneReason.Deactivated &&
                  Files(Path.Combine(root, "machine", "state", "tombstones")).Length == 0, r.Message ?? "");
        }
    }

    // ---- machine-wide tombstones need a folder only an administrator could make (§8.5) ------------------------------------

    private static void UnsafeMachineTombstones()
    {
        var (_, _, clock, root) = Fresh("machine-tombstones-unsafe", A1);
        string dir = Path.Combine(root, "machine", "state", "tombstones");
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows())
        {
            // owned by this user, whether or not the selftest runs elevated
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            security.SetOwner(WindowsIdentity.GetCurrent().User!);
            info.SetAccessControl(security);
        }
        else File.SetUnixFileMode(dir, (UnixFileMode)0b111_111_111);   // writable by anyone
        File.WriteAllText(Path.Combine(dir, Tombstones.FileName(A1)), new TombstoneEntry(A1, Number, TombstoneReason.Revoked, T0, null).ToText());
        var status = new Entitlements(Store(root, clock)).Status();
        Check("machine-wide tombstones in a folder a standard user could have made are skipped with a problem: a planted \"revoked\" refuses nothing",
              status.Licensed && status.Problems.Any(p => p == $"The folder for all users' license records ({dir}) isn't safe to use, so it is skipped; ask an administrator to check it."),
              string.Join(" | ", status.Problems));
    }

    // ---- state and tombstone files a newer version wrote (§3.1) -------------------------------------------------------------

    private static void NewerFiles()
    {
        const string newerText = "This license state was written by a newer version of Film Sense.";
        {
            var (_, _, clock, root) = Fresh("newer-state", A1);
            string path = StatePath(root);
            string newer = $"{{\n  \"fmt\": \"FilmSense-LicenseState-2\",\n  \"deactivationKeys\": {{ \"{A1}\": \"{Key(1)}\" }},\n  \"somethingNew\": true\n}}\n";
            File.WriteAllText(path, newer);
            var fresh = Store(root, clock);
            var snapshot = fresh.Snapshot();
            var write = fresh.UpdateState(s => { s.Check = s.Check with { Host = "older" }; return true; });
            var install = fresh.Install(License(A2, number: Number2));
            var status = new Entitlements(fresh).Status();
            Check("a state file a newer version wrote (fmt FilmSense-LicenseState-2): readers say so and take nothing from it, and every write is refused with that sentence",
                  snapshot.Problems.Contains(newerText) && snapshot.State.DeactivationKeys.Count == 0 && status.Licensed &&
                  write is { Ok: false, Message: newerText } && install is { Installed: false, Message: newerText } && !File.Exists(LicensePath(root, A2)),
                  $"{write.Message} | {install.Message} | {string.Join(" | ", snapshot.Problems)}");
            Check("…and the file is left exactly as it was: not renamed, no .corrupt-1, no temp left",
                  File.ReadAllText(path) == newer && !File.Exists(path + ".corrupt-1") && Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0);
        }
        {
            var (_, _, clock, root) = Fresh("newer-tombstone", A1);
            const string id = "cmselftestnewer000000001";
            string path = Path.Combine(root, "state", "tombstones", Tombstones.FileName(id));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string newer = $"{{\n  \"fmt\": \"FilmSense-Tombstones-2\",\n  \"activationId\": \"{id}\",\n  \"reason\": \"paused\"\n}}\n";
            File.WriteAllText(path, newer);
            var fresh = Store(root, clock);
            var status = new Entitlements(fresh).Status();
            var write = fresh.ApplyAnswer(Answer(A1, CheckInStatus.Active, clock.Now));   // a writer reads the tombstones
            Check("a tombstone file a newer version wrote is skipped with a problem, and kept as it is (a writer doesn't rename it)",
                  status.Licensed && status.Problems.Contains($"The tombstone {path} was written by a newer version of Film Sense and is skipped.") &&
                  write is { Applied: true } && File.ReadAllText(path) == newer && !File.Exists(path + ".corrupt-1"), string.Join(" | ", status.Problems));
        }
    }

    // ---- numbers out of range (§8.6: never fatal) ------------------------------------------------------------------------------

    private static void OutOfRangeNumbers()
    {
        var (store, _, clock, root) = Fresh("numbers-out-of-range", A1);
        store.UpdateState(s =>
        {
            s.PendingDeactivations.Add(new PendingDeactivation(A2, Number2, "{}", 1, null, CreatedUtc: clock.Now));
            s.ClockSkew = new ClockSkew(5, clock.Now);
            return true;
        });
        string path = StatePath(root);
        string text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace("\"seconds\": 5,", "\"seconds\": 99999999999999999999,").Replace("\"attempts\": 1,", "\"attempts\": 18446744073709551616,"));
        LicenseState? read = null;
        LicensingStatus? status = null;
        StoreResult? write = null;
        StartDecision? decision = null;
        string error = "";
        try
        {
            var fresh = Store(root, clock);
            read = fresh.ReadState(M1);
            status = new Entitlements(fresh).Status();
            write = fresh.UpdateState(s => { s.Check = s.Check with { Host = "after" }; return true; });
            decision = new Entitlements(Store(root, clock)).DecideAtStart();
        }
        catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
        Check("integers past 64 bits in clockSkew.seconds and pendingDeactivations[].attempts: no exception, they read as absent, and the file isn't damaged",
              error.Length == 0 && text.Contains("\"seconds\": 5,") && text.Contains("\"attempts\": 1,") && read is { ClockSkew: null } && read.PendingDeactivations.Single().Attempts == 0 &&
              status is { Licensed: true } && status.Problems.Count == 0 && write is { Ok: true } && !File.Exists(path + ".corrupt-1") &&
              decision is { Open: true, PassedOnFault: false }, error.Length > 0 ? error : string.Join(" | ", status?.Problems ?? []));
    }

    private static IEnumerable<(string Kind, Func<byte[], byte[]> Damage)> Damages() =>
    [
        ("zero-byte", _ => []),
        ("truncated", bytes => bytes[..(bytes.Length / 2)]),
        ("garbage", _ => [0x7B, 0xFF, 0xFE, 0x00, .. "not JSON at all"u8, 0xC3, 0x28]),
    ];

    private static void LegacyDenyAcl()
    {
        string root = NewRoot("legacy-acl");
        string legacy = Path.Combine(root, "legacy", "license.fslic");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, License());
        using var denied = DenyReads(legacy);
        if (!denied.Applied)
        {
            Console.WriteLine("SKIP  a legacy file with a deny ACL (this process can read any file)");
            return;
        }
        LicensingStatus? status = null;
        string error = "";
        try { status = new Entitlements(Store(root, new ManualClock(T0), legacy: [legacy])).Status(); }
        catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
        var candidate = status?.Files.SingleOrDefault(f => f.Candidate.Path == legacy)?.Candidate;
        Check("a legacy file with a deny ACL is skipped with a reason, never thrown",
              error.Length == 0 && candidate is { Location: LicenseLocation.Legacy, Terms: null, ReadError: { } why } &&
              why == $"Couldn't read {legacy}: access was denied." && status!.Problems.Contains(why) && !status.Licensed,
              error.Length > 0 ? error : candidate?.ReadError ?? "no candidate");
    }

    // ---- licensing faults (§8.12c) ------------------------------------------------------------------------------------

    private static void LicensingFaults()
    {
        string root = NewRoot("faults");
        var clock = new ManualClock(T0);
        var store = Store(root, clock);
        store.Install(License());
        var first = new Entitlements(store).DecideAtStart();
        clock.Advance(TimeSpan.FromMinutes(30));
        new Entitlements(store).DecideAtStart();
        bool hourly = State(root).LastLicensedUtc == T0;
        clock.Advance(TimeSpan.FromMinutes(31));
        new Entitlements(store).DecideAtStart();
        Check("a licensed start records lastLicensedUtc, at most once an hour",
              first is { Open: true, Licensed: true, PassedOnFault: false } && hourly && State(root).LastLicensedUtc == T0 + TimeSpan.FromMinutes(61));

        // the SDK's Guard as step 6 builds it on DecideAtStart: open, or the not-activated text
        string Guard(Entitlements e) => e.DecideAtStart() is { Open: true } ? "passes" : Entitlements.SdkNotActivatedMessage;
        // the rule is |now − lastLicensedUtc| ≤ 30 days: a lastLicensedUtc in the future (the clock set back since) counts too
        var second = TimeSpan.FromSeconds(1);
        foreach (var (what, last, passes) in new (string, DateTimeOffset?, bool)[]
                 {
                     ("within 30 days", clock.Now - 10 * Day, true),
                     ("30 days less 1 second ago", clock.Now - 30 * Day + second, true),
                     ("exactly 30 days ago", clock.Now - 30 * Day, true),
                     ("30 days and 1 second ago", clock.Now - 30 * Day - second, false),
                     ("older than 30 days", clock.Now - 31 * Day, false),
                     ("10 days in the future (the clock was set back since)", clock.Now + 10 * Day, true),
                     ("30 days less 1 second in the future", clock.Now + 30 * Day - second, true),
                     ("30 days and 1 second in the future", clock.Now + 30 * Day + second, false),
                     ("missing", null, false),
                 })
        {
            store.UpdateState(s => { s.LastLicensedUtc = last; return true; });
            var faulty = new Entitlements(Store(root, clock, faults: new FaultInjector("load")));
            var decision = faulty.DecideAtStart();
            string guard = Guard(faulty);
            Check(passes
                      ? $"an exception injected into the store's load lets the Guard pass when lastLicensedUtc is {what}"
                      : $"an exception injected into the store's load refuses with the not-activated text when lastLicensedUtc is {what}",
                  decision.Fault is InvalidOperationException && decision.PassedOnFault == passes && decision.Open == passes &&
                  guard == (passes ? "passes" : "FS SDK is not activated on this computer; run filmsense license activate."),
                  $"{guard} (last {decision.LastLicensedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "none"})");
        }

        {
            // the fault path reads lastLicensedUtc on its own, capped like every reader: a state.json past the cap is skipped
            var (plain, _, _, plainRoot) = Fresh("faults-plain-read", A1);
            plain.UpdateState(s => { s.LastLicensedUtc = T0 - Day; return true; });
            plain.UpdateState(s => { s.Check = s.Check with { Host = "next" }; return true; });   // the .bak keeps T0 - Day too
            bool normal = plain.ReadLastLicensedUtcSafely() == T0 - Day;
            var big = State(plainRoot);
            big.LastLicensedUtc = T0;
            File.WriteAllText(StatePath(plainRoot), big.ToText() + new string(' ', LicenseStore.MaxStateFileBytes));
            Check("the fault path's own read of lastLicensedUtc skips a state file past the size cap and uses the .bak's",
                  normal && plain.ReadLastLicensedUtcSafely() == T0 - Day);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static void Group(string name, Action run)
    {
        Console.WriteLine($"-- {name}");
        try { run(); }
        catch (Exception ex) { Check($"{name}: no unexpected exception", false, ex.ToString()); }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : "  [" + detail + "]")}");
    }

    private static bool IsInside(string path, string folder)
    {
        string p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string f = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(f, LicenseStore.PathComparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static string NewRoot(string name)
    {
        string root = Path.Combine(_run, name);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <param name="adminFolders">The machine-wide folders count as ones only an administrator could have made (the test
    /// made them, unelevated); otherwise the real owner check applies.</param>
    /// <param name="adminFolder">Which folders count as an administrator's, folder by folder (overrides
    /// <paramref name="adminFolders"/>).</param>
    private static LicenseStoreOptions Options(string root, TimeProvider clock, Computer pc, Func<string?>? os = null, bool elevated = false,
                                               FaultInjector? faults = null, IReadOnlyList<string>? legacy = null, string? machineLicenses = null,
                                               ITombstoneMirror? userMirror = null, ITombstoneMirror? machineMirror = null, bool adminFolders = false,
                                               Func<string, bool>? adminFolder = null)
    {
        var options = new LicenseStoreOptions
        {
            UserRoot = root,
            UserLicensesDir = Path.Combine(root, "licenses"),
            UserStateDir = Path.Combine(root, "state"),
            MachineLicensesDir = machineLicenses ?? Path.Combine(root, "machine", "licenses"),
            MachineStateDir = Path.Combine(root, "machine", "state"),
            LegacyFiles = legacy ?? [],
            EnvironmentLicense = null,
            Clock = clock,
            ReadOsMachineId = os ?? (() => pc.M1),
            ReadHardwareId = () => pc.H1,
            ReadHostName = () => pc.Host,
            ReadLegacyId = () => pc.M1,
            IsMacOS = false,
            IsElevated = () => elevated,
            UserMirror = userMirror,
            MachineMirror = machineMirror,
            Faults = faults,
        };
        if (adminFolder != null) return options with { IsAdministratorsFolder = adminFolder };
        return adminFolders ? options with { IsAdministratorsFolder = _ => true } : options;
    }

    private static LicenseStore Store(string root, TimeProvider clock, Computer? pc = null, Func<string?>? os = null, bool elevated = false,
                                      FaultInjector? faults = null, IReadOnlyList<string>? legacy = null, string? machineLicenses = null,
                                      ITombstoneMirror? userMirror = null, ITombstoneMirror? machineMirror = null, bool adminFolders = false,
                                      Func<string, bool>? adminFolder = null) =>
        new(Options(root, clock, pc ?? ThisPc, os, elevated, faults, legacy, machineLicenses, userMirror, machineMirror, adminFolders, adminFolder));

    private static (LicenseStore Store, Entitlements Ent, ManualClock Clock, string Root) Fresh(string name, params string[] activations)
    {
        string root = NewRoot(name);
        var clock = new ManualClock(T0);
        var store = Store(root, clock);
        foreach (string activation in activations)
        {
            var r = store.Install(License(activation, number: activation == A2 ? Number2 : Number));
            if (!r.Installed) throw new InvalidOperationException($"setup: {r.Message}");
        }
        return (store, new Entitlements(store), clock, root);
    }

    private static CheckInAnswer Answer(string activationId, string status, DateTimeOffset serverTime) => new(activationId, Nonce, serverTime, status);

    private static string LicensePath(string root, string activationId) =>
        Path.Combine(root, "licenses", $"{(activationId == A2 ? Number2 : Number)}.{activationId}.fslic");

    private static LicenseState State(string root, string? m1 = null)
    {
        string path = StatePath(root, m1);
        return File.Exists(path) ? LicenseState.Parse(File.ReadAllText(path)) : new LicenseState();
    }

    private static string StatePath(string root, string? m1 = null) => Path.Combine(root, "state", m1 ?? M1, LicenseStore.StateFileName);

    /// <summary>A throwaway deactivation key: 32 bytes of <paramref name="fill"/>, and its base64 as the state keeps it.</summary>
    private static byte[] Bytes(int fill) => Enumerable.Repeat((byte)fill, ClientDocuments.DeactivationKeyBytes).ToArray();

    private static string Key(int fill) => Convert.ToBase64String(Bytes(fill));

    private static TombstoneEntry? TombstoneOf(string root, string activationId)
    {
        string path = Path.Combine(root, "state", "tombstones", Tombstones.FileName(activationId));
        return File.Exists(path) ? TombstoneEntry.TryParse(File.ReadAllText(path)) : null;
    }

    private static DateTimeOffset? IssuedAt(string path) => LicenseTerms.Read(File.ReadAllText(path)).IssuedAt;

    private static string[] Files(string dir, string pattern = "*") => Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : [];

    private static string Time(DateTimeOffset t) => LicenseState.TimeText(t);

    /// <summary>A License-2 as the server writes it (spec §3.4: the 12 keys in order), signed with the throwaway t-prod key.</summary>
    private static string License(string activationId = A1, string expires = NoEnd, DateTimeOffset? issuedAt = null, string? m1 = null, string? h1 = H1,
                                  bool whiteLabel = false, bool trial = false, string number = Number, byte dkhFill = 9, string licensee = "Self Test Optics",
                                  string[]? features = null) =>
        Envelope(Prod, "t-prod", LicenseFormats.License2, new JObject
        {
            ["fmt"] = LicenseFormats.License2,
            ["id"] = number,
            ["licensee"] = licensee,
            ["features"] = new JArray(features ?? ["ai", "sdk", "studio"]),
            ["whiteLabel"] = whiteLabel,
            ["trial"] = trial,
            ["expires"] = expires,
            ["issuedAt"] = Time(issuedAt ?? T0 - 2 * Day),
            ["machines"] = new JArray(m1 ?? M1),
            ["hardwareId"] = h1 is null ? JValue.CreateNull() : h1,
            ["activationId"] = activationId,
            ["dkh"] = Convert.ToBase64String(Enumerable.Repeat(dkhFill, 32).ToArray()),
        }.ToString(Formatting.None));

    /// <summary>A CheckIn-1 payload (spec §3.6: the 5 keys in order).</summary>
    private static string CheckIn(string activationId, string nonce, DateTimeOffset serverTime, string status) => new JObject
    {
        ["fmt"] = LicenseFormats.CheckIn1, ["activationId"] = activationId, ["nonce"] = nonce, ["serverTime"] = Time(serverTime), ["status"] = status,
    }.ToString(Formatting.None);

    private static string Envelope(ECDsa key, string kid, string format, string payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        return new JObject
        {
            ["format"] = format,
            ["kid"] = kid,
            ["payload"] = Convert.ToBase64String(bytes),
            ["signature"] = Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";
    }

    // this tool again, as a child process (fslicense.exe, or "dotnet fslicense.dll")
    private static Process StartSelf(params string[] args)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = false, RedirectStandardOutput = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = exe;
            info.ArgumentList.Add(typeof(SelfTest).Assembly.Location);
        }
        else info.FileName = exe;
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Couldn't start a writer process.");
    }

    private static bool MakeJunction(string link, string target, out string why)
    {
        why = "";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string arg in new[] { "/c", "mklink", "/J", link, target }) info.ArgumentList.Add(arg);
                using var p = Process.Start(info)!;
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(30_000);
                why = output.Trim();
            }
            else Directory.CreateSymbolicLink(link, target);
            return Directory.Exists(link) && (new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex)
        {
            why = ex.Message;
            return false;
        }
    }

    // only this user (and SYSTEM, on Windows) may open the folder; its ACL doesn't inherit anything wider
    private static bool OwnerOnly(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectoryInfo(dir).GetAccessControl();
            var me = WindowsIdentity.GetCurrent().User!;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            int count = 0;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow || !(rule.IdentityReference.Equals(me) || rule.IdentityReference.Equals(system))) return false;
                count++;
            }
            return security.AreAccessRulesProtected && count > 0;
        }
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(dir) & others) == 0;
    }

    /// <summary>A deny ACE (or mode bits) the test puts on a path and takes off again.</summary>
    private sealed class Denial(Action undo, bool applied) : IDisposable
    {
        public bool Applied { get; } = applied;
        public void Dispose() => undo();
    }

    // something that keeps a file from being deleted until disposed: on Windows a handle without FILE_SHARE_DELETE (a virus
    // scanner, say); elsewhere a handle never stops a delete, so its folder is made read-only (which root ignores)
    private static Denial HoldAgainstDelete(string file)
    {
        if (!OperatingSystem.IsWindows()) return DenyWrites(Path.GetDirectoryName(file)!);
        var holder = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new Denial(holder.Dispose, true);
    }

    // the same folder through this computer's own administrative share (\\localhost\C$\…), an SMB path, when it can be
    // reached; null elsewhere
    private static string? LoopbackShare(string dir)
    {
        if (!OperatingSystem.IsWindows() || Path.GetFullPath(dir) is not [var drive, ':', '\\', ..] full) return null;
        try
        {
            string unc = $@"\\localhost\{char.ToUpperInvariant(drive)}${full[2..]}";
            return Directory.Exists(unc) ? unc : null;
        }
        catch (Exception) { return null; }
    }

    // a folder this user can't create anything in (Windows: deny ACE; elsewhere 0555, which root ignores)
    private static Denial DenyWrites(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(dir);
            var me = WindowsIdentity.GetCurrent().User!;
            var rule = new FileSystemAccessRule(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.WriteData |
                                                    FileSystemRights.AppendData, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return new Denial(() =>
            {
                if (!OperatingSystem.IsWindows()) return;
                var s = info.GetAccessControl();
                s.RemoveAccessRule(rule);
                info.SetAccessControl(s);
            }, true);
        }
        var mode = File.GetUnixFileMode(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return new Denial(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, mode); }, !Environment.IsPrivilegedProcess);
    }

    // a file this user can't read (Windows: deny ReadData; elsewhere mode 000, which root ignores)
    private static Denial DenyReads(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(file);
            var me = WindowsIdentity.GetCurrent().User!;
            var rule = new FileSystemAccessRule(me, FileSystemRights.ReadData, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return new Denial(() =>
            {
                if (!OperatingSystem.IsWindows()) return;
                var s = info.GetAccessControl();
                s.RemoveAccessRule(rule);
                info.SetAccessControl(s);
            }, true);
        }
        var mode = File.GetUnixFileMode(file);
        File.SetUnixFileMode(file, UnixFileMode.None);
        return new Denial(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, mode); }, !Environment.IsPrivilegedProcess);
    }
}
