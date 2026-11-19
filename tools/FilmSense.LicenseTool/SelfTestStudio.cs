using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using FilmSense.Licensing;
using FilmSenseStudio.Services;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense selftest-studio [--root &lt;dir&gt;]</c> (licensing spec §10 step 16, FS Studio's side): the product's
/// LicensingService and its UI texts (FilmSenseStudio/Services/LicensingService.cs and LicensingViews.cs, compiled into
/// this tool; they hold no UI types), against the in-process stub server of selftest-net (<see cref="NetStub"/>), which
/// signs with a throwaway key trusted via LicenseTrust.UseForTesting, and a fake clock. It covers the start-up decision
/// with the build switch on and off (§8.12a, every reason row), the License page's status, rows, notices, term warnings,
/// nav dot and status bar (§8.12), the status card beside the Activate card, builds that trust no key (no License page,
/// §9.2 L1), activation and its failure texts, request files and license files with no network, deactivation, Details
/// and Copy details, the 2 s machine-id wait (§8.4), running sessions (§8.12b) and licensing faults (§8.12c). The checks that need a packaged deploy, an MSIX reinstall, the Mac or a real server are left to those runs.
/// Nothing reaches licensing.filmsense.com or licensing.film-sense.com: the services get the stub's address, any request
/// to a compiled host throws, and FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER point at the run folder and the stub. The
/// folder is deleted when every check passes.
/// </summary>
internal static class SelfTestStudio
{
    private const string Number = "FSL-20261201-S7Q4MX", Number2 = "FSL-20261201-S2HT9P", Number3 = "FSL-20261201-S3Z8RD";
    private const string Key1 = "FSK-S7Q4M-XH2PZ-9WJ3R-TV8CD", Key2 = "FSK-S2HT9-PQ4MZ-7XK3R-CV8DA", Key3 = "FSK-S3Z8R-D4MPX-2HJ7T-KV9WC";
    private const string Host = "STUDIOTEST-PC", H1 = "FS-0123456789ABCDEF0123", OtherH1 = "FS-89ABCDEF0123456789AB";
    private static readonly string M1 = MachineIdentity.FromRaw("STUDIOTEST-PC-1"), M1b = MachineIdentity.FromRaw("STUDIOTEST-PC-2"),
                                   OtherM1 = MachineIdentity.FromRaw("SOMEONE-ELSES-PC");
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    // 10 h behind UTC: a notice that begins at 05:00Z stops after a time whose local date is the day before its UTC date
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("FS-Test-10", TimeSpan.FromHours(-10), "FS Test -10", "FS Test -10");

    private static readonly ECDsa Prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);   // signs as t-prod, trusted here only
    private static string ProdSpki => Convert.ToBase64String(Prod.ExportSubjectPublicKeyInfo());
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static int _pass, _fail;
    private static string _run = "";
    private static readonly object Out = new();

    public static int Run(string? root)
    {
        string full = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), "fslic-selftest-studio"));
        string real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".filmsense"));
        if (IsInside(full, real))
        {
            Console.Error.WriteLine($"selftest-studio: {full} is inside the real license store ({real}); give it a temporary folder.");
            return 2;
        }
        _run = Path.Combine(full, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}");
        Directory.CreateDirectory(_run);
        Environment.SetEnvironmentVariable("FILMSENSE_HOME", _run);
        foreach (string name in new[] { "FILMSENSE_LICENSE", "FILMSENSE_LICENSE_OFFLINE", "FILMSENSE_LICENSE_PROXY", "FILMSENSE_LICENSE_KEY", "HTTP_PROXY", "HTTPS_PROXY",
                                        "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            Environment.SetEnvironmentVariable(name, null);
        FilmSenseStudio.Services.AppPaths.LocalDataFolder = Path.Combine(_run, "appdata");   // anything logged lands here
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);   // the texts' "·", "…" and "§"
        LicensingClient.BlockCompiledHostsForTesting = true;
        var watch = Stopwatch.StartNew();

        using (LicenseTrust.UseForTesting([TrustedKey.Production("t-prod", ProdSpki)]))
        using (var envStub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow))
        {
            Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_SERVER", envStub.Base.AbsoluteUri);
            Console.WriteLine($"selftest-studio: {LicenseTrust.BuildMarker}, build switch {(LicensingService.BuildEnforced ? "on" : "off")}, folder {_run}, throwaway keys only");

            Group("the build switch, and starts with no license (§8.12, §8.12a)", NoLicenseStartsAsync);
            Group("a build that trusts no license key shows no License page (§8.12, §9.2 L1)", BuildsWithoutKeys);
            Group("the activation screen's reasons (§8.12a table)", ReasonsAsync);
            Group("beside the Activate card the status has no Activate button of its own (§8.12, §8.12a)", BesideActivateCard);
            Group("no network: request file and license file (step 16 check 1)", OfflineAsync);
            Group("activating, and the shell opens without a restart (step 16 check 2)", ActivateAsync);
            Group("activation failures: one sentence plus buttons (§8.12)", ActivationFailuresAsync);
            Group("30 days without network change nothing (step 16 check 3)", NoNetworkThirtyDaysAsync);
            Group("a portal removal: notice, stop 3 days later, Undo (step 16 checks 4, 5, 7)", RemovalAsync);
            Group("notice texts and term warnings (step 16 check 5)", TextsAsync);
            Group("marked turned off: activation screen, a check opens the shell (step 16 check 6)", TurnedOffAsync);
            Group("licensing faults (§8.12c, step 16 check 8)", Faults);
            Group("the machine id waits at most 2 s (§8.4, step 16 check 10)", MachineIdWaitAsync);
            Group("the License page: rows, Details, Copy details, shared PC (step 16 check 11)", PageAsync);
            Group("deactivating (§8.12, §8.9)", DeactivationAsync);
            Group("the status is re-read once a minute; Changed goes through the UI thread", RefreshAsync);
            Group("the license key field (§8.12)", KeyField);
        }
        LicensingClient.BlockCompiledHostsForTesting = false;

        Console.WriteLine($"selftest-studio: {_pass} passed, {_fail} failed ({watch.Elapsed.TotalSeconds:0.0} s)");
        if (_fail == 0)
        {
            try { Directory.Delete(_run, recursive: true); }
            catch (Exception ex) { Console.WriteLine($"selftest-studio: couldn't delete {_run}: {ex.Message}"); }
        }
        else Console.WriteLine($"selftest-studio: kept {_run} for inspection");
        return _fail == 0 ? 0 : 1;
    }

    // ---- starts with no license ---------------------------------------------------------------------------------------

    private static async Task NoLicenseStartsAsync()
    {
        using (var rig = Rig.Create("none-enforced"))
        {
            var s = rig.Start(enforced: true);
            var v = s.View;
            Check("switch on, no license: only the activation screen (StartWithShell false), with the reason \"FS Studio is not activated on this computer.\" [Activate]",
                  !s.StartWithShell && !s.ShellShown && v.Known && !v.Licensed && Is(v.Status, StudioLicenseTexts.NotActivated, LicenseAction.Activate),
                  Describe(v.Status));
            Check("… no status bar line, no nav dot, nothing to list", v.StatusBarText is null && !v.Attention && v.Licenses.Length == 0 && v.Notice is null && v.Term is null);
            Check("… the start was local: no request reached the server", rig.Stub.Requests.IsEmpty);
            // the first check runs 5 s after start; with no file there is nothing to send
            await rig.StepAsync(TimeSpan.FromSeconds(6));
            Check("… and the first check 5 s later has nothing to send", rig.Stub.Requests.IsEmpty && s.Scheduler?.Runs == 1, $"{s.Scheduler?.Runs} runs");
        }
        using (var rig = Rig.Create("none-off"))
        {
            var s = rig.Start(enforced: false);
            var v = s.View;
            Check("switch off, no license: FS Studio opens normally (the shell), the License page shows the reason and the Activate card",
                  s.StartWithShell && s.ShellShown && v.ActivateCardShown && Is(v.Status, StudioLicenseTexts.NotActivated, LicenseAction.Activate));
            Check("… and never a status bar line or a nav dot for it", v.StatusBarText is null && !v.Attention);
            var check = await s.CheckInNowAsync();
            Check("… Check in now: \"This computer has no license to check in.\", and nothing is sent",
                  check.Message.Text == "This computer has no license to check in." && check.Message.Actions.Length == 0 && rig.Stub.Requests.IsEmpty,
                  Describe(check.Message));
        }
        // a service made with the defaults follows the build switch, which only the build sets (-p:FilmSenseLicensingEnforced)
        using (var rig = Rig.Create("build-switch"))
        {
            var s = rig.Start(enforced: null);
            Check($"the build's own switch (FilmSenseLicensingEnforced={(LicensingService.BuildEnforced ? "true" : "false")}): with no license, {(LicensingService.BuildEnforced ? "only the activation screen" : "the shell")}",
                  s.Enforced == LicensingService.BuildEnforced && s.StartWithShell == !LicensingService.BuildEnforced);
        }
#if !FS_LICENSING_ENFORCED
        Check("a build without -p:FilmSenseLicensingEnforced=true has the switch off (Debug, and every release before launch step L7)", !LicensingService.BuildEnforced);
#endif
    }

    // ---- a build that trusts no key: no License page --------------------------------------------------------------------

    private static void BuildsWithoutKeys()
    {
        Check("HasLicensing: a build trusting a key (dev-1, or the production keys from L1) shows the License item, the Options card and the status-bar line; one trusting none shows none of them, unless the build switch is on",
              LicensingService.HasLicensingFor(["dev-1"], false) && LicensingService.HasLicensingFor(["fs-2026-1", "fs-2027-1"], false) &&
              !LicensingService.HasLicensingFor([], false) && LicensingService.HasLicensingFor([], true));
        Check("… it follows the keys the build trusts now (here the selftest's throwaway key)", LicensingService.HasLicensing && LicenseTrust.Kids.Count > 0);
        using (LicenseTrust.UseForTesting([]))
            Check($"… with no trusted key (a release build before launch step L1): {(LicensingService.BuildEnforced ? "shown anyway, since the build switch is on" : "no License item, no Options card, no status-bar line")}",
                  LicenseTrust.Kids.Count == 0 && LicensingService.HasLicensing == LicensingService.BuildEnforced);
        Check("… and with the key trusted again, shown again", LicensingService.HasLicensing && LicenseTrust.Kids.SequenceEqual(["t-prod"]));

        string keySet = LicenseTrust.KeySet;
        string[] compiled = LicenseTrust.CompiledKeys.Select(k => k.Kid).ToArray();
        bool shows = LicensingService.HasLicensingFor(compiled, LicensingService.BuildEnforced);
        if (keySet == "dev")
            Check("this build (FS-LICENSE-KEYS=dev) trusts dev-1, so it shows the License page", compiled.Contains("dev-1") && shows, string.Join(", ", compiled));
        else if (compiled.Length == 0)
            Check($"this build (FS-LICENSE-KEYS=production, no production keys until L1) {(LicensingService.BuildEnforced ? "shows the License page, since the build switch is on" : "shows no License page")}",
                  shows == LicensingService.BuildEnforced);
        else
            Check($"this build (FS-LICENSE-KEYS=production, trusting {string.Join(", ", compiled)}) shows the License page", shows);
    }

    // ---- the status card beside the Activate card ---------------------------------------------------------------------

    private static void BesideActivateCard()
    {
        using (var rig = Rig.Create("beside-off"))
        {
            var v = rig.Start(enforced: false).View;
            Check("switch off, no license: the License page shows the Activate card, and above it \"FS Studio is not activated on this computer.\" with no button (the card's own Activate is the one)",
                  v.ActivateCardShown && Is(v.StatusBeside(v.ActivateCardShown), StudioLicenseTexts.NotActivated) && Is(v.Status, StudioLicenseTexts.NotActivated, LicenseAction.Activate),
                  Describe(v.StatusBeside(v.ActivateCardShown)));
        }
        using (var rig = Rig.Create("beside-on"))
        {
            var v = rig.Start(enforced: true).View;
            Check("the activation screen (switch on): the reason without an Activate button, the Activate card below it",
                  !rig.Service.StartWithShell && Is(v.StatusBeside(activateCardShown: true), StudioLicenseTexts.NotActivated), Describe(v.StatusBeside(activateCardShown: true)));
            Check("… the License page with the switch on, while its Activate card is hidden: the reason keeps [Activate], which shows the card",
                  !v.ActivateCardShown && Is(v.StatusBeside(v.ActivateCardShown), StudioLicenseTexts.NotActivated, LicenseAction.Activate), Describe(v.StatusBeside(v.ActivateCardShown)));
        }
        // the button sets of the §8.12a table: beside the card only Activate goes; with the card hidden nothing changes
        (LicenseAction[] Row, LicenseAction[] Beside)[] rows =
        [
            ([LicenseAction.Activate], []),
            ([LicenseAction.CheckInNow], [LicenseAction.CheckInNow]),
            ([LicenseAction.CheckInNow, LicenseAction.ContactFilmSense], [LicenseAction.CheckInNow, LicenseAction.ContactFilmSense]),
            ([LicenseAction.ContactFilmSense], [LicenseAction.ContactFilmSense]),
            ([], []),
        ];
        Check("every §8.12a row beside the Activate card: Activate goes, Check in now and Contact Film Sense stay, the sentence is the same; with the card hidden, nothing changes",
              rows.All(r =>
              {
                  var row = new LicenseMessage("x", r.Row, LicenseMessageKind.Warning);
                  var beside = StudioLicenseTexts.BesideActivateCard(row, activateCardShown: true);
                  return beside.Text == "x" && beside.Kind == row.Kind && beside.Actions.SequenceEqual(r.Beside) &&
                         ReferenceEquals(StudioLicenseTexts.BesideActivateCard(row, activateCardShown: false), row);
              }));
    }

    // ---- the reasons of §8.12a -----------------------------------------------------------------------------------------

    private static async Task ReasonsAsync()
    {
        async Task<(Rig Rig, string Id)> Licensed(string name, Action<StubLicense>? terms = null)
        {
            var rig = Rig.Create(name);
            var license = rig.Stub.Sell(Key1, Number);
            terms?.Invoke(license);
            rig.Start(enforced: true);
            var outcome = await rig.Service.ActivateAsync(Key1, "Lab PC");
            return (rig, outcome.Ok ? rig.Service.View.Licenses.Single().ActivationId! : throw new InvalidOperationException(outcome.Message.Text));
        }

        {
            var (rig, id) = await Licensed("reason-suspended");
            using var _ = rig;
            rig.Store.UpdateState(st => { st.Activation(id).Mark = LicenseMark.Suspended; return true; });
            var v = rig.Start(enforced: true).View;
            Check("marked turned off: \"This license is turned off.\" [Check in now]", !rig.Service.StartWithShell && Is(v.Status, StudioLicenseTexts.TurnedOff, LicenseAction.CheckInNow), Describe(v.Status));
            Check("… beside the Activate card it keeps [Check in now]", Is(v.StatusBeside(activateCardShown: true), StudioLicenseTexts.TurnedOff, LicenseAction.CheckInNow));
            rig.Store.UpdateState(st => { st.Activation(id).Mark = LicenseMark.Expired; return true; });
            v = rig.Start(enforced: true).View;
            Check("marked ended: \"This license has ended.\" [Check in now] [Contact Film Sense]",
                  Is(v.Status, StudioLicenseTexts.HasEnded, LicenseAction.CheckInNow, LicenseAction.ContactFilmSense), Describe(v.Status));
        }
        {
            var (rig, id) = await Licensed("reason-removed");
            using var _ = rig;
            rig.Store.WriteTombstone(id, Number, TombstoneReason.Removed, deleteFiles: false, recordLastStop: false);
            var v = rig.Start(enforced: true).View;
            Check("removed (a tombstone, the file still there): \"This computer is no longer on this license.\" [Activate]",
                  Is(v.Status, StudioLicenseTexts.NoLongerOnLicense, LicenseAction.Activate), Describe(v.Status));
            Check("… on the activation screen, beside the Activate card: the sentence alone", Is(v.StatusBeside(activateCardShown: true), StudioLicenseTexts.NoLongerOnLicense));
            rig.Store.WriteTombstone(id, Number, TombstoneReason.Removed, deleteFiles: true, recordLastStop: true);
            v = rig.Start(enforced: true).View;
            Check("removed (no file, lastStop removed): the same row", Is(v.Status, StudioLicenseTexts.NoLongerOnLicense, LicenseAction.Activate), Describe(v.Status));
        }
        {
            var (rig, id) = await Licensed("reason-revoked");
            using var _ = rig;
            rig.Store.WriteTombstone(id, Number, TombstoneReason.Revoked, deleteFiles: true, recordLastStop: true);
            var v = rig.Start(enforced: true).View;
            Check("revoked: \"This license has been revoked.\" [Contact Film Sense]", Is(v.Status, StudioLicenseTexts.Revoked, LicenseAction.ContactFilmSense), Describe(v.Status));
        }
        {
            var (rig, _) = await Licensed("reason-deactivated");
            using var __ = rig;
            await rig.Service.DeactivateAsync(Number);
            var v = rig.Start(enforced: true).View;
            Check("deactivated here (next start): \"FS Studio was deactivated on this computer.\" [Activate]",
                  !rig.Service.StartWithShell && Is(v.Status, StudioLicenseTexts.DeactivatedHere, LicenseAction.Activate), Describe(v.Status));
        }
        {
            var (rig, _) = await Licensed("reason-expired", l => l.Expires = "2026-12-10");
            using var __ = rig;
            rig.Clock.JumpWall(TimeSpan.FromDays(10));   // 2026-12-11
            var v = rig.Start(enforced: true).View;
            Check("date passed: \"Your license ended on Dec 10, 2026.\" [Check in now] [Contact Film Sense]",
                  Is(v.Status, "Your license ended on Dec 10, 2026.", LicenseAction.CheckInNow, LicenseAction.ContactFilmSense), Describe(v.Status));
            rig.Store.UpdateState(st => { st.ClockSkew = new ClockSkew(7200, LicenseState.WholeSeconds(rig.Clock.Now - TimeSpan.FromHours(2))); return true; });
            v = rig.Start(enforced: true).View;
            Check("clock ahead (a skew of 2 h measured within 24 h): \"This computer's clock is ahead; correct the date and time.\", no button",
                  Is(v.Status, StudioLicenseTexts.ClockAhead), Describe(v.Status));
        }
        {
            var (rig, _) = await Licensed("reason-trial", l => { l.Expires = "2026-12-10"; l.Trial = true; });
            using var __ = rig;
            rig.Clock.JumpWall(TimeSpan.FromDays(10));
            var v = rig.Start(enforced: true).View;
            Check("a trial past its date: \"Your trial ended on Dec 10, 2026.\"", Is(v.Status, "Your trial ended on Dec 10, 2026.", LicenseAction.CheckInNow, LicenseAction.ContactFilmSense),
                  Describe(v.Status));
        }
        {
            // the same computer after a Windows reset: a new m1, the same host name and h1; the old file's key is in its state folder
            var (rig, id) = await Licensed("reason-idchanged");
            using var __ = rig;
            var v = rig.Start(enforced: true, readM1: () => M1b).View;
            Check("ID changed with a retire possible: the ID-changed text of §8.9 [Activate]", Is(v.Status, LicensingTexts.IdChanged, LicenseAction.Activate), Describe(v.Status));
            v = rig.Start(enforced: true, h1: OtherH1).View;
            Check("hardware changed (m1 listed, another h1), its key in this computer's folder: the ID-changed text [Activate]",
                  Is(v.Status, LicensingTexts.IdChanged, LicenseAction.Activate), Describe(v.Status));
            Directory.Delete(Path.Combine(rig.Root, "state", M1), recursive: true);   // the key is gone: no retire
            v = rig.Start(enforced: true, readM1: () => M1b).View;
            Check("another computer without a retire: the built text of §8.3 [Activate]",
                  Is(v.Status, $"The license \"{Number}\" was activated on another computer or before the operating system was reinstalled; activate this computer again.",
                     LicenseAction.Activate), Describe(v.Status));
            v = rig.Start(enforced: true, h1: OtherH1).View;
            Check("hardware changed without a retire: the built text [Activate]",
                  Is(v.Status, $"The license \"{Number}\" was activated before this computer's hardware changed; activate this computer again.", LicenseAction.Activate),
                  Describe(v.Status));
        }
        using (var rig = Rig.Create("reason-files"))
        {
            var licenses = Path.Combine(rig.Root, "licenses");
            Directory.CreateDirectory(licenses);
            File.WriteAllText(Path.Combine(licenses, "x.fslic"), "{ this isn't JSON");
            Check("a damaged file: \"The license file is damaged.\" [Activate]", Is(rig.Start(enforced: true).View.Status, "The license file is damaged.", LicenseAction.Activate),
                  Describe(rig.Service.View.Status));
            File.WriteAllText(Path.Combine(licenses, "x.fslic"), "{\"format\":\"FilmSense-Other-1\",\"kid\":\"t-prod\",\"payload\":\"e30=\",\"signature\":\"AAAA\"}");
            Check("not a license: \"Not a Film Sense license file.\" [Activate]", Is(rig.Start(enforced: true).View.Status, "Not a Film Sense license file.", LicenseAction.Activate),
                  Describe(rig.Service.View.Status));
            var license = rig.Stub.Sell(Key2, Number2);
            string good = rig.Stub.SignLicense(license, M1, H1, "cmstudiofile0000000000001", Convert.ToBase64String(new byte[32]), T0);
            var envelope = JObject.Parse(good);
            byte[] signature = Convert.FromBase64String((string)envelope["signature"]!);
            signature[5] ^= 0x40;
            envelope["signature"] = Convert.ToBase64String(signature);
            File.WriteAllText(Path.Combine(licenses, "x.fslic"), envelope.ToString());
            Check("a bad signature: \"The license signature is not valid.\" [Activate]", Is(rig.Start(enforced: true).View.Status, "The license signature is not valid.", LicenseAction.Activate),
                  Describe(rig.Service.View.Status));
            envelope = JObject.Parse(good);
            envelope["kid"] = "t-unknown";
            File.WriteAllText(Path.Combine(licenses, "x.fslic"), envelope.ToString());
            Check("an unknown key: \"This license was signed with a key this version doesn't know; update the software.\", no button",
                  Is(rig.Start(enforced: true).View.Status, StudioLicenseTexts.UnknownKey), Describe(rig.Service.View.Status));
            File.WriteAllText(Path.Combine(licenses, "x.fslic"), good);
            rig.Service.Dispose();
            Directory.Delete(Path.Combine(rig.Root, "state"), recursive: true);   // no saved id either
            Check("this computer's ID can't be read (no saved one either): the built text [Activate]",
                  Is(rig.Start(enforced: true, readM1: () => null, machineIdWait: TimeSpan.FromMilliseconds(200)).View.Status,
                     "This computer's ID couldn't be read; restart the program, and contact Film Sense support if it happens again.", LicenseAction.Activate),
                  Describe(rig.Service.View.Status));
            Check("… and the same file with the ID read: licensed, the shell opens", rig.Start(enforced: true).StartWithShell && rig.Service.View.Licensed);
        }
        using (var rig = Rig.Create("reason-pick"))
        {
            // the newest verified file that lists this computer decides, not another computer's newer file
            var licenses = Path.Combine(rig.Root, "licenses");
            Directory.CreateDirectory(licenses);
            var license = rig.Stub.Sell(Key2, Number2);
            File.WriteAllText(Path.Combine(licenses, "mine.fslic"), rig.Stub.SignLicense(license, M1, H1, "cmstudiomine0000000000001", Convert.ToBase64String(new byte[32]), T0));
            File.WriteAllText(Path.Combine(licenses, "theirs.fslic"), rig.Stub.SignLicense(license, OtherM1, null, "cmstudiotheirs00000000001", Convert.ToBase64String(new byte[32]), T0 + Minute));
            rig.Start(enforced: false).Store!.UpdateState(st => { st.Activation("cmstudiomine0000000000001").Mark = LicenseMark.Suspended; return true; });
            var v = rig.Start(enforced: true).View;
            Check("with several files, the newest that lists this computer decides (marked turned off), not another computer's newer one",
                  Is(v.Status, StudioLicenseTexts.TurnedOff, LicenseAction.CheckInNow), Describe(v.Status));
        }
    }

    // ---- no network --------------------------------------------------------------------------------------------------

    private static async Task OfflineAsync()
    {
        using var rig = Rig.Create("offline");
        rig.Stub.Sell(Key3, Number3);
        var s = rig.Start(enforced: true, offline: true);
        Check("network calls off: the activation screen; Details say \"Checks with Film Sense are turned off on this computer.\"",
              !s.StartWithShell && s.View.ChecksOff == LicensingTexts.ChecksOff);
        var activate = await s.ActivateAsync(Key3, null);
        Check("Activate with checks off: \"…; use a license file instead.\" with its button, Use a license file, and no request",
              !activate.Ok && Is(activate.Message, "Checks with Film Sense are turned off on this computer; use a license file instead.", LicenseAction.UseLicenseFile) &&
              rig.Stub.Requests.IsEmpty, Describe(activate.Message));
        var check = await s.CheckInNowAsync();
        Check("Check in now with checks off: \"Checks with Film Sense are turned off on this computer.\"", !check.Ok && check.Message.Text == LicensingTexts.ChecksOff);

        string request = Path.Combine(rig.Root, "Offline PC.fsreq");
        var saved = await s.SaveRequestFileAsync(request, "Offline PC");
        Check("Save request file with no network: \"Saved the request file <path>.\", a LicenseRequest-1, no request sent",
              saved.Ok && saved.Message.Text == StudioLicenseTexts.SavedRequest(request) && (string?)JObject.Parse(File.ReadAllText(request))["fmt"] == LicenseFormats.LicenseRequest1 &&
              rig.Stub.Requests.IsEmpty, saved.Message.Text);

        string licenseFile = Path.Combine(rig.Root, "Offline-PC.fslic");
        File.WriteAllText(licenseFile, rig.Stub.IssueForRequest(File.ReadAllText(request), Number3));
        var loaded = await s.LoadLicenseFileAsync(licenseFile, machineWide: false);
        Check("Load license file with no network: \"FS Studio is activated on this computer.\"; the shell opens without a restart (once)",
              loaded.Ok && loaded.Message.Text == StudioLicenseTexts.Activated && rig.ShellRequests == 1 && s.ShellShown && s.View.Licensed && rig.Stub.Requests.IsEmpty,
              $"{loaded.Message.Text}, {rig.ShellRequests} shell requests");
        Check("… the License page's Computer row is the request file's label", s.View.Licenses.Single().Computer == "Offline PC", s.View.Licenses.Single().Computer);
        var forAll = await s.LoadLicenseFileAsync(licenseFile, machineWide: true);
        Check("For all users without administrator rights: \"Installing for all users needs administrator rights.\"",
              !forAll.Ok && forAll.Message.Text == "Installing for all users needs administrator rights.", forAll.Message.Text);
    }

    // ---- activating ------------------------------------------------------------------------------------------------------

    private static async Task ActivateAsync()
    {
        using var rig = Rig.Create("activate");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: true);
        Check("the activation screen first", !s.StartWithShell && !s.ShellShown);
        // a file opened by double-click (App.OnLaunched hands its opening to WhenShellShown while the activation screen shows)
        int opened = 0, shellRequestsWhenOpened = -1;
        s.WhenShellShown(() => { opened++; shellRequestsWhenOpened = rig.ShellRequests; });
        s.WhenShellShown(() => throw new InvalidOperationException("a file that fails to open"));
        int alsoOpened = 0;
        s.WhenShellShown(() => alsoOpened++);
        Check("a file opened by double-click waits behind the activation screen (§8.12a)", opened == 0 && alsoOpened == 0);
        var outcome = await s.ActivateAsync(Key1, "Lab PC");
        var id = s.View.Licenses.SingleOrDefault()?.ActivationId;
        Check("Activate: \"FS Studio is activated on this computer.\", and the shell opens without a restart (ShellRequested, once)",
              outcome.Ok && outcome.Message.Text == StudioLicenseTexts.Activated && rig.ShellRequests == 1 && s.ShellShown, $"{outcome.Message.Text}, {rig.ShellRequests}");
        Check("… then the waiting file opens, once, right after ShellRequested's listeners (the window swapped the shell in first)",
              opened == 1 && shellRequestsWhenOpened == 1, $"opened {opened}, ShellRequested raised {shellRequestsWhenOpened} times by then");
        Check("… a file that fails to open is logged, and the others still open",
              alsoOpened == 1 && rig.LogText.Contains("work waiting for the shell failed", StringComparison.Ordinal));
        s.WhenShellShown(() => opened++);
        Check("… a file opened while the shell shows opens at once", opened == 2);
        Check("… the license file is in the user's license folder, named <number>.<activationId>.fslic",
              id != null && File.Exists(Path.Combine(rig.Root, "licenses", $"{Number}.{id}.fslic")));
        Check("… the request said who sent it: FilmSense-Licensing/1 (studio 9.9.9; …), with the computer name",
              rig.Stub.Of("activate").LastOrDefault() is { } a && a.UserAgent?.StartsWith("FilmSense-Licensing/1 (studio 9.9.9; ", StringComparison.Ordinal) == true &&
              (string?)a.Json?["label"] == "Lab PC", rig.Stub.Of("activate").LastOrDefault()?.UserAgent ?? "no request");
        Check("… the status: \"FS Studio is activated on this computer.\", no reason, no Activate card", Is(s.View.Status, StudioLicenseTexts.Activated) && !s.View.ActivateCardShown);
        await s.CheckInNowAsync();
        Check("a later check doesn't raise ShellRequested again, nor open the file again", rig.ShellRequests == 1 && opened == 2);
        Check("the key never reaches the log or Copy details",
              !rig.LogText.Contains("XH2PZ", StringComparison.Ordinal) && !s.DetailsText().Contains("XH2PZ", StringComparison.Ordinal));
        var next = rig.Start(enforced: true);
        Check("the next start opens the shell at once (licensed), and records lastLicensedUtc", next.StartWithShell && rig.Store.ReadState(M1).LastLicensedUtc != null);
        int openedAtStart = 0;
        next.WhenShellShown(() => openedAtStart++);
        Check("… and a file opened by double-click with it opens at once", openedAtStart == 1);
    }

    private static async Task ActivationFailuresAsync()
    {
        using var rig = Rig.Create("activate-failures");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: false);
        async Task<LicenseActionOutcome> With(Func<StubRequest, StubAction?> behavior)
        {
            rig.Stub.Behavior = behavior;
            try { return await s.ActivateAsync(Key1, null); }
            finally { rig.Stub.Behavior = null; }
        }
        (string Code, int Status, string Text, LicenseAction[] Buttons)[] server =
        [
            ("LICENSE_KEY_INVALID", 401, "That license key isn't valid; ask your license manager for a new one.", [LicenseAction.TryAgain]),
            ("SEATS_EXHAUSTED", 409, "All computers on this license are in use; remove one in the customer portal, then try again.", [LicenseAction.OpenPortal]),
            ("TRANSFER_LIMIT", 409, "This license has no computer moves left this year; contact Film Sense.", [LicenseAction.ContactFilmSense]),
            ("LICENSE_SUSPENDED", 403, "This license is turned off.", [LicenseAction.OpenPortal]),
            ("LICENSE_REVOKED", 403, "This license has been revoked.", [LicenseAction.ContactFilmSense]),
            ("LICENSE_EXPIRED", 403, "This license ended on Dec 15, 2026.", [LicenseAction.ContactFilmSense]),
            ("ACCOUNT_INACTIVE", 403, "This license's account is not active; contact Film Sense.", [LicenseAction.ContactFilmSense]),
            ("RATE_LIMITED", 429, "Too many attempts; try again in 12 minutes.", []),
        ];
        foreach (var (code, status, text, buttons) in server)
        {
            var o = await With(q => q.Route == "activate" ? StubAction.Error(status, code, text) : null);
            Check($"{code}: the server's sentence as it comes, {Buttons(buttons)}, the no-internet steps stay closed",
                  !o.Ok && Is(o.Message, text, buttons) && !o.OpenNoInternet, Describe(o.Message));
        }
        // a code this version doesn't know (a newer server): the server's sentence with [Try again], and the log keeps the
        // status and that code, the only record of which answer it was
        const string newer = "This license needs a newer version of FS Studio on this computer.";
        var unknown = await With(q => q.Route == "activate" ? StubAction.Error(409, "NEW_CODE", newer) : null);
        Check("a JSON 409 with a code this version doesn't know: the server's sentence [Try again], and the log line keeps \"HTTP 409 NEW_CODE\"",
              !unknown.Ok && Is(unknown.Message, newer, LicenseAction.TryAgain) && !unknown.OpenNoInternet &&
              rig.LogText.Contains("Licensing: activation refused (Server, HTTP 409 NEW_CODE).", StringComparison.Ordinal),
              $"{Describe(unknown.Message)} | {rig.LogText.Split('\n').LastOrDefault(l => l.Contains("activation refused", StringComparison.Ordinal))}");
        string host = $"127.0.0.1:{rig.Stub.Port}";
        var busy = await With(q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later."));
        Check("a 5xx: \"Film Sense's license server is busy; try again in a few minutes.\" [Try again] [Use a license file], and the no-internet steps open",
              Is(busy.Message, LicensingTexts.Busy, LicenseAction.TryAgain, LicenseAction.UseLicenseFile) && busy.OpenNoInternet, Describe(busy.Message));
        var blocked = await With(q => StubAction.Html(200));
        Check("an HTML answer: \"Something on this network blocked the connection to <host>…\" [Use a license file], the steps open",
              Is(blocked.Message, LicensingTexts.Blocked(host), LicenseAction.UseLicenseFile) && blocked.OpenNoInternet, Describe(blocked.Message));
        var proxy = await With(q => new StubAction { Status = 407, Body = "" });
        Check("a 407: \"This network's proxy needs a sign-in; ask IT to allow HTTPS to <host>.\" [Use a license file], the steps open",
              Is(proxy.Message, LicensingTexts.ProxySignIn(host), LicenseAction.UseLicenseFile) && proxy.OpenNoInternet, Describe(proxy.Message));

        // a host nobody listens on: "can't reach", the only text that sends a customer to check the internet connection
        var dead = new Uri($"http://127.0.0.1:{NetStub.FreePort()}/api/licensing/");
        var unreachable = rig.Start(enforced: false, server: dead);
        var cant = await unreachable.ActivateAsync(Key1, null);
        Check("no connection: \"Can't reach <host>; check this computer's internet connection.\" [Try again] [Use a license file], the steps open",
              Is(cant.Message, LicensingTexts.CantReach($"127.0.0.1:{dead.Port}"), LicenseAction.TryAgain, LicenseAction.UseLicenseFile) && cant.OpenNoInternet, Describe(cant.Message));

        // no answer within 30 s: activating again won't use another computer
        s = rig.Start(enforced: false);
        rig.Stub.Behavior = q => q.Route == "activate" ? new StubAction { Hold = true } : null;
        int before = rig.Stub.Count("activate");
        var pending = s.ActivateAsync(Key1, null);
        await Until(() => rig.Stub.Count("activate") > before);
        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        var noAnswer = await pending;
        rig.Stub.Behavior = null;
        Check("no answer in 30 s: \"The license server didn't answer; activating again won't use another computer.\" [Try again]",
              Is(noAnswer.Message, LicensingTexts.NoAnswer, LicenseAction.TryAgain) && !noAnswer.OpenNoInternet, Describe(noAnswer.Message));
        var retry = await s.ActivateAsync(Key1, null);
        Check("Try again after no answer: activated, and the server kept one computer for it", retry.Ok && rig.Stub.Rows.Count == 1, $"{retry.Message.Text}, {rig.Stub.Rows.Count} rows");
    }

    // ---- 30 days without network ----------------------------------------------------------------------------------------

    private static async Task NoNetworkThirtyDaysAsync()
    {
        using var rig = Rig.Create("thirty-days");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: true);
        await s.ActivateAsync(Key1, null);
        s = rig.Start(enforced: true);
        int changedBefore = rig.Changes;
        var bars = new List<string>();
        s.Changed += (_, _) => { if (s.View.StatusBarText is { } bar) lock (bars) bars.Add(bar); };
        rig.Stub.Behavior = q => new StubAction { Drop = true };   // the network fails every check
        await rig.StepAsync(TimeSpan.FromMinutes(2));
        for (int day = 0; day < 30; day++)
        {
            rig.Clock.JumpWall(TimeSpan.FromDays(1));   // a day passes (asleep, or the clock jumps): the scheduler looks within a minute
            await rig.StepAsync(TimeSpan.FromMinutes(2));
        }
        rig.Stub.Behavior = null;
        await s.RefreshAsync();
        var v = s.View;
        var record = rig.Store.ReadState(M1).Check;
        Check("30 simulated days of failed checks: still licensed, the shell would open, no notice",
              v.Licensed && rig.Start(enforced: true).StartWithShell && v.Notice is null, $"{rig.Stub.Count("checkin")} check-ins tried");
        // with the backoff (15 min, 1 h, 4 h, then 24 h ± 20 %) a daily look finds a check due on most days
        Check("… the status bar never showed a failed check, and there is no nav dot",
              bars.Count == 0 && v.StatusBarText is null && !v.Attention && rig.Stub.Count("checkin") >= 15, $"{bars.Count} status bar lines, {rig.Stub.Count("checkin")} check-ins");
        Check("… Details say what happened: the last attempt and its reason", record.Error != null && v.CheckInLine.Contains("Last attempt", StringComparison.Ordinal) &&
              v.CheckInLine.Contains("Can't reach", StringComparison.Ordinal), v.CheckInLine);
    }

    // ---- a portal removal --------------------------------------------------------------------------------------------------

    private static async Task RemovalAsync()
    {
        using var rig = Rig.Create("removal");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: true);
        await s.ActivateAsync(Key1, null);
        string id = s.View.Licenses.Single().ActivationId!;
        s = rig.Start(enforced: true);
        rig.Clock.JumpWall(TimeSpan.FromHours(19));   // 2026-12-02T05:00Z: the notice's local date differs from its UTC date
        rig.Stub.StatusOf[id] = CheckInStatus.Removed;
        var check = await s.CheckInNowAsync();
        var since = LicenseState.WholeSeconds(rig.Clock.Now);
        string expected = "This computer is no longer on this license; FS Studio stops on it after Dec 4, 2026.";
        var v = s.View;
        Check("a portal removal gives the notice at Check in now: still licensed, the License page, the status bar and the nav dot show it",
              check.Ok && v.Licensed && v.Notice?.Text == expected && v.StatusBarText == expected && v.Attention, $"{v.Notice?.Text} | {v.StatusBarText}");
        Check("… its date is the local date of sinceUtc + 72 h (here Dec 4 in a zone 10 h behind, Dec 5 in UTC)",
              TimeZoneInfo.ConvertTime(since + TimeSpan.FromHours(72), Zone).Day == 4 && (since + TimeSpan.FromHours(72)).UtcDateTime.Day == 5);
        Check("… with Check in now next to it", v.Notice?.Actions.SequenceEqual([LicenseAction.CheckInNow]) == true);

        rig.Stub.StatusOf[id] = CheckInStatus.Active;   // Undo in the portal
        rig.Clock.JumpWall(TimeSpan.FromHours(1));
        await s.CheckInNowAsync();
        v = s.View;
        Check("an Undo before the 3 days cancels it: no notice, no status bar line, no dot", v.Licensed && v.Notice is null && v.StatusBarText is null && !v.Attention);

        rig.Stub.StatusOf[id] = CheckInStatus.Removed;
        rig.Clock.JumpWall(TimeSpan.FromHours(1));
        await s.CheckInNowAsync();
        var noticeAt = rig.Clock.Now;
        Check("removed again: a new notice", s.View.Notice != null);
        // the scheduler's own daily check applies the stop once 72 h have passed (fake clock: between 3 and about 4 days)
        await rig.StepUntilAsync(() => !File.Exists(Path.Combine(rig.Root, "licenses", $"{Number}.{id}.fslic")), TimeSpan.FromDays(5));
        await s.RefreshAsync();
        v = s.View;
        var stoppedAt = rig.Store.ReadState(M1).LastStop?.AtUtc;
        Check("the stop applies at a check 3 days (72 h or more) after the notice, by the scheduler",
              stoppedAt is { } at && at - noticeAt >= TimeSpan.FromHours(72) && at - noticeAt <= TimeSpan.FromDays(4.5), $"{stoppedAt:O} vs {noticeAt:O}");
        Check("a stop never interrupts the running session: no new decision, the shell stays (no ShellRequested, StartWithShell kept)",
              s.StartWithShell && s.ShellShown && rig.ShellRequests == 0);
        Check("… the License page and the status bar show the reason: \"This computer is no longer on this license.\" [Activate]",
              !v.Licensed && Is(v.Status, StudioLicenseTexts.NoLongerOnLicense, LicenseAction.Activate) && v.StatusBarText == StudioLicenseTexts.NoLongerOnLicense, Describe(v.Status));
        Check("… with the switch on the License page hides the Activate card, so the reason keeps [Activate] (it shows the card); once shown, the reason drops it",
              !v.ActivateCardShown && Is(v.StatusBeside(v.ActivateCardShown), StudioLicenseTexts.NoLongerOnLicense, LicenseAction.Activate) &&
              Is(v.StatusBeside(activateCardShown: true), StudioLicenseTexts.NoLongerOnLicense));
        var next = rig.Start(enforced: true);
        Check("… and the next start shows the activation screen with that reason",
              !next.StartWithShell && Is(next.View.Status, StudioLicenseTexts.NoLongerOnLicense, LicenseAction.Activate), Describe(next.View.Status));
    }

    // ---- notice texts and term warnings ---------------------------------------------------------------------------------

    private static async Task TextsAsync()
    {
        using (var rig = Rig.Create("notices"))
        {
            rig.Stub.Sell(Key1, Number);
            var s = rig.Start(enforced: false);
            await s.ActivateAsync(Key1, null);
            string id = s.View.Licenses.Single().ActivationId!;
            rig.Clock.JumpWall(TimeSpan.FromHours(19));
            (string Status, string Text)[] notices =
            [
                (CheckInStatus.Suspended, "This license was turned off; FS Studio stops on this computer after Dec 4, 2026."),
                (CheckInStatus.Expired, "This license has ended; FS Studio stops on this computer after Dec 4, 2026."),
                (CheckInStatus.Revoked, "This license was revoked; FS Studio stops on this computer after Dec 4, 2026."),
                (CheckInStatus.Removed, "This computer is no longer on this license; FS Studio stops on it after Dec 4, 2026."),
            ];
            foreach (var (status, text) in notices)
            {
                rig.Stub.StatusOf[id] = status;
                rig.Clock.JumpWall(TimeSpan.FromMinutes(1));
                await s.CheckInNowAsync();
                var v = s.View;
                Check($"the {status} notice: \"{text}\" on the License page, in the status bar, with the nav dot",
                      v.Notice?.Text == text && v.StatusBarText == text && v.Attention, v.Notice?.Text ?? "no notice");
            }
        }
        using (var rig = Rig.Create("terms"))
        {
            var license = rig.Stub.Sell(Key1, Number);
            license.Trial = true;
            license.Expires = "2027-01-15";   // 45 days after T0
            var s = rig.Start(enforced: false);
            await s.ActivateAsync(Key1, null);
            Check("45 days before the last day: no term warning", s.View.Term is null && s.View.StatusBarText is null);
            Check("the License row of a trial: \"FS Studio · Trial, ends Jan 15, 2027\"", s.View.Licenses.Single().LicenseRow == "FS Studio · Trial, ends Jan 15, 2027",
                  s.View.Licenses.Single().LicenseRow);
            async Task At(int daysLeft)
            {
                var target = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero) - TimeSpan.FromDays(daysLeft);
                rig.Clock.JumpWall(target - rig.Clock.Now);
                await s.RefreshAsync();
            }
            foreach (int days in new[] { 30, 14, 7 })
            {
                await At(days);
                string text = $"Your trial ends in {days} days.";
                Check($"{days} days left: \"{text}\" on the License page, in the status bar, with the nav dot",
                      s.View.Term?.Text == text && s.View.StatusBarText == text && s.View.Attention && s.View.Term.Actions.SequenceEqual([LicenseAction.ContactFilmSense]),
                      $"{s.View.Term?.Text} | {s.View.StatusBarText}");
                s.TermWarningSeen();
                await s.RefreshAsync();
                Check($"… seen on the License page: the status bar and the dot rest until the next step; the page keeps it",
                      s.View.StatusBarText is null && !s.View.Attention && s.View.Term?.Text == text);
                if (days > 7)
                {
                    await At(days - 3);
                    Check($"… {days - 3} days left, before the next step: still resting", s.View.StatusBarText is null && s.View.Term?.Text == $"Your trial ends in {days - 3} days.");
                }
            }
            // a valid perpetual file alongside means no warning (the latest expires among the valid files)
            var perpetual = rig.Stub.Sell(Key2, Number2);
            await s.ActivateAsync(Key2, null);
            await s.RefreshAsync();
            Check("a valid perpetual file alongside: no term warning", s.View.Term is null && s.View.Licenses.Length == 2, $"{s.View.Term?.Text}, {s.View.Licenses.Length} blocks");
        }
        using (var rig = Rig.Create("terms-license"))
        {
            var license = rig.Stub.Sell(Key1, Number);
            license.Expires = "2026-12-08";
            var s = rig.Start(enforced: false);
            await s.ActivateAsync(Key1, null);
            Check("a timed license 7 days before its last day: \"Your license ends in 7 days.\"; the row \"FS Studio · Ends Dec 8, 2026\"",
                  s.View.Term?.Text == "Your license ends in 7 days." && s.View.Licenses.Single().LicenseRow == "FS Studio · Ends Dec 8, 2026",
                  $"{s.View.Term?.Text} | {s.View.Licenses.Single().LicenseRow}");
        }
    }

    // ---- marked turned off at start ----------------------------------------------------------------------------------------

    private static async Task TurnedOffAsync()
    {
        using var rig = Rig.Create("turned-off");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: true);
        await s.ActivateAsync(Key1, null);
        string id = s.View.Licenses.Single().ActivationId!;
        rig.Store.UpdateState(st => { st.Activation(id).Mark = LicenseMark.Suspended; return true; });
        s = rig.Start(enforced: true);
        Check("a start on a computer whose license is marked turned off: the activation screen with Check in now",
              !s.StartWithShell && Is(s.View.Status, StudioLicenseTexts.TurnedOff, LicenseAction.CheckInNow));
        var check = await s.CheckInNowAsync();
        Check("a check that answers active opens the shell without a restart (ShellRequested, once)",
              check.Ok && rig.ShellRequests == 1 && s.ShellShown && s.View.Licensed && rig.Store.ReadState(M1).Activations[id].Mark == LicenseMark.None,
              $"{check.Message.Text}, {rig.ShellRequests}");

        rig.Store.UpdateState(st => { st.Activation(id).Mark = LicenseMark.Suspended; st.Check = CheckRecord.None; return true; });
        s = rig.Start(enforced: true);
        rig.Stub.Clear();
        await rig.StepAsync(TimeSpan.FromSeconds(6));
        await Until(() => rig.ShellRequests == 1);
        Check("the first check also runs by itself 5 s after start, and opens the shell when it answers active",
              rig.Stub.Count("checkin") == 1 && rig.ShellRequests == 1 && s.ShellShown, $"{rig.Stub.Count("checkin")} check-ins, {rig.ShellRequests}");
    }

    // ---- licensing faults ---------------------------------------------------------------------------------------------------

    private static void Faults()
    {
        using (var rig = Rig.Create("fault-recent"))
        {
            rig.Start(enforced: false).Store!.UpdateState(st => { st.LastLicensedUtc = LicenseState.WholeSeconds(T0 - TimeSpan.FromDays(29)); return true; });
            var s = rig.Start(enforced: true, faults: new FaultInjector("load"));
            Check("a licensing fault (an injected exception) on a computer licensed 29 days ago: FS Studio opens",
                  s.StartWithShell && s.LastFault is InvalidOperationException);
            Check("… the License page says \"The license check failed, but FS Studio keeps working; send the details to Film Sense support.\" [Copy details]",
                  !s.View.Known && Is(s.View.Status, StudioLicenseTexts.Fault, LicenseAction.CopyDetails), Describe(s.View.Status));
            Check("… the exception is logged, and Copy details has it", rig.LogText.Contains("Licensing fault", StringComparison.Ordinal) &&
                  s.DetailsText().Contains("Last licensing fault: ", StringComparison.Ordinal) && s.DetailsText().Contains("injected by a test", StringComparison.Ordinal));
        }
        using (var rig = Rig.Create("fault-old"))
        {
            rig.Start(enforced: false).Store!.UpdateState(st => { st.LastLicensedUtc = LicenseState.WholeSeconds(T0 - TimeSpan.FromDays(31)); return true; });
            var s = rig.Start(enforced: true, faults: new FaultInjector("load"));
            Check("a fault with the last licensed start 31 days ago: the activation screen, with Copy details",
                  !s.StartWithShell && Is(s.View.Status, StudioLicenseTexts.FaultNotLicensed, LicenseAction.CopyDetails), Describe(s.View.Status));
        }
        using (var rig = Rig.Create("fault-never"))
        {
            var s = rig.Start(enforced: true, faults: new FaultInjector("load"));
            Check("a fault on a computer never licensed: the activation screen, with Copy details",
                  !s.StartWithShell && s.View.Status.Actions.Contains(LicenseAction.CopyDetails));
            s = rig.Start(enforced: false, faults: new FaultInjector("load"));
            Check("… with the build switch off FS Studio opens anyway, and the License page says so", s.StartWithShell && Is(s.View.Status, StudioLicenseTexts.Fault, LicenseAction.CopyDetails));
        }
    }

    // ---- the machine id waits at most 2 s --------------------------------------------------------------------------------

    private static async Task MachineIdWaitAsync()
    {
        using var rig = Rig.Create("machine-id");
        rig.Stub.Sell(Key1, Number);
        await rig.Start(enforced: false).ActivateAsync(Key1, null);   // savedMachineId is written with the OS's m1

        using (var slow = new ManualResetEventSlim(false))
        {
            var watch = Stopwatch.StartNew();
            var s = rig.Start(enforced: true, readM1: () => slow.Wait(15_000) ? M1 : null);
            double took = watch.Elapsed.TotalSeconds;
            Check("a slow OS read: the start-up gate waits at most 2 s, then validates with the saved id (licensed, the shell)",
                  took is >= 1.8 and < 4 && s.StartWithShell && s.View.Licensed && rig.LogText.Contains("wasn't read within 2 s", StringComparison.Ordinal), $"{took:0.00} s");
            slow.Set();
            await Until(() => rig.LogText.Contains("this computer's ID was read", StringComparison.Ordinal));
            Check("… when the read finishes, it validates again", rig.LogText.Contains("checked again", StringComparison.Ordinal));
        }

        // no saved id: the file can't be checked until the read finishes; then the activation screen gives way to the shell
        Directory.Delete(Path.Combine(rig.Root, "state", M1), recursive: true);
        using (var slow = new ManualResetEventSlim(false))
        {
            var s = rig.Start(enforced: true, readM1: () => slow.Wait(15_000) ? M1 : null, machineIdWait: TimeSpan.FromMilliseconds(300));
            Check("a slow OS read with nothing saved: the activation screen meanwhile", !s.StartWithShell && !s.View.Licensed);
            slow.Set();
            await Until(() => rig.ShellRequests == 1);
            Check("… the read finishes and the license is valid: the shell opens, as after an activation", rig.ShellRequests == 1 && s.ShellShown && s.View.Licensed);
        }
    }

    // ---- the License page --------------------------------------------------------------------------------------------------

    private static async Task PageAsync()
    {
        using var rig = Rig.Create("page");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: false);
        Check("before any check: Details say \"No check-in yet.\"", s.View.CheckInLine == "No check-in yet.", s.View.CheckInLine);
        await s.ActivateAsync(Key1, null);
        var block = s.View.Licenses.Single();
        Check("one block for the license file: \"FS Studio · Perpetual\", Licensed to, Computer (the default name), License number, Deactivate",
              block.LicenseRow == "FS Studio · Perpetual" && block.LicensedTo == "Net Test Optics" && block.Computer == $"Windows PC ·{M1[^6..]}" &&
              block.LicenseNumber == Number && block.CanDeactivate && !block.Shared, $"{block.LicenseRow} | {block.LicensedTo} | {block.Computer} | {block.LicenseNumber}");
        // the label as the filmsense CLI keeps it (invariant globalization: never normalized or cut): the Computer row shows
        // it as the portal does, from the server's own cleaning
        string typed = ClientDocuments.CleanLabel("Café " + new string('x', 70), normalize: false);
        s.Store!.UpdateState(st => { st.Activation(block.ActivationId!).Label = typed; return true; });
        await s.RefreshAsync();
        string shown = s.View.Licenses.Single().Computer;
        Check("a label the CLI kept as typed (not NFC, uncut) shows in the Computer row as the portal shows it: NFC, cut to 64 characters",
              typed.Length > 64 && shown == "Café " + new string('x', 59) && shown == ClientDocuments.CleanLabel(typed), shown);
        s.Store.UpdateState(st => { st.Activation(block.ActivationId!).Label = ""; return true; });
        await s.RefreshAsync();
        var check = await s.CheckInNowAsync();
        var successAt = TimeZoneInfo.ConvertTime(LicenseState.WholeSeconds(rig.Clock.Now), Zone);
        string at = successAt.ToString("MMM d, yyyy, h:mm tt", CultureInfo.InvariantCulture);
        Check("Check in now: \"Last successful check-in <time>.\" alone (the last attempt is that success), local, in the app's date style, which Details show too",
              check.Ok && check.Message.Text == $"Last successful check-in {at}." && s.View.CheckInLine == check.Message.Text &&
              System.Text.RegularExpressions.Regex.IsMatch(at, @"^[A-Z][a-z]{2} \d{1,2}, \d{4}, \d{1,2}:\d{2} [AP]M$"), check.Message.Text);
        rig.Clock.JumpWall(TimeSpan.FromMinutes(5));
        string failedAt = TimeZoneInfo.ConvertTime(LicenseState.WholeSeconds(rig.Clock.Now), Zone).ToString("MMM d, yyyy, h:mm tt", CultureInfo.InvariantCulture);
        rig.Stub.Behavior = q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.");
        var failed = await s.CheckInNowAsync();
        rig.Stub.Behavior = null;
        Check("a failed Check in now: its sentence with Check in now as the retry; Details: \"Last successful check-in <time>. Last attempt <time>: <reason>\"",
              !failed.Ok && Is(failed.Message, LicensingTexts.Busy, LicenseAction.CheckInNow) &&
              s.View.CheckInLine == $"Last successful check-in {at}. Last attempt {failedAt}: {LicensingTexts.Busy}", s.View.CheckInLine);
        Check("… Copy details keeps the CLI's times (yyyy-MM-dd HH:mm)",
              s.DetailsText().Contains($"Check-in: Last successful check-in {successAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. Last attempt ", StringComparison.Ordinal));
        Check("… and it never reaches the status bar or the nav dot", s.View.StatusBarText is null && !s.View.Attention);

        string details = s.DetailsText();
        var state = rig.Store.ReadState(M1);
        string[] wanted = ["FS Studio 9.9.9", LicenseTrust.BuildMarker, "OS: ", $"Machine ID (m1): {M1} (source: os)", $"hardware ID (h1): {H1}",
                           $"Store root: {rig.Root}", Path.Combine(rig.Root, "licenses", $"{Number}.{block.ActivationId}.fslic"), "Check-in: ", "Clock skew: ",
                           "Pending deactivations: none", "Last licensing fault: none"];
        Check("Copy details: the app and version, the build marker, the OS, m1 and its source, h1, the store root, each file with its path and reason, the check record, the clock skew, pending deactivations, the last fault",
              wanted.All(w => details.Contains(w, StringComparison.Ordinal)), string.Join(", ", wanted.Where(w => !details.Contains(w, StringComparison.Ordinal))));
        Check("… and never a license key or a deactivation key",
              state.DeactivationKeys.Count == 1 && state.DeactivationKeys.Values.All(dk => !details.Contains(dk, StringComparison.Ordinal)) &&
              !details.Contains("XH2PZ", StringComparison.Ordinal));

        string request = Path.Combine(rig.Root, "renew.fsreq");
        var saved = await s.SaveRequestFileAsync(request, null);
        Check("Save request file works while licensed too (R8)", saved.Ok && File.Exists(request));
        rig.Clock.JumpWall(TimeSpan.FromMinutes(5));
        string renewal = Path.Combine(rig.Root, "renewal.fslic");
        File.WriteAllText(renewal, rig.Stub.IssueForRequest(File.ReadAllText(request), Number));
        var loaded = await s.LoadLicenseFileAsync(renewal, machineWide: false);
        Check("… and Load license file: the same computer gets its activation again, newer, still one block",
              loaded.Ok && s.View.Licensed && s.View.Licenses.Length == 1 && s.View.Licenses[0].ActivationId == block.ActivationId, $"{loaded.Message.Text}, {s.View.Licenses.Length}");

        // another user of this computer (another home folder) activates with a key: the server answers reused, a shared PC
        using var other = Rig.Create("page-other-user", rig.Clock, rig.Stub);
        var o = other.Start(enforced: false);
        var shared = await o.ActivateAsync(Key1, null);
        Check("a second user of this computer activating the same license: shared (the Deactivate dialog says \"This turns FS Studio off for every user of this computer.\")",
              shared.Ok && o.View.Licenses.Single().Shared && o.IsShared(Number) && !s.IsShared(Number));
    }

    // ---- deactivating ---------------------------------------------------------------------------------------------------------

    private static async Task DeactivationAsync()
    {
        using var rig = Rig.Create("deactivation");
        rig.Stub.Sell(Key1, Number);
        rig.Stub.Sell(Key2, Number2);
        rig.Stub.Sell(Key3, Number3);
        var s = rig.Start(enforced: true);
        await s.ActivateAsync(Key1, null);
        var done = await s.DeactivateAsync(Number);
        Check("Deactivate this computer: \"This computer is deactivated.\"; Film Sense has it (the server's row is gone)",
              done.Ok && done.Message.Text == LicensingTexts.Deactivated && rig.Stub.Rows.All(r => r.Number != Number), done.Message.Text);
        Check("… FS Studio keeps running: the License page says \"This computer is deactivated.\" [Activate], and so does the status bar",
              s.ShellShown && !s.View.Licensed && Is(s.View.Status, LicensingTexts.Deactivated, LicenseAction.Activate) && s.View.StatusBarText == LicensingTexts.Deactivated,
              Describe(s.View.Status));

        await s.ActivateAsync(Key2, null);
        rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
        var pending = await s.DeactivateAsync(Number2);
        rig.Stub.Behavior = null;
        var line = s.View.Deactivations.SingleOrDefault();
        Check("with the server down: deactivated, and the line \"Film Sense hasn't been told yet; FS Studio keeps trying, …\" [Save deactivation file…]",
              pending.Ok && line != null && Is(line, LicensingTexts.NotToldYet("FS Studio"), LicenseAction.SaveDeactivationFile) && line.LicenseNumber == Number2,
              line is null ? "no line" : Describe(line));
        Check("… an unsent deactivation shows the nav dot", s.View.Attention);
        string file = Path.Combine(rig.Root, "pc.fsdeact");
        var saved = await s.SaveDeactivationFileAsync(Number2, file);
        string outbox = Path.Combine(rig.Root, "state", M1, "outbox", rig.Store.ReadState(M1).PendingDeactivations.Single().ActivationId + ".fsdeact");
        Check("Save deactivation file…: \"Saved the deactivation file <path>.\", the same document as the outbox",
              saved.Ok && saved.Message.Text == StudioLicenseTexts.SavedDeactivation(file) && File.ReadAllText(file) == File.ReadAllText(outbox), saved.Message.Text);
        await s.CheckInNowAsync();
        Check("the next Check in now sends it: no line, no dot", s.View.Deactivations.Length == 0 && !s.View.Attention);

        await s.ActivateAsync(Key3, null);
        rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(401, "DEACTIVATION_KEY_INVALID", "This deactivation file doesn't match a computer on this license.") : null;
        await s.DeactivateAsync(Number3);
        rig.Stub.Behavior = null;
        line = s.View.Deactivations.SingleOrDefault();
        Check("a final refusal: \"Film Sense couldn't verify this deactivation; ask your license manager …\" [Show file] (the outbox file); no dot",
              line != null && Is(line, LicensingTexts.DeactivationKeyInvalid, LicenseAction.ShowFile) && File.Exists(line.Path) && !s.View.Attention,
              line is null ? "no line" : Describe(line));

        // a license file that answers no request of this computer has no deactivation key here
        using var keyless = Rig.Create("deactivation-keyless", rig.Clock, rig.Stub);
        var k = keyless.Start(enforced: false);
        var license = rig.Stub.Sell("FSK-S4K5R-D4MPX-2HJ7T-KV9WC", "FSL-20261201-S4K5RD");
        string text = rig.Stub.SignLicense(license, M1, H1, "cmstudiokeyless0000000001", Convert.ToBase64String(new byte[32]), rig.Clock.Now);
        string path = Path.Combine(keyless.Root, "keyless.fslic");
        File.WriteAllText(path, text);
        await k.LoadLicenseFileAsync(path, machineWide: false);
        var refused = await k.DeactivateAsync("FSL-20261201-S4K5RD");
        Check("no deactivation key here: \"Remove this computer in the customer portal.\" [Open customer portal]",
              !refused.Ok && Is(refused.Message, LicensingTexts.RemoveInPortal, LicenseAction.OpenPortal) && k.View.Licensed, Describe(refused.Message));

        // an earlier deactivation that couldn't be taken back left its document alone in the outbox (saved for sending, no
        // entry): FS Studio lists it as not told yet; a Deactivate while its tombstone can't be written stays unfinished, and
        // shows as the Deactivate result while the license file is still valid; the next status re-read after the tombstone
        // can be written finishes it here
        using var unfinished = Rig.Create("deactivation-unfinished");
        unfinished.Stub.Sell(Key1, Number);
        var u = unfinished.Start(enforced: false);
        await u.ActivateAsync(Key1, null);
        string id = u.View.Licenses.Single().ActivationId!;
        string licenseFile = Path.Combine(unfinished.Root, "licenses", $"{Number}.{id}.fslic");
        string queuedOutbox = unfinished.Store.OutboxPath(M1, id)!;
        string tombstones = Path.Combine(unfinished.Root, "state", Tombstones.FolderName);
        Directory.CreateDirectory(tombstones);
        string keyText = unfinished.Store.ReadState(M1).DeactivationKeys[id];
        LicenseActionOutcome result;
        LicenseView docOnly, during;
        string details;
        bool applied;
        // its tombstone can't be written throughout, so no status re-read can finish it meanwhile (a re-read finishes such a
        // deactivation once it can, as the next start does)
        using (var deny = DenyWrites(tombstones))
        {
            applied = deny.Applied;
            Directory.CreateDirectory(Path.GetDirectoryName(queuedOutbox)!);
            File.WriteAllText(queuedOutbox, ClientDocuments.Deactivation(new DeactivationProof(id, Convert.FromBase64String(keyText))));
            // another program holds the state file, so not even its entry can be saved: it is seen as it is, alone
            using (new FileStream(Path.Combine(unfinished.Root, "state", M1, LicenseStore.StateFileName), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await u.RefreshAsync();
                docOnly = u.View;
                details = u.DetailsText();
            }
            result = await u.DeactivateAsync(Number);
            during = u.View;
        }
        Check("a deactivation saved for sending without its entry (its document alone in the outbox): the not-told-yet line [Save deactivation file…] for its license, the nav dot, and Copy details lists it",
              docOnly.Deactivations.SingleOrDefault() is { } alone && Is(alone, LicensingTexts.NotToldYet("FS Studio"), LicenseAction.SaveDeactivationFile) &&
              alone.LicenseNumber == Number && alone.Path == queuedOutbox && docOnly.Attention && Is(docOnly.Status, StudioLicenseTexts.Activated) &&
              details.Contains($"Pending deactivation: {Number} (activation {id}), saved without its entry", StringComparison.Ordinal) &&
              !details.Contains("Pending deactivations: none", StringComparison.Ordinal),
              string.Join(" | ", docOnly.Deactivations.Select(Describe)));
        Check("Deactivate while its tombstone can't be written (and the same deactivation was queued before): \"This computer is deactivated.\" with no button, the not-told-yet line, the dot and the status bar, while the license file is still valid",
              applied && result.Ok && result.Message.Text == LicensingTexts.Deactivated && Is(during.Status, LicensingTexts.Deactivated) && during.Licensed &&
              during.Deactivations.SingleOrDefault() is { } notTold && Is(notTold, LicensingTexts.NotToldYet("FS Studio"), LicenseAction.SaveDeactivationFile) &&
              during.Attention && during.StatusBarText == LicensingTexts.Deactivated && File.Exists(licenseFile) && unfinished.Stub.Count("deactivate") == 0,
              $"{Describe(result.Message)} | {Describe(during.Status)} | file {File.Exists(licenseFile)} | {string.Join(" | ", during.Deactivations.Select(Describe))}");
        await u.RefreshAsync();
        var after = u.View;
        Check("…once the tombstone can be written, the next status re-read finishes it here: the license file goes, \"This computer is deactivated.\" [Activate], and the not-told-yet line stays until it is sent",
              !after.Licensed && Is(after.Status, LicensingTexts.Deactivated, LicenseAction.Activate) && after.Licenses.Length == 0 && after.Deactivations.Length == 1 &&
              !File.Exists(licenseFile) && unfinished.Stub.Count("deactivate") == 0,
              $"{Describe(after.Status)} | file {File.Exists(licenseFile)} | lines {after.Deactivations.Length}");

        // a deactivation another program saved without its entry (its document alone in the outbox, its license file still
        // valid), in a session that deactivated nothing: the next status re-read finishes it, as the next start would, so
        // "FS Studio keeps trying" holds; then it is sent
        using (var other = Rig.Create("deactivation-document-only"))
        {
            other.Stub.Sell(Key1, Number);
            var o = other.Start(enforced: false);
            await o.ActivateAsync(Key1, null);
            string oid = o.View.Licenses.Single().ActivationId!;
            string oFile = Path.Combine(other.Root, "licenses", $"{Number}.{oid}.fslic");
            string oOutbox = other.Store.OutboxPath(M1, oid)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oOutbox)!);
            File.WriteAllText(oOutbox, ClientDocuments.Deactivation(new DeactivationProof(oid, Convert.FromBase64String(other.Store.ReadState(M1).DeactivationKeys[oid]))));
            await o.RefreshAsync();
            var finishedView = o.View;
            bool entry = other.Store.ReadState(M1).PendingDeactivations.Any(d => d.ActivationId == oid);
            bool tombstoned = File.Exists(Path.Combine(other.Root, "state", Tombstones.FolderName, Tombstones.FileName(oid)));
            Check("a deactivation another program saved without its entry, in a session that deactivated nothing: the next status re-read finishes it here (its entry saved, the tombstone written, the license file gone), as the next start would",
                  entry && tombstoned && !File.Exists(oFile) && !finishedView.Licensed && finishedView.Deactivations.Length == 1 && other.Stub.Count("deactivate") == 0,
                  $"entry {entry}, tombstoned {tombstoned}, file {File.Exists(oFile)}, licensed {finishedView.Licensed}, lines {finishedView.Deactivations.Length}");
            await o.CheckInNowAsync();
            Check("…and then it is sent: Check in now posts it, the line goes, and Film Sense has it (the server's row is gone)",
                  other.Stub.Count("deactivate") == 1 && o.View.Deactivations.Length == 0 && other.Stub.Rows.All(r => r.Number != Number),
                  $"posts {other.Stub.Count("deactivate")}, lines {o.View.Deactivations.Length}");
        }

        // a deactivation Film Sense hasn't got yet whose copy for all users this (unelevated) FS Studio may not delete, while
        // another license keeps it licensed: the status re-reads find nothing to finish, so nothing changes by itself
        // afterwards (no re-read after re-read)
        using (var left = Rig.Create("deactivation-copy-left"))
        {
            left.Stub.Sell(Key1, Number);
            left.Stub.Sell(Key2, Number2);
            var l = left.Start(enforced: false);
            await l.ActivateAsync(Key1, null);
            await l.ActivateAsync(Key2, null);
            string first = l.View.Licenses.First(b => b.LicenseNumber == Number).ActivationId!;
            string userCopy = Path.Combine(left.Root, "licenses", $"{Number}.{first}.fslic");
            string machineCopy = Path.Combine(left.Root, "machine", "licenses", Path.GetFileName(userCopy));
            Directory.CreateDirectory(Path.GetDirectoryName(machineCopy)!);
            File.Copy(userCopy, machineCopy);
            await l.RefreshAsync();
            left.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
            var r = await l.DeactivateAsync(Number);
            left.Stub.Behavior = null;
            int changes = 0;
            left.Store.Changed += (_, _) => Interlocked.Increment(ref changes);
            await Task.Delay(1000);
            int seen = Volatile.Read(ref changes);
            Check("a deactivation not sent yet whose copy for all users FS Studio may not delete, beside another valid license: nothing changes by itself afterwards (no status re-read after re-read)",
                  r.Ok && seen == 0 && File.Exists(machineCopy) && l.View.Licensed && l.View.Deactivations.Length == 1,
                  $"{seen} store changes in 1 s; {Describe(r.Message)}; licensed {l.View.Licensed}; copy {File.Exists(machineCopy)}; lines {l.View.Deactivations.Length}");
            long refreshMs;
            using (new FileStream(Path.Combine(left.Root, "state", M1, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var watch = Stopwatch.StartNew();
                await l.RefreshAsync();
                refreshMs = watch.ElapsedMilliseconds;
            }
            Check("…and a status re-read doesn't take the writer lock for it: while another program holds the lock, the re-read doesn't wait for it",
                  refreshMs < 1000, $"{refreshMs} ms");
        }
    }

    // ---- once a minute -----------------------------------------------------------------------------------------------------------

    private static async Task RefreshAsync()
    {
        using var rig = Rig.Create("refresh");
        rig.Stub.Sell(Key1, Number);
        var s = rig.Start(enforced: false);
        int posts = rig.Posts;
        // another program (the CLI) activates this computer while FS Studio runs
        using (var cli = new LicensingClient(new LicenseStore(rig.StoreOptions(() => M1, H1, null)), rig.ClientOptions(false, null)))
        {
            var r = await cli.ActivateAsync(Key1, null);
            Check("(another program activated this computer)", r.Ok, r.Message ?? "");
        }
        Check("not seen at once (no change of its own)", !s.View.Licensed);
        await rig.StepAsync(TimeSpan.FromSeconds(61));
        // the view is set before Changed is posted, so wait for both (waiting for the view alone raced with the post)
        await Until(() => s.View.Licensed && rig.Changes > 0);
        Check("seen within a minute: the status re-read raised Changed, posted to the UI thread", s.View.Licensed && rig.Posts > posts && rig.Changes > 0,
              $"{rig.Posts - posts} posts, {rig.Changes} changes");
    }

    // ---- the key field -------------------------------------------------------------------------------------------------------

    private static void KeyField()
    {
        const string Formatted = "FSK-S7Q4M-XH2PZ-9WJ3R-TV8CD";
        foreach (string pasted in new[] { "fsk-s7q4m-xh2pz-9wj3r-tv8cd", "s7q4m xh2pz 9wj3r tv8cd", "S7Q4MXH2PZ9WJ3RTV8CD", "FSKS7Q4MXH2PZ9WJ3RTV8CD", " FSK S7Q4M XH2PZ 9WJ3R TV8CD \n" })
        {
            var f = LicenseKeyField.Format(pasted, pasted.Length);
            Check($"a paste \"{pasted.Trim()}\": formatted, complete", f.Text == Formatted && f.Complete && !f.WrongSymbol && f.Caret == Formatted.Length, $"{f.Text} caret {f.Caret}");
        }
        // typed one symbol at a time, the caret at the end
        string text = "", shown = "";
        int caret = 0;
        foreach (char c in "s7q4mxh2pz9wj3rtv8cdz")   // one too many at the end
        {
            text = text.Insert(caret, c.ToString());
            var f = LicenseKeyField.Format(text, caret + 1, shown);
            text = shown = f.Text;
            caret = f.Caret;
        }
        Check("typed symbol by symbol: formats as you type, stops at 20 symbols, the caret at the end", text == Formatted && caret == text.Length, $"{text} caret {caret}");
        var partial = LicenseKeyField.Format("FSK-S7Q4M-XH2PZ-9WJ3R-TV8C", 26);
        Check("19 symbols: not complete (Activate stays disabled)", !partial.Complete && !partial.WrongSymbol);
        var wrong = LicenseKeyField.Format("s7q4o", 5);
        Check("a wrong symbol (O): kept, flagged (\"Keys don't use 0, 1, I or O.\"), not complete", wrong.Text == "FSK-S7Q4O" && wrong.WrongSymbol && !wrong.Complete, wrong.Text);
        Check("0, 1 and I are wrong symbols too", new[] { "0", "1", "I" }.All(c => LicenseKeyField.Format("S7Q4" + c, 5).WrongSymbol));
        var middle = LicenseKeyField.Format("FSK-S7Q4MX-H2PZ", 10);   // a symbol typed after the 5th: the caret follows it
        Check("an edit in the middle keeps the caret after the same symbol", middle.Text == "FSK-S7Q4M-XH2PZ" && middle.Caret == 11, $"{middle.Text} caret {middle.Caret}");
        var dash = LicenseKeyField.Format("FSKS7Q4M", 3, "FSK-S7Q4M");
        Check("deleting the prefix's dash keeps FSK as the prefix", dash.Text == "FSK-S7Q4M", dash.Text);
        var fskBody = LicenseKeyField.Format("FSKABCDEFGHJKLMNPQRS", 20);
        Check("a key whose own symbols start with FSK, typed without the prefix: kept (the website's normalization)",
              fskBody.Text == "FSK-FSKAB-CDEFG-HJKLM-NPQRS" && fskBody.Complete, fskBody.Text);
        Check("an empty field stays empty", LicenseKeyField.Format("", 0).Text == "" && LicenseKeyField.Format("---", 3).Text == "");
        Check("the clipboard offer: shaped like a key (with or without FSK, spaces, dashes, any case)",
              LicenseKeyField.LooksLikeKey(Formatted) && LicenseKeyField.LooksLikeKey(" s7q4m xh2pz 9wj3r tv8cd\r\n") && LicenseKeyField.LooksLikeKey("S7Q4MXH2PZ9WJ3RTV8CD"));
        Check("… and not for other text", !LicenseKeyField.LooksLikeKey("hello") && !LicenseKeyField.LooksLikeKey("https://filmsense.com/support/portal") &&
              !LicenseKeyField.LooksLikeKey("This sentence has twenty letters, ok.") && !LicenseKeyField.LooksLikeKey(Formatted + "X") && !LicenseKeyField.LooksLikeKey(null));
        Check("… nor for 20 letters and digits with a 0, 1, I or O, which can never be a key (in any case)",
              new[] { "0", "1", "I", "O", "i", "o" }.All(c => !LicenseKeyField.LooksLikeKey("FSK-S7Q4M-XH2PZ-9WJ3R-TV8C" + c)) &&
              !LicenseKeyField.LooksLikeKey("10101-OIOIO-10101-OIOIO") && !LicenseKeyField.LooksLikeKey("20261116 0744 12345678"));
        Check("the clipboard is read unasked only off the Mac (macOS alerts on a pasteboard read without a user action)",
              LicenseKeyField.ReadsClipboardUnasked == !OperatingSystem.IsMacOS());
        Check("the button labels are the spec's words",
              StudioLicenseTexts.Label(LicenseAction.CheckInNow) == "Check in now" && StudioLicenseTexts.Label(LicenseAction.OpenPortal) == "Open customer portal" &&
              StudioLicenseTexts.Label(LicenseAction.UseLicenseFile) == "Use a license file" && StudioLicenseTexts.Label(LicenseAction.SaveDeactivationFile) == "Save deactivation file…" &&
              StudioLicenseTexts.Label(LicenseAction.ContactFilmSense) == "Contact Film Sense" && StudioLicenseTexts.Label(LicenseAction.ShowFile) == "Show file");
        Check("the default computer name: \"Windows PC ·1A2B3C\", \"Mac ·…\", \"Linux PC ·…\"",
              StudioLicenseTexts.DefaultComputerName("FS-00000000000000001A2B3C", "windows") == "Windows PC ·1A2B3C" &&
              StudioLicenseTexts.DefaultComputerName("FS-00000000000000001A2B3C", "macos") == "Mac ·1A2B3C" &&
              StudioLicenseTexts.DefaultComputerName("FS-00000000000000001A2B3C", "linux") == "Linux PC ·1A2B3C");
    }

    // ---- the rig -----------------------------------------------------------------------------------------------------------------

    /// <summary>One computer's FS Studio for a test: a folder, a fake clock at <see cref="T0"/>, the stub, and the starts of
    /// LicensingService over them (each <see cref="Start"/> is a new start of the program; the previous one is stopped).</summary>
    private sealed class Rig : IDisposable
    {
        private readonly bool _ownsStub;
        private readonly List<string> _log = [];
        private int _shell, _changes, _posts;

        private Rig(string root, FakeTime clock, NetStub stub, bool ownsStub)
        {
            Root = root;
            Clock = clock;
            Stub = stub;
            _ownsStub = ownsStub;
        }

        public string Root { get; }
        public FakeTime Clock { get; }
        public NetStub Stub { get; }
        public LicensingService Service { get; private set; } = null!;
        public LicenseStore Store => Service.Store!;
        public Dictionary<string, object> Settings { get; } = new(StringComparer.Ordinal);
        public int ShellRequests => Volatile.Read(ref _shell);
        public int Changes => Volatile.Read(ref _changes);
        public int Posts => Volatile.Read(ref _posts);
        public string LogText { get { lock (_log) return string.Join("\n", _log); } }

        public static Rig Create(string name, FakeTime? clock = null, NetStub? stub = null)
        {
            string root = Path.Combine(_run, name);
            Directory.CreateDirectory(root);
            clock ??= new FakeTime(T0);
            var c = clock;
            return new Rig(root, clock, stub ?? new NetStub(Prod, "t-prod", () => c.Now), ownsStub: stub is null);
        }

        public LicenseStoreOptions StoreOptions(Func<string?> readM1, string? h1, FaultInjector? faults) => new()
        {
            UserRoot = Root,
            UserLicensesDir = Path.Combine(Root, "licenses"),
            UserStateDir = Path.Combine(Root, "state"),
            MachineLicensesDir = Path.Combine(Root, "machine", "licenses"),
            MachineStateDir = Path.Combine(Root, "machine", "state"),
            Clock = Clock,
            ReadOsMachineId = readM1,
            ReadHardwareId = () => h1,
            ReadHostName = () => Host,
            ReadLegacyId = () => null,
            IsMacOS = false,
            IsElevated = () => false,
            Faults = faults,
        };

        public LicensingClientOptions ClientOptions(bool offline, Uri? server) => new()
        {
            App = LicensingApp.Studio,
            Version = "9.9.9",
            Endpoints = offline ? LicensingEndpoints.OffForTesting(LicensingTexts.ChecksOff) : LicensingEndpoints.ForTesting(server ?? Stub.Base),
            Proxy = ProxySetting.Direct,
            Clock = Clock,
        };

        /// <summary>A start of FS Studio on this computer (Initialize, synchronous); the previous start is stopped.</summary>
        public LicensingService Start(bool? enforced, bool offline = false, FaultInjector? faults = null, Func<string?>? readM1 = null, string? h1 = H1,
                                      Uri? server = null, TimeSpan? machineIdWait = null)
        {
            Service?.Dispose();
            Volatile.Write(ref _shell, 0);
            Volatile.Write(ref _changes, 0);
            var options = new LicensingServiceOptions
            {
                Store = StoreOptions(readM1 ?? (() => M1), h1, faults),
                Client = ClientOptions(offline, server),
                Local = new LocalChecks { IsLinux = () => false },
                MachineIdWait = machineIdWait ?? TimeSpan.FromSeconds(2),
                Post = action =>
                {
                    Interlocked.Increment(ref _posts);
                    action();
                },
                Log = (message, ex) => { lock (_log) _log.Add(ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}"); },
                Zone = Zone,
                AppVersion = "9.9.9",
                Settings = Settings,
                Random = new Random(16),
            };
            // null: the build switch (the options' default)
            var service = new LicensingService(enforced is { } on ? options with { Enforced = on } : options);
            service.ShellRequested += (_, _) => Interlocked.Increment(ref _shell);
            service.Changed += (_, _) => Interlocked.Increment(ref _changes);
            Service = service;
            service.Initialize();
            return service;
        }

        /// <summary>Moves the fake clock forward by <paramref name="total"/>, one timer at a time, waiting (in real time) for a
        /// check the scheduler started, so a request's timeout never fires under a check still talking to the stub.</summary>
        public async Task StepAsync(TimeSpan total)
        {
            for (var done = TimeSpan.Zero; done < total;)
            {
                done += Clock.AdvanceToNext(total - done);
                if (Service.Scheduler?.Current is { IsCompleted: false } current) await Task.WhenAny(current, Task.Delay(5000));
            }
        }

        /// <summary>Moves the fake clock a minute at a time until <paramref name="done"/> holds (or <paramref name="max"/> passed).</summary>
        public async Task StepUntilAsync(Func<bool> done, TimeSpan max)
        {
            for (var passed = TimeSpan.Zero; passed < max && !done(); passed += Minute) await StepAsync(Minute);
        }

        public void Dispose()
        {
            Service?.Dispose();
            if (_ownsStub) Stub.Dispose();
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------

    private static bool Is(LicenseMessage message, string text, params LicenseAction[] actions) =>
        message.Text == text && message.Actions.SequenceEqual(actions);

    private static string Describe(LicenseMessage message) => $"\"{message.Text}\" {Buttons(message.Actions)}";

    private static string Buttons(IEnumerable<LicenseAction> actions)
    {
        var list = actions.Select(a => $"[{StudioLicenseTexts.Label(a)}]").ToList();
        return list.Count == 0 ? "no button" : string.Join(" ", list);
    }

    private static async Task<bool> Until(Func<bool> condition, int timeoutMs = 10_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) return false;
            await Task.Delay(10);
        }
        return true;
    }

    private static void Group(string name, Action run) => Group(name, () => { run(); return Task.CompletedTask; });

    private static void Group(string name, Func<Task> run)
    {
        Console.WriteLine($"-- {name}");
        try { run().GetAwaiter().GetResult(); }
        catch (Exception ex) { Check($"{name}: no unexpected exception", false, ex.ToString()); }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        lock (Out)
        {
            if (ok) _pass++; else _fail++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : "  [" + detail + "]")}");
        }
    }

    private static bool IsInside(string path, string folder)
    {
        string p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string f = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(f, LicenseStore.PathComparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A deny ACE (or mode bits) on a folder, taken off again on dispose.</summary>
    private sealed class Denial(Action undo, bool applied) : IDisposable
    {
        public bool Applied { get; } = applied;
        public void Dispose() => undo();
    }

    // a folder this user can't create anything in (Windows: deny ACE; elsewhere 0555, which root ignores)
    private static Denial DenyWrites(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(dir);
            var me = WindowsIdentity.GetCurrent().User!;
            var rule = new FileSystemAccessRule(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.WriteData | FileSystemRights.AppendData,
                                                AccessControlType.Deny);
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
}
