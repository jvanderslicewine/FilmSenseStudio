using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense selftest-net [--root &lt;dir&gt;]</c> (licensing spec §10 step 11): the licensing client, the check-in
/// scheduler and the request files, run on the product's code against an in-process stub server (a localhost HttpListener
/// on a free port, <see cref="NetStub"/>) that signs with a throwaway key trusted via LicenseTrust.UseForTesting. Nothing
/// reaches licensing.filmsense.com or licensing.film-sense.com: the tests give the client the stub's address, any request
/// to a compiled host throws (LicensingClient.BlockCompiledHostsForTesting), and FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER
/// point at the run folder and the stub for this process and the child processes it starts. Time is a fake clock the
/// tests move (with its timers, so the 60 s look and the request timeouts run on it), except in the real-time checks.
/// The folder is deleted when every check passes and kept otherwise. Exit code 1 on any failure.
/// <para><c>--child guard|deactivate …</c> is the selftest's own child process (five SDK processes starting together; a
/// second process that deactivates; a deactivation that crashes after each step).</para>
/// </summary>
internal static class SelfTestNet
{
    private const string Number = "FSL-20261201-K7Q4MX", Number2 = "FSL-20261201-W2HT9P", Number3 = "FSL-20261201-Q3Z8RD";
    private const string Key1 = "FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD", Key2 = "FSK-W2HT9-PQ4MZ-7XK3R-CV8DA";
    private const string Host = "NETTEST-PC", Version = "9.8.7";
    private const string H1 = "FS-0123456789ABCDEF0123", OtherH1 = "FS-FFEEDDCCBBAA99887766", NewH1 = "FS-1111222233334444AAAA";
    private static readonly string M1 = MachineIdentity.FromRaw("NETTEST-PC-1"), OtherM1 = MachineIdentity.FromRaw("NETTEST-PC-2"),
                                   NewM1 = MachineIdentity.FromRaw("NETTEST-PC-3");
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1), Minute = TimeSpan.FromMinutes(1), Hour = TimeSpan.FromHours(1), Day = TimeSpan.FromDays(1);
    private static readonly string[] Stops = [CheckInStatus.Suspended, CheckInStatus.Expired, CheckInStatus.Removed, CheckInStatus.Revoked];

    private static readonly ECDsa Prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);    // signs as t-prod, trusted
    private static readonly ECDsa Rogue = ECDsa.Create(ECCurve.NamedCurves.nistP256);   // trusted by nobody
    private static readonly ECDsa Dev = ECDsa.Create(ECCurve.NamedCurves.nistP256);     // kid-less License-1, as dev-1 would
    private static string ProdSpki => Convert.ToBase64String(Prod.ExportSubjectPublicKeyInfo());

    private static int _pass, _fail;
    private static string _run = "";
    private static readonly object Out = new();

    /// <summary>A computer as the store sees it.</summary>
    private sealed record Computer(string M1, string? H1, string Host);
    private static readonly Computer ThisPc = new(M1, H1, Host);

    // ---- entry points ---------------------------------------------------------------------------------------------------

    public static int Run(string? root)
    {
        string full = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), "fslic-selftest-net"));
        string real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".filmsense"));
        if (IsInside(full, real))
        {
            Console.Error.WriteLine($"selftest-net: {full} is inside the real license store ({real}); give it a temporary folder.");
            return 2;
        }
        _run = Path.Combine(full, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}");
        Directory.CreateDirectory(_run);
        Environment.SetEnvironmentVariable("FILMSENSE_HOME", _run);
        foreach (string name in new[] { "FILMSENSE_LICENSE", "FILMSENSE_LICENSE_OFFLINE", "FILMSENSE_LICENSE_PROXY", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
                                        "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            Environment.SetEnvironmentVariable(name, null);
        LicensingClient.BlockCompiledHostsForTesting = true;
        var watch = Stopwatch.StartNew();

        using (LicenseTrust.UseForTesting(TrustKeys()))
        using (var envStub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow))
        {
            // every client this process or its children make from the environment can reach only the stub
            Environment.SetEnvironmentVariable("FILMSENSE_LICENSE_SERVER", envStub.Base.AbsoluteUri);
            Console.WriteLine($"selftest-net: {LicenseTrust.BuildMarker}, folder {_run}, stub {envStub.Base}, throwaway keys only");

            // the two real-time checks (a 15 s server, a 10 s timeout) run meanwhile, and report at the end
            var longRunning = Task.Run(LongRunningAsync);

            Group("endpoints and settings", () => Endpoints(envStub));
            Group("this build's own environment", () => OwnEnvironmentAsync(envStub));
            Group("activate and install", ActivationAsync);
            Group("notices (§3.6a) through the network", NoticesAsync);
            Group("answers apply in serverTime order", OrderAsync);
            Group("a server clock that is far off", WrongServerClockAsync);
            Group("renewals", RenewalsAsync);
            Group("what a check-in sends", WhatIsSentAsync);
            Group("hosts: main and backup", HostsAsync);
            Group("failure texts", FailureTextsAsync);
            Group("clock texts", ClockTextsAsync);
            Group("redirects, timeouts, Check in now", TimeoutsAsync);
            Group("FILMSENSE_LICENSE_OFFLINE=1", OfflineAsync);
            Group("FS Studio's schedule", StudioScheduleAsync);
            Group("60 simulated days of a failing server", SixtyDaysAsync);
            Group("background checks (SDK, CLI, native)", BackgroundAsync);
            Group("five processes against a server that never answers", FiveProcessesAsync);
            Group("deactivation", DeactivationAsync);
            Group("deactivation crashes after each step", CrashAfterAsync);
            Group("the outbox keeps the loop alive", OutboxLoopAsync);
            Group("activation retries (R22)", ActivationRetriesAsync);
            Group("retire (R10)", RetireAsync);
            Group("shared homes", SharedHomesAsync);
            Group("request files (R26)", RequestFilesAsync);
            Group("local refusals", LocalRefusalsAsync);

            Console.WriteLine("-- real time: a server that waits 15 s, a 10 s timeout");
            foreach (var (name, ok, detail) in longRunning.GetAwaiter().GetResult()) Check(name, ok, detail);
        }
        LicensingClient.BlockCompiledHostsForTesting = false;

        Console.WriteLine($"selftest-net: {_pass} passed, {_fail} failed ({watch.Elapsed.TotalSeconds:0.0} s)");
        if (_fail == 0)
        {
            try { Directory.Delete(_run, recursive: true); }
            catch (Exception ex) { Console.WriteLine($"selftest-net: couldn't delete {_run}: {ex.Message}"); }
        }
        else Console.WriteLine($"selftest-net: kept {_run} for inspection");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>The selftest's child processes: <c>--child guard</c> (an SDK process whose first licensing call starts the
    /// background check, then exits) and <c>--child deactivate</c> (a process that deactivates, optionally crashing after a
    /// step). Both take --root, --server and --trust (the stub's public key).</summary>
    public static int Child(List<string> a)
    {
        string? Opt(string n) { int i = a.IndexOf(n); return i < 0 || i + 1 >= a.Count ? null : a[i + 1]; }
        string mode = Opt("--child") ?? "", root = Opt("--root") ?? throw new ArgumentException("--root?"), server = Opt("--server") ?? throw new ArgumentException("--server?");
        LicensingClient.BlockCompiledHostsForTesting = true;
        using var trust = LicenseTrust.UseForTesting([TrustedKey.Production("t-prod", Opt("--trust") ?? throw new ArgumentException("--trust?"))]);
        var store = Store(root, TimeProvider.System);
        using var client = Client(store, TimeProvider.System, [new Uri(server)]);
        switch (mode)
        {
            case "guard":
            {
                var background = new BackgroundChecks(client);
                var watch = Stopwatch.StartNew();
                bool started = background.EnsureStarted(hookProcessExit: false);
                long enterMs = watch.ElapsedMilliseconds;
                Thread.Sleep(1500);   // the program's own work; meanwhile the check reaches the server (or finds another in flight)
                var exit = Stopwatch.StartNew();
                bool finished = background.WaitForExit();
                Console.WriteLine("RESULT " + new JObject { ["started"] = started, ["enterMs"] = enterMs, ["exitMs"] = exit.ElapsedMilliseconds, ["finished"] = finished }.ToString(Formatting.None));
                return 0;
            }
            case "deactivate":
            {
                int crashAfter = int.Parse(Opt("--crash-after") ?? "-1", CultureInfo.InvariantCulture);
                if (crashAfter == 0) Process.GetCurrentProcess().Kill();
                var watch = Stopwatch.StartNew();
                var result = client.DeactivateAsync(Opt("--number"), default, step =>
                {
                    if (step == crashAfter) Process.GetCurrentProcess().Kill();
                }).GetAwaiter().GetResult();
                Console.WriteLine("RESULT " + new JObject { ["outcome"] = result.Outcome.ToString(), ["ms"] = watch.ElapsedMilliseconds, ["message"] = result.Message }.ToString(Formatting.None));
                return 0;
            }
            default:
                Console.Error.WriteLine("selftest-net --child guard|deactivate --root <dir> --server <url> --trust <key>");
                return 2;
        }
    }

    private static TrustedKey[] TrustKeys() =>
    [
        TrustedKey.Production("t-prod", ProdSpki),
        new TrustedKey("t-dev", Convert.ToBase64String(Dev.ExportSubjectPublicKeyInfo()), [LicenseFormats.License1], [LicenseFormats.License1]),
    ];

    // ---- endpoints, settings, the request ------------------------------------------------------------------------------

    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static void Endpoints(NetStub stub)
    {
        const string Main = LicensingEndpoints.MainUrl, Backup = LicensingEndpoints.BackupUrl;
        var unset = LicensingEndpoints.Resolve(Env(), devKeys: false);
        Check("release: unset gives the main host, then the backup (https://licensing.filmsense.com/…, https://licensing.film-sense.com/…)",
              !unset.Off && unset.Hosts.Select(h => h.AbsoluteUri).SequenceEqual([Main, Backup]));
        var backup = LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_SERVER", Backup)), devKeys: false);
        var bare = LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_SERVER", "https://LICENSING.filmsense.com")), devKeys: false);
        Check("release: FILMSENSE_LICENSE_SERVER naming one compiled host pins that host alone (a bare host gets the licensing path)",
              backup.Hosts.Count == 1 && backup.Hosts[0].AbsoluteUri == Backup && bare.Hosts.Count == 1 && bare.Hosts[0].AbsoluteUri == Main);
        foreach (string bad in new[] { stub.Base.AbsoluteUri, "http://licensing.filmsense.com/api/licensing/", "https://licensing.filmsense.com:8443/api/licensing/",
                                       "https://licensing.filmsense.com.example/api/licensing/", "https://evil.example/api/licensing/", "not a url" })
        {
            var r = LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_SERVER", bad)), devKeys: false);
            Check($"release: FILMSENSE_LICENSE_SERVER={bad} is refused and nothing is dialed instead", r is { Off: true, Hosts.Count: 0, OffReason: LicensingTexts.ServerNotAllowed });
        }
        var dev = LicensingEndpoints.Resolve(Env(), devKeys: true);
        Check("dev: unset gives http://localhost:3000/api/licensing/ alone", dev.Hosts.Count == 1 && dev.Hosts[0].AbsoluteUri == LicensingEndpoints.DevUrl);
        foreach (var (value, expect) in new[]
                 {
                     ("http://127.0.0.1:5123", "http://127.0.0.1:5123/api/licensing/"), ("http://localhost:4100/api/licensing/", "http://localhost:4100/api/licensing/"),
                     ("http://localhost:4100/custom", "http://localhost:4100/custom/"), (Main, Main),
                 })
        {
            var r = LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_SERVER", value)), devKeys: true);
            Check($"dev: FILMSENSE_LICENSE_SERVER={value} is used alone", !r.Off && r.Hosts.Count == 1 && r.Hosts[0].AbsoluteUri == expect, string.Join(", ", r.Hosts));
        }
        foreach (string bad in new[] { "http://evil.example/api/licensing/", "http://localhost.evil.example/", "https://localhost:4100/", "ftp://localhost/" })
            Check($"dev: FILMSENSE_LICENSE_SERVER={bad} is refused", LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_SERVER", bad)), devKeys: true).Off);
        var off = LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_OFFLINE", "1"), ("FILMSENSE_LICENSE_SERVER", stub.Base.AbsoluteUri)), devKeys: true);
        Check("FILMSENSE_LICENSE_OFFLINE=1 turns every network call off, whatever FILMSENSE_LICENSE_SERVER says",
              off is { Off: true, Hosts.Count: 0, OffReason: LicensingTexts.ChecksOff } && off.OffReason == "Checks with Film Sense are turned off on this computer.");
        Check("FILMSENSE_LICENSE_OFFLINE=0 doesn't", !LicensingEndpoints.Resolve(Env(("FILMSENSE_LICENSE_OFFLINE", "0")), devKeys: true).Off);

        var through = ProxySetting.FromVariable("http://proxy.example:8080", out string? p1);
        var system = ProxySetting.FromVariable(null, out string? p2);
        var junk = ProxySetting.FromVariable("proxy without a scheme", out string? p3);
        Check("FILMSENSE_LICENSE_PROXY: a URL overrides the system proxy; unset uses the system proxy (HTTPS_PROXY, NO_PROXY); anything else is ignored with a note",
              through.Mode == ProxySetting.Kind.Override && through.Address?.Port == 8080 && p1 == null && system.Mode == ProxySetting.Kind.System && p2 == null &&
              junk.Mode == ProxySetting.Kind.System && p3 != null);
        var fromEnv = LicensingClientOptions.FromEnvironment(LicensingApp.Studio, "4.1.0", Env(("FILMSENSE_LICENSE_PROXY", "http://127.0.0.1:3128")));
        Check("the product's options read FILMSENSE_LICENSE_PROXY and use the system clock", fromEnv.Proxy.Mode == ProxySetting.Kind.Override && fromEnv.Clock == TimeProvider.System);
        using (var studio = new LicensingClient(Store(NewRoot("ua"), TimeProvider.System), new LicensingClientOptions
               { App = LicensingApp.Studio, Version = "4.1.0", Endpoints = LicensingEndpoints.ForTesting(stub.Base), Proxy = ProxySetting.Direct }))
            Check($"User-Agent: FilmSense-Licensing/1 (studio 4.1.0; {ClientDocuments.ThisOs}) for FS Studio",
                  studio.UserAgent == $"FilmSense-Licensing/1 (studio 4.1.0; {ClientDocuments.ThisOs})", studio.UserAgent);
        Check("the timeouts are compiled: 30 s interactive, 10 s background; process exit waits at most 2 s",
              LicensingClient.InteractiveTimeout == TimeSpan.FromSeconds(30) && LicensingClient.BackgroundTimeout == TimeSpan.FromSeconds(10) &&
              CheckInTiming.ExitGrace == TimeSpan.FromSeconds(2));
    }

    // a client made from this process's own environment (FILMSENSE_LICENSE_SERVER = the stub): a dev-key build honors it,
    // a release build refuses it and dials nothing
    private static async Task OwnEnvironmentAsync(NetStub envStub)
    {
        using var rig = await Rig.CreateAsync("own-environment", Key1);
        envStub.Behavior = _ => StubAction.Error(503, "NOT_CONFIGURED", "Licensing isn't available right now; try again later.");
        envStub.Clear();
        using var fromEnv = new LicensingClient(rig.Store, LicensingClientOptions.FromEnvironment(LicensingApp.Sdk, Version));
        var outcome = await fromEnv.CheckInAsync(interactive: true);
        bool dev = LicenseTrust.KeySet == "dev";
        if (dev)
            Check("this dev-key build honors FILMSENSE_LICENSE_SERVER=<the stub>: the check reaches it", envStub.Count("checkin") == 1 && outcome.Failure?.Kind == FailureKind.Busy);
        else
            Check("this release build refuses FILMSENSE_LICENSE_SERVER=<the stub> and dials nothing", envStub.Requests.IsEmpty && outcome.Run == CheckInRun.Off &&
                  outcome.Message == LicensingTexts.ServerNotAllowed, outcome.Message ?? "");
        envStub.Behavior = null;
    }

    // ---- activation ----------------------------------------------------------------------------------------------------

    private static async Task ActivationAsync()
    {
        string root = NewRoot("activate");
        var clock = new FakeTime(T0);
        using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
        stub.Sell(Key1, Number);
        var store = Store(root, clock);
        using var client = Client(store, clock, [stub.Base]);
        var r = await client.ActivateAsync(" " + Key1 + " ", "Lab PC 7");
        var state = State(root);
        var terms = r.Path != null && File.Exists(r.Path) ? LicenseTerms.Read(File.ReadAllText(r.Path)) : null;
        string? dk = r.ActivationId != null && state.DeactivationKeys.TryGetValue(r.ActivationId, out var k) ? k : null;
        Check("activate and install: a 200 installs {id}.{activationId}.fslic with its deactivation key (whose SHA-256 is the file's dkh) and label, and clears pendingActivation",
              r is { Ok: true, Reused: false } && terms?.ActivationId == r.ActivationId && Path.GetFileName(r.Path) == $"{Number}.{r.ActivationId}.fslic" &&
              dk != null && Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(dk))) == Convert.ToBase64String(terms!.DeactivationKeyHash!) &&
              state.Activations[r.ActivationId!].Label == "Lab PC 7" && state.PendingActivation == null && new Entitlements(store).Licensed, r.Message ?? "");
        var request = stub.Of("activate").Single();
        var sent = request.Json!;
        Check("the request is a FilmSense-Activate-1: the key as typed (trimmed), this computer's m1 and h1, the os, the trusted kids, \"retire\": null",
              (string?)sent["fmt"] == LicenseFormats.Activate1 && (string?)sent["licenseKey"] == Key1 && (string?)sent["machine"]?["m1"] == M1 &&
              (string?)sent["machine"]?["h1"] == H1 && (string?)sent["os"] == ClientDocuments.ThisOs && (string?)sent["label"] == "Lab PC 7" &&
              sent["kids"] is JArray kids && kids.Select(x => (string?)x).SequenceEqual(LicenseTrust.Kids) && sent.ContainsKey("retire") && sent["retire"]!.Type == JTokenType.Null,
              request.Body);
        Check($"User-Agent: FilmSense-Licensing/1 (sdk {Version}; {ClientDocuments.ThisOs}); the body is application/json, UTF-8 without a BOM",
              request.UserAgent == $"FilmSense-Licensing/1 (sdk {Version}; {ClientDocuments.ThisOs})" && request.ContentType == "application/json" &&
              !request.Bom && request.Json != null, $"{request.UserAgent} | {request.ContentType}");

        var store2 = Store(NewRoot("activate-second-user"), clock);
        using var client2 = Client(store2, clock, [stub.Base]);
        var r2 = await client2.ActivateAsync(Key1, null);
        Check("another user of this computer gets the same activation with reused: true, and records it as shared",
              r2 is { Ok: true, Reused: true } && r2.ActivationId == r.ActivationId && store2.ReadState(M1).Activations[r2.ActivationId!].Shared);

        foreach (var (status, code, message) in new[]
                 {
                     (401, "LICENSE_KEY_INVALID", "That license key isn't valid; ask your license manager for a new one."),
                     (409, "SEATS_EXHAUSTED", "All computers on this license are in use; remove one in the customer portal, then try again."),
                     (409, "TRANSFER_LIMIT", "This license has no computer moves left this year; contact Film Sense."),
                     (403, "LICENSE_SUSPENDED", "This license is turned off."),
                     (403, "LICENSE_REVOKED", "This license has been revoked."),
                     (403, "LICENSE_EXPIRED", "This license ended on Dec 15, 2026."),
                     (403, "ACCOUNT_INACTIVE", "This license's account is not active; contact Film Sense."),
                     (429, "RATE_LIMITED", "Too many attempts; try again in 12 minutes."),
                 })
        {
            string froot = NewRoot("activate-" + code.ToLowerInvariant());
            var fstore = Store(froot, clock);
            using var fclient = Client(fstore, clock, [stub.Base]);
            stub.Behavior = q => q.Route == "activate" ? StubAction.Error(status, code, message) : null;
            var f = await fclient.ActivateAsync(Key1, null);
            Check($"{status} {code}: the server's message as it comes, no request-file offer, and pendingActivation dropped (a final answer)",
                  f is { Ok: false, Failure: ActivationFailure.Server, OffersRequestFile: false } && f.Message == message && f.Code == code &&
                  fstore.ReadState(M1).PendingActivation == null, f.Message ?? "");
        }
        foreach (var (what, action, expect) in new (string, StubAction, string)[]
                 {
                     ("a 429 without a message", new StubAction { Status = 429, Body = "{}" }, LicensingTexts.Busy),
                     ("a 503", StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later."), LicensingTexts.Busy),
                     ("an HTML page", StubAction.Html(200), LicensingTexts.Blocked(HostName(stub.Base))),
                 })
        {
            string froot = NewRoot("activate-network-" + _pass);
            var fstore = Store(froot, clock);
            using var fclient = Client(fstore, clock, [stub.Base]);
            stub.Behavior = q => q.Route == "activate" ? action : null;
            var f = await fclient.ActivateAsync(Key1, null);
            Check($"{what}: \"{expect}\", the no-internet steps offered, and pendingActivation kept for the retry",
                  f is { Ok: false, Failure: ActivationFailure.Network, OffersRequestFile: true } && f.Message == expect && fstore.ReadState(M1).PendingActivation != null, f.Message ?? "");
        }
        foreach (var (what, action, expect) in new (string, StubAction, string)[]
                 {
                     ("a JSON 409 with a code this version doesn't know (a newer server), and a message", StubAction.Error(409, "NEW_CODE", "This computer needs a newer FS Studio; update it, then try again."),
                      "This computer needs a newer FS Studio; update it, then try again."),
                     ("a JSON 400 with neither code nor message", new StubAction { Status = 400, Body = "{\"success\":false}" }, LicensingCodes.Messages["SERVER_ERROR"]),
                 })
        {
            string froot = NewRoot("activate-unknown-" + _pass);
            var fstore = Store(froot, clock);
            using var fclient = Client(fstore, clock, [stub.Base]);
            stub.Behavior = q => q.Route == "activate" ? action : null;
            var f = await fclient.ActivateAsync(Key1, null);
            Check($"{what}: the license server answered, so its message (or the generic one), never the network-blocked text; no request-file offer; pendingActivation kept",
                  f is { Ok: false, Failure: ActivationFailure.Server, OffersRequestFile: false, Code: null } && f.Message == expect && fstore.ReadState(M1).PendingActivation != null,
                  $"{f.Failure}, offers file {f.OffersRequestFile}: {f.Message}");
        }

        // a timeout, on the fake clock: 30 s for an activation
        string troot = NewRoot("activate-timeout");
        var tstore = Store(troot, clock);
        using var tclient = Client(tstore, clock, [stub.Base]);
        stub.Clear();
        stub.Behavior = q => q.Route == "activate" ? new StubAction { Hold = true } : null;
        var pending = tclient.ActivateAsync(Key1, null);
        await Until(() => stub.Count("activate") == 1);
        clock.Advance(TimeSpan.FromSeconds(29));
        bool waiting = !await Done(pending, 150);
        clock.Advance(Second);
        var timedOut = await Done(pending, 5000) ? await pending : null;
        Check("an activation that gets no answer within 30 s: \"The license server didn't answer; activating again won't use another computer.\"",
              waiting && timedOut is { Ok: false, Failure: ActivationFailure.NoAnswer } && timedOut.Message == LicensingTexts.NoAnswer, timedOut?.Message ?? "still waiting");
        stub.Behavior = null;
    }

    // ---- notices --------------------------------------------------------------------------------------------------------

    private static async Task NoticesAsync()
    {
        foreach (string status in Stops)
        {
            using var rig = await Rig.CreateAsync("notice-" + status, Key1);
            rig.Clock.Advance(Hour);
            rig.Stub.StatusOf[rig.Ids[0]] = status;
            var o = await rig.Client.CheckInAsync(interactive: true);
            var s = rig.Ent.Status();
            Check($"a signed \"{status}\" answer starts a notice; the computer keeps working",
                  o.Contact && o.Files[0].Applied?.Effect == AnswerEffect.NoticeStarted && s.Licensed && s.Notice is { } n && n.Status == status &&
                  n.SinceUtc == LicenseState.WholeSeconds(rig.Clock.Now), $"{o.Run} {o.Message}");
        }
        {
            using var rig = await Rig.CreateAsync("notice-day2", Key1);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Suspended;
            await rig.Client.CheckInAsync(true);
            var since = rig.Clock.Now;
            rig.Clock.Advance(2 * Day);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Revoked;
            var o = await rig.Client.CheckInAsync(true);
            Check("a stop answer on day 2 applies nothing: it replaces the status and keeps the notice's start",
                  o.Files[0].Applied?.Effect == AnswerEffect.NoticeUpdated && rig.Ent.Status() is { Licensed: true, Notice: { Status: CheckInStatus.Revoked } n } &&
                  n.SinceUtc == LicenseState.WholeSeconds(since) && File.Exists(rig.LicensePath(0)));
        }
        foreach (string status in Stops)
        {
            using var rig = await Rig.CreateAsync("notice-day3-" + status, Key1);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Suspended;
            await rig.Client.CheckInAsync(true);
            rig.Clock.Advance(3 * Day);
            rig.Stub.StatusOf[rig.Ids[0]] = status;
            var o = await rig.Client.CheckInAsync(true);
            bool marks = status is CheckInStatus.Suspended or CheckInStatus.Expired;
            var state = rig.State();
            bool applied = marks
                ? o.Files[0].Applied?.Effect == AnswerEffect.Marked && File.Exists(rig.LicensePath(0)) && state.Activations[rig.Ids[0]].Mark == CheckInStatus.MarkOf(status)
                : o.Files[0].Applied?.Effect == AnswerEffect.Tombstoned && !File.Exists(rig.LicensePath(0)) &&
                  TombstoneOf(rig.Root, rig.Ids[0])?.Reason == (status == CheckInStatus.Removed ? TombstoneReason.Removed : TombstoneReason.Revoked) &&
                  state.LastStop?.Status == status;
            Check($"a \"{status}\" answer on day 3 applies the stop: {(marks ? "a mark, the file kept" : "a tombstone, the file deleted, lastStop")}",
                  applied && !rig.Ent.Licensed && state.Activations[rig.Ids[0]].Notice == null, o.Files[0].Applied?.Effect.ToString() ?? o.Message ?? "");
        }
        {
            using var rig = await Rig.CreateAsync("notice-cancel", Key1);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Removed;
            await rig.Client.CheckInAsync(true);
            rig.Clock.Advance(2 * Day);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Active;
            var o = await rig.Client.CheckInAsync(true);
            Check("active on day 2 cancels the notice", o.Files[0].Applied?.Effect == AnswerEffect.Cleared && rig.Ent.Status() is { Licensed: true, Notice: null });
        }
        foreach (bool stillStop in new[] { true, false })
        {
            using var rig = await Rig.CreateAsync("notice-offline-" + stillStop, Key1);
            rig.Clock.Advance(Day);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Suspended;
            await rig.Client.CheckInAsync(false);
            rig.Stub.Behavior = q => q.Route == "checkin" ? new StubAction { Drop = true } : null;   // offline from day 1 to day 10
            bool kept = true;
            for (int day = 2; day <= 9; day++)
            {
                rig.Clock.Advance(Day);
                var miss = await rig.Client.CheckInAsync(false);
                kept &= miss.Failed && rig.Ent.Status() is { Licensed: true, Notice: not null };
            }
            rig.Clock.Advance(Day);
            rig.Stub.Behavior = null;
            rig.Stub.StatusOf[rig.Ids[0]] = stillStop ? CheckInStatus.Suspended : CheckInStatus.Active;
            var o = await rig.Client.CheckInAsync(false);
            Check(stillStop
                      ? "offline from day 1 to day 10: nothing applies meanwhile, and the day-10 check applies the stop the server still names"
                      : "offline from day 1 to day 10: the day-10 check of a server that says active cancels the stop",
                  kept && (stillStop ? o.Files[0].Applied?.Effect == AnswerEffect.Marked && !rig.Ent.Licensed
                                     : o.Files[0].Applied?.Effect == AnswerEffect.Cleared && rig.Ent.Status() is { Licensed: true, Notice: null }));
        }
        {
            using var rig = await Rig.CreateAsync("notice-ignored", Key1);
            string id = rig.Ids[0];
            string before = JsonConvert.SerializeObject(rig.State().Activations.ToDictionary(p => p.Key, p => new { p.Value.Notice, p.Value.Mark, p.Value.LastAnswerServerTime }));
            foreach (var (what, make) in new (string, Func<string, string>)[]
                     {
                         ("an unsigned stop (a key this build doesn't trust)", nonce => rig.Stub.SignCheckIn(id, nonce, CheckInStatus.Revoked, rig.Clock.Now, Rogue, "t-rogue")),
                         ("a forged stop (another key under the trusted kid)", nonce => rig.Stub.SignCheckIn(id, nonce, CheckInStatus.Revoked, rig.Clock.Now, Rogue, "t-prod")),
                         ("a stop with a wrong nonce", _ => rig.Stub.SignCheckIn(id, "BBECAwQFBgcICQoLDA0ODw", CheckInStatus.Revoked, rig.Clock.Now)),
                         ("another activation's stop", nonce => rig.Stub.SignCheckIn("cmsomeoneelse000000000001", nonce, CheckInStatus.Removed, rig.Clock.Now)),
                     })
            {
                rig.Clock.Advance(Minute);
                rig.Stub.Behavior = q => q.Route == "checkin" ? StubAction.Json(200, new { success = true, checkin = make((string)q.Json!["nonce"]!), license = (string?)null }) : null;
                var o = await rig.Client.CheckInAsync(true);
                Check($"{what} is ignored and changes nothing (recorded only as a failed attempt)",
                      o.Failed && o.Failure?.Kind == FailureKind.Blocked && rig.Ent.Status() is { Licensed: true, Notice: null } &&
                      JsonConvert.SerializeObject(rig.State().Activations.ToDictionary(p => p.Key, p => new { p.Value.Notice, p.Value.Mark, p.Value.LastAnswerServerTime })) == before,
                      o.Failure?.Record ?? "");
            }
            rig.Stub.Behavior = null;
        }
        {
            using var rig = await Rig.CreateAsync("notice-two", Key1, Key2);
            rig.Clock.Advance(Hour);
            rig.Stub.StatusOf[rig.Ids[0]] = CheckInStatus.Suspended;
            var o = await rig.Client.CheckInAsync(true);
            var state = rig.State();
            Check("two activations keep separate notices: one stop answer, one active; the computer's notice waits until every valid file has one",
                  o.Files.Count == 2 && state.Activations[rig.Ids[0]].Notice?.Status == CheckInStatus.Suspended && state.Activations[rig.Ids[1]].Notice == null &&
                  rig.Ent.Status() is { Licensed: true, Notice: null });
            rig.Clock.Advance(3 * Day);
            await rig.Client.CheckInAsync(true);   // the mark applies on the first
            rig.Clock.Advance(Hour);
            var again = await rig.Client.CheckInAsync(true);
            Check("a marked file that gets its mark's status again starts no notice",
                  again.Files.First(f => f.ActivationId == rig.Ids[0]).Applied?.Effect == AnswerEffect.AlreadyStopped &&
                  rig.State().Activations[rig.Ids[0]] is { Notice: null, Mark: LicenseMark.Suspended });
        }
    }

    private static async Task OrderAsync()
    {
        using var rig = await Rig.CreateAsync("order", Key1);
        string id = rig.Ids[0];
        var t = T0 + Day;
        rig.Clock.Advance(Day);
        rig.Stub.Now = () => t;
        rig.Stub.StatusOf[id] = CheckInStatus.Suspended;
        var first = await rig.Client.CheckInAsync(true);
        rig.Stub.StatusOf[id] = CheckInStatus.Active;
        var same = await rig.Client.CheckInAsync(true);
        rig.Stub.Now = () => t - Second;
        var older = await rig.Client.CheckInAsync(true);
        rig.Stub.Now = () => t + Second;
        var later = await rig.Client.CheckInAsync(true);
        Check("answers apply in serverTime order: one not later than the last applied is ignored (no failure), a later one applies",
              first.Files[0].Applied?.Effect == AnswerEffect.NoticeStarted && same.Contact && same.Files[0] is { Applied: null, Ignored: not null } &&
              older.Contact && older.Files[0].Applied == null && later.Files[0].Applied?.Effect == AnswerEffect.Cleared &&
              rig.State().Activations[id].LastAnswerServerTime == t + Second);
    }

    // rule 4 of §3.6 orders answers that arrive close together: one signed answer from a server clock that is far off
    // never freezes an activation, and activating again starts its answer order afresh
    private static async Task WrongServerClockAsync()
    {
        using var rig = await Rig.CreateAsync("wrong-server-clock", Key1);
        string id = rig.Ids[0];
        var held = LicenseTerms.Read(File.ReadAllText(rig.LicensePath(0)));
        string dkh = Convert.ToBase64String(held.DeactivationKeyHash!);
        var license = rig.Stub.Keys[Key1];
        rig.Clock.Advance(Hour);
        rig.Stub.Now = () => new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);
        rig.Stub.StatusOf[id] = CheckInStatus.Suspended;
        var wrong = await rig.Client.CheckInAsync(true);
        rig.Stub.Now = () => rig.Clock.Now;
        rig.Stub.StatusOf[id] = CheckInStatus.Active;
        rig.Clock.Advance(Hour);
        rig.Stub.Renewal = t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, id, dkh, rig.Clock.Now, licensee: "Renewed Optics");
        var real = await rig.Client.CheckInAsync(true);
        rig.Stub.Renewal = null;
        Check("an answer signed with a far-future serverTime, then the next check an hour later: active applies and its renewal is installed",
              wrong.Files[0].Applied?.Effect == AnswerEffect.NoticeStarted && real.Files[0].Applied is { Effect: AnswerEffect.Cleared, RenewalInstalled: true } &&
              LicenseTerms.Read(File.ReadAllText(rig.LicensePath(0))).Licensee == "Renewed Optics" && rig.Ent.Status() is { Licensed: true, Notice: null } &&
              rig.State().Activations[id].LastAnswerServerTime == rig.Clock.Now);

        // a stored serverTime only minutes ahead (inside the hour) holds answers back until this computer activates again
        rig.Clock.Advance(Hour);
        rig.Stub.Now = () => rig.Clock.Now + TimeSpan.FromMinutes(30);
        await rig.Client.CheckInAsync(true);
        rig.Stub.Now = () => rig.Clock.Now;
        rig.Clock.Advance(Minute);
        var crossed = await rig.Client.CheckInAsync(true);
        var again = await rig.Client.ActivateAsync(Key1, null);
        bool cleared = rig.State().Activations[id].LastAnswerServerTime == null;
        rig.Clock.Advance(Minute);
        var after = await rig.Client.CheckInAsync(true);
        Check("a stored serverTime 30 minutes ahead ignores the next answer; activating again clears it, and the answer after that applies",
              crossed.Contact && crossed.Files[0] is { Applied: null, Ignored: not null } && again.Ok && again.ActivationId == id && cleared &&
              after.Files[0].Applied != null && rig.State().Activations[id].LastAnswerServerTime == rig.Clock.Now,
              $"{again.Message} | cleared {cleared}");
    }

    private static async Task RenewalsAsync()
    {
        using var rig = await Rig.CreateAsync("renewals", Key1);
        string id = rig.Ids[0];
        var held = LicenseTerms.Read(File.ReadAllText(rig.LicensePath(0)));
        string dkh = Convert.ToBase64String(held.DeactivationKeyHash!);
        var license = rig.Stub.Keys[Key1];
        string Text() => File.ReadAllText(rig.LicensePath(0));
        async Task<CheckInOutcome> With(Func<LicenseTerms, string?> renewal)
        {
            rig.Clock.Advance(Hour);
            rig.Stub.Renewal = renewal;
            return await rig.Client.CheckInAsync(true);
        }
        string before = Text();
        var older = await With(t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, id, dkh, held.IssuedAt!.Value - Hour, licensee: "Older Optics"));
        var shorter = await With(t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, id, dkh, rig.Clock.Now, expires: "2030-01-01"));
        var otherDkh = await With(t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, id, Convert.ToBase64String(new byte[32]), rig.Clock.Now, licensee: "Renamed"));
        var otherActivation = await With(t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, "cmanotheractivation000001", dkh, rig.Clock.Now, licensee: "Renamed"));
        var otherHardware = await With(t => rig.Stub.SignLicense(license, t.Machines[0], OtherH1, id, dkh, rig.Clock.Now, licensee: "Renamed"));
        var otherMachine = await With(t => rig.Stub.SignLicense(license, OtherM1, t.HardwareId, id, dkh, rig.Clock.Now, licensee: "Renamed"));
        Check("a renewal that is older, shorter, or names another dkh, activation, hardware id or machine is ignored; the held file stays and the active answer still applies",
              new[] { older, shorter, otherDkh, otherActivation, otherHardware, otherMachine }.All(o => o.Files[0].Applied is { RenewalInstalled: false }) && Text() == before);
        var renewed = await With(t => rig.Stub.SignLicense(license, t.Machines[0], t.HardwareId, id, dkh, rig.Clock.Now, licensee: "Renamed Optics"));
        Check("a newer, not shorter renewal with the same activationId, machines, hardwareId and dkh is installed",
              renewed.Files[0].Applied is { RenewalInstalled: true } && LicenseTerms.Read(Text()).Licensee == "Renamed Optics" && rig.Ent.Licensed);
        rig.Clock.Advance(Hour);
        rig.Stub.Behavior = q => q.Route == "checkin"
            ? StubAction.Json(200, new { success = true, checkin = rig.Stub.SignCheckIn(id, (string)q.Json!["nonce"]!, CheckInStatus.Suspended, rig.Clock.Now),
                                         license = rig.Stub.SignLicense(license, M1, H1, id, dkh, rig.Clock.Now, licensee: "With A Stop") })
            : null;
        string beforeStop = Text();
        var withStop = await rig.Client.CheckInAsync(true);
        Check("a license that comes with a stop status is ignored", withStop.Files[0].Applied is { Effect: AnswerEffect.NoticeStarted, RenewalInstalled: false } && Text() == beforeStop);
        rig.Stub.Behavior = null;
        rig.Stub.Renewal = null;
    }

    // ---- what is sent ----------------------------------------------------------------------------------------------------

    private static async Task WhatIsSentAsync()
    {
        using var rig = await Rig.CreateAsync("what-is-sent", Key1, Key2);
        string a1 = rig.Ids[0], a2 = rig.Ids[1];
        var license1 = rig.Stub.Keys[Key1];
        var held = LicenseTerms.Read(File.ReadAllText(rig.LicensePath(0)));
        string dkh = Convert.ToBase64String(held.DeactivationKeyHash!);
        // a machine-wide copy of a1, newer than this user's copy
        string machineCopy = rig.Stub.SignLicense(license1, M1, H1, a1, dkh, T0 + Hour);
        Directory.CreateDirectory(Path.Combine(rig.Root, "machine", "licenses"));
        File.WriteAllText(Path.Combine(rig.Root, "machine", "licenses", $"{Number}.{a1}.fslic"), machineCopy);
        // a2 marked (turned off), a timed file past its date, a tombstoned file, another computer's file, a License-1 file
        rig.Store.UpdateState(s => { s.Activation(a2).Mark = LicenseMark.Suspended; return true; });
        var three = new StubLicense { Number = Number3, Expires = "2026-11-15" };
        File.WriteAllText(Path.Combine(rig.Root, "licenses", $"{Number3}.cmexpired0000000000000001.fslic"),
                          rig.Stub.SignLicense(three, M1, H1, "cmexpired0000000000000001", dkh, T0 - 30 * Day));
        File.WriteAllText(Path.Combine(rig.Root, "licenses", $"{Number3}.cmtombstoned00000000000001.fslic"),
                          rig.Stub.SignLicense(three, M1, H1, "cmtombstoned00000000000001", dkh, T0 - 30 * Day, expires: "9999-12-31"));
        rig.Store.WriteTombstone("cmtombstoned00000000000001", Number3, TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
        File.WriteAllText(Path.Combine(rig.Root, "licenses", $"{Number3}.cmothercomputer0000000001.fslic"),
                          rig.Stub.SignLicense(three, OtherM1, OtherH1, "cmothercomputer0000000001", dkh, T0 - 30 * Day, expires: "9999-12-31"));
        File.WriteAllText(Path.Combine(rig.Root, "licenses", "FS-V1-TEST.v1.fslic"), License1());
        rig.Store.Invalidate();
        var status = rig.Ent.Status();
        rig.Stub.Clear();
        rig.Stub.Behavior = q => q.Route == "checkin" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
        rig.Clock.Advance(Hour);
        await rig.Client.CheckInAsync(true);
        var sent = rig.Stub.Of("checkin");
        var ids = sent.Select(q => q.ActivationId).ToList();
        Check("one request per activation bound here and not tombstoned: marked files and files past their date included; never another computer's file or a License-1 file",
              status.Files.Any(f => f.Terms is { IsV1: true } && f.Valid) && ids.Count == 3 && ids.Contains(a1) && ids.Contains(a2) && ids.Contains("cmexpired0000000000000001"),
              string.Join(", ", ids));
        Check("of a user copy and a machine-wide copy of one activation, only the newer is sent (its text exactly as stored)",
              sent.Count(q => q.ActivationId == a1) == 1 && sent.First(q => q.ActivationId == a1).License == machineCopy);
        var first = sent.First().Json!;
        Check("each request is a FilmSense-CheckIn-Request-1 (application/json, no BOM) with a fresh 22-character nonce, the os and the trusted kids",
              (string?)first["fmt"] == LicenseFormats.CheckInRequest1 && ClientDocuments.IsNonce((string?)first["nonce"]) && (string?)first["os"] == ClientDocuments.ThisOs &&
              first["kids"] is JArray && sent.Select(q => (string?)q.Json!["nonce"]).Distinct().Count() == sent.Count && rig.Client.WaitingNonces == 0 &&
              sent.All(q => !q.Bom && q.ContentType == "application/json"));
        rig.Stub.Behavior = null;

        // a computer with only a License-1 file never dials
        string v1Root = NewRoot("v1-only");
        Directory.CreateDirectory(Path.Combine(v1Root, "licenses"));
        File.WriteAllText(Path.Combine(v1Root, "licenses", "FS-V1-TEST.v1.fslic"), License1());
        var v1Store = Store(v1Root, rig.Clock);
        using var v1Client = Client(v1Store, rig.Clock, [rig.Stub.Base]);
        rig.Stub.Clear();
        var v1 = await v1Client.CheckInAsync(true);
        Check("License-1 files never cause a network call", new Entitlements(v1Store).Licensed && v1.Run == CheckInRun.NothingToCheck && rig.Stub.Requests.IsEmpty);
    }

    // ---- hosts ------------------------------------------------------------------------------------------------------------

    private static async Task HostsAsync()
    {
        using var rig = await Rig.CreateAsync("hosts", Key1);   // activated through the stub, which is the backup below
        using var main = new NetStub(Prod, "t-prod", () => rig.Clock.Now);
        using var certs = new TestCertificates();
        using var tls = RawServer.Tls(TestCertificates.SelfSigned());
        int closed = NetStub.FreePort();
        var backup = rig.Stub;

        async Task<(CheckInOutcome Outcome, int Main, int Backup)> Run(Uri mainUri, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null,
                                                                       Action? whileWaiting = null)
        {
            rig.Clock.Advance(Hour);
            main.Clear();
            backup.Clear();
            using var client = Client(rig.Store, rig.Clock, [mainUri, backup.Base], connect: connect);
            var task = client.CheckInAsync(interactive: false);
            if (whileWaiting != null) { await Until(() => main.Requests.Count > 0); whileWaiting(); }
            var outcome = await task;
            return (outcome, main.Requests.Count, backup.Count("checkin"));
        }

        main.Behavior = q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.");
        var busy = await Run(main.Base);
        Check("a 503 from the main host sends no request to the backup", busy is { Main: 1, Backup: 0 } && busy.Outcome.Failure?.Kind == FailureKind.Busy, $"{busy.Main}/{busy.Backup}");

        main.Behavior = q => new StubAction { Status = 302, Location = main.Base + "elsewhere", Body = "" };
        var moved = await Run(main.Base);
        Check("a 3xx from the main host sends no request to the backup", moved is { Main: 1, Backup: 0 } && moved.Outcome.Failure?.Kind == FailureKind.Blocked);

        main.Behavior = q => new StubAction { Hold = true };
        var slow = await Run(main.Base, whileWaiting: () => rig.Clock.Advance(TimeSpan.FromSeconds(10)));
        Check("a main host that doesn't answer within the timeout sends no request to the backup", slow is { Main: 1, Backup: 0 } && slow.Outcome.Failure?.What == "timeout",
              slow.Outcome.Failure?.Record ?? "");
        main.Behavior = q => new StubAction { Drop = true };
        var dropped = await Run(main.Base);
        Check("a main host that drops the connection after the request was sent gets no backup request (the server may have it)",
              dropped is { Main: 1, Backup: 0 } && dropped.Outcome.Failed, dropped.Outcome.Failure?.Record ?? "");
        main.Behavior = null;

        var dnsMain = new Uri($"http://main.licensing.test:{main.Port}/api/licensing/");
        var dns = await Run(dnsMain, FailDns("main.licensing.test"));
        Check("a DNS failure on the main host uses the backup, and the check record names the host that answered",
              dns.Main == 0 && dns.Backup == 1 && dns.Outcome.Contact && rig.State().Check.Host == HostName(backup.Base), dns.Outcome.Failure?.Record ?? "");

        var refused = await Run(new Uri($"http://127.0.0.1:{closed}/api/licensing/"));
        Check("a refused connection (TCP) on the main host uses the backup", refused.Backup == 1 && refused.Outcome.Contact);

        var tlsFailure = await Run(new Uri($"https://127.0.0.1:{tls.Port}/api/licensing/"));
        Check("a TLS failure on the main host (a certificate nobody trusts) uses the backup", tlsFailure.Backup == 1 && tlsFailure.Outcome.Contact && tls.Connections > 0,
              $"{tlsFailure.Backup} backup requests, {tls.Connections} TLS connections");

        // an activation goes to the backup the same way
        string aroot = NewRoot("hosts-activate");
        var astore = Store(aroot, rig.Clock);
        using (var aclient = Client(astore, rig.Clock, [dnsMain, backup.Base], connect: FailDns("main.licensing.test")))
        {
            backup.Clear();
            var activated = await aclient.ActivateAsync(Key1, null);
            Check("an activation whose main host fails DNS is answered by the backup", activated.Ok && backup.Count("activate") == 1, activated.Message ?? "");
        }
    }

    // ---- failure texts ----------------------------------------------------------------------------------------------------

    private static async Task FailureTextsAsync()
    {
        using var rig = await Rig.CreateAsync("failure-texts", Key1);
        using var certs = new TestCertificates();
        using var selfSigned = RawServer.Tls(TestCertificates.SelfSigned());
        using var expiredSelfSigned = RawServer.Tls(TestCertificates.SelfSigned(expired: true));
        using var expired = RawServer.Tls(certs.Leaf(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1)));
        using var current = RawServer.Tls(certs.Leaf(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)));
        using var proxy = RawServer.Proxy407();
        int closed = NetStub.FreePort();
        string stubHost = HostName(rig.Stub.Base);

        async Task<CheckInOutcome> Check1(Uri host, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null, ProxySetting? viaProxy = null,
                                          System.Security.Cryptography.X509Certificates.X509ChainPolicy? chain = null)
        {
            rig.Clock.Advance(Hour);
            using var client = Client(rig.Store, rig.Clock, [host], connect: connect, proxy: viaProxy, chain: chain);
            return await client.CheckInAsync(interactive: true);
        }

        var dnsHost = new Uri($"http://nowhere.licensing.test:{rig.Stub.Port}/api/licensing/");
        var dns = await Check1(dnsHost, FailDns("nowhere.licensing.test"));
        Check("DNS: \"Can't reach <host>; check this computer's internet connection.\"", dns.Message == $"Can't reach nowhere.licensing.test:{rig.Stub.Port}; check this computer's internet connection.",
              dns.Message ?? "");
        var refused = await Check1(new Uri($"http://127.0.0.1:{closed}/api/licensing/"));
        Check("a refused connection: the can't-reach text", refused.Message == LicensingTexts.CantReach($"127.0.0.1:{closed}"), refused.Message ?? "");
        var untrusted = await Check1(new Uri($"https://127.0.0.1:{selfSigned.Port}/api/licensing/"));
        Check("a TLS failure: \"Something on this network blocked the connection to <host>; ask IT to allow HTTPS to <host>.\"",
              untrusted.Message == $"Something on this network blocked the connection to 127.0.0.1:{selfSigned.Port}; ask IT to allow HTTPS to 127.0.0.1:{selfSigned.Port}.",
              untrusted.Message ?? "");
        var stale = await Check1(new Uri($"https://127.0.0.1:{expired.Port}/api/licensing/"), chain: certs.Policy());
        var fresh = await Check1(new Uri($"https://127.0.0.1:{current.Port}/api/licensing/"), chain: certs.Policy());
        Check("a TLS failure whose only chain status is NotTimeValid: \"This computer's date is wrong; correct the date and time.\" (the same root with a current certificate connects)",
              stale.Message == "This computer's date is wrong; correct the date and time." && stale.Failure?.Kind == FailureKind.DateWrong &&
              fresh.Failure?.Kind == FailureKind.Busy, $"{stale.Message} | {fresh.Message}");
        var expiredUntrusted = await Check1(new Uri($"https://127.0.0.1:{expiredSelfSigned.Port}/api/licensing/"));
        Check("an expired certificate that is also untrusted is not the date text (its chain has more than NotTimeValid)",
              expiredUntrusted.Failure?.Kind == FailureKind.Blocked && expiredUntrusted.Message == LicensingTexts.Blocked($"127.0.0.1:{expiredSelfSigned.Port}"),
              expiredUntrusted.Message ?? "");

        foreach (var (what, action, kind) in new (string, StubAction, FailureKind)[]
                 {
                     ("a 302", new StubAction { Status = 302, Location = "http://127.0.0.1:1/elsewhere", Body = "" }, FailureKind.Blocked),
                     ("an HTML page (a captive portal) with 200", StubAction.Html(200), FailureKind.Blocked),
                     ("a 500", StubAction.Error(500, "SERVER_ERROR", "Something went wrong; try again later."), FailureKind.Busy),
                     ("a 503", StubAction.Error(503, "NOT_CONFIGURED", "Licensing isn't available right now; try again later."), FailureKind.Busy),
                     ("a 429 without a message", new StubAction { Status = 429, Body = "{\"code\":\"RATE_LIMITED\"}" }, FailureKind.Busy),
                     ("a check-in answered 400", StubAction.Error(400, "BAD_REQUEST", "The request is not valid."), FailureKind.CheckInRefused),
                 })
        {
            rig.Stub.Behavior = q => q.Route == "checkin" ? action : null;
            var o = await Check1(rig.Stub.Base);
            string expect = kind switch
            {
                FailureKind.Blocked => LicensingTexts.Blocked(stubHost),
                FailureKind.Busy => "Film Sense's license server is busy; try again in a few minutes.",
                _ => "Film Sense couldn't accept this computer's check-in; update the software or contact Film Sense support.",
            };
            Check($"{what}: \"{expect}\"", o.Failure?.Kind == kind && o.Message == expect, o.Message ?? "");
        }
        rig.Stub.Behavior = q => q.Route == "checkin" ? StubAction.Error(429, "RATE_LIMITED", "Too many attempts; try again in 3 minutes.") : null;
        var limited = await Check1(rig.Stub.Base);
        Check("a 429 with a server message keeps that message", limited.Message == "Too many attempts; try again in 3 minutes.", limited.Message ?? "");
        rig.Stub.Behavior = null;

        var viaProxy = ProxySetting.Through(new Uri($"http://127.0.0.1:{proxy.Port}"));
        var plain = await Check1(rig.Stub.Base, viaProxy: viaProxy);
        var tunnel = await Check1(new Uri($"https://127.0.0.1:{current.Port}/api/licensing/"), viaProxy: viaProxy, chain: certs.Policy());
        Check("a 407 from the FILMSENSE_LICENSE_PROXY proxy: \"This network's proxy needs a sign-in; ask IT to allow HTTPS to <host>.\" (a plain request, and an HTTPS tunnel)",
              plain.Message == $"This network's proxy needs a sign-in; ask IT to allow HTTPS to {stubHost}." &&
              tunnel.Message == $"This network's proxy needs a sign-in; ask IT to allow HTTPS to 127.0.0.1:{current.Port}." &&
              proxy.Lines.Any(l => l.StartsWith("POST http://", StringComparison.Ordinal)) && proxy.Lines.Any(l => l.StartsWith("CONNECT ", StringComparison.Ordinal)),
              $"{plain.Message} | {tunnel.Message} | {string.Join(" / ", proxy.Lines)}");

        // the check record and the status line: the host and both times
        rig.Clock.Advance(Hour);
        var success = await rig.Client.CheckInAsync(true);
        var successAt = LicenseState.WholeSeconds(rig.Clock.Now);
        string afterSuccess = CheckInReport.Line(rig.State().Check, TimeZoneInfo.Utc);
        Check("after a success, the line is \"Last successful check-in <time>.\" alone (the last attempt was that success)",
              afterSuccess == $"Last successful check-in {successAt:yyyy-MM-dd HH:mm}.", afterSuccess);
        rig.Clock.Advance(Hour);
        rig.Stub.Behavior = q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.");
        await rig.Client.CheckInAsync(false);
        var attemptAt = LicenseState.WholeSeconds(rig.Clock.Now);
        rig.Stub.Behavior = null;
        var record = rig.State().Check;
        var json = CheckInReport.LastCheckin(record);
        string line = CheckInReport.Line(record, TimeZoneInfo.Utc);
        Check("status --json lastCheckin shows the host and both times, and the error of the last attempt",
              success.Contact && (string?)json["successUtc"] == LicenseState.TimeText(successAt) && (string?)json["attemptUtc"] == LicenseState.TimeText(attemptAt) &&
              (string?)json["host"] == stubHost && (string?)json["error"] == "HTTP 503: Film Sense's license server is busy; try again in a few minutes.",
              json.ToString(Formatting.None));
        Check("\"Last successful check-in <time>. Last attempt <time>: <reason>\"",
              line == $"Last successful check-in {successAt:yyyy-MM-dd HH:mm}. Last attempt {attemptAt:yyyy-MM-dd HH:mm}: Film Sense's license server is busy; try again in a few minutes.",
              line);
        var status = rig.Ent.Status();
        Check("a failed background check is never shown as a problem: licensed, no notice, no reason, nothing among the problems",
              status is { Licensed: true, Notice: null, Reason: null } && !status.Problems.Any(p => p.Contains("busy", StringComparison.OrdinalIgnoreCase)));

        // a status from a newer server: a signed answer to this request that changes nothing, and is no failure
        rig.Clock.Advance(Hour);
        string? errorBefore = rig.State().Check.Error;
        rig.Stub.Behavior = q => q.Route == "checkin"
            ? StubAction.Json(200, new { success = true, checkin = rig.Stub.SignCheckIn(rig.Ids[0], (string)q.Json!["nonce"]!, "paused", rig.Clock.Now), license = (string?)null })
            : null;
        var newer = await rig.Client.CheckInAsync(true);
        rig.Stub.Behavior = null;
        Check("an answer with a status from a newer server is ignored: nothing changes, and it isn't recorded as a failure",
              newer.Contact && newer.Failure == null && newer.Files[0] is { Applied: null, Ignored: CheckInAnswer.UnknownStatus } &&
              rig.State().Activations[rig.Ids[0]] is { Notice: null, Mark: LicenseMark.None } && rig.State().Check.Error == errorBefore);
    }

    // the clock texts: a skew measured at a network answer makes an expired timed file say the clock is ahead
    private static async Task ClockTextsAsync()
    {
        string root = NewRoot("clock-ahead");
        var clock = new FakeTime(T0);
        using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
        stub.Sell(Key1, Number).Expires = "2026-12-15";
        var store = Store(root, clock);
        using var client = Client(store, clock, [stub.Base]);
        var a = await client.ActivateAsync(Key1, null);
        clock.Advance(new DateTimeOffset(2026, 12, 16, 1, 0, 0, TimeSpan.Zero) - clock.Now);   // a day past its last day, by this computer's clock
        var before = new Entitlements(store).Status();
        stub.Now = () => clock.Now - TimeSpan.FromHours(2);                                    // the server's clock: 2 h behind
        var o = await client.CheckInAsync(true);
        var after = new Entitlements(store).Status();
        Check("an expired timed file, then a check-in whose serverTime is 2 h behind this computer: \"This computer's clock is ahead; correct the date and time.\"",
              a.Ok && before.Reason?.Reason == LicenseFailure.Expired && o.Contact && store.ReadState(M1).ClockSkew?.Seconds == 7200 &&
              after.Reason is { Reason: LicenseFailure.Clock, Message: "This computer's clock is ahead; correct the date and time." }, after.Reason?.Message ?? "licensed");
    }

    // ---- redirects, timeouts, Check in now ---------------------------------------------------------------------------------

    private static async Task TimeoutsAsync()
    {
        using var rig = await Rig.CreateAsync("timeouts", Key1);
        rig.Stub.Behavior = q => q.Route == "checkin" ? new StubAction { Status = 307, Location = rig.Stub.Base + "followed", Body = "" } : null;
        rig.Clock.Advance(Hour);
        var redirected = await rig.Client.CheckInAsync(true);
        await Task.Delay(100);
        Check("a 3xx is not followed (nothing asks for its Location) and is an error", redirected.Failed && !rig.Stub.Requests.Any(q => q.Route.Contains("followed")));

        rig.Stub.Behavior = q => q.Route == "checkin" ? new StubAction { Hold = true } : null;
        foreach (bool interactive in new[] { false, true })
        {
            rig.Clock.Advance(Hour);
            rig.Stub.Clear();
            var task = rig.Client.CheckInAsync(interactive);
            await Until(() => rig.Stub.Count("checkin") == 1);
            var limit = interactive ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(10);
            rig.Clock.Advance(limit - TimeSpan.FromMilliseconds(100));
            bool waiting = !await Done(task, 150);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
            var outcome = await Done(task, 5000) ? await task : null;
            Check(interactive ? "\"Check in now\" waits 30 s for an answer, then gives up" : "a background check waits 10 s for an answer, then gives up",
                  waiting && outcome is { Failed: true } && outcome.Failure?.What == "timeout" && outcome.Message == LicensingTexts.CantReach(HostName(rig.Stub.Base)) &&
                  rig.Client.WaitingNonces == 0, outcome?.Failure?.Record ?? "still waiting");
        }
        rig.Stub.Behavior = null;
        rig.Clock.Advance(Hour);
        rig.Stub.Clear();
        var background = await rig.Client.CheckInAsync(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        var again = await rig.Client.CheckInAsync(false);
        var now = await rig.Client.CheckInAsync(true);
        Check("no background attempt starts within 60 s of another; \"Check in now\" always runs",
              background.Contact && again.Run == CheckInRun.Skipped && now.Contact && rig.Stub.Count("checkin") == 2);
    }

    // ---- FILMSENSE_LICENSE_OFFLINE=1 ---------------------------------------------------------------------------------------

    private static async Task OfflineAsync()
    {
        using var rig = await Rig.CreateAsync("offline", Key1);
        rig.Stub.Clear();
        using var off = new LicensingClient(rig.Store, LicensingClientOptions.FromEnvironment(LicensingApp.Sdk, Version,
                                                                                            Env(("FILMSENSE_LICENSE_OFFLINE", "1"), ("FILMSENSE_LICENSE_SERVER", rig.Stub.Base.AbsoluteUri))) with { Clock = rig.Clock });
        var check = await off.CheckInAsync(true);
        var activate = await off.ActivateAsync(Key2, null);
        var background = new BackgroundChecks(off);
        background.EnsureStarted(hookProcessExit: false);
        background.WaitForExit(TimeSpan.FromSeconds(5));
        var deactivate = await off.DeactivateAsync(Number);
        var send = await off.SendPendingDeactivationsAsync(true);
        Check("FILMSENSE_LICENSE_OFFLINE=1: no requests at all (check-in, background check, activation, deactivation send)",
              rig.Stub.Requests.IsEmpty && check.Run == CheckInRun.Off && check.Message == LicensingTexts.ChecksOff &&
              activate is { Ok: false, Failure: ActivationFailure.Off } && send == PendingSendResult.None, $"{rig.Stub.Requests.Count} requests");
        Check("…and a deactivation still happens here: the outbox document, the tombstone, the file deleted, pending for when checks are on",
              deactivate.Outcome == DeactivationOutcome.Pending && File.Exists(deactivate.OutboxPath) && TombstoneOf(rig.Root, rig.Ids[0])?.Reason == TombstoneReason.Deactivated &&
              !File.Exists(rig.LicensePath(0)) && rig.State().PendingDeactivations.Count == 1);
    }

    // ---- FS Studio's schedule ----------------------------------------------------------------------------------------------

    private static async Task StudioScheduleAsync()
    {
        {
            using var rig = await Rig.CreateAsync("studio-first", Key1);
            rig.Stub.Clear();
            using var scheduler = new CheckInScheduler(rig.Client);
            var start = rig.Clock.Now;
            scheduler.Start();
            await Step(rig.Clock, scheduler, TimeSpan.FromSeconds(4));
            int before = rig.Stub.Count("checkin");
            await Step(rig.Clock, scheduler, Second);
            int at5 = rig.Stub.Count("checkin");
            Check("FS Studio checks 5 s after start (not before), and nothing waits for it", before == 0 && at5 == 1 && rig.Stub.Of("checkin")[0].At == start + TimeSpan.FromSeconds(5));
            var first = rig.Stub.Of("checkin")[0].At;
            await Step(rig.Clock, scheduler, TimeSpan.FromHours(27));
            var times = rig.Stub.Of("checkin").Select(q => q.At).ToList();
            var gap = times.Count >= 2 ? times[1] - first : TimeSpan.Zero;
            Check("then every 24 h ± 10 % after the last success", times.Count == 2 && gap >= TimeSpan.FromHours(21.6) && gap <= TimeSpan.FromHours(26.4) + Minute,
                  string.Join(", ", times.Select(t => (t - start).ToString())));
        }
        {
            using var rig = await Rig.CreateAsync("studio-recent", Key1);
            var success = rig.Clock.Now - TimeSpan.FromMinutes(30);
            rig.Store.UpdateState(s => { s.Check = s.Check with { LastSuccessUtc = LicenseState.WholeSeconds(success), LastAttemptUtc = LicenseState.WholeSeconds(success) }; return true; });
            rig.Stub.Clear();
            using var scheduler = new CheckInScheduler(rig.Client);
            scheduler.Start();
            await Step(rig.Clock, scheduler, TimeSpan.FromMinutes(10));
            var next = scheduler.NextCheckUtc - LicenseState.WholeSeconds(success);
            Check("no check 5 s after a start when one succeeded within the hour; the next is 24 h ± 10 % after that success",
                  rig.Stub.Requests.IsEmpty && next >= TimeSpan.FromHours(21.6) && next <= TimeSpan.FromHours(26.4), next.ToString());
        }
        {
            using var rig = await Rig.CreateAsync("studio-backoff", Key1);
            rig.Stub.Clear();
            rig.Stub.Behavior = q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.");
            using var scheduler = new CheckInScheduler(rig.Client);
            scheduler.Start();
            // 5 s, +15 min, +1 h, +4 h, +24 h, +24 h: at most about 64 h with every wait at +20 %
            await StepUntil(rig.Clock, scheduler, () => rig.Stub.Count("checkin") >= 6, TimeSpan.FromHours(72));
            var t = rig.Stub.Of("checkin").Select(q => q.At).ToList();
            bool backoff = t.Count == 6 && Within(t[1] - t[0], TimeSpan.FromMinutes(15), 0.2) && Within(t[2] - t[1], Hour, 0.2) && Within(t[3] - t[2], TimeSpan.FromHours(4), 0.2) &&
                           Within(t[4] - t[3], TimeSpan.FromHours(24), 0.2) && Within(t[5] - t[4], TimeSpan.FromHours(24), 0.2);
            Check("after failures: 15 min, then 1 h, then 4 h, then every 24 h, each ± 20 %", backoff, string.Join(", ", t.Zip(t.Skip(1), (a, b) => (b - a).ToString(@"d\.hh\:mm"))));
            rig.Stub.Behavior = null;   // the server answers again
            await StepUntil(rig.Clock, scheduler, () => rig.Stub.Count("checkin") >= 7, TimeSpan.FromHours(30));
            var answered = rig.Stub.Of("checkin").Select(q => q.At).ToList();
            rig.Stub.Behavior = q => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.");
            await StepUntil(rig.Clock, scheduler, () => rig.Stub.Count("checkin") >= 9, TimeSpan.FromHours(30));
            var u = rig.Stub.Of("checkin").Select(q => q.At).ToList();
            // attempt 7 (index 6) is the answered one; the 8th fails after the normal interval, the 9th waits the first step again
            bool reset = answered.Count == 7 && u.Count == 9 && Within(u[7] - u[6], TimeSpan.FromHours(24), 0.1) && Within(u[8] - u[7], TimeSpan.FromMinutes(15), 0.2);
            Check("a success resets the backoff: the next check is 24 h ± 10 % later, and a failure after it waits 15 min ± 20 % again", reset,
                  string.Join(", ", u.Zip(u.Skip(1), (a, b) => (b - a).ToString(@"d\.hh\:mm"))));
            rig.Stub.Behavior = null;
        }
        {
            using var rig = await Rig.CreateAsync("studio-sleep", Key1);
            rig.Stub.Clear();
            using var scheduler = new CheckInScheduler(rig.Client);
            scheduler.Start();
            await Step(rig.Clock, scheduler, TimeSpan.FromHours(20));
            int beforeSleep = rig.Stub.Count("checkin");
            rig.Clock.JumpWall(TimeSpan.FromHours(8));   // asleep: the wall clock moves, no timer fires
            int duringSleep = rig.Stub.Count("checkin");
            await Step(rig.Clock, scheduler, Minute);
            Check("a TimeProvider that jumps 8 h without firing timers gets a check on the next 60 s look",
                  beforeSleep == 1 && duringSleep == 1 && rig.Stub.Count("checkin") == 2, $"{beforeSleep}, {duringSleep}, {rig.Stub.Count("checkin")}");
        }
        {
            using var rig = await Rig.CreateAsync("studio-clock-back", Key1);
            rig.Stub.Clear();
            using var scheduler = new CheckInScheduler(rig.Client);
            scheduler.Start();
            await Step(rig.Clock, scheduler, Minute);   // a success at start + 5 s
            rig.Clock.JumpWall(-TimeSpan.FromDays(3));   // the clock set back 3 days
            await Step(rig.Clock, scheduler, TimeSpan.FromHours(27));
            Check("setting the clock back never stalls checks: the next one comes when its interval passes on the monotonic clock",
                  rig.Stub.Count("checkin") >= 2, rig.Stub.Count("checkin").ToString(CultureInfo.InvariantCulture));
        }
        {
            // a clock at the end of time: the scheduler's sums saturate at 9999-12-31T23:59:59Z instead of throwing
            string root = NewRoot("studio-end-of-time");
            var clock = new FakeTime(new DateTimeOffset(9999, 12, 31, 23, 58, 0, TimeSpan.Zero));
            using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var store = Store(root, clock);
            using var client = Client(store, clock, [stub.Base]);
            var a = await client.ActivateAsync(Key1, null);
            using var scheduler = new CheckInScheduler(client);
            Exception? thrown = null;
            try { scheduler.Start(); }
            catch (Exception ex) { thrown = ex; }
            await Step(clock, scheduler, Minute);
            Check("a clock at 9999-12-31T23:58Z: the scheduler starts, checks, and schedules the next check without an exception",
                  a.Ok && thrown is null && scheduler.LastFault is null && stub.Count("checkin") == 1 && scheduler.NextCheckUtc == DateTimeOffset.MaxValue,
                  (thrown ?? scheduler.LastFault)?.Message ?? scheduler.NextCheckUtc.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    // 60 days of a server that fails in every way it can: the license stays as it was
    private static async Task SixtyDaysAsync()
    {
        using var rig = await Rig.CreateAsync("sixty-days", Key1);
        string id = rig.Ids[0];
        string file = File.ReadAllText(rig.LicensePath(0));
        var before = rig.State();
        int n = 0;
        rig.Stub.Clear();
        rig.Stub.Behavior = q =>
        {
            if (q.Route != "checkin") return null;
            string nonce = (string?)q.Json?["nonce"] ?? "";
            return (Interlocked.Increment(ref n) % 10) switch
            {
                0 => StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later."),
                1 => StubAction.Html(200),
                2 => new StubAction { Drop = true },
                3 => new StubAction { Status = 302, Location = "http://127.0.0.1:1/", Body = "" },
                4 => StubAction.Json(200, new { success = true, checkin = rig.Stub.SignCheckIn(id, nonce, CheckInStatus.Revoked, rig.Clock.Now, Rogue, "t-prod"), license = (string?)null }),
                5 => StubAction.Json(200, new { success = true, checkin = rig.Stub.SignCheckIn(id, "AAAAAAAAAAAAAAAAAAAAAA", CheckInStatus.Removed, rig.Clock.Now), license = (string?)null }),
                6 => StubAction.Json(200, new { success = true, checkin = rig.Stub.SignCheckIn("cmsomeoneelse000000000001", nonce, CheckInStatus.Removed, rig.Clock.Now), license = (string?)null }),
                7 => StubAction.Error(400, "BAD_REQUEST", "The request is not valid."),
                8 => new StubAction { Hold = true },
                _ => StubAction.Error(500, "SERVER_ERROR", "Something went wrong; try again later."),
            };
        };
        using var scheduler = new CheckInScheduler(rig.Client);
        scheduler.Start();
        await Step(rig.Clock, scheduler, TimeSpan.FromDays(60), waitMs: 200);
        scheduler.Shutdown(TimeSpan.Zero);
        var after = rig.State();
        var times = rig.Stub.Of("checkin").Select(q => q.At).ToList();
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
        Check("60 simulated days of a failing server change nothing: the file, its notice and mark, its tombstones, the last success",
              File.ReadAllText(rig.LicensePath(0)) == file && rig.Ent.Status() is { Licensed: true, Notice: null } &&
              after.Activations[id] is { Notice: null, Mark: LicenseMark.None, LastAnswerServerTime: null } && TombstoneOf(rig.Root, id) == null &&
              after.Check.LastSuccessUtc == before.Check.LastSuccessUtc && scheduler.LastFault is null, scheduler.LastFault?.ToString() ?? "");
        Check("…and it is tried on the backoff (15 min, 1 h, 4 h, then daily): about 62 attempts, never closer than 12 min",
              times.Count is >= 55 and <= 70 && gaps.All(g => g >= TimeSpan.FromMinutes(12)) && rig.Stub.Requests.All(q => q.Route == "checkin"),
              $"{times.Count} attempts, shortest gap {(gaps.Count > 0 ? gaps.Min() : TimeSpan.Zero)}");
    }

    // ---- background checks --------------------------------------------------------------------------------------------------

    private static async Task BackgroundAsync()
    {
        {
            using var rig = await Rig.CreateAsync("background-hold", Key1);
            rig.Stub.Clear();
            rig.Stub.Behavior = q => q.Route == "checkin" ? new StubAction { Hold = true } : null;
            var background = new BackgroundChecks(rig.Client);
            var watch = Stopwatch.StartNew();
            bool started = background.EnsureStarted(hookProcessExit: false);
            long enterMs = watch.ElapsedMilliseconds;
            bool reached = await Until(() => rig.Stub.Count("checkin") == 1);
            var exit = Stopwatch.StartNew();
            bool finished = background.WaitForExit();
            long exitMs = exit.ElapsedMilliseconds;
            Check("the SDK's first Guard.Enter (BackgroundChecks.EnsureStarted, which step 6's Guard calls) starts a background check and returns at once",
                  started && enterMs < 100 && reached && !background.EnsureStarted(false), $"{enterMs} ms");
            Check("process exit waits at most 2 s for a check in flight", !finished && exitMs is >= 1900 and < 3000, $"{exitMs} ms");
            rig.Stub.Behavior = null;
        }
        foreach (var (what, success, attempt, due) in new (string, TimeSpan?, TimeSpan?, bool)[]
                 {
                     ("never checked", null, null, true),
                     ("last success 23 h ago", TimeSpan.FromHours(23), TimeSpan.FromHours(23), false),
                     ("last success 25 h ago, last attempt 30 min ago", TimeSpan.FromHours(25), TimeSpan.FromMinutes(30), false),
                     ("last success 25 h ago, last attempt 2 h ago", TimeSpan.FromHours(25), TimeSpan.FromHours(2), true),
                     ("a last success in the future (the clock was set back)", -TimeSpan.FromDays(2), -TimeSpan.FromDays(2), true),
                 })
        {
            using var rig = await Rig.CreateAsync("background-due-" + _pass, Key1);
            var now = rig.Clock.Now;
            rig.Store.UpdateState(s =>
            {
                s.Check = s.Check with
                {
                    LastSuccessUtc = success is { } a ? LicenseState.WholeSeconds(now - a) : null,
                    LastAttemptUtc = attempt is { } b ? LicenseState.WholeSeconds(now - b) : null,
                };
                return true;
            });
            rig.Stub.Clear();
            var background = new BackgroundChecks(rig.Client);
            background.EnsureStarted(hookProcessExit: false);
            await Done(background.Work, 5000);
            Check($"{what}: a background check {(due ? "starts" : "doesn't start")} (24 h since the last success and 1 h since the last attempt)",
                  background.CheckWasDue == due && rig.Stub.Count("checkin") == (due ? 1 : 0));
        }
        {
            using var rig = await Rig.CreateAsync("background-outbox", Key1);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
            var deactivated = await rig.Client.DeactivateAsync(Number);
            rig.Stub.Behavior = null;
            rig.Store.UpdateState(s => { s.Check = s.Check with { LastSuccessUtc = LicenseState.WholeSeconds(rig.Clock.Now), LastAttemptUtc = LicenseState.WholeSeconds(rig.Clock.Now) }; return true; });
            rig.Stub.Clear();
            var background = new BackgroundChecks(rig.Client);
            background.EnsureStarted(hookProcessExit: false);
            await Done(background.Work, 5000);
            Check("pending deactivations are sent in the background whether or not a check is due",
                  deactivated.Outcome == DeactivationOutcome.Pending && background.CheckWasDue == false && rig.Stub.Count("deactivate") == 1 &&
                  background.Sent?.Done == 1 && rig.State().PendingDeactivations.Count == 0);
        }
    }

    private static async Task FiveProcessesAsync()
    {
        string root = NewRoot("five-processes");
        using var stub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow);
        stub.Sell(Key1, Number);
        using (var client = Client(Store(root, TimeProvider.System), TimeProvider.System, [stub.Base]))
            if (!(await client.ActivateAsync(Key1, null)).Ok) throw new InvalidOperationException("setup: activation failed");
        stub.Clear();
        stub.Behavior = q => q.Route == "checkin" ? new StubAction { Hold = true } : null;
        var watch = Stopwatch.StartNew();
        var children = Enumerable.Range(0, 5).Select(_ => StartSelf("selftest-net", "--child", "guard", "--root", root, "--server", stub.Base.AbsoluteUri, "--trust", ProdSpki)).ToList();
        var results = new List<JObject>();
        foreach (var p in children)
        {
            string output = await p.StandardOutput.ReadToEndAsync();
            bool exited = p.WaitForExit(30_000);
            if (exited && p.ExitCode == 0 && output.Split('\n').FirstOrDefault(l => l.StartsWith("RESULT ", StringComparison.Ordinal)) is { } line) results.Add(JObject.Parse(line[7..]));
            if (!p.HasExited) try { p.Kill(); } catch (Exception) { /* gone */ }
            p.Dispose();
        }
        var lastAttempt = State(root).Check.LastAttemptUtc;
        int waited = results.Count(r => !(bool)r["finished"]!);
        Check("5 processes against a server that never answers: none waits at its first licensing call, and only one attempt is made (lastAttemptUtc is written before it)",
              results.Count == 5 && results.All(r => (bool)r["started"]! && (long)r["enterMs"]! < 100) && stub.Count("checkin") == 1 && lastAttempt != null,
              $"{results.Count} results, {stub.Count("checkin")} attempts, enter ms [{string.Join(", ", results.Select(r => (long)r["enterMs"]!))}]");
        Check("…the process whose check is in flight waits at most 2 s at exit, the others not at all",
              waited == 1 && results.Where(r => !(bool)r["finished"]!).All(r => (long)r["exitMs"]! is >= 1900 and < 3000) &&
              results.Where(r => (bool)r["finished"]!).All(r => (long)r["exitMs"]! < 500),
              $"exit ms [{string.Join(", ", results.Select(r => (long)r["exitMs"]!))}] ({watch.Elapsed.TotalSeconds:0.0} s in all)");
        stub.Behavior = null;
    }

    // ---- deactivation --------------------------------------------------------------------------------------------------------

    private static async Task DeactivationAsync()
    {
        {
            using var rig = await Rig.CreateAsync("deactivate-down", Key1);
            int closed = NetStub.FreePort();
            using var down = Client(rig.Store, rig.Clock, [new Uri($"http://127.0.0.1:{closed}/api/licensing/")]);
            var r = await down.DeactivateAsync(null);
            var state = rig.State();
            Check("with the server down, the outbox file is written at once, its path shown, the file deleted and the tombstone written",
                  r.Outcome == DeactivationOutcome.Pending && File.Exists(r.OutboxPath) && r.CliMessage == LicensingTexts.SavedForSending(r.OutboxPath!) &&
                  r.Message == "Film Sense hasn't been told yet; the FS SDK keeps trying, or save the deactivation file and upload it in the customer portal." &&
                  !File.Exists(rig.LicensePath(0)) && TombstoneOf(rig.Root, rig.Ids[0])?.Reason == TombstoneReason.Deactivated &&
                  state.PendingDeactivations.Single() is { Attempts: 1, Final: false } entry && entry.LastError!.Contains("Can't reach", StringComparison.Ordinal) &&
                  state.LastStop?.Status == "deactivated" && DeactivationDocument.TryRead(File.ReadAllText(r.OutboxPath!))?.ActivationId == rig.Ids[0],
                  r.CliMessage ?? r.Message ?? "");
            using var studio = Client(rig.Store, rig.Clock, [new Uri($"http://127.0.0.1:{closed}/api/licensing/")], app: LicensingApp.Studio);
            Check("FS Studio's sentence: \"Film Sense hasn't been told yet; FS Studio keeps trying, or save the deactivation file and upload it in the customer portal.\"",
                  LicensingTexts.NotToldYet(studio.AppName) == "Film Sense hasn't been told yet; FS Studio keeps trying, or save the deactivation file and upload it in the customer portal.");
        }
        {
            using var rig = await Rig.CreateAsync("deactivate-at-once", Key1);
            bool outboxFirst = false;
            string? outbox = null;
            rig.Stub.Arrived = q =>
            {
                if (q.Route == "deactivate" && rig.Store.OutboxPath(M1, rig.Ids[0]) is { } path) { outbox = path; outboxFirst = File.Exists(path); }
            };
            var r = await rig.Client.DeactivateAsync(Number);
            rig.Stub.Arrived = null;
            Check("the outbox document exists before the post reaches the server; a 200 finishes it (entry and document gone)",
                  outboxFirst && r.Outcome == DeactivationOutcome.Done && r.Message == "This computer is deactivated." && !File.Exists(outbox) &&
                  rig.State().PendingDeactivations.Count == 0 && rig.Stub.Row(rig.Ids[0]) == null);
        }
        {
            using var rig = await Rig.CreateAsync("deactivate-pending", Key1);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Html(404, "<html>Not Found</html>") : null;
            var first = await rig.Client.DeactivateAsync(Number);
            var outcomes = new List<PendingSendResult>();
            foreach (var action in new[] { StubAction.Html(403, "<html>Captive portal: sign in</html>"), new StubAction { Status = 404, Body = "{\"error\":\"Not Found\"}" } })
            {
                rig.Stub.Behavior = q => q.Route == "deactivate" ? action : null;
                outcomes.Add(await rig.Client.SendPendingDeactivationsAsync(true));
            }
            var entry = rig.State().PendingDeactivations.SingleOrDefault();
            Check("an HTML 404, a captive-portal 403 and a JSON 404 without a code stay pending",
                  first.Outcome == DeactivationOutcome.Pending && outcomes.All(o => o.Pending == 1) && entry is { Attempts: 3, Final: false } && File.Exists(first.OutboxPath));
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(404, "ACTIVATION_NOT_FOUND", "This computer is no longer on this license.") : null;
            var notFound = await rig.Client.SendPendingDeactivationsAsync(true);
            Check("ACTIVATION_NOT_FOUND counts as done: the entry and the outbox document go",
                  notFound.Done == 1 && rig.State().PendingDeactivations.Count == 0 && !File.Exists(first.OutboxPath));
            rig.Stub.Behavior = null;
        }
        {
            // two pending deactivations; while the first is being sent, a lift (another process activating the second
            // activation again) drops the second: it is never sent
            using var rig = await Rig.CreateAsync("deactivate-lifted-meanwhile", Key1, Key2);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
            var one = await rig.Client.DeactivateAsync(Number);
            var two = await rig.Client.DeactivateAsync(Number2);
            rig.Stub.Behavior = null;
            rig.Stub.Clear();
            int lifts = 0;
            rig.Stub.Arrived = q =>
            {
                if (q.Route == "deactivate" && Interlocked.Increment(ref lifts) == 1) rig.Store.LiftTombstone(rig.Ids[1], Number2);
            };
            var sent = await rig.Client.SendPendingDeactivationsAsync(true);
            rig.Stub.Arrived = null;
            Check("a pending deactivation that a lift drops while another one is being sent is never sent",
                  one.Outcome == DeactivationOutcome.Pending && two.Outcome == DeactivationOutcome.Pending && lifts == 1 && sent is { Done: 1, Pending: 0 } &&
                  rig.Stub.Count("deactivate") == 1 && rig.State().PendingDeactivations.Count == 0 && TombstoneOf(rig.Root, rig.Ids[1])?.LiftedUtc != null,
                  $"done {sent.Done}, pending {sent.Pending}, posts {rig.Stub.Count("deactivate")}");
        }
        foreach (var (status, code, expect) in new[]
                 {
                     (401, "DEACTIVATION_KEY_INVALID", "Film Sense couldn't verify this deactivation; ask your license manager to remove this computer in the customer portal."),
                     (400, "BAD_REQUEST", "Upload this file in the customer portal, or contact Film Sense support."),
                     (403, "FORBIDDEN", "Upload this file in the customer portal, or contact Film Sense support."),
                 })
        {
            using var rig = await Rig.CreateAsync("deactivate-final-" + status, Key1);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(status, code, LicensingCodes.Messages[code]) : null;
            var r = await rig.Client.DeactivateAsync(Number);
            var entry = rig.State().PendingDeactivations.SingleOrDefault();
            var again = await rig.Client.SendPendingDeactivationsAsync(true);
            Check($"a final {status} {code}: \"{expect}\"; no more sends, the outbox document stays (where to upload it is its path)",
                  r.Outcome == DeactivationOutcome.Final && r.Message == expect && entry is { Final: true } && File.Exists(r.OutboxPath) &&
                  again == PendingSendResult.None && rig.Stub.Count("deactivate") == 1, r.Message ?? "");
            rig.Stub.Behavior = null;
        }
        {
            using var rig = await Rig.CreateAsync("deactivate-export", Key1);
            string denied = Path.Combine(rig.Root, "read-only");
            Directory.CreateDirectory(denied);
            string target = Path.Combine(denied, "lab-pc.fsdeact");
            DeactivationFileResult r;
            bool applied;
            using (var deny = DenyWrites(denied))
            {
                applied = deny.Applied;
                r = rig.Client.Files.WriteDeactivationFile(Number, target);
            }
            Check("an export to a read-only folder keeps the outbox copy: \"Couldn't save to <path>; a copy is kept in <outbox path>.\"",
                  applied && r is { Ok: false, Deactivated: true } && r.Message == $"Couldn't save to {target}; a copy is kept in {r.OutboxPath}." && File.Exists(r.OutboxPath) &&
                  !File.Exists(target), r.Message ?? "");
            var export = rig.Client.Files.WriteDeactivationFile(Number, Path.Combine(rig.Root, "again.fsdeact"));
            Check("saving the deactivation file again for an activation deactivated here exports the same document",
                  export.Ok && File.ReadAllText(export.Path!) == File.ReadAllText(r.OutboxPath!) && rig.State().PendingDeactivations.Count == 1);
        }
        {
            using var rig = await Rig.CreateAsync("deactivate-no-key", Key1);
            rig.Store.UpdateState(s => { s.DeactivationKeys.Clear(); return true; });
            var r = await rig.Client.DeactivateAsync(Number);
            Check("a missing deactivation key: \"Remove this computer in the customer portal.\", and nothing is changed",
                  r.Outcome == DeactivationOutcome.Refused && r.Message == "Remove this computer in the customer portal." && File.Exists(rig.LicensePath(0)) &&
                  TombstoneOf(rig.Root, rig.Ids[0]) == null);
        }
        {
            // its tombstone can't be written: the deactivation is taken back, so the refusal is true and nothing is posted,
            // then or by any later send (FS Studio's scheduler, the next SDK or CLI start)
            using var rig = await Rig.CreateAsync("deactivate-tombstone-fails", Key1);
            DeactivationResult r;
            using (var faulty = Client(Store(rig.Root, rig.Clock, faults: new FaultInjector("tombstone")), rig.Clock, [rig.Stub.Base]))
                r = await faulty.DeactivateAsync(Number);
            int postsAfterIt = rig.Stub.Count("deactivate");
            var later = await rig.Client.SendPendingDeactivationsAsync(false);
            Check("a deactivation whose tombstone can't be written: refused with the save error and taken back; nothing is posted, then or by a later send, and the license stays",
                  r.Outcome == DeactivationOutcome.Refused && r.Message?.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true &&
                  postsAfterIt == 0 && later == PendingSendResult.None && rig.Stub.Count("deactivate") == 0 && rig.State().PendingDeactivations.Count == 0 &&
                  TombstoneOf(rig.Root, rig.Ids[0]) == null && rig.Ent.Licensed && rig.Stub.Row(rig.Ids[0]) != null,
                  $"{r.Outcome}: {r.Message}; posts {rig.Stub.Count("deactivate")}, later done {later.Done}, licensed {rig.Ent.Licensed}");
        }
        {
            // …and when it can't even be taken back (its outbox document held by another program meanwhile), it stays
            // pending and isn't posted: the next send finishes this computer's steps first, and only then posts it
            using var rig = await Rig.CreateAsync("deactivate-unfinished", Key1);
            string outbox = rig.Store.OutboxPath(M1, rig.Ids[0])!;
            Denial? holder = null;
            DeactivationResult r;
            try
            {
                using var faulty = Client(Store(rig.Root, rig.Clock, faults: new FaultInjector("tombstone")), rig.Clock, [rig.Stub.Base]);
                r = await faulty.DeactivateAsync(Number, default, step => { if (step == 1) holder = HoldAgainstDelete(outbox); });
            }
            finally { holder?.Dispose(); }
            bool pendingHere = holder is { Applied: true } && r.Outcome == DeactivationOutcome.Pending && rig.Stub.Count("deactivate") == 0 && File.Exists(outbox) &&
                               File.Exists(rig.LicensePath(0)) && TombstoneOf(rig.Root, rig.Ids[0]) == null && rig.State().PendingDeactivations.Count == 1;
            Check("…it is reported as not finished: the SDK's (and FS Studio's) sentence as for any deactivation not sent yet, the CLI's \"This computer's deactivation isn't finished; FilmSense finishes it at its next start.\" with the save error kept apart, and fs_license_deactivate's 1 with that sentence alone (no second sentence, no error); neither names the outbox file to upload",
                  r.Unfinished && r.Message == LicensingTexts.NotToldYet(ComputerNotice.Sdk) &&
                  r.CliMessage == "This computer's deactivation isn't finished; FilmSense finishes it at its next start." &&
                  r.Why == "Couldn't save the license files: a fault injected by a test at \"tombstone\"." &&
                  r.Native == new NativeDeactivation(1, "This computer's deactivation isn't finished; FilmSense finishes it at its next start.", null) &&
                  !r.CliMessage.Contains(Path.GetFileName(outbox), StringComparison.Ordinal),
                  $"unfinished {r.Unfinished}: {r.CliMessage} | why {r.Why} | native {r.Native}");
            bool tombstonedAtPost = false;
            rig.Stub.Arrived = q =>
            {
                if (q.Route == "deactivate") tombstonedAtPost = TombstoneOf(rig.Root, rig.Ids[0])?.Reason == TombstoneReason.Deactivated && !File.Exists(rig.LicensePath(0));
            };
            var sent = await rig.Client.SendPendingDeactivationsAsync(false);
            rig.Stub.Arrived = null;
            Check("…a deactivation that can't be taken back either stays pending, unposted; the next send tombstones it and deletes the file first, and only then posts it",
                  pendingHere && sent is { Done: 1, Pending: 0 } && rig.Stub.Count("deactivate") == 1 && tombstonedAtPost && rig.State().PendingDeactivations.Count == 0 &&
                  !File.Exists(outbox) && rig.Stub.Row(rig.Ids[0]) == null && !rig.Ent.Licensed,
                  $"{r.Outcome}, pending here {pendingHere}, done {sent.Done}, posts {rig.Stub.Count("deactivate")}, tombstoned at the post {tombstonedAtPost}");
        }
        {
            // a deactivation that stopped after its first step, whose tombstone still can't be written: it isn't ready to send,
            // and that local reason is its failure, so an activation behind it stops with it; nothing reached Film Sense
            using var rig = await Rig.CreateAsync("deactivate-not-ready", Key1);
            StopAfterStepOne(rig, 0, Number);
            rig.Stub.Sell(Key2, Number2);
            using var faulty = Client(Store(rig.Root, rig.Clock, faults: new FaultInjector("tombstone")), rig.Clock, [rig.Stub.Base]);
            var sent = await faulty.SendPendingDeactivationsAsync(true);
            var activation = await faulty.ActivateAsync(Key2, null);
            Check("a deactivation that can't be made ready to send (its tombstone can't be written): pending with that reason (\"Couldn't save the license files: …\"), and an activation behind it stops with it, nothing posted",
                  sent is { Pending: 1, Unanswered: false } && sent.Failure?.Text.StartsWith("Couldn't save the license files: ", StringComparison.Ordinal) == true &&
                  activation is { Ok: false, Failure: ActivationFailure.PendingDeactivation } && activation.Message == sent.Failure.Text &&
                  rig.Stub.Count("activate") == 0 && rig.Stub.Count("deactivate") == 0 && rig.State().PendingDeactivations.Count == 1,
                  $"pending {sent.Pending}, failure {sent.Failure?.Text ?? "none"}; activation {activation.Failure}: {activation.Message}; activate posts {rig.Stub.Count("activate")}");
        }
        {
            // a JSON 4xx that is neither done nor final (a code from a newer server) came from the license server: retried, and
            // its failure is the server's own message, which an activation behind it shows (never a network text)
            using var rig = await Rig.CreateAsync("deactivate-new-code", Key1);
            const string text = "This license server can't take this deactivation yet; try again tomorrow.";
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(409, "NEW_CODE", text) : null;
            var r = await rig.Client.DeactivateAsync(Number);
            rig.Stub.Sell(Key2, Number2);
            var activation = await rig.Client.ActivateAsync(Key2, null);
            rig.Stub.Behavior = null;
            var entry = rig.State().PendingDeactivations.SingleOrDefault();
            Check("a deactivation answered with a JSON 409 and a code this version doesn't know: retried, recorded as \"HTTP 409 NEW_CODE: <the server's message>\", and an activation behind it stops with that message",
                  r.Outcome == DeactivationOutcome.Pending && entry is { Final: false, Attempts: 2 } && entry.LastError == $"HTTP 409 NEW_CODE: {text}" &&
                  activation is { Ok: false, Failure: ActivationFailure.PendingDeactivation } && activation.Message == text && rig.Stub.Count("activate") == 0,
                  $"{r.Outcome}; last error {entry?.LastError}; activation {activation.Failure}: {activation.Message}");
        }
        {
            // a deactivation that stopped after its first step, deactivated again with checks turned off: this computer's own
            // steps are finished first, so it is pending with the license gone here, never pending beside a valid license
            using var rig = await Rig.CreateAsync("deactivate-unfinished-off", Key1);
            StopAfterStepOne(rig, 0, Number);
            using var off = new LicensingClient(rig.Store, new LicensingClientOptions
            {
                Endpoints = LicensingEndpoints.OffForTesting(LicensingTexts.ChecksOff), Proxy = ProxySetting.Direct, Clock = rig.Clock,
            }, new LocalChecks { IsLinux = () => false });
            var r = await off.DeactivateAsync(Number);
            Check("a deactivation that stopped after its first step, deactivated again with checks off: this computer's steps are finished first (tombstoned, the file deleted), and it is pending",
                  r.Outcome == DeactivationOutcome.Pending && TombstoneOf(rig.Root, rig.Ids[0])?.Reason == TombstoneReason.Deactivated && !File.Exists(rig.LicensePath(0)) &&
                  rig.State().PendingDeactivations.Count == 1 && rig.Stub.Count("deactivate") == 0,
                  $"{r.Outcome}; tombstone {TombstoneOf(rig.Root, rig.Ids[0])?.Reason}; file {File.Exists(rig.LicensePath(0))}");
        }
        {
            // two pending deactivations; while the first is being sent, the second's activation is activated again (a new
            // key) and deactivated again: the second send posts the deactivation the state holds then, not the one read first
            using var rig = await Rig.CreateAsync("deactivate-redone-meanwhile", Key1, Key2);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
            await rig.Client.DeactivateAsync(Number2);
            await rig.Client.DeactivateAsync(Number);
            string oldDocument = rig.State().PendingDeactivations.Single(d => d.ActivationId == rig.Ids[0]).Document;
            rig.Stub.Behavior = null;
            rig.Stub.Clear();
            byte[] newKey = Enumerable.Repeat((byte)0x5A, ClientDocuments.DeactivationKeyBytes).ToArray();
            string newDocument = ClientDocuments.Deactivation(new DeactivationProof(rig.Ids[0], newKey));
            int arrivals = 0;
            rig.Stub.Arrived = q =>
            {
                if (q.Route != "deactivate" || Interlocked.Increment(ref arrivals) != 1) return;
                string dkh = ClientDocuments.DeactivationKeyHash(newKey);
                rig.Stub.Row(rig.Ids[0])!.Dkhs.Add(dkh);
                string text = rig.Stub.SignLicense(rig.Stub.Keys[Key1], M1, H1, rig.Ids[0], dkh, rig.Clock.Now);
                rig.Store.Install(text, new InstallOptions { LiftTombstone = true, DeactivationKey = newKey });
                rig.Store.DeactivateLocally(rig.Ids[0], Number, newDocument);
            };
            var sent = await rig.Client.SendPendingDeactivationsAsync(true);
            rig.Stub.Arrived = null;
            var posts = rig.Stub.Of("deactivate");
            Check("a pending deactivation done again while another send was under way: its send posts the deactivation the state holds then (the new key), never the one read first",
                  arrivals == 2 && posts.Count == 2 && posts[1].Body == newDocument && posts[1].Body != oldDocument && sent.Done == 2 &&
                  rig.State().PendingDeactivations.Count == 0 && rig.Stub.Row(rig.Ids[0]) == null,
                  $"posts {posts.Count}, second is the new one {posts.Count > 1 && posts[1].Body == newDocument}, the old one {posts.Count > 1 && posts[1].Body == oldDocument}, done {sent.Done}");
        }
    }

    // --crash-after each step, then a restart: a valid license and nothing pending, or a tombstone and exactly one outbox document
    private static async Task CrashAfterAsync()
    {
        using var stub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow);
        stub.Sell(Key1, Number);
        for (int step = 0; step <= 4; step++)
        {
            string root = NewRoot("crash-after-" + step);
            string id;
            using (var client = Client(Store(root, TimeProvider.System), TimeProvider.System, [stub.Base]))
            {
                var a = await client.ActivateAsync(Key1, null);
                id = a.ActivationId ?? throw new InvalidOperationException("setup: " + a.Message);
            }
            var p = StartSelf("selftest-net", "--child", "deactivate", "--root", root, "--server", stub.Base.AbsoluteUri, "--trust", ProdSpki,
                              "--number", Number, "--crash-after", step.ToString(CultureInfo.InvariantCulture));
            await p.StandardOutput.ReadToEndAsync();
            bool exited = p.WaitForExit(30_000);
            int code = exited ? p.ExitCode : 0;
            if (!p.HasExited) try { p.Kill(); } catch (Exception) { /* gone */ }
            p.Dispose();

            var restarted = Store(root, TimeProvider.System);   // the next start: finish the outbox before license files load
            var finish = restarted.FinishOutbox(out int finished);
            restarted.Invalidate();
            var status = new Entitlements(restarted).Status();
            var state = restarted.ReadState(M1);
            int outbox = Directory.Exists(restarted.OutboxFolder(M1)) ? Directory.GetFiles(restarted.OutboxFolder(M1)!, "*.fsdeact").Length : 0;
            bool tombstoned = TombstoneOf(root, id)?.Reason == TombstoneReason.Deactivated;
            bool licensed = status.Files.Any(f => f.Valid && f.Terms?.ActivationId == id);
            bool consistent = (licensed && !tombstoned && outbox == 0 && state.PendingDeactivations.Count == 0) ||
                              (!licensed && tombstoned && outbox == 1 && state.PendingDeactivations.Count == 1);
            Check($"a crash after step {step}{(step == 0 ? " (before the first)" : step == 4 ? " (the answer, before it is recorded)" : "")}, then a restart: " +
                  (step == 0 ? "a valid license and nothing pending" : "a tombstone and exactly one outbox document"),
                  exited && code != 0 && finish.Ok && consistent && (step == 0 ? licensed : tombstoned) && !File.Exists(Path.Combine(root, "licenses", $"{Number}.{id}.fslic")) == (step != 0),
                  $"exit {code}, licensed {licensed}, tombstone {tombstoned}, outbox {outbox}, pending {state.PendingDeactivations.Count}, finished {finished}");
            if (step == 4)
            {
                using var client = Client(restarted, TimeProvider.System, [stub.Base]);
                var send = await client.SendPendingDeactivationsAsync(true);
                Check("…the deactivation the server already had is sent again and answered ACTIVATION_NOT_FOUND, which finishes it",
                      send.Done == 1 && restarted.ReadState(M1).PendingDeactivations.Count == 0 && Directory.GetFiles(restarted.OutboxFolder(M1)!).Length == 0);
            }
        }

        // a deactivation the server refused for good (so its row stays), then the same computer activated again (the same
        // activation: its tombstone lifted), and an outbox document the lift couldn't delete: the next start drops that stale
        // document instead of deactivating again
        {
            string root = NewRoot("stale-outbox");
            var store = Store(root, TimeProvider.System);
            using var client = Client(store, TimeProvider.System, [stub.Base]);
            var first = await client.ActivateAsync(Key1, null);
            stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(401, "DEACTIVATION_KEY_INVALID", LicensingCodes.Messages["DEACTIVATION_KEY_INVALID"]) : null;
            var deactivated = await client.DeactivateAsync(Number);
            stub.Behavior = null;
            string outbox = deactivated.OutboxPath!, kept = outbox + ".kept";
            File.Copy(outbox, kept);
            var written = File.GetLastWriteTimeUtc(outbox);
            var again = await client.ActivateAsync(Key1, null);   // the same activation: its tombstone is lifted, its outbox dropped
            bool liftedOutbox = !File.Exists(outbox);
            File.Move(kept, outbox);
            File.SetLastWriteTimeUtc(outbox, written);
            var restarted = Store(root, TimeProvider.System);
            restarted.FinishOutbox(out int finished);
            Check("an outbox document left behind by a tombstone lift is dropped at the next start, and the license brought back stays valid",
                  first.Ok && deactivated.Outcome == DeactivationOutcome.Final && again.Ok && again.ActivationId == first.ActivationId && liftedOutbox &&
                  finished == 0 && !File.Exists(outbox) && new Entitlements(restarted).Licensed && TombstoneOf(root, first.ActivationId!)?.LiftedUtc != null,
                  $"{deactivated.Outcome}, {again.ActivationId == first.ActivationId}, lifted outbox {liftedOutbox}, finished {finished}, outbox {File.Exists(outbox)}");
            Thread.Sleep(1500);   // a deactivation after the lift, not within its second
            var p = StartSelf("selftest-net", "--child", "deactivate", "--root", root, "--server", stub.Base.AbsoluteUri, "--trust", ProdSpki, "--number", Number, "--crash-after", "1");
            await p.StandardOutput.ReadToEndAsync();
            p.WaitForExit(30_000);
            p.Dispose();
            var later = Store(root, TimeProvider.System);
            later.FinishOutbox(out int finishedLater);
            later.Invalidate();
            Check("…while a deactivation that crashed after its first step, after that lift, is still finished at the next start",
                  finishedLater == 1 && TombstoneOf(root, first.ActivationId!) is { Reason: TombstoneReason.Deactivated, LiftedUtc: null } && !new Entitlements(later).Licensed &&
                  later.ReadState(M1).PendingDeactivations.Count == 1);
        }
    }

    // a pending deactivation keeps FS Studio's loop alive; a final 4xx stops the retries but keeps the document
    private static async Task OutboxLoopAsync()
    {
        using var rig = await Rig.CreateAsync("outbox-loop", Key1);
        rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
        var r = await rig.Client.DeactivateAsync(Number);
        rig.Stub.Clear();
        using var scheduler = new CheckInScheduler(rig.Client);
        var sends = new List<PendingSendResult>();
        scheduler.DeactivationsSent += (_, s) => { lock (sends) sends.Add(s); };
        scheduler.Start();
        await Step(rig.Clock, scheduler, TimeSpan.FromHours(2));   // at 5 s, then 15 min, then 1 h
        var times = rig.Stub.Of("deactivate").Select(q => q.At).ToList();
        Check("a pending deactivation keeps FS Studio's loop alive: sent at start, then on the backoff (15 min, 1 h)",
              r.Outcome == DeactivationOutcome.Pending && times.Count == 3 && Within(times[1] - times[0], TimeSpan.FromMinutes(15), 0.2) && Within(times[2] - times[1], Hour, 0.2),
              string.Join(", ", times.Select(t => t.ToString("HH:mm:ss", CultureInfo.InvariantCulture))));
        rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(400, "BAD_REQUEST", "The request is not valid.") : null;
        await Step(rig.Clock, scheduler, TimeSpan.FromHours(5));
        int afterFinal = rig.Stub.Count("deactivate");
        await Step(rig.Clock, scheduler, TimeSpan.FromDays(3));
        var state = rig.State();
        var report = CheckInReport.PendingDeactivations(state, a => rig.Store.OutboxPath(M1, a));
        Check("a final 4xx stops the retries, keeps the outbox document and says where it is (status --json pendingDeactivations)",
              afterFinal == 4 && rig.Stub.Count("deactivate") == 4 && state.PendingDeactivations.Single() is { Final: true } entry &&
              entry.LastError!.Contains("Upload this file in the customer portal", StringComparison.Ordinal) && File.Exists((string?)report[0]["file"]) &&
              (bool)report[0]["final"]! && sends.Any(s => s.Final == 1) && scheduler.LastFault is null, $"{afterFinal} sends, then {rig.Stub.Count("deactivate")}");
        rig.Stub.Behavior = null;
    }

    // ---- activation retries (R22) and retire (R10) ---------------------------------------------------------------------------

    private static async Task ActivationRetriesAsync()
    {
        {
            using var s = await Stranded.CreateAsync("r22-dropped", before: new Computer(M1, H1, Host), after: new Computer(NewM1, H1, Host));
            int calls = 0;
            s.Stub.Behavior = q => q.Route == "activate" && Interlocked.Increment(ref calls) == 1 ? new StubAction { CommitThenDrop = true } : null;
            var first = await s.Client.ActivateAsync(Key1, null);
            var saved = s.Store.ReadState(NewM1).PendingActivation;
            bool oldKept = File.Exists(s.OldPath) && TombstoneOf(s.Root, s.OldId) == null;
            var second = await s.Client.ActivateAsync(Key1, null);
            var state = s.Store.ReadState(NewM1);
            var terms = second.Path != null ? LicenseTerms.Read(File.ReadAllText(second.Path)) : null;
            Check("R22: the stub commits an activation that carried retire and drops the connection: \"didn't answer\", the old file not yet tombstoned, the key and the retire saved",
                  first is { Ok: false, Failure: ActivationFailure.NoAnswer } && oldKept && saved is { RetireActivationId: not null } && saved.RetireActivationId == s.OldId &&
                  s.Stub.Row(s.OldId) == null, first.Message ?? "");
            Check("…activating again gives 200 with the same activation, the old file is tombstoned only now, and the new file is installed with the saved key",
                  second.Ok && s.Stub.Rows.Count(r => r.M1 == NewM1) == 1 && second.ActivationId == s.Stub.Rows.Single(r => r.M1 == NewM1).Id &&
                  terms != null && Convert.ToBase64String(terms.DeactivationKeyHash!) == saved!.Dkh && state.DeactivationKeys[second.ActivationId!] == saved.Dk &&
                  state.PendingActivation == null && TombstoneOf(s.Root, s.OldId)?.Reason == TombstoneReason.Deactivated && !File.Exists(s.OldPath),
                  second.Message ?? "");
        }
        foreach (var (what, action, expectActivation) in new (string, StubAction?, bool)[]
                 {
                     ("with a pending deactivation, it is sent first, then the activation runs", null, true),
                     ("after a final 401 on that deactivation, the activation still succeeds",
                      StubAction.Error(401, "DEACTIVATION_KEY_INVALID", "This deactivation file doesn't match a computer on this license."), true),
                     ("a pending deactivation the network can't deliver stops the activation: \"Couldn't reach the license server.\"", new StubAction { Drop = true }, false),
                 })
        {
            using var rig = await Rig.CreateAsync("r22-pending-" + _pass, Key1);
            rig.Stub.Sell(Key2, Number2);
            rig.Stub.Behavior = q => q.Route == "deactivate" ? StubAction.Error(503, "SERVER_ERROR", "Something went wrong; try again later.") : null;
            await rig.Client.DeactivateAsync(Number);
            rig.Stub.Clear();
            rig.Stub.Behavior = q => q.Route == "deactivate" ? action : null;
            var r = await rig.Client.ActivateAsync(Key2, null);
            var order = rig.Stub.Requests.Select(q => q.Route).ToList();
            Check($"R22: {what}",
                  expectActivation
                      ? r.Ok && order.SequenceEqual(["deactivate", "activate"]) && (action is null ? rig.State().PendingDeactivations.Count == 0 : rig.State().PendingDeactivations.Single().Final)
                      : r is { Ok: false, Failure: ActivationFailure.PendingDeactivation } && r.Message == "Couldn't reach the license server." && order.SequenceEqual(["deactivate"]),
                  $"{r.Message} [{string.Join(", ", order)}]");
            rig.Stub.Behavior = null;
        }
    }

    private static async Task RetireAsync()
    {
        foreach (var (what, before, after, retire) in new (string, Computer, Computer, bool)[]
                 {
                     ("a Windows reset that kept the state folder (new m1, the same host name and h1)", new(M1, H1, Host), new(NewM1, H1, Host), true),
                     ("a motherboard swap (the same m1, a new h1): in this computer's own folder the host name is enough", new(M1, H1, Host), new(M1, NewH1, Host), true),
                     ("a roaming peer's file (its folder records another host name)", new(M1, H1, "PEER-PC"), new(NewM1, H1, Host), false),
                     ("the same host name but another h1 (Windows)", new(M1, OtherH1, Host), new(NewM1, H1, Host), false),
                 })
        {
            using var s = await Stranded.CreateAsync("r10-" + _pass, before, after);
            var found = s.Client.Files.FindRetire();
            var r = await s.Client.ActivateAsync(Key1, null);
            var sent = s.Stub.Of("activate").Last().Json!;
            Check($"R10: {what} {(retire ? "produces" : "never produces")} retire",
                  retire
                      ? found?.ActivationId == s.OldId && (string?)sent["retire"]?["activationId"] == s.OldId && r.Ok && r.RetiredActivationId == s.OldId &&
                        TombstoneOf(s.Root, s.OldId)?.Reason == TombstoneReason.Deactivated && !File.Exists(s.OldPath) && s.Stub.Row(s.OldId) == null
                      : found == null && sent["retire"]?.Type == JTokenType.Null && r.Ok && TombstoneOf(s.Root, s.OldId) == null && File.Exists(s.OldPath),
                  r.Message ?? "");
        }
        {
            using var s = await Stranded.CreateAsync("r10-refused", new Computer(M1, H1, Host), new Computer(NewM1, H1, Host));
            s.Stub.Behavior = q => q.Route == "activate" ? StubAction.Error(409, "SEATS_EXHAUSTED", LicensingCodes.Messages["SEATS_EXHAUSTED"]) : null;
            var r = await s.Client.ActivateAsync(Key1, null);
            Check("R10: the stranded file is tombstoned only after success (a refused activation leaves it as it was)",
                  r is { Ok: false, Code: "SEATS_EXHAUSTED" } && TombstoneOf(s.Root, s.OldId) == null && File.Exists(s.OldPath) &&
                  (string?)s.Stub.Of("activate").Last().Json!["retire"]?["activationId"] == s.OldId);
            s.Stub.Behavior = null;
        }
    }

    // ---- shared homes ------------------------------------------------------------------------------------------------------

    private static async Task SharedHomesAsync()
    {
        string root = NewRoot("shared-home");
        var clock = new FakeTime(T0);
        using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
        stub.Sell(Key1, Number);
        var a = Store(root, clock, new Computer(M1, H1, "HOST-A"));
        var b = Store(root, clock, new Computer(OtherM1, OtherH1, "HOST-B"));
        using var clientA = Client(a, clock, [stub.Base]);
        using var clientB = Client(b, clock, [stub.Base]);
        var ra = await clientA.ActivateAsync(Key1, null);
        var rb = await clientB.ActivateAsync(Key1, null);
        stub.Clear();
        clock.Advance(Hour);
        a.Invalidate();
        using var scheduler = new CheckInScheduler(clientA);
        scheduler.Start();
        await Step(clock, scheduler, Minute);
        await clientA.CheckInAsync(true);
        var ids = stub.Of("checkin").Select(q => q.ActivationId).ToList();
        Check("shared homes: A's scheduler (and A's Check in now) never sends B's file",
              ra.Ok && rb.Ok && ra.ActivationId != rb.ActivationId && ids.Count == 2 && ids.All(id => id == ra.ActivationId), string.Join(", ", ids));
    }

    // ---- request files (R26) -------------------------------------------------------------------------------------------------

    private static async Task RequestFilesAsync()
    {
        {
            string root = NewRoot("request-file");
            var clock = new FakeTime(T0);
            using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var store = Store(root, clock);
            using var client = Client(store, clock, [stub.Base]);
            string path = Path.Combine(root, "cleanroom.fsreq");
            var w = client.Files.WriteRequest(path, "  Cleanroom PC  ");
            var doc = JObject.Parse(File.ReadAllText(path));
            byte[] raw = File.ReadAllBytes(path);
            Check("a request file is a FilmSense-LicenseRequest-1 (UTF-8, no BOM): this computer's m1 and h1, the os, the cleaned label, a new dkh, the kids, no retire",
                  w.Ok && (string?)doc["fmt"] == LicenseFormats.LicenseRequest1 && (string?)doc["machine"]?["m1"] == M1 && (string?)doc["machine"]?["h1"] == H1 &&
                  (string?)doc["label"] == "Cleanroom PC" && (string?)doc["dkh"] == w.Dkh && doc["kids"] is JArray && !doc.ContainsKey("retire") && raw[0] == (byte)'{' &&
                  store.ReadState(M1).PendingRequests.Single().Dkh == w.Dkh && stub.Requests.IsEmpty);
            clock.Advance(TimeSpan.FromDays(400));
            string license = stub.IssueForRequest(File.ReadAllText(path), Number);
            var imported = client.Files.Import(license);
            var state = store.ReadState(M1);
            var id = LicenseTerms.Read(license).ActivationId!;
            Check("a 400-day clock jump before the import still moves the key (entries are never pruned by date)",
                  imported is { Ok: true, Installed: true, MatchedRequest: true } && state.PendingRequests.Count == 0 &&
                  Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(state.DeactivationKeys[id]))) == w.Dkh && state.Activations[id].Label == "Cleanroom PC" &&
                  new Entitlements(store).Licensed, imported.Message ?? "");
        }
        {
            string root = NewRoot("request-21");
            var store = Store(root, new FakeTime(T0));
            using var client = Client(store, TimeProvider.System, [new Uri("http://127.0.0.1:1/api/licensing/")]);
            var dkhs = Enumerable.Range(0, 21).Select(i => client.Files.WriteRequest(Path.Combine(root, $"r{i}.fsreq"), $"PC {i}").Dkh).ToList();
            var pending = store.ReadState(M1).PendingRequests.Select(r => r.Dkh).ToList();
            Check("21 requests drop only the first (the newest 20 are kept)", pending.Count == 20 && pending.SequenceEqual(dkhs.Skip(1)));
        }
        {
            string root = NewRoot("request-match");
            var clock = new FakeTime(T0);
            using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var store = Store(root, clock);
            using var client = Client(store, clock, [stub.Base]);
            var r1 = client.Files.WriteRequest(Path.Combine(root, "one.fsreq"), "One");
            var r2 = client.Files.WriteRequest(Path.Combine(root, "two.fsreq"), "Two");
            string license = stub.IssueForRequest(File.ReadAllText(Path.Combine(root, "two.fsreq")), Number);
            var imported = client.Files.Import(license);
            var state = store.ReadState(M1);
            Check("an import is matched to its pending request by dkh: the second request's key moves, the first stays pending",
                  imported.MatchedRequest && state.PendingRequests.Select(r => r.Dkh).SequenceEqual([r1.Dkh!]) &&
                  Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(state.DeactivationKeys[LicenseTerms.Read(license).ActivationId!]))) == r2.Dkh &&
                  state.Activations[LicenseTerms.Read(license).ActivationId!].Label == "Two");
            var unmatched = client.Files.Import(stub.SignLicense(stub.Keys[Key1], M1, H1, "cmunmatched00000000000001", Convert.ToBase64String(new byte[32]), clock.Now));
            Check("a license file that answers no request is accepted without a key (it can then be removed only in the portal)",
                  unmatched is { Installed: true, MatchedRequest: false } && unmatched.Note != null && !store.ReadState(M1).DeactivationKeys.ContainsKey("cmunmatched00000000000001"));
        }
        foreach (bool sameLicense in new[] { true, false })
        {
            using var s = await Stranded.CreateAsync("request-retire-" + sameLicense, new Computer(M1, H1, Host), new Computer(NewM1, H1, Host));
            s.Stub.Sell(Key2, Number2);
            string path = Path.Combine(s.Root, "retire.fsreq");
            var w = s.Client.Files.WriteRequest(path, null);
            var doc = JObject.Parse(File.ReadAllText(path));
            string license = s.Stub.IssueForRequest(File.ReadAllText(path), sameLicense ? Number : Number2);
            var imported = s.Client.Files.Import(license);
            Check(sameLicense
                      ? "a request carries retire for the newest stranded file, and its import (same license number) tombstones that activation and deletes its file"
                      : "an import of a request uploaded to another license leaves the retired activation alone",
                  w.Ok && (string?)doc["retire"]?["activationId"] == s.OldId && w.RetireActivationId == s.OldId && imported is { Installed: true, MatchedRequest: true } &&
                  (sameLicense
                      ? imported.RetiredActivationId == s.OldId && TombstoneOf(s.Root, s.OldId)?.Reason == TombstoneReason.Deactivated && !File.Exists(s.OldPath)
                      : imported.RetiredActivationId == null && TombstoneOf(s.Root, s.OldId) == null && File.Exists(s.OldPath)),
                  imported.Message ?? imported.Note ?? "");
        }
    }

    // ---- local refusals ------------------------------------------------------------------------------------------------------

    private static async Task LocalRefusalsAsync()
    {
        const string tmpfs = "22 1 0:21 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n31 22 0:26 / /etc rw,nosuid shared:5 - tmpfs tmpfs rw,size=1024k\n";
        const string bound = "22 1 0:21 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n40 22 0:30 /machine-id /etc/machine-id ro,relatime shared:9 - ext4 /dev/sdb1 ro\n";
        const string normal = "22 1 0:21 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n23 22 0:22 / /proc rw - proc proc rw\n";
        Check("mountinfo: /etc on tmpfs, or /etc/machine-id as a mount point, is an ID that changes at every start; a plain disk is not",
              LocalChecks.VolatileMachineId(tmpfs) && LocalChecks.VolatileMachineId(bound) && !LocalChecks.VolatileMachineId(normal));
        foreach (var (what, local, expect) in new (string, LocalChecks, string)[]
                 {
                     ("a fake mountinfo with tmpfs", new LocalChecks { IsLinux = () => true, FileExists = _ => false, ReadText = p => p == "/proc/self/mountinfo" ? tmpfs : null },
                      "This computer's ID changes at every start; contact Film Sense."),
                     ("/.dockerenv", new LocalChecks { IsLinux = () => true, FileExists = p => p == "/.dockerenv", ReadText = _ => null },
                      "This computer can't be activated inside a container; contact Film Sense."),
                     ("a cgroup naming kubepods", new LocalChecks { IsLinux = () => true, FileExists = _ => false, ReadText = p => p == "/proc/1/cgroup" ? "0::/kubepods/besteffort/pod1" : null },
                      "This computer can't be activated inside a container; contact Film Sense."),
                 })
        {
            string root = NewRoot("refuse-" + _pass);
            var clock = new FakeTime(T0);
            using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var store = Store(root, clock);
            using var client = Client(store, clock, [stub.Base], local: local);
            var r = await client.ActivateAsync(Key1, null);
            var w = client.Files.WriteRequest(Path.Combine(root, "x.fsreq"), null);
            Check($"{what}: activation and request files are refused locally, before any network call: \"{expect}\"",
                  r is { Ok: false, Failure: ActivationFailure.Local } && r.Message == expect && w is { Ok: false } && w.Message == expect && stub.Requests.IsEmpty &&
                  !File.Exists(Path.Combine(root, "x.fsreq")), r.Message ?? "");
        }
        {
            string root = NewRoot("refuse-no-m1");
            var clock = new FakeTime(T0);
            using var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var store = Store(root, clock, os: () => null);
            using var client = Client(store, clock, [stub.Base]);
            var r = await client.ActivateAsync(Key1, null);
            Check("no m1 from the OS and none saved: refused locally (a host-name id never activates)",
                  r is { Ok: false, Failure: ActivationFailure.Local } && r.Message == LicenseException.MachineIdUnavailable("").Message && stub.Requests.IsEmpty, r.Message ?? "");
        }
    }

    // ---- real time ------------------------------------------------------------------------------------------------------------

    private static async Task<List<(string, bool, string)>> LongRunningAsync()
    {
        var results = new List<(string, bool, string)>();
        try
        {
            var slow = SlowServerAsync();
            var timeout = RealTimeoutAsync();
            results.AddRange(await slow);
            results.AddRange(await timeout);
        }
        catch (Exception ex) { results.Add(("the real-time checks: no unexpected exception", false, ex.ToString())); }
        return results;
    }

    // a check-in waits 15 s at the server while a second process deactivates: the deactivation finishes within 1 s, and the
    // late answer changes nothing
    private static async Task<List<(string, bool, string)>> SlowServerAsync()
    {
        string root = NewRoot("slow-server");
        using var stub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow);
        stub.Sell(Key1, Number);
        var store = Store(root, TimeProvider.System);
        using var client = Client(store, TimeProvider.System, [stub.Base]);
        var a = await client.ActivateAsync(Key1, null);
        stub.Behavior = q => q.Route == "checkin" ? new StubAction { Delay = TimeSpan.FromSeconds(15) } : null;
        var watch = Stopwatch.StartNew();
        var check = client.CheckInAsync(interactive: true);
        await Until(() => stub.Count("checkin") == 1);
        var p = StartSelf("selftest-net", "--child", "deactivate", "--root", root, "--server", stub.Base.AbsoluteUri, "--trust", ProdSpki, "--number", Number);
        string output = await p.StandardOutput.ReadToEndAsync();
        p.WaitForExit(30_000);
        p.Dispose();
        var line = output.Split('\n').FirstOrDefault(l => l.StartsWith("RESULT ", StringComparison.Ordinal));
        var child = line is null ? null : JObject.Parse(line[7..]);
        double childDone = watch.Elapsed.TotalSeconds;
        var outcome = await check;
        double checkDone = watch.Elapsed.TotalSeconds;
        store.Invalidate();
        return
        [
            ("a server that waits 15 s on a check-in while a second process deactivates: the deactivation finishes within 1 s",
             a.Ok && (string?)child?["outcome"] == "Done" && (long)child!["ms"]! < 1000 && childDone < 14, $"{child?.ToString(Formatting.None)}; child done at {childDone:0.0} s"),
            ("…and the late answer (removed, for a tombstoned activation) changes nothing",
             checkDone >= 14.5 && outcome.Contact && outcome.Files[0].Applied is null && TombstoneOf(root, a.ActivationId!)?.Reason == TombstoneReason.Deactivated &&
             new Entitlements(store).Status() is { Licensed: false, Notice: null } && store.ReadState(M1).Activations[a.ActivationId!].Notice == null,
             $"{outcome.Files.FirstOrDefault()?.Ignored} at {checkDone:0.0} s"),
        ];
    }

    private static async Task<List<(string, bool, string)>> RealTimeoutAsync()
    {
        string root = NewRoot("real-timeout");
        using var stub = new NetStub(Prod, "t-prod", () => DateTimeOffset.UtcNow);
        stub.Sell(Key1, Number);
        using var client = Client(Store(root, TimeProvider.System), TimeProvider.System, [stub.Base]);
        await client.ActivateAsync(Key1, null);
        stub.Behavior = q => q.Route == "checkin" ? new StubAction { Hold = true } : null;
        var watch = Stopwatch.StartNew();
        var outcome = await client.CheckInAsync(interactive: false);
        double seconds = watch.Elapsed.TotalSeconds;
        return [("a background check against a server that never answers gives up after 10 s of real time", outcome.Failure?.What == "timeout" && seconds is >= 9.5 and < 13,
                 $"{seconds:0.00} s")];
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------

    /// <summary>A computer with licenses activated through its own stub, on a fake clock at <see cref="T0"/>.</summary>
    private sealed class Rig : IDisposable
    {
        private Rig(string root, FakeTime clock, NetStub stub, LicenseStore store, LicensingClient client, string[] ids)
        {
            Root = root;
            Clock = clock;
            Stub = stub;
            Store = store;
            Client = client;
            Ids = ids;
            Ent = new Entitlements(store);
        }

        public string Root { get; }
        public FakeTime Clock { get; }
        public NetStub Stub { get; }
        public LicenseStore Store { get; }
        public LicensingClient Client { get; }
        public Entitlements Ent { get; }
        public string[] Ids { get; }
        private readonly List<string> _numbers = [];

        public static async Task<Rig> CreateAsync(string name, params string[] keys)
        {
            string root = NewRoot(name);
            var clock = new FakeTime(T0);
            var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            var store = Store(root, clock);
            var client = Client(store, clock, [stub.Base]);
            var ids = new List<string>();
            var numbers = new List<string>();
            foreach (string key in keys)
            {
                string number = key == Key1 ? Number : key == Key2 ? Number2 : Number3;
                stub.Sell(key, number);
                var r = await client.ActivateAsync(key, null);
                if (!r.Ok) throw new InvalidOperationException($"setup of {name}: {r.Message}");
                ids.Add(r.ActivationId!);
                numbers.Add(number);
            }
            var rig = new Rig(root, clock, stub, store, client, ids.ToArray());
            rig._numbers.AddRange(numbers);
            stub.Clear();
            return rig;
        }

        public string LicensePath(int i) => Path.Combine(Root, "licenses", $"{_numbers[i]}.{Ids[i]}.fslic");
        public LicenseState State() => Store.ReadState(M1);

        public void Dispose()
        {
            Client.Dispose();
            Stub.Dispose();
        }
    }

    /// <summary>A computer whose license file was stranded by an ID change: activated as <c>before</c> (whose state folder
    /// records it, with the key), now seen as <c>after</c>.</summary>
    private sealed class Stranded : IDisposable
    {
        public required string Root { get; init; }
        public required FakeTime Clock { get; init; }
        public required NetStub Stub { get; init; }
        public required LicenseStore Store { get; init; }
        public required LicensingClient Client { get; init; }
        public required string OldId { get; init; }
        public required string OldPath { get; init; }

        public static async Task<Stranded> CreateAsync(string name, Computer before, Computer after)
        {
            string root = NewRoot(name);
            var clock = new FakeTime(T0);
            var stub = new NetStub(Prod, "t-prod", () => clock.Now);
            stub.Sell(Key1, Number);
            var oldStore = Store(root, clock, before);
            string oldId, oldPath;
            using (var oldClient = Client(oldStore, clock, [stub.Base]))
            {
                var r = await oldClient.ActivateAsync(Key1, "Lab PC");
                oldId = r.ActivationId ?? throw new InvalidOperationException("setup: " + r.Message);
                oldPath = r.Path!;
            }
            oldStore.RecordStart(licensed: true);   // its folder records the host name and h1 it was written on
            clock.Advance(Day);
            stub.Clear();
            var store = Store(root, clock, after);
            return new Stranded { Root = root, Clock = clock, Stub = stub, Store = store, Client = Client(store, clock, [stub.Base]), OldId = oldId, OldPath = oldPath };
        }

        public void Dispose()
        {
            Client.Dispose();
            Stub.Dispose();
        }
    }

    private static LicenseStore Store(string root, TimeProvider clock, Computer? pc = null, Func<string?>? os = null, FaultInjector? faults = null)
    {
        pc ??= ThisPc;
        return new LicenseStore(new LicenseStoreOptions
        {
            Faults = faults,
            UserRoot = root,
            UserLicensesDir = Path.Combine(root, "licenses"),
            UserStateDir = Path.Combine(root, "state"),
            MachineLicensesDir = Path.Combine(root, "machine", "licenses"),
            MachineStateDir = Path.Combine(root, "machine", "state"),
            LegacyFiles = [],
            EnvironmentLicense = null,
            Clock = clock,
            ReadOsMachineId = os ?? (() => pc.M1),
            ReadHardwareId = () => pc.H1,
            ReadHostName = () => pc.Host,
            ReadLegacyId = () => pc.M1,
            IsMacOS = false,
            IsElevated = () => false,
        });
    }

    private static LicensingClient Client(LicenseStore store, TimeProvider clock, Uri[] hosts, LicensingApp app = LicensingApp.Sdk, ProxySetting? proxy = null,
                                          Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null, X509ChainPolicy? chain = null,
                                          LocalChecks? local = null) =>
        new(store, new LicensingClientOptions
        {
            App = app,
            Version = Version,
            Endpoints = LicensingEndpoints.ForTesting(hosts),
            Proxy = proxy ?? ProxySetting.Direct,
            Clock = clock,
            ConnectCallback = connect,
            ChainPolicy = chain,
        }, local ?? new LocalChecks { IsLinux = () => false });

    // connections that fail DNS for one host name and connect normally to every other
    private static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> FailDns(string failing) => async (context, cancel) =>
    {
        if (context.DnsEndPoint.Host.Equals(failing, StringComparison.OrdinalIgnoreCase)) throw new SocketException((int)SocketError.HostNotFound);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancel).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    };

    // moves the fake clock forward by `total`, one timer at a time; after each, waits (in real time, up to waitMs) for a
    // run the scheduler started, so no later timer (a request's timeout) fires under a run still talking to the stub
    private static async Task Step(FakeTime clock, CheckInScheduler scheduler, TimeSpan total, int waitMs = 3000)
    {
        for (var done = TimeSpan.Zero; done < total;)
        {
            done += clock.AdvanceToNext(total - done);
            var current = scheduler.Current;
            if (!current.IsCompleted) await Task.WhenAny(current, Task.Delay(waitMs));
        }
    }

    // moves the fake clock a minute at a time until `done` holds (or `max` has passed)
    private static async Task StepUntil(FakeTime clock, CheckInScheduler scheduler, Func<bool> done, TimeSpan max)
    {
        for (var passed = TimeSpan.Zero; passed < max && !done(); passed += Minute) await Step(clock, scheduler, Minute);
    }

    private static bool Within(TimeSpan actual, TimeSpan nominal, double fraction) =>
        actual >= nominal * (1 - fraction) - TimeSpan.FromSeconds(1) && actual <= nominal * (1 + fraction) + Minute + TimeSpan.FromSeconds(1);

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

    private static async Task<bool> Done(Task task, int timeoutMs)
    {
        if (task.IsCompleted) return true;
        await Task.WhenAny(task, Task.Delay(timeoutMs));
        return task.IsCompleted;
    }

    private static string HostName(Uri uri) => LicensingTexts.HostName(uri);

    /// <summary>A License-1 file for any computer, kid-less, signed with the throwaway stand-in for dev-1.</summary>
    private static string License1()
    {
        byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
        {
            id = "FS-V1-TEST", licensee = "V1 Optics", product = "sdk", features = new[] { "sdk" }, whiteLabel = false, issued = "2026-01-01", expires = (string?)null,
            machines = Array.Empty<string>(),
        }));
        return new JObject
        {
            ["format"] = LicenseFormats.License1,
            ["payload"] = Convert.ToBase64String(payload),
            ["signature"] = Convert.ToBase64String(Dev.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }.ToString(Formatting.Indented);
    }

    private static TombstoneEntry? TombstoneOf(string root, string activationId)
    {
        string path = Path.Combine(root, "state", "tombstones", Tombstones.FileName(activationId));
        return File.Exists(path) ? TombstoneEntry.TryParse(File.ReadAllText(path)) : null;
    }

    private static LicenseState State(string root)
    {
        string path = Path.Combine(root, "state", M1, LicenseStore.StateFileName);
        return File.Exists(path) ? LicenseState.Parse(File.ReadAllText(path)) : new LicenseState();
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

    // this tool again, as a child process (fslicense.exe, or "dotnet fslicense.dll"), with its output captured
    private static Process StartSelf(params string[] args)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = false, FileName = exe };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(SelfTestNet).Assembly.Location);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Couldn't start a child process.");
    }

    /// <summary>A deny ACE (or mode bits) on a folder, taken off again on dispose.</summary>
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

    private sealed class Crash : Exception { }

    // a deactivation of the rig's activation i killed after its first step: its outbox document and entry saved, no
    // tombstone, the license file still there
    private static void StopAfterStepOne(Rig rig, int i, string number)
    {
        string id = rig.Ids[i];
        byte[] key = Convert.FromBase64String(rig.State().DeactivationKeys[id]);
        try { rig.Store.DeactivateLocally(id, number, ClientDocuments.Deactivation(new DeactivationProof(id, key)), step => { if (step == 1) throw new Crash(); }); }
        catch (Crash) { /* a kill after step 1 */ }
        if (TombstoneOf(rig.Root, id) != null || rig.State().PendingDeactivations.Count != 1 || !File.Exists(rig.LicensePath(i)))
            throw new InvalidOperationException("setup: not stopped after step 1");
    }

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
