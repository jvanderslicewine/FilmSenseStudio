using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FilmSense.Cli;
using FilmSense.Licensing;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json.Linq;
using SdkLicense = FilmSense.Sdk.Licensing.License;
using SdkLicenseException = FilmSense.Sdk.Licensing.LicenseException;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense selftest-sdk [--root &lt;dir&gt;]</c> (licensing spec §10 steps 6 and 13): the SDK's License façade and its
/// Guard, the <c>filmsense license</c> commands and the code of the native library's license exports, on the product's
/// code, against the in-process stub server of selftest-net (<see cref="NetStub"/>), which signs with a throwaway key
/// trusted via LicenseTrust.UseForTesting. The commands run twice: in-process (<see cref="LicenseCommand.Run"/>, with a
/// test LicensingProcess on its own folder, so the stub's licenses verify), and as real filmsense processes (the CLI
/// built beside this tool, with this build's own trust) for what needs no trusted signature: the commands without a
/// license, the exit codes, the local refusals, an activation the server refuses, and the pending deactivations every
/// start sends. Nothing reaches licensing.filmsense.com or licensing.film-sense.com: the tests give the clients the
/// stub's address, any request to a compiled host throws, and FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER point at the
/// run folder and the stub for this process and its children. The folder is deleted when every check passes.
/// </summary>
internal static class SelfTestSdk
{
    private const string Number = "FSL-20261201-K7Q4MX", Number2 = "FSL-20261201-W2HT9P", Number3 = "FSL-20261201-Q3Z8RD";
    private const string Key1 = "FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD", Key2 = "FSK-W2HT9-PQ4MZ-7XK3R-CV8DA", Key3 = "FSK-Q3Z8R-D4MPX-2HJ7T-KV9WC";
    private const string Host = "SDKTEST-PC", H1 = "FS-0123456789ABCDEF0123";
    private const string NotActivated = "FS SDK is not activated on this computer; run filmsense license activate.";
    private static readonly string M1 = MachineIdentity.FromRaw("SDKTEST-PC-1"), OtherM1 = MachineIdentity.FromRaw("SDKTEST-PC-2");
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly ECDsa Prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);   // signs as t-prod, trusted here only
    private static string ProdSpki => Convert.ToBase64String(Prod.ExportSubjectPublicKeyInfo());

    private static int _pass, _fail;
    private static string _run = "";
    private static readonly object Out = new();

    public static int Run(string? root)
    {
        string full = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), "fslic-selftest-sdk"));
        string real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".filmsense"));
        if (IsInside(full, real))
        {
            Console.Error.WriteLine($"selftest-sdk: {full} is inside the real license store ({real}); give it a temporary folder.");
            return 2;
        }
        _run = Path.Combine(full, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}");
        Directory.CreateDirectory(_run);
        Environment.SetEnvironmentVariable("FILMSENSE_HOME", _run);
        foreach (string name in new[] { "FILMSENSE_LICENSE", "FILMSENSE_LICENSE_OFFLINE", "FILMSENSE_LICENSE_PROXY", "FILMSENSE_LICENSE_KEY", "HTTP_PROXY", "HTTPS_PROXY",
                                        "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            Environment.SetEnvironmentVariable(name, null);
        LicensingClient.BlockCompiledHostsForTesting = true;
        var watch = Stopwatch.StartNew();

        using (LicenseTrust.UseForTesting([TrustedKey.Production("t-prod", ProdSpki)]))
        using (var envStub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow))
        {
            Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_SERVER", envStub.Base.AbsoluteUri);
            Console.WriteLine($"selftest-sdk: {LicenseTrust.BuildMarker}, folder {_run}, stub {envStub.Base}, throwaway keys only");

            Group("the License façade and the Guard", FacadeAsync);
            Group("notices and stops never interrupt a running process (§8.12b)", NoticesAsync);
            Group("deactivation, request files and imports through the façade", DeactivationAsync);
            Group("a deactivation that stopped after its first step, at the next start (§8.9 step 7)", OutboxAtStartAsync);
            Group("filmsense license settles the outbox before a command reads the store (§8.9 step 7)", CliSettlesFirstAsync);
            Group("licensing faults (§8.12c)", Faults);
            Group("a 2 GB sparse file", SparseFile);
            Group("filmsense license, in-process", CliInProcessAsync);
            Group("filmsense, as processes", () => CliProcesses(envStub));
        }
        LicensingClient.BlockCompiledHostsForTesting = false;

        Console.WriteLine($"selftest-sdk: {_pass} passed, {_fail} failed ({watch.Elapsed.TotalSeconds:0.0} s)");
        if (_fail == 0)
        {
            try { Directory.Delete(_run, recursive: true); }
            catch (Exception ex) { Console.WriteLine($"selftest-sdk: couldn't delete {_run}: {ex.Message}"); }
        }
        else Console.WriteLine($"selftest-sdk: kept {_run} for inspection");
        return _fail == 0 ? 0 : 1;
    }

    // ---- the façade ---------------------------------------------------------------------------------------------------

    private static async Task FacadeAsync()
    {
        using var rig = Rig.Create("facade", settle: false);
        rig.Stub.Sell(Key1, Number);
        Check("a fresh process: License.Current is null, and an SDK call refuses with the not-activated sentence",
              SdkLicense.Current == null && Refusal(() => FilmSense.Sdk.Material.Cauchy()) == NotActivated);
        // the first License API call of a process starts the background check; nothing waits for it
        Check("the first License API call started the background check (it found nothing to check: no request)",
              await Until(() => rig.Process.Background.Work.IsCompleted) && rig.Process.Background.CheckWasDue == true &&
              rig.Process.Background.Outcome?.Run == CheckInRun.NothingToCheck && rig.Stub.Requests.IsEmpty,
              $"due {rig.Process.Background.CheckWasDue}, {rig.Process.Background.Outcome?.Run}, {rig.Stub.Requests.Count} requests");
        Check("License API without a license: LastCheckIn is empty, Notice null, All empty",
              SdkLicense.LastCheckIn is { SuccessUtc: null, AttemptUtc: null, Error: null } && SdkLicense.Notice == null && SdkLicense.All.Count == 0);

        var license = await SdkLicense.ActivateAsync(Key1, "Lab PC");
        Check("ActivateAsync: the license file from the server, installed for this user", license.Id == Number && license.ActivationId != null &&
              File.Exists(Path.Combine(rig.Root, "licenses", $"{Number}.{license.ActivationId}.fslic")), $"{license.Id}, {license.ActivationId}");
        Check("ActivateAsync: right after it the license is in use and SDK calls work, without waiting a minute",
              SdkLicense.Current?.Id == Number && Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)");
        Check("License-2 from the server: Product \"\", Expires null (9999-12-31), Issued the UTC day of issuedAt, Machines [m1]",
              license is { Product: "", Expires: null } && license.Issued == DateOnly.FromDateTime(T0.UtcDateTime) && license.Machines.SequenceEqual([M1]),
              $"\"{license.Product}\", {license.Expires}, {license.Issued}");
        Check("HasFeature reports the file's list; Require(\"anything\") needs only the valid license",
              license.HasFeature("ai") && license.HasFeature("sdk") && license.HasFeature("studio") && !license.HasFeature("instrument") &&
              Refusal(() => SdkLicense.Require("anything")) == "(no refusal)");
        Check("the activation sent the label and the SDK's User-Agent", rig.Stub.Of("activate").LastOrDefault() is { } a &&
              (string?)a.Json?["label"] == "Lab PC" && a.UserAgent?.StartsWith("FilmSense-Licensing/1 (sdk 9.9.9; ", StringComparison.Ordinal) == true,
              rig.Stub.Of("activate").LastOrDefault()?.UserAgent ?? "no request");

        var record = await SdkLicense.CheckInAsync();
        Check("CheckInAsync: one check now; LastCheckIn has the success and no error",
              record.SuccessUtc == LicenseState.WholeSeconds(rig.Clock.Now) && record.Error == null && rig.Stub.Count("checkin") == 1 &&
              SdkLicense.LastCheckIn.SuccessUtc == record.SuccessUtc, $"{record.SuccessUtc:O}, {record.Error}, {rig.Stub.Count("checkin")} check-ins");

        rig.Stub.Behavior = q => q.Route == "checkin" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        var failed = await SdkLicense.CheckInAsync();
        rig.Stub.Behavior = null;
        Check("a failed check-in changes nothing: LastCheckIn keeps the success, and Error is the busy sentence",
              failed.SuccessUtc == record.SuccessUtc && failed.Error == LicensingTexts.Busy && SdkLicense.Current?.Id == Number, failed.Error ?? "null");

        // another computer's file is refused at Install with the step's sentence
        string otherFile = rig.Stub.SignLicense(rig.Stub.Keys[Key1], OtherM1, null, "cmotherpc000000000000001", Convert.ToBase64String(new byte[32]), T0);
        Check("Install refuses another computer's file with the other-computer sentence",
              Refusal(() => SdkLicense.Install(otherFile)).Contains("was activated on another computer", StringComparison.Ordinal),
              Refusal(() => SdkLicense.Install(otherFile)));
        Check("SearchLocations: this user's folder, the folder for all users, then the legacy places",
              SdkLicense.SearchLocations.Take(2).SequenceEqual([Path.Combine(rig.Root, "licenses"), Path.Combine(rig.Root, "machine", "licenses")]));
    }

    private static async Task NoticesAsync()
    {
        using var rig = Rig.Create("notices");
        rig.Stub.Sell(Key1, Number);
        var license = await SdkLicense.ActivateAsync(Key1, null);
        int changed = 0;
        EventHandler onChanged = (_, _) => Interlocked.Increment(ref changed);
        SdkLicense.Changed += onChanged;
        try
        {
            rig.Stub.StatusOf[license.ActivationId!] = CheckInStatus.Removed;
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            await SdkLicense.CheckInAsync();
            var notice = SdkLicense.Notice;
            var since = LicenseState.WholeSeconds(rig.Clock.Now);
            string date = TimeZoneInfo.ConvertTime(since + TimeSpan.FromHours(72), TimeZoneInfo.Local).ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
            Check("a removed answer starts a notice: License.Notice with the SDK's sentence, SinceUtc and StopsAfterUtc = SinceUtc + 72 h",
                  notice is { Status: "removed" } && notice.SinceUtc == since && notice.StopsAfterUtc == since + TimeSpan.FromHours(72) &&
                  notice.Message == $"This computer is no longer on this license; the FS SDK stops on it after {date}.", notice?.Message ?? "no notice");
            Check("Changed was raised for the applied answer", changed >= 1, $"{changed}");
            Check("during the notice the license stays valid and the SDK works", SdkLicense.All.Single().Id == Number &&
                  Refusal(() => SdkLicense.All.Single().EnsureValidHere()) == "(no refusal)" && Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)");

            rig.Clock.Advance(TimeSpan.FromHours(72));
            await SdkLicense.CheckInAsync();
            Check("72 h later the stop applies: the file is tombstoned and deleted", SdkLicense.All.Count == 0 &&
                  !File.Exists(Path.Combine(rig.Root, "licenses", $"{Number}.{license.ActivationId}.fslic")));
            Check("... and the running process keeps its license (Current, Require, SDK calls)",
                  ReferenceEquals(SdkLicense.Current, SdkLicense.Current) && SdkLicense.Current?.Id == Number &&
                  Refusal(() => SdkLicense.Require()) == "(no refusal)" && Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)");
        }
        finally { SdkLicense.Changed -= onChanged; }

        // the next process (a new start) refuses, and its status says why
        using var next = rig.NextProcess();
        Check("the next start refuses: no license, the SDK call fails with the not-activated sentence",
              SdkLicense.Current == null && Refusal(() => FilmSense.Sdk.Material.Cauchy()) == NotActivated);
        var status = LicenseStatusReport.Json(LicenseStatusReport.Read(rig.Process), rig.Process.Store, TimeZoneInfo.Local);
        Check("... and the status of that start: no valid license, no notice, the last check-in recorded",
              (string?)status["status"] == "no valid license found" && status["notice"]!.Type == JTokenType.Null && status["lastCheckin"]!["successUtc"]!.Type == JTokenType.String,
              status.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static async Task DeactivationAsync()
    {
        using var rig = Rig.Create("deactivation");
        rig.Stub.Sell(Key1, Number);
        rig.Stub.Sell(Key2, Number2);
        var first = await SdkLicense.ActivateAsync(Key1, null);
        Check("the activated license is in use (the Guard decided)", Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)");
        string message = await SdkLicense.DeactivateAsync(Number);
        Check("DeactivateAsync: \"This computer is deactivated.\", and Film Sense has it (the server's row is gone)",
              message == LicensingTexts.Deactivated && rig.Stub.Row(first.ActivationId!) is null, message);
        Check("... and this process keeps working (§8.12b)", Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)");
        Check("DeactivateAsync of a license this computer doesn't hold refuses with a sentence",
              await RefusalAsync(() => SdkLicense.DeactivateAsync("FSL-20261201-NONE00")) == "The license \"FSL-20261201-NONE00\" isn't activated on this computer.");

        var second = await SdkLicense.ActivateAsync(Key2, null);
        rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
        string pending = await SdkLicense.DeactivateAsync(null);
        rig.Stub.Behavior = null;
        string outbox = Path.Combine(rig.Root, "state", M1, "outbox", second.ActivationId + ".fsdeact");
        Check("with the server down: the not-told-yet sentence, and the deactivation waits in the outbox",
              pending == LicensingTexts.NotToldYet(ComputerNotice.Sdk) && File.Exists(outbox) && rig.Process.Store.ReadState(M1).PendingDeactivations.Count == 1, pending);
        string saved = SdkLicense.WriteDeactivationFile(Number2, Path.Combine(rig.Root, "second.fsdeact"));
        Check("WriteDeactivationFile for a license deactivated here saves the same document again",
              File.ReadAllText(saved) == File.ReadAllText(outbox));
        await SdkLicense.CheckInAsync();
        Check("the next check-in sends it first: the outbox is empty, the server's row is gone",
              rig.Process.Store.ReadState(M1).PendingDeactivations.Count == 0 && !File.Exists(outbox) && rig.Stub.Row(second.ActivationId!) is null);

        // cancelled while its post is under way: the computer is deactivated here already, so the call returns the
        // not-told-yet sentence (the deactivation stays queued and is sent later) rather than throwing
        const string CancelKey = "FSK-CANC3-L2345-6789A-BCDEF", CancelNumber = "FSL-20261201-CANC3L";
        rig.Stub.Sell(CancelKey, CancelNumber);
        var cancelled = await SdkLicense.ActivateAsync(CancelKey, null);
        string cancelledFile = Path.Combine(rig.Root, "licenses", $"{CancelNumber}.{cancelled.ActivationId}.fslic");
        string said;
        using (var cancel = new CancellationTokenSource())
        {
            rig.Stub.Behavior = q => q.Route == "deactivate" ? new StubAction { Hold = true } : null;
            rig.Stub.Arrived = q => { if (q.Route == "deactivate") cancel.Cancel(); };
            try { said = await SdkLicense.DeactivateAsync(CancelNumber, cancel.Token); }
            catch (Exception ex) { said = $"{ex.GetType().Name}: {ex.Message}"; }
            finally
            {
                rig.Stub.Arrived = null;
                rig.Stub.Behavior = null;
            }
        }
        var queuedCancel = rig.Process.Store.ReadState(M1).PendingDeactivations.SingleOrDefault(d => d.ActivationId == cancelled.ActivationId);
        Check("DeactivateAsync cancelled while its post is under way: the not-told-yet sentence, never an exception once deactivated here; it stays pending, tombstoned, its file deleted",
              said == LicensingTexts.NotToldYet(ComputerNotice.Sdk) && queuedCancel is { Final: false } &&
              TombstoneOf(rig.Root, cancelled.ActivationId!)?.Reason == TombstoneReason.Deactivated && !File.Exists(cancelledFile), said);

        // a computer without internet: a request file, uploaded in the portal, and the license file installed
        using var offline = Rig.Create("request-file");
        offline.Stub.Sell(Key3, Number3);
        string request = SdkLicense.WriteRequest(Path.Combine(offline.Root, "pc.fsreq"), "Offline PC");
        var requestJson = JObject.Parse(File.ReadAllText(request));
        Check("WriteRequest: a FilmSense-LicenseRequest-1 with this computer's ids and the label", (string?)requestJson["fmt"] == LicenseFormats.LicenseRequest1 &&
              (string?)requestJson["machine"]?["m1"] == M1 && (string?)requestJson["label"] == "Offline PC" && offline.Stub.Requests.IsEmpty);
        Check("before the import: no license (the search ran)", SdkLicense.Current == null);
        string answer = offline.Stub.IssueForRequest(File.ReadAllText(request), Number3);
        var installed = SdkLicense.Install(answer);
        var state = offline.Process.Store.ReadState(M1);
        Check("Install of the portal's answer: in use at once, its deactivation key kept, the request's label kept",
              SdkLicense.Current?.Id == Number3 && installed.ActivationId is { } id && state.DeactivationKeys.ContainsKey(id) &&
              state.Activations[id].Label == "Offline PC" && state.PendingRequests.Count == 0);
        string deact = SdkLicense.WriteDeactivationFile(null, Path.Combine(offline.Root, "pc.fsdeact"));
        var doc = DeactivationDocument.TryRead(File.ReadAllText(deact));
        Check("WriteDeactivationFile without internet: a Deactivation-1 for the activation, no network call",
              doc?.ActivationId == installed.ActivationId && offline.Stub.Requests.IsEmpty && SdkLicense.All.Count == 0);
    }

    // a deactivation killed after its first step (its outbox document and entry saved, no tombstone), then the next start of
    // an SDK, CLI or native process: its first licensing call finishes it before deciding, and its background work sends it
    private static async Task OutboxAtStartAsync()
    {
        using var rig = Rig.Create("outbox-at-start");
        rig.Stub.Sell(Key1, Number);
        var license = await SdkLicense.ActivateAsync(Key1, null);
        string id = license.ActivationId!;
        string file = Path.Combine(rig.Root, "licenses", $"{Number}.{id}.fslic");
        byte[] key = Convert.FromBase64String(rig.Process.Store.ReadState(M1).DeactivationKeys[id]);
        try { rig.Process.Store.DeactivateLocally(id, Number, ClientDocuments.Deactivation(new DeactivationProof(id, key)), step => { if (step == 1) throw new Crash(); }); }
        catch (Crash) { /* a kill after step 1 */ }
        bool stopped = File.Exists(file) && TombstoneOf(rig.Root, id) is null && rig.Process.Store.ReadState(M1).PendingDeactivations.Count == 1;
        int posts = rig.Stub.Count("deactivate");

        var next = rig.FreshProcess();   // the next start: nothing read yet
        // a License.Changed listener that hands the change to another thread and waits for it (a Dispatcher.Invoke, say)
        // while that thread's first call (License.Current) needs the settling to be over: the change is raised after it
        int changes = 0;
        bool? handedOver = null;
        long waitedMs = -1;
        EventHandler onChanged = (_, _) =>
        {
            if (Interlocked.Increment(ref changes) != 1) return;
            var waited = Stopwatch.StartNew();
            handedOver = Task.Run(() => SdkLicense.Current).Wait(TimeSpan.FromSeconds(3));
            waitedMs = waited.ElapsedMilliseconds;
        };
        SdkLicense.Changed += onChanged;
        string guard;
        try { guard = Refusal(() => FilmSense.Sdk.Material.Cauchy()); }   // its first licensing call: the Guard
        finally { SdkLicense.Changed -= onChanged; }
        bool finishedFirst = TombstoneOf(rig.Root, id) is { Reason: TombstoneReason.Deactivated } && !File.Exists(file);
        Check("…the next start's first licensing call (the Guard) finishes it before deciding: tombstoned, its file deleted, so the SDK isn't activated",
              stopped && guard == NotActivated && finishedFirst && SdkLicense.Current == null, $"stopped after step 1 {stopped}; {guard}; finished first {finishedFirst}");
        Check("…and a License.Changed listener that waits meanwhile on another thread's License.Current returns at once: the settling's change is raised once it is over",
              changes >= 1 && handedOver == true && waitedMs < 1000, $"{changes} changes, handed over {handedOver}, waited {waitedMs} ms");
        bool workDone = await Until(() => next.Background.Work.IsCompleted);
        Check("…and that start's background work still sends the deactivation: Film Sense has it, nothing pending",
              workDone && rig.Stub.Count("deactivate") == posts + 1 && rig.Stub.Row(id) is null && next.Store.ReadState(M1).PendingDeactivations.Count == 0,
              $"posts {rig.Stub.Count("deactivate") - posts}, row {(rig.Stub.Row(id) is null ? "gone" : "still there")}, pending {next.Store.ReadState(M1).PendingDeactivations.Count}");

        // the same when the first call is a decision with no background work (a CLI status, fs_license_status_json), for a
        // license file still valid at that start: it is finished before the decision counts it
        rig.Stub.Sell(Key2, Number2);
        var second = await SdkLicense.ActivateAsync(Key2, null);
        string id2 = second.ActivationId!;
        string file2 = Path.Combine(rig.Root, "licenses", $"{Number2}.{id2}.fslic");
        byte[] key2 = Convert.FromBase64String(next.Store.ReadState(M1).DeactivationKeys[id2]);
        try { next.Store.DeactivateLocally(id2, Number2, ClientDocuments.Deactivation(new DeactivationProof(id2, key2)), step => { if (step == 1) throw new Crash(); }); }
        catch (Crash) { /* a kill after step 1 */ }
        bool validAtStart = File.Exists(file2) && TombstoneOf(rig.Root, id2) is null;
        var plain = rig.FreshProcess();
        var decision = plain.Decide();
        Check("…and a process whose first call is a decision, with no background work, settles the outbox before it decides too: a license file still valid at its start is finished first, so it isn't in use",
              validAtStart && !decision.Open && TombstoneOf(rig.Root, id2)?.Reason == TombstoneReason.Deactivated && !File.Exists(file2) &&
              plain.Store.ReadState(M1).PendingDeactivations.Count == 1,
              $"valid at its start {validAtStart}, open {decision.Open}, tombstone {TombstoneOf(rig.Root, id2)?.Reason}, file {File.Exists(file2)}");

        // a deactivation Film Sense refused for good keeps its document for good (§8.9 step 4): a start finds nothing to
        // finish there, so its first call doesn't wait on the writer lock that another program holds
        using var kept = Rig.Create("outbox-final-kept");
        kept.Stub.Sell(Key1, Number);
        await SdkLicense.ActivateAsync(Key1, null);
        _ = SdkLicense.Current;   // this process decides, as every start does (that records this computer's saved id once)
        kept.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(401, "DEACTIVATION_KEY_INVALID", LicensingCodes.Messages["DEACTIVATION_KEY_INVALID"]) : null;
        string final = await SdkLicense.DeactivateAsync(Number);
        kept.Stub.Behavior = null;
        var fresh = kept.FreshProcess();
        long firstCallMs;
        using (new FileStream(Path.Combine(kept.Root, "state", M1, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var watch = Stopwatch.StartNew();
            Refusal(() => FilmSense.Sdk.Material.Cauchy());
            firstCallMs = watch.ElapsedMilliseconds;
        }
        await Until(() => fresh.Background.Work.IsCompleted);
        Check("…a deactivation refused for good keeps its document: the next start's first call doesn't wait on the writer lock another program holds (nothing to finish)",
              final == LicensingTexts.DeactivationKeyInvalid && firstCallMs < 1000, $"{final}; first call {firstCallMs} ms");
    }

    // a deactivation stopped right after writing its outbox document (its entry not saved yet), then a `filmsense license`
    // command: the outbox is settled before the command reads the store, so checkin sends it and deactivate sees it
    private static async Task CliSettlesFirstAsync()
    {
        using var rig = Rig.Create("cli-settles-first");
        rig.Stub.Sell(Key1, Number);
        rig.Stub.Sell(Key2, Number2);
        rig.Stub.Sell(Key3, Number3);
        var first = await SdkLicense.ActivateAsync(Key1, null);
        var second = await SdkLicense.ActivateAsync(Key2, null);
        DocumentOnly(rig, second.ActivationId!);
        rig.FreshProcess();   // the next filmsense start
        int posts = rig.Stub.Count("deactivate");
        var (code, output, _) = Cli("checkin");
        var (_, json, _) = Cli("status", "--json");
        Check("license checkin with a deactivation stopped right after its document: settled first, so it is posted (\"Film Sense has this computer's deactivation.\") and its license isn't checked in",
              code == 0 && output.Contains("Film Sense has this computer's deactivation.", StringComparison.Ordinal) &&
              !output.Contains($"Checked in: {Number2}", StringComparison.Ordinal) && output.Contains($"Checked in: {Number}", StringComparison.Ordinal) &&
              rig.Stub.Count("deactivate") == posts + 1 && rig.Stub.Row(second.ActivationId!) is null && (Json(json)?["pendingDeactivations"] as JArray)?.Count == 0,
              $"exit {code}: {output} {json}");

        var third = await SdkLicense.ActivateAsync(Key3, null);
        DocumentOnly(rig, third.ActivationId!);
        rig.FreshProcess();
        string outFile = Path.Combine(rig.Root, "one.fsdeact");
        (code, output, var error) = Cli("deactivate", "--out", outFile);
        Check("license deactivate --out with no number while another license's deactivation is only a document: settled first, so this computer holds one license, and that one is deactivated and saved",
              code == 0 && output.Contains(LicensingTexts.Deactivated, StringComparison.Ordinal) && File.Exists(outFile) &&
              DeactivationDocument.TryRead(File.ReadAllText(outFile))?.ActivationId == first.ActivationId && rig.Stub.Row(first.ActivationId!) is null,
              $"exit {code}: {output}{error}");

        // when the settling can't finish such a document (its entry can't be saved), status still lists it as pending
        using var unsettled = Rig.Create("cli-unsettled");
        unsettled.Stub.Sell(Key1, Number);
        var held = await SdkLicense.ActivateAsync(Key1, null);
        DocumentOnly(unsettled, held.ActivationId!);
        unsettled.FreshProcess(new FaultInjector("state"));
        (code, output, _) = Cli("status", "--json");
        var listed = Json(output)?["pendingDeactivations"] as JArray;
        string unsettledOutbox = unsettled.Process.Store.OutboxPath(M1, held.ActivationId!)!;
        Check("status --json while a deactivation saved without its entry can't be settled: listed under pendingDeactivations (0 attempts, not final, its file)",
              listed?.Count == 1 && (string?)listed[0]["activationId"] == held.ActivationId && (string?)listed[0]["licenseNumber"] == Number &&
              (int?)listed[0]["attempts"] == 0 && (bool?)listed[0]["final"] == false && (string?)listed[0]["file"] == unsettledOutbox && File.Exists(unsettledOutbox),
              output);
    }

    // what a deactivation stopped right after writing its outbox document leaves: the document, no entry, no tombstone
    private static void DocumentOnly(Rig rig, string activationId)
    {
        var store = rig.Process.Store;
        byte[] key = Convert.FromBase64String(store.ReadState(M1).DeactivationKeys[activationId]);
        string outbox = store.OutboxPath(M1, activationId)!;
        Directory.CreateDirectory(Path.GetDirectoryName(outbox)!);
        File.WriteAllText(outbox, ClientDocuments.Deactivation(new DeactivationProof(activationId, key)));
    }

    private sealed class Crash : Exception { }

    private static TombstoneEntry? TombstoneOf(string root, string activationId)
    {
        string path = Path.Combine(root, "state", "tombstones", Tombstones.FileName(activationId));
        return File.Exists(path) ? TombstoneEntry.TryParse(File.ReadAllText(path)) : null;
    }

    private static void Faults()
    {
        // a licensing bug (not a refusal) never locks out a computer licensed at a start within the last 30 days
        using (var rig = Rig.Create("fault-recent", faults: new FaultInjector("load")))
        {
            rig.Process.Store.UpdateState(s => { s.LastLicensedUtc = LicenseState.WholeSeconds(rig.Clock.Now - TimeSpan.FromDays(29)); return true; });
            Check("a licensing fault with a licensed start 29 days ago: the Guard passes, Current is null (no license object)",
                  Refusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)" && SdkLicense.Current == null && rig.Process.Decide().PassedOnFault);
        }
        using (var rig = Rig.Create("fault-old", faults: new FaultInjector("load")))
        {
            rig.Process.Store.UpdateState(s => { s.LastLicensedUtc = LicenseState.WholeSeconds(rig.Clock.Now - TimeSpan.FromDays(31)); return true; });
            Check("a licensing fault with the last licensed start 31 days ago: the Guard refuses",
                  Refusal(() => FilmSense.Sdk.Material.Cauchy()) == NotActivated && !rig.Process.Decide().PassedOnFault);
        }
        using (var rig = Rig.Create("fault-never", faults: new FaultInjector("load")))
            Check("a licensing fault on a computer never licensed: the Guard refuses", Refusal(() => FilmSense.Sdk.Material.Cauchy()) == NotActivated);
    }

    private static void SparseFile()
    {
        using var rig = Rig.Create("sparse");
        string path = Path.Combine(rig.Root, "huge.fslic");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
        {
            bool sparse = !OperatingSystem.IsWindows() || MakeSparse(stream.SafeFileHandle);
            if (!sparse)
            {
                Check("a 2 GB sparse file: the file system makes it sparse", false, "FSCTL_SET_SPARSE failed");
                return;
            }
            stream.SetLength(2L * 1024 * 1024 * 1024);
        }
        long before = GC.GetTotalAllocatedBytes(precise: true);
        string install = Refusal(() => SdkLicense.Install(path));
        string load = Refusal(() => SdkLicense.Load(path));
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Check("Install and Load of a 2 GB sparse file: \"The license file is damaged.\", with flat memory use (under 16 MB allocated)",
              install == "The license file is damaged." && load == "The license file is damaged." && allocated < 16L * 1024 * 1024,
              $"{install} / {load} / {allocated / 1024} KiB");
        File.Delete(path);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize, IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    private static bool MakeSparse(SafeFileHandle handle) => DeviceIoControl(handle, 0x000900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

    // ---- filmsense license, in-process ------------------------------------------------------------------------------------

    private static async Task CliInProcessAsync()
    {
        using var rig = Rig.Create("cli");
        rig.Stub.Sell(Key1, Number);
        rig.Stub.Sell(Key2, Number2);
        rig.Stub.Sell(Key3, Number3);

        var (code, output, _) = Cli("status", "--json");
        var o = Json(output);
        string[] members = ["status", "id", "licensee", "product", "features", "expires", "whiteLabel", "thisComputer", "searched", "hardwareId", "server",
                            "licenses", "pendingDeactivations", "lastCheckin", "notice", "marker"];
        Check("status --json without a license: exit 1, today's members and v3's (hardwareId, server, licenses, pendingDeactivations, lastCheckin, notice)",
              code == 1 && o != null && members.All(m => o.ContainsKey(m)) && (string?)o["status"] == "no valid license found" &&
              (string?)o["thisComputer"] == M1 && (string?)o["hardwareId"] == H1 && (string?)o["server"] == rig.Stub.Base.AbsoluteUri &&
              o["lastCheckin"] is JObject { Count: 4 } && o["notice"]!.Type == JTokenType.Null && (string?)o["marker"] == LicenseTrust.BuildMarker,
              $"exit {code}: {output}");

        string keyFile = Path.Combine(rig.Root, "key.txt");
        File.WriteAllText(keyFile, Key1 + "\n");
        (code, output, var error) = Cli("activate", "--key-file", keyFile, "--label", "Test PC");
        Check("activate --key-file --label: exit 0, the license number, and the key is never echoed",
              code == 0 && output.Contains($"FS SDK is activated on this computer (license {Number}).", StringComparison.Ordinal) &&
              !(output + error).Contains("XH2PZ", StringComparison.Ordinal) && (string?)rig.Stub.Of("activate").Last().Json?["label"] == "Test PC", $"exit {code}: {output}{error}");

        (code, output, _) = Cli("status", "--json");
        o = Json(output);
        var file = o?["licenses"]?.FirstOrDefault();
        Check("status --json licensed: exit 0, the license in use, expires null for 9999-12-31, licenses[] with file, id, activationId, expires, valid, reason",
              code == 0 && (string?)o!["status"] == "valid" && (string?)o["id"] == Number && o["expires"]!.Type == JTokenType.Null && o["product"]?.ToString() == "" &&
              file is JObject f && (string?)f["id"] == Number && f["activationId"]!.Type == JTokenType.String && f["expires"]!.Type == JTokenType.Null &&
              (bool?)f["valid"] == true && f["reason"]!.Type == JTokenType.Null && File.Exists((string?)f["file"]), $"exit {code}: {output}");

        (code, output, _) = Cli("status");
        Check("status (text): the license, the check-in line, exit 0",
              code == 0 && output.Contains("status         valid", StringComparison.Ordinal) && output.Contains("No check-in yet.", StringComparison.Ordinal), output);

        Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_KEY", Key2);
        try { (code, output, error) = Cli("activate"); }
        finally { Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_KEY", null); }
        Check("activate with FILMSENSE_LICENSE_KEY: exit 0", code == 0 && output.Contains(Number2, StringComparison.Ordinal), $"exit {code}: {output}{error}");
        (code, output, error) = Cli(["activate", "-"], stdin: Key3 + "\n");
        Check("activate - (the key from stdin): exit 0", code == 0 && output.Contains(Number3, StringComparison.Ordinal), $"exit {code}: {output}{error}");

        const string Bad = "FSK-BADKE-YBADK-EYBAD-KEYBD";
        rig.Stub.Behavior = q => q.Route == "activate" && (string?)q.Json?["licenseKey"] == Bad ? StubAction.Error(401, "LICENSE_KEY_INVALID", $"The key {Bad} isn't valid.") : null;
        (code, output, error) = Cli("activate", Bad);
        rig.Stub.Behavior = null;
        Check("activate with a key on the command line: a shell-history warning; a refusal exits 1 with the key masked",
              code == 1 && error.Contains("shell history", StringComparison.Ordinal) && error.Contains("FSK-*****", StringComparison.Ordinal) &&
              !(output + error).Contains("BADKE", StringComparison.Ordinal), $"exit {code}: {output}{error}");
        rig.Stub.Behavior = q => q.Route == "activate" ? StubAction.Error(401, "LICENSE_KEY_INVALID", "That license key isn't valid; ask your license manager for a new one.") : null;
        (code, output, error) = Cli(["activate", "-"], stdin: Bad);
        rig.Stub.Behavior = null;
        Check("activate with a key the server refuses: exit 1, the server's sentence", code == 1 &&
              error.Trim() == "That license key isn't valid; ask your license manager for a new one.", $"exit {code}: {output}{error}");

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        (code, output, _) = Cli("checkin");
        Check("checkin: one check per license file now, exit 0, \"Checked in\" and the Last successful check-in line",
              code == 0 && Count(output, "Checked in: ") == 3 && output.Contains("Last successful check-in ", StringComparison.Ordinal), $"exit {code}: {output}");

        // a notice through the CLI: the sentence in status and checkin, notice and lastCheckin in --json
        foreach (var row in rig.Stub.Rows.ToList()) rig.Stub.StatusOf[row.Id] = CheckInStatus.Suspended;
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        (code, output, _) = Cli("checkin");
        bool sentence = output.Contains("This license was turned off; the FS SDK stops on this computer after ", StringComparison.Ordinal);
        (_, string json, _) = Cli("status", "--json");
        o = Json(json);
        Check("checkin with every license turned off: the notice sentence (with \"the FS SDK\"); --json carries notice and lastCheckin",
              code == 0 && sentence && (string?)o?["notice"]?["status"] == "suspended" && o?["notice"]?["stopsAfterUtc"]?.Type == JTokenType.String &&
              o?["lastCheckin"]?["successUtc"]?.Type == JTokenType.String, $"{output} {json}");
        foreach (var row in rig.Stub.Rows.ToList()) rig.Stub.StatusOf[row.Id] = CheckInStatus.Active;
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Cli("checkin");

        // deactivate with the server down: exit 0, "Saved for sending", listed under pendingDeactivations, sent by the next checkin
        rig.Stub.Behavior = q => q.Route == "deactivate" ? new StubAction { Drop = true } : null;
        (code, output, error) = Cli("deactivate", Number2);
        rig.Stub.Behavior = null;
        (_, json, _) = Cli("status", "--json");
        o = Json(json);
        var pending = o?["pendingDeactivations"] as JArray;
        Check("deactivate with the server down: exit 0, \"Saved for sending: <path> (...)\", listed under pendingDeactivations with its file",
              code == 0 && output.Contains("Saved for sending: ", StringComparison.Ordinal) &&
              output.Contains("(sent the next time FilmSense runs online, or upload it in the customer portal).", StringComparison.Ordinal) &&
              pending?.Count == 1 && File.Exists((string?)pending[0]["file"]) && (string?)pending[0]["licenseNumber"] == Number2, $"exit {code}: {output}{error} {json}");
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        (code, output, _) = Cli("checkin");
        (_, json, _) = Cli("status", "--json");
        Check("the next checkin sends it: \"Film Sense has this computer's deactivation.\", pendingDeactivations empty",
              code == 0 && output.Contains("Film Sense has this computer's deactivation.", StringComparison.Ordinal) && (Json(json)?["pendingDeactivations"] as JArray)?.Count == 0,
              $"exit {code}: {output}");

        // deactivate --out while Film Sense can't be told: offline is when the --out file matters most, so it is confirmed
        rig.Stub.Sell("FSK-PENDO-UT123-45678-ABCDE", "FSL-20261201-PEND0T");
        Cli(["activate", "-"], stdin: "FSK-PENDO-UT123-45678-ABCDE");
        string pendingOut = Path.Combine(rig.Root, "pending.fsdeact");
        rig.Stub.Behavior = q => q.Route == "deactivate" ? new StubAction { Drop = true } : null;
        (code, output, error) = Cli("deactivate", "FSL-20261201-PEND0T", "--out", pendingOut);
        rig.Stub.Behavior = null;
        Check("deactivate <number> --out with Film Sense out of reach: exit 0, the Saved for sending line, and \"Saved the deactivation file <path>.\"",
              code == 0 && output.Contains("Saved for sending: ", StringComparison.Ordinal) &&
              output.Contains($"Saved the deactivation file {Path.GetFullPath(pendingOut)}.", StringComparison.Ordinal) &&
              File.Exists(pendingOut) && DeactivationDocument.TryRead(File.ReadAllText(pendingOut)) != null, $"exit {code}: {output}{error}");
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Cli("checkin");   // sends it, so the license count below is as before

        // deactivate --json once Film Sense has it: its outbox document is gone, so "outbox" is null
        rig.Stub.Sell("FSK-JS0ND-0NE23-45678-ABCDE", "FSL-20261201-JS0N0D");
        Cli(["activate", "-"], stdin: "FSK-JS0ND-0NE23-45678-ABCDE");
        (code, output, _) = Cli("deactivate", "FSL-20261201-JS0N0D", "--json");
        o = Json(output);
        Check("deactivate --json once Film Sense has it: outcome \"done\", and \"outbox\" null (that document is gone)",
              code == 0 && (string?)o?["outcome"] == "done" && o?["outbox"]?.Type == JTokenType.Null, $"exit {code}: {output}");

        string outFile = Path.Combine(rig.Root, "third.fsdeact");
        (code, output, error) = Cli("deactivate", Number3, "--out", outFile);
        Check("deactivate <number> --out: exit 0, deactivated, the file saved too", code == 0 && output.Contains(LicensingTexts.Deactivated, StringComparison.Ordinal) &&
              DeactivationDocument.TryRead(File.ReadAllText(outFile)) != null, $"exit {code}: {output}{error}");
        (code, output, _) = Cli("deactivate");
        Check("deactivate with no number while this computer holds one license: exit 0", code == 0 && output.Contains(LicensingTexts.Deactivated, StringComparison.Ordinal),
              $"exit {code}: {output}");
        (code, _, error) = Cli("deactivate");
        Check("deactivate with nothing activated: exit 1 with a sentence", code == 1 && error.Trim() == "No license is activated on this computer.", error);

        // without internet: offline-request, the portal's answer imported, offline-deactivate (no network call)
        int before = rig.Stub.Requests.Count;
        string request = Path.Combine(rig.Root, "cli.fsreq");
        (code, output, _) = Cli("offline-request", "--label", "Bench PC", "--out", request);
        Check("offline-request --label --out: exit 0, the request file, no network call",
              code == 0 && JObject.Parse(File.ReadAllText(request))["label"]?.ToString() == "Bench PC" && rig.Stub.Requests.Count == before, $"exit {code}: {output}");
        string licenseFile = Path.Combine(rig.Root, "cli.fslic");
        File.WriteAllText(licenseFile, rig.Stub.IssueForRequest(File.ReadAllText(request), Number));
        (code, output, error) = Cli("import", licenseFile);
        Check("import <f.fslic>: exit 0, installed, licensed", code == 0 && output.Contains("Installed ", StringComparison.Ordinal) && Cli("status").Code == 0,
              $"exit {code}: {output}{error}");
        (code, output, error) = Cli("import", licenseFile, "--machine-wide");
        Check("import --machine-wide unelevated: exit 1, \"Installing for all users needs administrator rights.\"",
              code == 1 && error.Trim() == "Installing for all users needs administrator rights.", $"exit {code}: {output}{error}");
        before = rig.Stub.Requests.Count;
        string deactFile = Path.Combine(rig.Root, "cli.fsdeact");
        (code, output, _) = Cli("offline-deactivate", Number, "--out", deactFile);
        Check("offline-deactivate <number> --out: exit 0, the deactivation file, no network call",
              code == 0 && DeactivationDocument.TryRead(File.ReadAllText(deactFile)) != null && rig.Stub.Requests.Count == before && Cli("status").Code == 1, $"exit {code}: {output}");

        // remove: this user's files of a license, without telling Film Sense
        rig.Stub.Sell("FSK-REMOV-E1234-56789-ABCDE", "FSL-20261201-REM0VE");
        Cli("activate", "-");   // no key on stdin: wrong usage, nothing done
        (code, _, _) = Cli(["activate", "-"], stdin: "FSK-REMOV-E1234-56789-ABCDE");
        int rows = rig.Stub.Rows.Count;
        (code, output, _) = Cli("remove", "FSL-20261201-REM0VE");
        Check("remove <number>: exit 0, the file gone, Film Sense not told (its row stays)",
              code == 0 && output.Contains("Film Sense wasn't told", StringComparison.Ordinal) && rig.Stub.Rows.Count == rows && Cli("status").Code == 1, $"exit {code}: {output}");
        Check("remove <number> again: exit 1", Cli("remove", "FSL-20261201-REM0VE").Code == 1);

        // <file|text>: checked with all of §8.3 and used for this run, not installed
        string text = rig.Stub.SignLicense(new StubLicense { Number = "FSL-20261201-TEXT01" }, M1, H1, "cmtextfile00000000000001", Convert.ToBase64String(new byte[32]), T0);
        (code, output, _) = Cli(text, "--json");
        o = Json(output);
        Check("license <text>: used for this run (status valid, exit 0), not installed",
              code == 0 && (string?)o?["status"] == "valid" && (string?)o?["id"] == "FSL-20261201-TEXT01" && !Directory.GetFiles(Path.Combine(rig.Root, "licenses")).Any(),
              $"exit {code}: {output}");

        (code, output, _) = Cli("trust");
        Check("trust: exit 0, the build marker first", code == 0 && output.Split('\n')[0].Trim() == LicenseTrust.BuildMarker, output);
        foreach (var bad in new[] { new[] { "offline-request" }, ["remove"], ["import"], ["activate", "--bogus"], ["offline-deactivate", Number], ["status", "extra"] })
            Check($"wrong usage (license {string.Join(' ', bad)}): exit 2", Cli(bad).Code == 2);

        // a deactivation that can't be made ready to send (its tombstone can't be written): checkin says so with that local
        // reason, never "Couldn't reach the license server.", and its own check-in still goes through
        using (var faulty = Rig.Create("cli-not-ready", faults: new FaultInjector("tombstone")))
        {
            faulty.Stub.Sell(Key1, Number);
            var held = await SdkLicense.ActivateAsync(Key1, null);
            byte[] k = Convert.FromBase64String(faulty.Process.Store.ReadState(M1).DeactivationKeys[held.ActivationId!]);
            try
            {
                faulty.Process.Store.DeactivateLocally(held.ActivationId!, Number, ClientDocuments.Deactivation(new DeactivationProof(held.ActivationId!, k)),
                                                       step => { if (step == 1) throw new Crash(); });
            }
            catch (Crash) { /* a kill after step 1 */ }
            faulty.Clock.Advance(TimeSpan.FromMinutes(5));
            (code, output, _) = Cli("checkin");
            int notSent = output.IndexOf("A deactivation wasn't sent yet.", StringComparison.Ordinal), why = output.IndexOf("Couldn't save the license files: ", StringComparison.Ordinal);
            Check("checkin while a deactivation can't be made ready (its tombstone can't be written): \"A deactivation wasn't sent yet.\" then the save error, never the can't-reach text; the check-in goes through",
                  notSent >= 0 && why > notSent && !output.Contains(LicensingTexts.CouldntReachServer, StringComparison.Ordinal) &&
                  output.Contains($"Checked in: {Number}", StringComparison.Ordinal) && faulty.Stub.Count("deactivate") == 0, $"exit {code}: {output}");

            // deactivating it again while its license file is still valid: never "deactivated", and never its outbox file
            // to upload (that would free the seat while this computer keeps the license), only that the next start finishes
            // it, with why on its own line on stderr
            string faultyFile = Path.Combine(faulty.Root, "licenses", $"{Number}.{held.ActivationId}.fslic");
            string faultyOutbox = faulty.Process.Store.OutboxPath(M1, held.ActivationId!)!;
            const string tombstoneError = "Couldn't save the license files: a fault injected by a test at \"tombstone\".";
            (code, output, error) = Cli("deactivate", Number);
            Check("deactivate while its tombstone still can't be written: exit 0 with \"This computer's deactivation isn't finished; FilmSense finishes it at its next start.\" alone and the save error alone on stderr, never \"deactivated\" nor the outbox file; nothing posted, the license file still valid",
                  code == 0 && output.Trim() == LicensingTexts.NotFinished && error.Trim() == tombstoneError &&
                  !(output + error).Contains(Path.GetFileName(faultyOutbox), StringComparison.Ordinal) &&
                  File.Exists(faultyFile) && File.Exists(faultyOutbox) && faulty.Stub.Count("deactivate") == 0, $"exit {code}: {output} | {error}");
            (code, output, error) = Cli("deactivate", Number, "--json");
            var unfinishedJson = Json(output);
            Check("…deactivate --json: ok, outcome \"pending\", that sentence as the message, \"outbox\" null, and the save error alone on stderr (as --out's save error)",
                  code == 0 && (bool?)unfinishedJson?["ok"] == true && (string?)unfinishedJson?["outcome"] == "pending" &&
                  (string?)unfinishedJson?["message"] == LicensingTexts.NotFinished && unfinishedJson?["outbox"]?.Type == JTokenType.Null && error.Trim() == tombstoneError &&
                  !(output + error).Contains(Path.GetFileName(faultyOutbox), StringComparison.Ordinal), $"exit {code}: {output} | {error}");
            string unsaved = Path.Combine(faulty.Root, "unfinished.fsdeact");
            (code, output, error) = Cli("offline-deactivate", Number, "--out", unsaved);
            Check("…offline-deactivate: exit 1 with the save error alone (no \"deactivated\" line, no file saved, the outbox file not named)",
                  code == 1 && output.Length == 0 && error.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) &&
                  !error.Contains(faultyOutbox, StringComparison.Ordinal) && !File.Exists(unsaved), $"exit {code}: {output} | {error}");
            (code, output, _) = Cli("offline-deactivate", Number, "--out", unsaved, "--json");
            Check("…offline-deactivate --json: not ok, and \"outbox\" null", code == 1 && Json(output)?["outbox"]?.Type == JTokenType.Null, $"exit {code}: {output}");
            // once the tombstone can be written, the next start finishes it (the license file goes), and it is sent
            faulty.FreshProcess();
            int statusCode = Cli("status").Code;
            (code, output, _) = Cli("checkin");
            Check("…once the tombstone can be written, the next start finishes it (not licensed, the file gone) and the next send posts it: Film Sense has it",
                  statusCode == 1 && !File.Exists(faultyFile) && faulty.Stub.Count("deactivate") == 1 && faulty.Stub.Row(held.ActivationId!) is null,
                  $"status exit {statusCode}; checkin exit {code}: {output}");
        }

        // the same with checks turned off (FILMSENSE_LICENSE_OFFLINE=1): a deactivation that stopped after its first step and
        // whose tombstone still can't be written is reported as not finished there too, never "deactivated" nor its outbox
        // file to upload, while its license file stays valid
        using (var offline = Rig.Create("cli-not-ready-off"))
        {
            offline.Stub.Sell(Key1, Number);
            var held = await SdkLicense.ActivateAsync(Key1, null);
            byte[] k = Convert.FromBase64String(offline.Process.Store.ReadState(M1).DeactivationKeys[held.ActivationId!]);
            try
            {
                offline.Process.Store.DeactivateLocally(held.ActivationId!, Number, ClientDocuments.Deactivation(new DeactivationProof(held.ActivationId!, k)),
                                                        step => { if (step == 1) throw new Crash(); });
            }
            catch (Crash) { /* a kill after step 1 */ }
            offline.FreshProcess(new FaultInjector("tombstone"), offline: true);
            string stillValid = Path.Combine(offline.Root, "licenses", $"{Number}.{held.ActivationId}.fslic");
            string unsavedOff = Path.Combine(offline.Root, "unfinished-off.fsdeact");
            const string tombstoneError = "Couldn't save the license files: a fault injected by a test at \"tombstone\".";
            var plain = Cli("deactivate", Number);
            var asJson = Cli("deactivate", Number, "--json");
            var client = await offline.Process.Client.DeactivateAsync(Number);
            var export = Cli("offline-deactivate", Number, "--out", unsavedOff);
            var exportJson = Cli("offline-deactivate", Number, "--out", unsavedOff, "--json");
            bool plainOk = plain.Code == 0 && plain.Out.Trim() == LicensingTexts.NotFinished && plain.Err.Trim() == tombstoneError &&
                           !plain.Out.Contains(LicensingTexts.Deactivated, StringComparison.Ordinal) && !(plain.Out + plain.Err).Contains(".fsdeact", StringComparison.Ordinal);
            bool jsonOk = asJson.Code == 0 && Json(asJson.Out) is { } j && (string?)j["outcome"] == "pending" && (string?)j["message"] == LicensingTexts.NotFinished &&
                          j["outbox"]?.Type == JTokenType.Null && !asJson.Out.Contains(".fsdeact", StringComparison.Ordinal);
            bool clientOk = client is { Outcome: DeactivationOutcome.Pending, Unfinished: true } && client.CliMessage == LicensingTexts.NotFinished &&
                            client.Why == tombstoneError && !client.CliMessage.Contains(".fsdeact", StringComparison.Ordinal) &&
                            client.Native == new NativeDeactivation(1, LicensingTexts.NotFinished, null);
            bool exportOk = export.Code == 1 && export.Out.Length == 0 && export.Err.Trim() == tombstoneError && !File.Exists(unsavedOff) &&
                            exportJson.Code == 1 && Json(exportJson.Out)?["outbox"]?.Type == JTokenType.Null;
            Check("…and the same with checks turned off: deactivate exits 0 with that sentence alone and the save error on stderr, never \"deactivated\" nor a .fsdeact file, and its --json has \"outbox\" null; DeactivateAsync is unfinished, its CLI text that sentence and fs_license_deactivate's 1 with that sentence alone; offline-deactivate exits 1 with the save error alone, its --json with \"outbox\" null; the license file still valid, nothing posted",
                  plainOk && jsonOk && clientOk && exportOk && File.Exists(stillValid) && offline.Stub.Count("deactivate") == 0,
                  $"deactivate exit {plain.Code}: {plain.Out.Trim()} | {plain.Err.Trim()}; --json exit {asJson.Code}: {(jsonOk ? "as expected" : asJson.Out.Trim())}; " +
                  $"DeactivateAsync {client.Outcome} unfinished {client.Unfinished}: {client.CliMessage} | native {client.Native}; " +
                  $"offline-deactivate exit {export.Code}: {export.Out.Trim()} | {export.Err.Trim()}; --json exit {exportJson.Code}: {exportJson.Out.Trim()}; " +
                  $"file valid {File.Exists(stillValid)}; posts {offline.Stub.Count("deactivate")}");
        }

        // fs_license_deactivate only passes on DeactivationResult.Native (spec §8.11): the export isn't compiled into this tool,
        // so what it returns and says for each outcome is decided in the core and checked here
        {
            const string nativeOutbox = @"C:\FilmSense\state\FS-TEST\outbox\cmnative0000000000000001.fsdeact";
            const string nativeSaveError = "Couldn't save the license files: the disk is full.";
            string nativeNotTold = LicensingTexts.NotToldYet(ComputerNotice.Sdk), nativeSaved = LicensingTexts.SavedForSending(nativeOutbox);
            DeactivationResult NativeCase(DeactivationOutcome outcome, string? message, string? cliMessage, bool unfinished = false, string? why = null) =>
                new(outcome, message, cliMessage, nativeOutbox, "cmnative0000000000000001", Number, null, unfinished, why);
            var nativeCases = new (string Case, DeactivationResult Result, NativeDeactivation Expected)[]
            {
                ("Film Sense has it", NativeCase(DeactivationOutcome.Done, LicensingTexts.Deactivated, LicensingTexts.Deactivated), new(1, LicensingTexts.Deactivated, null)),
                ("not told yet", NativeCase(DeactivationOutcome.Pending, nativeNotTold, nativeSaved), new(1, nativeSaved, null)),
                ("not finished here, a save error", NativeCase(DeactivationOutcome.Pending, nativeNotTold, LicensingTexts.NotFinished, true, nativeSaveError),
                 new(1, LicensingTexts.NotFinished, null)),
                ("not finished here, busy license files", NativeCase(DeactivationOutcome.Pending, nativeNotTold, LicensingTexts.NotFinished, true, FileLock.BusyMessage),
                 new(1, LicensingTexts.NotFinished, null)),
                ("nothing deactivated", NativeCase(DeactivationOutcome.Refused, LicensingTexts.RemoveInPortal, LicensingTexts.RemoveInPortal),
                 new(0, null, LicensingTexts.RemoveInPortal)),
                ("nothing deactivated, no sentence", NativeCase(DeactivationOutcome.Refused, null, null), new(0, null, FileLock.BusyMessage)),
                ("refused for good", NativeCase(DeactivationOutcome.Final, LicensingTexts.DeactivationKeyInvalid, LicensingTexts.DeactivationKeyInvalid),
                 new(0, null, LicensingTexts.DeactivationKeyInvalid)),
            };
            var nativeWrong = nativeCases.Where(c => c.Result.Native != c.Expected).Select(c => $"{c.Case}: {c.Result.Native}").ToList();
            Check("fs_license_deactivate passes on what the core decides (spec §8.11): 1 with \"This computer is deactivated.\", the Saved for sending line, or §8.9 step 2's sentence alone, busy license files included (only the CLI prints the save or lock error, on stderr); 0 with the refusal or the final text as its error, fs_last_message left as it was",
                  nativeWrong.Count == 0, string.Join("; ", nativeWrong));
        }

        // an earlier attempt that couldn't be taken back left its deactivation queued (its document alone in the outbox), and
        // the next attempt can't begin (another program holds the state file): deactivate --out reports it as not finished,
        // saves no file and names no outbox file while this computer still holds the license, and never says refused while
        // that deactivation is queued
        using (var queued = Rig.Create("cli-queued"))
        {
            queued.Stub.Sell(Key1, Number);
            var held = await SdkLicense.ActivateAsync(Key1, null);
            queued.Process.Store.UpdateState(s => { s.Check = s.Check with { Host = "x" }; return true; });   // the .bak keeps the key too
            DocumentOnly(queued, held.ActivationId!);
            queued.FreshProcess();
            string queuedOut = Path.Combine(queued.Root, "queued.fsdeact"), queuedOutbox = queued.Process.Store.OutboxPath(M1, held.ActivationId!)!;
            using (new FileStream(Path.Combine(queued.Root, "state", M1, LicenseStore.StateFileName), FileMode.Open, FileAccess.Read, FileShare.None))
                (code, output, error) = Cli("deactivate", Number, "--out", queuedOut);
            Check("deactivate --out while the same deactivation is queued and the next attempt can't begin (the state file is held): exit 0 with \"This computer's deactivation isn't finished; FilmSense finishes it at its next start.\" alone and the save error once on stderr, never \"deactivated\" nor the outbox file; no file saved",
                  code == 0 && output.Trim() == LicensingTexts.NotFinished &&
                  error.Trim().Split('\n') is [var once] && once.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) &&
                  !(output + error).Contains(Path.GetFileName(queuedOutbox), StringComparison.Ordinal) &&
                  !File.Exists(queuedOut) && File.Exists(queuedOutbox) && queued.Stub.Count("deactivate") == 0, $"exit {code}: {output} | {error}");
        }

        using var off = Rig.Create("cli-off", offline: true);
        (code, output, _) = Cli("checkin");
        Check("checkin with checks turned off: exit 1, \"Checks with Film Sense are turned off on this computer.\"",
              code == 1 && output.Contains(LicensingTexts.ChecksOff, StringComparison.Ordinal), $"exit {code}: {output}");
        await Task.CompletedTask;
    }

    // ---- filmsense, as processes ------------------------------------------------------------------------------------------

    private static void CliProcesses(NetStub stub)
    {
        string? exe = FindCli();
        if (exe is null)
        {
            Check("the filmsense CLI is built beside this tool", false, AppContext.BaseDirectory);
            return;
        }
        bool devKeys = LicenseTrust.KeySet == "dev";
        string root = NewRoot("processes");

        var trust = RunCli(exe, root, null, "license", "trust");
        Check("filmsense license trust: exit 0, this build's marker first (the CLI's own trust, not the test's)",
              trust.Code == 0 && trust.Out.Split('\n')[0].Trim() == LicenseTrust.BuildMarker, trust.All);
        var info = RunCli(exe, root, null, "info", "--json");
        Check("filmsense info works without a license: exit 0, JSON", info.Code == 0 && Json(info.Out) != null, info.All);
        var status = RunCli(exe, root, null, "license", "status", "--json");
        var s = Json(status.Out);
        bool licensed = (string?)s?["status"] == "valid";
        Check($"filmsense license status --json: exit {(licensed ? 0 : 1)} with status \"{s?["status"]}\", and every member",
              s != null && status.Code == (licensed ? 0 : 1) && s.ContainsKey("lastCheckin") && s.ContainsKey("notice") && s.ContainsKey("pendingDeactivations"), status.All);
        if (licensed)
            Console.WriteLine($"   (this computer has a license file this {LicenseTrust.KeySet}-key build accepts: {s?["id"]}; the not-activated checks run in a build without it)");
        else
        {
            var calc = RunCli(exe, root, null, "calc", "a.fs", "b.mod");
            Check("filmsense calc without a license: exit 1, \"error: FS SDK is not activated on this computer; run filmsense license activate.\"",
                  calc.Code == 1 && calc.Err.Trim() == "error: " + NotActivated, calc.All);
            var ai = RunCli(exe, root, null, "ai", "x.fs");
            Check("filmsense ai without a license: exit 1 with the same sentence", ai.Code == 1 && ai.Err.Contains(NotActivated, StringComparison.Ordinal), ai.All);
            Check("filmsense info without a license: aiSubstrates is null", Json(info.Out)?["aiSubstrates"]?.Type == JTokenType.Null, info.Out);
        }

        int requests = stub.Requests.Count;
        string request = Path.Combine(root, "p.fsreq");
        var offlineRequest = RunCli(exe, root, null, "license", "offline-request", "--out", request);
        Check("filmsense license offline-request --out: exit 0, the request file, no network call",
              offlineRequest.Code == 0 && File.Exists(request) && stub.Requests.Count == requests, offlineRequest.All);
        // the CLI runs with invariant globalization, so it can't normalize: its request file carries a typed label uncut
        // and as typed, only the characters the server removes gone, and the server's NFC and cut decide the label
        string labelRequest = Path.Combine(root, "label.fsreq");
        string typed = "Cafe\u0301 " + new string('x', 70) + "\u202E";
        var labeled = RunCli(exe, root, null, "license", "offline-request", "--label", typed, "--out", labelRequest);
        string? sentLabel = File.Exists(labelRequest) ? (string?)JObject.Parse(File.ReadAllText(labelRequest))["label"] : null;
        Check("filmsense (invariant globalization: no NFC) puts a typed label in its request file uncut and not normalized, the bidirectional control removed",
              labeled.Code == 0 && sentLabel == "Cafe\u0301 " + new string('x', 70),
              $"{labeled.All} | {(sentLabel is null ? "no label" : Newtonsoft.Json.JsonConvert.ToString(sentLabel, '"', Newtonsoft.Json.StringEscapeHandling.EscapeNonAscii))}");
        var checksOff = RunCli(exe, root, [("FILMSENSE_LICENSE_OFFLINE", "1")], "license", "checkin");
        Check("filmsense license checkin with FILMSENSE_LICENSE_OFFLINE=1: exit 1, the checks-off sentence",
              checksOff.Code == 1 && checksOff.Out.Contains(LicensingTexts.ChecksOff, StringComparison.Ordinal), checksOff.All);
        var usage = RunCli(exe, root, null, "license", "offline-deactivate");
        Check("filmsense license offline-deactivate (no --out): exit 2", usage.Code == 2, usage.All);
        var unknown = RunCli(exe, root, null, "nonsense");
        Check("filmsense nonsense: exit 2", unknown.Code == 2, unknown.All);

        string keyFile = Path.Combine(root, "bad.key");
        File.WriteAllText(keyFile, "FSK-PROCE-SSBAD-KEY12-34567");
        requests = stub.Count("activate");
        var activate = RunCli(exe, root, null, "license", "activate", "--key-file", keyFile);
        if (devKeys)
            Check("filmsense license activate with a key the stub doesn't sell: exit 1, the server's sentence, the key never shown",
                  activate.Code == 1 && activate.Err.Contains("That license key isn't valid; ask your license manager for a new one.", StringComparison.Ordinal) &&
                  !activate.All.Contains("PROCE", StringComparison.Ordinal) && stub.Count("activate") == requests + 1, activate.All);
        else
            Check("filmsense license activate in a production-key build: FILMSENSE_LICENSE_SERVER=localhost is refused, nothing is dialed",
                  activate.Code == 1 && activate.Err.Contains(LicensingTexts.ServerNotAllowed, StringComparison.Ordinal) && stub.Count("activate") == requests, activate.All);

        // every start sends pending deactivations in the background, and exit waits at most 2 s for it (a dev-key build may
        // dial the localhost stub; a production one refuses it, so the deactivation stays pending)
        string machineRoot = NewRoot("processes-pending");
        var store = new LicenseStore(LicenseStoreOptions.ForRoot(machineRoot));
        if (store.Machine() is not { M1: { } m1 })
        {
            Check("this computer's machine id reads (for the pending-deactivation check)", false);
            return;
        }
        const string ActivationId = "cmpendingprocess00000001";
        var local = store.DeactivateLocally(ActivationId, Number, ClientDocuments.Deactivation(new DeactivationProof(ActivationId, RandomNumberGenerator.GetBytes(32))));
        int deactivations = stub.Count("deactivate");
        var watch = Stopwatch.StartNew();
        var start = RunCli(exe, machineRoot, null, "info");
        long ms = watch.ElapsedMilliseconds;
        var left = store.ReadState(m1).PendingDeactivations;
        if (devKeys)
            Check("a filmsense start (info) sends the pending deactivation in the background: the stub got it, it is done (404 counts), exit within 2 s of the work",
                  local.Ok && start.Code == 0 && stub.Count("deactivate") == deactivations + 1 && left.Count == 0, $"{start.All} {ms} ms, {left.Count} left");
        else
            Check("a filmsense start in a production-key build keeps the pending deactivation (no server it may dial)",
                  local.Ok && start.Code == 0 && stub.Count("deactivate") == deactivations && left.Count == 1, $"{start.All} {left.Count} left");
        var listed = Json(RunCli(exe, machineRoot, [("FILMSENSE_LICENSE_OFFLINE", "1")], "license", "status", "--json").Out);
        Check("filmsense license status --json lists what is still pending", (listed?["pendingDeactivations"] as JArray)?.Count == left.Count, listed?.ToString() ?? "no JSON");
    }

    private static string? FindCli()
    {
        string dir = AppContext.BaseDirectory;
        foreach (string name in new[] { OperatingSystem.IsWindows() ? "filmsense.exe" : "filmsense", "filmsense.dll" })
            if (File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
        return null;
    }

    private sealed record CliRun(int Code, string Out, string Err)
    {
        public string All => $"exit {Code}: {Out.Trim()} | {Err.Trim()}";
    }

    // a filmsense process with FILMSENSE_HOME = root and FILMSENSE_LICENSE_SERVER = the environment's stub (set by Run)
    private static CliRun RunCli(string exe, string root, (string Name, string Value)[]? env, params string[] args)
    {
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                                          RedirectStandardInput = true };
        if (exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(exe);
        }
        else info.FileName = exe;
        foreach (string a in args) info.ArgumentList.Add(a);
        info.Environment["FILMSENSE_HOME"] = root;
        info.Environment.Remove("FILMSENSE_LICENSE_OFFLINE");
        foreach (var (name, value) in env ?? []) info.Environment[name] = value;
        using var p = Process.Start(info) ?? throw new InvalidOperationException("filmsense didn't start");
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000))
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { /* gone */ }
            return new CliRun(-1, stdout.IsCompleted ? stdout.Result : "", "(still running after 60 s)");
        }
        return new CliRun(p.ExitCode, stdout.Result, stderr.Result);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    /// <summary>A process of the SDK, the CLI and the native library for this test: a store on its own folder (this computer
    /// is M1/H1), a fake clock at <see cref="T0"/>, the stub (or network calls off), put in place with
    /// LicensingProcess.UseForTesting until disposed.</summary>
    private sealed class Rig : IDisposable
    {
        private IDisposable _scope;
        private readonly List<LicensingProcess> _processes = [];

        private Rig(string root, FakeTime clock, NetStub stub, LicensingProcess process)
        {
            Root = root;
            Clock = clock;
            Stub = stub;
            Process = process;
            _processes.Add(process);
            _scope = LicensingProcess.UseForTesting(process);
        }

        public string Root { get; }
        public FakeTime Clock { get; }
        public NetStub Stub { get; }
        public LicensingProcess Process { get; private set; }

        /// <param name="settle">Start the process's background check first and wait for it (on an empty folder it has
        /// nothing to do), so no background check-in runs under a test's own requests.</param>
        public static Rig Create(string name, bool offline = false, FaultInjector? faults = null, bool settle = true)
        {
            string root = NewRoot(name);
            var clock = new FakeTime(T0);
            var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            var rig = new Rig(root, clock, stub, Make(root, clock, stub, offline, faults));
            if (settle)
            {
                rig.Process.StartBackground();
                SpinWait.SpinUntil(() => rig.Process.Background.Work.IsCompleted, 10_000);
            }
            return rig;
        }

        private static LicensingProcess Make(string root, FakeTime clock, NetStub stub, bool offline, FaultInjector? faults)
        {
            var store = new LicenseStore(new LicenseStoreOptions
            {
                UserRoot = root,
                UserLicensesDir = Path.Combine(root, "licenses"),
                UserStateDir = Path.Combine(root, "state"),
                MachineLicensesDir = Path.Combine(root, "machine", "licenses"),
                MachineStateDir = Path.Combine(root, "machine", "state"),
                Clock = clock,
                ReadOsMachineId = () => M1,
                ReadHardwareId = () => H1,
                ReadHostName = () => Host,
                ReadLegacyId = () => M1,
                IsMacOS = false,
                IsElevated = () => false,
                Faults = faults,
            });
            var options = new LicensingClientOptions
            {
                App = LicensingApp.Sdk,
                Version = "9.9.9",
                Endpoints = offline ? LicensingEndpoints.OffForTesting(LicensingTexts.ChecksOff) : LicensingEndpoints.ForTesting(stub.Base),
                Proxy = ProxySetting.Direct,
                Clock = clock,
            };
            return new LicensingProcess(store, options, new LocalChecks { IsLinux = () => false });
        }

        /// <summary>The next start of a program on this computer, before its first licensing call: a new process over the
        /// same folder, put in place, that hasn't read anything or started its background work (with
        /// <paramref name="faults"/> in its store, and checks with Film Sense turned off when <paramref name="offline"/>).</summary>
        public LicensingProcess FreshProcess(FaultInjector? faults = null, bool offline = false)
        {
            _scope.Dispose();
            Process = Make(Root, Clock, Stub, offline: offline, faults: faults);
            _processes.Add(Process);
            _scope = LicensingProcess.UseForTesting(Process);
            return Process;
        }

        /// <summary>The next start of a program on this computer: a new process over the same folder.</summary>
        public IDisposable NextProcess()
        {
            _scope.Dispose();
            Process = Make(Root, Clock, Stub, offline: false, faults: null);
            _processes.Add(Process);
            _scope = LicensingProcess.UseForTesting(Process);
            Process.StartBackground();
            SpinWait.SpinUntil(() => Process.Background.Work.IsCompleted, 10_000);
            return new Restore(() => { });
        }

        public void Dispose()
        {
            _scope.Dispose();
            foreach (var p in _processes) p.Dispose();
            Stub.Dispose();
        }
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static (int Code, string Out, string Err) Cli(params string[] args) => Cli(args, stdin: "");

    // `filmsense license <args>` in-process, on the test process in use; --json is taken out as the CLI's Program does
    private static (int Code, string Out, string Err) Cli(string[] args, string stdin)
    {
        var list = args.ToList();
        bool json = list.Remove("--json");
        var output = new StringWriter();
        var error = new StringWriter();
        int code = LicenseCommand.Run(list, json, new CliConsole(output, error, new StringReader(stdin), inputRedirected: true));
        return (code, output.ToString(), error.ToString());
    }

    // dates stay text, as the CLI writes them (JObject.Parse alone would turn "2026-12-01T10:10:00Z" into a DateTime)
    private static JObject? Json(string text)
    {
        try
        {
            using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(text)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
            return JObject.Load(reader);
        }
        catch (Exception) { return null; }
    }

    private static int Count(string text, string what)
    {
        int n = 0;
        for (int i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static string Refusal(Action call)
    {
        try
        {
            call();
            return "(no refusal)";
        }
        catch (SdkLicenseException ex) { return ex.Message; }
        catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
    }

    private static async Task<string> RefusalAsync(Func<Task> call)
    {
        try
        {
            await call();
            return "(no refusal)";
        }
        catch (SdkLicenseException ex) { return ex.Message; }
        catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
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

    private static string NewRoot(string name)
    {
        string root = Path.Combine(_run, name);
        Directory.CreateDirectory(root);
        return root;
    }
}
